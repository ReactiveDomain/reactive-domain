namespace ReactiveDomain.Foundation;

/// <summary>Loads and saves aggregates without holding a thread while the store answers.</summary>
/// <remarks>
/// The awaitable counterpart of <see cref="IRepository"/>; choose it wherever the caller can await.
/// Aggregates carry no trace of which one loaded them, so one loaded here can be saved there and the
/// reverse. An aggregate is not thread-safe: await each call before touching the instance again.
/// </remarks>
public interface IRepositoryAsync {
	/// <summary>Loads the aggregate at <paramref name="id"/>, by default at its latest version.</summary>
	/// <param name="id">The aggregate's id.</param>
	/// <param name="version">How many of the stream's events to load; the stream must hold at least that many.</param>
	/// <param name="cancellationToken">Abandons the load.</param>
	/// <exception cref="AggregateNotFoundException">No stream exists for <paramref name="id"/>.</exception>
	/// <exception cref="AggregateDeletedException">The aggregate's stream was deleted.</exception>
	/// <exception cref="AggregateVersionException">The stream does not reach <paramref name="version"/>.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<TAggregate> GetByIdAsync<TAggregate>(Guid id, int version = int.MaxValue, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;

	/// <summary>Loads the aggregate, or returns null when none lives at <paramref name="id"/>: the stream does not exist or was deleted.</summary>
	/// <remarks>
	/// Only those two outcomes are null. Anything else that stops the load — the store unreachable, an event
	/// that does not deserialize, a <paramref name="version"/> the stream does not reach, cancellation —
	/// throws as it does from <see cref="GetByIdAsync"/>, so an outage never reads as "does not exist".
	/// </remarks>
	/// <param name="id">The aggregate's id.</param>
	/// <param name="version">How many of the stream's events to load; the stream must hold at least that many.</param>
	/// <param name="cancellationToken">Abandons the load.</param>
	/// <exception cref="AggregateVersionException">The stream does not reach <paramref name="version"/>.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<TAggregate?> TryGetByIdAsync<TAggregate>(Guid id, int version = int.MaxValue, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;

	/// <summary>Appends the aggregate's recorded events to its stream and reports where the stream now stands.</summary>
	/// <remarks>
	/// <para>The checkpoint means what it does from <see cref="IRepository.Save"/>.</para>
	/// <para>Until the task completes, raising on the aggregate or saving it again throws
	/// <see cref="InvalidOperationException"/>. If the save throws, the events stay recorded and it can be
	/// retried.</para>
	/// <para>A cancelled save may or may not have reached the store. Saving again settles it: a save that
	/// had landed makes the second one throw <see cref="WrongExpectedVersionException"/>.</para>
	/// </remarks>
	/// <param name="aggregate">The aggregate whose recorded events to persist.</param>
	/// <param name="cancellationToken">Stops waiting for the save.</param>
	/// <returns>The aggregate's stream at the version it has after the save.</returns>
	/// <exception cref="WrongExpectedVersionException">The stream has moved on since the aggregate was loaded; nothing was written.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default);
}
