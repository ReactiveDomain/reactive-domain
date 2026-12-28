using ReactiveDomain.Messaging;

namespace ReactiveDomain.Foundation;

/// <summary>Loads aggregates armed with a source message, and saves them, without holding a thread while the store answers.</summary>
/// <remarks>
/// The awaitable counterpart of <see cref="ICorrelatedRepository"/>; choose it wherever the caller can
/// await. An aggregate is not thread-safe: await each call before touching the instance again.
/// </remarks>
public interface ICorrelatedRepositoryAsync {
	/// <summary>Loads the aggregate, by default at its latest version, armed with <paramref name="source"/>.</summary>
	/// <inheritdoc cref="IRepositoryAsync.GetByIdAsync"/>
	/// <param name="id">The aggregate's id.</param>
	/// <param name="source">The message whose correlation the aggregate's new events carry.</param>
	/// <param name="version">How many of the stream's events to load; the stream must hold at least that many.</param>
	/// <param name="cancellationToken">Abandons the load.</param>
	Task<TAggregate> GetByIdAsync<TAggregate>(Guid id, ICorrelatedMessage source, int version = int.MaxValue, CancellationToken cancellationToken = default) where TAggregate : AggregateRoot, IEventSource;

	/// <summary>Loads the aggregate armed with <paramref name="source"/>, or returns null when none lives at <paramref name="id"/>: the stream does not exist or was deleted.</summary>
	/// <inheritdoc cref="IRepositoryAsync.TryGetByIdAsync"/>
	/// <param name="id">The aggregate's id.</param>
	/// <param name="source">The message whose correlation the aggregate's new events carry.</param>
	/// <param name="version">How many of the stream's events to load; the stream must hold at least that many.</param>
	/// <param name="cancellationToken">Abandons the load.</param>
	Task<TAggregate?> TryGetByIdAsync<TAggregate>(Guid id, ICorrelatedMessage source, int version = int.MaxValue, CancellationToken cancellationToken = default) where TAggregate : AggregateRoot, IEventSource;

	/// <inheritdoc cref="IRepositoryAsync.SaveAsync"/>
	Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default);

	/// <summary>
	/// Persists the recorded events and leaves the aggregate armed with the same source, for a handler
	/// that writes more than once in one unit of work.
	/// </summary>
	/// <remarks>
	/// <see cref="SaveAsync"/> ends the unit of work by clearing the source. Use this for every write
	/// except the last, as with <see cref="ICorrelatedRepository.SaveAndContinue"/>.
	/// </remarks>
	/// <param name="aggregate">The aggregate whose recorded events to persist.</param>
	/// <param name="cancellationToken">Stops waiting for the save.</param>
	/// <returns>The aggregate's stream at the version it has after the write.</returns>
	/// <exception cref="WrongExpectedVersionException">The stream has moved on since the aggregate was loaded; this call wrote nothing.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<StreamCheckpoint> SaveAndContinueAsync(IEventSource aggregate, CancellationToken cancellationToken = default);

	/// <inheritdoc cref="IRepositoryAsync.DeleteAsync"/>
	Task DeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default);

	/// <inheritdoc cref="IRepositoryAsync.HardDeleteAsync"/>
	Task HardDeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default);
}
