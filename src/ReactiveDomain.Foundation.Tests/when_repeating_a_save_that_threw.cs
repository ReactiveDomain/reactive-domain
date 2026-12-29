using System.Reactive;
using System.Text;
using Newtonsoft.Json.Linq;
using ReactiveDomain.EventStore;
using ReactiveDomain.Testing;
using ReactiveDomain.Testing.EventStore;
using Xunit;

namespace ReactiveDomain.Foundation.Tests;

// ReSharper disable once InconsistentNaming
public sealed class when_repeating_a_save_that_threw : IDisposable {
	private readonly GrpcConnectionWrapper _store = StreamStoreTestHost.CreateConnection("repeatedSave");

	// The per-store answer to repeating a save the store already wrote: a recognising store
	// (KurrentDB) answers idempotent success; the in-process host answers WrongExpectedVersion
	// until issue #347 settles which it should do. The recognition contracts below stay and run
	// wherever the backing store recognises repeated event ids — flip this with the store.
	private static readonly bool StoreRecognisesRepeats = false;
	private readonly LossyConnection _lossy;
	private readonly PrefixedCamelCaseStreamNameBuilder _namer = new();
	private readonly ConfiguredConnection _configured;

	public when_repeating_a_save_that_threw() {
		_store.Connect();
		_lossy = new LossyConnection(_store);
		_configured = new ConfiguredConnection(_lossy, _namer, new JsonMessageSerializer());
	}

	public void Dispose() => _store.Dispose();

	private async Task<StreamCheckpoint> Save(IEventSource aggregate, bool async) => async
		? await _configured.GetAsyncRepository().SaveAsync(aggregate)
		: _configured.GetRepository().Save(aggregate);

	private async Task SaveLosingTheAnswer(IEventSource aggregate, bool async, bool written) {
		_lossy.NextAppend = written ? Loss.AfterWriting : Loss.BeforeWriting;
		await Assert.ThrowsAsync<OperationCanceledException>(() => Save(aggregate, async));
		Assert.Equal(Loss.None, _lossy.NextAppend);
	}

	private RecordedEvent[] StoredEvents(IEventSource aggregate) =>
		_store.ReadStreamForward(_namer.GenerateForAggregate(aggregate.GetType(), aggregate.Id), 0, 100).Events;

	private TestWoftamAggregate SavedAggregate() {
		var aggregate = new TestWoftamAggregate(Guid.NewGuid());
		_configured.GetRepository().Save(aggregate);
		return aggregate;
	}

	private static Guid CommitIdOf(EventData data) =>
		Guid.Parse((string)JObject.Parse(Encoding.UTF8.GetString(data.Metadata))[StreamStoreRepository.CommitIdHeader]!);

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task the_events_are_written_once_whether_or_not_the_first_save_wrote_them(bool async, bool written) {
		var created = new TestWoftamAggregate(Guid.NewGuid());
		created.ProduceEvents(2);
		await SaveLosingTheAnswer(created, async, written);
		Assert.Equal(written ? 3 : 0, StoredEvents(created).Length);

		if (written && !StoreRecognisesRepeats) {
			// This store conflicts instead of recognising the repeat (#347); nothing is doubled.
			await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(created, async));
			Assert.Equal(3, StoredEvents(created).Length);
			return;
		}

		var checkpoint = await Save(created, async);

		Assert.Equal(3, StoredEvents(created).Length);
		Assert.Equal(2, checkpoint.Version);
		// At or after the last event: a store may report the write as a whole, which sits past the
		// batch's last event, and a Position supports comparison only.
		Assert.True(StoredEvents(created)[^1].Position!.Value <= checkpoint.Position!.Value);
		Assert.Equal(2, created.Version);
		Assert.False(created.HasRecordedEvents);

		created.ProduceEvents(1);
		await SaveLosingTheAnswer(created, async, written);
		Assert.Equal(3, (await Save(created, async)).Version);
		Assert.Equal(4, StoredEvents(created).Length);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_written_save_is_recognised_after_the_stream_has_moved_on(bool async) {
		var aggregate = SavedAggregate();
		aggregate.ProduceEvents(2);
		await SaveLosingTheAnswer(aggregate, async, written: true);
		var other = _configured.GetRepository().GetById<TestWoftamAggregate>(aggregate.Id);
		other.ProduceEvents(1);
		await Save(other, async);

		if (!StoreRecognisesRepeats) {
			// This store conflicts instead of recognising the repeat (#347); the head stands.
			await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(aggregate, async));
			Assert.Equal(4, StoredEvents(aggregate).Length);
			return;
		}

		var checkpoint = await Save(aggregate, async);

		Assert.Equal(2, checkpoint.Version);
		// Names the recognised write, not the head the stream has since moved to.
		Assert.True(StoredEvents(aggregate)[2].Position!.Value <= checkpoint.Position!.Value);
		Assert.True(checkpoint.Position!.Value < StoredEvents(aggregate)[3].Position!.Value);
		Assert.Equal(4, StoredEvents(aggregate).Length);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task the_other_surface_may_repeat_it(bool async) {
		var aggregate = SavedAggregate();
		aggregate.ProduceEvents(1);
		await SaveLosingTheAnswer(aggregate, async, written: true);

		if (!StoreRecognisesRepeats) {
			// This store conflicts instead of recognising the repeat (#347), on either surface.
			await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(aggregate, !async));
			Assert.Equal(2, StoredEvents(aggregate).Length);
			return;
		}

		await Save(aggregate, !async);

		Assert.Equal(2, StoredEvents(aggregate).Length);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_different_writer_at_the_same_version_still_conflicts(bool async) {
		var id = SavedAggregate().Id;
		var winner = _configured.GetRepository().GetById<TestWoftamAggregate>(id);
		var loser = _configured.GetRepository().GetById<TestWoftamAggregate>(id);
		winner.ProduceEvents(1);
		loser.ProduceEvents(1);
		await SaveLosingTheAnswer(winner, async, written: true);

		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(loser, async));
		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(loser, async));

		Assert.True(loser.HasRecordedEvents);
		Assert.Equal(2, StoredEvents(loser).Length);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task writers_raising_the_same_event_object_still_conflict(bool async) {
		var id = Guid.NewGuid();
		var shared = new WoftamEvent("shared", "shared");
		var winner = new RaisesAnything(id, shared);
		var loser = new RaisesAnything(id, shared);
		await SaveLosingTheAnswer(winner, async, written: true);

		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(loser, async));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task raising_more_after_a_written_save_conflicts_and_writes_nothing(bool async) {
		var aggregate = SavedAggregate();
		aggregate.ProduceEvents(1);
		await SaveLosingTheAnswer(aggregate, async, written: true);
		aggregate.ProduceEvents(1);

		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(aggregate, async));

		Assert.Equal(2, StoredEvents(aggregate).Length);
		Assert.Equal(1, _configured.GetRepository().GetById<TestWoftamAggregate>(aggregate.Id).Version);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task raising_more_after_an_unwritten_save_writes_everything_once(bool async) {
		var aggregate = SavedAggregate();
		aggregate.ProduceEvents(1);
		await SaveLosingTheAnswer(aggregate, async, written: false);
		aggregate.ProduceEvents(1);

		await Save(aggregate, async);

		Assert.Equal(3, StoredEvents(aggregate).Length);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_store_that_does_not_recognise_the_repeat_conflicts(bool async) {
		var aggregate = SavedAggregate();
		aggregate.ProduceEvents(1);
		await SaveLosingTheAnswer(aggregate, async, written: true);
		_lossy.IgnoresEventIds = true;

		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(aggregate, async));

		Assert.Equal(2, StoredEvents(aggregate).Length);
	}

	[Fact]
	public async Task the_commit_id_is_repeated_only_for_the_same_events() {
		var aggregate = new RaisesAnything(Guid.NewGuid(), new Uncorrelated(1));
		await SaveLosingTheAnswer(aggregate, async: true, written: false);
		await SaveLosingTheAnswer(aggregate, async: true, written: false);
		aggregate.Add(new Uncorrelated(2));
		await SaveLosingTheAnswer(aggregate, async: true, written: false);

		var commits = _lossy.Appends.Select(events => events.Select(CommitIdOf).Distinct().Single()).ToArray();
		Assert.Equal(commits[0], commits[1]);
		Assert.NotEqual(commits[0], commits[2]);
		Assert.All(_lossy.Appends, events => Assert.Equal(_lossy.Appends[0][0].EventId, events[0].EventId));
	}

	[Fact]
	public async Task each_raise_has_an_id_of_its_own_even_for_one_object_or_equal_values() {
		var shared = new WoftamEvent("shared", "shared");
		var aggregate = new RaisesAnything(Guid.NewGuid(), shared, shared, new ValueEvent(7), new ValueEvent(7));
		await SaveLosingTheAnswer(aggregate, async: true, written: true);

		if (StoreRecognisesRepeats) {
			await Save(aggregate, async: true);
		} else {
			// This store conflicts instead of recognising the repeat (#347); the ids it was sent,
			// written by the first save, still pin each raise to an id of its own.
			await Assert.ThrowsAsync<WrongExpectedVersionException>(() => Save(aggregate, async: true));
		}

		Assert.Equal(4, StoredEvents(aggregate).Select(e => e.EventId).Distinct().Count());
		Assert.Equal(2, _lossy.Appends.Count);
		Assert.Equal(_lossy.Appends[0].Select(e => e.EventId), _lossy.Appends[1].Select(e => e.EventId));
		if (!StoreRecognisesRepeats) {
			return; // The conflicted save was never accepted, so nothing further can land.
		}

		aggregate.Add(shared);
		await Save(aggregate, async: true);
		Assert.Equal(5, StoredEvents(aggregate).Select(e => e.EventId).Distinct().Count());
	}

	public record Uncorrelated(int Value);

	public readonly record struct ValueEvent(int Value);

	private sealed class RaisesAnything : EventDrivenStateMachine {
		public RaisesAnything(Guid id, params object[] events) {
			Id = id;
			foreach (var @event in events) { Raise(@event); }
		}
		public void Add(object @event) => Raise(@event);
	}

	private enum Loss { None, BeforeWriting, AfterWriting }

	/// <summary>A connection that can lose the store's answer to an append, or the append itself.</summary>
	private sealed class LossyConnection(GrpcConnectionWrapper inner) : IStreamStoreConnection, IStreamStoreConnectionAsync {
		/// <summary>What happens to the next append; the one after goes through.</summary>
		public Loss NextAppend { get; set; }
		/// <summary>Has the store see different ids from those it is sent.</summary>
		public bool IgnoresEventIds { get; set; }
		public List<EventData[]> Appends { get; } = [];

		public WriteResult AppendToStream(string stream, long expectedVersion, UserCredentials? credentials = null, params EventData[] events) {
			Appends.Add(events);
			var loss = NextAppend;
			NextAppend = Loss.None;
			if (loss == Loss.BeforeWriting) { throw new OperationCanceledException("Lost before writing."); }
			var received = IgnoresEventIds
				? events.Select(e => new EventData(Guid.NewGuid(), e.EventType, e.IsJson, e.Data, e.Metadata)).ToArray()
				: events;
			var result = inner.AppendToStream(stream, expectedVersion, credentials, received);
			return loss == Loss.AfterWriting ? throw new OperationCanceledException("Lost after writing.") : result;
		}

		public async Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events, CancellationToken cancellationToken = default) {
			await Task.CompletedTask;
			return AppendToStream(stream, expectedVersion, null, events.ToArray());
		}

		public string ConnectionName => inner.ConnectionName;
		public void Connect() => inner.Connect();
		public void Close() => inner.Close();
		public void Dispose() => inner.Dispose();
		public StreamEventsSlice ReadStreamForward(string stream, long start, long count, UserCredentials? credentials = null) =>
			inner.ReadStreamForward(stream, start, count, credentials);
		public StreamEventsSlice ReadStreamBackward(string stream, long start, long count, UserCredentials? credentials = null) =>
			inner.ReadStreamBackward(stream, start, count, credentials);
		public Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default) =>
			inner.ReadStreamForwardAsync(stream, start, count, cancellationToken);
		public Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default) =>
			inner.ReadStreamBackwardAsync(stream, start, count, cancellationToken);
		public void DeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) => throw new NotSupportedException();
		public void HardDeleteStream(string stream, long expectedVersion, UserCredentials? credentials = null) => throw new NotSupportedException();
		public Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public IDisposable SubscribeToStream(string stream, Action<RecordedEvent> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) => throw new NotSupportedException();
		public IDisposable SubscribeToStreamFrom(string stream, long? lastCheckpoint, CatchUpSubscriptionSettings? settings, Action<RecordedEvent> eventAppeared, Action<Unit>? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null) => throw new NotSupportedException();
		public IDisposable SubscribeToAll(Action<RecordedEvent> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null, bool resolveLinkTos = true) => throw new NotSupportedException();
		public IDisposable SubscribeToAllFrom(Position from, Action<RecordedEvent> eventAppeared, CatchUpSubscriptionSettings? settings = null, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, UserCredentials? credentials = null, bool resolveLinkTos = true) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToStreamAsync(string stream, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToStreamFromAsync(string stream, long? lastCheckpoint, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToAllAsync(Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToAllFromAsync(Position from, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToAllFilteredAsync(Position from, Func<RecordedEvent, CancellationToken, Task> eventAppeared, StreamStoreEventFilter? filter, Action? liveProcessingStarted = null, Action<Position>? checkpointReached = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	}
}
