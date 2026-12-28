using System.Reactive;
using System.Text.RegularExpressions;
using EventStore.ClientAPI.Exceptions;
using ReactiveDomain.Messaging;
using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Testing.Messaging;

// ReSharper disable MemberCanBePrivate.Global
namespace ReactiveDomain.Testing.EventStore;

/// <summary>An in-memory stream store for tests, offering the synchronous and asynchronous surfaces over one store.</summary>
/// <remarks>
/// <para>The asynchronous members run to completion in memory and hand back a finished task, so there is
/// nothing to wait for and a token is honoured only if it is already cancelled when the call is made.</para>
/// <para>An asynchronous subscription delivers on the thread that appends, before the append returns, for as
/// long as its handler's tasks are complete when handed back. Once one is not, later events wait their turn
/// behind it and are delivered from wherever it completes.</para>
/// <para>As in KurrentDB, repeating an append with the same event ids at the same expected version writes
/// nothing and returns the original result. Unlike KurrentDB, an append at
/// <see cref="ExpectedVersion.Any"/> is never recognised as a repeat and always writes.</para>
/// <para>Unlike KurrentDB, a hard-deleted stream reads as <see cref="StreamNotFoundSlice"/>, not
/// <see cref="StreamDeletedSlice"/>, so a repository over this store throws
/// <see cref="ReactiveDomain.Foundation.AggregateNotFoundException"/> where one over KurrentDB throws
/// <see cref="ReactiveDomain.Foundation.AggregateDeletedException"/>.</para>
/// </remarks>
public sealed class MockStreamStoreConnection : IStreamStoreConnection, IStreamStoreConnectionAsync {
	private readonly object _readerWriterLock = new();
	public const string CategoryStreamNamePrefix = "$ce";
	public const string EventTypeStreamNamePrefix = "$et";
	public const string AllStreamName = "$All";
	private readonly Dictionary<string, List<RecordedEvent>> _store;
	private readonly List<RecordedEvent> _allStream = [];

	/// <summary>
	/// The position the next entry will take in the all-stream — this store's whole log, so it is
	/// monotonic across streams and stands in for a real <c>$all</c> position. Link entries consume
	/// positions of their own, so a stream's events are not contiguous here, which is also true of a
	/// real store.
	/// </summary>
	/// <remarks>
	/// Callers must hold <c>lock (_allStream)</c>, and must add the entry before releasing it. Counts
	/// from one, so a real position is never <see cref="Position.Start"/>.
	/// </remarks>
	private Position NextAllPosition() {
		var next = _allStream.Count + 1;
		return new Position(next, next);
	}
	private readonly AdHocHandler<IMessage> _inboundEventHandler;
	private readonly SingleThreadedBus _inboundEventBus;
	private readonly List<IDisposable> _subscriptions;
	private bool _connected;
	/// <summary>
	/// Remaining <see cref="SubscribeToStreamFrom"/> calls that succeed. Zero makes the next one
	/// throw, so a reconnect can be shown to fail.
	/// </summary>
	public int RemainingSuccessfulSubscribes { get; set; } = int.MaxValue;
	/// <summary>
	/// How many subscriptions are dropped during the subscribe call that creates them, before it
	/// returns. Counts down; zero leaves the subscription live.
	/// </summary>
	/// <remarks>
	/// A store that has lost its connection accepts a subscribe and drops what it just handed back,
	/// so a listener reconnecting from a drop is dropped again from inside its own reconnect. Set
	/// this to more than a listener's reconnect budget to hold every attempt in that state, which is
	/// how the reconnect loop is shown to give up rather than recurse.
	/// </remarks>
	public int ImmediateDropsOnSubscribe { get; set; }
	private bool _disposed;

	public MockStreamStoreConnection(string name) {
		_subscriptions = [];

		_store = new Dictionary<string, List<RecordedEvent>> { { AllStreamName, [] } };
		_inboundEventBus = new SingleThreadedBus();

		_inboundEventHandler = new AdHocHandler<IMessage>(_inboundEventBus.Publish);
		ConnectionName = name;
	}


	public string ConnectionName { get; }

	public void Connect() {
		lock (_readerWriterLock) {
			_connected = true;
		}
	}

	public void Close() {
		lock (_readerWriterLock) {
			_connected = false;
			_subscriptions.ForEach(s => s.Dispose());
		}
	}

	/// <summary>
	/// Drops every live stream subscription as the store would — not a client dispose — so listeners
	/// can reconnect.
	/// </summary>
	public void DropSubscriptions(
		SubscriptionDropReason reason = SubscriptionDropReason.ConnectionClosed,
		Exception? error = null) {
		Subscription[] live;
		lock (_readerWriterLock) {
			live = _subscriptions.OfType<Subscription>().ToArray();
		}
		foreach (var subscription in live) {
			subscription.Drop(reason, error);
		}
	}

	public event EventHandler<ClientConnectionEventArgs> Connected = (_, _) => { };
	public event EventHandler<ClientConnectionEventArgs> Disconnected = (_, _) => { };

	public WriteResult AppendToStream(
		string stream,
		long expectedVersion,
		UserCredentials? credentials = null,
		params EventData[] events) {

		if (!_connected)
			throw new InvalidOperationException("Not Connected");
		if (_disposed)
			throw new ObjectDisposedException(nameof(MockStreamStoreConnection));
		if (string.IsNullOrWhiteSpace(stream))
			throw new ArgumentNullException(nameof(stream), $"{nameof(stream)} cannot be null or whitespace");
		lock (_readerWriterLock) {
			List<RecordedEvent>? eventStream;
			if (expectedVersion == ExpectedVersion.Any) {
				eventStream = GetOrCreateStream(stream);
			} else {
				bool streamExists;
				lock (_store) {
					streamExists = _store.TryGetValue(stream, out eventStream);
				}

				if (streamExists && FindEarlierWrite(eventStream!, expectedVersion, events) is { } earlier)
					return earlier;
				if (streamExists && expectedVersion == ExpectedVersion.NoStream)
					throw new WrongExpectedVersionException($"Stream {stream} exists, expected no stream");
				if (!streamExists && expectedVersion == ExpectedVersion.StreamExists)
					throw new WrongExpectedVersionException($"Stream {stream} does not exist, expected stream");

				if (!streamExists) {
					eventStream = [];
					lock (_store) {
						_store.Add(stream, eventStream);
					}
				}
				var startingPosition = eventStream!.Count - 1;
				if (expectedVersion != ExpectedVersion.NoStream &&
					expectedVersion != startingPosition)
					throw new WrongExpectedVersionException(
						$"Stream {stream} at position {eventStream.Count} expected {expectedVersion}.");
			}
			var epochStart = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			Position? lastPosition = null;
			for (var i = 0; i < events.Length; i++) {
				var created = DateTime.UtcNow;
				var epochTime = (long)(created - epochStart).TotalSeconds;
				RecordedEvent recordedEvent;
				lock (_allStream) {
					recordedEvent = new RecordedEvent(
						stream,
						events[i].EventId,
						eventStream.Count,
						events[i].EventType,
						events[i].Data,
						events[i].Metadata,
						events[i].IsJson,
						created,
						epochTime,
						NextAllPosition());

					_allStream.Add(recordedEvent);
					_inboundEventHandler.Handle(new EventCommitted(recordedEvent, _allStream.Count));
				}
				lastPosition = recordedEvent.Position;
				eventStream.Add(recordedEvent);
				var written = new EventWritten(stream, recordedEvent, false, recordedEvent.EventNumber);
				_inboundEventHandler.Handle(written);
				WriteToByCategoryProjection(written);
				WriteToByEventProjection(written);
			}
			return new WriteResult(eventStream.Count - 1, lastPosition);
		}
	}

	/// <summary>The result of the append this one repeats, or null when it repeats none.</summary>
	private static WriteResult? FindEarlierWrite(List<RecordedEvent> stream, long expectedVersion, EventData[] events) {
		if (expectedVersion < ExpectedVersion.NoStream || events.Length == 0)
			return null;
		var written = stream.Skip((int)expectedVersion + 1).Take(events.Length).ToArray();
		return written.Select(e => e.EventId).SequenceEqual(events.Select(e => e.EventId))
			? new WriteResult(expectedVersion + events.Length, written[^1].Position)
			: null;
	}

	/// <inheritdoc/>
	public Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events,
		CancellationToken cancellationToken = default) =>
		Complete(() => AppendToStream(stream, expectedVersion, null, events.ToArray()), cancellationToken);

	/// <inheritdoc/>
	public Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count,
		CancellationToken cancellationToken = default) =>
		Complete(() => ReadStreamForward(stream, start, count), cancellationToken);

	/// <inheritdoc/>
	public Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count,
		CancellationToken cancellationToken = default) =>
		Complete(() => ReadStreamBackward(stream, start, count), cancellationToken);

	/// <inheritdoc/>
	public Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		Complete(() => { DeleteStream(stream, expectedVersion); return true; }, cancellationToken);

	/// <inheritdoc/>
	public Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		Complete(() => { HardDeleteStream(stream, expectedVersion); return true; }, cancellationToken);

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToStreamAsync(string stream,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default) =>
		SubscribeAsync(eventAppeared, null, subscriptionDropped, cancellationToken, delivery => {
			lock (_readerWriterLock) {
				long? last;
				lock (_store) {
					last = _store.TryGetValue(stream, out var events) ? events.Count - 1 : null;
				}
				return SubscribeToStreamFrom(stream, last, null, delivery.Event, null, delivery.Dropped);
			}
		});

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToStreamFromAsync(string stream, long? lastCheckpoint,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default) =>
		SubscribeAsync(eventAppeared, liveProcessingStarted, subscriptionDropped, cancellationToken, delivery =>
			SubscribeToStreamFrom(stream, lastCheckpoint, null, delivery.Event, _ => delivery.Live(), delivery.Dropped));

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToAllAsync(Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true,
		CancellationToken cancellationToken = default) =>
		SubscribeToAllFromAsync(Position.End, eventAppeared, null, subscriptionDropped, resolveLinkTos, cancellationToken);

	/// <inheritdoc/>
	/// <remarks>Links are always delivered as the event they point to, whatever <paramref name="resolveLinkTos"/> says.</remarks>
	public Task<IDisposable> SubscribeToAllFromAsync(Position from,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true,
		CancellationToken cancellationToken = default) =>
		SubscribeToAllFilteredAsync(from, eventAppeared, null, liveProcessingStarted, null, subscriptionDropped,
			resolveLinkTos, cancellationToken);

	/// <inheritdoc/>
	/// <remarks>
	/// Links are always delivered as the event they point to, whatever <paramref name="resolveLinkTos"/> says,
	/// but a filter sees the link itself: its own stream, and the type <c>$&gt;</c>. A checkpoint is reported
	/// for every event the filter leaves out.
	/// </remarks>
	public Task<IDisposable> SubscribeToAllFilteredAsync(Position from,
		Func<RecordedEvent, CancellationToken, Task> eventAppeared, StreamStoreEventFilter? filter,
		Action? liveProcessingStarted = null, Action<Position>? checkpointReached = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false,
		CancellationToken cancellationToken = default) =>
		SubscribeAsync(eventAppeared, liveProcessingStarted, subscriptionDropped, cancellationToken, delivery =>
			SubscribeToAllFrom(from, recorded => {
				if (filter is null || Matches(filter, recorded))
					delivery.Event(recorded);
				else
					delivery.Checkpoint(checkpointReached, recorded.Position!.Value);
			}, null, delivery.Live, delivery.Dropped));

	private static bool Matches(StreamStoreEventFilter filter, RecordedEvent recorded) {
		var (stream, type) = recorded is ProjectedEvent link
			? (link.ProjectedStream, "$>")
			: (recorded.EventStreamId, recorded.EventType);
		return filter.Kind switch {
			StreamStoreEventFilter.FilterKind.ExcludeSystemEvents => !type.StartsWith('$'),
			StreamStoreEventFilter.FilterKind.EventTypePrefix => filter.Prefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal)),
			StreamStoreEventFilter.FilterKind.EventTypeRegex => Regex.IsMatch(type, filter.Regex!),
			StreamStoreEventFilter.FilterKind.StreamPrefix => filter.Prefixes.Any(p => stream.StartsWith(p, StringComparison.Ordinal)),
			StreamStoreEventFilter.FilterKind.StreamRegex => Regex.IsMatch(stream, filter.Regex!),
			_ => throw new ArgumentOutOfRangeException(nameof(filter))
		};
	}

	private static Task<IDisposable> SubscribeAsync(
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action? liveProcessingStarted,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped,
		CancellationToken cancellationToken,
		Func<AwaitedDelivery, IDisposable> subscribe) {
		ArgumentNullException.ThrowIfNull(eventAppeared);
		return Complete<IDisposable>(() => {
			var delivery = new AwaitedDelivery(eventAppeared, liveProcessingStarted, subscriptionDropped);
			delivery.Attach(subscribe(delivery));
			return delivery;
		}, cancellationToken);
	}

	/// <summary>Turns a subscription's synchronous callbacks into awaited ones: in order, one at a time.</summary>
	private sealed class AwaitedDelivery(
		Func<RecordedEvent, CancellationToken, Task> eventAppeared,
		Action? liveProcessingStarted,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped) : IDisposable {
		private readonly CancellationTokenSource _stopping = new();
		private readonly Queue<Func<Task>> _waiting = [];
		private bool _delivering;
		private int _dropped;
		private IDisposable? _subscription;

		public void Event(RecordedEvent recorded) => Post(() => eventAppeared(recorded, _stopping.Token));
		public void Live() => PostAction(liveProcessingStarted);
		public void Checkpoint(Action<Position>? reached, Position position) => PostAction(() => reached?.Invoke(position));

		private void PostAction(Action? callback) => Post(() => {
			callback?.Invoke();
			return Task.CompletedTask;
		});

		private void Post(Func<Task> deliver) {
			lock (_waiting) {
				_waiting.Enqueue(deliver);
				if (_delivering)
					return;
				_delivering = true;
			}
			_ = DeliverWaiting();
		}

		private async Task DeliverWaiting() {
			while (true) {
				Func<Task>? deliver;
				lock (_waiting) {
					if (_stopping.IsCancellationRequested)
						_waiting.Clear();
					if (!_waiting.TryDequeue(out deliver)) {
						_delivering = false;
						return;
					}
				}
				try {
					await deliver().ConfigureAwait(false);
				} catch (Exception ex) {
					Dropped(SubscriptionDropReason.SubscribingError, ex);
				}
			}
		}

		/// <summary>Ends the subscription, reporting why the first time only.</summary>
		public void Dropped(SubscriptionDropReason reason, Exception? error) {
			if (Interlocked.Exchange(ref _dropped, 1) != 0)
				return;
			_stopping.Cancel();
			Volatile.Read(ref _subscription)?.Dispose();
			subscriptionDropped?.Invoke(reason, error);
		}

		/// <summary>Takes ownership of the subscription, which may have been dropped while it was being made.</summary>
		public void Attach(IDisposable subscription) {
			Interlocked.Exchange(ref _subscription, subscription);
			if (Volatile.Read(ref _dropped) != 0)
				subscription.Dispose();
		}

		public void Dispose() => Dropped(SubscriptionDropReason.UserInitiated, null);
	}

	private static Task<T> Complete<T>(Func<T> operation, CancellationToken cancellationToken) {
		if (cancellationToken.IsCancellationRequested)
			return Task.FromCanceled<T>(cancellationToken);
		try {
			return Task.FromResult(operation());
		} catch (Exception ex) {
			return Task.FromException<T>(ex);
		}
	}

	/// <summary>
	/// Get or Create the By-Category projection Stream for Category
	/// </summary>
	/// <remarks>
	/// <see href="https://eventstore.org/docs/projections/system-projections/index.html"/>
	/// The category stream name is generated by spiting the event stream at the first dash. This is the default 
	/// configuration setting (prefix (a category) by splitting a stream id by a configurable separator.)
	/// </remarks>
	/// <param name="event">Original event whose name is in the aggregate-GUID format</param>
	/// <param name="streamName">the generated name for the stream</param>
	/// <returns>categoryStreamName: string</returns>
	private List<RecordedEvent> GetOrCreateCategoryStream(EventWritten @event, out string streamName) {
		var category = @event.StreamName.Split('-')[0];
		streamName = $"{CategoryStreamNamePrefix}-{category}";
		return GetOrCreateStream(streamName);
	}

	/// <summary>
	/// Get or Create the EventType Projection Stream for Event Type
	/// </summary>
	/// <remarks>
	/// <see href="https://eventstore.org/docs/projections/system-projections/index.html"/>
	/// The event stream name is generated from the event type. In the event store, this is not configurable.
	/// </remarks>
	/// <param name="event">Original event whose name is in the aggregate-GUID format</param>
	/// <param name="streamName">the generated name for the stream</param>
	/// <returns>eventStreamName: string</returns>
	private List<RecordedEvent> GetOrCreateEventTypeStream(EventWritten @event, out string streamName) {
		streamName = $"{EventTypeStreamNamePrefix}-{@event.Event.EventType}";
		return GetOrCreateStream(streamName);
	}
	private List<RecordedEvent> GetOrCreateStream(string streamName) {
		List<RecordedEvent>? stream;
		lock (_store) {
			if (!_store.TryGetValue(streamName, out stream)) {
				stream = [];
				_store.Add(streamName, stream);
			}
		}
		return stream;
	}
	public StreamEventsSlice ReadStreamForward(
		string streamName,
		long start,
		long count,
		UserCredentials? credentials = null) {
		lock (_readerWriterLock) {
			if (!_connected)
				throw new InvalidOperationException("Not Connected");
			if (_disposed)
				throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

			if (start < 0)
				throw new ArgumentOutOfRangeException($"{nameof(start)} must be positve.");
			List<RecordedEvent> stream;
			lock (_store) {
				if (!_store.TryGetValue(streamName, out var events)) { return new StreamNotFoundSlice(streamName); }
				stream = events.ToList();
			}
			return ReadFromStream(streamName, start, count, stream, ReadDirection.Forward);
		}
	}
	public StreamEventsSlice ReadStreamBackward(
		string streamName,
		long start,
		long count,
		UserCredentials? credentials = null) {
		lock (_readerWriterLock) {
			if (!_connected)
				throw new InvalidOperationException("Not Connected");
			if (_disposed)
				throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

			if (start < -1)
				throw new ArgumentOutOfRangeException($"{nameof(start)} must be non-negative or -1 for reading from the end of the stream.");
			List<RecordedEvent> stream;
			lock (_store) {
				if (!_store.TryGetValue(streamName, out var events)) { return new StreamNotFoundSlice(streamName); }
				stream = events.ToList();
			}
			return ReadFromStream(streamName, start, count, stream, ReadDirection.Backward);
		}
	}
	private StreamEventsSlice ReadFromStream(
		string streamName,
		long start,
		long count,
		List<RecordedEvent> stream,
		ReadDirection direction) {
		lock (_readerWriterLock) {
			if (!_connected)
				throw new InvalidOperationException("Not Connected");
			if (_disposed)
				throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

			var result = new List<RecordedEvent>();
			var next = start == -1 ? stream.Count - 1 : (int)start;
			for (int i = 0; i < count; i++) {
				if (next < stream.Count && next >= 0) {
					long current = next;
					result.Add(stream[(int)current]);
				}
				next += (int)direction;
			}

			bool isEnd;

			if (direction == ReadDirection.Forward) {
				isEnd = next >= stream.Count;
				if (next > stream.Count) {
					next = stream.Count;
				}
			} else  //Direction.Backward
			{
				isEnd = next < 0;
				if (next < 0) {
					next = StreamPosition.End;
				}
				if (next > stream.Count + 1) {
					next = stream.Count - 1;
				} else if (next > stream.Count) {
					next = stream.Count;
				}
			}
			var slice = new StreamEventsSlice(
				streamName,
				start,
				direction,
				result.ToArray(),
				next,
				stream.Count - 1,
				isEnd);

			return slice;
		}
	}

	public sealed class AllStreamSubscription :
		IHandle<EventCommitted>,
		IDisposable {
		private long _position;
		private readonly Action<SubscriptionDropReason, Exception?>? _subscriptionDropped;
		private readonly Action<RecordedEvent> _eventAppeared;
		public IDisposable? BusSubscription;

		public AllStreamSubscription(
			long startPosition,
			Action<SubscriptionDropReason, Exception?>? subscriptionDropped,
			Action<RecordedEvent> eventAppeared) {
			_position = startPosition;
			_subscriptionDropped = subscriptionDropped;
			_eventAppeared = eventAppeared;
		}
		public void Handle(EventCommitted evt) {
			if (evt.RecordedPosition > _position) {
				_position = evt.RecordedPosition;
				_eventAppeared(evt.Event);
			}
		}
		private bool _disposed;
		public void Dispose() {
			if (_disposed)
				return;
			_disposed = true;
			_subscriptionDropped?.Invoke(SubscriptionDropReason.UserInitiated, null);
			BusSubscription?.Dispose();
		}
	}
	public sealed class Subscription :
		IHandle<EventWritten>,
		IDisposable {
		private readonly string _streamName;
		private long _position;
		private readonly Action<SubscriptionDropReason, Exception?>? _subscriptionDropped;
		private readonly Action<RecordedEvent> _eventAppeared;
		public IDisposable? BusSubscription;

		public Subscription(
			string streamName,
			long startPosition,
			Action<SubscriptionDropReason, Exception?>? subscriptionDropped,
			Action<RecordedEvent> eventAppeared) {
			_streamName = streamName;
			_position = startPosition;
			_subscriptionDropped = subscriptionDropped;
			_eventAppeared = eventAppeared;
		}
		public void Handle(EventWritten evt) {
			if (string.CompareOrdinal(_streamName, evt.StreamName) == 0 ||
				string.CompareOrdinal(_streamName, AllStreamName) == 0) {
				if (evt.RecordedPosition > _position) {
					_position = evt.RecordedPosition;
					_eventAppeared(evt.Event);
				}
			}
		}
		private bool _disposed;
		public void Dispose() => Drop(SubscriptionDropReason.UserInitiated);

		/// <summary>Ends this subscription as the store would: the drop callback runs, no further events.</summary>
		public void Drop(SubscriptionDropReason reason, Exception? error = null) {
			if (_disposed)
				return;
			_disposed = true;
			BusSubscription?.Dispose();
			_subscriptionDropped?.Invoke(reason, error);
		}
	}

	public IDisposable SubscribeToStream(
		string stream,
		Action<RecordedEvent> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		UserCredentials? credentials = null) {
		if (!_connected)
			throw new InvalidOperationException("Not Connected");
		if (_disposed)
			throw new ObjectDisposedException(nameof(MockStreamStoreConnection));
		long currentPos = 0;
		lock (_store) {
			if (_store.TryGetValue(stream, out var events)) {
				currentPos = events.Count - 1;
			}
		}

		return SubscribeToStreamFrom(
			stream,
			currentPos,
			CatchUpSubscriptionSettings.Default,
			eventAppeared,
			null, //live processing started
			subscriptionDropped,
			credentials);
	}
	public IDisposable SubscribeToStreamFrom(
		string stream,
		long? lastCheckpoint,
		CatchUpSubscriptionSettings? settings,
		Action<RecordedEvent> eventAppeared,
		Action<Unit>? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		UserCredentials? credentials = null) {
		if (!_connected)
			throw new InvalidOperationException("Not Connected");
		if (_disposed)
			throw new ObjectDisposedException(nameof(MockStreamStoreConnection));
		if (RemainingSuccessfulSubscribes <= 0)
			throw new IOException("SubscribeToStreamFrom failed");
		if (RemainingSuccessfulSubscribes != int.MaxValue)
			RemainingSuccessfulSubscribes--;

		Subscription subscription;
		var dropNow = false;
		lock (_readerWriterLock) {
			var start = (lastCheckpoint ?? -1) + 1;
			RecordedEvent[] curEvents = [];
			lock (_store) {
				if (_store.TryGetValue(stream, out var events)) {
					curEvents = events.Skip((int)start).ToArray();
				}
			}
			while (curEvents.Length > 0) {
				for (int i = 0; i < curEvents.Length; i++) {
					eventAppeared(curEvents[i]);
				}

				start += curEvents.Length;
				lock (_store) {
					curEvents = _store[stream].Skip((int)start).ToArray();
				}
			}
			//n.b. this leaves a possible gap in the events at switchover, #mock-life

			subscription = new Subscription(stream, start - 1, subscriptionDropped, eventAppeared);
			subscription.BusSubscription = _inboundEventBus.Subscribe(subscription);
			_subscriptions.Add(subscription);
			liveProcessingStarted?.Invoke(Unit.Default);
			if (ImmediateDropsOnSubscribe > 0) {
				ImmediateDropsOnSubscribe--;
				dropNow = true;
			}
		}
		if (dropNow)
			subscription.Drop(SubscriptionDropReason.ConnectionClosed, new IOException("Subscribe dropped immediately"));
		return subscription;
	}




	public IDisposable SubscribeToAllFrom(
		Position from,
		Action<RecordedEvent> eventAppeared,
		CatchUpSubscriptionSettings? settings = null,
		Action? liveProcessingStarted = null,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		UserCredentials? credentials = null,
		bool resolveLinkTos = true) {
		if (!_connected)
			throw new InvalidOperationException("Not Connected");
		if (_disposed)
			throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

		lock (_readerWriterLock) {
			RecordedEvent[] currentEvents;
			long lastDelivered;
			lock (_allStream) {
				// Positions count from one, so the entry at position p sits at index p-1 and the next
				// one to deliver is at index p: `from` names what the caller has already seen and is
				// not re-delivered. Position.End asks for live traffic only, which is one past the end.
				var start = from == Position.End ? _allStream.Count : (int)from.CommitPosition;
				currentEvents = _allStream.Skip(Math.Clamp(start, 0, _allStream.Count)).ToArray();
				lastDelivered = _allStream.Count;
			}

			for (int i = 0; i < currentEvents.Length; i++) {
				eventAppeared(currentEvents[i]);
			}

			// Seeded with what the catch-up delivered, so a live event already replayed above is not
			// handed over a second time.
			var subscription = new AllStreamSubscription(lastDelivered, subscriptionDropped, eventAppeared);
			subscription.BusSubscription = _inboundEventBus.Subscribe(subscription);
			_subscriptions.Add(subscription);
			liveProcessingStarted?.Invoke();
			return subscription;
		}
	}

	public IDisposable SubscribeToAll(
		Action<RecordedEvent> eventAppeared,
		Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null,
		UserCredentials? credentials = null,
		bool resolveLinkTos = true) {
		return SubscribeToAllFrom(
			Position.Start,
			eventAppeared,
			null,
			null,
			subscriptionDropped,
			credentials);
	}

	public void DeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) {
		lock (_readerWriterLock) {
			if (!_connected)
				throw new InvalidOperationException("Not Connected");
			if (_disposed)
				throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

			if (stream.StartsWith(CategoryStreamNamePrefix, StringComparison.OrdinalIgnoreCase) ||
				stream.StartsWith(EventTypeStreamNamePrefix, StringComparison.OrdinalIgnoreCase)) {
				throw new ArgumentOutOfRangeException(nameof(stream), $"Deleting {stream} failed. Cannot delete standard projection streams");
			}
			if (stream.StartsWith("$")) {
				throw new AggregateException(new AccessDeniedException($"Write permission denied for {stream}."));
			}
			lock (_store) {
				_store.Remove(stream);
				ArgumentOutOfRangeException.ThrowIfEqual(expectedVersion, ExpectedVersion.StreamExists);
			}
		}
	}

	public void HardDeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) {
		lock (_readerWriterLock) {
			if (!_connected)
				throw new InvalidOperationException("Not Connected");
			if (_disposed)
				throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

			if (stream.StartsWith(CategoryStreamNamePrefix, StringComparison.OrdinalIgnoreCase) ||
				stream.StartsWith(EventTypeStreamNamePrefix, StringComparison.OrdinalIgnoreCase)) {
				throw new ArgumentOutOfRangeException(nameof(stream), $"Hard deleting {stream} failed. Cannot hard delete standard projection streams");
			}
			if (stream.StartsWith("$")) {
				throw new AggregateException(new AccessDeniedException($"Write permission denied for {stream}."));
			}
			lock (_store) {
				_store.Remove(stream);
				if (expectedVersion == ExpectedVersion.StreamExists) {
					throw new ArgumentOutOfRangeException();
				}
			}
		}
	}

	/// <summary>
	/// Write to the Category Stream
	/// </summary>
	/// <remarks>
	/// If the category stream doesn't exist, create it.
	/// The data in the event parameter includes the original stream, the recorded event, and messageId.
	/// <seealso cref="EventWritten"/>
	/// Generate the name from the original stream. <see cref="GetOrCreateCategoryStream"/>
	/// The caller sets up the Category Stream, append the events."/>
	/// </remarks>
	/// <param name="event">Event to be written to the category stream</param>
	private void WriteToByCategoryProjection(EventWritten @event) {
		if (!_connected)
			throw new InvalidOperationException("Not Connected");
		if (_disposed)
			throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

		if (@event.ProjectedEvent) { return; }
		var stream = GetOrCreateCategoryStream(@event, out var streamName);
		var epochStart = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		var created = DateTime.UtcNow;
		var epochTime = (long)(created - epochStart).TotalSeconds;

		ProjectedEvent projectedEvent;
		lock (_allStream) {
			// A link is its own entry in the all-stream, so it carries its own position — matching a
			// real store, where a resolved delivery reports the position of the entry that was read.
			projectedEvent = new ProjectedEvent(
				streamName,
				@event.Event.EventNumber,
				@event.Event.EventStreamId,
				@event.Event.EventId, // reusing since the projection is linking to the original event
				stream.Count,
				@event.Event.EventType,
				@event.Event.Data,
				@event.Event.Metadata,
				@event.Event.IsJson,
				created,
				epochTime,
				NextAllPosition());
			_allStream.Add(projectedEvent);
			_inboundEventHandler.Handle(new EventCommitted(projectedEvent, _allStream.Count));
		}

		stream.Add(projectedEvent);

		_inboundEventHandler.Handle(new EventWritten(streamName, projectedEvent, true, projectedEvent.EventNumber));
	}

	/// <summary>
	/// Write to the Event Stream
	/// </summary>
	/// <remarks>
	/// If the event stream doesn't exist, create it.
	/// The data in the event parameter includes the original stream, the recorded event, and messageId.
	/// <seealso cref="EventWritten"/>
	/// Generate the name from the event type passed in the original stream. <see cref="GetOrCreateEventTypeStream"/>
	/// The caller sets up the Event Stream, append the events."/>
	/// </remarks>
	/// <param name="event">Event to be written to the event stream</param>
	private void WriteToByEventProjection(EventWritten @event) {
		if (!_connected)
			throw new InvalidOperationException("Not Connected");
		if (_disposed)
			throw new ObjectDisposedException(nameof(MockStreamStoreConnection));

		if (@event.ProjectedEvent) { return; }
		var stream = GetOrCreateEventTypeStream(@event, out var streamName);
		var epochStart = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		var created = DateTime.UtcNow;
		var epochTime = (long)(created - epochStart).TotalSeconds;

		ProjectedEvent projectedEvent;
		lock (_allStream) {
			// A link is its own entry in the all-stream, so it carries its own position — matching a
			// real store, where a resolved delivery reports the position of the entry that was read.
			projectedEvent = new ProjectedEvent(
				streamName,
				@event.Event.EventNumber,
				@event.Event.EventStreamId,
				@event.Event.EventId, // reusing since the projection is linking to the original event
				stream.Count,
				@event.Event.EventType,
				@event.Event.Data,
				@event.Event.Metadata,
				@event.Event.IsJson,
				created,
				epochTime,
				NextAllPosition());
			_allStream.Add(projectedEvent);
			_inboundEventHandler.Handle(new EventCommitted(projectedEvent, _allStream.Count));
		}
		stream.Add(projectedEvent);
		_inboundEventHandler.Handle(new EventWritten(streamName, projectedEvent, true, projectedEvent.EventNumber));
	}


	public void Dispose() {
		if (_disposed)
			return;
		lock (_readerWriterLock) {
			_disposed = true;
			Close();
			_subscriptions.Clear();
		}
	}

	public record EventWritten(
		string StreamName,
		RecordedEvent Event,
		bool ProjectedEvent,
		long RecordedPosition)
		: IMessage {
		public Guid MsgId { get; private set; } = Guid.NewGuid();
	}
	public record EventCommitted(
		RecordedEvent Event,
		long RecordedPosition) : IMessage {
		public Guid MsgId { get; private set; } = Guid.NewGuid();
	}
}
