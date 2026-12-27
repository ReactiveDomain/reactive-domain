using ReactiveDomain.EventStore;
using Xunit;
using static ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Runs alone, because its tests cap the process-wide thread pool.</summary>
[CollectionDefinition(nameof(CappedThreadPoolCollection), DisableParallelization = true)]
public sealed class CappedThreadPoolCollection;

/// <summary>
/// Shows what the asynchronous roles are for, on a thread pool that cannot grow: awaited calls all
/// complete, while synchronous calls holding every pool thread leave none to complete them.
/// </summary>
/// <remarks>
/// The outcome of each test follows from the order things are queued in, not from how long they take;
/// <see cref="TestTimeouts.WaitFor"/> only bounds a broken run.
/// </remarks>
[Collection(nameof(CappedThreadPoolCollection))]
public sealed class GrpcConnectionWrapperStarvationTests {
	private const string Stream = "account-123";
	// The runtime refuses a maximum below the processor count, and the test host keeps a pool thread or two.
	private static readonly int PoolThreads = Math.Max(4, Environment.ProcessorCount);

	private readonly TaskCompletionSource _storeAnswers = new(TaskCreationOptions.RunContinuationsAsynchronously);

	private GrpcConnectionWrapper ConnectWarm(Action callReachedStore) {
		var warm = false;
		var connection = new ScriptedGrpcStore {
			Answer = async (method, _) => {
				if (warm) {
					callReachedStore();
					await _storeAnswers.Task.ConfigureAwait(false);
					await BehindEverythingQueued();
				}
				return Reply.Messages(method == Append
					? [Appended(0, 1)]
					: [LastStreamPosition(0), EventRead(Stream, 0)]);
			}
		}.Connect();
		// Connecting needs the pool too, and is not what is under test.
		connection.ReadStreamForward(Stream, 0, 1);
		connection.AppendToStream(Stream, ExpectedVersion.Any, null, NewEvent());
		warm = true;
		return connection;
	}

	/// <summary>Resumes on the pool, after all the work already in its shared queue.</summary>
	/// <remarks>Not <c>Task.Yield()</c>, which on a pool thread queues to that thread and so can overtake a queued call.</remarks>
	private static Task BehindEverythingQueued() {
		var resumed = new TaskCompletionSource();
		ThreadPool.UnsafeQueueUserWorkItem(static t => t.SetResult(), resumed, preferLocal: false);
		return resumed.Task;
	}

	private static EventData NewEvent() => new(Guid.NewGuid(), "Scripted", true, [1], [2]);

	[Fact]
	public Task awaited_calls_complete_when_they_far_outnumber_the_pool_threads() => OffThePool(() => {
		var calls = PoolThreads * 8;
		using var allInFlight = new CountdownEvent(calls);
		using var connection = ConnectWarm(() => allInFlight.Signal());
		using var pool = new CappedPool(PoolThreads);

		var pending = Enumerable.Range(0, calls).Select(i => Task.Run(async () => {
			if (i % 2 == 0) {
				Assert.Single((await connection.ReadStreamForwardAsync(Stream, 0, 1)).Events);
			} else {
				Assert.Equal(0, (await connection.AppendToStreamAsync(Stream, ExpectedVersion.Any, [NewEvent()])).NextExpectedVersion);
			}
		})).ToArray();

		// More calls waiting on the store at once than there are threads to hold them.
		Assert.True(allInFlight.Wait(TestTimeouts.WaitFor), $"{allInFlight.CurrentCount} of {calls} calls never reached the store.");
		_storeAnswers.SetResult();

		Assert.True(Task.WaitAll(pending, TestTimeouts.WaitFor), "Awaited calls did not complete.");
	});

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task sync_calls_as_numerous_as_the_pool_threads_complete_only_once_the_pool_may_grow(bool append) => OffThePool(() => {
		using var connection = ConnectWarm(() => { });
		using var pool = new CappedPool(PoolThreads);

		// The pool takes work in the order it was queued. Queued before the store answers, these calls take
		// every free thread before the pool gets to an answer, and each holds its thread until it has one.
		// The test host may be sitting on pool threads of its own: that leaves a call queued, not a thread free.
		var pending = Enumerable.Range(0, PoolThreads).Select(_ => Task.Run(() => {
			if (append) {
				connection.AppendToStream(Stream, ExpectedVersion.Any, null, NewEvent());
			} else {
				connection.ReadStreamForward(Stream, 0, 1);
			}
		})).ToArray();
		_storeAnswers.SetResult();

		// No length of wait can fail this while the calls block; it is here so that calls which stop
		// blocking are given the chance to be caught.
		Assert.Equal(-1, Task.WaitAny(pending, TimeSpan.FromMilliseconds(250)));

		pool.Release();
		Assert.True(Task.WaitAll(pending, TestTimeouts.WaitFor), "Sync calls did not complete after the pool could grow.");
	});

	/// <summary>Runs the test body on a thread of its own, so the body never holds one of the capped pool's.</summary>
	private static Task OffThePool(Action body) =>
		Task.Factory.StartNew(body, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

	private sealed class CappedPool : IDisposable {
		private readonly (int Worker, int Io) _min;
		private readonly (int Worker, int Io) _max;

		public CappedPool(int threads) {
			ThreadPool.GetMinThreads(out _min.Worker, out _min.Io);
			ThreadPool.GetMaxThreads(out _max.Worker, out _max.Io);
			Assert.True(ThreadPool.SetMinThreads(threads, _min.Io));
			Assert.True(ThreadPool.SetMaxThreads(threads, _max.Io));
		}

		/// <summary>Lets the pool grow past the cap at once; up to its minimum it does not ration new threads.</summary>
		public void Release() {
			ThreadPool.SetMaxThreads(_max.Worker, _max.Io);
			ThreadPool.SetMinThreads(PoolThreads * 4, _min.Io);
		}

		public void Dispose() {
			ThreadPool.SetMaxThreads(_max.Worker, _max.Io);
			ThreadPool.SetMinThreads(_min.Worker, _min.Io);
		}
	}
}
