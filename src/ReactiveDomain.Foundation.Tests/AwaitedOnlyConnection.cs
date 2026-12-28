using System.Collections.Concurrent;
using System.Reactive;
using ReactiveDomain.Testing.EventStore;

namespace ReactiveDomain.Foundation.Tests;

/// <summary>
/// A store whose reads and subscribes can only be awaited: the blocking ones throw. Its hooks hold or fail
/// a call at a point the test chooses.
/// </summary>
internal sealed class AwaitedOnlyConnection(MockStreamStoreConnection inner) : IStreamStoreConnection, IStreamStoreConnectionAsync {
	/// <summary>Awaited before each read of the stream it is given.</summary>
	public Func<string, CancellationToken, Task>? BeforeRead { get; set; }
	/// <summary>Awaited before each subscribe to the stream it is given.</summary>
	public Func<string, CancellationToken, Task>? BeforeSubscribe { get; set; }
	/// <summary>Awaited once the store has confirmed a subscribe, before its caller is told.</summary>
	public Func<Task>? AfterSubscribe { get; set; }
	/// <summary>Why each subscription ended, in the order they did.</summary>
	public ConcurrentQueue<SubscriptionDropReason> Ended { get; } = new();
	public int Subscribes => _subscribes;
	private int _subscribes;

	private static InvalidOperationException Blocking() => new("A blocking member was called.");

	public async Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default) {
		await (BeforeRead?.Invoke(stream, cancellationToken) ?? Task.CompletedTask);
		return await inner.ReadStreamForwardAsync(stream, start, count, cancellationToken);
	}
	public Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default) =>
		inner.ReadStreamBackwardAsync(stream, start, count, cancellationToken);
	public async Task<IDisposable> SubscribeToStreamFromAsync(string stream, long? lastCheckpoint, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, CancellationToken cancellationToken = default) {
		Interlocked.Increment(ref _subscribes);
		await (BeforeSubscribe?.Invoke(stream, cancellationToken) ?? Task.CompletedTask);
		var subscription = await inner.SubscribeToStreamFromAsync(stream, lastCheckpoint, eventAppeared, liveProcessingStarted, (reason, error) => {
			Ended.Enqueue(reason);
			subscriptionDropped?.Invoke(reason, error);
		}, cancellationToken);
		await (AfterSubscribe?.Invoke() ?? Task.CompletedTask);
		return subscription;
	}

	public string ConnectionName => inner.ConnectionName;
	public void Connect() => inner.Connect();
	public void Close() => inner.Close();
	public void Dispose() => inner.Dispose();
	public WriteResult AppendToStream(string stream, long expectedVersion, UserCredentials? credentials = null, params EventData[] events) =>
		inner.AppendToStream(stream, expectedVersion, credentials, events);
	public Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events, CancellationToken cancellationToken = default) =>
		inner.AppendToStreamAsync(stream, expectedVersion, events, cancellationToken);
	public void DeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) => throw Blocking();
	public void HardDeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) => throw Blocking();
	public Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		inner.DeleteStreamAsync(stream, expectedVersion, cancellationToken);
	public Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		inner.HardDeleteStreamAsync(stream, expectedVersion, cancellationToken);
	public StreamEventsSlice ReadStreamForward(string stream, long start, long count, UserCredentials? credentials = null) => throw Blocking();
	public StreamEventsSlice ReadStreamBackward(string stream, long start, long count, UserCredentials? credentials = null) => throw Blocking();
	public IDisposable SubscribeToStream(string stream, Action<RecordedEvent> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) => throw Blocking();
	public IDisposable SubscribeToStreamFrom(string stream, long? lastCheckpoint, CatchUpSubscriptionSettings? settings, Action<RecordedEvent> eventAppeared, Action<Unit>? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) => throw Blocking();
	public IDisposable SubscribeToAll(Action<RecordedEvent> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null, bool resolveLinkTos = true) => throw Blocking();
	public IDisposable SubscribeToAllFrom(Position from, Action<RecordedEvent> eventAppeared, CatchUpSubscriptionSettings? settings = null, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null, bool resolveLinkTos = true) => throw Blocking();
	public Task<IDisposable> SubscribeToStreamAsync(string stream, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	public Task<IDisposable> SubscribeToAllAsync(Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	public Task<IDisposable> SubscribeToAllFromAsync(Position from, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	public Task<IDisposable> SubscribeToAllFilteredAsync(Position from, Func<RecordedEvent, CancellationToken, Task> eventAppeared, StreamStoreEventFilter? filter, Action? liveProcessingStarted = null, Action<Position>? checkpointReached = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
