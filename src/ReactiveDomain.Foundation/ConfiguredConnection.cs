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
	public IRepositoryAsync GetAsyncRepository(Func<Guid>? currentPolicyUserId = null) {
		if (Connection is not IStreamStoreConsumerAsync consumer || Connection is not IStreamStoreWriterAsync writer)
			throw new NotSupportedException(
				$"{Connection.GetType().Name} cannot read and append asynchronously. Use {nameof(GetRepository)}.");
		return new StreamStoreRepositoryAsync(StreamNamer, consumer, writer, Serializer, currentPolicyUserId);
	}

	/// <inheritdoc/>
	public ICorrelatedRepositoryAsync GetAsyncCorrelatedRepository(
		IRepositoryAsync? baseRepository = null, Func<Guid>? currentPolicyUserId = null) =>
		new CorrelatedStreamStoreRepositoryAsync(baseRepository ?? GetAsyncRepository(currentPolicyUserId));
}
