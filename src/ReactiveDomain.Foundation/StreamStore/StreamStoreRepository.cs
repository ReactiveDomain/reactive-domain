using System.Diagnostics.CodeAnalysis;

// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>Loads and saves aggregates over an <see cref="IStreamStoreConnection"/>, blocking the caller for each call.</summary>
/// <remarks>Where the caller can await and the connection offers it, prefer <see cref="StreamStoreRepositoryAsync"/>.</remarks>
public class StreamStoreRepository : IRepository {

	public const string AggregateClrTypeHeader = "AggregateClrTypeName";
	public const string AggregateClrTypeNameHeader = "AggregateClrTypeNameHeader";
	public const string CommitIdHeader = "CommitId";
	public const string PolicyUserIdHeader = "PolicyUserId";
	internal const int ReadPageSize = 500;

	private readonly IStreamNameBuilder _streamNameBuilder;
	private readonly IStreamStoreConnection _streamStoreConnection;
	private readonly IEventSerializer _eventSerializer;
	private readonly Func<Guid> _getPolicyUserId;

	public StreamStoreRepository(
		IStreamNameBuilder streamNameBuilder,
		IStreamStoreConnection eventStoreConnection,
		IEventSerializer eventSerializer,
		Func<Guid>? getPolicyUserId = null) {
		_streamNameBuilder = streamNameBuilder;
		_streamStoreConnection = eventStoreConnection;
		_eventSerializer = eventSerializer;
		_getPolicyUserId = getPolicyUserId ?? (() => Guid.Empty);
	}

	public bool TryGetById<TAggregate>(Guid id, [NotNullWhen(true)] out TAggregate? aggregate, int version = int.MaxValue) where TAggregate : class, IEventSource {
		try {
			aggregate = GetById<TAggregate>(id, version);
			return true;
		} catch (Exception ex) when (ex is AggregateNotFoundException or AggregateDeletedException) {
			aggregate = null;
			return false;
		}
	}
	public TAggregate GetById<TAggregate>(Guid id, int version = int.MaxValue) where TAggregate : class, IEventSource {

		if (version <= 0)
			throw new InvalidOperationException("Cannot get version <= 0");

		var streamName = _streamNameBuilder.GenerateForAggregate(typeof(TAggregate), id);
		var aggregate = ConstructAggregate<TAggregate>();


		long sliceStart = 0;
		StreamEventsSlice? currentSlice;
		var appliedEventCount = 0;
		do {
			long sliceCount = sliceStart + ReadPageSize <= version
				? ReadPageSize
				: version - sliceStart;

			currentSlice = _streamStoreConnection.ReadStreamForward(streamName, sliceStart, (int)sliceCount);

			if (currentSlice is null)
				throw new AggregateNotFoundException(id, typeof(TAggregate));

			if (currentSlice is StreamNotFoundSlice)
				throw new AggregateNotFoundException(id, typeof(TAggregate));

			if (currentSlice is StreamDeletedSlice)
				throw new AggregateDeletedException(id, typeof(TAggregate));

			sliceStart = currentSlice.NextEventNumber;

			appliedEventCount += currentSlice.Events.Length;
			aggregate.RestoreFromEvents(currentSlice.Events.Select(evt => _eventSerializer.Deserialize(evt)).OfType<object>());

		} while (version > currentSlice.NextEventNumber && !currentSlice.IsEndOfStream);

		if (version != int.MaxValue && version != appliedEventCount)
			throw new AggregateVersionException(id, typeof(TAggregate), version, aggregate.ExpectedVersion);

		if (version != int.MaxValue && aggregate.ExpectedVersion != version - 1)
			throw new AggregateVersionException(id, typeof(TAggregate), version, aggregate.ExpectedVersion);

		return aggregate;
	}
	public void Update<TAggregate>(ref TAggregate aggregate, int version = int.MaxValue) where TAggregate : class, IEventSource {
		if (aggregate.Id == Guid.Empty)
			throw new ArgumentNullException(nameof(aggregate));
		if (version == aggregate.ExpectedVersion)
			return;
		if (version <= 0)
			throw new InvalidOperationException("Cannot get version <= 0");
		if (version < aggregate.ExpectedVersion) {
			throw new InvalidOperationException("Aggregate is ahead of version");
		}

		var streamName = _streamNameBuilder.GenerateForAggregate(typeof(TAggregate), aggregate.Id);
		long sliceStart = aggregate.ExpectedVersion + 1;
		StreamEventsSlice? currentSlice;
		do {
			long sliceCount = sliceStart + ReadPageSize <= version
				? ReadPageSize
				: version - sliceStart;

			currentSlice = _streamStoreConnection.ReadStreamForward(streamName, sliceStart, (int)sliceCount);

			if (currentSlice is null)
				throw new AggregateNotFoundException(aggregate.Id, typeof(TAggregate));

			if (currentSlice is StreamNotFoundSlice)
				throw new AggregateNotFoundException(aggregate.Id, typeof(TAggregate));

			if (currentSlice is StreamDeletedSlice)
				throw new AggregateDeletedException(aggregate.Id, typeof(TAggregate));

			sliceStart = currentSlice.NextEventNumber;

			aggregate.UpdateWithEvents(
				currentSlice.Events.Select(evt => _eventSerializer.Deserialize(evt)).OfType<object>(),
				aggregate.ExpectedVersion);

		} while (version > currentSlice.NextEventNumber && !currentSlice.IsEndOfStream);

		if (version != int.MaxValue && aggregate.ExpectedVersion != version - 1)
			throw new AggregateVersionException(aggregate.Id, typeof(TAggregate), version, aggregate.ExpectedVersion);
	}

	internal static TAggregate ConstructAggregate<TAggregate>() {
		return (TAggregate)Activator.CreateInstance(typeof(TAggregate), true)!;
	}

	/// <inheritdoc cref="IRepository.Save"/>
	public StreamCheckpoint Save(IEventSource aggregate) {
		var streamName = _streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id);
		if (!aggregate.HasRecordedEvents)
			return new StreamCheckpoint(streamName, VersionOrNull(aggregate.ExpectedVersion));
		var policyUserId = _getPolicyUserId();
		var expectedVersion = aggregate.ExpectedVersion;
		var result = default(WriteResult);
		aggregate.TakeEvents(newEvents => {
			var eventsToSave = UnfinishedSave.Prepare(aggregate, expectedVersion, newEvents,
				commitId => SerializeAll(newEvents, CommitHeaders(aggregate, commitId, policyUserId), _eventSerializer));
			result = _streamStoreConnection.AppendToStream(streamName, expectedVersion, null, eventsToSave);
		});
		UnfinishedSave.Complete(aggregate);
		return new StreamCheckpoint(streamName, result.NextExpectedVersion, result.LogPosition);
	}

	internal static Dictionary<string, object> CommitHeaders(IEventSource aggregate, Guid commitId, Guid policyUserId) {
		var commitHeaders = new Dictionary<string, object>
		{
			{CommitIdHeader, commitId},
			{AggregateClrTypeNameHeader, $"{aggregate.GetType().FullName},{aggregate.GetType().Assembly.GetName()}"},
			{AggregateClrTypeHeader, aggregate.GetType().Name}
		};
		if (policyUserId != Guid.Empty) {
			commitHeaders.Add(PolicyUserIdHeader, policyUserId);
		}
		return commitHeaders;
	}

	internal static EventData[] SerializeAll(object[] newEvents, Dictionary<string, object> commitHeaders,
		IEventSerializer serializer) {
		var eventsToSave = new EventData[newEvents.Length];
		for (int i = 0; i < newEvents.Length; i++) {
			eventsToSave[i] = serializer.Serialize(newEvents[i], new Dictionary<string, object>(commitHeaders));
		}
		return eventsToSave;
	}

	// A never-written stream is -1 to the aggregate and null to a checkpoint; see StreamCheckpoint.Version.
	internal static long? VersionOrNull(long expectedVersion) => expectedVersion < 0 ? null : expectedVersion;

	/// <summary>
	/// Soft delete the aggregate. Its stream can be re-created by appending new events.
	/// </summary>
	/// <param name="aggregate">The aggregate to be deleted.</param>
	public void Delete(IEventSource aggregate) {
		var streamName = _streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id);
		var expectedVersion = aggregate.ExpectedVersion;
		_streamStoreConnection.DeleteStream(streamName, expectedVersion);
	}

	/// <summary>
	/// Hard delete the aggregate. This permanently deletes the aggregate's stream.
	/// </summary>
	/// <param name="aggregate">The aggregate to be deleted.</param>
	public void HardDelete(IEventSource aggregate) {
		var streamName = _streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id);
		var expectedVersion = aggregate.ExpectedVersion;
		_streamStoreConnection.HardDeleteStream(streamName, expectedVersion);
	}
}
