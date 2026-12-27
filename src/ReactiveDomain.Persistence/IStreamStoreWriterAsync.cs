namespace ReactiveDomain;

/// <summary>Appends to streams without holding a thread while the store answers.</summary>
/// <remarks>
/// The writing role of the asynchronous stream store surface, beside <see cref="IStreamStoreConsumerAsync"/>
/// and <see cref="IStreamStoreManagerAsync"/>. Choose it over
/// <see cref="IStreamStoreConnection.AppendToStream"/> wherever the caller can await; a connection that
/// can only block does not implement it.
/// </remarks>
public interface IStreamStoreWriterAsync {
	/// <summary>Appends <paramref name="events"/> to a stream if it is at <paramref name="expectedVersion"/>.</summary>
	/// <remarks>
	/// <para><paramref name="events"/> is enumerated once, before the returned task is handed back.</para>
	/// <para>Cancelling stops the wait, not necessarily the write: a cancelled append may or may not have
	/// been committed. Repeating it with the same <paramref name="expectedVersion"/> settles which, unless
	/// that is <see cref="ExpectedVersion.Any"/>.</para>
	/// </remarks>
	/// <param name="stream">The stream to append to.</param>
	/// <param name="expectedVersion">The version the stream must be at, or one of the <see cref="ExpectedVersion"/> values.</param>
	/// <param name="events">The events to append, in order.</param>
	/// <param name="cancellationToken">Stops waiting for the append.</param>
	/// <returns>The stream's new version and, when the store reports one, the write's <c>$all</c> position.</returns>
	/// <exception cref="WrongExpectedVersionException">The stream is not at <paramref name="expectedVersion"/>; nothing was written.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events, CancellationToken cancellationToken = default);
}
