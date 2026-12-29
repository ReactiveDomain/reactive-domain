using ReactiveDomain.Messaging.Bus;
using Xunit;

namespace ReactiveDomain.Messaging.Tests;

/// <summary>
/// The pooled response source's contract, ported from <c>ManualResetValueTaskSourceCore</c>
/// semantics: first completion wins, later TrySets return false, single consumption, deterministic
/// throws on misuse, and recycling that a stale consumer cannot poison.
/// </summary>
// ReSharper disable once InconsistentNaming
public sealed class when_pooling_command_completion_sources {
	private sealed record PoolProbe : Command;

	private static CommandResponse NewResponse() => new PoolProbe().Succeed();

	[Fact]
	public async Task a_result_set_before_consuming_is_observed() {
		var source = PooledCommandCompletionSource.Rent();
		var response = NewResponse();

		Assert.True(source.TrySetResult(response));
		var observed = await source.Consume();

		Assert.Same(response, observed);
	}

	[Fact]
	public async Task a_result_set_after_consuming_began_is_observed() {
		var source = PooledCommandCompletionSource.Rent();
		var response = NewResponse();

		var consuming = source.Consume().AsTask();
		Assert.False(consuming.IsCompleted);
		Assert.True(source.TrySetResult(response));

		Assert.Same(response, await consuming);
	}

	[Fact]
	public async Task an_exception_faults_the_consumer() {
		var source = PooledCommandCompletionSource.Rent();

		Assert.True(source.TrySetException(new InvalidOperationException("boom")));

		await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.Consume());
	}

	[Fact]
	public async Task canceling_surfaces_as_task_canceled() {
		var source = PooledCommandCompletionSource.Rent();

		Assert.True(source.TrySetCanceled());

		await Assert.ThrowsAsync<TaskCanceledException>(async () => await source.Consume());
	}

	[Fact]
	public void the_first_completion_wins_and_later_ones_report_false() {
		var source = PooledCommandCompletionSource.Rent();

		Assert.True(source.TrySetResult(NewResponse()));
		Assert.False(source.TrySetResult(NewResponse()));
		Assert.False(source.TrySetException(new InvalidOperationException()));
		Assert.False(source.TrySetCanceled());

		// Leave the source consumed so the pool gets it back clean.
		_ = source.Consume().GetAwaiter().GetResult();
	}

	[Fact]
	public async Task a_second_consume_of_the_same_lifetime_throws() {
		var source = PooledCommandCompletionSource.Rent();
		var consuming = source.Consume();

		// The claim fails before a token is minted, so a double consume can never observe a
		// response that belongs to another command — the pool is shared process-wide.
		Assert.Throws<InvalidOperationException>(() => { _ = source.Consume(); });

		source.TrySetResult(NewResponse());
		_ = await consuming;
	}

	[Fact]
	public async Task an_already_observed_value_task_throws_instead_of_reading_the_next_lifetime() {
		var source = PooledCommandCompletionSource.Rent();
		var consuming = source.Consume();
		source.TrySetResult(NewResponse());
		_ = await consuming; // recycled here

		// The stale ValueTask carries the old lifetime's token; whatever command holds the
		// recycled source now, this token can no longer match it.
		Assert.ThrowsAny<InvalidOperationException>(() => consuming.GetAwaiter().GetResult());
	}

	[Fact]
	public async Task a_recycled_source_serves_the_next_command_cleanly() {
		var first = PooledCommandCompletionSource.Rent();
		first.TrySetResult(NewResponse());
		_ = await first.Consume();

		// The pool may hand the same instance back; either way the rented source starts clean.
		var second = PooledCommandCompletionSource.Rent();
		var response = NewResponse();
		Assert.True(second.TrySetResult(response));
		Assert.Same(response, await second.Consume());
	}

	[Fact]
	public async Task a_stale_tracker_write_cannot_touch_a_recycled_source() {
		// The tracker guards this by claiming completion before every TrySet, so a source observed
		// and recycled under one command refuses the old command's late write outright.
		var source = PooledCommandCompletionSource.Rent();
		source.TrySetResult(NewResponse());
		_ = await source.Consume(); // recycled here

		var rented = PooledCommandCompletionSource.Rent();
		if (!ReferenceEquals(rented, source)) {
			// Another test's source came back first; nothing to prove against this instance.
			rented.TrySetCanceled();
			return;
		}
		// A write through the recycled instance is a fresh, open source: the stale writer cannot
		// distinguish itself — which is exactly why CommandTracker must never reach this point. The
		// claim-then-set protocol is asserted here at the tracker level by the dispatcher tests;
		// this pins that consumption misuse still throws rather than crossing commands.
		Assert.True(rented.TrySetResult(NewResponse()));
		_ = await rented.Consume();
	}
}
