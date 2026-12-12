// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Threading;
using System.Threading.Tasks;
using Carom.DependencyInjection;
using Xunit;

namespace Carom.DependencyInjection.Tests
{
    /// <summary>
    /// What a fallback does with an OperationCanceledException. The synchronous path gave the
    /// fallback for it and the asynchronous path rethrew every one, so an async fallback did
    /// not cover a Bounce timeout (TimeoutRejectedException derives from it) or an HttpClient
    /// timeout. The asynchronous path now rethrows a cancellation only when the caller's own
    /// token is cancelled, which is what PocketAsync does. One test waits on a real 50 ms
    /// timer, so the class sits with the other timer tests.
    /// </summary>
    [Collection(PipelineTimerCollection.Name)]
    public class PipelineFallbackCancellationTests
    {
        private int _used;

        private ResiliencePipelineBuilder IntFallback() =>
            new ResiliencePipelineBuilder("fallback")
                .AddFallback<int>(_ =>
                {
                    Interlocked.Increment(ref _used);
                    return -1;
                });

        // Passes before and after: the synchronous path is the one the async path now matches.
        [Fact]
        public void A_fallback_answers_for_a_cancellation_thrown_by_a_synchronous_action()
        {
            var result = IntFallback().Build().Execute<int>(() => throw new OperationCanceledException());

            Assert.Equal(-1, result);
            Assert.Equal(1, _used);
        }

        [Fact]
        public async Task An_async_fallback_answers_for_a_cancellation_that_is_not_the_callers()
        {
            var result = await IntFallback().Build().ExecuteAsync<int>(async token =>
            {
                await Task.Yield();
                throw new TaskCanceledException("the action's own timeout");
            });

            Assert.Equal(-1, result);
            Assert.Equal(1, _used);
        }

        [Fact]
        public async Task An_async_fallback_answers_for_a_Bounce_timeout()
        {
            var pipeline = IntFallback()
                .AddRetry(Bounce.Times(0).WithTimeout(TimeSpan.FromMilliseconds(50)))
                .Build();
            var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            var result = await pipeline.ExecuteAsync(token => never.Task);

            Assert.Equal(-1, result);
            Assert.Equal(1, _used);
            never.SetResult(0);
        }

        // Passes before and after: the caller giving up is not a failure to paper over.
        [Fact]
        public async Task An_async_fallback_lets_the_callers_cancellation_through()
        {
            using var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            var call = IntFallback().Build().ExecuteAsync(async token =>
            {
                started.SetResult(0);
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }, cts.Token);

            await started.Task;
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.Equal(0, _used);
        }

        // Passes before and after: a fallback added after AddTimeout runs inside it, and the
        // token it is handed is the timeout's. When that is cancelled the call is over, so
        // the timeout is what the caller hears.
        [Fact]
        public async Task A_fallback_inside_a_timeout_still_reports_the_timeout()
        {
            var pipeline = new ResiliencePipelineBuilder("timeout-then-fallback")
                .AddTimeout(TimeSpan.FromMilliseconds(50))
                .AddFallback<int>(_ =>
                {
                    Interlocked.Increment(ref _used);
                    return -1;
                })
                .Build();

            await Assert.ThrowsAsync<TimeoutException>(() => pipeline.ExecuteAsync(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }));
            Assert.Equal(0, _used);
        }

        // Passes before and after: a retry with a Bounce timeout added before the fallback
        // hands the fallback the timeout's token, as AddTimeout does, so the timeout reaches
        // the caller as a TimeoutRejectedException.
        [Fact]
        public async Task A_fallback_inside_a_Bounce_timeout_still_reports_the_timeout()
        {
            var pipeline = new ResiliencePipelineBuilder("bounce-timeout-then-fallback")
                .AddRetry(Bounce.Times(0).WithTimeout(TimeSpan.FromMilliseconds(50)))
                .AddFallback<int>(_ =>
                {
                    Interlocked.Increment(ref _used);
                    return -1;
                })
                .Build();

            await Assert.ThrowsAsync<TimeoutRejectedException>(() => pipeline.ExecuteAsync(async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }));
            Assert.Equal(0, _used);
        }
    }
}
