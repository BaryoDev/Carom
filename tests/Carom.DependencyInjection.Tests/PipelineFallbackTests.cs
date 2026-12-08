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
    /// What a fallback registered for one result type does for each shape of action.
    /// It applies when the action's result type is exactly the fallback's. For an action with
    /// no result, or with another result type, it has no value it could hand back, so the
    /// failure reaches the caller.
    /// </summary>
    public class PipelineFallbackTests
    {
        private int _used;

        private ResiliencePipeline IntFallback() =>
            new ResiliencePipelineBuilder("fallback")
                .AddFallback<int>(_ =>
                {
                    Interlocked.Increment(ref _used);
                    return -1;
                })
                .Build();

        private static InvalidOperationException Boom() => new InvalidOperationException("action failed");

        // No result: the failure reaches the caller.

        [Fact]
        public void A_typed_fallback_lets_a_failing_void_action_throw()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => IntFallback().Execute(() => { throw Boom(); }));

            Assert.Equal("action failed", ex.Message);
            Assert.Equal(0, _used);
        }

        [Fact]
        public async Task A_typed_fallback_lets_a_failing_async_void_action_throw()
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => IntFallback().ExecuteAsync(async token =>
            {
                await Task.Yield();
                throw Boom();
            }));

            Assert.Equal("action failed", ex.Message);
            Assert.Equal(0, _used);
        }

        [Fact]
        public async Task A_typed_fallback_lets_a_failing_async_void_action_without_a_token_throw()
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => IntFallback().ExecuteAsync(async () =>
            {
                await Task.Yield();
                throw Boom();
            }));

            Assert.Equal("action failed", ex.Message);
            Assert.Equal(0, _used);
        }

        [Fact]
        public void A_retry_before_a_typed_fallback_still_sees_a_void_action_fail()
        {
            var pipeline = new ResiliencePipelineBuilder("retry-fallback")
                .AddRetry(Bounce.Times(2).WithDelay(TimeSpan.FromMilliseconds(1)))
                .AddFallback<int>(-1)
                .Build();
            var tries = 0;

            Assert.Throws<InvalidOperationException>(() => pipeline.Execute(() =>
            {
                tries++;
                throw Boom();
            }));

            Assert.Equal(3, tries);
        }

        // The fallback's own result type: the fallback value comes back.

        [Fact]
        public void A_typed_fallback_answers_for_an_action_of_its_own_type()
        {
            Assert.Equal(-1, IntFallback().Execute<int>(() => throw Boom()));
            Assert.Equal(1, _used);
        }

        [Fact]
        public async Task A_typed_fallback_answers_for_an_async_action_of_its_own_type()
        {
            Assert.Equal(-1, await IntFallback().ExecuteAsync<int>(async token =>
            {
                await Task.Yield();
                throw Boom();
            }));
            Assert.Equal(-1, await IntFallback().ExecuteAsync<int>(async () =>
            {
                await Task.Yield();
                throw Boom();
            }));
            Assert.Equal(2, _used);
        }

        [Fact]
        public async Task A_typed_fallback_stays_out_of_the_way_when_the_action_succeeds()
        {
            var pipeline = IntFallback();

            Assert.Equal(5, pipeline.Execute(() => 5));
            Assert.Equal(6, await pipeline.ExecuteAsync(_ => Task.FromResult(6)));
            pipeline.Execute(() => { });
            await pipeline.ExecuteAsync(() => Task.CompletedTask);

            Assert.Equal(0, _used);
        }

        // Another result type: the failure reaches the caller.

        [Fact]
        public void A_typed_fallback_lets_an_action_of_another_type_throw()
        {
            var pipeline = IntFallback();

            Assert.Throws<InvalidOperationException>(() => pipeline.Execute<string>(() => throw Boom()));
            Assert.Throws<InvalidOperationException>(() => pipeline.Execute<long>(() => throw Boom()));
            Assert.Throws<InvalidOperationException>(() => pipeline.Execute<int?>(() => throw Boom()));
            Assert.Throws<InvalidOperationException>(() => pipeline.Execute<object>(() => throw Boom()));
            Assert.Equal(0, _used);
        }

        [Fact]
        public async Task A_typed_fallback_lets_an_async_action_of_another_type_throw()
        {
            var pipeline = IntFallback();

            await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync<string>(async token =>
            {
                await Task.Yield();
                throw Boom();
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync<long>(async () =>
            {
                await Task.Yield();
                throw Boom();
            }));
            Assert.Equal(0, _used);
        }

        [Fact]
        public void A_fallback_for_a_derived_type_does_not_answer_for_its_base_type()
        {
            var pipeline = new ResiliencePipelineBuilder("fallback").AddFallback<string>("fallback").Build();

            Assert.Throws<InvalidOperationException>(() => pipeline.Execute<object>(() => throw Boom()));
        }

        // A task handed to the synchronous Execute is a plain result to the pipeline. There is
        // no ValueTask overload of ExecuteAsync, so a ValueTask can only arrive this way too.

        [Fact]
        public async Task A_typed_fallback_does_not_touch_a_failed_task_returned_through_Execute()
        {
            var pipeline = IntFallback();

            var task = pipeline.Execute(() => Task.FromException<int>(Boom()));
            var valueTask = pipeline.Execute(() => new ValueTask<int>(Task.FromException<int>(Boom())));

            await Assert.ThrowsAsync<InvalidOperationException>(() => task);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await valueTask);
            Assert.Equal(0, _used);
        }
    }
}
