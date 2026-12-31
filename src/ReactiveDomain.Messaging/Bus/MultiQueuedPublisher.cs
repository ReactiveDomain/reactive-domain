using System.Diagnostics;
using System.Threading.Channels;
using ReactiveDomain.Logging;

namespace ReactiveDomain.Messaging.Bus;

public class MultiQueuedPublisher : ICommandPublisher, IPublisher, IDisposable {
	private static readonly ILogger _log = LogManager.GetLogger("ReactiveDomain");
	private readonly CommandManager _manager;
	private readonly IBus _bus;
	private readonly LaterService _laterService;
	private readonly InMemoryBus _timeoutBus;

	private readonly Channel<IMessage>[]? _affineLanes;
	private readonly Channel<IMessage>? _admission;
	private readonly Thread[] _pumps = [];
	private long _inFlight;
	private long _abandoned;
	private volatile bool _stopping;

	/// <summary>How long <see cref="Dispose()"/> waits for in-flight dispatches before giving up.</summary>
	public static readonly TimeSpan DefaultStopWaitTimeout = QueuedHandler.DefaultStopWaitTimeout;

	/// <summary>True when nothing is queued or executing on this publisher's dispatch machinery.</summary>
	public bool Idle => Interlocked.Read(ref _inFlight) == 0;

	/// <summary>Messages dropped by shutdown: abandoned in a lane, or published after stop.</summary>
	internal long AbandonedCount => Interlocked.Read(ref _abandoned);

	/// <summary>
	/// Creates a publisher that publishes to <paramref name="bus"/>, and sends commands with the
	/// default timeouts supplied here.
	/// </summary>
	/// <param name="bus">The bus messages are published on.</param>
	/// <param name="queueCount">The number of affine lanes; zero publishes everything on the calling
	/// thread. With lanes, an <see cref="IQueueAffineMessage"/> is serialized on the lane its
	/// <c>QueueId</c> hashes to, in arrival order, while every other message is dispatched as it
	/// arrives on the publisher's own worker threads, <paramref name="maxInFlight"/> of them — never
	/// the thread pool, so dispatch keeps moving when callers have the pool saturated. Handlers run
	/// off the sender's thread: ambient <see cref="AsyncLocal{T}"/> state set by the sender does not
	/// reach them, so anything a handler needs travels on the message. A response-bearing command a
	/// handler sends with <see cref="Send"/>, <see cref="TrySend"/> or <see cref="SendAsync"/> runs
	/// inline on the handler's own flow rather than queueing behind its sender, while
	/// <see cref="TrySendAsync"/> still enqueues, and a queue-affine command always goes to its lane
	/// — a blocking nested send of one can then wait behind its own sender.</param>
	/// <param name="slowMsgThreshold">Diagnostic only: reserved for dispatch timing diagnostics. It
	/// is not a timeout and has no bearing on when a command fails.</param>
	/// <param name="slowCmdThreshold">Diagnostic only: a command whose round trip exceeds this is logged
	/// as slow. It is not a timeout and has no bearing on when a command fails.</param>
	/// <param name="defaultAckTimeout">The ack timeout for commands sent without an explicit one.
	/// Resolution is per-send, then this, then <see cref="CommandManager.DefaultAckTimeout"/>. For a
	/// non-affine command the window opens once the hand-off to the bus returns — a directly subscribed
	/// handler has acked by then, so the timeout bounds only a handler behind another queue, and time
	/// awaiting a worker counts only against the response timeout. For a queue-affine command it opens
	/// at the send, so the ack timeout surfaces congestion on the key whose ordering the sender opted
	/// into.</param>
	/// <param name="defaultResponseTimeout">The response timeout for commands sent without an explicit
	/// one — including sends nested inside a command handler, which have no send site to pass one from.
	/// Resolution is per-send, then this, then <see cref="CommandManager.DefaultResponseTimeout"/>.</param>
	/// <param name="maxInFlight">The most non-affine dispatches executing at once — the number of
	/// dedicated worker threads; further messages wait their turn, so this bounds in-flight state
	/// rather than tuning throughput. Defaults to <see cref="Environment.ProcessorCount"/>. Ignored
	/// when <paramref name="queueCount"/> is zero.</param>
	public MultiQueuedPublisher(
		IBus bus,
		uint queueCount,
		TimeSpan? slowMsgThreshold,
		TimeSpan? slowCmdThreshold,
		TimeSpan? defaultAckTimeout = null,
		TimeSpan? defaultResponseTimeout = null,
		int? maxInFlight = null) {
		// Rejected before anything is allocated, so a bad argument cannot leave a running queue behind.
		CommandManager.EnsurePositive(slowMsgThreshold, nameof(slowMsgThreshold));
		CommandManager.EnsurePositive(slowCmdThreshold, nameof(slowCmdThreshold));
		CommandManager.EnsurePositive(defaultAckTimeout, nameof(defaultAckTimeout));
		CommandManager.EnsurePositive(defaultResponseTimeout, nameof(defaultResponseTimeout));
		if (maxInFlight is <= 0)
			throw new ArgumentOutOfRangeException(nameof(maxInFlight), maxInFlight, "maxInFlight must be greater than zero.");
		_bus = bus;
		_timeoutBus = new InMemoryBus(nameof(_timeoutBus), false);
		_laterService = new LaterService(_timeoutBus, TimeSource.System);
		// ReSharper disable once RedundantTypeArgumentsOfMethod
		_timeoutBus.Subscribe<DelaySendEnvelope>(_laterService);
		_laterService.Start();

		_manager = new CommandManager(bus, _timeoutBus, defaultAckTimeout, defaultResponseTimeout, slowCmdThreshold);
		// Through the manager's queue, never straight to the trackers: acks, responses and timeouts
		// are one ordered stream, so a timeout fired on the timer thread cannot overtake an ack or
		// response that was published inside its window and is still waiting its turn on the queue.
		_timeoutBus.Subscribe(new AdHocHandler<AckTimeout>(_manager.EnqueueTimeout));
		_timeoutBus.Subscribe(new AdHocHandler<CompletionTimeout>(_manager.EnqueueTimeout));
		if (queueCount > 0) {
			// Dedicated threads and synchronous continuations, never the thread pool: dispatch keeps
			// moving when blocking senders and busy handlers have the pool starved, so the pool's state
			// can delay handlers but can never stop messages from reaching them.
			_admission = Channel.CreateUnbounded<IMessage>(new UnboundedChannelOptions { AllowSynchronousContinuations = true });
			_affineLanes = new Channel<IMessage>[queueCount];
			var workers = maxInFlight ?? Environment.ProcessorCount;
			_pumps = new Thread[queueCount + workers];
			for (var i = 0; i < queueCount; i++) {
				_affineLanes[i] = Channel.CreateUnbounded<IMessage>(
					new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = true });
				var lane = i;
				_pumps[i] = new Thread(() => PumpLane(_affineLanes[lane].Reader, lane)) {
					IsBackground = true,
					Name = $"{bus.Name} lane {lane}"
				};
			}
			for (var i = 0; i < workers; i++) {
				_pumps[queueCount + i] = new Thread(() => PumpLane(_admission.Reader, lane: null)) {
					IsBackground = true,
					Name = $"{bus.Name} worker {i}"
				};
			}
			foreach (var pump in _pumps)
				pump.Start();
		}
	}

	/// <inheritdoc cref="CommandManager.AckTimeout"/>
	public TimeSpan AckTimeout {
		get => _manager.AckTimeout;
		set => _manager.AckTimeout = value;
	}

	/// <inheritdoc cref="CommandManager.ResponseTimeout"/>
	public TimeSpan ResponseTimeout {
		get => _manager.ResponseTimeout;
		set => _manager.ResponseTimeout = value;
	}

	/// <inheritdoc cref="CommandManager.SlowCommandThreshold"/>
	public TimeSpan SlowCommandThreshold {
		get => _manager.SlowCommandThreshold;
		set => _manager.SlowCommandThreshold = value;
	}

	public void Publish(IMessage message) {
		if (_affineLanes is null) {
			PublishToBus(message);
			return;
		}
		var writer = message is IQueueAffineMessage affine
			? _affineLanes[(int)((uint)affine.QueueId % _affineLanes.Length)].Writer
			: _admission!.Writer;
		Interlocked.Increment(ref _inFlight);
		if (!writer.TryWrite(message))
			Abandon(message);
	}

	/// <summary>
	/// One pump: arrival order, one message at a time, an async handler awaited before the next.
	/// A lane has one pump, which is what serializes its keys; the admission channel is shared by
	/// maxInFlight pumps, which is what bounds non-affine dispatch.
	/// </summary>
	private void PumpLane(ChannelReader<IMessage> reader, int? lane) {
		while (WaitToRead(reader)) {
			while (!_stopping && reader.TryRead(out var message)) {
				try {
					DispatchToBusAsync(message, lane).GetAwaiter().GetResult();
				} catch (Exception ex) {
					_log.ErrorException(ex, "Error while dispatching {0}.", message.GetType().Name);
				} finally {
					Interlocked.Decrement(ref _inFlight);
				}
			}
			if (_stopping)
				break;
		}
		// Shutdown abandons what was still queued; see the drain state machine in
		// Docs/blocking-and-dispatch-options.md.
		while (reader.TryRead(out var abandoned))
			Abandon(abandoned);
	}

	/// <summary>Parks the pump until a message arrives or the channel completes; false is completed and empty.</summary>
	private static bool WaitToRead(ChannelReader<IMessage> reader) {
		var wait = reader.WaitToReadAsync();
		return wait.IsCompleted ? wait.Result : wait.AsTask().GetAwaiter().GetResult();
	}

	/// <summary>
	/// Publishes under a dispatch scope, then holds this flow until any async handlers the publish
	/// started have completed — the lane or admission slot is not free while its handler runs.
	/// </summary>
	private async Task DispatchToBusAsync(IMessage message, int? laneIndex) {
		var scope = DispatchScope.Push(this, laneIndex);
		try {
			PublishToBus(message);
		} finally {
			// The scope stays with handler continuations that captured it; only this flow is cleared.
			DispatchScope.Pop(scope);
		}
		await scope.WhenAllHandlers().ConfigureAwait(false);
	}

	/// <summary>
	/// Hands the message to the bus, then opens a tracked command's ack window when registration
	/// deferred it. A directly subscribed handler acks inside the synchronous hand-off, ahead of any
	/// timeout on the manager's ordered queue, so the window can only expire a command whose handler
	/// the hand-off could not reach synchronously — the wait the ack timeout exists to bound.
	/// </summary>
	private void PublishToBus(IMessage message) {
		_bus.Publish(message);
		if (message is ICommand command)
			_manager.BeginDispatch(command);
	}

	/// <summary>Counts a message shutdown dropped, and fails it through the manager when it is a command.</summary>
	private void Abandon(IMessage message) {
		Interlocked.Increment(ref _abandoned);
		Interlocked.Decrement(ref _inFlight);
		if (message is ICommand command) {
			try {
				_manager.Handle(command.Fail(new ObjectDisposedException(nameof(MultiQueuedPublisher))));
			} catch {
				// The manager may already be disposed; the tracker was canceled with it.
			}
		}
	}

	public void Send(ICommand command, string? exceptionMsg = null, TimeSpan? responseTimeout = null, TimeSpan? ackTimeout = null) {
		if (command.IsCanceled) {
			Publish(command.Canceled());
			throw new CommandCanceledException(command);
		}

		Execute(command, out var result, true, responseTimeout, ackTimeout);
		if (result is Success)
			return;

		var fail = result as Fail;
		if (fail?.Exception != null)
			throw new CommandException(exceptionMsg ?? fail.Exception.Message, fail.Exception, command);
		throw new CommandException(exceptionMsg ?? $"{command.GetType().Name}: Failed", command);
	}
	public bool TrySend(ICommand command,
		out CommandResponse response,
		TimeSpan? responseTimeout = null,
		TimeSpan? ackTimeout = null) {
		try {
			if (command.IsCanceled) {
				response = command.Canceled();
				Publish(response);
				return false;
			}
			Execute(command, out response!, true, responseTimeout, ackTimeout);
		} catch (Exception ex) {
			response = command.Fail(ex);
		}
		return response is Success;
	}

	public bool TrySendAsync(ICommand command, TimeSpan? responseTimeout = null, TimeSpan? ackTimeout = null) {
		try {
			if (command.IsCanceled) {
				var response = command.Canceled();
				Publish(response);
				return false;
			}
			Execute(command, out _, false, responseTimeout, ackTimeout);
		} catch (Exception) {
			return false;
		}
		return true;

	}

	/// <inheritdoc cref="ICommandPublisher.SendAsync"/>
	/// <remarks>
	/// With lanes the caller is released as soon as the command is admitted and resumes when the
	/// response arrives — except on a flow already inside one of this publisher's dispatches, where
	/// the handler runs inline on that flow before this returns, so a handler that blocks on the task
	/// cannot wait behind itself. To fire and forget from a handler, use <see cref="TrySendAsync"/>,
	/// which always enqueues. With <c>queueCount == 0</c> the handler runs on the calling thread
	/// before this returns.
	/// </remarks>
	public Task<CommandResponse> SendAsync(ICommand command, TimeSpan? responseTimeout = null, TimeSpan? ackTimeout = null) {
		ValueTask<CommandResponse> pending;
		try {
			if (command.IsCanceled) {
				var response = command.Canceled();
				Publish(response);
				return Task.FromResult(response);
			}
			pending = Dispatch(command, responseTimeout, ackTimeout, inline: true, expectsConsumer: true);
		} catch (Exception ex) {
			return Task.FromResult(command.Fail(ex));
		}
		return AwaitResponse(command, pending);
	}

	/// <summary>Maps a faulted or canceled tracker source to the <see cref="Fail"/> that <see cref="TrySend"/> would return.</summary>
	private static async Task<CommandResponse> AwaitResponse(ICommand command, ValueTask<CommandResponse> response) {
		try {
			return await response.ConfigureAwait(false);
		} catch (Exception ex) {
			return command.Fail(ex);
		}
	}

	private void Execute(
		ICommand command,
		out CommandResponse? response,
		bool blocking = true,
		TimeSpan? responseTimeout = null,
		TimeSpan? ackTimeout = null) {
		var pending = Dispatch(command, responseTimeout, ackTimeout, inline: blocking, expectsConsumer: blocking);
		if (!blocking) {
			response = null;
			return;
		}
		//blocking caller until result is set; GetResult rethrows the tracker's exception with its stack intact
		response = pending.AsTask().GetAwaiter().GetResult();
	}

	/// <summary>
	/// Registers the command's tracker and publishes the command; the returned awaitable completes
	/// with the response. <paramref name="inline"/> is true for the sends whose caller consumes the
	/// response, which run the handler on this flow when it is already inside one of this publisher's
	/// dispatches, and false for fire-and-forget. <paramref name="expectsConsumer"/> says whether the
	/// caller will consume the response — a pooled source recycles only through its consumer.
	/// </summary>
	private ValueTask<CommandResponse> Dispatch(
		ICommand command,
		TimeSpan? responseTimeout,
		TimeSpan? ackTimeout,
		bool inline,
		bool expectsConsumer) {

		ValueTask<CommandResponse> pending;
		try {
			// A null here is the send site declining to choose; the manager resolves it against the
			// bus default and then against RD's documented constant. No diagnostic threshold is
			// consulted along the way.
			// A non-affine command's ack window opens once the hand-off to the bus returns: the wait
			// for a worker is global scheduling, not its queue, so it cannot fail the command as
			// unhandled. An affine command's window opens here — its lane is the arrival-order queue
			// the sender opted into, so lane wait is congestion the ack timeout is meant to surface,
			// and a nested same-lane send keeps failing on its ack timeout instead of waiting out the
			// response timeout.
			pending = _manager.RegisterCommandCore(command, ackTimeout, responseTimeout, expectsConsumer,
				deferAck: command is not IQueueAffineMessage);
		} catch (CommandException) {
			throw;
		} catch (Exception ex) {
			throw new CommandException("Error executing command: ", ex, command);
		}
		try {
			//n.b. if this does not throw result will be set asynchronously
			//in the registered handler in the _manager

			// On a flow already inside one of this publisher's dispatches the sender is a handler,
			// and a response is consumed by blocking or awaiting on that flow: queued, the command
			// could land behind its own sender and only time out. So response-bearing sends run
			// inline there — and only those: a fire-and-forget TrySendAsync keeps its
			// enqueue-and-return contract (running the handler before returning would add the
			// child's whole duration to the sender's round trip), and a queue-affine command always
			// goes to the lane that serializes its key in arrival order, even though a blocking
			// nested send of one can then wait behind its own sender.
			if (inline && ReferenceEquals(DispatchScope.Current?.Publisher, this) && command is not IQueueAffineMessage)
				PublishToBus(command);
			else
				Publish(command);
		} catch (Exception ex) {
			// Through the manager, not the source: completing the source around the tracker strands
			// the tracker in the manager's pending list, and the later timeouts cannot cancel an
			// already-completed source.
			_manager.Handle(command.Fail(ex));
			throw;
		}
		return pending;
	}

	protected virtual void Dispose(bool disposing) {
		if (disposing) {
			_laterService.Dispose();
			_manager.Dispose();
			_timeoutBus.Dispose();
			StopDispatch();
		}
	}

	/// <summary>
	/// Runs the drain state machine: stop admitting, finish what is in flight, abandon the rest.
	/// A flow inside one of this publisher's own dispatches sets the flags and skips the wait,
	/// since waiting on yourself always times out.
	/// </summary>
	private void StopDispatch() {
		if (_affineLanes is null)
			return;
		_stopping = true;
		foreach (var lane in _affineLanes)
			lane.Writer.TryComplete();
		_admission!.Writer.TryComplete();
		if (ReferenceEquals(DispatchScope.Current?.Publisher, this))
			return;
		var started = Stopwatch.GetTimestamp();
		while (Interlocked.Read(ref _inFlight) > 0 || _pumps.Any(static pump => pump.IsAlive)) {
			if (Stopwatch.GetElapsedTime(started) > DefaultStopWaitTimeout)
				throw new TimeoutException($"Unable to stop dispatch for '{nameof(MultiQueuedPublisher)}'.");
			Thread.Sleep(10);
		}
	}

	public void Dispose() {
		Dispose(true);
		GC.SuppressFinalize(this);
	}
}
