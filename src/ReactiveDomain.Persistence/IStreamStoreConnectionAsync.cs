namespace ReactiveDomain;

/// <summary>Reads, appends to, deletes and subscribes to streams without holding a thread while the store answers.</summary>
/// <remarks>
/// Choose this over the same calls on <see cref="IStreamStoreConnection"/> wherever the caller can await,
/// and always on a thread pool thread. One connection may offer both, so the two can be mixed over one
/// instance. A connection that can only block does not implement this interface.
/// </remarks>
public interface IStreamStoreConnectionAsync {
	/// <summary>Reads up to <paramref name="count"/> events, oldest to newest, from <paramref name="start"/>.</summary>
	/// <remarks>
	/// A stream that cannot be read because it is not there is reported by the slice, not by an exception:
	/// <see cref="StreamNotFoundSlice"/> when it does not exist, <see cref="StreamDeletedSlice"/> when the
	/// store reports it deleted. Any other failure to read throws.
	/// </remarks>
	/// <param name="stream">The stream to read from.</param>
	/// <param name="start">The event number to start from, inclusive.</param>
	/// <param name="count">The most events to read.</param>
	/// <param name="cancellationToken">Abandons the read.</param>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default);

	/// <summary>Reads up to <paramref name="count"/> events, newest to oldest, from <paramref name="start"/>.</summary>
	/// <remarks>As with <see cref="ReadStreamForwardAsync"/>, a missing stream is reported by the slice.</remarks>
	/// <param name="stream">The stream to read from.</param>
	/// <param name="start">The event number to start from, inclusive, or <see cref="StreamPosition.End"/> for the newest event.</param>
	/// <param name="count">The most events to read.</param>
	/// <param name="cancellationToken">Abandons the read.</param>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default);

	/// <summary>Appends <paramref name="events"/> to a stream if it is at <paramref name="expectedVersion"/>.</summary>
	/// <remarks>
	/// <para><paramref name="events"/> is enumerated once, before the returned task is handed back.</para>
	/// <para>Cancelling stops the wait, not necessarily the write: a cancelled append may or may not have
	/// been committed. Unless <paramref name="expectedVersion"/> is <see cref="ExpectedVersion.Any"/>,
	/// repeating it unchanged settles which. If it had been committed, a store that recognises the
	/// <see cref="EventData.EventId"/>s returns the original result, and any other throws
	/// <see cref="WrongExpectedVersionException"/>; neither writes the events twice.</para>
	/// </remarks>
	/// <param name="stream">The stream to append to.</param>
	/// <param name="expectedVersion">The version the stream must be at, or one of the <see cref="ExpectedVersion"/> values.</param>
	/// <param name="events">The events to append, in order.</param>
	/// <param name="cancellationToken">Stops waiting for the append.</param>
	/// <returns>The stream's new version and, when the store reports one, the write's <c>$all</c> position.</returns>
	/// <exception cref="WrongExpectedVersionException">The stream is not at <paramref name="expectedVersion"/>; this call wrote nothing.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events, CancellationToken cancellationToken = default);

	/// <summary>Deletes a stream that can be re-created by appending to it again.</summary>
	/// <remarks>
	/// Cancelling stops the wait, not necessarily the delete. Use <see cref="HardDeleteStreamAsync"/> to
	/// retire the stream's name for good.
	/// </remarks>
	/// <param name="stream">The stream to delete.</param>
	/// <param name="expectedVersion">The version the stream must be at, or one of the <see cref="ExpectedVersion"/> values.</param>
	/// <param name="cancellationToken">Stops waiting for the delete.</param>
	/// <exception cref="WrongExpectedVersionException">The stream is not at <paramref name="expectedVersion"/>; nothing was deleted.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default);

	/// <summary>Deletes a stream permanently; its name cannot be used again.</summary>
	/// <remarks>
	/// Cancelling stops the wait, not necessarily the delete. Use <see cref="DeleteStreamAsync"/> when the
	/// stream may be written again.
	/// </remarks>
	/// <param name="stream">The stream to delete.</param>
	/// <param name="expectedVersion">The version the stream must be at, or one of the <see cref="ExpectedVersion"/> values.</param>
	/// <param name="cancellationToken">Stops waiting for the delete.</param>
	/// <exception cref="WrongExpectedVersionException">The stream is not at <paramref name="expectedVersion"/>; nothing was deleted.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default);

	/// <summary>Subscribes to the events appended to a stream after the subscription is made.</summary>
	/// <remarks>
	/// <para>The task completes once the store has confirmed the subscription, so a handle is never returned
	/// for one that does not exist. Failing to subscribe is reported by the task alone; from then on the end
	/// of the subscription, whoever ends it, is reported once to <paramref name="subscriptionDropped"/>.</para>
	/// <para>Events are delivered one at a time, in order. The next is not taken from the store until the
	/// task <paramref name="eventAppeared"/> returned completes, so a slow handler slows the store down
	/// rather than filling memory. A handler that throws ends the subscription.</para>
	/// <para>Callbacks run on thread pool threads and may start before this method's task completes. The
	/// token handed to <paramref name="eventAppeared"/> is cancelled when the handle is disposed; a delivery
	/// already running may finish after <see cref="IDisposable.Dispose"/> returns.</para>
	/// </remarks>
	/// <param name="stream">The stream to subscribe to. It need not exist yet.</param>
	/// <param name="eventAppeared">Handles one event.</param>
	/// <param name="subscriptionDropped">Told why the subscription ended, and the error if there was one.</param>
	/// <param name="cancellationToken">Abandons subscribing. Once subscribed it has no effect; dispose the handle.</param>
	/// <returns>A handle that ends the subscription when disposed.</returns>
	/// <exception cref="InvalidOperationException">The store refused the subscription or could not be reached.</exception>
	/// <exception cref="TimeoutException">The store did not confirm the subscription in time.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<IDisposable> SubscribeToStreamAsync(
		string stream,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default);

	/// <summary>Subscribes to a stream from a checkpoint: its later events first, then new ones as they are appended.</summary>
	/// <inheritdoc cref="SubscribeToStreamAsync"/>
	/// <param name="stream">The stream to subscribe to. It need not exist yet.</param>
	/// <param name="lastCheckpoint">The number of the last event already handled, or null to start from the stream's first.</param>
	/// <param name="eventAppeared">Handles one event.</param>
	/// <param name="liveProcessingStarted">Called once, after the last event that was already in the stream has been handled.</param>
	/// <param name="subscriptionDropped">Told why the subscription ended, and the error if there was one.</param>
	/// <param name="cancellationToken">Abandons subscribing. Once subscribed it has no effect; dispose the handle.</param>
	Task<IDisposable> SubscribeToStreamFromAsync(
		string stream,
		long? lastCheckpoint,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default);

	/// <summary>Subscribes to every event written to the store after the subscription is made.</summary>
	/// <inheritdoc cref="SubscribeToStreamAsync"/>
	/// <param name="eventAppeared">Handles one event.</param>
	/// <param name="subscriptionDropped">Told why the subscription ended, and the error if there was one.</param>
	/// <param name="resolveLinkTos">Whether a link is delivered as the event it points to.</param>
	/// <param name="cancellationToken">Abandons subscribing. Once subscribed it has no effect; dispose the handle.</param>
	Task<IDisposable> SubscribeToAllAsync(
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		bool resolveLinkTos = true,
		CancellationToken cancellationToken = default);

	/// <summary>Subscribes to the whole store from a position: later events first, then new ones as they are written.</summary>
	/// <inheritdoc cref="SubscribeToStreamAsync"/>
	/// <param name="from">The position of the last event already handled, or <see cref="Position.Start"/>.</param>
	/// <param name="eventAppeared">Handles one event.</param>
	/// <param name="liveProcessingStarted">Called once, after the last event that was already in the store has been handled.</param>
	/// <param name="subscriptionDropped">Told why the subscription ended, and the error if there was one.</param>
	/// <param name="resolveLinkTos">Whether a link is delivered as the event it points to.</param>
	/// <param name="cancellationToken">Abandons subscribing. Once subscribed it has no effect; dispose the handle.</param>
	Task<IDisposable> SubscribeToAllFromAsync(
		Position from,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		bool resolveLinkTos = true,
		CancellationToken cancellationToken = default);

	/// <summary>Subscribes to the whole store from a position, with the store sending only the events that match a filter.</summary>
	/// <inheritdoc cref="SubscribeToStreamAsync"/>
	/// <param name="from">The position of the last event already handled, or <see cref="Position.Start"/>.</param>
	/// <param name="eventAppeared">Handles one event.</param>
	/// <param name="filter">Which events to send, or null for all of them, system events and links included.</param>
	/// <param name="liveProcessingStarted">Called once, after the last event that was already in the store has been handled.</param>
	/// <param name="checkpointReached">Told now and then how far the store has looked, so a caller can resume past a long run of events that did not match.</param>
	/// <param name="subscriptionDropped">Told why the subscription ended, and the error if there was one.</param>
	/// <param name="resolveLinkTos">Whether a link is delivered as the event it points to.</param>
	/// <param name="cancellationToken">Abandons subscribing. Once subscribed it has no effect; dispose the handle.</param>
	Task<IDisposable> SubscribeToAllFilteredAsync(
		Position from,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		StreamStoreEventFilter? filter,
		Action? liveProcessingStarted = null,
		Action<Position>? checkpointReached = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		bool resolveLinkTos = false,
		CancellationToken cancellationToken = default);
}
