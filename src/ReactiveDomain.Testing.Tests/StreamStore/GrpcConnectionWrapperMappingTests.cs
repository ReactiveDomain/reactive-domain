using KurrentDB.Client;
using ReactiveDomain.EventStore;
using Xunit;
using EsdbPosition = KurrentDB.Client.Position;
using EsdbStreamPosition = KurrentDB.Client.StreamPosition;
using Reply = ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore.Reply;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>
/// Pins <see cref="GrpcConnectionWrapper.ToRecordedEvent(ResolvedEvent, string?)"/>: ProjectedEvent tagging,
/// CreatedEpoch Unix-ms, Position from OriginalPosition, null-event skip, and hard-deleted streams.
/// </summary>
public sealed class GrpcConnectionWrapperMappingTests {
	private static Dictionary<string, string> Meta(string type, string contentType = "application/json") => new() {
		["type"] = type,
		["created"] = "1000",
		["content-type"] = contentType
	};

	private static EventRecord MakeEvent(string stream, ulong number, string type, Uuid? id = null,
		EsdbPosition? position = null) =>
		new(stream, id ?? Uuid.NewUuid(), new EsdbStreamPosition(number),
			position ?? new EsdbPosition(number, number),
			Meta(type), new byte[] { 1, 2, 3 }, new byte[] { 4, 5 });

	[Fact]
	public void link_resolved_deliveries_are_tagged_as_projected_events() {
		var id = Uuid.NewUuid();
		var source = MakeEvent("account-123", 7, "CreditApplied", id, new EsdbPosition(100, 100));
		var link = MakeEvent("$ce-account", 42, "$>", position: new EsdbPosition(200, 200));
		var resolved = new ResolvedEvent(source, link, commitPosition: 200);

		var delivered = GrpcConnectionWrapper.ToRecordedEvent(resolved);

		var projected = Assert.IsType<ProjectedEvent>(delivered);
		Assert.Equal("$ce-account", projected.ProjectedStream);
		Assert.Equal(7, projected.OriginalEventNumber);
		Assert.Equal(42, projected.EventNumber);
		Assert.Equal("account-123", projected.EventStreamId);
		Assert.Equal(id.ToGuid(), projected.EventId);
		Assert.Equal("CreditApplied", projected.EventType);
		Assert.Equal(new byte[] { 1, 2, 3 }, projected.Data);
		Assert.Equal(new byte[] { 4, 5 }, projected.Metadata);
		Assert.True(projected.IsJson);
		Assert.NotNull(projected.Position);
		Assert.Equal(200, projected.Position!.Value.CommitPosition);
		Assert.Equal(200, projected.Position.Value.PreparePosition);
		Assert.Equal(((DateTimeOffset)source.Created).ToUnixTimeMilliseconds(), projected.CreatedEpoch);
	}

	[Fact]
	public void non_link_deliveries_stay_plain_recorded_events_with_position() {
		var id = Uuid.NewUuid();
		var source = MakeEvent("account-123", 7, "CreditApplied", id, new EsdbPosition(55, 55));
		var resolved = new ResolvedEvent(source, link: null, commitPosition: 55);

		var delivered = GrpcConnectionWrapper.ToRecordedEvent(resolved);

		Assert.NotNull(delivered);
		Assert.IsNotType<ProjectedEvent>(delivered);
		Assert.Equal("account-123", delivered!.EventStreamId);
		Assert.Equal(7, delivered.EventNumber);
		Assert.Equal(id.ToGuid(), delivered.EventId);
		Assert.NotNull(delivered.Position);
		Assert.Equal(55, delivered.Position!.Value.CommitPosition);
		Assert.Equal(55, delivered.Position.Value.PreparePosition);
		Assert.Equal(((DateTimeOffset)source.Created).ToUnixTimeMilliseconds(), delivered.CreatedEpoch);
	}

	[Fact]
	public void a_partitioned_connection_sees_partition_relative_stream_names() {
		var source = MakeEvent("p1.account-123", 7, "CreditApplied", position: new EsdbPosition(100, 100));
		var link = MakeEvent("$ce-p1.account", 42, "$>", position: new EsdbPosition(200, 200));
		var resolved = new ResolvedEvent(source, link, commitPosition: 200);

		var projected = Assert.IsType<ProjectedEvent>(GrpcConnectionWrapper.ToRecordedEvent(resolved, "p1"));

		Assert.Equal("$ce-account", projected.ProjectedStream);
		Assert.Equal("account-123", projected.EventStreamId);
	}

	[Theory]
	[InlineData("p1.account-123", "account-123")] // qualified plain name
	[InlineData("account-123", "account-123")] // already relative
	[InlineData("$ce-p1.account", "$ce-account")] // qualified after the category marker
	[InlineData("$et-CreditApplied", "$et-CreditApplied")] // event types carry no partition
	[InlineData("$streams", "$streams")] // system streams carry no partition
	[InlineData("$$p1.account-123", "$$account-123")] // metadata of a qualified stream
	[InlineData("p1x.account-123", "p1x.account-123")] // another partition's prefix is not this one's
	public void unqualify_strips_only_this_partitions_prefix(string wire, string expected) =>
		Assert.Equal(expected, GrpcConnectionWrapper.Unqualify(wire, "p1"));

	[Fact]
	public void created_epoch_is_unix_milliseconds_not_ticks() {
		var source = MakeEvent("s", 0, "T");
		var resolved = new ResolvedEvent(source, null, commitPosition: 1);
		var delivered = GrpcConnectionWrapper.ToRecordedEvent(resolved)!;

		Assert.NotEqual(source.Created.Ticks, delivered.CreatedEpoch);
		Assert.Equal(((DateTimeOffset)source.Created).ToUnixTimeMilliseconds(), delivered.CreatedEpoch);
	}

	private const string Deleted = "account-123";

	private static GrpcConnectionWrapper Scripted(params Reply[] replies) {
		var remaining = new Queue<Reply>(replies);
		return new ScriptedGrpcStore { Answer = (_, _) => Task.FromResult(remaining.Dequeue()) }.Connect();
	}

	[Fact]
	public void reading_a_hard_deleted_stream_forward_gives_a_deleted_slice() {
		using var connection = Scripted(Reply.StreamDeleted(Deleted));

		var slice = connection.ReadStreamForward(Deleted, 0, 1);

		Assert.IsType<StreamDeletedSlice>(slice);
		Assert.Equal(Deleted, slice.Stream);
	}

	[Fact]
	public void reading_a_hard_deleted_stream_backward_gives_a_deleted_slice() {
		using var connection = Scripted(Reply.StreamDeleted(Deleted));

		var slice = connection.ReadStreamBackward(Deleted, ReactiveDomain.StreamPosition.End, 1);

		Assert.IsType<StreamDeletedSlice>(slice);
		Assert.Equal(Deleted, slice.Stream);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void a_stream_hard_deleted_before_its_end_is_looked_up_reads_as_deleted(bool forward) {
		using var connection = Scripted(Reply.Messages(ScriptedGrpcStore.NothingRead()), Reply.StreamDeleted(Deleted));

		var slice = forward
			? connection.ReadStreamForward(Deleted, 0, 1)
			: connection.ReadStreamBackward(Deleted, ReactiveDomain.StreamPosition.End, 1);

		Assert.IsType<StreamDeletedSlice>(slice);
	}

	[Fact]
	public void appending_to_a_hard_deleted_stream_throws_stream_deleted() {
		using var connection = Scripted(Reply.StreamDeleted(Deleted));

		var thrown = Assert.Throws<ReactiveDomain.StreamDeletedException>(
			() => connection.AppendToStream(Deleted, ExpectedVersion.Any, null, NewEvent()));

		Assert.Equal(new StreamName(Deleted), thrown.Stream);
		Assert.IsType<KurrentDB.Client.StreamDeletedException>(thrown.InnerException);
	}

	[Fact]
	public async Task appending_async_to_a_hard_deleted_stream_throws_stream_deleted() {
		using var connection = Scripted(Reply.StreamDeleted(Deleted));

		var thrown = await Assert.ThrowsAsync<ReactiveDomain.StreamDeletedException>(
			() => connection.AppendToStreamAsync(Deleted, ExpectedVersion.Any, [NewEvent()]));

		Assert.Equal(new StreamName(Deleted), thrown.Stream);
		Assert.IsType<KurrentDB.Client.StreamDeletedException>(thrown.InnerException);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void deleting_a_hard_deleted_stream_throws_stream_deleted(bool hard) {
		using var connection = Scripted(Reply.StreamDeleted(Deleted));

		var thrown = Assert.Throws<ReactiveDomain.StreamDeletedException>(() => {
			if (hard)
				connection.HardDeleteStream(Deleted, ExpectedVersion.Any);
			else
				connection.DeleteStream(Deleted, ExpectedVersion.Any);
		});

		Assert.Equal(new StreamName(Deleted), thrown.Stream);
		Assert.IsType<KurrentDB.Client.StreamDeletedException>(thrown.InnerException);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task deleting_async_a_hard_deleted_stream_throws_stream_deleted(bool hard) {
		using var connection = Scripted(Reply.StreamDeleted(Deleted));

		var thrown = await Assert.ThrowsAsync<ReactiveDomain.StreamDeletedException>(() => hard
			? connection.HardDeleteStreamAsync(Deleted, ExpectedVersion.Any)
			: connection.DeleteStreamAsync(Deleted, ExpectedVersion.Any));

		Assert.Equal(new StreamName(Deleted), thrown.Stream);
		Assert.IsType<KurrentDB.Client.StreamDeletedException>(thrown.InnerException);
	}

	private static ReactiveDomain.EventData NewEvent() => new(Guid.NewGuid(), "Scripted", true, [1], [2]);
}
