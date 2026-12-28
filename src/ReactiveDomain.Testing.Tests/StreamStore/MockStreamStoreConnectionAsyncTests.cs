using ReactiveDomain.Testing.EventStore;
using Xunit;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Pins the asynchronous surface of <see cref="MockStreamStoreConnection"/> to the same store its sync surface uses.</summary>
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
	[InlineData(ExpectedVersion.NoStream)]
	[InlineData(1)]
	public async Task repeating_an_append_returns_the_original_result_and_writes_nothing(long expectedVersion) {
		if (expectedVersion != ExpectedVersion.NoStream) {
			_connection.AppendToStream(_stream, ExpectedVersion.NoStream, null, NewEvents((int)expectedVersion + 1));
		}
		var events = NewEvents(2);
		var written = await _connection.AppendToStreamAsync(_stream, expectedVersion, events);
		await _connection.AppendToStreamAsync(_stream, written.NextExpectedVersion, NewEvents(1));
		var stored = _connection.ReadStreamForward(_stream, 0, 10).Events;
		var delivered = 0;
		using var subscription = _connection.SubscribeToStream(_stream, _ => delivered++);

		Assert.Equal(written, await _connection.AppendToStreamAsync(_stream, expectedVersion, events));
		Assert.Equal(written, _connection.AppendToStream(_stream, expectedVersion, null, events));

		Assert.Equal(stored, _connection.ReadStreamForward(_stream, 0, 10).Events);
		Assert.Equal(0, delivered);
		_connection.AppendToStream(_stream, stored.Length - 1, null, NewEvents(1));
		Assert.Equal(1, delivered);
	}

	[Fact]
	public void an_append_that_is_not_the_same_events_is_a_version_conflict() {
		var written = NewEvents(2);
		_connection.AppendToStream(_stream, ExpectedVersion.NoStream, null, written);

		foreach (var events in new[] { NewEvents(2), [.. written, .. NewEvents(1)], [written[0], .. NewEvents(1)], [written[1]], [] }) {
			Assert.Throws<WrongExpectedVersionException>(() => _connection.AppendToStream(_stream, ExpectedVersion.NoStream, null, events));
		}

		Assert.Equal(2, _connection.ReadStreamForward(_stream, 0, 10).Events.Length);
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
