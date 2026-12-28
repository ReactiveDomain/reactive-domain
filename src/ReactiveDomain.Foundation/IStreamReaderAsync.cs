namespace ReactiveDomain.Foundation;

/// <summary>A reader that can read a stream without holding a thread while the store answers.</summary>
/// <remarks>Prefer these members over the <c>Read</c> overloads wherever the caller can await.</remarks>
public interface IStreamReaderAsync : IStreamReader {
	/// <summary>Awaited after each event is handed over and before the next one is.</summary>
	/// <remarks>
	/// Return a task that is not complete to hold the read until it is. Null, the default, never waits. The
	/// token is the one the read was given. A blocking <c>Read</c> ignores this.
	/// </remarks>
	Func<CancellationToken, Task>? Pace { set; }

	/// <summary>Reads a named stream, handing each event to the reader's handle in order.</summary>
	/// <remarks>
	/// The task completes when the last event has been handed over, which for a handle that queues is not when
	/// it has been handled. A store that cannot be read throws; only a stream that is not there gives false.
	/// </remarks>
	/// <param name="stream">The exact stream name.</param>
	/// <param name="checkpoint">The number of the last event already handled; reading starts with the next.</param>
	/// <param name="count">The most events to read, or null for all of them.</param>
	/// <param name="readBackwards">Whether to read from the newest event to the oldest.</param>
	/// <param name="cancellationToken">Abandons the read.</param>
	/// <returns>Whether any events were read.</returns>
	/// <exception cref="NotSupportedException">The reader's connection can only block.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
	Task<bool> ReadAsync(string stream, long? checkpoint = null, long? count = null, bool readBackwards = false, CancellationToken cancellationToken = default);

	/// <summary>Reads the projected stream of one event type.</summary>
	/// <inheritdoc cref="ReadAsync(string, long?, long?, bool, CancellationToken)"/>
	/// <param name="tMessage">The message type whose stream to read.</param>
	/// <param name="checkpoint">The number of the last event already handled; reading starts with the next.</param>
	/// <param name="count">The most events to read, or null for all of them.</param>
	/// <param name="readBackwards">Whether to read from the newest event to the oldest.</param>
	/// <param name="cancellationToken">Abandons the read.</param>
	/// <exception cref="ArgumentException"><paramref name="tMessage"/> is not a message type.</exception>
	Task<bool> ReadAsync(Type tMessage, long? checkpoint = null, long? count = null, bool readBackwards = false, CancellationToken cancellationToken = default);

	/// <summary>Reads one aggregate's stream.</summary>
	/// <inheritdoc cref="ReadAsync(string, long?, long?, bool, CancellationToken)"/>
	/// <typeparam name="TAggregate">The type of aggregate.</typeparam>
	/// <param name="id">The aggregate's id.</param>
	/// <param name="checkpoint">The number of the last event already handled; reading starts with the next.</param>
	/// <param name="count">The most events to read, or null for all of them.</param>
	/// <param name="readBackwards">Whether to read from the newest event to the oldest.</param>
	/// <param name="cancellationToken">Abandons the read.</param>
	Task<bool> ReadAsync<TAggregate>(Guid id, long? checkpoint = null, long? count = null, bool readBackwards = false, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;

	/// <summary>Reads the category stream of <typeparamref name="TAggregate"/>.</summary>
	/// <inheritdoc cref="ReadAsync(string, long?, long?, bool, CancellationToken)"/>
	/// <typeparam name="TAggregate">The type of aggregate.</typeparam>
	/// <param name="checkpoint">The number of the last event already handled; reading starts with the next.</param>
	/// <param name="count">The most events to read, or null for all of them.</param>
	/// <param name="readBackwards">Whether to read from the newest event to the oldest.</param>
	/// <param name="cancellationToken">Abandons the read.</param>
	Task<bool> ReadAsync<TAggregate>(long? checkpoint = null, long? count = null, bool readBackwards = false, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;
}
