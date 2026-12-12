// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Threading;
using System.Threading.Tasks;
using Carom.Extensions;
using Xunit;

namespace Carom.Extensions.Tests
{
    /// <summary>
    /// A caller that cancels while queued for a slot used to get CompartmentFullException,
    /// because TryEnterAsync turned the cancellation into "not entered". The compartment was
    /// not full; the caller gave up. Measured before the fix: CompartmentFullException and
    /// one OnBulkheadRejected signal for a cancelled wait.
    /// </summary>
    public class CompartmentCancellationTests
    {
        [Fact]
        public async Task Cancelling_while_queued_throws_cancellation_not_full()
        {
            var c = Compartment.ForResource("cancel-" + Guid.NewGuid())
                .WithMaxConcurrency(1)
                .WithQueueDepth(1)
                .Build();

            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = c.ExecuteAsync(() => release.Task);

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => c.ExecuteAsync(() => Task.FromResult(1), cts.Token));
            Assert.Equal(cts.Token, ex.CancellationToken);

            release.SetResult(1);
            await holder;
        }

        [Fact]
        public async Task Cancelled_waiter_gives_its_queue_place_back()
        {
            var c = Compartment.ForResource("cancel-queue-" + Guid.NewGuid())
                .WithMaxConcurrency(1)
                .WithQueueDepth(1)
                .Build();

            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = c.ExecuteAsync(() => release.Task);

            using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => c.ExecuteAsync(() => Task.FromResult(1), cts.Token));
            }

            // The only queue place is free again, so this caller waits instead of being shed.
            var queued = c.ExecuteAsync(() => Task.FromResult(2));
            Assert.False(queued.IsCompleted);

            release.SetResult(1);
            await holder;
            Assert.Equal(2, await queued);
        }

        [Fact]
        public async Task Already_cancelled_token_throws_cancellation_on_a_free_compartment()
        {
            var c = Compartment.ForResource("cancel-free-" + Guid.NewGuid())
                .WithMaxConcurrency(1)
                .Build();

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => c.ExecuteAsync(() => Task.FromResult(1), cts.Token));
        }

        // A Bounce timeout used to stop at the retry loop: the queue wait only saw the
        // caller's token, so a call that had been told it timed out kept its queue place,
        // took the slot later and ran its action. The timeout here is a real timer, because
        // Bounce has no clock to inject. Nothing below depends on how long it takes.
        [Fact]
        public async Task A_queued_call_that_times_out_never_runs_its_action()
        {
            var c = Compartment.ForResource("timeout-" + Guid.NewGuid())
                .WithMaxConcurrency(1)
                .WithQueueDepth(2)
                .Build();

            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = c.ExecuteAsync(() => release.Task);

            var ran = 0;
            await Assert.ThrowsAsync<TimeoutRejectedException>(() => CaromCompartmentExtensions.ShotAsync(
                () => { Interlocked.Increment(ref ran); return Task.FromResult(1); },
                c, Bounce.Times(0).WithTimeout(TimeSpan.FromMilliseconds(50))));

            release.SetResult(0);
            await holder;

            // This call goes through the compartment behind whatever the timed-out call left
            // in it, so once it is back that call has either run its action or given up.
            Assert.Equal(2, await c.ExecuteAsync(() => Task.FromResult(2)));
            Assert.Equal(0, ran);
        }

        [Fact]
        public async Task A_queued_call_that_times_out_gives_its_queue_place_back()
        {
            var c = Compartment.ForResource("timeout-queue-" + Guid.NewGuid())
                .WithMaxConcurrency(1)
                .WithQueueDepth(1)
                .Build();
            var state = CompartmentStore.GetOrCreate(c.ResourceKey, c);

            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holder = c.ExecuteAsync(() => release.Task);

            await Assert.ThrowsAsync<TimeoutRejectedException>(() => CaromCompartmentExtensions.ShotAsync(
                () => Task.FromResult(1),
                c, Bounce.Times(0).WithTimeout(TimeSpan.FromMilliseconds(50))));

            // The caller hears of the timeout before the queue wait has unwound.
            Assert.True(
                SpinWait.SpinUntil(() => state.QueuedCount == 0, TimeSpan.FromSeconds(5)),
                "the timed-out call kept its queue place");

            // The only queue place is free again, so this caller waits instead of being shed.
            var queued = c.ExecuteAsync(() => Task.FromResult(2));
            Assert.False(queued.IsCompleted);

            release.SetResult(0);
            await holder;
            Assert.Equal(2, await queued);
        }

        // SemaphoreSlim can hand a slot to a waiter whose token is already cancelled, when the
        // release gets in before the wait has heard of the cancellation. The test forces that
        // order: its callback is registered last, so it runs first on Cancel.
        [Fact]
        public async Task A_slot_handed_over_after_the_token_was_cancelled_does_not_start_the_action()
        {
            var c = Compartment.ForResource("cancel-handover-" + Guid.NewGuid())
                .WithMaxConcurrency(1)
                .WithQueueDepth(1)
                .Build();
            var state = CompartmentStore.GetOrCreate(c.ResourceKey, c);
            Assert.True(state.TryEnter());

            using var cts = new CancellationTokenSource();
            var ran = 0;
            var queued = c.ExecuteAsync(
                () => { Interlocked.Increment(ref ran); return Task.FromResult(1); },
                cts.Token);
            Assert.Equal(1, state.QueuedCount);

            using var freeTheSlot = cts.Token.Register(() => state.Release());
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            Assert.Equal(0, ran);
            Assert.Equal(0, state.ActiveCount);
        }
    }
}
