using System.Diagnostics.CodeAnalysis;
using ReactiveDomain.Foundation;
using ReactiveDomain.Messaging;

namespace ReactiveDomain.Testing;

/// <summary>
/// An empty repository. Implements <see cref="ICorrelatedRepository"/> and <see cref="IRepository"/>,
/// and their awaitable counterparts.
/// </summary>
public class NullRepository : ICorrelatedRepository, IRepository, ICorrelatedRepositoryAsync, IRepositoryAsync {
	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ICorrelatedRepository"/> and <see cref="IRepository"/>.
	/// </summary>
	/// <param name="aggregate">This parameter is ignored.</param>
	public void Delete(IEventSource aggregate) { }

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ICorrelatedRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="id">This parameter is ignored.</param>
	/// <param name="source">This parameter is ignored.</param>
	/// <returns><c>null</c></returns>
	public TAggregate GetById<TAggregate>(Guid id, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		return null!;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ICorrelatedRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="id">This parameter is ignored.</param>
	/// <param name="version">This parameter is ignored.</param>
	/// <param name="source">This parameter is ignored.</param>
	/// <returns><c>null</c></returns>
	public TAggregate GetById<TAggregate>(Guid id, int version, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		return null!;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ICorrelatedRepository"/> and <see cref="IRepository"/>.
	/// </summary>
	/// <param name="aggregate">This parameter is ignored.</param>
	public void HardDelete(IEventSource aggregate) { }

	/// <summary>
	/// Writes nothing. Required for implementation of <see cref="ICorrelatedRepository"/> and <see cref="IRepository"/>.
	/// </summary>
	/// <param name="aggregate">Names the checkpoint's stream and supplies its version; its events are left in place.</param>
	/// <returns>A checkpoint at the aggregate's current version with no position.</returns>
	public StreamCheckpoint Save(IEventSource aggregate) {
		return new StreamCheckpoint(
			$"{aggregate.GetType().Name}-{aggregate.Id}",
			aggregate.ExpectedVersion < 0 ? null : aggregate.ExpectedVersion);
	}

	/// <inheritdoc cref="Save"/>
	public StreamCheckpoint SaveAndContinue(IEventSource aggregate) => Save(aggregate);

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ICorrelatedRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="id">This parameter is ignored.</param>
	/// <param name="aggregate">Output parameter for the retrieved aggregate.</param>
	/// <param name="source">This parameter is ignored.</param>
	/// <returns><c>false</c></returns>
	public bool TryGetById<TAggregate>(Guid id, [NotNullWhen(true)] out TAggregate? aggregate, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		aggregate = null;
		return false;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="ICorrelatedRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="id">This parameter is ignored.</param>
	/// <param name="version">This parameter is ignored.</param>
	/// <param name="aggregate">Output parameter for the retrieved aggregate.</param>
	/// <param name="source">This parameter is ignored.</param>
	/// <returns><c>false</c></returns>
	public bool TryGetById<TAggregate>(Guid id, int version, [NotNullWhen(true)] out TAggregate? aggregate, ICorrelatedMessage source) where TAggregate : AggregateRoot, IEventSource {
		aggregate = null;
		return false;

	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="IRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="id">This parameter is ignored.</param>
	/// <param name="version">This parameter is ignored.</param>
	/// <returns><c>null</c></returns>
	TAggregate IRepository.GetById<TAggregate>(Guid id, int version) {
		return null!;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="IRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="id">This parameter is ignored.</param>
	/// <param name="aggregate">Output parameter for the retrieved aggregate.</param>
	/// <param name="version">This parameter is ignored.</param>
	/// <returns><c>false</c></returns>
	bool IRepository.TryGetById<TAggregate>(Guid id, out TAggregate aggregate, int version) {
		aggregate = null!;
		return false;
	}

	/// <summary>
	/// Does nothing. Required for implementation of <see cref="IRepository"/>.
	/// </summary>
	/// <typeparam name="TAggregate">This type parameter is ignored.</typeparam>
	/// <param name="aggregate">This parameter is ignored.</param>
	/// <param name="version">This parameter is ignored.</param>
	void IRepository.Update<TAggregate>(ref TAggregate aggregate, int version) {
	}

	/// <summary>Loads nothing; the task holds <c>null</c>.</summary>
	public Task<TAggregate> GetByIdAsync<TAggregate>(Guid id, ICorrelatedMessage source, int version = int.MaxValue,
		CancellationToken cancellationToken = default) where TAggregate : AggregateRoot, IEventSource =>
		Task.FromResult<TAggregate>(null!);

	/// <summary>Loads nothing; the task holds <c>null</c>.</summary>
	public Task<TAggregate?> TryGetByIdAsync<TAggregate>(Guid id, ICorrelatedMessage source, int version = int.MaxValue,
		CancellationToken cancellationToken = default) where TAggregate : AggregateRoot, IEventSource =>
		Task.FromResult<TAggregate?>(null);

	Task<TAggregate> IRepositoryAsync.GetByIdAsync<TAggregate>(Guid id, int version, CancellationToken cancellationToken) =>
		Task.FromResult<TAggregate>(null!);

	Task<TAggregate?> IRepositoryAsync.TryGetByIdAsync<TAggregate>(Guid id, int version, CancellationToken cancellationToken)
		where TAggregate : class =>
		Task.FromResult<TAggregate?>(null);

	/// <summary>Writes nothing, as <see cref="Save"/> does, and returns the same checkpoint.</summary>
	public Task<StreamCheckpoint> SaveAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
		Task.FromResult(Save(aggregate));

	/// <inheritdoc cref="SaveAsync"/>
	public Task<StreamCheckpoint> SaveAndContinueAsync(IEventSource aggregate, CancellationToken cancellationToken = default) =>
		SaveAsync(aggregate, cancellationToken);

	Task IRepositoryAsync.UpdateAsync<TAggregate>(TAggregate aggregate, int version, CancellationToken cancellationToken) =>
		Task.CompletedTask;

	/// <summary>Deletes nothing.</summary>
	public Task DeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default) => Task.CompletedTask;

	/// <summary>Deletes nothing.</summary>
	public Task HardDeleteAsync(IEventSource aggregate, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
