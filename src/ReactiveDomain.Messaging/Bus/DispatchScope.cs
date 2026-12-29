namespace ReactiveDomain.Messaging.Bus;

/// <summary>
/// The ambient marker for "this flow is inside a publisher's dispatch of a message", carried by
/// <see cref="AsyncLocal{T}"/> so it survives awaits inside an async handler.
/// </summary>
/// <remarks>
/// Three duties: inline-send detection (a response-bearing send from inside a handler runs inline
/// on this flow instead of queueing behind its own sender), collection of async handler tasks so
/// the dispatching lane or admission slot is held until the handler completes, and self-stop
/// detection during shutdown. The scope is pushed around the synchronous bus publish only; an async
/// handler's continuations keep the value their invocation captured, so detection works after the
/// handler's first await while the dispatcher's own flow is already clean.
/// </remarks>
internal sealed class DispatchScope {
	private static readonly AsyncLocal<DispatchScope?> Ambient = new();

	private readonly object _tasksLock = new();
	private List<Task>? _tasks;

	internal MultiQueuedPublisher Publisher { get; }

	/// <summary>The affine lane this dispatch runs on, or null for non-affine per-message dispatch.</summary>
	internal int? LaneIndex { get; }

	private DispatchScope(MultiQueuedPublisher publisher, int? laneIndex) {
		Publisher = publisher;
		LaneIndex = laneIndex;
	}

	internal static DispatchScope? Current => Ambient.Value;

	/// <summary>Enters a dispatch: the returned scope is ambient until <see cref="Pop"/>.</summary>
	internal static DispatchScope Push(MultiQueuedPublisher publisher, int? laneIndex) {
		var scope = new DispatchScope(publisher, laneIndex);
		Ambient.Value = scope;
		return scope;
	}

	/// <summary>
	/// Leaves the dispatch on the dispatcher's own flow. Handler continuations captured while the
	/// scope was ambient keep it; only this flow is cleared.
	/// </summary>
	internal static void Pop(DispatchScope scope) {
		if (ReferenceEquals(Ambient.Value, scope))
			Ambient.Value = null;
	}

	/// <summary>Attaches an async handler's task to the ambient scope; false when no scope is ambient.</summary>
	internal static bool TryAttach(Task handlerTask) {
		var scope = Ambient.Value;
		if (scope is null)
			return false;
		lock (scope._tasksLock) {
			(scope._tasks ??= []).Add(handlerTask);
		}
		return true;
	}

	/// <summary>
	/// Completes when every attached handler task has completed, tasks attached while waiting
	/// included — a handler may inline-send a nested command whose own async handler attaches here
	/// after the wait began.
	/// </summary>
	internal async Task WhenAllHandlers() {
		while (true) {
			Task[] pending;
			lock (_tasksLock) {
				if (_tasks is null || _tasks.Count == 0)
					return;
				pending = [.. _tasks];
				_tasks.Clear();
			}
			// Faulted tasks are impossible by construction (the async wrapper maps every failure to
			// a Fail response), but observe defensively so a bug cannot become an unobserved throw.
			try {
				await Task.WhenAll(pending).ConfigureAwait(false);
			} catch {
				// Observed; the response protocol already carried the failure.
			}
		}
	}
}
