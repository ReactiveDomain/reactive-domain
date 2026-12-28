using ReactiveDomain.Messaging;

namespace ReactiveDomain.Foundation;

public interface IConfiguredConnection {
	IStreamStoreConnection Connection { get; }
	IStreamNameBuilder StreamNamer { get; }
	IEventSerializer Serializer { get; }
	IListener GetListener(string name);
	IListener GetQueuedListener(string name);
	IStreamReader GetReader(string name, Action<IMessage> handle);
	IRepository GetRepository(bool caching = false, Func<Guid>? currentPolicyUserId = null);
	ICorrelatedRepository GetCorrelatedRepository(IRepository? baseRepository = null, bool caching = false, Func<Guid>? currentPolicyUserId = null);

	/// <summary>Gets a repository that loads and saves without holding a thread while the store answers.</summary>
	/// <remarks>
	/// <para>Choose this over <see cref="GetRepository"/> wherever the caller can await. Aggregates move
	/// freely between the two, so callers can be migrated one at a time.</para>
	/// <para>It is never a blocking repository in disguise: a <see cref="Connection"/> that does not
	/// implement <see cref="IStreamStoreConnectionAsync"/> throws here, before any work is attempted. An
	/// implementation of this interface that does not provide the member throws the same way.</para>
	/// </remarks>
	/// <param name="currentPolicyUserId">Supplies the user id stamped on each saved event.</param>
	/// <exception cref="NotSupportedException">This connection offers no asynchronous repository; use <see cref="GetRepository"/>.</exception>
	IRepositoryAsync GetAsyncRepository(Func<Guid>? currentPolicyUserId = null) =>
		throw new NotSupportedException(
			$"{GetType().Name} does not provide an asynchronous repository. Use {nameof(GetRepository)}.");

	/// <summary>Gets a correlated repository that loads and saves without holding a thread while the store answers.</summary>
	/// <remarks>Choose this over <see cref="GetCorrelatedRepository"/> wherever the caller can await.</remarks>
	/// <param name="baseRepository">The repository to load and save through; defaults to <see cref="GetAsyncRepository"/>.</param>
	/// <param name="currentPolicyUserId">Supplies the user id stamped on each saved event. Ignored when <paramref name="baseRepository"/> is given.</param>
	/// <exception cref="NotSupportedException">No <paramref name="baseRepository"/> was given and this connection offers no asynchronous repository; use <see cref="GetCorrelatedRepository"/>.</exception>
	ICorrelatedRepositoryAsync GetAsyncCorrelatedRepository(
		IRepositoryAsync? baseRepository = null, Func<Guid>? currentPolicyUserId = null) =>
		new CorrelatedStreamStoreRepositoryAsync(baseRepository ?? GetAsyncRepository(currentPolicyUserId));

	/// <summary>Gets a listener that can be started without holding a thread while the store answers.</summary>
	/// <remarks>
	/// <para>Choose this over <see cref="GetListener"/> wherever the caller can await. As with
	/// <see cref="GetAsyncRepository"/>, a connection that can only block throws here.</para>
	/// <para><see cref="ReadModelBase.StartAsync(string, long?, bool, CancellationToken)"/> and
	/// <see cref="CategoryStream{TAggregate}.StartAsync"/> use this and <see cref="GetAsyncReader"/> when both
	/// are offered, and <see cref="GetListener"/> and <see cref="GetReader"/> otherwise. An implementation that
	/// customizes one pair must offer both of the other, or neither.</para>
	/// </remarks>
	/// <param name="name">The listener's name, for telling listeners apart when debugging.</param>
	/// <exception cref="NotSupportedException">This connection offers no such listener; use <see cref="GetListener"/>.</exception>
	IListenerAsync GetAsyncListener(string name) =>
		throw new NotSupportedException(
			$"{GetType().Name} does not provide an asynchronous listener. Use {nameof(GetListener)}.");

	/// <summary>Gets a listener that delivers from a queue of its own and can be started without holding a thread.</summary>
	/// <remarks>Choose this over <see cref="GetQueuedListener"/> wherever the caller can await.</remarks>
	/// <param name="name">The listener's name, for telling listeners apart when debugging.</param>
	/// <exception cref="NotSupportedException">This connection offers no such listener; use <see cref="GetQueuedListener"/>.</exception>
	IListenerAsync GetAsyncQueuedListener(string name) =>
		throw new NotSupportedException(
			$"{GetType().Name} does not provide an asynchronous queued listener. Use {nameof(GetQueuedListener)}.");

	/// <summary>Gets a reader that can read a stream without holding a thread while the store answers.</summary>
	/// <remarks>Choose this over <see cref="GetReader"/> wherever the caller can await.</remarks>
	/// <param name="name">The reader's name, for telling readers apart when debugging.</param>
	/// <param name="handle">Receives each event read.</param>
	/// <exception cref="NotSupportedException">This connection offers no such reader; use <see cref="GetReader"/>.</exception>
	IStreamReaderAsync GetAsyncReader(string name, Action<IMessage> handle) =>
		throw new NotSupportedException(
			$"{GetType().Name} does not provide an asynchronous reader. Use {nameof(GetReader)}.");
}
