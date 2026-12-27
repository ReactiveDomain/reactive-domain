// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>Loads and saves aggregates over the asynchronous stream store roles.</summary>
/// <remarks>
/// It takes the roles rather than an <see cref="IStreamStoreConnection"/>, so it cannot be built over a
/// connection that would block. Use <see cref="StreamStoreRepository"/> over one of those. Both write the
/// same streams and the same event metadata.
/// </remarks>
/// <param name="streamNameBuilder">Names each aggregate's stream.</param>
/// <param name="consumer">Reads the streams.</param>
/// <param name="writer">Appends to the streams; normally the same connection as <paramref name="consumer"/>.</param>
/// <param name="eventSerializer">Serializes and deserializes the events.</param>
/// <param name="getPolicyUserId">Supplies the user id stamped on each saved event.</param>
public class StreamStoreRepositoryAsync(
	IStreamNameBuilder streamNameBuilder,
	IStreamStoreConsumerAsync consumer,
	IStreamStoreWriterAsync writer,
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
			currentSlice = await consumer.ReadStreamForwardAsync(streamName, sliceStart, sliceCount, cancellationToken)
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

		var commitHeaders = StreamStoreRepository.CommitHeaders(aggregate, getPolicyUserId?.Invoke() ?? Guid.Empty);
		// Read before the take: the default TakeEventsAsync advances it before handing the events over.
		var expectedVersion = aggregate.ExpectedVersion;
		var result = default(WriteResult);
		await aggregate.TakeEventsAsync(async newEvents => {
			var eventsToSave = StreamStoreRepository.SerializeAll(newEvents, commitHeaders, eventSerializer);
			result = await writer.AppendToStreamAsync(streamName, expectedVersion, eventsToSave, cancellationToken)
				.ConfigureAwait(false);
		}).ConfigureAwait(false);
		return new StreamCheckpoint(streamName, result.NextExpectedVersion, result.LogPosition);
	}
}
