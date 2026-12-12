// Copyright (c) BaryoDev. All rights reserved.
// Licensed under the MPL-2.0 license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using Carom.Extensions;

namespace Carom.DependencyInjection
{
    /// <summary>
    /// Fluent builder for creating resilience pipelines.
    /// Strategies are executed in the order they are added.
    /// </summary>
    public class ResiliencePipelineBuilder
    {
        private readonly string _name;
        private readonly List<IResilienceStrategy> _strategies = new List<IResilienceStrategy>();

        /// <summary>
        /// Creates a new builder for the specified pipeline name.
        /// </summary>
        /// <param name="name">The pipeline name (used for logging and identification).</param>
        public ResiliencePipelineBuilder(string name)
        {
            _name = name ?? throw new ArgumentNullException(nameof(name));
        }

        /// <summary>
        /// Adds retry strategy with the specified number of retries.
        /// </summary>
        /// <param name="retries">Number of retry attempts (default: 3).</param>
        /// <returns>This builder for chaining.</returns>
        public ResiliencePipelineBuilder AddRetry(int retries = 3)
        {
            return AddRetry(Bounce.Times(retries));
        }

        /// <summary>
        /// Adds retry strategy with custom Bounce configuration.
        /// A Bounce with a timeout (<see cref="Bounce.WithTimeout"/>) works for ExecuteAsync only.
        /// The synchronous Execute throws <see cref="InvalidOperationException"/> on every call,
        /// as Carom.Shot does, because a synchronous call cannot be timed out by the retry. Use
        /// <see cref="AddTimeout"/> for a pipeline that is called both ways.
        /// </summary>
        /// <param name="config">The Bounce configuration.</param>
        /// <returns>This builder for chaining.</returns>
        public ResiliencePipelineBuilder AddRetry(Bounce config)
        {
            _strategies.Add(new RetryStrategy(config));
            return this;
        }

        /// <summary>
        /// Adds circuit breaker strategy.
        /// </summary>
        /// <param name="serviceKey">Unique key for the service/resource being protected.</param>
        /// <param name="failureThreshold">Number of failures before opening the circuit.</param>
        /// <param name="samplingWindow">Size of the sampling window.</param>
        /// <returns>This builder for chaining.</returns>
        public ResiliencePipelineBuilder AddCircuitBreaker(string serviceKey, int failureThreshold, int samplingWindow)
        {
            var config = Cushion.ForService(serviceKey)
                .OpenAfter(failureThreshold, samplingWindow)
                .HalfOpenAfter(TimeSpan.FromSeconds(30));
            return AddCircuitBreaker(serviceKey, config);
        }

        /// <summary>
        /// Adds circuit breaker strategy with custom Cushion configuration.
        /// The breaker's state is kept under the service key the Cushion was built with
        /// (Cushion.ForService). The <paramref name="serviceKey"/> argument is not used: two
        /// pipelines given a Cushion for the same service share one breaker whatever this
        /// argument says.
        /// Order matters with <see cref="AddTimeout"/>. A breaker added before the timeout sees
        /// the <see cref="TimeoutException"/> of a call that hangs and counts it as a failure. A
        /// breaker added after the timeout runs inside it: at the timeout it sees the action's
        /// cancellation, or nothing if the action ignores its token, and neither counts as a
        /// failure. So a dependency that hangs does not open the circuit.
        /// </summary>
        /// <param name="serviceKey">Not used. The key comes from <paramref name="config"/>.</param>
        /// <param name="config">The Cushion configuration.</param>
        /// <returns>This builder for chaining.</returns>
        /// <exception cref="ArgumentException">The Cushion was never built (it is the default
        /// value of the struct).</exception>
        public ResiliencePipelineBuilder AddCircuitBreaker(string serviceKey, Cushion config)
        {
            if (config.ServiceKey == null) throw NeverBuilt("Cushion.ForService", nameof(config));
            _strategies.Add(new CircuitBreakerStrategy(serviceKey, config));
            return this;
        }

        /// <summary>
        /// Adds timeout strategy. A call that is not done when the timeout passes fails with
        /// <see cref="TimeoutException"/>.
        /// An async action is handed a token that is cancelled at the timeout. An action that
        /// takes no token, or ignores the one it gets, is abandoned, not stopped: the caller
        /// gets the <see cref="TimeoutException"/> on time, and the action keeps running in the
        /// background to its own end. Its side effects still happen, its result is dropped, and
        /// an exception it throws later is observed and discarded. A synchronous action cannot
        /// be cancelled and is abandoned the same way.
        /// Order matters for what is added before this timeout, because the call ends while an
        /// abandoned action is still running. A retry added before it can start the next try
        /// beside the abandoned one. A bulkhead added before it frees its slot at the timeout,
        /// so more actions than its limit can run at once. Add the timeout first and the
        /// bulkhead after it to keep the limit.
        /// A call ended by the caller's token throws an <see cref="OperationCanceledException"/>:
        /// a <see cref="System.Threading.Tasks.TaskCanceledException"/> from this timeout, unless
        /// the action or a retry added before it gets there first with its own. If the token is
        /// cancelled before the call, the action is not started.
        /// </summary>
        /// <param name="timeout">The timeout duration. At least 1 millisecond and at most
        /// int.MaxValue milliseconds, counted in whole milliseconds.</param>
        /// <returns>This builder for chaining.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is zero, negative
        /// (<see cref="System.Threading.Timeout.InfiniteTimeSpan"/> included), shorter than
        /// 1 millisecond or longer than int.MaxValue milliseconds.</exception>
        public ResiliencePipelineBuilder AddTimeout(TimeSpan timeout)
        {
            // Same rule and message as Bounce.WithTimeout.
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive");
            // The runtime counts a timeout in whole milliseconds and drops the rest, so anything
            // under 1 ms is a timeout of zero.
            var milliseconds = (long)timeout.TotalMilliseconds;
            if (milliseconds < 1)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be at least 1 millisecond");
            // Task.Wait, which the synchronous path uses, takes at most int.MaxValue milliseconds.
            if (milliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout cannot exceed int.MaxValue milliseconds");
            _strategies.Add(new TimeoutStrategy(timeout));
            return this;
        }

        /// <summary>
        /// Adds fallback strategy for the specified result type.
        /// It applies only to an action whose result type is exactly <typeparamref name="TResult"/>.
        /// A void action, or an action with another result type, has no value the fallback
        /// could stand in for, so its failure reaches the caller.
        /// The fallback answers for every exception, including an
        /// <see cref="OperationCanceledException"/> the action or an inner strategy throws for
        /// its own reasons, such as a Bounce timeout. A cancellation reaches the caller whenever
        /// the token the fallback receives is cancelled. That is the caller's own token passed to
        /// ExecuteAsync, and also the timeout of a strategy added before the fallback
        /// (<c>AddTimeout</c>, or <c>AddRetry</c> with a Bounce timeout): the call is over, so the
        /// timeout is what the caller hears.
        /// </summary>
        /// <typeparam name="TResult">The result type to provide fallback for.</typeparam>
        /// <param name="fallback">Function that provides the fallback value given the exception.</param>
        /// <returns>This builder for chaining.</returns>
        /// <exception cref="ArgumentNullException">The fallback function is null.</exception>
        public ResiliencePipelineBuilder AddFallback<TResult>(Func<Exception, TResult> fallback)
        {
            if (fallback == null) throw new ArgumentNullException(nameof(fallback));
            _strategies.Add(new FallbackStrategy<TResult>(fallback));
            return this;
        }

        /// <summary>
        /// Adds fallback strategy with a constant value.
        /// </summary>
        /// <typeparam name="TResult">The result type to provide fallback for.</typeparam>
        /// <param name="fallbackValue">The fallback value to return on failure.</param>
        /// <returns>This builder for chaining.</returns>
        public ResiliencePipelineBuilder AddFallback<TResult>(TResult fallbackValue)
        {
            return AddFallback<TResult>(_ => fallbackValue);
        }

        /// <summary>
        /// Adds bulkhead (concurrency limiting) strategy.
        /// </summary>
        /// <param name="resourceKey">Unique key for the resource being protected.</param>
        /// <param name="maxConcurrency">Maximum concurrent executions.</param>
        /// <param name="queueDepth">Maximum queue depth for waiting requests (default: 0).</param>
        /// <returns>This builder for chaining.</returns>
        public ResiliencePipelineBuilder AddBulkhead(string resourceKey, int maxConcurrency, int queueDepth = 0)
        {
            var config = Compartment.ForResource(resourceKey)
                .WithMaxConcurrency(maxConcurrency)
                .WithQueueDepth(queueDepth)
                .Build();
            return AddBulkhead(resourceKey, config);
        }

        /// <summary>
        /// Adds bulkhead strategy with custom Compartment configuration.
        /// The bulkhead's slots are kept under the resource key the Compartment was built with
        /// (Compartment.ForResource). The <paramref name="resourceKey"/> argument is not used.
        /// </summary>
        /// <param name="resourceKey">Not used. The key comes from <paramref name="config"/>.</param>
        /// <param name="config">The Compartment configuration.</param>
        /// <returns>This builder for chaining.</returns>
        /// <exception cref="ArgumentException">The Compartment was never built (it is the default
        /// value of the struct).</exception>
        public ResiliencePipelineBuilder AddBulkhead(string resourceKey, Compartment config)
        {
            if (config.ResourceKey == null) throw NeverBuilt("Compartment.ForResource", nameof(config));
            _strategies.Add(new BulkheadStrategy(resourceKey, config));
            return this;
        }

        /// <summary>
        /// Adds rate limiting strategy.
        /// </summary>
        /// <param name="serviceKey">Unique key for the service being rate limited.</param>
        /// <param name="maxRequests">Maximum requests allowed in the time window.</param>
        /// <param name="timeWindow">The time window for rate limiting.</param>
        /// <returns>This builder for chaining.</returns>
        public ResiliencePipelineBuilder AddRateLimit(string serviceKey, int maxRequests, TimeSpan timeWindow)
        {
            var config = Throttle.ForService(serviceKey)
                .WithRate(maxRequests, timeWindow)
                .Build();
            return AddRateLimit(serviceKey, config);
        }

        /// <summary>
        /// Adds rate limiting strategy with custom Throttle configuration.
        /// The token bucket is kept under the service key the Throttle was built with
        /// (Throttle.ForService). The <paramref name="serviceKey"/> argument is not used.
        /// </summary>
        /// <param name="serviceKey">Not used. The key comes from <paramref name="config"/>.</param>
        /// <param name="config">The Throttle configuration.</param>
        /// <returns>This builder for chaining.</returns>
        /// <exception cref="ArgumentException">The Throttle was never built (it is the default
        /// value of the struct).</exception>
        public ResiliencePipelineBuilder AddRateLimit(string serviceKey, Throttle config)
        {
            if (config.ServiceKey == null) throw NeverBuilt("Throttle.ForService", nameof(config));
            _strategies.Add(new RateLimitStrategy(serviceKey, config));
            return this;
        }

        // default(Cushion), default(Compartment) and default(Throttle) carry no key, and every
        // call through them fails. Say so when the pipeline is put together.
        private static ArgumentException NeverBuilt(string factory, string paramName) =>
            new ArgumentException($"The configuration was never built. Create it with {factory}(...).", paramName);

        /// <summary>
        /// Builds the resilience pipeline.
        /// </summary>
        /// <returns>The configured ResiliencePipeline.</returns>
        public ResiliencePipeline Build()
        {
            return new ResiliencePipeline(_name, _strategies.ToArray());
        }
    }
}
