using ReactiveDomain.Testing.EventStore;
using Xunit;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Pins the asynchronous roles of <see cref="MockStreamStoreConnection"/> to the same store its sync surface uses.</summary>
public sealed class MockStreamStoreConnectionAsyncTests : IDisposable {
	private readonly MockStreamStoreConnection _connection = new("async");
	private readonly string _stream = $"async-{Guid.NewGuid():N}";

	public MockStreamStoreConnectionAsyncTests() {
		_connection.Connect();
	}

	public void Dispose() => _connection.Dispose();

	private static EventData[] NewEvents(int count) =>
		Enumerable.Range(0, count).Select(_ => new EventData(Guid.NewGuid(), "Mocked", true, [1], [2])).ToArray();

	[Fact]
	public async Task async_appends_are_read_by_either_surface() {
		var written = await _connection.AppendToStreamAsync(_stream, ExpectedVersion.NoStream, NewEvents(3));

		Assert.Equal(2, written.NextExpectedVersion);
		Assert.NotNull(written.LogPosition);
		Assert.Equal([0L, 1L, 2L], _connection.ReadStreamForward(_stream, 0, 5).Events.Select(e => e.EventNumber));
		Assert.Equal([0L, 1L, 2L], (await _connection.ReadStreamForwardAsync(_stream, 0, 5)).Events.Select(e => e.EventNumber));
		Assert.Equal([2L, 1L], (await _connection.ReadStreamBackwardAsync(_stream, StreamPosition.End, 2)).Events.Select(e => e.EventNumber));
	}

	[Fact]
	public async Task a_version_conflict_arrives_through_the_task() {
		await _connection.AppendToStreamAsync(_stream, ExpectedVersion.NoStream, NewEvents(1));

		var append = _connection.AppendToStreamAsync(_stream, 5, NewEvents(1));

		await Assert.ThrowsAsync<WrongExpectedVersionException>(() => append);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task a_deleted_stream_reads_as_not_found(bool hard) {
		await _connection.AppendToStreamAsync(_stream, ExpectedVersion.NoStream, NewEvents(1));

		await (hard ? _connection.HardDeleteStreamAsync(_stream, 0) : _connection.DeleteStreamAsync(_stream, 0));

		Assert.IsType<StreamNotFoundSlice>(await _connection.ReadStreamForwardAsync(_stream, 0, 1));
	}

	[Fact]
	public async Task a_cancelled_token_leaves_the_store_untouched() {
		await _connection.AppendToStreamAsync(_stream, ExpectedVersion.NoStream, NewEvents(1));
		var cancelled = new CancellationToken(canceled: true);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _connection.AppendToStreamAsync(_stream, 0, NewEvents(1), cancelled));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _connection.DeleteStreamAsync(_stream, 0, cancelled));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _connection.HardDeleteStreamAsync(_stream, 0, cancelled));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _connection.ReadStreamForwardAsync(_stream, 0, 1, cancelled));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _connection.ReadStreamBackwardAsync(_stream, 0, 1, cancelled));

		Assert.Single(_connection.ReadStreamForward(_stream, 0, 5).Events);
	}
}
