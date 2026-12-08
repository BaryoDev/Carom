// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Carom.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Carom.DependencyInjection.Tests
{
    /// <summary>
    /// The timeout strategy against an action that takes no token or ignores the one it gets,
    /// and the values AddTimeout accepts.
    ///
    /// The deadline is a real timer inside the strategy (CancellationTokenSource.CancelAfter).
    /// The injectable clock only feeds the overrun check, it does not fire the deadline, so
    /// the tests that wait for a timeout wait on that timer, 50 ms each. None asserts how long
    /// the call took. Each asserts that the call ended although its action never does. The
    /// guard is there so a broken deadline fails the test instead of hanging the run.
    /// </summary>
    public class PipelineTimeoutTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        private static ResiliencePipeline TimeoutPipeline() =>
            new ResiliencePipelineBuilder("timeout").AddTimeout(Deadline).Build();

        private static async Task<TimeoutException> AssertTimesOut(Task call)
        {
            Assert.Same(call, await Task.WhenAny(call, Task.Delay(Guard)));
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => call);
            Assert.Equal("Operation timed out after 50ms", ex.Message);
            return ex;
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_action_takes_no_token()
        {
            var never = new TaskCompletionSource<int>();

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(() => never.Task));
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_void_action_takes_no_token()
        {
            var never = new TaskCompletionSource<int>();

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(() => (Task)never.Task));
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_action_ignores_its_token()
        {
            var never = new TaskCompletionSource<int>();

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(_ => never.Task));
        }

        [Fact]
        public async Task Timeout_ends_a_call_whose_void_action_ignores_its_token()
        {
            var never = new TaskCompletionSource<int>();

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(_ => (Task)never.Task));
        }

        [Fact]
        public async Task An_abandoned_action_keeps_running_to_its_end()
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            await AssertTimesOut(TimeoutPipeline().ExecuteAsync(async () =>
            {
                await gate.Task;
                finished.TrySetResult(true);
                return 1;
            }));

            // The caller has its TimeoutException. The action was not stopped, only left behind.
            Assert.False(finished.Task.IsCompleted);
            gate.SetResult(0);
            Assert.Same(finished.Task, await Task.WhenAny(finished.Task, Task.Delay(Guard)));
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
            var never = new TaskCompletionSource<int>();
            var tries = 0;

            await AssertTimesOut(pipeline.ExecuteAsync(() =>
            {
                Interlocked.Increment(ref tries);
                return never.Task;
            }));

            Assert.Equal(2, Volatile.Read(ref tries));
        }

        [Fact]
        public async Task Caller_cancellation_ends_a_call_whose_action_takes_no_token()
        {
            // No timer here: the 30 s timeout never fires, the caller's token ends the call.
            var pipeline = new ResiliencePipelineBuilder("timeout-caller")
                .AddTimeout(TimeSpan.FromSeconds(30))
                .Build();
            var never = new TaskCompletionSource<int>();
            using var cts = new CancellationTokenSource();

            var call = pipeline.ExecuteAsync(() => never.Task, cts.Token);
            cts.Cancel();

            Assert.Same(call, await Task.WhenAny(call, Task.Delay(Guard)));
            var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => call);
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

        [Fact]
        public void AddTimeout_takes_at_most_int_MaxValue_milliseconds()
        {
            // Task.Wait, which the synchronous path uses, takes no more than this.
            var longest = TimeSpan.FromMilliseconds(int.MaxValue);

            var pipeline = new ResiliencePipelineBuilder("t").AddTimeout(longest).Build();
            Assert.Equal(1, pipeline.Execute(() => 1));

            foreach (var tooLong in new[] { longest + TimeSpan.FromMilliseconds(1), TimeSpan.FromDays(30), TimeSpan.MaxValue })
            {
                var ex = Assert.Throws<ArgumentOutOfRangeException>(
                    () => new ResiliencePipelineBuilder("t").AddTimeout(tooLong));
                Assert.Equal("timeout", ex.ParamName);
            }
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
