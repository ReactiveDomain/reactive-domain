namespace ReactiveDomain;

/// <summary>Deletes streams without holding a thread while the store answers.</summary>
/// <remarks>
/// The management role of the asynchronous stream store surface, beside
/// <see cref="IStreamStoreConsumerAsync"/> and <see cref="IStreamStoreWriterAsync"/>. A connection that
/// can only block does not implement it.
/// </remarks>
public interface IStreamStoreManagerAsync {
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
