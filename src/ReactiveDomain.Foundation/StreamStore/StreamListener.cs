using System.Reactive;
using ReactiveDomain.Logging;
using ReactiveDomain.Messaging;
using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Util;

// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>
/// StreamListener
/// This class wraps a StreamStoreSubscription and is primarily used in the building of read models. 
/// The Raw events returned from the Stream will be unwrapped using the provided serializer and
/// consumers can subscribe to event notifications via the exposed EventStream.
///</summary>
/// <remarks>
/// N.B. The callbacks on the EventStream subscriptions will use the thread pool threads from the
/// Subscription and are not guaranteed to complete in order, especially if handlers require variable
/// amounts of time to complete processing. This can cause out of order events to be seen in the read model.
/// If event ordering is required use the QueuedListener or a QueuedHandler to dequeue the events in order.
/// </remarks> 
public class StreamListener : IListenerAsync {
	protected readonly string ListenerName;
	protected readonly InMemoryBus Bus;
	private IDisposable? _subscription;
	private bool _started;
	private readonly IStreamNameBuilder _streamNameBuilder;
	protected readonly IEventSerializer Serializer;
	private readonly Action<Unit>? _liveProcessingStarted;
	private readonly Action<SubscriptionDropReason, Exception?>? _subscriptionDropped;
	private static readonly ILogger Log = LogManager.GetLogger("ReactiveDomain");
	private const int MaxReconnects = 3;
	private int _replacing;
	private volatile Exception? _replaceFailed;
	private readonly TaskCompletionSource _subscriptionLost =
		new(TaskCreationOptions.RunContinuationsAsynchronously);

	/// <inheritdoc cref="IListener.SubscriptionLost"/>
	public Task SubscriptionLost => _subscriptionLost.Task;
	private readonly object _startLock = new();
	private readonly ManualResetEventSlim _liveLock = new();
	public bool IsLive => _liveLock.IsSet;
	public ISubscriber EventStream => Bus;
	private readonly IStreamStoreConnection _streamStoreConnection;
	protected long StreamPosition;
	public long Position => StreamPosition;

	private readonly object _checkpointLock = new();
	private Position? _allPosition;

	// False while StreamPosition still holds its seed rather than a version anything reached: a
	// listener started on a stream with no events on it. Zero cannot say that — see
	// StreamCheckpoint.Version.
	private bool _versioned;

	/// <inheritdoc cref="IListener.Checkpoint"/>
	public StreamCheckpoint? Checkpoint {
		get {
			lock (_checkpointLock) {
				// Named only once Start has run. Before that there is no stream to report, and the
				// version and position hold seed values that belong to nothing yet.
				return string.IsNullOrEmpty(StreamName)
					? null
					: new StreamCheckpoint(
						StreamName,
						_versioned ? Interlocked.Read(ref StreamPosition) : null,
						_allPosition);
			}
		}
	}

	/// <summary>
	/// Records how far this listener has delivered. Both clocks come from one event and are written
	/// under one lock, so a reader cannot see a version from one event beside a position from another.
	/// </summary>
	/// <remarks>
	/// <para>Call this <b>after</b> handing the event on, never before: until the publish returns, the
	/// event is in no queue, and a checkpoint naming it would claim an event nothing downstream can
	/// still reach.</para>
	/// <para>The position is assigned unconditionally, so a store that stops reporting positions leaves
	/// this null rather than stale — it belongs to the last event delivered, not to the last one that
	/// happened to carry one.</para>
	/// </remarks>
	/// <param name="recordedEvent">The event just delivered.</param>
	protected void RecordDelivered(RecordedEvent recordedEvent) {
		lock (_checkpointLock) {
			Interlocked.Exchange(ref StreamPosition, recordedEvent.EventNumber);
			_allPosition = recordedEvent.Position;
			_versioned = true;
		}
	}

	/// <inheritdoc cref="IListener.SeedAllPosition"/>
	public void SeedAllPosition(Position? position) {
		lock (_checkpointLock) { _allPosition = position; }
	}

	/// <summary>
	/// Serializes publishing an event with recording it. The store already delivers to one
	/// subscription sequentially, so in the steady state this is uncontended: it exists so that a
	/// holder can be sure no delivery is caught between its publish and its record, where the
	/// checkpoint does not yet name an event a subscriber already has.
	/// </summary>
	protected readonly object DeliveryLock = new();

	// Guarded by DeliveryLock, the lock every delivery already holds, so a subscribe cannot land
	// between a publish and its pairing.
	private readonly List<Action<IMessage, StreamCheckpoint?>> _deliverySubscribers = [];

	/// <inheritdoc cref="IListener.SubscribeToDelivery"/>
	public IDisposable SubscribeToDelivery(Action<IMessage, StreamCheckpoint?> handler) {
		Ensure.NotNull(handler, nameof(handler));
		lock (DeliveryLock) {
			_deliverySubscribers.Add(handler);
		}
		return new Disposer(() => {
			lock (DeliveryLock) {
				_deliverySubscribers.Remove(handler);
			}
			return Unit.Default;
		});
	}

	/// <summary>
	/// Hands a message to <see cref="EventStream"/> and to every delivery subscriber, paired with
	/// <paramref name="checkpoint"/>. Call under <see cref="DeliveryLock"/>, before recording.
	/// </summary>
	protected void Deliver(IMessage message, StreamCheckpoint? checkpoint) {
		Bus.Publish(message);
		foreach (var subscriber in _deliverySubscribers) {
			subscriber(message, checkpoint);
		}
		if (message is StreamStoreMsgs.CatchupSubscriptionBecameLive)
			_liveDelivered.TrySetResult();
	}

	/// <summary>The checkpoint this listener stands at once <paramref name="recordedEvent"/> is delivered.</summary>
	protected StreamCheckpoint CheckpointOf(RecordedEvent recordedEvent) =>
		new(StreamName, recordedEvent.EventNumber, recordedEvent.Position);

	/// <inheritdoc cref="IListener.HoldDelivery"/>
	public IDisposable HoldDelivery() => new DeliveryHold(this);

	/// <summary>A held delivery lock, released once, by the thread that took it.</summary>
	/// <remarks>
	/// Deliberately not a <see cref="Disposer"/>. That swallows whatever its dispose function throws,
	/// so a release from the wrong thread would report success and leave delivery held for the life of
	/// the listener — the one failure here that nothing downstream could detect.
	/// </remarks>
	private sealed class DeliveryHold : IDisposable {
		private readonly object _lock;
		private readonly int _heldBy = Environment.CurrentManagedThreadId;
		private bool _released;

		public DeliveryHold(StreamListener listener) {
			_lock = listener.DeliveryLock;
			Monitor.Enter(_lock);
		}

		public void Dispose() {
			if (_released)
				return;
			if (Environment.CurrentManagedThreadId != _heldBy) {
				throw new SynchronizationLockException(
					$"A delivery hold must be released by the thread that took it ({_heldBy}), and this is " +
					$"thread {Environment.CurrentManagedThreadId}. The hold is still held.");
			}
			// Flagged after the release, so a throw leaves the hold usable rather than spent.
			Monitor.Exit(_lock);
			_released = true;
		}
	}
	public string StreamName { get; private set; } = string.Empty;
	public CatchUpSubscriptionSettings Settings { get; set; }

	/// <summary>
	/// For listening to generic streams 
	/// </summary>
	/// <param name="listenerName">The name of the listener. Useful for disambiguation when debugging.</param>
	/// <param name="streamStoreConnection">The event store to subscribe to.</param>
	/// <param name="streamNameBuilder">The source for correct stream names based on aggregates and events.</param>
	/// <param name="serializer">The event serializer.</param>
	/// <param name="busName">The name to use for the internal bus (helpful in debugging).</param>
	/// <param name="liveProcessingStarted"></param>
	/// <param name="subscriptionDropped"></param>
	public StreamListener(
		string listenerName,
		IStreamStoreConnection streamStoreConnection,
		IStreamNameBuilder streamNameBuilder,
		IEventSerializer serializer,
		string? busName = null,
		Action<Unit>? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null) {
		Bus = new InMemoryBus(busName ?? "Stream Listener");
		_streamStoreConnection = streamStoreConnection ?? throw new ArgumentNullException(nameof(streamStoreConnection));
		Settings = CatchUpSubscriptionSettings.Default;
		ListenerName = listenerName;
		_streamNameBuilder = streamNameBuilder;
		Serializer = serializer;
		_liveProcessingStarted = liveProcessingStarted;
		_subscriptionDropped = subscriptionDropped;
	}

	/// <summary>
	/// Event Stream Listener
	/// i.e. $et-[MessageType]
	/// </summary>
	/// <param name="tMessage">The type of the message to listen to.</param>
	/// <param name="checkpoint">An optional checkpoint to start from.</param>
	/// <param name="blockUntilLive">If true, does not return until the subscription has read all pre-existing
	/// events and converted to listening for new ones.</param>
	/// <param name="validateStream">If true, requires validating the stream name before starting.</param>
	/// <param name="cancelWaitToken">Cancellation token to cancel waiting if blockUntilLive is true.</param>
	public void Start(
		Type tMessage,
		long? checkpoint = null,
		bool blockUntilLive = false,
		bool validateStream = false,
		CancellationToken cancelWaitToken = default) {
		if (!tMessage.IsSubclassOf(typeof(Event))) {
			throw new ArgumentException("type must derive from ReactiveDomain.Messaging.Event", nameof(tMessage));
		}
		Start(
			_streamNameBuilder.GenerateForEventType(tMessage.Name),
			checkpoint,
			blockUntilLive,
			validateStream,
			cancelWaitToken);
	}

	/// <summary>
	/// Category Stream Listener
	/// i.e. $ce-[AggregateType]
	/// </summary>
	/// <typeparam name="TAggregate">The Aggregate type used to generate the stream name.</typeparam>
	/// <param name="checkpoint">An optional checkpoint to start from.</param>
	/// <param name="blockUntilLive">If true, does not return until the subscription has read all pre-existing
	/// events and converted to listening for new ones.</param>
	/// <param name="validateStream">If true, requires validating the stream name before starting.</param>
	/// <param name="cancelWaitToken">Cancellation token to cancel waiting if blockUntilLive is true.</param>
	public void Start<TAggregate>(
		long? checkpoint = null,
		bool blockUntilLive = false,
		bool validateStream = false,
		CancellationToken cancelWaitToken = default) where TAggregate : class, IEventSource {

		Start(
			_streamNameBuilder.GenerateForCategory(typeof(TAggregate)),
			checkpoint,
			blockUntilLive,
			validateStream,
			cancelWaitToken);
	}

	/// <summary>
	/// Aggregate Stream listener
	/// i.e. [AggregateType]-[id]
	/// </summary>
	/// <typeparam name="TAggregate">The Aggregate type used to generate the stream name.</typeparam>
	/// <param name="id">The ID of the aggregate to listen to.</param>
	/// <param name="checkpoint">An optional checkpoint to start from.</param>
	/// <param name="blockUntilLive">If true, does not return until the subscription has read all pre-existing
	/// events and converted to listening for new ones.</param>
	/// <param name="validateStream">If true, requires validating the stream name before starting.</param>
	/// <param name="cancelWaitToken">Cancellation token to cancel waiting if blockUntilLive is true.</param>
	public void Start<TAggregate>(
		Guid id,
		long? checkpoint = null,
		bool blockUntilLive = false,
		bool validateStream = false,
		CancellationToken cancelWaitToken = default) where TAggregate : class, IEventSource {
		Start(
			_streamNameBuilder.GenerateForAggregate(typeof(TAggregate), id),
			checkpoint,
			blockUntilLive,
			validateStream,
			cancelWaitToken);
	}

	/// <summary>
	/// Custom Stream name
	/// i.e. [StreamName]
	/// </summary>
	/// <param name="streamName">The name of the stream to listen to.</param>
	/// <param name="checkpoint">An optional checkpoint to start from.</param>
	/// <param name="blockUntilLive">If true, does not return until the subscription has read all pre-existing
	/// events and converted to listening for new ones.</param>
	/// <param name="validateStream">If true, requires validating the stream name before starting.</param>
	/// <param name="cancelWaitToken">Cancellation token to cancel waiting if blockUntilLive is true.</param>
	public virtual void Start(
		string streamName,
		long? checkpoint = null,
		bool blockUntilLive = false,
		bool validateStream = false,
		CancellationToken cancelWaitToken = default) {
		_liveLock.Reset();
		lock (_startLock) {
			if (_started)
				throw new InvalidOperationException("Listener already started.");
			if (validateStream && !ValidateStreamName(streamName))
				throw new ArgumentException("Stream not found.", streamName);
			// Not named here: SubscribeToStreamFrom names it under the checkpoint lock, together with
			// the version it goes with. Naming it first publishes a listener that reports no version
			// for a stream being resumed at a real one.
			_subscription =
				SubscribeToStreamFrom(
					streamName,
					checkpoint,
					eventAppeared: GotEvent,
					liveProcessingStarted: BecameLive);
			_started = true;
		}
		if (blockUntilLive) {
			_liveLock.Wait(cancelWaitToken);
		}
	}

	#region Starting without blocking

	private readonly CancellationTokenSource _stopping = new();
	// Completed by Deliver, so for a queued listener not until its own queue has reached the transition.
	private readonly TaskCompletionSource _liveDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private volatile bool _becameLive;
	private volatile bool _progressed;

	/// <inheritdoc/>
	public Func<CancellationToken, Task>? Pace { private get; set; }

	/// <summary>Starts listening on the projected stream of one event type.</summary>
	/// <inheritdoc cref="StartAsync(string, long?, bool, bool, CancellationToken)"/>
	/// <param name="tMessage">The event type whose stream to listen to.</param>
	/// <param name="checkpoint">The number of the last event already handled, or null to start from the stream's first.</param>
	/// <param name="waitUntilLive">Whether to complete only when the listener has caught up with the stream.</param>
	/// <param name="validateStream">Whether the stream must already exist.</param>
	/// <param name="cancellationToken">Abandons the start, or once the store has confirmed the subscription only the wait for live. To stop a started listener, dispose it.</param>
	public Task StartAsync(Type tMessage, long? checkpoint = null, bool waitUntilLive = false,
		bool validateStream = false, CancellationToken cancellationToken = default) {
		if (!tMessage.IsSubclassOf(typeof(Event))) {
			throw new ArgumentException("type must derive from ReactiveDomain.Messaging.Event", nameof(tMessage));
		}
		return StartAsync(_streamNameBuilder.GenerateForEventType(tMessage.Name), checkpoint, waitUntilLive,
			validateStream, cancellationToken);
	}

	/// <inheritdoc/>
	public Task StartAsync<TAggregate>(long? checkpoint = null, bool waitUntilLive = false, bool validateStream = false,
		CancellationToken cancellationToken = default) where TAggregate : class, IEventSource =>
		StartAsync(_streamNameBuilder.GenerateForCategory(typeof(TAggregate)), checkpoint, waitUntilLive,
			validateStream, cancellationToken);

	/// <inheritdoc/>
	public Task StartAsync<TAggregate>(Guid id, long? checkpoint = null, bool waitUntilLive = false,
		bool validateStream = false, CancellationToken cancellationToken = default) where TAggregate : class, IEventSource =>
		StartAsync(_streamNameBuilder.GenerateForAggregate(typeof(TAggregate), id), checkpoint, waitUntilLive,
			validateStream, cancellationToken);

	/// <inheritdoc/>
	public virtual async Task StartAsync(string streamName, long? checkpoint = null, bool waitUntilLive = false,
		bool validateStream = false, CancellationToken cancellationToken = default) {
		var connection = AwaitableConnection.Require(_streamStoreConnection, nameof(Start));
		lock (_startLock) {
			if (_started)
				throw new InvalidOperationException("Listener already started.");
			_started = true;
		}
		_liveLock.Reset();
		using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
		Task<Drop> dropped;
		try {
			if (validateStream) {
				var slice = await connection.ReadStreamForwardAsync(streamName, 0, 1, abandoned.Token).ConfigureAwait(false);
				if (slice is StreamNotFoundSlice or StreamDeletedSlice)
					throw new ArgumentException("Stream not found.", nameof(streamName));
			}
			dropped = await SubscribeAsync(connection, streamName, checkpoint, abandoned.Token).ConfigureAwait(false);
		} catch (Exception ex) {
			lock (_startLock) {
				_started = false;
			}
			if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
				throw new OperationCanceledException(ex.Message, ex, cancellationToken);
			throw;
		}
		_ = KeepSubscribed(connection, dropped);

		if (waitUntilLive) {
			// Only the wait is cancelled here: the listener is started, as after a blocking Start whose wait is cancelled.
			// The subscription can be lost first, which faults SubscriptionLost, or the listener disposed, which cancels it.
			var settled = await Task.WhenAny(_liveDelivered.Task, SubscriptionLost).WaitAsync(cancellationToken)
				.ConfigureAwait(false);
			await settled.ConfigureAwait(false);
		}
	}

	private readonly record struct Drop(SubscriptionDropReason Reason, Exception? Error);

	/// <summary>Subscribes after <paramref name="lastCheckpoint"/>, returning a task that completes when that subscription ends.</summary>
	private async Task<Task<Drop>> SubscribeAsync(IStreamStoreConnectionAsync connection, string stream,
		long? lastCheckpoint, CancellationToken cancellationToken) {
		NameStream(stream, lastCheckpoint);
		// Each subscription ends through a source of its own, so the end of one that has been replaced is
		// never taken for the end of its replacement.
		var dropped = new TaskCompletionSource<Drop>(TaskCreationOptions.RunContinuationsAsynchronously);
		const int caughtUp = 1, confirmed = 2;
		var reached = 0;
		var next = await connection.SubscribeToStreamFromAsync(
			stream,
			lastCheckpoint,
			(recordedEvent, stopped) => {
				GotEvent(recordedEvent);
				_progressed = true;
				return Pace?.Invoke(stopped) ?? Task.CompletedTask;
			},
			CaughtUp,
			(reason, error) => dropped.TrySetResult(new Drop(reason, error)),
			cancellationToken).ConfigureAwait(false);
		Interlocked.Exchange(ref _subscription, next);
		Reached(confirmed);
		if (_stopped)
			StopSubscription();
		return dropped.Task;

		void CaughtUp() {
			if (!_becameLive) {
				BecameLive();
				_becameLive = true;
			} else {
				// A resumed listener is live already: the transition is published once.
				_liveLock.Set();
				_liveProcessingStarted?.Invoke(Unit.Default);
			}
			// Last, like an event's: a live signal that cannot be delivered is no progress.
			Reached(caughtUp);
		}

		// Catching up is progress only on a subscription that outlived its own subscribe: a store that has
		// lost its connection confirms each one, reports it caught up and drops it, and that must spend the
		// reconnect budget. The two arrive in either order, on different threads.
		void Reached(int step) {
			if ((Interlocked.Or(ref reached, step) | step) == (caughtUp | confirmed) && !dropped.Task.IsCompleted)
				_progressed = true;
		}
	}

	/// <summary>Replaces each subscription the store drops, until the listener stops or one cannot be replaced.</summary>
	private async Task KeepSubscribed(IStreamStoreConnectionAsync connection, Task<Drop> dropped) {
		var attempts = 0;
		while (true) {
			var (reason, error) = await dropped.ConfigureAwait(false);
			if (_stopped)
				return;
			if (reason == SubscriptionDropReason.UserInitiated) {
				// Not by this listener, so the connection was closed under it and there is nothing to resume on.
				_liveDelivered.TrySetException(new SubscriptionDroppedException(StreamName, reason, error));
				_ = _liveDelivered.Task.Exception; // usually nobody is waiting for it
				NotifyDropped(reason, error);
				return;
			}
			LogDropped(reason, error);

			// Attempts are counted until one gets somewhere, not until one is confirmed: an event that cannot
			// be delivered ends every subscription that reaches it, however readily each is confirmed.
			if (_progressed)
				attempts = 0;
			_progressed = false;
			Task<Drop>? resumed = null;
			var last = error;
			while (resumed is null && attempts < MaxReconnects) {
				if (_stopped)
					return;
				attempts++;
				try {
					resumed = await SubscribeAsync(connection, StreamName, ResumePoint(), _stopping.Token).ConfigureAwait(false);
					Log.Info("Subscription to '{0}' resumed after drop ({1}), attempt {2}.", StreamName, reason, attempts);
				} catch (Exception ex) {
					last = ex;
					if (!_stopped)
						Log.ErrorException(ex, "Reconnect {0}/{1} to '{2}' failed.", attempts, MaxReconnects, StreamName);
				}
			}
			if (_stopped)
				return;
			if (resumed is null) {
				var lost = new SubscriptionDroppedException(StreamName, reason, last);
				_subscriptionLost.TrySetException(lost);
				NotifyDropped(reason, lost);
				return;
			}
			dropped = resumed;
		}
	}

	private void NotifyDropped(SubscriptionDropReason reason, Exception? error) {
		try {
			_subscriptionDropped?.Invoke(reason, error);
		} catch (Exception ex) {
			Log.ErrorException(ex, "The subscriptionDropped callback for '{0}' threw.", StreamName);
		}
	}

	#endregion

	/// <summary>Names the stream and the version it resumes from together.</summary>
	/// <remarks>
	/// Naming is what makes this listener checkpointable, so a reader must not see the name before the
	/// version it goes with.
	/// </remarks>
	private void NameStream(string stream, long? lastCheckpoint) {
		lock (_checkpointLock) {
			StreamName = stream;
			// A resume point is a version this stream reached; the zero standing in for "no resume
			// point" is not, and must not be checkpointed as one.
			Interlocked.Exchange(ref StreamPosition, lastCheckpoint ?? 0);
			_versioned = lastCheckpoint.HasValue;
		}
	}

	public IDisposable SubscribeToStreamFrom(
		string stream,
		long? lastCheckpoint,
		Action<RecordedEvent> eventAppeared,
		Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		UserCredentials? userCredentials = null) {
		NameStream(stream, lastCheckpoint);
		var sub = _streamStoreConnection.SubscribeToStreamFrom(
			stream,
			lastCheckpoint,
			Settings,
			eventAppeared,
			_ => liveProcessingStarted?.Invoke(),
			Dropped,
			userCredentials);

		return new Disposer(() => { sub.Dispose(); return Unit.Default; });

		void Dropped(SubscriptionDropReason r, Exception? e) => OnDropped(r, e);
	}

	private void BecameLive() {
		PublishLive();
		_liveLock.Set();
		_liveProcessingStarted?.Invoke(Unit.Default);
	}

	/// <summary>
	/// Publishes the live transition the same way an event is published, so a holder excludes it.
	/// </summary>
	/// <remarks>
	/// A queued listener must not take <see cref="DeliveryLock"/> here: its <c>Handle</c> already
	/// holds that lock for the subscriber, and this runs on the subscribe thread.
	/// </remarks>
	protected virtual void PublishLive() {
		lock (DeliveryLock) {
			Deliver(new StreamStoreMsgs.CatchupSubscriptionBecameLive(), Checkpoint);
		}
	}

	private void OnDropped(SubscriptionDropReason reason, Exception? error) {
		_liveLock.Set();
		if (_stopped)
			return;
		var replacing = Volatile.Read(ref _replacing) != 0;
		if (reason == SubscriptionDropReason.UserInitiated) {
			// Our own swap of the subscription, or a real dispose. Dispose already cancelled
			// SubscriptionLost; a swap must not look like a clean shutdown.
			if (replacing || _stopped)
				return;
			_subscriptionDropped?.Invoke(reason, error);
			return;
		}
		if (replacing) {
			// The sub we just created dropped before Resubscribe returned. Fail that attempt so
			// the loop retries, rather than nesting another reconnect on this stack.
			_replaceFailed = error ?? new SubscriptionDroppedException(StreamName, reason);
			return;
		}

		LogDropped(reason, error);

		Exception? last = error;
		for (var attempt = 1; attempt <= MaxReconnects; attempt++) {
			if (_stopped)
				return;
			try {
				Resubscribe();
				Log.Info("Subscription to '{0}' resumed after drop ({1}), attempt {2}.", StreamName, reason, attempt);
				return;
			} catch (Exception ex) {
				last = ex;
				Log.ErrorException(ex, "Reconnect {0}/{1} to '{2}' failed.", attempt, MaxReconnects, StreamName);
			}
		}

		var dropped = new SubscriptionDroppedException(StreamName, reason, last);
		_subscriptionLost.TrySetException(dropped);
		_subscriptionDropped?.Invoke(reason, dropped);
	}

	private void LogDropped(SubscriptionDropReason reason, Exception? error) {
		if (error is not null) {
			Log.ErrorException(
				error,
				"Subscription to '{0}' dropped ({1}); reconnecting from {2}.",
				StreamName, reason, _versioned ? StreamPosition.ToString() : "start");
		} else {
			Log.Error(
				"Subscription to '{0}' dropped ({1}); reconnecting from {2}.",
				StreamName, reason, _versioned ? StreamPosition.ToString() : "start");
		}
	}

	/// <summary><see cref="ReconnectFrom"/>, read as <see cref="ReconnectFromUnderDeliveryLock"/> says it must be.</summary>
	private long? ResumePoint() {
		if (!ReconnectFromUnderDeliveryLock)
			return ReconnectFrom();
		lock (DeliveryLock) {
			return ReconnectFrom();
		}
	}

	/// <summary>
	/// Where a reconnect should resume: the last event this listener has accepted from the store.
	/// </summary>
	protected virtual long? ReconnectFrom() =>
		_versioned ? Interlocked.Read(ref StreamPosition) : null;

	/// <summary>
	/// True when <see cref="ReconnectFrom"/> must be read under <see cref="DeliveryLock"/> so an
	/// in-flight <see cref="GotEvent"/> has both published and recorded. A queued listener records
	/// acceptance at enqueue, so it must not take the lock — the queue thread holds it in Handle.
	/// </summary>
	protected virtual bool ReconnectFromUnderDeliveryLock => true;

	private void Resubscribe() {
		_replaceFailed = null;
		Interlocked.Exchange(ref _replacing, 1);
		try {
			Interlocked.Exchange(ref _subscription, null)?.Dispose();
			var from = ResumePoint();
			var next = SubscribeToStreamFrom(
				StreamName,
				from,
				eventAppeared: GotEvent,
				// Already live: do not publish CatchupSubscriptionBecameLive again.
				liveProcessingStarted: () => {
					_liveLock.Set();
					_liveProcessingStarted?.Invoke(Unit.Default);
				});
			Interlocked.Exchange(ref _subscription, next);
			if (_replaceFailed is { } failed) {
				Interlocked.Exchange(ref _subscription, null)?.Dispose();
				throw failed;
			}
		} finally {
			Interlocked.Exchange(ref _replacing, 0);
		}
	}

	public bool ValidateStreamName(string streamName) {
		try {
			var result = _streamStoreConnection.ReadStreamForward(streamName, 0, 1);

			return result?.GetType() == typeof(StreamEventsSlice);
		} catch (Exception) {
			return false;
		}
	}

	protected virtual void GotEvent(RecordedEvent recordedEvent) {
		lock (DeliveryLock) {
			if (TryDeserialize(recordedEvent) is { } @event)
				Deliver(@event, CheckpointOf(recordedEvent));
			// After the publish, and under the same lock. The bus hands the event to the subscriber's
			// queue synchronously, so once this runs the event is queued; recording first left a window
			// where the checkpoint named an event that had not been handed on at all, and recording
			// outside the lock leaves one where a subscriber has an event the checkpoint disowns.
			RecordDelivered(recordedEvent);
		}
	}

	/// <summary>
	/// Deserializes an event for delivery. A type that cannot be resolved, or that is not a message,
	/// is logged and skipped — the checkpoint still advances, so a poison event cannot stall or loop
	/// a reconnect.
	/// </summary>
	protected IMessage? TryDeserialize(RecordedEvent recordedEvent) {
		object? deserialized;
		try {
			deserialized = Serializer.Deserialize(recordedEvent);
		} catch (Exception ex) {
			Log.ErrorException(
				ex,
				"Failed to deserialize {0} #{1} ({2}); skipping so the subscription can continue.",
				StreamName, recordedEvent.EventNumber, recordedEvent.EventType);
			return null;
		}
		if (deserialized is IMessage message)
			return message;
		if (deserialized is not null) {
			Log.Error(
				"Dropped {0} #{1} ({2}): deserialized to {3}, not IMessage.",
				StreamName, recordedEvent.EventNumber, recordedEvent.EventType, deserialized.GetType().FullName);
		}
		return null;
	}

	#region Implementation of IDisposable

	private volatile bool _stopped;
	private int _disposed;

	/// <summary>True once this listener has stopped taking events, by <see cref="StopListening"/> or by disposal.</summary>
	/// <remarks>
	/// Guards work that must not run against a listener that is finished; it says nothing about whether
	/// a derived class has released its own resources, which is that class's to track.
	/// </remarks>
	protected bool Stopped => _stopped;

	/// <inheritdoc cref="IListener.IsDisposed"/>
	public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

	/// <summary>Disposes this listener. Idempotent: the second call does nothing.</summary>
	public void Dispose() {
		// The whole chain runs once, so a derived Dispose(bool) that tears down its own resources
		// cannot be re-entered by a second Dispose() and find them already gone.
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
			return;
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Ends the store subscription so no further event reaches <see cref="GotEvent"/>. Idempotent.
	/// Prefer <see cref="StopListening"/> from a derived dispose: that also stops reconnect.
	/// </summary>
	protected void StopSubscription() {
		Interlocked.Exchange(ref _subscription, null)?.Dispose();
	}

	/// <summary>
	/// Stops this listener taking events and ends the store subscription so a drop cannot reconnect.
	/// Call before stopping a derived queue, then let <see cref="Dispose()"/> tear down the bus.
	/// </summary>
	protected void StopListening() {
		_stopped = true;
		_liveLock.Set();
		_subscriptionLost.TrySetCanceled();
		_stopping.Cancel();
		StopSubscription();
	}

	protected virtual void Dispose(bool disposing) {
		if (disposing) {
			StopListening();
			Bus.Dispose();
		} else {
			_stopped = true;
		}
	}

	#endregion
}
