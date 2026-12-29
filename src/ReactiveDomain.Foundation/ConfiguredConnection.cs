using ReactiveDomain.Foundation.StreamStore;
using ReactiveDomain.Messaging;

namespace ReactiveDomain.Foundation;

public class ConfiguredConnection(
	IStreamStoreConnection conn,
	IStreamNameBuilder namer,
	IEventSerializer serializer)
	: IConfiguredConnection {
	public IStreamStoreConnection Connection { get; } = conn;
	public IStreamNameBuilder StreamNamer { get; } = namer;
	public IEventSerializer Serializer { get; } = serializer;

	public IListener GetListener(string name) {
		return new StreamListener(name, Connection, StreamNamer, Serializer);
	}

	public IListener GetQueuedListener(string name) {
		return new QueuedStreamListener(name, Connection, StreamNamer, Serializer);
	}

	public IStreamReader GetReader(string name, Action<IMessage> handle) {
		return new StreamReader(name, Connection, StreamNamer, Serializer, handle);
	}

	public IRepository GetRepository(bool caching = false, Func<Guid>? currentPolicyUserId = null) {
		IRepository repo = new StreamStoreRepository(StreamNamer, Connection, Serializer, currentPolicyUserId);
		return caching
			? new ReadThroughAggregateCache(repo)
			: repo;
	}

	public ICorrelatedRepository GetCorrelatedRepository(
		IRepository? baseRepository = null, bool caching = false, Func<Guid>? currentPolicyUserId = null) {
		return new CorrelatedStreamStoreRepository(baseRepository ?? GetRepository(caching, currentPolicyUserId));
	}

	/// <inheritdoc/>
	public IRepositoryAsync GetAsyncRepository(Func<Guid>? currentPolicyUserId = null) =>
		new StreamStoreRepositoryAsync(StreamNamer, AwaitableConnection.Require(Connection, nameof(GetRepository)),
			Serializer, currentPolicyUserId);

	/// <inheritdoc/>
	public ICorrelatedRepositoryAsync GetAsyncCorrelatedRepository(
		IRepositoryAsync? baseRepository = null, Func<Guid>? currentPolicyUserId = null) =>
		new CorrelatedStreamStoreRepositoryAsync(baseRepository ?? GetAsyncRepository(currentPolicyUserId));

	/// <inheritdoc/>
	public IListenerAsync GetAsyncListener(string name) {
		AwaitableConnection.Require(Connection, nameof(GetListener));
		return new StreamListener(name, Connection, StreamNamer, Serializer);
	}

	/// <inheritdoc/>
	public IListenerAsync GetAsyncQueuedListener(string name) {
		AwaitableConnection.Require(Connection, nameof(GetQueuedListener));
		return new QueuedStreamListener(name, Connection, StreamNamer, Serializer);
	}

	/// <inheritdoc/>
	public IStreamReaderAsync GetAsyncReader(string name, Action<IMessage> handle) {
		AwaitableConnection.Require(Connection, nameof(GetReader));
		return new StreamReader(name, Connection, StreamNamer, Serializer, handle);
	}
}
