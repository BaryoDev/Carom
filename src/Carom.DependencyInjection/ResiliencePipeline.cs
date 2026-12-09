// Copyright (c) BaryoDev. All rights reserved.
// Licensed under the MPL-2.0 license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Carom.Extensions;

namespace Carom.DependencyInjection
{
    /// <summary>
    /// A composable resilience pipeline that chains multiple strategies.
    /// Strategies are executed in the order they were added (outer to inner).
    /// </summary>
    public class ResiliencePipeline
    {
        private readonly string _name;
        private readonly IReadOnlyList<IResilienceStrategy> _strategies;

        internal ResiliencePipeline(string name, IReadOnlyList<IResilienceStrategy> strategies)
        {
            _name = name ?? throw new ArgumentNullException(nameof(name));
            _strategies = strategies ?? throw new ArgumentNullException(nameof(strategies));
        }

        /// <summary>
        /// Gets the name of this pipeline.
        /// </summary>
        public string Name => _name;

        /// <summary>
        /// Executes an action through the resilience pipeline.
        /// An action that returns a Task or ValueTask is still a synchronous call here: the
        /// task is its result, and the strategies see only the call that returns it. A task
        /// that fails later is not retried, timed out or given a fallback. Use ExecuteAsync
        /// for asynchronous work.
        /// </summary>
        /// <typeparam name="T">The return type.</typeparam>
        /// <param name="action">The action to execute.</param>
        /// <returns>The result of the action.</returns>
        public T Execute<T>(Func<T> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            Func<T> wrapped = action;

            // Wrap from innermost to outermost
            for (int i = _strategies.Count - 1; i >= 0; i--)
            {
                var strategy = _strategies[i];
                var current = wrapped;
                wrapped = () => strategy.Execute(current);
            }

            return wrapped();
        }

        /// <summary>
        /// Executes a void action through the resilience pipeline.
        /// A fallback added with AddFallback does not apply: the action has no result,
        /// so a failure reaches the caller.
        /// </summary>
        /// <param name="action">The action to execute.</param>
        public void Execute(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            Execute<NoResult?>(() =>
            {
                action();
                return null;
            });
        }

        /// <summary>
        /// Executes an async action through the resilience pipeline.
        /// </summary>
        /// <typeparam name="T">The return type.</typeparam>
        /// <param name="action">The async action to execute.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The result of the action.</returns>
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            Func<CancellationToken, Task<T>> wrapped = action;

            // Wrap from innermost to outermost
            for (int i = _strategies.Count - 1; i >= 0; i--)
            {
                var strategy = _strategies[i];
                var current = wrapped;
                wrapped = token => strategy.ExecuteAsync(current, token);
            }

            return wrapped(ct);
        }

        /// <summary>
        /// Executes an async action through the resilience pipeline.
        /// The action takes no token, so a timeout or cancellation abandons the running
        /// operation rather than cancelling it; the work keeps running in the background.
        /// Use the Func of CancellationToken overload to have the operation cancelled.
        /// </summary>
        /// <typeparam name="T">The return type.</typeparam>
        /// <param name="action">The async action to execute (without CancellationToken).</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>The result of the action.</returns>
        public Task<T> ExecuteAsync<T>(Func<Task<T>> action, CancellationToken ct = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            return ExecuteAsync(_ => action(), ct);
        }

        /// <summary>
        /// Executes an async void action through the resilience pipeline.
        /// A fallback added with AddFallback does not apply: the action has no result,
        /// so a failure reaches the caller.
        /// </summary>
        /// <param name="action">The async action to execute.</param>
        /// <param name="ct">Cancellation token.</param>
        public async Task ExecuteAsync(Func<CancellationToken, Task> action, CancellationToken ct = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            await ExecuteAsync<NoResult?>(async token =>
            {
                await action(token).ConfigureAwait(false);
                return null;
            }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Executes an async void action through the resilience pipeline.
        /// A fallback added with AddFallback does not apply: the action has no result,
        /// so a failure reaches the caller.
        /// The action takes no token, so a timeout or cancellation abandons the running
        /// operation rather than cancelling it; the work keeps running in the background.
        /// Use the Func of CancellationToken overload to have the operation cancelled.
        /// </summary>
        /// <param name="action">The async action to execute (without CancellationToken).</param>
        /// <param name="ct">Cancellation token.</param>
        public Task ExecuteAsync(Func<Task> action, CancellationToken ct = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            return ExecuteAsync(_ => action(), ct);
        }
    }

    /// <summary>
    /// The result type the void overloads run under. No caller can name it, so a fallback
    /// registered for a result type never matches an action that has no result. A class,
    /// always null: the runtime caches the completed task for a null reference, so the async
    /// void overloads allocate what they did when they ran under int.
    /// </summary>
    internal sealed class NoResult
    {
        private NoResult() { }
    }

    /// <summary>
    /// Interface for resilience strategies that can be chained in a pipeline.
    /// </summary>
    public interface IResilienceStrategy
    {
        /// <summary>
        /// Executes an action with this strategy applied.
        /// </summary>
        T Execute<T>(Func<T> action);

        /// <summary>
        /// Executes an async action with this strategy applied.
        /// </summary>
        Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct);
    }

    /// <summary>
    /// Retry strategy using Carom.
    /// </summary>
    internal sealed class RetryStrategy : IResilienceStrategy
    {
        private readonly Bounce _config;

        public RetryStrategy(Bounce config)
        {
            _config = config;
        }

        // An open breaker is not worth retrying with backoff. Same default as the Extensions path.
        private Bounce Effective => _config.ShouldBounce == null
            ? _config.When(CaromCushionExtensions.DefaultShouldBounce)
            : _config;

        public T Execute<T>(Func<T> action) => Carom.Shot(action, Effective);

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
            Carom.ShotAsync(action, Effective, ct);
    }

    /// <summary>
    /// Circuit breaker strategy using Cushion.
    /// </summary>
    internal sealed class CircuitBreakerStrategy : IResilienceStrategy
    {
        private readonly string _serviceKey;
        private readonly Cushion _config;

        public CircuitBreakerStrategy(string serviceKey, Cushion config)
        {
            _serviceKey = serviceKey;
            _config = config;
        }

        public T Execute<T>(Func<T> action) => _config.Execute(action);

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
            _config.ExecuteAsync(() => action(ct));
    }

    /// <summary>
    /// Timeout strategy.
    /// </summary>
    internal sealed class TimeoutStrategy : IResilienceStrategy
    {
        private readonly TimeSpan _timeout;

        // Monotonic clock, same reasoning as CushionState and ThrottleState (issue #8).
        // Injectable so tests can drive the clock instead of sleeping.
        private readonly Func<long> _timestamp;

        public TimeoutStrategy(TimeSpan timeout, Func<long>? timestamp = null)
        {
            _timeout = timeout;
            _timestamp = timestamp ?? System.Diagnostics.Stopwatch.GetTimestamp;
        }

        public T Execute<T>(Func<T> action)
        {
            // Synchronous timeout using task-based approach with cancellation
            var started = _timestamp();
            using var cts = new CancellationTokenSource(_timeout);
            var token = cts.Token;
            var task = Task.Run(action, token);
            try
            {
                if (!task.Wait(_timeout))
                {
                    cts.Cancel();
                    // Observe any exception to avoid UnobservedTaskException
                    task.ContinueWith(static t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException($"Operation timed out after {_timeout.TotalMilliseconds}ms");
                }
                // Backstop: under suite load the wait can report success after the
                // budget passed. This does not stop the work, it only guarantees
                // the caller is told the deadline was missed.
                if (ExceededBudget(started))
                {
                    throw new TimeoutException($"Operation timed out after {_timeout.TotalMilliseconds}ms");
                }
                return task.GetAwaiter().GetResult();
            }
            catch (AggregateException ae) when (ae.InnerException != null)
            {
                // A saturated pool can cancel the task before the action ever
                // starts; that is still a missed deadline, so report the timeout.
                if (task.IsCanceled)
                {
                    throw new TimeoutException($"Operation timed out after {_timeout.TotalMilliseconds}ms");
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException).Throw();
                throw; // Unreachable, satisfies compiler
            }
        }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
        {
            // As core ShotAsync: a call that is cancelled before it starts never runs the action.
            if (ct.IsCancellationRequested) throw Cancelled(ct);

            var started = _timestamp();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);

            try
            {
                var task = action(cts.Token);

                // An action that takes no token, or ignores the one it gets, would be awaited
                // to its own end, however long that is. Race it against the token, which the
                // deadline and the caller both cancel. An action that has already finished
                // skips the race.
                if (!task.IsCompleted)
                {
                    // The caller is resumed on a thread pool thread, never inside Cancel() or the
                    // deadline timer: the action's own callbacks on this token run after this
                    // one, and they must not wait for the caller's code. The registration goes
                    // when cts is disposed.
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    cts.Token.Register(static s => ((TaskCompletionSource<bool>)s!).TrySetResult(true), cancelled);

                    var first = await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
                    if (first != task)
                    {
                        // The action is left running. Nothing awaits it any more, so observe
                        // a later failure here or it surfaces as an UnobservedTaskException.
                        ObserveAbandoned(task);
                        if (ct.IsCancellationRequested) throw Cancelled(ct);
                        throw new TimeoutException($"Operation timed out after {_timeout.TotalMilliseconds}ms");
                    }
                }

                var result = await task.ConfigureAwait(false);
                // Backstop for an action that finished on its own just past the deadline. It
                // does not stop the work, it only guarantees the caller is told.
                if (ExceededBudget(started))
                {
                    throw new TimeoutException($"Operation timed out after {_timeout.TotalMilliseconds}ms");
                }
                return result;
            }
            // Only our own deadline is a timeout. An OperationCanceledException the action
            // raised for its own reasons, such as an HttpClient timeout, passes through.
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Operation timed out after {_timeout.TotalMilliseconds}ms");
            }
        }

        // What the caller gets when its own token ends the call. TaskCanceledException is the
        // type an action that honours its token most often throws (Task.Delay, HttpClient), so
        // a caller's catch does not depend on which of the two ended the call first.
        private static TaskCanceledException Cancelled(CancellationToken ct) =>
            new TaskCanceledException(Task.FromCanceled(ct));

        private static void ObserveAbandoned(Task task)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // True when the elapsed monotonic time since started exceeds the budget.
        private bool ExceededBudget(long started)
        {
            var elapsedSeconds = (_timestamp() - started)
                / (double)System.Diagnostics.Stopwatch.Frequency;
            return elapsedSeconds > _timeout.TotalSeconds;
        }
    }

    /// <summary>
    /// Fallback strategy.
    /// </summary>
    internal sealed class FallbackStrategy<TResult> : IResilienceStrategy
    {
        private readonly Func<Exception, TResult> _fallback;

        public FallbackStrategy(Func<Exception, TResult> fallback)
        {
            _fallback = fallback;
        }

        public T Execute<T>(Func<T> action)
        {
            try
            {
                return action();
            }
            catch (Exception ex)
            {
                if (typeof(T) == typeof(TResult))
                {
                    return (T)(object)_fallback(ex)!;
                }
                throw;
            }
        }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
        {
            try
            {
                return await action(ct).ConfigureAwait(false);
            }
            // Only the caller giving up passes the fallback by. A cancellation with the caller's
            // token still live is a failure like any other: a Bounce timeout, an HttpClient
            // timeout. The synchronous path and PocketAsync treat it the same way.
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (typeof(T) == typeof(TResult))
                {
                    return (T)(object)_fallback(ex)!;
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Bulkhead strategy using Compartment.
    /// </summary>
    internal sealed class BulkheadStrategy : IResilienceStrategy
    {
        private readonly string _resourceKey;
        private readonly Compartment _config;

        public BulkheadStrategy(string resourceKey, Compartment config)
        {
            _resourceKey = resourceKey;
            _config = config;
        }

        public T Execute<T>(Func<T> action) => _config.Execute(action);

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
            _config.ExecuteAsync(() => action(ct), ct);
    }

    /// <summary>
    /// Rate limiting strategy using Throttle.
    /// </summary>
    internal sealed class RateLimitStrategy : IResilienceStrategy
    {
        private readonly string _serviceKey;
        private readonly Throttle _config;

        public RateLimitStrategy(string serviceKey, Throttle config)
        {
            _serviceKey = serviceKey;
            _config = config;
        }

        public T Execute<T>(Func<T> action) => _config.Execute(action);

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
            _config.ExecuteAsync(() => action(ct));
    }
}
