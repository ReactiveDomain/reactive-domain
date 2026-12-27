using System.Runtime.CompilerServices;

// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>What a save sent, kept until it completes so that repeating it sends the same ids.</summary>
/// <remarks>
/// A store tells a repeated append from a competing one by its event ids alone, not by the events'
/// content, so an id must never be shared by two events that were recorded separately.
/// </remarks>
internal sealed class UnfinishedSave {
	// Keyed by the aggregate and matched slot by slot rather than keyed by the event: one event object may
	// be raised twice, or by two aggregates racing for the same version. Static so that a save begun by one
	// repository can be repeated through another.
	private static readonly ConditionalWeakTable<IEventSource, UnfinishedSave> Unfinished = [];

	private readonly long _expectedVersion;
	private readonly Guid _commitId;
	private readonly object[] _events;
	private readonly Guid[] _eventIds;

	private UnfinishedSave(long expectedVersion, Guid commitId, object[] events, Guid[] eventIds) {
		_expectedVersion = expectedVersion;
		_commitId = commitId;
		_events = events;
		_eventIds = eventIds;
	}

	/// <summary>Serializes the events, giving those an earlier attempt sent from the same version the ids they had.</summary>
	/// <remarks>The commit id is repeated only for exactly the same events; it names the batch, not its members.</remarks>
	public static EventData[] Prepare(IEventSource aggregate, long expectedVersion, object[] events,
		Func<Guid, EventData[]> serialize) {
		if (Unfinished.TryGetValue(aggregate, out var earlier) && earlier._expectedVersion != expectedVersion)
			earlier = null;

		var commitId = earlier is not null && earlier._events.Length == events.Length &&
					   Enumerable.Range(0, events.Length).All(i => earlier.Sent(i, events[i]))
			? earlier._commitId
			: Guid.NewGuid();
		var prepared = serialize(commitId);
		if (earlier is not null) {
			for (var i = 0; i < prepared.Length; i++) {
				if (earlier.Sent(i, events[i]))
					prepared[i] = WithId(prepared[i], earlier._eventIds[i]);
			}
		}

		Unfinished.AddOrUpdate(aggregate,
			new UnfinishedSave(expectedVersion, commitId, events, prepared.Select(e => e.EventId).ToArray()));
		return prepared;
	}

	/// <summary>Forgets the aggregate's save, which has completed.</summary>
	public static void Complete(IEventSource aggregate) => Unfinished.Remove(aggregate);

	private bool Sent(int slot, object @event) => slot < _events.Length && ReferenceEquals(_events[slot], @event);

	private static EventData WithId(EventData data, Guid id) =>
		new(id, data.EventType, data.IsJson, data.Data, data.Metadata);
}
