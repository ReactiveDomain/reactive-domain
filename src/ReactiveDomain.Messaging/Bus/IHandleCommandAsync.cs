namespace ReactiveDomain.Messaging.Bus;

/// <summary>
/// The async counterpart of <see cref="IHandleCommand{T}"/>: a handler that can await external work
/// without holding its dispatch lane or a thread while it waits.
/// </summary>
/// <remarks>
/// <para>The response protocol is the sync contract's: the dispatcher publishes
/// <see cref="AckCommand"/> when the command is picked up, and exactly one <see cref="Success"/> or
/// <see cref="Fail"/> follows from this handler's result — a faulted task becomes a
/// <see cref="Fail"/> carrying its exception, the same surface as an exception thrown before the
/// first await.</para>
/// <para><paramref name="cancellationToken"/> is the command's own token
/// (<see cref="ICommand.CancellationToken"/>), or <see cref="CancellationToken.None"/> for a
/// command without one. Honor it only before the commit: once the handler's effects are saved they
/// are facts, and the response is the result of the work, never <see cref="Canceled"/> after it.</para>
/// <para>One handler per command type, across this contract and <see cref="IHandleCommand{T}"/>
/// together.</para>
/// </remarks>
public interface IHandleCommandAsync<in T> where T : class, ICommand {
	/// <summary>Handles the command, returning its response when the work completes.</summary>
	Task<CommandResponse> HandleAsync(T command, CancellationToken cancellationToken);
}
