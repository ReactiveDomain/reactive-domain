using Grpc.Core;
using ReactiveDomain.Foundation;
using Xunit;
using static ReactiveDomain.Testing.Tests.StreamStore.ScriptedGrpcStore;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>Holds what a repeated save sends over the wire to what the save it repeats sent.</summary>
public sealed class GrpcRepeatedSaveTests {
	private static ConfiguredConnection Configure(IStreamStoreConnection connection) =>
		new(connection, new PrefixedCamelCaseStreamNameBuilder(), new JsonMessageSerializer());

	/// <summary>Raises an event whose metadata is only the commit headers, so equal appends are equal bytes.</summary>
	private sealed class Plain : EventDrivenStateMachine {
		public Plain() {
			Id = Guid.NewGuid();
			Raise(new Raised(1));
		}
	}

	public record Raised(int Value);

	[Fact]
	public async Task a_save_cancelled_while_the_store_holds_it_is_repeated_byte_for_byte() {
		var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var store = new ScriptedGrpcStore {
			Answer = async (_, callToken) => {
				if (!reached.TrySetResult()) {
					return Reply.Messages(Appended(revision: 0, position: 77));
				}
				await Task.Delay(Timeout.Infinite, callToken);
				throw new InvalidOperationException("An infinite delay ended.");
			}
		};
		using var connection = store.Connect();
		var repository = Configure(connection).GetAsyncRepository();
		var aggregate = new Plain();
		using var cancel = new CancellationTokenSource();

		var saving = repository.SaveAsync(aggregate, cancel.Token);
		await reached.Task.WaitAsync(TestTimeouts.WaitFor);
		cancel.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving.WaitAsync(TestTimeouts.WaitFor));
		var checkpoint = await repository.SaveAsync(aggregate);

		Assert.Equal(new Position(77, 77), checkpoint.Position);
		Assert.False(aggregate.HasRecordedEvents);
		Assert.Equal(2, store.AppendsReceived.Count);
		Assert.NotEmpty(store.AppendsReceived[0]);
		Assert.Equal(store.AppendsReceived[0], store.AppendsReceived[1]);
	}

	[Fact]
	public void a_sync_save_that_lost_its_answer_is_repeated_byte_for_byte() {
		var replies = new Queue<Reply>([Reply.Fault(StatusCode.Unavailable), Reply.Messages(Appended(revision: 0, position: 77))]);
		var store = new ScriptedGrpcStore { Answer = (_, _) => Task.FromResult(replies.Dequeue()) };
		using var connection = store.Connect();
		var repository = Configure(connection).GetRepository();
		var aggregate = new Plain();

		Assert.Throws<RpcException>(() => repository.Save(aggregate));
		repository.Save(aggregate);

		Assert.Equal(2, store.AppendsReceived.Count);
		Assert.NotEmpty(store.AppendsReceived[0]);
		Assert.Equal(store.AppendsReceived[0], store.AppendsReceived[1]);
	}
}
