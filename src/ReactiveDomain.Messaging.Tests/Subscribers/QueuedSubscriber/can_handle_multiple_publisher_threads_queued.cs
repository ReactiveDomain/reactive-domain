using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Testing;
using Xunit;

namespace ReactiveDomain.Messaging.Tests.Subscribers.QueuedSubscriber;

// ReSharper disable once InconsistentNaming
// ReSharper disable once RedundantExtendsListEntry
public sealed class can_handle_multiple_publisher_threads_queued {
	private class TestSubscriber(IBus bus) : Bus.QueuedSubscriber(bus);

	private const int Count = 100;
	private int _msgCount;
	private long _cmdCount;

	// The handlers live behind the subscriber's own queue, so an ack waits on that queue thread
	// being scheduled: the capacity budget, not the production default, is the bound a loaded test
	// machine can honor.
	private static Dispatcher NewDispatcher() => new("test", 2,
		defaultAckTimeout: TestTimeouts.CommandTimeout, defaultResponseTimeout: TestTimeouts.CommandTimeout);

	[Fact]
	void can_handle_threaded_messages() {
		var bus = NewDispatcher();
		using var sub = new TestSubscriber(bus);
		sub.Subscribe(
			new AdHocHandler<CountedTestMessage>(_ => Interlocked.Increment(ref _msgCount)));
		var messages = new IMessage[Count];
		for (int i = 0; i < Count; i++) {
			messages[i] = new CountedTestMessage(i);
		}

		for (int i = 0; i < Count; i++) {
			bus.Publish(messages[i]);
		}

		AssertEx.IsOrBecomesTrue(
			() => _msgCount == Count,
			msg: $"Expected message count to be {Count} Messages, found {_msgCount}");
	}

	[Fact]
	void can_handle_threaded_commands() {
		var bus = NewDispatcher();
		using var sub = new TestSubscriber(bus);
		sub.Subscribe(
			new AdHocCommandHandler<TestCommands.OrderedCommand>(cmd => {
				Interlocked.Increment(ref _cmdCount);
				return Interlocked.Read(ref _cmdCount) == cmd.SequenceNumber + 1;
			}));
		var messages = new TestCommands.OrderedCommand[Count];
		for (int i = 0; i < Count; i++) {
			messages[i] = new TestCommands.OrderedCommand(i);
		}

		for (int i = 0; i < Count; i++) {
			bus.Send(messages[i]);
		}

		AssertEx.IsOrBecomesTrue(
			() => _cmdCount == Count,
			msg: $"Expected Command count to be {Count} Commands, found {_cmdCount}");
	}

}
