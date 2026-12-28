using System.Diagnostics.CodeAnalysis;

namespace ReactiveDomain.Foundation;

public interface IRepository {
	/// <summary>Loads the aggregate, or returns false when none lives at <paramref name="id"/>: the stream does not exist or was deleted.</summary>
	/// <remarks>Only those two outcomes are false. A fault — the store unreachable, an event that no longer deserializes — propagates, so an outage cannot read as "does not exist" and feed a try-then-create path a phantom aggregate.</remarks>
	/// <exception cref="AggregateVersionException">The stream does not reach <paramref name="version"/>.</exception>
	bool TryGetById<TAggregate>(Guid id, [NotNullWhen(true)] out TAggregate? aggregate, int version = int.MaxValue) where TAggregate : class, IEventSource;
	TAggregate GetById<TAggregate>(Guid id, int version = int.MaxValue) where TAggregate : class, IEventSource;
	void Update<TAggregate>(ref TAggregate aggregate, int version = int.MaxValue) where TAggregate : class, IEventSource;
	/// <summary>Appends the aggregate's recorded events to its stream and reports where the stream now stands.</summary>
	/// <remarks>
	/// <para>The returned checkpoint is the wait target for read-your-writes: a read model whose
	/// <see cref="ReadModelBase.GetCheckpoint"/> compares <see cref="CheckpointOrder.Equal"/> or
	/// <see cref="CheckpointOrder.After"/> to it through <see cref="StreamCheckpoint.Compare"/> has
	/// been delivered everything this save wrote. Its <see cref="StreamCheckpoint.Position"/> is set
	/// only when the store reported one; it is never derived from the version.</para>
	/// <para>With nothing recorded, nothing is written and the checkpoint is the stream's version as the
	/// aggregate knows it, with no position.</para>
	/// <para>A save that throws may still have been written, if the connection was lost before the
	/// store answered. The events stay recorded, so save the same instance again, before raising anything
	/// more. KurrentDB recognises a repeated write and the save completes as if the first had, with the
	/// events in the stream once. A repeat that overtakes a write still in flight can itself throw a
	/// timeout; repeat it again.</para>
	/// <para>If the first save was written, the second throws <see cref="WrongExpectedVersionException"/>
	/// when more events were raised in between, or when the store cannot recognise a repeated write.
	/// Reload the aggregate to see what the stream holds.</para>
	/// </remarks>
	/// <param name="aggregate">The aggregate whose recorded events to persist.</param>
	/// <returns>The aggregate's stream at the version it has after the save.</returns>
	/// <exception cref="WrongExpectedVersionException">The stream has moved on since the aggregate was loaded; this call wrote nothing.</exception>
	StreamCheckpoint Save(IEventSource aggregate);
	void Delete(IEventSource aggregate);
	void HardDelete(IEventSource aggregate);
}
