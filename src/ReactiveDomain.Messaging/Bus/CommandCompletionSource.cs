using System.Collections.Concurrent;
using System.Threading.Tasks.Sources;

namespace ReactiveDomain.Messaging.Bus;

/// <summary>
/// The per-command response source behind <see cref="CommandTracker"/>: completed exactly once by
/// the tracker. The consumer's awaitable is minted when the source is created, not through this
/// interface, so a holder of the source alone can complete it but never consume it.
/// </summary>
/// <remarks>
/// Two implementations sit behind this seam: the pooled <see cref="PooledCommandCompletionSource"/>
/// (the default) and <see cref="TcsCommandCompletionSource"/>, kept as the revert path via the
/// AppContext switch <c>ReactiveDomain.Messaging.UseTaskCompletionSourceForCommands</c> and for
/// registrations that never consume (fire-and-forget).
/// </remarks>
internal interface ICommandCompletionSource {
	/// <summary>Completes with the response; false when already completed.</summary>
	bool TrySetResult(CommandResponse response);
	/// <summary>Faults the consumer with <paramref name="exception"/>; false when already completed.</summary>
	bool TrySetException(Exception exception);
	/// <summary>Cancels the consumer; false when already completed.</summary>
	bool TrySetCanceled();
}

/// <summary>The <see cref="TaskCompletionSource{T}"/>-backed source: unpooled, multi-await-safe.</summary>
internal sealed class TcsCommandCompletionSource : ICommandCompletionSource {
	private readonly TaskCompletionSource<CommandResponse> _tcs;

	/// <summary>Wraps an existing source, completed on the manager's queue thread — hence the
	/// requirement that it run continuations asynchronously.</summary>
	internal TcsCommandCompletionSource(TaskCompletionSource<CommandResponse> tcs) {
		_tcs = tcs;
	}

	internal TcsCommandCompletionSource()
		: this(new TaskCompletionSource<CommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously)) {
	}

	/// <summary>The response as a task; unpooled, so awaiting it any number of times is safe.</summary>
	internal Task<CommandResponse> Task => _tcs.Task;

	public bool TrySetResult(CommandResponse response) => _tcs.TrySetResult(response);
	public bool TrySetException(Exception exception) => _tcs.TrySetException(exception);
	public bool TrySetCanceled() => _tcs.TrySetCanceled();
}

/// <summary>
/// The pooled source: a <see cref="ManualResetValueTaskSourceCore{T}"/> recycled after its single
/// consumer observes the result, so the per-command allocation disappears on the hot path.
/// </summary>
/// <remarks>
/// Completion races are settled by an interlocked claim: the first TrySet wins, later ones return
/// false — a stale timeout against a completed command is normal, not an error. The consumer's
/// <see cref="ValueTask{T}"/> is minted exactly once, inside <see cref="Rent"/>, while nothing else
/// can reach the instance, so a second consumer token against a live lifetime cannot be
/// constructed; the one representable misuse — re-awaiting that ValueTask after its result was
/// observed — carries an expired token the core rejects deterministically, whatever command holds
/// the recycled source by then. A source returns to the pool only when its consumer observed a
/// completed result, so nothing that can still reach it is live; one that is never consumed is
/// simply never returned.
/// </remarks>
internal sealed class PooledCommandCompletionSource : ICommandCompletionSource, IValueTaskSource<CommandResponse> {
	private static readonly ConcurrentQueue<PooledCommandCompletionSource> Pool = new();

	private ManualResetValueTaskSourceCore<CommandResponse> _core;
	private int _completed;

	private PooledCommandCompletionSource() {
		// Completed on the manager's queue thread, which pumps every in-flight command's ack and
		// response; a continuation run inline there would stall all of them.
		_core.RunContinuationsAsynchronously = true;
	}

	/// <summary>A source ready for one command, with that lifetime's only consumer handle.</summary>
	internal static PooledCommandCompletionSource Rent(out ValueTask<CommandResponse> response) {
		if (!Pool.TryDequeue(out var source))
			source = new PooledCommandCompletionSource();
		response = new ValueTask<CommandResponse>(source, source._core.Version);
		return source;
	}

	public bool TrySetResult(CommandResponse response) {
		if (Interlocked.CompareExchange(ref _completed, 1, 0) != 0)
			return false;
		_core.SetResult(response);
		return true;
	}

	public bool TrySetException(Exception exception) {
		if (Interlocked.CompareExchange(ref _completed, 1, 0) != 0)
			return false;
		_core.SetException(exception);
		return true;
	}

	public bool TrySetCanceled() => TrySetException(new TaskCanceledException());

	/// <summary>Observes the result and recycles the source — only when the token matched and the
	/// result was really there, so neither a stale consumer nor a premature blocking GetResult can
	/// push a live source back to the pool.</summary>
	public CommandResponse GetResult(short token) {
		var recycle = token == _core.Version && _core.GetStatus(token) != ValueTaskSourceStatus.Pending;
		try {
			return _core.GetResult(token);
		} finally {
			if (recycle) {
				_core.Reset();
				Interlocked.Exchange(ref _completed, 0);
				Pool.Enqueue(this);
			}
		}
	}

	public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

	public void OnCompleted(Action<object?> continuation, object? state, short token,
		ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
}
