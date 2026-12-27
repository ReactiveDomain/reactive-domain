using Grpc.Core;
using ReactiveDomain.EventStore;
using Xunit;
using static ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>
/// Holds the asynchronous surface of <see cref="GrpcConnectionWrapper"/> to its synchronous surface: the
/// same store replies must give the same slices and the same exceptions through either.
/// </summary>
public sealed class GrpcConnectionWrapperAsyncTests {
	private const string Stream = "account-123";

	private static EventData NewEvent() => new(Guid.NewGuid(), "Scripted", true, [1], [2]);

	private static GrpcConnectionWrapper Scripted(params Reply[] replies) {
		var remaining = new Queue<Reply>(replies);
		return new ScriptedGrpcStore { Answer = (_, _) => Task.FromResult(remaining.Dequeue()) }.Connect();
	}

	public static TheoryData<string, long, long> Reads => new() {
		{ "a page short of the end", 0, 2 },
		{ "a page reaching the end", 0, 3 },
		{ "no end reported", 0, 3 },
		{ "past the end", 7, 3 },
		{ "nothing resolved, end looked up", 0, 3 },
		{ "nothing resolved, stream gone at look up", 0, 3 },
		{ "missing", 0, 3 },
	};

	private static Reply[] RepliesFor(string read, bool forward) {
		byte[] First(ulong number) => EventRead(Stream, forward ? number : 9 - number);
		return read switch {
			"a page short of the end" => [Reply.Messages(LastStreamPosition(9), First(0), First(1))],
			"a page reaching the end" => [Reply.Messages(LastStreamPosition(2), First(0), First(1), First(2))],
			"no end reported" => [Reply.Messages(First(0), First(1), First(2))],
			"past the end" => [Reply.Messages(LastStreamPosition(2))],
			"nothing resolved, end looked up" => [Reply.Messages(NothingRead()), Reply.Messages(EventRead(Stream, 4))],
			"nothing resolved, stream gone at look up" => [Reply.Messages(NothingRead()), Reply.Messages(StreamNotFound(Stream))],
			"missing" => [Reply.Messages(StreamNotFound(Stream))],
			_ => throw new ArgumentOutOfRangeException(nameof(read), read, null)
		};
	}

	[Theory]
	[MemberData(nameof(Reads))]
	public async Task reading_forward_gives_the_slice_the_sync_read_gives(string read, long start, long count) {
		using var sync = Scripted(RepliesFor(read, forward: true));
		using var async = Scripted(RepliesFor(read, forward: true));

		AssertSameSlice(
			sync.ReadStreamForward(Stream, start, count),
			await async.ReadStreamForwardAsync(Stream, start, count));
	}

	[Theory]
	[MemberData(nameof(Reads))]
	public async Task reading_backward_gives_the_slice_the_sync_read_gives(string read, long start, long count) {
		using var sync = Scripted(RepliesFor(read, forward: false));
		using var async = Scripted(RepliesFor(read, forward: false));

		AssertSameSlice(
			sync.ReadStreamBackward(Stream, start, count),
			await async.ReadStreamBackwardAsync(Stream, start, count));
	}

	private static void AssertSameSlice(StreamEventsSlice expected, StreamEventsSlice actual) {
		Assert.Equal(expected.GetType(), actual.GetType());
		Assert.Equal(expected.Stream, actual.Stream);
		Assert.Equal(expected.FromEventNumber, actual.FromEventNumber);
		Assert.Equal(expected.ReadDirection, actual.ReadDirection);
		Assert.Equal(expected.Events.Select(e => e.EventNumber), actual.Events.Select(e => e.EventNumber));
		Assert.Equal(expected.NextEventNumber, actual.NextEventNumber);
		Assert.Equal(expected.LastEventNumber, actual.LastEventNumber);
		Assert.Equal(expected.IsEndOfStream, actual.IsEndOfStream);
	}

	[Fact]
	public async Task a_read_carries_the_events_and_the_stream_end() {
		using var connection = Scripted(Reply.Messages(LastStreamPosition(9), EventRead(Stream, 0), EventRead(Stream, 1)));

		var slice = await connection.ReadStreamForwardAsync(Stream, 0, 2);

		Assert.Equal([0L, 1L], slice.Events.Select(e => e.EventNumber));
		Assert.Equal(2, slice.NextEventNumber);
		Assert.Equal(9, slice.LastEventNumber);
		Assert.False(slice.IsEndOfStream);
	}

	[Fact]
	public async Task a_deleted_stream_reads_as_a_deleted_slice() {
		using var connection = Scripted(Reply.StreamDeleted(Stream), Reply.StreamDeleted(Stream));

		Assert.IsType<StreamDeletedSlice>(await connection.ReadStreamForwardAsync(Stream, 0, 1));
		Assert.IsType<StreamDeletedSlice>(await connection.ReadStreamBackwardAsync(Stream, StreamPosition.End, 1));
	}

	[Fact]
	public async Task append_reports_the_version_and_position_the_store_reported() {
		using var connection = Scripted(Reply.Messages(Appended(revision: 5, position: 77)));

		var written = await connection.AppendToStreamAsync(Stream, 4, [NewEvent()]);

		Assert.Equal(5, written.NextExpectedVersion);
		Assert.Equal(new Position(77, 77), written.LogPosition);
	}

	[Fact]
	public async Task append_enumerates_the_events_once_before_returning() {
		var enumerations = 0;
		IEnumerable<EventData> Events() {
			enumerations++;
			yield return NewEvent();
			yield return NewEvent();
		}
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var connection = new ScriptedGrpcStore {
			Answer = async (_, _) => {
				await gate.Task;
				return Reply.Messages(Appended(1, 1));
			}
		}.Connect();

		var append = connection.AppendToStreamAsync(Stream, ExpectedVersion.Any, Events());

		Assert.Equal(1, enumerations);
		gate.SetResult();
		await append;
		Assert.Equal(1, enumerations);
	}

	[Fact]
	public async Task deletes_go_to_their_own_rpc() {
		var called = new List<string>();
		using var connection = new ScriptedGrpcStore {
			Answer = (method, _) => {
				called.Add(method);
				return Task.FromResult(Reply.Messages(Deleted()));
			}
		}.Connect();

		await connection.DeleteStreamAsync(Stream, ExpectedVersion.Any);
		await connection.HardDeleteStreamAsync(Stream, ExpectedVersion.Any);

		Assert.Equal([Delete, Tombstone], called);
	}

	private static readonly Dictionary<string, (Action<GrpcConnectionWrapper> Sync, Func<GrpcConnectionWrapper, Task> Async)> Calls = new() {
		["append"] = (
			c => c.AppendToStream(Stream, 3, null, NewEvent()),
			c => c.AppendToStreamAsync(Stream, 3, [NewEvent()])),
		["read forward"] = (
			c => c.ReadStreamForward(Stream, 0, 1),
			c => c.ReadStreamForwardAsync(Stream, 0, 1)),
		["read backward"] = (
			c => c.ReadStreamBackward(Stream, 0, 1),
			c => c.ReadStreamBackwardAsync(Stream, 0, 1)),
		["delete"] = (
			c => c.DeleteStream(Stream, 3),
			c => c.DeleteStreamAsync(Stream, 3)),
		["hard delete"] = (
			c => c.HardDeleteStream(Stream, 3),
			c => c.HardDeleteStreamAsync(Stream, 3)),
	};

	public static TheoryData<string> CallNames => new(Calls.Keys);

	[Theory]
	[InlineData("append")]
	[InlineData("delete")]
	[InlineData("hard delete")]
	public async Task a_version_conflict_throws_what_the_sync_call_throws(string call) {
		using var sync = Scripted(Reply.WrongExpectedVersion(Stream, expected: 3, actual: 9));
		using var async = Scripted(Reply.WrongExpectedVersion(Stream, expected: 3, actual: 9));

		var expected = Assert.Throws<WrongExpectedVersionException>(() => Calls[call].Sync(sync));
		var actual = await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Calls[call].Async(async));

		Assert.Equal(expected.Message, actual.Message);
		Assert.Equal(expected.InnerException!.GetType(), actual.InnerException!.GetType());
	}

	[Theory]
	[MemberData(nameof(CallNames))]
	public async Task an_unavailable_store_throws_what_the_sync_call_throws(string call) {
		using var sync = Scripted(Reply.Fault(StatusCode.Unavailable));
		using var async = Scripted(Reply.Fault(StatusCode.Unavailable));

		var expected = Assert.Throws<RpcException>(() => Calls[call].Sync(sync));
		var actual = await Assert.ThrowsAsync<RpcException>(() => Calls[call].Async(async));

		Assert.Equal(StatusCode.Unavailable, expected.StatusCode);
		Assert.Equal(expected.StatusCode, actual.StatusCode);
	}

	[Fact]
	public async Task out_of_range_arguments_throw_what_the_sync_calls_throw() {
		using var connection = Scripted();

		await AssertSame(() => connection.ReadStreamForward(Stream, -1, 1), () => connection.ReadStreamForwardAsync(Stream, -1, 1));
		await AssertSame(() => connection.ReadStreamForward(Stream, 0, 1L + int.MaxValue), () => connection.ReadStreamForwardAsync(Stream, 0, 1L + int.MaxValue));
		await AssertSame(() => connection.ReadStreamBackward(Stream, -2, 1), () => connection.ReadStreamBackwardAsync(Stream, -2, 1));
		await AssertSame(() => connection.AppendToStream(Stream, -4), () => connection.AppendToStreamAsync(Stream, -4, []));

		static async Task AssertSame(Func<object> sync, Func<Task> async) {
			var expected = Assert.Throws<ArgumentOutOfRangeException>(sync);
			var actual = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async);
			Assert.Equal(expected.ParamName, actual.ParamName);
		}
	}

	private static readonly Dictionary<string, Func<GrpcConnectionWrapper, CancellationToken, Task>> Cancellable = new() {
		["append"] = (c, token) => c.AppendToStreamAsync(Stream, 3, [NewEvent()], token),
		["read forward"] = (c, token) => c.ReadStreamForwardAsync(Stream, 0, 1, token),
		["read backward"] = (c, token) => c.ReadStreamBackwardAsync(Stream, 0, 1, token),
		["delete"] = (c, token) => c.DeleteStreamAsync(Stream, 3, token),
		["hard delete"] = (c, token) => c.HardDeleteStreamAsync(Stream, 3, token),
	};

	[Theory]
	[MemberData(nameof(CallNames))]
	public async Task a_token_cancelled_beforehand_stops_the_call_reaching_the_store(string call) {
		var called = false;
		using var connection = new ScriptedGrpcStore {
			Answer = (_, _) => {
				called = true;
				return Task.FromResult(Reply.Fault(StatusCode.Internal));
			}
		}.Connect();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => Cancellable[call](connection, new CancellationToken(canceled: true)));

		Assert.False(called);
	}

	[Theory]
	[InlineData("append", false)]
	[InlineData("append", true)]
	[InlineData("read forward", false)]
	[InlineData("read backward", false)]
	[InlineData("delete", false)]
	[InlineData("hard delete", false)]
	public async Task cancelling_ends_a_call_the_store_never_answers(string call, bool batchAppend) {
		var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var connection = new ScriptedGrpcStore {
			SupportsBatchAppend = batchAppend,
			Answer = async (_, callToken) => {
				reached.TrySetResult();
				await Task.Delay(Timeout.Infinite, callToken);
				throw new InvalidOperationException("An infinite delay ended.");
			}
		}.Connect();
		using var cancel = new CancellationTokenSource();

		var pending = Cancellable[call](connection, cancel.Token);
		await reached.Task.WaitAsync(TestTimeouts.WaitFor);
		Assert.False(pending.IsCompleted);
		cancel.Cancel();

		var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeouts.WaitFor));
		Assert.Equal(cancel.Token, thrown.CancellationToken);
	}

	[Fact]
	public async Task cancelling_the_end_of_stream_look_up_ends_the_read() {
		var lookUpReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var reads = 0;
		using var connection = new ScriptedGrpcStore {
			Answer = async (_, callToken) => {
				if (Interlocked.Increment(ref reads) == 1) {
					return Reply.Messages(NothingRead());
				}
				lookUpReached.TrySetResult();
				await Task.Delay(Timeout.Infinite, callToken);
				throw new InvalidOperationException("An infinite delay ended.");
			}
		}.Connect();
		using var cancel = new CancellationTokenSource();

		var pending = connection.ReadStreamForwardAsync(Stream, 0, 1, cancel.Token);
		await lookUpReached.Task.WaitAsync(TestTimeouts.WaitFor);
		cancel.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeouts.WaitFor));
	}
}
