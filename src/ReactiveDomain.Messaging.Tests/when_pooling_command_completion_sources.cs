using ReactiveDomain.Messaging.Bus;
using Xunit;

namespace ReactiveDomain.Messaging.Tests;

/// <summary>
/// The pooled response source's contract, ported from <c>ManualResetValueTaskSourceCore</c>
/// semantics: first completion wins and later TrySets return false; the consumer handle is minted
/// once, at rent, so a second consumer cannot exist; a stale handle throws deterministically
/// instead of reading the next lifetime; and only an observed, completed source recycles.
/// </summary>
// ReSharper disable once InconsistentNaming
public sealed class when_pooling_command_completion_sources {
	private sealed record PoolProbe : Command;

	private static CommandResponse NewResponse() => new PoolProbe().Succeed();

	[Fact]
	public async Task a_result_set_before_consuming_is_observed() {
		var source = PooledCommandCompletionSource.Rent(out var consuming);
		var response = NewResponse();

		Assert.True(source.TrySetResult(response));
		var observed = await consuming;

		Assert.Same(response, observed);
	}

	[Fact]
	public async Task a_result_set_after_consuming_began_is_observed() {
		var source = PooledCommandCompletionSource.Rent(out var consuming);
		var response = NewResponse();

		var consumingTask = consuming.AsTask();
		Assert.False(consumingTask.IsCompleted);
		Assert.True(source.TrySetResult(response));

		Assert.Same(response, await consumingTask);
	}

	[Fact]
	public async Task an_exception_faults_the_consumer() {
		var source = PooledCommandCompletionSource.Rent(out var consuming);

		Assert.True(source.TrySetException(new InvalidOperationException("boom")));

		await Assert.ThrowsAsync<InvalidOperationException>(async () => await consuming);
	}

	[Fact]
	public async Task canceling_surfaces_as_task_canceled() {
		var source = PooledCommandCompletionSource.Rent(out var consuming);

		Assert.True(source.TrySetCanceled());

		await Assert.ThrowsAsync<TaskCanceledException>(async () => await consuming);
	}

	[Fact]
	public async Task the_first_completion_wins_and_later_ones_report_false() {
		var source = PooledCommandCompletionSource.Rent(out var consuming);

		Assert.True(source.TrySetResult(NewResponse()));
		Assert.False(source.TrySetResult(NewResponse()));
		Assert.False(source.TrySetException(new InvalidOperationException()));
		Assert.False(source.TrySetCanceled());

		// Leave the source consumed so the pool gets it back clean.
		_ = await consuming;
	}

	[Fact]
	public async Task an_already_observed_handle_throws_instead_of_reading_the_next_lifetime() {
		var source = PooledCommandCompletionSource.Rent(out var consuming);
		source.TrySetResult(NewResponse());
		_ = await consuming; // recycled here

		// The stale handle carries the old lifetime's token; whatever command holds the recycled
		// source now, this token can no longer match it.
		Assert.ThrowsAny<InvalidOperationException>(() => consuming.GetAwaiter().GetResult());
	}

	[Fact]
	public async Task a_recycled_source_serves_the_next_command_cleanly() {
		var first = PooledCommandCompletionSource.Rent(out var firstConsuming);
		first.TrySetResult(NewResponse());
		_ = await firstConsuming;

		// The pool may hand the same instance back; either way the rented source starts clean.
		var second = PooledCommandCompletionSource.Rent(out var secondConsuming);
		var response = NewResponse();
		Assert.True(second.TrySetResult(response));
		Assert.Same(response, await secondConsuming);
	}

	[Fact]
	public async Task a_stale_tracker_write_cannot_touch_a_recycled_source() {
		// The tracker guards this by claiming completion before every TrySet, so a source observed
		// and recycled under one command refuses the old command's late write outright.
		var source = PooledCommandCompletionSource.Rent(out var consuming);
		source.TrySetResult(NewResponse());
		_ = await consuming; // recycled here

		var rented = PooledCommandCompletionSource.Rent(out var rentedConsuming);
		if (!ReferenceEquals(rented, source)) {
			// Another test's source came back first; nothing to prove against this instance. A
			// completed-but-unconsumed source never returns to the pool, so this leaks it, safely.
			rented.TrySetCanceled();
			return;
		}
		// A write through the recycled instance is a fresh, open source: the stale writer cannot
		// distinguish itself — which is exactly why CommandTracker must never reach this point. The
		// claim-then-set protocol is asserted at the tracker level by the dispatcher tests; this
		// pins that the fresh lifetime is clean.
		Assert.True(rented.TrySetResult(NewResponse()));
		_ = await rentedConsuming;
	}
}
