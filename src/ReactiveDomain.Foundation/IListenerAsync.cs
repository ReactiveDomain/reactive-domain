namespace ReactiveDomain.Foundation;

/// <summary>A listener that can be started without holding a thread while the store answers.</summary>
/// <remarks>
/// Everything about a started listener is what <see cref="IListener"/> says; only starting differs. Prefer
/// these members over the <c>Start</c> overloads wherever the caller can await. A listener is started once,
/// by either.
/// </remarks>
public interface IListenerAsync : IListener {
	/// <summary>Awaited after each event is delivered and before the next is taken from the store.</summary>
	/// <remarks>
	/// <para>Return a task that is not complete to slow the store down until it is: this is how a consumer
	/// that queues what it is given keeps that queue bounded. Null, the default, never waits. Set it before
	/// starting. A listener started with a blocking <c>Start</c> ignores it.</para>
	/// <para>The token is cancelled when the listener is disposed.</para>
	/// </remarks>
	Func<CancellationToken, Task>? Pace { set; }

	/// <summary>Starts listening on a named stream.</summary>
	/// <remarks>
	/// <para>The task completes once the store has confirmed the subscription, or with
	/// <paramref name="waitUntilLive"/> once everything already in the stream has been delivered. Delivery can
	/// begin before it completes.</para>
	/// <para>A subscription the store drops is resumed after the last event delivered;
	/// <see cref="IListener.SubscriptionLost"/> faults if it cannot be.</para>
	/// <para>A start that throws before the store confirms the subscription leaves the listener ready to be
	/// started again. A throw from the wait for live leaves it started: cancelling ends only the wait, and a
	/// subscription lost while waiting is reported here as it is by <see cref="IListener.SubscriptionLost"/>.</para>
	/// </remarks>
	/// <param name="stream">The exact stream name.</param>
	/// <param name="checkpoint">The number of the last event already handled, or null to start from the stream's first.</param>
	/// <param name="waitUntilLive">Whether to complete only when the listener has caught up with the stream.</param>
	/// <param name="validateStream">Whether the stream must already exist.</param>
	/// <param name="cancellationToken">Abandons the start, or once the store has confirmed the subscription only the wait for live. To stop a started listener, dispose it.</param>
	/// <exception cref="ArgumentException"><paramref name="validateStream"/> was set and the stream does not exist.</exception>
	/// <exception cref="InvalidOperationException">The listener was already started, or the store refused the subscription.</exception>
	/// <exception cref="NotSupportedException">The listener's connection can only block.</exception>
	/// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled, or the listener was disposed.</exception>
	/// <exception cref="SubscriptionDroppedException">The subscription was lost while waiting for live.</exception>
	Task StartAsync(string stream, long? checkpoint = null, bool waitUntilLive = false, bool validateStream = false, CancellationToken cancellationToken = default);

	/// <summary>Starts listening on one aggregate's stream.</summary>
	/// <inheritdoc cref="StartAsync(string, long?, bool, bool, CancellationToken)"/>
	/// <typeparam name="TAggregate">The type of aggregate.</typeparam>
	/// <param name="id">The aggregate's id.</param>
	/// <param name="checkpoint">The number of the last event already handled, or null to start from the stream's first.</param>
	/// <param name="waitUntilLive">Whether to complete only when the listener has caught up with the stream.</param>
	/// <param name="validateStream">Whether the stream must already exist.</param>
	/// <param name="cancellationToken">Abandons the start, or once the store has confirmed the subscription only the wait for live. To stop a started listener, dispose it.</param>
	Task StartAsync<TAggregate>(Guid id, long? checkpoint = null, bool waitUntilLive = false, bool validateStream = false, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;

	/// <summary>Starts listening on the category stream of <typeparamref name="TAggregate"/>.</summary>
	/// <inheritdoc cref="StartAsync(string, long?, bool, bool, CancellationToken)"/>
	/// <typeparam name="TAggregate">The type of aggregate.</typeparam>
	/// <param name="checkpoint">The number of the last event already handled, or null to start from the stream's first.</param>
	/// <param name="waitUntilLive">Whether to complete only when the listener has caught up with the stream.</param>
	/// <param name="validateStream">Whether the stream must already exist.</param>
	/// <param name="cancellationToken">Abandons the start, or once the store has confirmed the subscription only the wait for live. To stop a started listener, dispose it.</param>
	Task StartAsync<TAggregate>(long? checkpoint = null, bool waitUntilLive = false, bool validateStream = false, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource;
}
