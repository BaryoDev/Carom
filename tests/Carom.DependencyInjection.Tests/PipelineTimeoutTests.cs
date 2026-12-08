// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Carom.DependencyInjection;
using Carom.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Carom.DependencyInjection.Tests
{
    /// <summary>
    /// Runs after the classes that run in parallel, never beside them. A .NET timer needs a
    /// free thread pool thread to fire, and ResiliencePipelineTests has a test that blocks
    /// four pool threads per processor for as long as the pool takes to grow that far.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class PipelineTimerCollection
    {
        public const string Name = "Pipeline timers";
    }

    /// <summary>
    /// The timeout strategy against an action that takes no token or ignores the one it gets,
    /// and the values AddTimeout accepts.
    ///
    /// The deadline is a real timer inside the strategy (CancellationTokenSource.CancelAfter).
    /// The injectable clock only feeds the overrun check, it does not fire the deadline, so
    /// the tests that wait for a timeout wait on that timer, 50 ms each. None asserts how long
    /// the call took. Each asserts that the call ended although its action never does. The
    /// guard is there so a broken deadline fails the test instead of hanging the run, and it
    /// fires from a thread of its own, so it does not need the thread pool either.
    ///
    /// The caller cancellation tests use no timer. The end of a cancelled call reaches the
    /// caller on a pool thread, as on any await, so they wait for it behind the same guard.
    ///
    /// No action here holds a thread. A parked action only awaits, and every one is released
    /// when its test ends.
    /// </summary>
    [Collection(PipelineTimerCollection.Name)]
    public class PipelineTimeoutTests : IDisposable
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // How long a caller's continuation waits for its action to unwind before giving up.
        private static readonly TimeSpan Unwind = TimeSpan.FromSeconds(5);

        private readonly ConcurrentBag<TaskCompletionSource<int>> _parked = new ConcurrentBag<TaskCompletionSource<int>>();

        // The work of an action that never ends on its own.
        private Task<int> Parked()
        {
            var parked = new TaskCompletionSource<int>();
            _parked.Add(parked);
            return parked.Task;
        }

        private void ReleaseParked()
        {
            foreach (var parked in _parked) parked.TrySetResult(0);
        }

        public void Dispose() => ReleaseParked();

        private static ResiliencePipeline TimeoutPipeline() =>
            new ResiliencePipelineBuilder("timeout").AddTimeout(Deadline).Build();

        // The 30 s timeout never fires in a test. Only the caller's token can end the call.
        private static ResiliencePipeline LongTimeoutPipeline() =>
            new ResiliencePipelineBuilder("timeout-caller").AddTimeout(TimeSpan.FromSeconds(30)).Build();

        // Fails if the call is still running when the guard fires.
        private static async Task AssertEnds(Task call)
        {
            using (var guard = new Watchdog(Guard))
            {
                Assert.Same(call, await Task.WhenAny(call, guard.Fired));
            }
        }

        private static async Task<TimeoutException> AssertTimesOut(Task call)
        {
            await AssertEnds(call);
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => call);
            Assert.Equal("Operation timed out after 50ms", ex.Message);
            return ex;
        }

        private static async Task<TaskCanceledException> AssertCancelled(Task call)
        {
            await AssertEnds(call);
            return await Assert.ThrowsAsync<TaskCanceledException>(() => call);
        }

        // Cancels from a thread of its own and returns when Cancel has. The test thread carries
        // the runner's SynchronizationContext, which changes where an await may resume. A plain
        // thread is what a timer or an aborted request gives a caller.
        private static void CancelFromAPlainThread(CancellationTokenSource cts)
        {
            var canceller = new Thread(() => cts.Cancel());
            canceller.Start();
            canceller.Join();
        }

        // A caller's catch block that waits for its action to unwind, as a continuation that
        // runs where the call ends. Were the caller resumed inside Cancel() or inside the
        // deadline timer, ahead of the action's own callbacks on the token, the action could
        // not hear of the cancellation until this returned, and the wait would run out.
        private static Task<bool> WaitForTheActionWhereTheCallEnds(Task call, ManualResetEventSlim unwound) =>
            call.ContinueWith(
                _ => unwound.Wait(Unwind),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        // An action that honours its token and says when it has unwound.
        private static Func<CancellationToken, Task<int>> HonoursItsToken(ManualResetEventSlim unwound) =>
            async token =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                finally
                {
                    unwound.Set();
                }
                return 1;
            };

        // Completes Fired after the given time unless disposed first. A thread, not Task.Delay:
        // a timer could not fire with the pool blocked, and the test would hang instead of fail.
        private sealed class Watchdog : IDisposable
        {
            private readonly ManualResetEventSlim _stop = new ManualResetEventSlim(false);
            private readonly TaskCompletionSource<bool> _fired = new TaskCompletionSource<bool>();

            public Watchdog(TimeSpan after)
            {
                new Thread(() =>
                {
                    if (!_stop.Wait(after)) _fired.TrySetResult(true);
                })
                { IsBackground = true }.Start();
            }

            public Task Fired => _fired.Task;

            public void Dispose() => _stop.Set();
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_action_takes_no_token()
        {
            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(() => Parked()));
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_void_action_takes_no_token()
        {
            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(() => (Task)Parked()));
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_action_ignores_its_token()
        {
            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(_ => Parked()));
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_void_action_ignores_its_token()
        {
            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(_ => (Task)Parked()));
        }

        [Fact]
        public async Task An_abandoned_action_keeps_running_to_its_end()
        {
            var finished = new TaskCompletionSource<bool>();

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(async () =>
            {
                await Parked();
                finished.TrySetResult(true);
                return 1;
            }));

            // The caller has its TimeoutException. The action was not stopped, only left behind.
            Assert.False(finished.Task.IsCompleted);

            // Releasing it lets it run on to its own end.
            ReleaseParked();
            using (var guard = new Watchdog(Guard))
            {
                Assert.Same(finished.Task, await Task.WhenAny(finished.Task, guard.Fired));
            }
        }

        private sealed class AbandonedActionFault : Exception { }

        [Fact]
        public async Task An_abandoned_action_that_fails_later_is_observed()
        {
            int unobserved = 0;
            EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
            {
                if (e.Exception.InnerExceptions.Any(x => x is AbandonedActionFault)) Interlocked.Increment(ref unobserved);
            };
            TaskScheduler.UnobservedTaskException += handler;
            try
            {
                await TimeOutThenFailTheAction();

                for (int i = 0; i < 5; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    // Lets the finalizer thread raise the event, if there is one to raise.
                    await Task.Delay(20);
                }

                Assert.Equal(0, unobserved);
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= handler;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async Task TimeOutThenFailTheAction()
        {
            // Not parked through the test class: nothing may keep this task alive, or the
            // collector never gets to report it.
            var abandoned = new TaskCompletionSource<int>();

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(() => abandoned.Task));

            // Nobody awaits the action any more. It fails now.
            abandoned.SetException(new AbandonedActionFault());
        }

        [Fact]
        public async Task A_retry_around_the_timeout_starts_the_next_try_after_an_abandoned_one()
        {
            var pipeline = new ResiliencePipelineBuilder("retry-timeout")
                .AddRetry(Bounce.Times(1).WithDelay(TimeSpan.FromMilliseconds(1)))
                .AddTimeout(Deadline)
                .Build();
            var tries = 0;

            await AssertTimesOut(pipeline.ExecuteAsync(() =>
            {
                Interlocked.Increment(ref tries);
                return Parked();
            }));

            Assert.Equal(2, Volatile.Read(ref tries));
        }

        [Fact]
        public async Task A_bulkhead_after_the_timeout_keeps_its_slot_while_an_abandoned_action_runs()
        {
            var pipeline = new ResiliencePipelineBuilder("timeout-bulkhead")
                .AddTimeout(Deadline)
                .AddBulkhead("timeout-bulkhead-" + Guid.NewGuid(), maxConcurrency: 1)
                .Build();
            var started = 0;
            Func<Task<int>> action = () =>
            {
                Interlocked.Increment(ref started);
                return Parked();
            };

            await AssertTimesOut(pipeline.ExecuteAsync(action));

            // The first action was abandoned and is still running, so its slot is still taken.
            await Assert.ThrowsAsync<CompartmentFullException>(() => pipeline.ExecuteAsync(action));
            Assert.Equal(1, Volatile.Read(ref started));
        }

        [Fact]
        public async Task A_bulkhead_before_the_timeout_frees_its_slot_at_the_timeout()
        {
            var pipeline = new ResiliencePipelineBuilder("bulkhead-timeout")
                .AddBulkhead("bulkhead-timeout-" + Guid.NewGuid(), maxConcurrency: 1)
                .AddTimeout(Deadline)
                .Build();
            var started = 0;
            Func<Task<int>> action = () =>
            {
                Interlocked.Increment(ref started);
                return Parked();
            };

            await AssertTimesOut(pipeline.ExecuteAsync(action));

            // The first action is still running, and the second is started beside it.
            await AssertTimesOut(pipeline.ExecuteAsync(action));
            Assert.Equal(2, Volatile.Read(ref started));
        }

        [Fact]
        public async Task Caller_cancellation_ends_a_call_whose_action_takes_no_token()
        {
            using var cts = new CancellationTokenSource();
            var call = LongTimeoutPipeline().ExecuteAsync(() => Parked(), cts.Token);
            Assert.False(call.IsCompleted);

            CancelFromAPlainThread(cts);

            var ex = await AssertCancelled(call);
            Assert.Equal(cts.Token, ex.CancellationToken);
        }

        [Fact]
        public async Task Caller_cancellation_of_an_action_that_honours_its_token_throws_TaskCanceledException()
        {
            // The action's own TaskCanceledException and the strategy's race to the caller.
            // Either way the caller gets the one type.
            using var cts = new CancellationTokenSource();
            var call = LongTimeoutPipeline().ExecuteAsync(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }, cts.Token);

            CancelFromAPlainThread(cts);

            await AssertCancelled(call);
        }

        [Fact]
        public async Task The_timeout_cancels_the_action_without_waiting_for_the_caller()
        {
            var unwound = new ManualResetEventSlim();

            var call = TimeoutPipeline().ExecuteAsync(HonoursItsToken(unwound));

            Assert.True(await WaitForTheActionWhereTheCallEnds(call, unwound));
            await AssertTimesOut(call);
        }

        [Fact]
        public async Task Caller_cancellation_cancels_the_action_without_waiting_for_the_caller()
        {
            var unwound = new ManualResetEventSlim();
            using var cts = new CancellationTokenSource();

            var call = LongTimeoutPipeline().ExecuteAsync(HonoursItsToken(unwound), cts.Token);
            var caller = WaitForTheActionWhereTheCallEnds(call, unwound);
            CancelFromAPlainThread(cts);

            Assert.True(await caller);
            await AssertCancelled(call);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_token_cancelled_before_the_call_never_starts_the_action(bool actionEndsAtOnce)
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var started = 0;

            var call = LongTimeoutPipeline().ExecuteAsync(() =>
            {
                Interlocked.Increment(ref started);
                return actionEndsAtOnce ? Task.FromResult(1) : Parked();
            }, cts.Token);

            var ex = await AssertCancelled(call);
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.Equal(0, Volatile.Read(ref started));
        }

        [Fact]
        public async Task A_token_cancelled_while_the_action_starts_ends_the_call()
        {
            // The cancel lands after the strategy has linked its token source to the caller's
            // token and before it starts to wait for the action.
            using var cts = new CancellationTokenSource();

            var call = LongTimeoutPipeline().ExecuteAsync(() =>
            {
                cts.Cancel();
                return Parked();
            }, cts.Token);

            var ex = await AssertCancelled(call);
            Assert.Equal(cts.Token, ex.CancellationToken);
        }

        [Theory]
        [InlineData(0L)]                             // TimeSpan.Zero
        [InlineData(-TimeSpan.TicksPerMillisecond)]  // Timeout.InfiniteTimeSpan
        [InlineData(-5 * TimeSpan.TicksPerSecond)]
        [InlineData(long.MinValue)]                  // TimeSpan.MinValue
        public void AddTimeout_rejects_a_timeout_that_is_not_positive(long ticks)
        {
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTimeout(TimeSpan.FromTicks(ticks)));

            Assert.Equal("timeout", ex.ParamName);
            Assert.StartsWith("Timeout must be positive", ex.Message);
        }

        [Fact]
        public void AddTimeout_rejects_what_Bounce_WithTimeout_rejects_with_the_same_exception()
        {
            var core = Assert.Throws<ArgumentOutOfRangeException>(
                () => Bounce.Times(1).WithTimeout(Timeout.InfiniteTimeSpan));

            var pipeline = Assert.Throws<ArgumentOutOfRangeException>(
                () => new ResiliencePipelineBuilder("t").AddTimeout(Timeout.InfiniteTimeSpan));

            Assert.Equal(core.ParamName, pipeline.ParamName);
            Assert.Equal(core.Message, pipeline.Message);
        }

        [Theory]
        [InlineData(1L)]
        [InlineData(TimeSpan.TicksPerMillisecond / 2)]
        [InlineData(TimeSpan.TicksPerMillisecond - 1)]
        public void AddTimeout_rejects_a_timeout_shorter_than_one_millisecond(long ticks)
        {
            // The runtime drops the part of a timeout under a millisecond, so these would be
            // a timeout of zero.
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTimeout(TimeSpan.FromTicks(ticks)));

            Assert.Equal("timeout", ex.ParamName);
            Assert.StartsWith("Timeout must be at least 1 millisecond", ex.Message);
        }

        [Fact]
        public void AddTimeout_takes_one_millisecond()
        {
            new ResiliencePipelineBuilder("t").AddTimeout(TimeSpan.FromMilliseconds(1)).Build();
        }

        [Theory]
        [InlineData(0L)]
        [InlineData(1L)]
        [InlineData(TimeSpan.TicksPerMillisecond - 1)]
        public void AddTimeout_takes_int_MaxValue_whole_milliseconds(long ticksOver)
        {
            // Task.Wait, which the synchronous path uses, takes no more than this. It counts
            // whole milliseconds, so a fraction over the limit still fits.
            var longest = TimeSpan.FromMilliseconds(int.MaxValue) + TimeSpan.FromTicks(ticksOver);

            var pipeline = new ResiliencePipelineBuilder("t").AddTimeout(longest).Build();

            Assert.Equal(1, pipeline.Execute(() => 1));
        }

        [Theory]
        [InlineData((int.MaxValue + 1L) * TimeSpan.TicksPerMillisecond)]
        [InlineData(30 * TimeSpan.TicksPerDay)]
        [InlineData(long.MaxValue)]                  // TimeSpan.MaxValue
        public void AddTimeout_rejects_more_than_int_MaxValue_milliseconds(long ticks)
        {
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddTimeout(TimeSpan.FromTicks(ticks)));

            Assert.Equal("timeout", ex.ParamName);
            Assert.StartsWith("Timeout cannot exceed int.MaxValue milliseconds", ex.Message);
        }

        [Fact]
        public void A_bad_timeout_fails_the_registration_not_the_first_call()
        {
            var services = new ServiceCollection();

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                services.AddCaromResilience("api", b => b.AddTimeout(Timeout.InfiniteTimeSpan)));

            Assert.Empty(services);
        }
    }
}
