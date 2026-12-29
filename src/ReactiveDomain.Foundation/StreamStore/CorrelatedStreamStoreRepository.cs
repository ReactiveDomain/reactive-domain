using System.Diagnostics.CodeAnalysis;
using ReactiveDomain.Foundation.StreamStore;
using ReactiveDomain.Messaging;

// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

public class CorrelatedStreamStoreRepository : ICorrelatedRepository, IDisposable {
	private readonly IRepository _repository;
	private readonly IAggregateCache? _cache;
	public CorrelatedStreamStoreRepository(
		IRepository repository,
		Func<IRepository, IAggregateCache>? cacheFactory = null) {
		_repository = repository;
		if (cacheFactory != null) {
			_cache = cacheFactory(_repository);
		}
	}

	public CorrelatedStreamStoreRepository(
		IStreamNameBuilder streamNameBuilder,
		IStreamStoreConnection streamStoreConnection,
		IEventSerializer eventSerializer,
		Func<IRepository, IAggregateCache>? cacheFactory = null) {
		_repository = new StreamStoreRepository(streamNameBuilder, streamStoreConnection, eventSerializer);
		if (cacheFactory != null) {
			_cache = cacheFactory(_repository);
		}
	}

	public bool TryGetById<TAggregate>(Guid id, [NotNullWhen(true)] out TAggregate? aggregate, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		return TryGetById(id, int.MaxValue, out aggregate, source);
	}

	public TAggregate GetById<TAggregate>(Guid id, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		return GetById<TAggregate>(id, int.MaxValue, source);
	}

	public bool TryGetById<TAggregate>(Guid id, int version, [NotNullWhen(true)] out TAggregate? aggregate, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		try {
			aggregate = GetById<TAggregate>(id, version, source);
			return true;
		} catch (Exception ex) when (ex is AggregateNotFoundException or AggregateDeletedException) {
			aggregate = null;
			return false;
		}
	}

	public TAggregate GetById<TAggregate>(Guid id, int version, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		var agg = _cache?.GetById<TAggregate>(id, version);

		if (agg == null || agg.Version > version) {
			agg = _repository.GetById<TAggregate>(id, version);
			_cache?.Save(agg);
		}

		((ICorrelatedEventSource)agg).Source = source;
		return agg;
	}

	/// <inheritdoc cref="IRepository.Save"/>
	public StreamCheckpoint Save(IEventSource aggregate) {
		return _cache != null
			? _cache.Save(aggregate)
			: _repository.Save(aggregate);
	}

	/// <inheritdoc cref="ICorrelatedRepository.SaveAndContinue"/>
	public StreamCheckpoint SaveAndContinue(IEventSource aggregate) {
		// An uncorrelated event source has no source to preserve, and a save with nothing recorded takes
		// nothing, which would leave the flag armed; for both the plain save is exactly equivalent.
		if (aggregate is not AggregateRoot root || !aggregate.HasRecordedEvents)
			return Save(aggregate);
		root.ContinueSourceThroughNextTake = true;
		try {
			return Save(aggregate);
		} catch {
			// A failed save takes nothing, so the flag would otherwise stay armed for a later plain Save.
			root.ContinueSourceThroughNextTake = false;
			throw;
		}
	}

	/// <summary>
	/// Soft delete the aggregate. Its stream can be re-created by appending new events.
	/// </summary>
	/// <param name="aggregate">The aggregate to be deleted.</param>
	public void Delete(IEventSource aggregate) {
		if (_cache != null) {
			_cache.Delete(aggregate);
		} else {
			_repository.Delete(aggregate);
		}
	}

	/// <summary>
	/// Hard delete the aggregate. This permanently deletes the aggregate's stream.
	/// </summary>
	/// <param name="aggregate">The aggregate to be deleted.</param>
	public void HardDelete(IEventSource aggregate) {
		if (_cache != null) {
			_cache.HardDelete(aggregate);
		} else {
			_repository.HardDelete(aggregate);
		}
	}

	protected virtual void Dispose(bool disposing) {
		if (disposing) {
			_cache?.Dispose();
		}
	}

	public void Dispose() {
		Dispose(true);
		GC.SuppressFinalize(this);
	}
}
