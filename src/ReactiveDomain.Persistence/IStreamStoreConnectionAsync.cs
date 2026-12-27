namespace ReactiveDomain;

/// <summary>Reads, appends to and deletes streams without holding a thread while the store answers.</summary>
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
}
