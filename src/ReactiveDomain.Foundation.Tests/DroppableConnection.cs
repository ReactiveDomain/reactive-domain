using System.Collections.Concurrent;
using System.Reactive;
using ReactiveDomain.EventStore;
using ReactiveDomain.Testing.EventStore;

namespace ReactiveDomain.Foundation.Tests;

/// <summary>
/// A connection to the shared in-process store that stands in for one losing its link to it: a test
/// can end every live subscription (<see cref="DropSubscriptions"/>), make the next catch-up
/// subscribe fail (<see cref="RemainingSuccessfulSubscribes"/>), or have the store drop a
/// subscription it just confirmed (<see cref="ImmediateDropsOnSubscribe"/>). Reads and appends pass
/// straight through.
/// </summary>
internal sealed class DroppableConnection : IStreamStoreConnection, IStreamStoreConnectionAsync {
	private readonly GrpcConnectionWrapper _inner;
	private readonly ConcurrentDictionary<TrackedSubscription, byte> _live = new();

	public DroppableConnection(string name) {
		_inner = StreamStoreTestHost.CreateConnection(name);
	}

	/// <summary>Remaining catch-up subscribes that succeed. Zero makes the next one throw.</summary>
	public int RemainingSuccessfulSubscribes { get; set; } = int.MaxValue;

	/// <summary>
	/// How many subscriptions are dropped during the subscribe call that creates them, before it
	/// returns. Counts down; zero leaves the subscription live.
	/// </summary>
	public int ImmediateDropsOnSubscribe { get; set; }

	/// <summary>Ends every live subscription, as a store losing its connection would.</summary>
	public void DropSubscriptions(
		SubscriptionDropReason reason = SubscriptionDropReason.ConnectionClosed,
		Exception? error = null) {
		foreach (var subscription in _live.Keys) {
			subscription.Drop(reason, error);
		}
	}

	private void GateCatchUpSubscribe() {
		if (RemainingSuccessfulSubscribes <= 0) {
			throw new IOException("SubscribeToStreamFrom failed");
		}
		if (RemainingSuccessfulSubscribes != int.MaxValue) {
			RemainingSuccessfulSubscribes--;
		}
	}

	private TrackedSubscription Open(Action<SubscriptionDropReason, Exception?>? subscriptionDropped,
		Func<Action<SubscriptionDropReason, Exception?>, IDisposable> subscribe) {
		var tracked = new TrackedSubscription(this, subscriptionDropped);
		_live[tracked] = 0;
		tracked.Inner = subscribe(tracked.OnInnerDropped);
		if (ImmediateDropsOnSubscribe > 0) {
			ImmediateDropsOnSubscribe--;
			tracked.Drop(SubscriptionDropReason.ConnectionClosed, new IOException("Subscribe dropped immediately"));
		}
		return tracked;
	}

	private async Task<IDisposable> OpenAsync(Action<SubscriptionDropReason, Exception?>? subscriptionDropped,
		Func<Action<SubscriptionDropReason, Exception?>, Task<IDisposable>> subscribe) {
		var tracked = new TrackedSubscription(this, subscriptionDropped);
		_live[tracked] = 0;
		tracked.Inner = await subscribe(tracked.OnInnerDropped);
		if (ImmediateDropsOnSubscribe > 0) {
			ImmediateDropsOnSubscribe--;
			tracked.Drop(SubscriptionDropReason.ConnectionClosed, new IOException("Subscribe dropped immediately"));
		}
		return tracked;
	}

	// Exactly one terminal notification reaches the caller's subscriptionDropped: a forced drop
	// swallows the UserInitiated that disposing the inner pump raises; any real drop forwards as-is.
	private sealed class TrackedSubscription(DroppableConnection owner,
		Action<SubscriptionDropReason, Exception?>? dropped) : IDisposable {
		private const int Live = 0, Forced = 1, Ended = 2;
		private int _settled = Live;
		public IDisposable? Inner;

		public void Drop(SubscriptionDropReason reason, Exception? error) {
			if (Interlocked.CompareExchange(ref _settled, Forced, Live) != Live) {
				return;
			}
			owner._live.TryRemove(this, out _);
			Inner?.Dispose();
			dropped?.Invoke(reason, error);
		}

		public void OnInnerDropped(SubscriptionDropReason reason, Exception? error) {
			if (Interlocked.CompareExchange(ref _settled, Ended, Live) != Live) {
				return;
			}
			owner._live.TryRemove(this, out _);
			dropped?.Invoke(reason, error);
		}

		public void Dispose() {
			owner._live.TryRemove(this, out _);
			Inner?.Dispose();
		}
	}

	public string ConnectionName => _inner.ConnectionName;
	public void Connect() => _inner.Connect();
	public void Close() => _inner.Close();
	public void Dispose() => _inner.Dispose();

	public WriteResult AppendToStream(string stream, long expectedVersion, UserCredentials? credentials = null,
		params EventData[] events) => _inner.AppendToStream(stream, expectedVersion, credentials, events);
	public Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events,
		CancellationToken cancellationToken = default) =>
		_inner.AppendToStreamAsync(stream, expectedVersion, events, cancellationToken);

	public StreamEventsSlice? ReadStreamForward(string stream, long start, long count,
		UserCredentials? credentials = null) => _inner.ReadStreamForward(stream, start, count, credentials);
	public Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count,
		CancellationToken cancellationToken = default) =>
		_inner.ReadStreamForwardAsync(stream, start, count, cancellationToken);
	public StreamEventsSlice? ReadStreamBackward(string stream, long start, long count,
		UserCredentials? credentials = null) => _inner.ReadStreamBackward(stream, start, count, credentials);
	public Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count,
		CancellationToken cancellationToken = default) =>
		_inner.ReadStreamBackwardAsync(stream, start, count, cancellationToken);

	public IDisposable SubscribeToStream(string stream, Action<RecordedEvent> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) =>
		Open(subscriptionDropped, onDropped =>
			_inner.SubscribeToStream(stream, eventAppeared, onDropped, credentials));

	public IDisposable SubscribeToStreamFrom(string stream, long? lastCheckpoint,
		CatchUpSubscriptionSettings? settings, Action<RecordedEvent> eventAppeared,
		Action<Unit>? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) {
		GateCatchUpSubscribe();
		return Open(subscriptionDropped, onDropped =>
			_inner.SubscribeToStreamFrom(stream, lastCheckpoint, settings, eventAppeared, liveProcessingStarted,
				onDropped, credentials));
	}

	public IDisposable SubscribeToAll(Action<RecordedEvent> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null,
		bool resolveLinkTos = true) =>
		Open(subscriptionDropped, onDropped =>
			_inner.SubscribeToAll(eventAppeared, onDropped, credentials, resolveLinkTos));

	public IDisposable SubscribeToAllFrom(Position from, Action<RecordedEvent> eventAppeared,
		CatchUpSubscriptionSettings? settings = null, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null,
		bool resolveLinkTos = true) =>
		Open(subscriptionDropped, onDropped =>
			_inner.SubscribeToAllFrom(from, eventAppeared, settings, liveProcessingStarted, onDropped, credentials,
				resolveLinkTos));

	public Task<IDisposable> SubscribeToStreamAsync(string stream,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default) =>
		OpenAsync(subscriptionDropped, onDropped =>
			_inner.SubscribeToStreamAsync(stream, eventAppeared, onDropped, cancellationToken));

	public Task<IDisposable> SubscribeToStreamFromAsync(string stream, long? lastCheckpoint,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default) {
		GateCatchUpSubscribe();
		return OpenAsync(subscriptionDropped, onDropped =>
			_inner.SubscribeToStreamFromAsync(stream, lastCheckpoint, eventAppeared, liveProcessingStarted,
				onDropped, cancellationToken));
	}

	public Task<IDisposable> SubscribeToAllAsync(Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true,
		CancellationToken cancellationToken = default) =>
		OpenAsync(subscriptionDropped, onDropped =>
			_inner.SubscribeToAllAsync(eventAppeared, onDropped, resolveLinkTos, cancellationToken));

	public Task<IDisposable> SubscribeToAllFromAsync(Position from,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true,
		CancellationToken cancellationToken = default) =>
		OpenAsync(subscriptionDropped, onDropped =>
			_inner.SubscribeToAllFromAsync(from, eventAppeared, liveProcessingStarted, onDropped, resolveLinkTos,
				cancellationToken));

	public Task<IDisposable> SubscribeToAllFilteredAsync(Position from,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared, StreamStoreEventFilter? filter,
		Action? liveProcessingStarted = null, Action<Position>? checkpointReached = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false,
		CancellationToken cancellationToken = default) =>
		OpenAsync(subscriptionDropped, onDropped =>
			_inner.SubscribeToAllFilteredAsync(from, eventAppeared, filter, liveProcessingStarted, checkpointReached,
				onDropped, resolveLinkTos, cancellationToken));

	public void DeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) =>
		_inner.DeleteStream(stream, expectedVersion, credentials);
	public Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		_inner.DeleteStreamAsync(stream, expectedVersion, cancellationToken);
	public void HardDeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) =>
		_inner.HardDeleteStream(stream, expectedVersion, credentials);
	public Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		_inner.HardDeleteStreamAsync(stream, expectedVersion, cancellationToken);
}
