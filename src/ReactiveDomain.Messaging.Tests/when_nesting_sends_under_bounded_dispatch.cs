using System.Runtime.CompilerServices;
using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Testing;
using Xunit;

namespace ReactiveDomain.Messaging.Tests;

/// <summary>
/// Pins the deadlock-freedom coupling: bounded per-message dispatch is safe only because a
/// response-bearing nested send runs inline on its sender's flow. Every case here runs with one
/// admission slot, where a nested send that queued would starve deterministically.
/// </summary>
// ReSharper disable once InconsistentNaming
public sealed class when_nesting_sends_under_bounded_dispatch : IDisposable {
	private static readonly TimeSpan AckTimeout = TimeSpan.FromMilliseconds(500);
	private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(10);

	private readonly List<IDisposable> _disposables = [];

	private Dispatcher NewDispatcher(uint queueCount = 1, int? maxInFlight = 1, [CallerMemberName] string name = "") {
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
	public void one_slot_with_a_nested_blocking_send_still_completes() {
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocTypedCommandHandler<TestCommands.Command1, CommandResponse>(parent => {
			dispatcher.TrySend(new TestCommands.Command2(), out var childResponse);
			return childResponse is Success ? parent.Succeed() : parent.Fail((childResponse as Fail)?.Exception);
		}));
		dispatcher.Subscribe(new AdHocTypedCommandHandler<TestCommands.Command2, CommandResponse>(child => child.Succeed()));

		dispatcher.TrySend(new TestCommands.Command1(), out var response);

		Assert.IsType<Success>(response);
	}

	[Fact]
	public async Task one_slot_with_a_nested_send_after_an_await_still_completes() {
		// The inline marker must survive the handler's await: detection by thread would miss this.
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command1>(async (parent, _) => {
			await Task.Yield();
			var childResponse = await dispatcher.SendAsync(new TestCommands.Command2());
			return childResponse is Success ? parent.Succeed() : parent.Fail((childResponse as Fail)?.Exception);
		}));
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command2>(async (child, _) => {
			await Task.Yield();
			return child.Succeed();
		}));

		var response = await dispatcher.SendAsync(new TestCommands.Command1());

		Assert.IsType<Success>(response);
	}

	[Fact]
	public async Task one_slot_with_a_mixed_depth_chain_still_completes() {
		// Sync parent → async child → sync grandchild, one slot: the whole chain is one call flow.
		var dispatcher = NewDispatcher();
		dispatcher.Subscribe(new AdHocTypedCommandHandler<TestCommands.Command1, CommandResponse>(parent => {
			dispatcher.TrySend(new TestCommands.Command2(), out var childResponse);
			return childResponse is Success ? parent.Succeed() : parent.Fail((childResponse as Fail)?.Exception);
		}));
		dispatcher.Subscribe(new AdHocAsyncHandler<TestCommands.Command2>(async (child, _) => {
			await Task.Yield();
			var grandchildResponse = await dispatcher.SendAsync(new TestCommands.Command3());
			return grandchildResponse is Success ? child.Succeed() : child.Fail((grandchildResponse as Fail)?.Exception);
		}));
		dispatcher.Subscribe(new AdHocTypedCommandHandler<TestCommands.Command3, CommandResponse>(grandchild => grandchild.Succeed()));

		var response = await dispatcher.SendAsync(new TestCommands.Command1());

		Assert.IsType<Success>(response);
	}

	/// <summary>
	/// The lanes are what serialize a queue-affine command against its key in arrival order, so a
	/// nested one is never pulled inline — from a sync or an async handler alike. Behind its blocked
	/// sender on the same lane, the send fails without the child having run: affinity is preserved
	/// over liveness. The queued child is not dropped — it drains once its sender frees the lane —
	/// so the posture is asserted at the moment the nested send failed, not after.
	/// </summary>
	[Fact]
	public async Task a_nested_same_lane_affine_send_keeps_the_documented_posture() {
		var dispatcher = NewDispatcher();
		var affineChildRan = 0;
		var childHadRunWhenSendFailed = true;
		dispatcher.Subscribe(new AdHocAsyncHandler<AffineParent>(async (parent, _) => {
			await Task.Yield();
			var childResponse = await dispatcher.SendAsync(new AffineChild());
			childHadRunWhenSendFailed = Interlocked.CompareExchange(ref affineChildRan, 0, 0) != 0;
			return childResponse is Success ? parent.Succeed() : parent.Fail((childResponse as Fail)?.Exception);
		}));
		dispatcher.Subscribe(new AdHocTypedCommandHandler<AffineChild, CommandResponse>(child => {
			Interlocked.Increment(ref affineChildRan);
			return child.Succeed();
		}));

		var response = await dispatcher.SendAsync(new AffineParent());

		var fail = Assert.IsType<Fail>(response);
		Assert.IsType<CommandNotHandledException>(fail.Exception);
		Assert.False(childHadRunWhenSendFailed);
	}

	/// <summary>
	/// A non-affine command's ack window opens when it is handed to the bus, not at the send: held out
	/// of the one admission slot past its whole ack timeout, it completes once the slot frees instead
	/// of failing as unhandled. Admission wait is global scheduling, not the command's queue — only a
	/// queue-affine command's lane wait counts against its ack timeout.
	/// </summary>
	[Fact]
	public async Task admission_wait_does_not_count_against_the_ack_timeout() {
		var dispatcher = NewDispatcher();
		using var blockerStarted = new ManualResetEventSlim();
		using var releaseBlocker = new ManualResetEventSlim();
		dispatcher.Subscribe(new AdHocTypedCommandHandler<TestCommands.Command1, CommandResponse>(blocker => {
			blockerStarted.Set();
			releaseBlocker.Wait(ResponseTimeout);
			return blocker.Succeed();
		}));
		dispatcher.Subscribe(new AdHocTypedCommandHandler<TestCommands.Command2, CommandResponse>(held => held.Succeed()));

		var blocker = dispatcher.SendAsync(new TestCommands.Command1());
		Assert.True(blockerStarted.Wait(ResponseTimeout));
		var held = dispatcher.SendAsync(new TestCommands.Command2());
		await Task.Delay(AckTimeout * 2);
		releaseBlocker.Set();

		Assert.IsType<Success>(await held);
		Assert.IsType<Success>(await blocker);
	}

	public void Dispose() {
		foreach (var disposable in _disposables)
			disposable.Dispose();
	}

	private sealed record AffineParent : Command, IQueueAffineMessage {
		public int QueueId => 0;
	}

	private sealed record AffineChild : Command, IQueueAffineMessage {
		public int QueueId => 0;
	}
}
