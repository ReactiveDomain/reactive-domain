using ReactiveDomain.Messaging;

// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>Arms the aggregates another <see cref="IRepositoryAsync"/> loads with a source message.</summary>
/// <remarks>
/// There is no cache option; <see cref="CorrelatedStreamStoreRepository"/> has one, over a repository that blocks.
/// </remarks>
/// <param name="repository">The repository to load and save through.</param>
public class CorrelatedStreamStoreRepositoryAsync(IRepositoryAsync repository) : ICorrelatedRepositoryAsync {

	/// <inheritdoc/>
	public async Task<TAggregate> GetByIdAsync<TAggregate>(Guid id, ICorrelatedMessage source, int version = int.MaxValue,
		CancellationToken cancellationToken = default) where TAggregate : AggregateRoot, IEventSource {
		var aggregate = await repository.GetByIdAsync<TAggregate>(id, version, cancellationToken).ConfigureAwait(false);
		((ICorrelatedEventSource)aggregate).Source = source;
		return aggregate;
	}

	/// <inheritdoc/>
	public async Task<TAggregate?> TryGetByIdAsync<TAggregate>(Guid id, ICorrelatedMessage source,
		int version = int.MaxValue, CancellationToken cancellationToken = default)
		where TAggregate : AggregateRoot, IEventSource {
		var aggregate = await repository.TryGetByIdAsync<TAggregate>(id, version, cancellationToken).ConfigureAwait(false);
		if (aggregate is not null) {
			((ICorrelatedEventSource)aggregate).Source = source;
		}
		return aggregate;
	}

	/// <inheritdoc/>
	public Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
		repository.SaveAsync(aggregate, cancellationToken);

	/// <inheritdoc/>
	public async Task<StreamCheckpoint> SaveAndContinueAsync(IEventSource aggregate,
		CancellationToken cancellationToken = default) {
		// An uncorrelated event source has no source to preserve; the plain save is exactly equivalent.
		if (aggregate is not AggregateRoot root)
			return await SaveAsync(aggregate, cancellationToken).ConfigureAwait(false);
		root.ContinueSourceThroughNextTake = true;
		try {
			return await SaveAsync(aggregate, cancellationToken).ConfigureAwait(false);
		} catch {
			// A failed save takes nothing, so the flag would otherwise stay armed for a later plain save.
			root.ContinueSourceThroughNextTake = false;
			throw;
		}
	}
}
