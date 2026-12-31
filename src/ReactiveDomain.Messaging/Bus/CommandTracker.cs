using System.Diagnostics;
using ReactiveDomain.Logging;

namespace ReactiveDomain.Messaging.Bus;

public class CommandTracker : IDisposable {
	private static readonly ILogger _log = LogManager.GetLogger("ReactiveDomain");
	private readonly ICommand _command;
	private readonly ICommandCompletionSource _source;
	// ReSharper disable once PrivateFieldCanBeConvertedToLocalVariable
	private readonly IPublisher _bus;
	private readonly Action _completionAction;
	private readonly Action _cancelAction;
	private readonly TimeSpan _slowCmdThreshold;
	private readonly TimeSpan _ackTimeout;
	private long _ackArmed;
	private readonly long _startedTimestamp = Stopwatch.GetTimestamp();
	private bool _disposed;

	private const long PendingAck = 0;
	private const long PendingResponse = 1;
	private const long Complete = 2;
	private long _state;


	/// <summary>
	/// Tracks one command from registration to completion, failing it if either timeout elapses first.
	/// </summary>
	/// <param name="command">The command being tracked.</param>
	/// <param name="tcs">Completed with the command's response, or faulted with its failure.</param>
	/// <param name="completionAction">Run once the command completes.</param>
	/// <param name="cancelAction">Run once the command is canceled or times out.</param>
	/// <param name="ackTimeout">How long to wait for a handler to acknowledge the command before
	/// failing it. A timeout, not a diagnostic threshold. The window opens here, at registration.</param>
	/// <param name="completionTimeout">How long to wait for the handler to complete before failing the
	/// command. A timeout, not a diagnostic threshold.</param>
	/// <param name="bus">The bus the timeout envelopes are scheduled on.</param>
	/// <param name="slowCmdThreshold">Diagnostic only: a command that completes later than this is
	/// logged as slow. It never fails, cancels or delays the command. Defaults to
	/// <see cref="CommandManager.DefaultSlowCommandThreshold"/>.</param>
	public CommandTracker(
		ICommand command,
		TaskCompletionSource<CommandResponse> tcs,
		Action completionAction,
		Action cancelAction,
		TimeSpan ackTimeout,
		TimeSpan completionTimeout,
		IPublisher bus,
		TimeSpan? slowCmdThreshold = null)
		: this(command, new TcsCommandCompletionSource(tcs), completionAction, cancelAction,
			ackTimeout, completionTimeout, bus, slowCmdThreshold, deferAck: false) {
	}

	/// <summary>
	/// The source may be pooled, so after this tracker claims <see cref="Complete"/> no path touches
	/// it again: a recycled source must never see a stale write meant for an earlier command.
	/// </summary>
	/// <remarks>
	/// With <paramref name="deferAck"/> the ack window opens at <see cref="ArmAckTimeout"/> — once the
	/// dispatcher's hand-off to the bus returns — so time queued in the dispatcher cannot fail a command
	/// as unhandled. The completion timeout always runs from here, so a command that never reaches the
	/// bus still fails instead of waiting forever.
	/// </remarks>
	internal CommandTracker(
		ICommand command,
		ICommandCompletionSource source,
		Action completionAction,
		Action cancelAction,
		TimeSpan ackTimeout,
		TimeSpan completionTimeout,
		IPublisher bus,
		TimeSpan? slowCmdThreshold = null,
		bool deferAck = false) {

		_command = command;
		_source = source;
		_bus = bus;
		_completionAction = completionAction;
		_cancelAction = cancelAction;
		_slowCmdThreshold = slowCmdThreshold ?? CommandManager.DefaultSlowCommandThreshold;
		_ackTimeout = ackTimeout;
		_state = PendingAck;
		_bus.Publish(new DelaySendEnvelope(TimeSource.System, completionTimeout, new CompletionTimeout(_command.MsgId)));
		if (!deferAck)
			ArmAckTimeout();
	}

	/// <summary>Opens the ack window: schedules the ack timeout from now, once; a no-op after an ack.</summary>
	internal void ArmAckTimeout() {
		if (Interlocked.Exchange(ref _ackArmed, 1) == 1)
			return;
		if (Interlocked.Read(ref _state) != PendingAck)
			return;
		_bus.Publish(new DelaySendEnvelope(TimeSource.System, _ackTimeout, new AckTimeout(_command.MsgId)));
	}

	public void Handle(CommandResponse message) {
		if (Interlocked.Exchange(ref _state, Complete) == Complete)
			return;
		if (_source.TrySetResult(message)) {
			LogIfSlow();
			_completionAction();
		}
	}

	/// <summary>Logs the command's round trip when it exceeded the slow threshold.</summary>
	/// <remarks>Logging is the threshold's only effect — it never fails, cancels or delays a command.</remarks>
	private void LogIfSlow() {
		if (_log.LogLevel < LogLevel.Trace)
			return;
		var elapsed = Stopwatch.GetElapsedTime(_startedTimestamp);
		if (elapsed > _slowCmdThreshold)
			_log.Trace("SLOW COMMAND [{0}]: {1}ms.", _command.GetType().Name, (int)elapsed.TotalMilliseconds);
	}

	private long _ackCount;
	public void Handle(AckCommand message) {
		Interlocked.Increment(ref _ackCount);
		var curState = Interlocked.Read(ref _state);
		if (curState == PendingAck && Interlocked.CompareExchange(ref _state, PendingResponse, PendingAck) == PendingAck)
			return;
		if (_log.LogLevel >= LogLevel.Error)
			_log.Error(_command.GetType().Name + " Multiple Handlers Acked Command");
		if (Interlocked.Exchange(ref _state, Complete) == Complete)
			return;
		if (_source.TrySetException(new CommandOversubscribedException(" multiple handlers responded to the command", _command)))
			_cancelAction();
	}

	public void Handle(AckTimeout message) {
		if (Interlocked.CompareExchange(ref _state, Complete, PendingAck) != PendingAck)
			return;
		if (_source.TrySetException(new CommandNotHandledException(" timed out waiting for a handler to start. Make sure a command handler is subscribed", _command))) {
			if (_log.LogLevel >= LogLevel.Error)
				_log.Error(_command.GetType().Name + " command not handled (no handler)");
			_cancelAction();
		}
	}

	public void Handle(CompletionTimeout message) {
		if (Interlocked.CompareExchange(ref _state, Complete, PendingResponse) != PendingResponse)
			return;
		if (_source.TrySetException(new CommandTimedOutException(" timed out waiting for handler to complete.", _command))) {
			if (_log.LogLevel >= LogLevel.Error)
				_log.Error(_command.GetType().Name + " command timed out");
			_cancelAction();
		}
	}

	public void Dispose() {
		Dispose(true);
		GC.SuppressFinalize(this);

	}

	public void Dispose(bool disposing) {
		if (_disposed)
			return;

		if (disposing) {
			if (Interlocked.Exchange(ref _state, Complete) != Complete) {
				_source.TrySetCanceled();
			}
		}
		_disposed = true;
	}
}

public record AckTimeout(Guid CommandId) : IMessage {
	public Guid MsgId { get; private set; } = Guid.NewGuid();
}

public record CompletionTimeout(Guid CommandId) : IMessage {
	public Guid MsgId { get; private set; } = Guid.NewGuid();
}
