// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>Loads, saves and deletes aggregates over an <see cref="IStreamStoreConnectionAsync"/>.</summary>
/// <remarks>
/// It cannot be built over a connection that would block; use <see cref="StreamStoreRepository"/> over one
/// of those. Both write the same streams and the same event metadata.
/// </remarks>
/// <param name="streamNameBuilder">Names each aggregate's stream.</param>
/// <param name="connection">Reads, appends to and deletes the streams.</param>
/// <param name="eventSerializer">Serializes and deserializes the events.</param>
/// <param name="getPolicyUserId">Supplies the user id stamped on each saved event.</param>
public class StreamStoreRepositoryAsync(
	IStreamNameBuilder streamNameBuilder,
	IStreamStoreConnectionAsync connection,
	IEventSerializer eventSerializer,
	Func<Guid>? getPolicyUserId = null) : IRepositoryAsync {

	/// <inheritdoc/>
	public async Task<TAggregate?> TryGetByIdAsync<TAggregate>(Guid id, int version = int.MaxValue,
		CancellationToken cancellationToken = default) where TAggregate : class, IEventSource {
		try {
			return await GetByIdAsync<TAggregate>(id, version, cancellationToken).ConfigureAwait(false);
		} catch (Exception ex) when (ex is AggregateNotFoundException or AggregateDeletedException) {
			return null;
		}
	}

	/// <inheritdoc/>
	public async Task<TAggregate> GetByIdAsync<TAggregate>(Guid id, int version = int.MaxValue,
		CancellationToken cancellationToken = default) where TAggregate : class, IEventSource {
		if (version <= 0)
			throw new InvalidOperationException("Cannot get version <= 0");

		var streamName = streamNameBuilder.GenerateForAggregate(typeof(TAggregate), id);
		var aggregate = StreamStoreRepository.ConstructAggregate<TAggregate>();

		long sliceStart = 0;
		StreamEventsSlice currentSlice;
		var appliedEventCount = 0;
		do {
			var sliceCount = Math.Min(StreamStoreRepository.ReadPageSize, version - sliceStart);
			currentSlice = await connection.ReadStreamForwardAsync(streamName, sliceStart, sliceCount, cancellationToken)
				.ConfigureAwait(false);

			if (currentSlice is StreamNotFoundSlice)
				throw new AggregateNotFoundException(id, typeof(TAggregate));
			if (currentSlice is StreamDeletedSlice)
				throw new AggregateDeletedException(id, typeof(TAggregate));

			sliceStart = currentSlice.NextEventNumber;
			appliedEventCount += currentSlice.Events.Length;
			aggregate.RestoreFromEvents(currentSlice.Events.Select(evt => eventSerializer.Deserialize(evt)).OfType<object>());
		} while (version > currentSlice.NextEventNumber && !currentSlice.IsEndOfStream);

		if (version != int.MaxValue && (version != appliedEventCount || aggregate.ExpectedVersion != version - 1))
			throw new AggregateVersionException(id, typeof(TAggregate), version, aggregate.ExpectedVersion);

		return aggregate;
	}

	/// <inheritdoc/>
	public async Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default) {
		cancellationToken.ThrowIfCancellationRequested();
		var streamName = streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id);
		if (!aggregate.HasRecordedEvents)
			return new StreamCheckpoint(streamName, StreamStoreRepository.VersionOrNull(aggregate.ExpectedVersion));

		var policyUserId = getPolicyUserId?.Invoke() ?? Guid.Empty;
		// Read before the take: the default TakeEventsAsync advances it before handing the events over.
		var expectedVersion = aggregate.ExpectedVersion;
		var result = default(WriteResult);
		await aggregate.TakeEventsAsync(async newEvents => {
			var eventsToSave = UnfinishedSave.Prepare(aggregate, expectedVersion, newEvents,
				commitId => StreamStoreRepository.SerializeAll(newEvents,
					StreamStoreRepository.CommitHeaders(aggregate, commitId, policyUserId), eventSerializer));
			result = await connection.AppendToStreamAsync(streamName, expectedVersion, eventsToSave, cancellationToken)
				.ConfigureAwait(false);
		}).ConfigureAwait(false);
		UnfinishedSave.Complete(aggregate);
		return new StreamCheckpoint(streamName, result.NextExpectedVersion, result.LogPosition);
	}

	/// <inheritdoc/>
	public async Task UpdateAsync<TAggregate>(TAggregate aggregate, int version = int.MaxValue,
		CancellationToken cancellationToken = default) where TAggregate : class, IEventSource {
		ArgumentNullException.ThrowIfNull(aggregate);
		if (aggregate.Id == Guid.Empty)
			throw new ArgumentNullException(nameof(aggregate));
		if (version == aggregate.ExpectedVersion)
			return;
		if (version <= 0)
			throw new InvalidOperationException("Cannot get version <= 0");
		if (version < aggregate.ExpectedVersion)
			throw new InvalidOperationException("Aggregate is ahead of version");

		var streamName = streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id);
		var sliceStart = aggregate.ExpectedVersion + 1;
		// A version is a count, so one more than the last event's number: nothing is left to read.
		if (version == sliceStart)
			return;
		StreamEventsSlice currentSlice;
		do {
			var sliceCount = Math.Min(StreamStoreRepository.ReadPageSize, version - sliceStart);
			currentSlice = await connection.ReadStreamForwardAsync(streamName, sliceStart, sliceCount, cancellationToken)
				.ConfigureAwait(false);

			if (currentSlice is StreamNotFoundSlice)
				throw new AggregateNotFoundException(aggregate.Id, aggregate.GetType());
			if (currentSlice is StreamDeletedSlice)
				throw new AggregateDeletedException(aggregate.Id, aggregate.GetType());

			sliceStart = currentSlice.NextEventNumber;
			aggregate.UpdateWithEvents(
				currentSlice.Events.Select(evt => eventSerializer.Deserialize(evt)).OfType<object>(),
				aggregate.ExpectedVersion);
		} while (version > currentSlice.NextEventNumber && !currentSlice.IsEndOfStream);

		if (version != int.MaxValue && aggregate.ExpectedVersion != version - 1)
			throw new AggregateVersionException(aggregate.Id, aggregate.GetType(), version, aggregate.ExpectedVersion);
	}

	/// <inheritdoc/>
	public Task DeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
		connection.DeleteStreamAsync(streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id),
			aggregate.ExpectedVersion, cancellationToken);

	/// <inheritdoc/>
	public Task HardDeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
		connection.HardDeleteStreamAsync(streamNameBuilder.GenerateForAggregate(aggregate.GetType(), aggregate.Id),
			aggregate.ExpectedVersion, cancellationToken);
}
