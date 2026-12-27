namespace ReactiveDomain;

/// <summary>Reads streams without holding a thread while the store answers.</summary>
/// <remarks>
/// <para>The consuming role of the asynchronous stream store surface; <see cref="IStreamStoreWriterAsync"/>
/// appends and <see cref="IStreamStoreManagerAsync"/> deletes. A component asks for the roles it needs.</para>
/// <para>Choose this over the reads on <see cref="IStreamStoreConnection"/> wherever the caller can await,
/// and always on a thread pool thread. A connection may offer both, so the two can be mixed over one
/// instance. A connection that can only block does not implement this interface.</para>
/// </remarks>
public interface IStreamStoreConsumerAsync {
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
}
