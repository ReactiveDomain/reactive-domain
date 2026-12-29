using System.Collections.Concurrent;
using System.Threading.Tasks.Sources;

namespace ReactiveDomain.Messaging.Bus;

/// <summary>
/// The per-command response source behind <see cref="CommandTracker"/>: completed exactly once by
/// the tracker, consumed exactly once by the send that registered the command.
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
	/// <summary>
	/// The response as an awaitable. Single-consume: await it, or convert it to a task, exactly once.
	/// </summary>
	ValueTask<CommandResponse> Consume();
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

	public bool TrySetResult(CommandResponse response) => _tcs.TrySetResult(response);
	public bool TrySetException(Exception exception) => _tcs.TrySetException(exception);
	public bool TrySetCanceled() => _tcs.TrySetCanceled();
	public ValueTask<CommandResponse> Consume() => new(_tcs.Task);
}

/// <summary>
/// The pooled source: a <see cref="ManualResetValueTaskSourceCore{T}"/> recycled after its single
/// consumer observes the result, so the per-command allocation disappears on the hot path.
/// </summary>
/// <remarks>
/// Completion races are settled by an interlocked claim: the first TrySet wins, later ones return
/// false — a stale timeout against a completed command is normal, not an error. Consumption misuse
/// (a second await, or an await against a recycled source) throws deterministically through the
/// core's token check. A source is recycled only by its consumer's <see cref="GetResult"/>; one
/// that is never consumed is simply never returned to the pool.
/// </remarks>
internal sealed class PooledCommandCompletionSource : ICommandCompletionSource, IValueTaskSource<CommandResponse> {
	private static readonly ConcurrentQueue<PooledCommandCompletionSource> Pool = new();

	private ManualResetValueTaskSourceCore<CommandResponse> _core;
	private int _completed;
	private int _consumed;

	private PooledCommandCompletionSource() {
		// Completed on the manager's queue thread, which pumps every in-flight command's ack and
		// response; a continuation run inline there would stall all of them.
		_core.RunContinuationsAsynchronously = true;
	}

	/// <summary>A source ready for one command: from the pool, or fresh.</summary>
	internal static PooledCommandCompletionSource Rent() {
		if (!Pool.TryDequeue(out var source))
			source = new PooledCommandCompletionSource();
		// Reset here, not at recycle: between recycle and the next rent a stale Consume() must keep
		// failing on the claimed flag rather than minting a token for a lifetime it does not own.
		Interlocked.Exchange(ref source._consumed, 0);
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

	/// <remarks>One claim per lifetime: a second call — the same send consuming twice, or a stale
	/// holder of a recycled source — throws without reading the live lifetime's token, so it can
	/// never await a response that belongs to another command.</remarks>
	public ValueTask<CommandResponse> Consume() {
		if (Interlocked.CompareExchange(ref _consumed, 1, 0) != 0)
			throw new InvalidOperationException("The command's response source was already consumed.");
		return new(this, _core.Version);
	}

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
