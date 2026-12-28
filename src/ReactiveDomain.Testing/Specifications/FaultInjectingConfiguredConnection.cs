using System.Diagnostics.CodeAnalysis;
using ReactiveDomain.Foundation;
using ReactiveDomain.Messaging;

namespace ReactiveDomain.Testing;

/// <summary>
/// Thrown by repositories handed out by <see cref="FaultInjectingConfiguredConnection"/> when the
/// fault predicate matches a <see cref="IEventSource"/> being saved.
/// </summary>
public sealed class InjectedSaveException(IEventSource aggregate)
	: Exception($"Injected save failure for {aggregate.GetType().Name} {aggregate.Id}") {
	public IEventSource Aggregate { get; } = aggregate;
}

/// <summary>
/// An <see cref="IConfiguredConnection"/> decorator for deterministically exercising save-failure
/// and compensation paths: repositories it hands out throw <see cref="InjectedSaveException"/>
/// from Save and SaveAsync when <paramref name="shouldFail"/> returns true for the aggregate being saved.
/// Reads, listeners, and readers pass through untouched.
/// </summary>
public sealed class FaultInjectingConfiguredConnection(
	IConfiguredConnection inner,
	Func<IEventSource, bool> shouldFail) : IConfiguredConnection {
	public IStreamStoreConnection Connection => inner.Connection;
	public IStreamNameBuilder StreamNamer => inner.StreamNamer;
	public IEventSerializer Serializer => inner.Serializer;

	public IListener GetListener(string name) => inner.GetListener(name);
	public IListener GetQueuedListener(string name) => inner.GetQueuedListener(name);
	public IStreamReader GetReader(string name, Action<IMessage> handle) => inner.GetReader(name, handle);

	/// <inheritdoc/>
	public IListenerAsync GetAsyncListener(string name) => inner.GetAsyncListener(name);

	/// <inheritdoc/>
	public IListenerAsync GetAsyncQueuedListener(string name) => inner.GetAsyncQueuedListener(name);

	/// <inheritdoc/>
	public IStreamReaderAsync GetAsyncReader(string name, Action<IMessage> handle) => inner.GetAsyncReader(name, handle);

	public IRepository GetRepository(bool caching = false, Func<Guid>? currentPolicyUserId = null) =>
		new FaultInjectingRepository(inner.GetRepository(caching, currentPolicyUserId), shouldFail);

	public ICorrelatedRepository GetCorrelatedRepository(
		IRepository? baseRepository = null, bool caching = false, Func<Guid>? currentPolicyUserId = null) =>
		inner.GetCorrelatedRepository(baseRepository ?? GetRepository(caching, currentPolicyUserId));

	/// <inheritdoc/>
	public IRepositoryAsync GetAsyncRepository(Func<Guid>? currentPolicyUserId = null) =>
		new FaultInjectingRepositoryAsync(inner.GetAsyncRepository(currentPolicyUserId), shouldFail);

	/// <inheritdoc/>
	public ICorrelatedRepositoryAsync GetAsyncCorrelatedRepository(
		IRepositoryAsync? baseRepository = null, Func<Guid>? currentPolicyUserId = null) =>
		inner.GetAsyncCorrelatedRepository(baseRepository ?? GetAsyncRepository(currentPolicyUserId));

	private sealed class FaultInjectingRepository(IRepository inner, Func<IEventSource, bool> shouldFail) : IRepository {
		public bool TryGetById<TAggregate>(Guid id, [NotNullWhen(true)] out TAggregate? aggregate, int version = int.MaxValue)
			where TAggregate : class, IEventSource => inner.TryGetById(id, out aggregate, version);

		public TAggregate GetById<TAggregate>(Guid id, int version = int.MaxValue)
			where TAggregate : class, IEventSource => inner.GetById<TAggregate>(id, version);

		public void Update<TAggregate>(ref TAggregate aggregate, int version = int.MaxValue)
			where TAggregate : class, IEventSource => inner.Update(ref aggregate, version);

		public StreamCheckpoint Save(IEventSource aggregate) {
			if (shouldFail(aggregate)) { throw new InjectedSaveException(aggregate); }
			return inner.Save(aggregate);
		}

		public void Delete(IEventSource aggregate) => inner.Delete(aggregate);
		public void HardDelete(IEventSource aggregate) => inner.HardDelete(aggregate);
	}

	private sealed class FaultInjectingRepositoryAsync(IRepositoryAsync inner, Func<IEventSource, bool> shouldFail)
		: IRepositoryAsync {
		public Task<TAggregate> GetByIdAsync<TAggregate>(Guid id, int version = int.MaxValue,
			CancellationToken cancellationToken = default) where TAggregate : class, IEventSource =>
			inner.GetByIdAsync<TAggregate>(id, version, cancellationToken);

		public Task<TAggregate?> TryGetByIdAsync<TAggregate>(Guid id, int version = int.MaxValue,
			CancellationToken cancellationToken = default) where TAggregate : class, IEventSource =>
			inner.TryGetByIdAsync<TAggregate>(id, version, cancellationToken);

		public Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
			shouldFail(aggregate)
				? Task.FromException<StreamCheckpoint>(new InjectedSaveException(aggregate))
				: inner.SaveAsync(aggregate, cancellationToken);

		public Task UpdateAsync<TAggregate>(TAggregate aggregate, int version = int.MaxValue,
			CancellationToken cancellationToken = default) where TAggregate : class, IEventSource =>
			inner.UpdateAsync(aggregate, version, cancellationToken);

		public Task DeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
			inner.DeleteAsync(aggregate, cancellationToken);

		public Task HardDeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
			inner.HardDeleteAsync(aggregate, cancellationToken);
	}
}
