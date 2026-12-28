using ReactiveDomain.Foundation;
using ReactiveDomain.Messaging;
using ReactiveDomain.Messaging.Bus;

namespace ReactiveDomain.Testing;

/// <summary>
/// An empty listener that implements <see cref="IListener"/> and <see cref="IListenerAsync"/>.
/// </summary>
public sealed class NullListener : IListenerAsync, ISubscriber {
#pragma warning disable CS1066 // The default value specified will have no effect because it applies to a member that is used in contexts that do not allow optional arguments

	private string _stream = string.Empty;
	private long _position;

	/// <summary>
	/// Gets the name of the listener.
	/// </summary>
	public string Name { get; }

	/// <summary>
	/// Gets a <see cref="NullListener"/>.
	/// </summary>
	public ISubscriber EventStream => this;

	/// <summary>
	/// Gets the position of the stream.
	/// </summary>
	public long Position => _position;

	/// <inheritdoc cref="IListener.Checkpoint"/>
	/// <remarks>Always null: nothing is ever delivered, so there is nothing to checkpoint.</remarks>
	public StreamCheckpoint? Checkpoint => null;

	/// <inheritdoc cref="IListener.SeedAllPosition"/>
	/// <remarks>Ignored, as nothing here reports a position.</remarks>
	public void SeedAllPosition(Position? position) { }

	/// <inheritdoc cref="IListener.HoldDelivery"/>
	/// <remarks>Holds nothing, as nothing is ever delivered.</remarks>
	public IDisposable HoldDelivery() => new NoHold();

	private sealed class NoHold : IDisposable {
		public void Dispose() { }
	}

	/// <summary>
	/// Gets the name of the stream.
	/// </summary>
	public string StreamName => _stream;

	/// <summary>
	/// Creates an empty lister.
	/// </summary>
	/// <param name="name">This parameter is ignored.</param>
	public NullListener(string name = "") {
		Name = name;
	}

	/// <inheritdoc cref="IListener.IsDisposed"/>
	public bool IsDisposed { get; private set; }

	/// <summary>
	/// Cleans up resources.
	/// </summary>
	public void Dispose() {
		IsDisposed = true;
	}

	/// <summary>
	/// Starts the listener at the requested checkpoint. Since the listener is not connected to anything,
	/// this simply sets the listener's initial checkpoint.
	/// </summary>
	/// <param name="stream">The name of the stream.</param>
	/// <param name="checkpoint">The position at which the listener should start.</param>
	/// <param name="blockUntilLive">This parameter is ignored.</param>
	/// <param name="validateStream">Ensure the stream exists on start.</param>
	/// <param name="cancelWaitToken">This parameter is ignored.</param>
	public void Start(string stream, long? checkpoint = null, bool blockUntilLive = false, bool validateStream = false, CancellationToken cancelWaitToken = default) {
		_stream = stream;
		_position = checkpoint ?? 0;
	}

	/// <summary>Ignored, as nothing is ever delivered.</summary>
	public Func<CancellationToken, Task>? Pace { set { } }

	/// <summary>Sets the initial checkpoint, as <see cref="Start"/> does, and completes at once.</summary>
	public Task StartAsync(string stream, long? checkpoint = null, bool waitUntilLive = false, bool validateStream = false, CancellationToken cancellationToken = default) {
		Start(stream, checkpoint);
		return Task.CompletedTask;
	}

	Task IListenerAsync.StartAsync<TAggregate>(Guid id, long? checkpoint, bool waitUntilLive, bool validateStream, CancellationToken cancellationToken) {
		((IListener)this).Start<TAggregate>(id, checkpoint);
		return Task.CompletedTask;
	}

	Task IListenerAsync.StartAsync<TAggregate>(long? checkpoint, bool waitUntilLive, bool validateStream, CancellationToken cancellationToken) {
		((IListener)this).Start<TAggregate>(checkpoint);
		return Task.CompletedTask;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ISubscriber"/>.
	/// </summary>
	/// <param name="handler"></param>
	/// <returns></returns>
	public IDisposable SubscribeToAll(IHandle<IMessage> handler) {
		return this;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ISubscriber"/>.
	/// </summary>
	/// <typeparam name="T">This type parameter is ignored.</typeparam>
	/// <param name="includeDerived">This parameter is ignored.</param>
	/// <returns><c>false</c> since the listener does not actually subscribe to anything.</returns>
	bool ISubscriber.HasSubscriberFor<T>(bool includeDerived) {
		return false;
	}

	/// <summary>
	/// Does nothing other than set the stream name. Required for implementation of <see cref="IListener"/>.
	/// </summary>
	/// <typeparam name="TAggregate">The type of aggregate. Used for building the listener's stream name.</typeparam>
	/// <param name="id">The ID of the aggregate whose stream to listen to.</param>
	/// <param name="checkpoint">This parameter is ignored.</param>
	/// <param name="blockUntilLive">This parameter is ignored.</param>
	/// <param name="validateStream">Ensure the stream exists on start.</param>
	/// <param name="cancelWaitToken">This parameter is ignored.</param>
	void IListener.Start<TAggregate>(Guid id, long? checkpoint, bool blockUntilLive = false, bool validateStream = false, CancellationToken cancelWaitToken = default) {
		_stream = new PrefixedCamelCaseStreamNameBuilder().GenerateForAggregate(typeof(TAggregate), id);
	}

	/// <summary>
	/// Does nothing other than set the stream name. Required for implementation of <see cref="IListener"/>.
	/// </summary>
	/// <typeparam name="TAggregate">The type of aggregate. Used for building the listener's stream name.</typeparam>
	/// <param name="checkpoint">This parameter is ignored.</param>
	/// <param name="blockUntilLive">This parameter is ignored.</param>
	/// <param name="validateStream">Ensure the stream exists on start.</param>
	/// <param name="cancelWaitToken">This parameter is ignored.</param>
	void IListener.Start<TAggregate>(long? checkpoint, bool blockUntilLive = false, bool validateStream = false, CancellationToken cancelWaitToken = default) {
		_stream = nameof(TAggregate);
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ISubscriber"/>.
	/// </summary>
	/// <typeparam name="T">This type parameter is ignored.</typeparam>
	/// <param name="handler">This parameter is ignored.</param>
	/// <param name="includeDerived">This parameter is ignored.</param>
	/// <returns></returns>
	IDisposable ISubscriber.Subscribe<T>(IHandle<T> handler, bool includeDerived) {
		return this;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ISubscriber"/>.
	/// </summary>
	/// <typeparam name="T">This type parameter is ignored.</typeparam>
	/// <param name="handler">This parameter is ignored.</param>
	void ISubscriber.Unsubscribe<T>(IHandle<T> handler) {
	}
#pragma warning restore CS1066 // The default value specified will have no effect because it applies to a member that is used in contexts that do not allow optional arguments
}
