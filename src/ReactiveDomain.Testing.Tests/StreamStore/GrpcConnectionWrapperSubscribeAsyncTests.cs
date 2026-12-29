using System.Collections.Concurrent;
using Grpc.Core;
using ReactiveDomain.EventStore;
using Xunit;
using static ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>What an awaited subscription over <see cref="GrpcConnectionWrapper"/> owes its caller, whatever the store does.</summary>
/// <remarks><see cref="TestTimeouts.WaitFor"/> only bounds a broken run.</remarks>
public sealed class GrpcConnectionWrapperSubscribeAsyncTests : IDisposable {
	private const string Stream = "account-123";

	private readonly OpenReply _subscription = new();
	private readonly ScriptedGrpcStore _store;
	private readonly GrpcConnectionWrapper _connection;
	private readonly TaskCompletionSource<(SubscriptionDropReason Reason, Exception? Error)> _dropped =
		new(TaskCreationOptions.RunContinuationsAsynchronously);
	private int _drops;

	public GrpcConnectionWrapperSubscribeAsyncTests() {
		_store = new ScriptedGrpcStore {
			Answer = (_, _) => Task.FromResult(_subscription.Reply)
		};
		_connection = _store.Connect();
	}

	public void Dispose() => _connection.Dispose();

	private void Dropped(SubscriptionDropReason reason, Exception? error) {
		Interlocked.Increment(ref _drops);
		_dropped.TrySetResult((reason, error));
	}

	private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TestTimeouts.WaitFor);
	private static Task Soon(Task task) => task.WaitAsync(TestTimeouts.WaitFor);

	private async Task<IDisposable> Subscribe(Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? live = null) {
		var subscribing = _connection.SubscribeToStreamFromAsync(Stream, null, eventAppeared, live, Dropped);
		await _subscription.Send(Confirmed());
		return await Soon(subscribing);
	}

	[Fact]
	public async Task history_then_the_live_signal_then_new_events_arrive_in_order() {
		var seen = new ConcurrentQueue<string>();
		var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var subscription = await Subscribe((e, _) => {
			seen.Enqueue(e.EventNumber.ToString());
			if (e.EventNumber == 3) { last.SetResult(); }
			return Task.CompletedTask;
		}, () => seen.Enqueue("live"));

		await _subscription.Send(EventRead(Stream, 0), NothingRead(), EventRead(Stream, 1), CaughtUp(), EventRead(Stream, 2));
		// The store repeats the signal whenever a subscription that fell behind catches up.
		await _subscription.Send(FellBehind(), CaughtUp(), EventRead(Stream, 3));
		await Soon(last.Task);

		Assert.Equal(["0", "1", "live", "2", "3"], seen);
		Assert.Equal(0, _drops);
	}

	[Fact]
	public async Task the_store_is_held_back_until_the_handler_is_done() {
		const int events = 500; // far more bytes than anything between the store and the handler can hold
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var seen = new ConcurrentQueue<long>();
		var running = 0;
		var overlapped = false;
		using var subscription = await Subscribe(async (e, _) => {
			overlapped |= Interlocked.Increment(ref running) != 1;
			seen.Enqueue(e.EventNumber);
			first.TrySetResult();
			await release.Task;
			Interlocked.Decrement(ref running);
			if (e.EventNumber == events - 1) { last.SetResult(); }
		});

		var sending = _subscription.Send(Enumerable.Range(0, events).Select(i => EventRead(Stream, (ulong)i)).ToArray());
		await Soon(first.Task);
		Assert.False(sending.IsCompleted);
		Assert.Single(seen);
		release.SetResult();
		await Soon(last.Task);

		await Soon(sending);
		Assert.False(overlapped);
		Assert.Equal(Enumerable.Range(0, events).Select(i => (long)i), seen);
	}

	[Theory]
	[InlineData(StatusCode.OK)]
	[InlineData(StatusCode.Unavailable)]
	[InlineData(StatusCode.Cancelled)]
	public async Task a_subscription_the_store_ends_is_reported_whatever_status_it_ends_with(StatusCode status) {
		using var subscription = await Subscribe((_, _) => Task.CompletedTask);

		_subscription.End(status);

		var (reason, error) = await Soon(_dropped.Task);
		Assert.Equal(SubscriptionDropReason.ServerError, reason);
		Assert.Equal(status != StatusCode.OK, error is not null);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_handler_that_throws_ends_the_subscription(bool afterAwaiting) {
		var delivered = 0;
		using var subscription = await Subscribe(async (_, _) => {
			delivered++;
			if (afterAwaiting) { await Task.Yield(); }
			throw new InvalidDataException("handler");
		});

		await _subscription.Send(EventRead(Stream, 0), EventRead(Stream, 1));

		var (reason, error) = await Soon(_dropped.Task);
		Assert.Equal(SubscriptionDropReason.SubscribingError, reason);
		Assert.IsType<InvalidDataException>(error);
		await Soon(_subscription.LetGo);
		Assert.Equal(1, delivered);
	}

	[Fact]
	public async Task disposing_stops_the_handler_and_the_call_and_is_reported_once() {
		var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var subscription = await Subscribe((_, stopped) => {
			handling.SetResult();
			return Task.Delay(Timeout.Infinite, stopped);
		});
		await _subscription.Send(EventRead(Stream, 0));
		await Soon(handling.Task);

		subscription.Dispose();
		subscription.Dispose();

		Assert.Equal(SubscriptionDropReason.UserInitiated, (await Soon(_dropped.Task)).Reason);
		await Soon(_subscription.LetGo);
		Assert.Equal(1, _drops);
	}

	[Fact]
	public async Task closing_the_connection_ends_its_subscriptions_and_refuses_new_ones() {
		await Subscribe((_, _) => Task.CompletedTask);

		_connection.Close();

		Assert.Equal(SubscriptionDropReason.UserInitiated, (await Soon(_dropped.Task)).Reason);
		await Assert.ThrowsAsync<ObjectDisposedException>(() => _connection.SubscribeToStreamAsync(Stream, (_, _) => Task.CompletedTask));
	}

	[Fact]
	public async Task a_refused_subscription_is_reported_by_the_task_alone() {
		using var connection = new ScriptedGrpcStore {
			Answer = (_, _) => Task.FromResult(Reply.StreamDeleted(Stream))
		}.Connect();

		var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			Soon(connection.SubscribeToStreamAsync(Stream, (_, _) => Task.CompletedTask, Dropped)));

		Assert.IsType<KurrentDB.Client.StreamDeletedException>(thrown.InnerException);
		Assert.Equal(0, _drops);
	}

	[Fact]
	public async Task cancelling_abandons_a_subscribe_the_store_has_not_confirmed() {
		using var cancel = new CancellationTokenSource();
		var delivered = 0;
		var subscribing = _connection.SubscribeToStreamAsync(Stream, (_, _) => {
			delivered++;
			return Task.CompletedTask;
		}, Dropped, cancel.Token);
		Assert.False(subscribing.IsCompleted);

		await cancel.CancelAsync();

		var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(subscribing));
		Assert.Equal(cancel.Token, thrown.CancellationToken);
		Assert.Equal(0, delivered);
		Assert.Equal(0, _drops);
	}

	[Fact]
	public async Task whoever_settles_establishment_first_decides_it() {
		var never = new TaskCompletionSource();
		await Assert.ThrowsAsync<TimeoutException>(() =>
			GrpcConnectionWrapper.EnsureEstablishedAsync(never, TimeSpan.Zero, CancellationToken.None));
		// The pump, confirming too late, is told so.
		Assert.False(never.TrySetResult());

		var confirmed = new TaskCompletionSource();
		confirmed.SetResult();
		await GrpcConnectionWrapper.EnsureEstablishedAsync(confirmed, TimeSpan.Zero, new CancellationToken(canceled: true));
	}

	[Fact]
	public async Task a_filtered_subscription_reports_how_far_the_store_has_looked() {
		var reached = new TaskCompletionSource<Position>(TaskCreationOptions.RunContinuationsAsynchronously);
		var subscribing = _connection.SubscribeToAllFilteredAsync(Position.Start, (_, _) => Task.CompletedTask,
			StreamStoreEventFilter.ExcludeSystemEvents(), checkpointReached: reached.SetResult);

		await _subscription.Send(Confirmed(), CheckpointAt(42));

		using var subscription = await Soon(subscribing);
		Assert.Equal(new Position(42, 42), await Soon(reached.Task));
	}

	public static TheoryData<string> Kinds => ["stream", "stream from start", "stream from 7", "all", "all from", "all, links kept", "filtered"];

	[Theory]
	[MemberData(nameof(Kinds))]
	public async Task the_store_is_asked_for_what_the_sync_subscribe_asks_for(string kind) {
		await _subscription.Send(Confirmed());
		var from = new Position(40, 30);
		var filter = StreamStoreEventFilter.StreamPrefix("a", "b");
		Func<RecordedEvent, CancellationToken, Task> ignore = (_, _) => Task.CompletedTask;

		var syncStore = new ScriptedGrpcStore { Answer = (_, _) => Task.FromResult(Reply.Messages(Confirmed())) };
		using var syncConnection = syncStore.Connect();
		using var blocking = kind switch {
			"stream" => syncConnection.SubscribeToStream(Stream, _ => { }),
			"stream from start" => syncConnection.SubscribeToStreamFrom(Stream, null, null, _ => { }),
			"stream from 7" => syncConnection.SubscribeToStreamFrom(Stream, 7, null, _ => { }),
			"all" => syncConnection.SubscribeToAll(_ => { }),
			"all from" => syncConnection.SubscribeToAllFrom(from, _ => { }),
			"all, links kept" => syncConnection.SubscribeToAllFrom(from, _ => { }, resolveLinkTos: false),
			_ => syncConnection.SubscribeToAllFiltered(from, _ => { }, filter)
		};
		using var awaited = await Soon(kind switch {
			"stream" => _connection.SubscribeToStreamAsync(Stream, ignore),
			"stream from start" => _connection.SubscribeToStreamFromAsync(Stream, null, ignore),
			"stream from 7" => _connection.SubscribeToStreamFromAsync(Stream, 7, ignore),
			"all" => _connection.SubscribeToAllAsync(ignore),
			"all from" => _connection.SubscribeToAllFromAsync(from, ignore),
			"all, links kept" => _connection.SubscribeToAllFromAsync(from, ignore, resolveLinkTos: false),
			_ => _connection.SubscribeToAllFilteredAsync(from, ignore, filter)
		});

		Assert.Equal(Assert.Single(syncStore.SubscribesReceived), Assert.Single(_store.SubscribesReceived));
	}
}
