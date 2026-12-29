using ReactiveDomain.EventStore;
using Xunit;
using static ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Shows that a read the store never finishes answering ends, and that one still moving does not.</summary>
public sealed class GrpcConnectionWrapperReadTimeoutTests {
	private const string Stream = "account-123";
	private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

	private int _calls;

	private GrpcConnectionWrapper Scripted(TimeSpan readTimeout, Func<int, CancellationToken, Task<Reply>> answer) =>
		new ScriptedGrpcStore {
			Answer = (_, callEnded) => answer(Interlocked.Increment(ref _calls), callEnded)
		}.Connect(readTimeout);

	private static async Task<Reply> Silence(CancellationToken callEnded) {
		await Task.Delay(Timeout.Infinite, callEnded);
		throw new InvalidOperationException("Unreachable: the delay only ends by cancellation.");
	}

	// The sync reads run off the test's thread so that a hang fails the test instead of the run.
	public static TheoryData<string> EveryRead => [
		nameof(GrpcConnectionWrapper.ReadStreamForward), nameof(GrpcConnectionWrapper.ReadStreamBackward),
		nameof(GrpcConnectionWrapper.ReadStreamForwardAsync), nameof(GrpcConnectionWrapper.ReadStreamBackwardAsync)
	];

	// scripted is the real time the test's own script consumes before the read can end; the machine
	// budget is only slack on top, so the wait fits every capacity.
	private static Task<StreamEventsSlice> ReadWith(string read, GrpcConnectionWrapper connection,
		TimeSpan scripted = default) => (read switch {
			nameof(connection.ReadStreamForward) => Task.Run(() => connection.ReadStreamForward(Stream, 0, 3)),
			nameof(connection.ReadStreamBackward) => Task.Run(() => connection.ReadStreamBackward(Stream, 2, 3)),
			nameof(connection.ReadStreamForwardAsync) => connection.ReadStreamForwardAsync(Stream, 0, 3),
			nameof(connection.ReadStreamBackwardAsync) => connection.ReadStreamBackwardAsync(Stream, 2, 3),
			_ => throw new ArgumentOutOfRangeException(nameof(read), read, null)
		}).WaitAsync(scripted + TestTimeouts.WaitFor);

	[Theory]
	[MemberData(nameof(EveryRead))]
	public async Task a_read_that_is_never_answered_throws_after_a_second_attempt(string read) {
		using var connection = Scripted(Short, (_, callEnded) => Silence(callEnded));

		var thrown = await Assert.ThrowsAsync<TimeoutException>(() => ReadWith(read, connection, Short * 2));

		// TestTimeouts.WaitFor expiring is a TimeoutException too, but does not name the stream.
		Assert.Contains(Stream, thrown.Message);
		Assert.Equal(2, _calls);
	}

	[Theory]
	[MemberData(nameof(EveryRead))]
	public async Task the_look_up_of_the_stream_end_times_out_too(string read) {
		using var connection = Scripted(Short, (call, callEnded) =>
			call == 1 ? Task.FromResult(Reply.Messages(NothingRead())) : Silence(callEnded));

		var thrown = await Assert.ThrowsAsync<TimeoutException>(() => ReadWith(read, connection, Short * 2));

		Assert.Contains(Stream, thrown.Message);
		Assert.Equal(3, _calls);
	}

	[Fact]
	public async Task a_read_that_stalls_part_way_is_read_again_from_the_start() {
		var quietFor = TimeSpan.FromSeconds(1);
		var stalled = new OpenReply();
		using var connection = Scripted(quietFor, async (call, _) => {
			if (call > 1) {
				return Reply.Messages(LastStreamPosition(2), EventRead(Stream, 0), EventRead(Stream, 1), EventRead(Stream, 2));
			}
			await stalled.Send(EventRead(Stream, 0));
			return stalled.Reply;
		});

		var slice = await ReadWith(nameof(connection.ReadStreamForwardAsync), connection, quietFor);

		Assert.Equal([0L, 1L, 2L], slice.Events.Select(e => e.EventNumber));
		Assert.Equal(2, _calls);
		await stalled.LetGo.WaitAsync(TestTimeouts.WaitFor);
	}

	[Fact]
	public async Task a_read_that_keeps_moving_outlasts_the_timeout() {
		var timeout = TimeSpan.FromSeconds(3);
		var slow = new OpenReply();
		using var connection = Scripted(timeout, (_, _) => Task.FromResult(slow.Reply));
		var started = TimeProvider.System.GetTimestamp();

		var reading = ReadWith(nameof(connection.ReadStreamForwardAsync), connection, timeout * 2);
		var sent = 0;
		while (TimeProvider.System.GetElapsedTime(started) < timeout * 1.5) {
			await slow.Send(EventRead(Stream, (ulong)sent++));
			await Task.Delay(100);
		}
		slow.End(global::Grpc.Core.StatusCode.OK);

		Assert.Equal(sent, (await reading).Events.Length);
		Assert.Equal(1, _calls);
	}

	[Fact]
	public async Task cancelling_a_silent_read_is_a_cancellation_and_is_not_retried() {
		using var cancel = new CancellationTokenSource();
		using var connection = Scripted(Timeout.InfiniteTimeSpan, (_, callEnded) => {
			cancel.CancelAfter(Short);
			return Silence(callEnded);
		});

		var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
			connection.ReadStreamForwardAsync(Stream, 0, 3, cancel.Token).WaitAsync(TestTimeouts.WaitFor));

		Assert.Equal(cancel.Token, thrown.CancellationToken);
		Assert.Equal(1, _calls);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(-5000)]
	public void a_timeout_that_is_not_positive_is_refused(int milliseconds) =>
		Assert.Throws<ArgumentOutOfRangeException>(() =>
			Scripted(TimeSpan.FromMilliseconds(milliseconds), (_, callEnded) => Silence(callEnded)));
}
