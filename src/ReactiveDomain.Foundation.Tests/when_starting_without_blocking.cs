using System.Collections.Concurrent;
using ReactiveDomain.Messaging;
using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Testing;
using ReactiveDomain.Testing.EventStore;
using Xunit;

namespace ReactiveDomain.Foundation.Tests;

/// <summary>Covers reading and listening over a store whose blocking members throw, so nothing here can fall back to them.</summary>
// ReSharper disable once InconsistentNaming
public sealed class when_starting_without_blocking : IDisposable {
	private readonly MockStreamStoreConnection _store = new(nameof(when_starting_without_blocking));
	private readonly AwaitedOnlyConnection _conn;
	private readonly ConfiguredConnection _configured;
	private readonly JsonMessageSerializer _serializer = new();
	private readonly PrefixedCamelCaseStreamNameBuilder _namer = new(nameof(when_starting_without_blocking));
	private readonly List<IDisposable> _disposables = [];
	private readonly Guid _id = Guid.NewGuid();
	private readonly string _stream;

	public when_starting_without_blocking() {
		_store.Connect();
		_conn = new AwaitedOnlyConnection(_store);
		_configured = new ConfiguredConnection(_conn, _namer, _serializer);
		_stream = _namer.GenerateForAggregate(typeof(Subject), _id);
	}

	public void Dispose() {
		_disposables.ForEach(d => d.Dispose());
		_store.Dispose();
	}

	private T Track<T>(T disposable) where T : IDisposable {
		_disposables.Add(disposable);
		return disposable;
	}

	private void Append(int first, int count) {
		foreach (var number in Enumerable.Range(first, count)) {
			_store.AppendToStream(_stream, ExpectedVersion.Any, null, _serializer.Serialize(new Numbered(number)));
		}
	}

	private static Task Soon(Task task) => task.WaitAsync(TestTimeouts.ThrottleWaitFor);
	private static void Becomes(Func<bool> condition) => AssertEx.IsOrBecomesTrue(condition, TestTimeouts.ThrottleWaitFor);
	private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

	#region Read models

	public enum By { Name, Id, Category, StartAll }

	[Theory]
	[InlineData(By.Name)]
	[InlineData(By.Id)]
	[InlineData(By.Category)]
	[InlineData(By.StartAll)]
	public async Task a_read_model_folds_history_then_what_follows_in_order(By by) {
		Append(0, 5);
		var model = Track(new Model(_configured));

		switch (by) {
			case By.Name:
				model.StartAsync(_stream);
				break;
			case By.Id:
				model.StartAsync<Subject>(_id);
				break;
			case By.Category:
				model.StartAsync<Subject>();
				break;
			default:
				_ = model.StartAllAsync([StreamStarter.Named(_stream)]);
				break;
		}
		await Soon(model.IsLive);
		Assert.Equal(Enumerable.Range(0, 5), model.Seen);

		Append(5, 5);
		Becomes(() => model.Seen.Count == 10);
		Assert.Equal(Enumerable.Range(0, 10), model.Seen);
	}

	[Fact]
	public async Task events_written_between_the_read_and_the_subscribe_are_not_missed() {
		Append(0, 3);
		_conn.BeforeSubscribe = (_, _) => {
			Append(3, 2);
			return Task.CompletedTask;
		};
		var model = Track(new Model(_configured));

		model.StartAsync(_stream);

		await Soon(model.IsLive);
		Becomes(() => model.Seen.Count == 5);
		Assert.Equal(Enumerable.Range(0, 5), model.Seen);
	}

	[Fact]
	public async Task a_model_resumes_from_the_checkpoint_it_is_given() {
		Append(0, 5);
		var model = Track(new Model(_configured));

		model.StartAsync(_stream, checkpoint: 2);

		await Soon(model.IsLive);
		Assert.Equal([3, 4], model.Seen);
	}

	[Fact]
	public async Task a_model_resumes_after_a_drop_without_refolding() {
		Append(0, 3);
		var model = Track(new Model(_configured));
		model.StartAsync(_stream);
		await Soon(model.IsLive);
		Becomes(() => _conn.Subscribes == 1);

		_store.DropSubscriptions();
		Append(3, 2);

		Becomes(() => model.Seen.Count == 5);
		Assert.Equal(Enumerable.Range(0, 5), model.Seen);
		Assert.Equal(2, _conn.Subscribes);
		Assert.False(model.Subscriptions.IsCompleted);
	}

	[Fact]
	public async Task a_subscription_that_cannot_be_resumed_faults_subscriptions() {
		var model = Track(new Model(_configured));
		model.StartAsync(_stream);
		await Soon(model.IsLive);

		_store.RemainingSuccessfulSubscribes = 0;
		_store.DropSubscriptions();

		var thrown = await Assert.ThrowsAsync<SubscriptionDroppedException>(() => Soon(model.Subscriptions));
		Assert.Equal(_stream, thrown.StreamName);
		Assert.Equal(SubscriptionDropReason.ConnectionClosed, thrown.Reason);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task a_store_that_fails_faults_is_live(bool theRead) {
		Func<string, CancellationToken, Task> fail = (_, _) => throw new IOException("down");
		if (theRead) { _conn.BeforeRead = fail; } else { _conn.BeforeSubscribe = fail; }
		var model = Track(new Model(_configured));

		model.StartAsync(_stream);

		await Assert.ThrowsAsync<IOException>(() => Soon(model.IsLive));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task a_stream_whose_start_failed_can_be_started_again(bool theRead) {
		Append(0, 2);
		Func<string, CancellationToken, Task> fail = (_, _) => throw new IOException("down");
		if (theRead) { _conn.BeforeRead = fail; } else { _conn.BeforeSubscribe = fail; }
		var model = Track(new Model(_configured));
		model.StartAsync(_stream);
		await Assert.ThrowsAsync<IOException>(() => Soon(model.IsLive));
		_conn.BeforeRead = _conn.BeforeSubscribe = null;

		model.StartAsync(_stream);

		Becomes(() => model.Seen.Count >= (theRead ? 2 : 4));
		Assert.Equal(theRead ? [0, 1] : [0, 1, 0, 1], model.Seen);
	}

	[Theory]
	[InlineData(true, true)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(false, false)]
	public async Task disposing_or_cancelling_ends_a_start_that_is_waiting_on_the_store(bool onTheRead, bool dispose) {
		var waiting = Signal();
		var letGo = Signal();
		Func<string, CancellationToken, Task> hold = async (_, token) => {
			waiting.SetResult();
			try {
				await Task.Delay(Timeout.Infinite, token);
			} finally {
				letGo.SetResult();
			}
		};
		if (onTheRead) { _conn.BeforeRead = hold; } else { _conn.BeforeSubscribe = hold; }
		using var cancel = new CancellationTokenSource();
		var model = Track(new Model(_configured));
		model.StartAsync(_stream, cancelWaitToken: cancel.Token);
		var live = model.IsLive;
		await Soon(waiting.Task);

		if (dispose) { model.Dispose(); } else { await cancel.CancelAsync(); }

		await Soon(letGo.Task);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(live));
		Assert.True(live.IsCanceled);
	}

	[Fact]
	public async Task a_model_with_a_queue_limit_is_never_far_ahead_of_its_handlers() {
		const int limit = 5;
		const int history = 200;
		const int total = history + 200;
		Append(0, history);
		var model = Track(new Model(_configured, limit));
		var most = 0;
		// The gated handlers let the queue fill as far as it will go before looking, so a store that
		// is not held back is seen to run past the limit. Gating every event would accumulate one
		// scheduler-dependent wait per event, which under a loaded test host outruns the IsLive
		// budget below; the cap is watched on every event either way.
		const int gated = 20;
		model.OnHandle = number => {
			if (number < gated) { SpinWait.SpinUntil(() => model.MessageCount >= limit, TestTimeouts.ThrottleWaitFor); }
			most = Math.Max(most, model.MessageCount);
		};

		model.StartAsync(_stream);
		await Soon(model.IsLive);
		Becomes(() => _conn.Subscribes == 1);
		await Soon(Task.Run(() => Append(history, total - history)));

		Becomes(() => model.Seen.Count == total);
		Assert.Equal(Enumerable.Range(0, total), model.Seen);
		Assert.InRange(most, limit, limit + 2); // neither the end of the read nor the live signal is held back
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-1)]
	public void a_queue_limit_below_one_is_refused(int limit) =>
		Assert.Throws<ArgumentOutOfRangeException>(() => new Model(_configured, limit));

	[Fact]
	public async Task the_catch_up_barrier_waits_for_a_listener_started_without_blocking() {
		// The barrier reads the end of each stream itself, which only the store under this one allows.
		var barrier = new CatchUpConnection(new ConfiguredConnection(_store, _namer, _serializer));
		var listener = Track(barrier.GetAsyncListener("listener"));
		var delivering = Signal();
		listener.Pace = _ => delivering.Task;
		await Soon(listener.StartAsync(_stream, waitUntilLive: true));
		Append(0, 2);

		// The first event is delivered and the second held back, so the barrier can only time out.
		var lagging = Assert.Throws<TimeoutException>(() => barrier.WaitForCatchUp(TimeSpan.Zero));
		Assert.Contains(_stream, lagging.Message);

		delivering.SetResult();
		barrier.WaitForCatchUp(TestTimeouts.ThrottleWaitFor);
		Assert.Equal(1, listener.Position);
	}

	#endregion

	#region Category streams

	[Fact]
	public async Task a_category_stream_relays_history_and_what_follows() {
		Append(0, 4);
		var model = Track(new Model(_configured));
		var source = Track(new CategoryStream<Subject>(_configured));
		source.RelayTo(model);

		await Soon(source.StartAsync());

		await Soon(model.IsLive);
		Append(4, 2);
		Becomes(() => model.Seen.Count == 6);
		Assert.Equal(Enumerable.Range(0, 6), model.Seen);
	}

	[Fact]
	public async Task a_category_stream_that_cannot_be_read_throws_and_releases_its_targets() {
		_conn.BeforeRead = (_, _) => throw new IOException("down");
		var model = Track(new Model(_configured));
		var source = Track(new CategoryStream<Subject>(_configured));
		source.RelayTo(model);

		await Assert.ThrowsAsync<IOException>(() => Soon(source.StartAsync()));

		await Soon(model.IsLive);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task disposing_a_category_stream_ends_a_start_that_is_waiting_on_the_store(bool onTheRead) {
		var waiting = Signal();
		Func<string, CancellationToken, Task> hold = (_, token) => {
			waiting.SetResult();
			return Task.Delay(Timeout.Infinite, token);
		};
		if (onTheRead) { _conn.BeforeRead = hold; } else { _conn.BeforeSubscribe = hold; }
		var model = Track(new Model(_configured));
		var source = new CategoryStream<Subject>(_configured);
		source.RelayTo(model);
		var starting = source.StartAsync();
		await Soon(waiting.Task);

		source.Dispose();

		await Soon(starting);
		await Soon(model.IsLive);
	}

	#endregion

	#region Listeners

	private IListenerAsync NewListener(bool queued, out ConcurrentQueue<object> delivered) {
		var listener = Track(queued ? _configured.GetAsyncQueuedListener("listener") : _configured.GetAsyncListener("listener"));
		var seen = delivered = new ConcurrentQueue<object>();
		listener.EventStream.Subscribe(new AdHocHandler<Numbered>(e => seen.Enqueue(e.Number)));
		listener.EventStream.Subscribe(new AdHocHandler<StreamStoreMsgs.CatchupSubscriptionBecameLive>(_ => seen.Enqueue("live")));
		return listener;
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task waiting_until_live_waits_for_the_history_to_be_delivered(bool queued) {
		Append(0, 20);
		var listener = NewListener(queued, out var delivered);

		await Soon(listener.StartAsync(_stream, waitUntilLive: true));

		Assert.Equal([.. Enumerable.Range(0, 20).Cast<object>(), "live"], delivered);
		Assert.Equal(19, listener.Position);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_subscription_dropped_before_it_was_live_still_announces_live_once(bool queued) {
		Append(0, 2);
		_store.ImmediateDropsOnSubscribe = 1;
		var listener = NewListener(queued, out var delivered);
		await Soon(listener.StartAsync(_stream, waitUntilLive: true));

		_store.DropSubscriptions();
		Append(2, 1);

		Becomes(() => delivered.Contains(2));
		Assert.Equal([0, 1, "live", 2], delivered);
	}

	[Fact]
	public async Task an_event_that_cannot_be_delivered_is_not_retried_for_ever() {
		Append(0, 3);
		var attempts = 0;
		var listener = NewListener(false, out _);
		listener.SubscribeToDelivery((message, _) => {
			if (message is Numbered { Number: 1 }) {
				attempts++;
				throw new InvalidDataException("poison");
			}
		});

		await Soon(listener.StartAsync(_stream));

		var thrown = await Assert.ThrowsAsync<SubscriptionDroppedException>(() => Soon(listener.SubscriptionLost));
		Assert.Equal(SubscriptionDropReason.SubscribingError, thrown.Reason);
		// The event before it was delivered, so the first drop has three resumes to spend.
		Assert.Equal(4, attempts);
	}

	[Fact]
	public async Task waiting_until_live_ends_when_the_subscription_is_lost() {
		var listener = NewListener(false, out _);
		listener.SubscribeToDelivery((_, _) => throw new InvalidDataException("never live"));

		await Assert.ThrowsAsync<SubscriptionDroppedException>(() => Soon(listener.StartAsync(_stream, waitUntilLive: true)));
	}

	[Fact]
	public async Task the_pace_is_awaited_before_the_next_event_is_taken() {
		Append(0, 3);
		var paces = new ConcurrentQueue<TaskCompletionSource>();
		var listener = NewListener(false, out var delivered);
		listener.Pace = _ => {
			var pace = Signal();
			paces.Enqueue(pace);
			return pace.Task;
		};

		await Soon(listener.StartAsync(_stream));

		for (var event_ = 0; event_ < 3; event_++) {
			TaskCompletionSource? pace = null;
			Becomes(() => paces.TryDequeue(out pace));
			Assert.Equal(Enumerable.Range(0, event_ + 1).Cast<object>(), delivered);
			pace!.SetResult();
		}
		Becomes(() => delivered.Contains("live"));
	}

	[Fact]
	public async Task a_listener_that_failed_to_start_can_be_started_again() {
		Append(0, 1);
		_conn.BeforeSubscribe = (_, _) => throw new IOException("down");
		var listener = NewListener(true, out var delivered);
		await Assert.ThrowsAsync<IOException>(() => listener.StartAsync(_stream));
		_conn.BeforeSubscribe = null;

		await Soon(listener.StartAsync(_stream, waitUntilLive: true));

		Assert.Equal([0, "live"], delivered);
		await Assert.ThrowsAsync<InvalidOperationException>(() => listener.StartAsync(_stream));
	}

	[Fact]
	public async Task validating_refuses_a_stream_that_does_not_exist() {
		var listener = NewListener(false, out _);

		await Assert.ThrowsAsync<ArgumentException>(() => listener.StartAsync(_stream, validateStream: true));

		Append(0, 1);
		await Soon(listener.StartAsync(_stream, validateStream: true));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task cancelling_the_wait_for_live_leaves_the_listener_started(bool queued) {
		Append(0, 3);
		var held = Signal();
		var release = Signal();
		var listener = NewListener(queued, out var delivered);
		listener.Pace = _ => {
			held.TrySetResult();
			return release.Task;
		};
		using var cancel = new CancellationTokenSource();
		var starting = listener.StartAsync(_stream, waitUntilLive: true, cancellationToken: cancel.Token);
		await Soon(held.Task);

		await cancel.CancelAsync();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(starting));
		await Assert.ThrowsAsync<InvalidOperationException>(() => listener.StartAsync(_stream));
		release.SetResult();
		Becomes(() => delivered.Contains("live"));
		Assert.Equal([0, 1, 2, "live"], delivered);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_store_that_drops_every_subscription_it_confirms_is_given_up_on(bool queued) {
		var listener = NewListener(queued, out _);
		await Soon(listener.StartAsync(_stream, waitUntilLive: true));

		_store.ImmediateDropsOnSubscribe = 10;
		_store.DropSubscriptions();

		await Assert.ThrowsAsync<SubscriptionDroppedException>(() => Soon(listener.SubscriptionLost));
		Assert.Equal(4, _conn.Subscribes);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task a_queued_listener_whose_start_threw_can_be_started_either_way(bool awaitedFirst) {
		var listener = Track(new QueuedStreamListener("listener", _store, _namer, _serializer));
		var seen = new ConcurrentQueue<int>();
		listener.EventStream.Subscribe(new AdHocHandler<Numbered>(e => seen.Enqueue(e.Number)));

		if (awaitedFirst) {
			await Assert.ThrowsAsync<ArgumentException>(() => listener.StartAsync(_stream, validateStream: true));
		} else {
			Assert.Throws<ArgumentException>(() => listener.Start(_stream, validateStream: true));
		}
		Append(0, 2);
		if (awaitedFirst) {
			listener.Start(_stream, validateStream: true);
		} else {
			await Soon(listener.StartAsync(_stream, validateStream: true));
		}

		Becomes(() => seen.Count == 2);
		Assert.Equal([0, 1], seen);
	}

	[Fact]
	public async Task a_disposed_listener_does_not_keep_a_subscription_confirmed_too_late() {
		var waiting = Signal();
		var confirm = Signal();
		_conn.AfterSubscribe = () => {
			waiting.SetResult();
			return confirm.Task;
		};
		var listener = NewListener(false, out _);
		var starting = listener.StartAsync(_stream);
		await Soon(waiting.Task);

		listener.Dispose();
		confirm.SetResult();
		await Soon(starting);

		Assert.Equal([SubscriptionDropReason.UserInitiated], _conn.Ended);
	}

	[Fact]
	public void a_connection_that_can_only_block_offers_none_of_these() {
		IConfiguredConnection blocking = new ConfiguredConnection(new BlockingOnly(), _namer, _serializer);
		IConfiguredConnection unaware = new HookedConnection(_configured);

		foreach (var connection in new[] { blocking, unaware }) {
			Assert.Throws<NotSupportedException>(() => connection.GetAsyncListener("l"));
			Assert.Throws<NotSupportedException>(() => connection.GetAsyncQueuedListener("l"));
			Assert.Throws<NotSupportedException>(() => connection.GetAsyncReader("r", _ => { }));
		}
	}

	#endregion

	#region Readers

	public static TheoryData<long?, long?, bool> Reads {
		get {
			var reads = new TheoryData<long?, long?, bool>();
			foreach (var backwards in new[] { false, true }) {
				foreach (var checkpoint in new long?[] { null, 0, 1, 700, 1199, 5000 }) {
					foreach (var count in new long?[] { null, 1, 500, 501, 5000 }) {
						// A blocking read backwards from the first event reads from the stream's end instead.
						if (backwards && checkpoint is 0) { continue; }
						reads.Add(checkpoint, count, backwards);
					}
				}
			}
			return reads;
		}
	}

	[Theory]
	[MemberData(nameof(Reads))]
	public async Task an_awaited_read_reads_what_the_blocking_one_does(long? checkpoint, long? count, bool backwards) {
		Append(0, 1200); // more than two pages
		var expected = new List<int>();
		var actual = new List<int>();
		var blocking = new StreamReader("blocking", _store, _namer, _serializer, m => expected.Add(((Numbered)m).Number));
		var awaited = _configured.GetAsyncReader("awaited", m => actual.Add(((Numbered)m).Number));

		var expectedAny = blocking.Read(_stream, () => true, checkpoint, count, backwards);
		var actualAny = await awaited.ReadAsync(_stream, checkpoint, count, backwards);

		Assert.Equal(expected, actual);
		Assert.Equal(expectedAny, actualAny);
		Assert.Equal(blocking.Checkpoint, awaited.Checkpoint);
	}

	[Fact]
	public async Task nothing_precedes_the_first_event() {
		Append(0, 3);
		var reader = _configured.GetAsyncReader("reader", _ => Assert.Fail("Nothing should be read."));

		Assert.False(await reader.ReadAsync(_stream, checkpoint: 0, readBackwards: true));
	}

	[Fact]
	public async Task reading_a_stream_that_is_not_there_gives_false() {
		var reader = _configured.GetAsyncReader("reader", _ => { });

		Assert.False(await reader.ReadAsync(_stream));
		Append(0, 1);
		await _store.HardDeleteStreamAsync(_stream, ExpectedVersion.Any);
		Assert.False(await reader.ReadAsync<Subject>(_id));
	}

	#endregion

	private sealed class Model : ReadModelBase, IHandle<Numbered> {
		private readonly ConcurrentQueue<int> _seen = new();
		public IReadOnlyCollection<int> Seen => _seen;
		public Action<int>? OnHandle { get; set; }

		public Model(IConfiguredConnection connection, int? limit = null) : base(nameof(Model), connection) {
			QueueLimit = limit;
			EventStream.Subscribe<Numbered>(this);
		}

		void IHandle<Numbered>.Handle(Numbered message) {
			OnHandle?.Invoke(message.Number);
			_seen.Enqueue(message.Number);
		}
	}

	public sealed class Subject : EventDrivenStateMachine;

	public record Numbered(int Number) : Event;

	private sealed class BlockingOnly : IStreamStoreConnection {
		public string ConnectionName => nameof(BlockingOnly);
		public void Connect() => throw new NotSupportedException();
		public void Close() => throw new NotSupportedException();
		public void Dispose() { }
		public WriteResult AppendToStream(string stream, long expectedVersion, UserCredentials? credentials = null, params EventData[] events) => throw new NotSupportedException();
		public StreamEventsSlice ReadStreamForward(string stream, long start, long count, UserCredentials? credentials = null) => throw new NotSupportedException();
		public StreamEventsSlice ReadStreamBackward(string stream, long start, long count, UserCredentials? credentials = null) => throw new NotSupportedException();
		public IDisposable SubscribeToStream(string stream, Action<RecordedEvent> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) => throw new NotSupportedException();
		public IDisposable SubscribeToStreamFrom(string stream, long? lastCheckpoint, CatchUpSubscriptionSettings? settings, Action<RecordedEvent> eventAppeared, Action<System.Reactive.Unit>? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) => throw new NotSupportedException();
		public IDisposable SubscribeToAll(Action<RecordedEvent> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null, bool resolveLinkTos = true) => throw new NotSupportedException();
		public IDisposable SubscribeToAllFrom(Position from, Action<RecordedEvent> eventAppeared, CatchUpSubscriptionSettings? settings = null, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null, bool resolveLinkTos = true) => throw new NotSupportedException();
		public void DeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) => throw new NotSupportedException();
		public void HardDeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) => throw new NotSupportedException();
	}
}
