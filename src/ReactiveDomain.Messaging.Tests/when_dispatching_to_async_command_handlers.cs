using System.Runtime.CompilerServices;
using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Testing;
using Xunit;

namespace ReactiveDomain.Messaging.Tests;

/// <summary>
/// The async handler contract: ack at pickup, exactly one response, a faulted task and a thrown
/// exception sharing one Fail surface, the command's token reaching the handler, and one handler
/// per command type across both contracts.
/// </summary>
// ReSharper disable once InconsistentNaming
public sealed class when_dispatching_to_async_command_handlers : IDisposable {
	private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(10);

	private readonly List<IDisposable> _disposables = [];

	private Dispatcher NewDispatcher(uint queueCount = 1, int? maxInFlight = null, [CallerMemberName] string name = "") {
		var dispatcher = new Dispatcher(name, queueCount, false,
			defaultAckTimeout: AckTimeout, defaultResponseTimeout: ResponseTimeout, maxInFlight: maxInFlight);
		_disposables.Add(dispatcher);
		return dispatcher;
	}

	private sealed class AdHocAsyncHandler<T>(Func<T, CancellationToken, Task<CommandResponse>> handle)
		: IHandleCommandAsync<T> where T : class, ICommand {
		public Task<CommandResponse> HandleAsync(T command, CancellationToken cancellationToken)
			=> handle(command, cancellationToken);
	}

	[Fact]
	public async Task a_yielding_handler_completes_with_success() {
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(async (command, _) => {
			await Task.Yield();
			return command.Succeed();
		}));

		var response = await dispatcher.SendAsync(new TestCommands.Command1());

		Assert.IsType<Success>(response);
	}

	[Fact]
	public async Task a_faulted_handler_task_becomes_a_fail_carrying_the_exception() {
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(async (_, _) => {
			await Task.Yield();
			throw new InvalidOperationException("after the await");
		}));

		var response = await dispatcher.SendAsync(new TestCommands.Command1());

		var fail = Assert.IsType<Fail>(response);
		Assert.IsType<InvalidOperationException>(fail.Exception);
	}

	[Fact]
	public async Task an_exception_before_the_first_await_is_the_same_fail_surface() {
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(
			(_, _) => throw new InvalidOperationException("before any await")));

		var response = await dispatcher.SendAsync(new TestCommands.Command1());

		var fail = Assert.IsType<Fail>(response);
		Assert.IsType<InvalidOperationException>(fail.Exception);
	}

	[Fact]
	public async Task the_commands_token_reaches_the_handler() {
		var dispatcher = NewDispatcher();
		using var cts = new CancellationTokenSource();
		CancellationToken observed = default;
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.RemoteCancel>((command, token) => {
			observed = token;
			return Task.FromResult<CommandResponse>(command.Succeed());
		}));

		var response = await dispatcher.SendAsync(new TestCommands.RemoteCancel(cts.Token));

		Assert.IsType<Success>(response);
		Assert.Equal(cts.Token, observed);
	}

	[Fact]
	public async Task a_blocking_send_gets_the_async_handlers_response() {
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(async (command, _) => {
			await Task.Delay(10);
			return command.Succeed();
		}));

		var succeeded = await Task.Run(() => dispatcher.TrySend(new TestCommands.Command1(), out _));

		Assert.True(succeeded);
	}

	[Fact]
	public void a_second_handler_for_the_type_is_rejected_across_both_contracts() {
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(
			(command, _) => Task.FromResult<CommandResponse>(command.Succeed())));

		Assert.Throws<ExistingHandlerException>(() =>
			dispatcher.Subscribe(new AdHocCommandHandler<TestCommands.Command1>(_ => true)));
	}

	[Fact]
	public async Task an_awaiting_handler_does_not_hold_its_admission_slot_hostage_to_time() {
		// One slot: a handler that awaits must release the thread, and its own completion frees the
		// slot for the next command. Two sequential sends through one slot prove the slot cycles.
		var dispatcher = NewDispatcher(maxInFlight: 1);
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(async (command, _) => {
			await Task.Delay(25);
			return command.Succeed();
		}));

		var responses = await Task.WhenAll(
			dispatcher.SendAsync(new TestCommands.Command1()),
			dispatcher.SendAsync(new TestCommands.Command1()));

		Assert.All(responses, response => Assert.IsType<Success>(response));
	}

	public void Dispose() {
		foreach (var disposable in _disposables)
			disposable.Dispose();
	}
}
