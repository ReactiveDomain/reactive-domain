using ReactiveDomain.Foundation;
using ReactiveDomain.Testing.EventStore;
using Xunit;

namespace ReactiveDomain.Testing.Tests.Specifications;

// MockRepositorySpecification's acceptance for running on the real store: every specification gets
// a partition of its own on the shared in-process host, so concurrent tests cannot bleed events
// into each other's queues or streams.
public sealed class PartitionIsolationTests {
	[Fact]
	public void specs_with_the_same_schema_do_not_share_streams() {
		using var left = new MockRepositorySpecification();
		using var right = new MockRepositorySpecification();
		var id = Guid.NewGuid();

		// The same aggregate id in both specs: the same stream name, written once per partition.
		left.Repository.Save(new TestAggregate(id));
		right.Repository.Save(new TestAggregate(id));
		left.AwaitEventDelivery();
		right.AwaitEventDelivery();

		left.RepositoryEvents
			.AssertNext<TestAggregateMessages.NewAggregate>(e => e.AggregateId == id, "Aggregate Id Mismatch")
			.AssertEmpty();
		right.RepositoryEvents
			.AssertNext<TestAggregateMessages.NewAggregate>(e => e.AggregateId == id, "Aggregate Id Mismatch")
			.AssertEmpty();

		// A second save through the other spec's repository would collide on the stream's expected
		// version if the partitions shared a database; reading it back proves each saw one event.
		var fromLeft = new TestAggregate(Guid.NewGuid());
		left.Repository.Save(fromLeft);
		left.AwaitEventDelivery();
		right.RepositoryEvents.AssertEmpty();
	}

	[Fact]
	public void parallel_specs_see_only_their_own_events() {
		// Eight-wide oversubscribes a Small-capacity runner past its delivery budget, so the
		// fan-out follows the capacity bucket; two is still parallel enough to prove isolation.
		var specCount = TestTimeouts.Capacity == TestCapacity.Small ? 2 : 8;
		var failures = new List<Exception>();

		Parallel.For(0, specCount, _ => {
			try {
				using var spec = new MockRepositorySpecification();
				var id = Guid.NewGuid();
				spec.Repository.Save(new TestAggregate(id));
				spec.AwaitEventDelivery();
				spec.RepositoryEvents
					.AssertNext<TestAggregateMessages.NewAggregate>(e => e.AggregateId == id, "Aggregate Id Mismatch")
					.AssertEmpty();
			} catch (Exception ex) {
				lock (failures) {
					failures.Add(ex);
				}
			}
		});

		Assert.Empty(failures);
	}

	[Fact]
	public void a_direct_host_connection_reads_back_what_it_wrote() {
		using var connection = StreamStoreTestHost.CreateConnection("isolation-direct");
		connection.Connect();
		var serializer = new JsonMessageSerializer();
		var evt = new TestEvent();

		connection.AppendToStream("isolationDirect", ExpectedVersion.Any, null, serializer.Serialize(evt));

		var slice = connection.ReadStreamForward("isolationDirect", 0, 10);
		var recorded = Assert.Single(slice.Events);
		var message = Assert.IsType<TestEvent>(serializer.Deserialize(recorded));
		Assert.Equal(evt.MsgId, message.MsgId);
	}
}
