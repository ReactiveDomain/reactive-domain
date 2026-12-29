using ReactiveDomain.Logging;

namespace ReactiveDomain.Messaging.Bus;

/// <summary>
/// Bridges an <see cref="IHandleCommandAsync{T}"/> onto the bus: acks at pickup, runs the handler
/// without holding the dispatching flow, and publishes exactly one response.
/// </summary>
/// <remarks>
/// Inside a dispatcher the handler's task is attached to the ambient dispatch scope, so the lane or
/// admission slot is held until the handler completes. Subscribed directly to a bus (advanced mode)
/// there is no scope: the task runs unattached, and the response protocol still holds.
/// </remarks>
public class CommandHandlerAsync<T> : IHandle<T> where T : class, ICommand {
	// ReSharper disable once StaticMemberInGenericType
	private static readonly ILogger _log = LogManager.GetLogger("ReactiveDomain");
	private readonly IPublisher _bus;
	private readonly IHandleCommandAsync<T> _handler;

	/// <summary>Creates the bridge publishing acks and responses on <paramref name="bus"/>.</summary>
	public CommandHandlerAsync(IPublisher bus, IHandleCommandAsync<T> handler) {
		_bus = bus;
		_handler = handler;
	}

	/// <summary>Acks the command and starts the async handler; the response follows when it completes.</summary>
	public void Handle(T message) {
		_bus.Publish(new AckCommand(message));
		if (_log.LogLevel >= LogLevel.Debug)
			_log.Debug("{0} command handled by {1}", message.GetType().Name, _handler.GetType().Name);
		var handlerTask = RunAsync(message);
		if (!DispatchScope.TryAttach(handlerTask)) {
			// Advanced mode: no dispatcher flow to hold. The task owns its completion; RunAsync
			// cannot fault, so nothing is left unobserved.
			_ = handlerTask;
		}
	}

	/// <summary>Never faults: every failure becomes the command's <see cref="Fail"/>.</summary>
	private async Task RunAsync(T message) {
		CommandResponse response;
		try {
			response = await _handler.HandleAsync(message, message.CancellationToken ?? CancellationToken.None)
				.ConfigureAwait(false);
		} catch (Exception ex) {
			response = message.Fail(ex);
		}
		try {
			_bus.Publish(response);
		} catch (Exception ex) {
			_log.ErrorException(ex, "Error publishing the response for {0}", message.GetType().Name);
		}
	}
}
