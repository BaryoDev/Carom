// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Threading.Tasks;
using Carom.DependencyInjection;
using Carom.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Carom.DependencyInjection.Tests
{
    /// <summary>
    /// Arguments the builder and the pipeline used to accept and then fail on at the first
    /// call: a null fallback delegate, a Cushion, Compartment or Throttle that was never built
    /// (the default value of the struct), and a null action on the overloads without a token.
    /// Each is now rejected where it is passed in, with the argument named.
    /// </summary>
    public class PipelineValidationTests
    {
        [Fact]
        public void AddFallback_rejects_a_null_delegate()
        {
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentNullException>(
                () => builder.AddFallback<string>((Func<Exception, string>)null!));

            Assert.Equal("fallback", ex.ParamName);
        }

        // A null value is a fallback like any other. Only the delegate has to be there.
        [Fact]
        public void AddFallback_takes_a_null_fallback_value()
        {
            var pipeline = new ResiliencePipelineBuilder("t").AddFallback<string?>((string?)null).Build();

            Assert.Null(pipeline.Execute<string?>(() => throw new IOException("io")));
        }

        [Fact]
        public void AddCircuitBreaker_rejects_a_Cushion_that_was_never_built()
        {
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentException>(() => builder.AddCircuitBreaker("key", default(Cushion)));

            Assert.Equal("config", ex.ParamName);
        }

        [Fact]
        public void AddBulkhead_rejects_a_Compartment_that_was_never_built()
        {
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentException>(() => builder.AddBulkhead("key", default(Compartment)));

            Assert.Equal("config", ex.ParamName);
        }

        [Fact]
        public void AddRateLimit_rejects_a_Throttle_that_was_never_built()
        {
            var builder = new ResiliencePipelineBuilder("t");

            var ex = Assert.Throws<ArgumentException>(() => builder.AddRateLimit("key", default(Throttle)));

            Assert.Equal("config", ex.ParamName);
        }

        [Fact]
        public void A_config_that_was_never_built_fails_the_registration_not_the_first_call()
        {
            var services = new ServiceCollection();

            Assert.Throws<ArgumentException>(
                () => services.AddCaromResilience("t", b => b.AddCircuitBreaker("key", default(Cushion))));
        }

        // A built config is still taken, with whatever key the first argument carries.
        [Fact]
        public void The_config_overloads_take_a_built_config()
        {
            var key = "valid-" + Guid.NewGuid();
            var pipeline = new ResiliencePipelineBuilder("t")
                .AddCircuitBreaker(key, Cushion.ForService(key).OpenAfter(2, 4).HalfOpenAfter(TimeSpan.FromSeconds(30)))
                .AddBulkhead(key, Compartment.ForResource(key).WithMaxConcurrency(1).Build())
                .AddRateLimit(key, Throttle.ForService(key).WithRate(10, TimeSpan.FromSeconds(1)).Build())
                .Build();

            Assert.Equal(7, pipeline.Execute(() => 7));
        }

        // The overloads that take a token already threw ArgumentNullException. The two without
        // one threw NullReferenceException from inside the pipeline, where a retry retried it.
        [Fact]
        public async Task ExecuteAsync_without_a_token_rejects_a_null_action()
        {
            var pipeline = new ResiliencePipelineBuilder("t")
                .AddRetry(Bounce.Times(1).WithDelay(TimeSpan.FromMilliseconds(1)))
                .Build();

            var ex = await Assert.ThrowsAsync<ArgumentNullException>(
                () => pipeline.ExecuteAsync((Func<Task<int>>)null!));
            Assert.Equal("action", ex.ParamName);
        }

        [Fact]
        public async Task ExecuteAsync_void_without_a_token_rejects_a_null_action()
        {
            var pipeline = new ResiliencePipelineBuilder("t")
                .AddRetry(Bounce.Times(1).WithDelay(TimeSpan.FromMilliseconds(1)))
                .Build();

            var ex = await Assert.ThrowsAsync<ArgumentNullException>(
                () => pipeline.ExecuteAsync((Func<Task>)null!));
            Assert.Equal("action", ex.ParamName);
        }

        [Fact]
        public void ExecuteAsync_void_with_a_token_rejects_a_null_action_at_the_call()
        {
            var pipeline = new ResiliencePipelineBuilder("t")
                .AddRetry(Bounce.Times(1).WithDelay(TimeSpan.FromMilliseconds(1)))
                .Build();

            var ex = Assert.Throws<ArgumentNullException>(
                () => { _ = pipeline.ExecuteAsync((Func<CancellationToken, Task>)null!); });
            Assert.Equal("action", ex.ParamName);
        }
    }
}
