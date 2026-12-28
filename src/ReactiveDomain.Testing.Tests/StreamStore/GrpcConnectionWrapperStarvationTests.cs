using ReactiveDomain.EventStore;
using ReactiveDomain.Foundation;
using ReactiveDomain.Messaging.Bus;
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

	private GrpcConnectionWrapper ConnectWarm(Action callReachedStore, Func<Reply>? subscribed = null, Func<Reply>? read = null) {
		var warm = false;
		var connection = new ScriptedGrpcStore {
			Answer = async (method, _) => {
				if (warm) {
					callReachedStore();
					await _storeAnswers.Task.ConfigureAwait(false);
				}
				return method switch {
					Append => Reply.Messages(Appended(0, 1)),
					Subscribe => subscribed!(),
					_ when warm && read is not null => read(),
					_ => Reply.Messages(LastStreamPosition(0), EventRead(Stream, 0))
				};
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

	[Fact]
	public Task subscriptions_all_catch_up_when_they_far_outnumber_the_pool_threads() => OffThePool(() => {
		var subscriptions = PoolThreads * 8;
		using var allAsked = new CountdownEvent(subscriptions);
		using var allHandling = new CountdownEvent(subscriptions);
		var handlersFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var connection = ConnectWarm(() => allAsked.Signal(), () => Reply.Messages(
			Confirmed(), EventRead(Stream, 0), EventRead(Stream, 1), CaughtUp()));
		using var pool = new CappedPool(PoolThreads);

		var pending = Enumerable.Range(0, subscriptions).Select(_ => Task.Run(async () => {
			var seen = new List<long>();
			var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			using var subscription = await connection.SubscribeToStreamFromAsync(Stream, null, async (e, _) => {
				seen.Add(e.EventNumber);
				if (e.EventNumber == 0) {
					allHandling.Signal();
					await handlersFinish.Task;
				}
			}, live.SetResult);
			await live.Task;
			Assert.Equal([0L, 1L], seen);
		})).ToArray();

		// More subscribes waiting to be confirmed at once than there are threads to hold them, and then
		// more handlers part way through an event.
		Assert.True(allAsked.Wait(TestTimeouts.WaitFor), $"{allAsked.CurrentCount} of {subscriptions} subscribes never reached the store.");
		_storeAnswers.SetResult();
		Assert.True(allHandling.Wait(TestTimeouts.WaitFor), $"{allHandling.CurrentCount} of {subscriptions} never got an event.");
		handlersFinish.SetResult();

		Assert.True(Task.WaitAll(pending, TestTimeouts.WaitFor), "Not every subscription caught up.");
	});

	[Fact]
	public Task read_models_all_start_when_they_far_outnumber_the_pool_threads() => OffThePool(() => {
		var models = PoolThreads * 4;
		using var allReading = new CountdownEvent(models);
		using var connection = ConnectWarm(() => { if (!allReading.IsSet) { allReading.Signal(); } },
			() => Reply.Messages(Confirmed(), CaughtUp()), () => Reply.Messages(StreamNotFound(Stream)));
		var configured = new ConfiguredConnection(connection, new PrefixedCamelCaseStreamNameBuilder(), new JsonMessageSerializer());
		var started = Enumerable.Range(0, models).Select(i => new Model($"model{i}", configured)).ToArray();
		using var pool = new CappedPool(PoolThreads);

		foreach (var model in started) {
			model.StartAsync(Stream);
		}

		Assert.True(allReading.Wait(TestTimeouts.WaitFor), $"{allReading.CurrentCount} of {models} reads never reached the store.");
		_storeAnswers.SetResult();
		Assert.True(Task.WaitAll(started.Select(m => (Task)m.IsLive).ToArray(), TestTimeouts.WaitFor), "Not every read model went live.");
		foreach (var model in started) {
			model.Dispose();
		}
	});

	private sealed class Model(string name, IConfiguredConnection connection) : ReadModelBase(name, connection);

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
