using ReactiveDomain.Foundation;
using Xunit;

namespace ReactiveDomain.Testing.Tests.StreamStore;

// ReSharper disable once InconsistentNaming
public sealed class when_checking_a_read_model_queue_is_drained {
	// What QueuedHandler exposes, in order, as its thread takes the one message queued on it.
	private static readonly (int MessageCount, bool Idle)[] Steps = [
		(1, true), // queued, thread not yet woken
		(1, false), // woken
		(0, false), // dequeued, handler running
		(0, true) // handled
	];

	private const int Handled = 3;

	public static TheoryData<int, int> Interleavings() {
		var data = new TheoryData<int, int>();
		for (var first = 0; first < Steps.Length; first++) {
			for (var second = first; second < Steps.Length; second++) { data.Add(first, second); }
		}
		return data;
	}

	[Theory]
	[MemberData(nameof(Interleavings))]
	public void a_message_is_never_reported_drained_before_it_is_handled(int firstRead, int secondRead) {
		var step = firstRead;
		var lastRead = firstRead;

		// Each read leaves the queue at the step the next one will see, whichever is made first.
		(int MessageCount, bool Idle) Read() {
			lastRead = step;
			step = secondRead;
			return Steps[lastRead];
		}

		var drained = ReadModelBase.IsDrained(() => Read().MessageCount, () => Read().Idle);

		Assert.Equal(lastRead == Handled, drained);
	}
}
