using System.Collections.Concurrent;
using ReactiveDomain.Testing.EventStore;
using Xunit;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Holds <see cref="MockStreamStoreConnection"/> to what <see cref="IStreamStoreConnectionAsync"/> says of a subscription.</summary>
public sealed class MockSubscribeAsyncTests : IDisposable {
	private const string Stream = "account-1";
	private readonly MockStreamStoreConnection _store = new(nameof(MockSubscribeAsyncTests));
	private readonly List<string> _seen = [];
	private readonly ConcurrentQueue<(SubscriptionDropReason Reason, Exception? Error)> _drops = new();

	public MockSubscribeAsyncTests() => _store.Connect();
	public void Dispose() => _store.Dispose();

	private void Append(string stream, params string[] types) =>
		_store.AppendToStream(stream, ExpectedVersion.Any, null,
			types.Select(t => new EventData(Guid.NewGuid(), t, true, "{}"u8.ToArray(), "{}"u8.ToArray())).ToArray());

	private Task See(RecordedEvent recorded, CancellationToken _) {
		_seen.Add(recorded.EventType);
		return Task.CompletedTask;
	}
	private void Dropped(SubscriptionDropReason reason, Exception? error) => _drops.Enqueue((reason, error));

	// Nothing below waits: while handlers' tasks are complete, delivery is over when the append returns.

	[Fact]
	public async Task history_then_live_then_new_events_are_delivered_before_the_append_returns() {
		Append(Stream, "a", "b");
		using var subscription = await _store.SubscribeToStreamFromAsync(Stream, null, See, () => _seen.Add("live"), Dropped);

		Append(Stream, "c");

		Assert.Equal(["a", "b", "live", "c"], _seen);
		Assert.Empty(_drops);
	}

	[Fact]
	public async Task a_checkpoint_is_the_last_event_already_handled() {
		Append(Stream, "a", "b", "c");
		using var subscription = await _store.SubscribeToStreamFromAsync(Stream, 1, See);
		Assert.Equal(["c"], _seen);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task subscribing_to_a_stream_delivers_only_what_is_written_after(bool exists) {
		if (exists) { Append(Stream, "old"); }
		using var subscription = await _store.SubscribeToStreamAsync(Stream, See);

		Append(Stream, "new");

		Assert.Equal(["new"], _seen);
	}

	[Fact]
	public async Task subscribing_to_all_delivers_only_what_is_written_after() {
		Append(Stream, "old");
		using var subscription = await _store.SubscribeToAllAsync(See);
		Assert.Empty(_seen);

		Append(Stream, "new");

		Assert.Contains("new", _seen);
		Assert.DoesNotContain("old", _seen);
	}

	[Fact]
	public async Task a_filter_passes_over_events_and_reports_how_far() {
		var reached = new List<Position>();
		using var subscription = await _store.SubscribeToAllFilteredAsync(Position.Start, See,
			StreamStoreEventFilter.EventTypePrefix("wanted"), () => _seen.Add("live"), reached.Add);

		Append(Stream, "wanted1");
		Assert.DoesNotContain("other", _seen);
		var before = reached.Count;
		Append(Stream, "other");
		Append(Stream, "wanted2");

		Assert.Equal(["live", "wanted1", "wanted2"], _seen);
		Assert.True(reached.Count > before);
	}

	[Fact]
	public async Task events_wait_for_a_handler_that_is_not_done() {
		var handling = new TaskCompletionSource();
		var last = new TaskCompletionSource();
		using var subscription = await _store.SubscribeToStreamFromAsync(Stream, null, (recorded, _) => {
			_seen.Add(recorded.EventType);
			if (recorded.EventType == "c") { last.SetResult(); }
			return recorded.EventType == "a" ? handling.Task : Task.CompletedTask;
		});

		Append(Stream, "a", "b");
		Append(Stream, "c");
		Assert.Equal(["a"], _seen);

		handling.SetResult();
		await last.Task.WaitAsync(TestTimeouts.WaitFor);
		Assert.Equal(["a", "b", "c"], _seen);
	}

	[Fact]
	public async Task a_handler_that_throws_ends_the_subscription() {
		using var subscription = await _store.SubscribeToStreamFromAsync(Stream, null, (recorded, token) => {
			See(recorded, token);
			throw new InvalidDataException();
		}, null, Dropped);

		Append(Stream, "a", "b");
		Append(Stream, "c");

		Assert.Equal(["a"], _seen);
		var (reason, error) = Assert.Single(_drops);
		Assert.Equal(SubscriptionDropReason.SubscribingError, reason);
		Assert.IsType<InvalidDataException>(error);
	}

	[Fact]
	public async Task disposing_is_reported_once_and_cancels_the_handler() {
		CancellationToken handlers = default;
		var subscription = await _store.SubscribeToStreamFromAsync(Stream, null, (_, token) => {
			handlers = token;
			return Task.CompletedTask;
		}, null, Dropped);
		Append(Stream, "a");

		subscription.Dispose();
		subscription.Dispose();
		Append(Stream, "b");

		Assert.True(handlers.IsCancellationRequested);
		Assert.Equal(SubscriptionDropReason.UserInitiated, Assert.Single(_drops).Reason);
	}

	[Fact]
	public async Task a_drop_by_the_store_is_reported_once() {
		using (await _store.SubscribeToStreamFromAsync(Stream, null, See, null, Dropped)) {
			_store.DropSubscriptions();
		}
		Assert.Equal(SubscriptionDropReason.ConnectionClosed, Assert.Single(_drops).Reason);
	}

	[Fact]
	public async Task a_refused_or_cancelled_subscribe_is_reported_by_the_task_alone() {
		_store.RemainingSuccessfulSubscribes = 0;
		var refused = _store.SubscribeToStreamFromAsync(Stream, null, See, null, Dropped);
		await Assert.ThrowsAnyAsync<Exception>(() => refused);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			_store.SubscribeToAllAsync(See, Dropped, cancellationToken: new CancellationToken(canceled: true)));
		Assert.Empty(_drops);
	}
}
