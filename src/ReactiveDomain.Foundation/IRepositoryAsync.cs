namespace ReactiveDomain.Foundation;

/// <summary>Loads, saves and deletes aggregates without holding a thread while the store answers.</summary>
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
	/// <see cref="InvalidOperationException"/>.</para>
	/// <para>A save that throws may still have been written, if the connection was lost or the save cancelled before the
	/// store answered. The events stay recorded, so save the same instance again, before raising anything
	/// more. KurrentDB recognises a repeated write and the save completes as if the first had, with the
	/// events in the stream once. A repeat that overtakes a write still in flight can itself throw a
	/// timeout; repeat it again.</para>
	/// <para>If the first save was written, the second throws <see cref="WrongExpectedVersionException"/>
	/// when more events were raised in between, or when the store cannot recognise a repeated write.
	/// Reload the aggregate to see what the stream holds.</para>
	/// </remarks>
	/// <param name="aggregate">The aggregate whose recorded events to persist.</param>
	/// <param name="cancellationToken">Stops waiting for the save.</param>
	/// <returns>The aggregate's stream at the version it has after the save.</returns>
	/// <exception cref="WrongExpectedVersionException">The stream has moved on since the aggregate was loaded; this call wrote nothing.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default);

	/// <summary>Brings an aggregate already in hand up to date with the events saved since it was loaded.</summary>
	/// <remarks>
	/// <para>The instance is changed in place, a page of events at a time. An update that throws part way
	/// leaves it at the version it had reached, from which it can be updated again.</para>
	/// <para>Save or discard what the aggregate has recorded first. Unsaved events stay recorded, and the next
	/// save then succeeds although they were decided on without the events this brought in.</para>
	/// </remarks>
	/// <param name="aggregate">The aggregate to update.</param>
	/// <param name="version">How many of the stream's events the aggregate is to hold; the stream must have at least that many.</param>
	/// <param name="cancellationToken">Abandons the update.</param>
	/// <exception cref="ArgumentNullException"><paramref name="aggregate"/> is null or has no id.</exception>
	/// <exception cref="InvalidOperationException"><paramref name="version"/> is not positive or is behind the aggregate.</exception>
	/// <exception cref="AggregateNotFoundException">The aggregate has no stream.</exception>
	/// <exception cref="AggregateDeletedException">The aggregate's stream was deleted.</exception>
	/// <exception cref="AggregateVersionException">The stream does not reach <paramref name="version"/>.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task UpdateAsync<TAggregate>(TAggregate aggregate, int version = int.MaxValue, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;

	/// <summary>Deletes the aggregate's stream; its id can be used again.</summary>
	/// <remarks>
	/// Events recorded on the aggregate and not saved are ignored. A delete that throws may still have been
	/// done, if the connection was lost or the delete cancelled before the store answered.
	/// </remarks>
	/// <param name="aggregate">The aggregate to delete, at the version it was loaded or saved at.</param>
	/// <param name="cancellationToken">Stops waiting for the delete.</param>
	/// <exception cref="WrongExpectedVersionException">The stream has moved on since the aggregate was loaded; nothing was deleted.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task DeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default);

	/// <summary>Deletes the aggregate's stream for good; nothing can be saved at its id again.</summary>
	/// <inheritdoc cref="DeleteAsync"/>
	Task HardDeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default);
}
