using ReactiveDomain.EventStore;
using Xunit;
using static ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Runs alone, because its tests cap the process-wide thread pool.</summary>
[CollectionDefinition(nameof(CappedThreadPoolCollection), DisableParallelization = true)]
public sealed class CappedThreadPoolCollection;

/// <summary>Shows that awaited calls hold no thread, on a thread pool that cannot grow.</summary>
/// <remarks><see cref="TestTimeouts.WaitFor"/> only bounds a broken run.</remarks>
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

		public void Dispose() {
			ThreadPool.SetMaxThreads(_max.Worker, _max.Io);
			ThreadPool.SetMinThreads(_min.Worker, _min.Io);
		}
	}
}
