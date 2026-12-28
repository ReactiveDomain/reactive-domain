using ReactiveDomain.EventStore;
using ReactiveDomain.Messaging;
using ReactiveDomain.Testing;
using ReactiveDomain.Testing.EventStore;
using Xunit;
using Account = ReactiveDomain.Foundation.Tests.when_using_correlated_repository.Account;
using CreateAccount = ReactiveDomain.Foundation.Tests.when_using_correlated_repository.CreateAccount;
using CreditAccount = ReactiveDomain.Foundation.Tests.when_using_correlated_repository.CreditAccount;

namespace ReactiveDomain.Foundation.Tests;

// ReSharper disable once InconsistentNaming
public sealed class when_using_async_repository : IDisposable {
	private readonly GrpcConnectionWrapper _store = StreamStoreTestHost.CreateConnection("asyncRepo");
	private readonly PrefixedCamelCaseStreamNameBuilder _namer = new();
	private readonly JsonMessageSerializer _serializer = new();
	private readonly IConfiguredConnection _configured;
	private readonly IRepository _syncRepo;
	private readonly IRepositoryAsync _repo;

	public when_using_async_repository() {
		_store.Connect();
		_configured = new ConfiguredConnection(_store, _namer, _serializer);
		_syncRepo = _configured.GetRepository();
		_repo = _configured.GetAsyncRepository();
	}

	public void Dispose() => _store.Dispose();

	private static TestWoftamAggregate NewAggregate(int events) {
		var aggregate = new TestWoftamAggregate(Guid.NewGuid());
		aggregate.ProduceEvents(events);
		return aggregate;
	}

	private string StreamOf(IEventSource aggregate) => _namer.GenerateForAggregate(aggregate.GetType(), aggregate.Id);

	[Fact]
	public async Task loads_what_it_saved_across_several_pages() {
		var aggregate = NewAggregate(1200);

		var checkpoint = await _repo.SaveAsync(aggregate);
		var loaded = await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id);

		Assert.Equal(StreamOf(aggregate), checkpoint.StreamName);
		Assert.Equal(1200, checkpoint.Version);
		// At or after the last event: a store may report the write as a whole, which sits past the
		// batch's last event, and a Position supports comparison only.
		Assert.True(_store.ReadStreamBackward(StreamOf(aggregate), StreamPosition.End, 1).Events[0].Position!.Value
			<= checkpoint.Position!.Value);
		Assert.False(aggregate.HasRecordedEvents);
		Assert.Equal(1200, aggregate.Version);
		Assert.Equal(1200, loaded.AppliedEventCount);
		Assert.Equal(1200, loaded.Version);
	}

	[Fact]
	public async Task an_aggregate_moves_between_the_sync_and_async_repositories() {
		var aggregate = NewAggregate(1);
		_syncRepo.Save(aggregate);

		var loadedAsync = await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id);
		loadedAsync.ProduceEvents(1);
		_syncRepo.Save(loadedAsync);
		var loadedSync = _syncRepo.GetById<TestWoftamAggregate>(aggregate.Id);
		loadedSync.ProduceEvents(1);
		await _repo.SaveAsync(loadedSync);

		Assert.Equal(3, (await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id)).AppliedEventCount);
	}

	[Fact]
	public async Task stamps_the_metadata_the_sync_repository_stamps() {
		var userId = Guid.NewGuid();
		var viaSync = NewAggregate(1);
		var viaAsync = NewAggregate(1);

		_configured.GetRepository(currentPolicyUserId: () => userId).Save(viaSync);
		await _configured.GetAsyncRepository(() => userId).SaveAsync(viaAsync);

		string MetadataOf(IEventSource aggregate) =>
			System.Text.Encoding.UTF8.GetString(_store.ReadStreamForward(StreamOf(aggregate), 0, 1).Events[0].Metadata);
		var expected = Newtonsoft.Json.Linq.JObject.Parse(MetadataOf(viaSync));
		var actual = Newtonsoft.Json.Linq.JObject.Parse(MetadataOf(viaAsync));
		Assert.Contains(userId.ToString(), MetadataOf(viaAsync));
		Assert.Equal(expected.Properties().Select(p => p.Name), actual.Properties().Select(p => p.Name));
	}

	[Fact]
	public async Task loads_the_requested_version() {
		var aggregate = NewAggregate(600);
		await _repo.SaveAsync(aggregate);

		Assert.Equal(64, (await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id, 65)).AppliedEventCount);
		Assert.Equal(549, (await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id, 550)).AppliedEventCount);
	}

	[Fact]
	public async Task a_version_beyond_the_stream_throws_from_both_loads() {
		var aggregate = NewAggregate(3);
		await _repo.SaveAsync(aggregate);

		await Assert.ThrowsAsync<AggregateVersionException>(() => _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id, 50));
		await Assert.ThrowsAsync<AggregateVersionException>(() => _repo.TryGetByIdAsync<TestWoftamAggregate>(aggregate.Id, 50));
		await Assert.ThrowsAsync<InvalidOperationException>(() => _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id, 0));
	}

	[Fact]
	public async Task a_missing_aggregate_is_null_or_not_found() {
		Assert.Null(await _repo.TryGetByIdAsync<TestWoftamAggregate>(Guid.NewGuid()));
		await Assert.ThrowsAsync<AggregateNotFoundException>(() => _repo.GetByIdAsync<TestWoftamAggregate>(Guid.NewGuid()));
	}

	[Fact]
	public async Task a_deleted_aggregate_is_null_or_deleted() {
		var repo = Over(new HookedStore(_store) { OnRead = stream => Task.FromResult<StreamEventsSlice>(new StreamDeletedSlice(stream)) });

		Assert.Null(await repo.TryGetByIdAsync<TestWoftamAggregate>(Guid.NewGuid()));
		await Assert.ThrowsAsync<AggregateDeletedException>(() => repo.GetByIdAsync<TestWoftamAggregate>(Guid.NewGuid()));
	}

	[Fact]
	public async Task an_unreadable_stream_throws_rather_than_reading_as_missing() {
		var repo = Over(new HookedStore(_store) { OnRead = _ => Task.FromException<StreamEventsSlice>(new IOException("store down")) });

		await Assert.ThrowsAsync<IOException>(() => repo.TryGetByIdAsync<TestWoftamAggregate>(Guid.NewGuid()));
	}

	[Fact]
	public async Task an_event_that_does_not_deserialize_throws_rather_than_reading_as_missing() {
		var id = Guid.NewGuid();
		_store.AppendToStream(_namer.GenerateForAggregate(typeof(TestWoftamAggregate), id), ExpectedVersion.NoStream, null,
			new EventData(Guid.NewGuid(), nameof(WoftamEvent), true, "not json"u8.ToArray(), "not json"u8.ToArray()));

		await Assert.ThrowsAnyAsync<Newtonsoft.Json.JsonException>(() => _repo.TryGetByIdAsync<TestWoftamAggregate>(id));
	}

	[Fact]
	public async Task a_save_that_loses_the_race_leaves_the_aggregate_as_it_was() {
		var aggregate = NewAggregate(1);
		await _repo.SaveAsync(aggregate);
		var competitor = await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id);
		competitor.ProduceEvents(1);
		await _repo.SaveAsync(competitor);
		aggregate.ProduceEvents(2);

		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => _repo.SaveAsync(aggregate));

		Assert.Equal(1, aggregate.Version);
		Assert.Equal(2, ((IEventSource)aggregate).TakeEvents().Length);
	}

	[Fact]
	public async Task a_save_cancelled_beforehand_writes_nothing_and_can_be_repeated() {
		var aggregate = NewAggregate(1);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => _repo.SaveAsync(aggregate, new CancellationToken(canceled: true)));

		Assert.True(aggregate.HasRecordedEvents);
		Assert.Null(await _repo.TryGetByIdAsync<TestWoftamAggregate>(aggregate.Id));
		await _repo.SaveAsync(aggregate);
		Assert.Equal(1, (await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id)).AppliedEventCount);
	}

	[Fact]
	public async Task cancelling_a_load_throws_from_both_loads() {
		var aggregate = NewAggregate(1);
		await _repo.SaveAsync(aggregate);
		var cancelled = new CancellationToken(canceled: true);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id, cancellationToken: cancelled));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _repo.TryGetByIdAsync<TestWoftamAggregate>(aggregate.Id, cancellationToken: cancelled));
	}

	[Fact]
	public async Task an_aggregate_being_saved_refuses_new_events_and_a_second_save() {
		var storeAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var repo = Over(new HookedStore(_store) { BeforeAppend = () => storeAnswers.Task });
		var aggregate = NewAggregate(1);

		var saving = repo.SaveAsync(aggregate);

		Assert.False(saving.IsCompleted);
		Assert.Throws<InvalidOperationException>(() => aggregate.ProduceEvents(1));
		Assert.Throws<InvalidOperationException>(() => aggregate.TakeEvents());
		await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SaveAsync(aggregate));

		storeAnswers.SetResult();
		await saving;
		Assert.Equal(1, aggregate.Version);
		aggregate.ProduceEvents(1);
		await repo.SaveAsync(aggregate);
		Assert.Equal(2, (await _repo.GetByIdAsync<TestWoftamAggregate>(aggregate.Id)).AppliedEventCount);
	}

	[Fact]
	public async Task saving_with_nothing_recorded_writes_nothing() {
		var aggregate = NewAggregate(1);
		await _repo.SaveAsync(aggregate);
		var repo = Over(new HookedStore(_store) { BeforeAppend = () => throw new InvalidOperationException("Nothing should be appended.") });

		var checkpoint = await repo.SaveAsync(aggregate);

		Assert.Equal(1, checkpoint.Version);
		Assert.Null(checkpoint.Position);
	}

	[Fact]
	public async Task an_event_source_without_its_own_awaitable_take_is_saved_at_the_version_it_had() {
		var source = new MinimalEventSource();

		var checkpoint = await _repo.SaveAsync(source);

		Assert.Equal(0, checkpoint.Version);
		Assert.Single(_store.ReadStreamForward(StreamOf(source), 0, 5).Events);
	}

	[Fact]
	public void a_connection_that_can_only_block_offers_no_async_repository() {
		IConfiguredConnection configured = new ConfiguredConnection(new NullConnection(), _namer, _serializer);

		var refused = Assert.Throws<NotSupportedException>(() => configured.GetAsyncRepository());
		Assert.Contains(nameof(NullConnection), refused.Message);
		Assert.Throws<NotSupportedException>(() => configured.GetAsyncCorrelatedRepository());
	}

	[Fact]
	public void a_configured_connection_written_without_the_async_members_refuses_them() {
		// It wraps a capable connection, so handing one out would bypass whatever the wrapper adds.
		IConfiguredConnection wrapper = new HookedConnection(_configured);

		Assert.Throws<NotSupportedException>(() => wrapper.GetAsyncRepository());
		Assert.Throws<NotSupportedException>(() => wrapper.GetAsyncCorrelatedRepository());
	}

	[Fact]
	public async Task a_catch_up_connection_offers_the_async_repositories_of_the_one_it_wraps() {
		var wrapper = new CatchUpConnection(_configured);
		var aggregate = NewAggregate(1);

		await wrapper.GetAsyncRepository().SaveAsync(aggregate);

		Assert.NotNull(await _repo.TryGetByIdAsync<TestWoftamAggregate>(aggregate.Id));
		Assert.NotNull(wrapper.GetAsyncCorrelatedRepository());
	}

	/// <summary>An aggregate holding <paramref name="loaded"/> events whose stream has <paramref name="saved"/>.</summary>
	private TestWoftamAggregate Behind(int loaded, int saved) {
		var ahead = NewAggregate(saved - 1); // the constructor raises one
		_syncRepo.Save(ahead);
		return _syncRepo.GetById<TestWoftamAggregate>(ahead.Id, loaded);
	}

	[Theory]
	[InlineData(1, 1)]
	[InlineData(3, 3)]
	[InlineData(3, 10)]
	[InlineData(3, 1300)] // more than two pages
	[InlineData(500, 1000)] // ends on a page boundary
	public async Task update_brings_the_instance_up_to_date(int loaded, int saved) {
		var aggregate = Behind(loaded, saved);

		await _repo.UpdateAsync(aggregate);

		Assert.Equal(saved - 1, aggregate.Version);
		Assert.Equal(saved - 1, aggregate.AppliedEventCount);
		aggregate.ProduceEvents(1);
		await _repo.SaveAsync(aggregate);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)] // the last event held is number 2
	[InlineData(4)]
	[InlineData(503)]
	[InlineData(600)]
	[InlineData(601)]
	public async Task update_to_a_version_does_what_the_blocking_one_does(int version) {
		var expected = Behind(3, 600);
		var actual = _syncRepo.GetById<TestWoftamAggregate>(expected.Id, 3);

		var expectedError = Record.Exception(() => _syncRepo.Update(ref expected, version));
		var actualError = await Record.ExceptionAsync(() => _repo.UpdateAsync(actual, version));

		Assert.Equal(expectedError?.GetType(), actualError?.GetType());
		Assert.Equal(expected.Version, actual.Version);
	}

	[Fact]
	public async Task updating_to_the_version_already_held_reads_nothing() {
		var aggregate = Behind(3, 10);
		var repo = Over(new HookedStore(_store) { OnRead = _ => throw new InvalidOperationException("read") });

		await repo.UpdateAsync(aggregate, 3);

		Assert.Equal(2, aggregate.Version);
	}

	[Fact]
	public async Task update_says_when_there_is_nothing_to_update_from() {
		await Assert.ThrowsAsync<AggregateNotFoundException>(() => _repo.UpdateAsync(new TestWoftamAggregate(Guid.NewGuid())));

		var deleted = Behind(2, 5);
		var repo = Over(new HookedStore(_store) {
			OnRead = stream => Task.FromResult<StreamEventsSlice>(new StreamDeletedSlice(stream))
		});
		await Assert.ThrowsAsync<AggregateDeletedException>(() => repo.UpdateAsync(deleted));

		await Assert.ThrowsAsync<ArgumentNullException>(() => _repo.UpdateAsync<TestWoftamAggregate>(null!));
	}

	[Fact]
	public async Task an_update_cancelled_part_way_can_be_repeated() {
		var aggregate = Behind(1, 1300);
		using var cancel = new CancellationTokenSource();
		var reads = 0;
		var repo = Over(new HookedStore(_store) {
			OnRead = stream => {
				if (++reads == 2) { cancel.Cancel(); }
				return null!;
			}
		});
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repo.UpdateAsync(aggregate, cancellationToken: cancel.Token));
		Assert.Equal(500, aggregate.Version); // one page past the event it had

		await _repo.UpdateAsync(aggregate);

		Assert.Equal(1299, aggregate.Version);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task a_deleted_aggregate_cannot_be_loaded(bool hard, bool correlated) {
		var aggregate = NewAggregate(2);
		await _repo.SaveAsync(aggregate);
		var correlatedRepo = _configured.GetAsyncCorrelatedRepository();

		await ((hard, correlated) switch {
			(false, false) => _repo.DeleteAsync(aggregate),
			(false, true) => correlatedRepo.DeleteAsync(aggregate),
			(true, false) => _repo.HardDeleteAsync(aggregate),
			(true, true) => correlatedRepo.HardDeleteAsync(aggregate)
		});

		Assert.Null(await _repo.TryGetByIdAsync<TestWoftamAggregate>(aggregate.Id));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_delete_names_the_version_the_aggregate_was_loaded_at(bool hard) {
		var aggregate = Behind(2, 5);
		aggregate.ProduceEvents(3); // never saved, so no part of the version
		var store = new HookedStore(_store);

		await (hard ? Over(store).HardDeleteAsync(aggregate) : Over(store).DeleteAsync(aggregate));

		Assert.Equal((StreamOf(aggregate), 1L, hard), Assert.Single(store.Deletes));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_delete_cancelled_before_it_starts_deletes_nothing(bool hard) {
		var aggregate = Behind(5, 5);
		var cancelled = new CancellationToken(canceled: true);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			hard ? _repo.HardDeleteAsync(aggregate, cancelled) : _repo.DeleteAsync(aggregate, cancelled));

		Assert.NotNull(await _repo.TryGetByIdAsync<TestWoftamAggregate>(aggregate.Id));
	}

	private StreamStoreRepositoryAsync Over(HookedStore store) => new(_namer, store, _serializer);

	/// <summary>The store, with a hook in front of its reads and one in front of its appends.</summary>
	private sealed class HookedStore(GrpcConnectionWrapper inner) : IStreamStoreConnectionAsync {
		public Func<string, Task<StreamEventsSlice>>? OnRead { get; init; }
		public Func<Task>? BeforeAppend { get; init; }

		public Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default) =>
			OnRead?.Invoke(stream) ?? inner.ReadStreamForwardAsync(stream, start, count, cancellationToken);

		public Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count, CancellationToken cancellationToken = default) =>
			OnRead?.Invoke(stream) ?? inner.ReadStreamBackwardAsync(stream, start, count, cancellationToken);

		public async Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion, IEnumerable<EventData> events, CancellationToken cancellationToken = default) {
			await (BeforeAppend?.Invoke() ?? Task.CompletedTask);
			return await inner.AppendToStreamAsync(stream, expectedVersion, events, cancellationToken);
		}

		/// <summary>What the repository sent, not what the store did: deletes are recorded, never forwarded.</summary>
		public List<(string Stream, long ExpectedVersion, bool Hard)> Deletes { get; } = [];

		public Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) {
			Deletes.Add((stream, expectedVersion, false));
			return Task.CompletedTask;
		}

		public Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) {
			Deletes.Add((stream, expectedVersion, true));
			return Task.CompletedTask;
		}
		public Task<IDisposable> SubscribeToStreamAsync(string stream, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToStreamFromAsync(string stream, long? lastCheckpoint, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToAllAsync(Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToAllFromAsync(Position from, Func<RecordedEvent, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public Task<IDisposable> SubscribeToAllFilteredAsync(Position from, Func<RecordedEvent, CancellationToken, Task> eventAppeared, StreamStoreEventFilter? filter, Action? liveProcessingStarted = null, Action<Position>? checkpointReached = null, Action<SubscriptionDropReason, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
	}

	private sealed class MinimalEventSource : IEventSource {
		private readonly List<object> _recorded = [new WoftamEvent("a", "b")];
		public Guid Id { get; } = Guid.NewGuid();
		public long ExpectedVersion { get; set; } = -1;
		public bool HasRecordedEvents => _recorded.Count > 0;
		public void RestoreFromEvents(IEnumerable<object> events) => throw new NotSupportedException();
		public void UpdateWithEvents(IEnumerable<object> events, long expectedVersion) => throw new NotSupportedException();
		public object[] TakeEvents() {
			var taken = _recorded.ToArray();
			_recorded.Clear();
			ExpectedVersion += taken.Length;
			return taken;
		}
	}
}

// ReSharper disable once InconsistentNaming
public sealed class when_using_async_correlated_repository : IDisposable {
	private readonly GrpcConnectionWrapper _store = StreamStoreTestHost.CreateConnection("asyncCorrelatedRepo");
	private readonly JsonMessageSerializer _serializer = new();
	private readonly PrefixedCamelCaseStreamNameBuilder _namer = new();
	private readonly ICorrelatedRepositoryAsync _repo;
	private readonly Guid _accountId = Guid.NewGuid();
	private readonly ICorrelatedMessage _source;

	public when_using_async_correlated_repository() {
		_store.Connect();
		var configured = new ConfiguredConnection(_store, _namer, _serializer);
		_repo = configured.GetAsyncCorrelatedRepository();
		_source = MessageBuilder.New(() => new CreditAccount(_accountId, 50));
		var account = new Account(_accountId, MessageBuilder.New(() => new CreateAccount(_accountId)));
		account.Credit(7);
		account.Credit(13);
		configured.GetCorrelatedRepository().Save(account);
	}

	public void Dispose() => _store.Dispose();

	private void AssertCorrelatedToSource(long firstEvent, int count) {
		var events = _store.ReadStreamForward(_namer.GenerateForAggregate(typeof(Account), _accountId), firstEvent, count).Events;
		Assert.Equal(count, events.Length);
		foreach (var recorded in events) {
			var evt = Assert.IsAssignableFrom<ICorrelatedMessage>(_serializer.Deserialize(recorded));
			Assert.Equal(_source.MsgId, evt.CausationId);
			Assert.Equal(_source.CorrelationId, evt.CorrelationId);
		}
	}

	[Fact]
	public async Task arms_what_it_loads_and_save_ends_the_unit_of_work() {
		var account = await _repo.GetByIdAsync<Account>(_accountId, _source);
		account.Credit(50);

		var checkpoint = await _repo.SaveAsync(account);

		Assert.Equal(3, checkpoint.Version);
		AssertCorrelatedToSource(3, 1);
		Assert.Throws<InvalidOperationException>(() => account.Credit(1));
	}

	[Fact]
	public async Task loads_the_requested_version() {
		Assert.Equal(7, (await _repo.GetByIdAsync<Account>(_accountId, _source, 2)).Balance);
		Assert.Equal(7, (await _repo.TryGetByIdAsync<Account>(_accountId, _source, 2))!.Balance);
	}

	[Fact]
	public async Task a_missing_aggregate_is_null_or_not_found() {
		Assert.Null(await _repo.TryGetByIdAsync<Account>(Guid.NewGuid(), _source));
		await Assert.ThrowsAsync<AggregateNotFoundException>(() => _repo.GetByIdAsync<Account>(Guid.NewGuid(), _source));
	}

	[Fact]
	public async Task try_get_arms_what_it_loads() {
		var account = await _repo.TryGetByIdAsync<Account>(_accountId, _source);

		Assert.NotNull(account);
		account.Credit(50);
		await _repo.SaveAsync(account);
		AssertCorrelatedToSource(3, 1);
	}

	[Fact]
	public async Task save_and_continue_keeps_the_source_armed() {
		var account = await _repo.GetByIdAsync<Account>(_accountId, _source);
		account.Credit(50);
		await _repo.SaveAndContinueAsync(account);
		account.Credit(49);
		await _repo.SaveAsync(account);

		AssertCorrelatedToSource(3, 2);
		Assert.Throws<InvalidOperationException>(() => account.Credit(1));
	}

	[Fact]
	public async Task a_save_and_continue_that_throws_does_not_keep_the_source_past_the_next_save() {
		var account = await _repo.GetByIdAsync<Account>(_accountId, _source);
		account.Credit(50);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => _repo.SaveAndContinueAsync(account, new CancellationToken(canceled: true)));

		await _repo.SaveAsync(account);
		Assert.Throws<InvalidOperationException>(() => account.Credit(1));
	}
}
