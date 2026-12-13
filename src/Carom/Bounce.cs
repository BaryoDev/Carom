// Copyright (c) BaryoDev. All rights reserved.
// Licensed under the MPL-2.0 license. See LICENSE file in the project root for full license information.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Carom
{
    /// <summary>
    /// A lightweight, immutable configuration struct for retry operations.
    /// Provides a fluent API for configuring retry behavior without allocations.
    /// </summary>
    public readonly struct Bounce
    {
        /// <summary>
        /// Creates a typed Bounce configuration for result-based retry.
        /// </summary>
        /// <typeparam name="T">The result type to retry on.</typeparam>
        /// <param name="retries">Number of retry attempts (default: 3).</param>
        /// <returns>A typed Bounce configuration.</returns>
        public static Bounce<T> For<T>(int retries = 3) => Bounce<T>.Times(retries);

        /// <summary>
        /// The number of retry attempts.
        /// </summary>
        public int Retries { get; }

        /// <summary>
        /// The base delay between retries.
        /// </summary>
        public TimeSpan BaseDelay { get; }

        /// <summary>
        /// Whether to disable jitter (not recommended).
        /// </summary>
        public bool DisableJitter { get; }

        /// <summary>
        /// The exception predicate to determine if an exception should trigger a retry.
        /// </summary>
        public Func<Exception, bool>? ShouldBounce { get; }

        /// <summary>
        /// Optional timeout for the entire operation (including retries).
        /// </summary>
        public TimeSpan? Timeout { get; }

        /// <summary>
        /// Ceiling for any computed retry delay, jittered or fixed. Defaults to 30 seconds.
        /// A base delay above this ceiling is clamped to it.
        /// </summary>
        public TimeSpan MaxDelay => _maxDelay ?? JitterStrategy.DefaultMaxDelay;

        // Nullable backing so default(Bounce) still reports the 30 second default.
        private readonly TimeSpan? _maxDelay;

        // Rarely used options live in one reference so a Bounce without them stays small.
        internal readonly Opts? _o;

        private Bounce(int retries, TimeSpan baseDelay, TimeSpan? timeout, bool disableJitter, Func<Exception, bool>? shouldBounce, TimeSpan? maxDelay = null, Opts? extras = null)
        {
            Retries = retries;
            BaseDelay = baseDelay;
            Timeout = timeout;
            DisableJitter = disableJitter;
            ShouldBounce = shouldBounce;
            _maxDelay = maxDelay;
            _o = extras;
        }

        /// <summary>
        /// Creates a bounce configuration with the specified number of retries.
        /// </summary>
        /// <param name="count">The number of retry attempts (default: 3).</param>
        /// <returns>A new Bounce configuration.</returns>
        public static Bounce Times(int count = 3) =>
            new Bounce(count, JitterStrategy.DefaultBaseDelay, timeout: null, disableJitter: false, shouldBounce: null);

        /// <summary>
        /// Creates a bounce configuration that retries on the specified exception type.
        /// </summary>
        /// <typeparam name="TException">The exception type to retry on.</typeparam>
        /// <param name="retries">The number of retry attempts (default: 3).</param>
        /// <returns>A new Bounce configuration.</returns>
        public static Bounce On<TException>(int retries = 3) where TException : Exception =>
            new Bounce(retries, JitterStrategy.DefaultBaseDelay, timeout: null, disableJitter: false, 
                shouldBounce: ex => ex is TException);

        /// <summary>
        /// Sets the base delay between retries.
        /// </summary>
        /// <param name="delay">The base delay. Must not be negative.</param>
        /// <returns>A new Bounce configuration with the specified delay.</returns>
        public Bounce WithDelay(TimeSpan delay)
        {
            if (delay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delay), "Delay cannot be negative");
            return new Bounce(Retries, delay, Timeout, DisableJitter, ShouldBounce, _maxDelay, _o);
        }

        /// <summary>
        /// Disables jitter, using fixed exponential backoff instead.
        /// WARNING: This can cause Thundering Herd issues and is not recommended.
        /// </summary>
        /// <returns>A new Bounce configuration with jitter disabled.</returns>
        public Bounce WithoutJitter() =>
            new Bounce(Retries, BaseDelay, Timeout, disableJitter: true, ShouldBounce, _maxDelay, _o);

        /// <summary>
        /// Sets a predicate to determine which exceptions should trigger a retry.
        /// A predicate that throws counts as "do not retry": the caller gets the exception
        /// the action threw, not the predicate's.
        /// </summary>
        /// <param name="predicate">The exception predicate.</param>
        /// <returns>A new Bounce configuration with the specified predicate.</returns>
        public Bounce When(Func<Exception, bool> predicate) =>
            new Bounce(Retries, BaseDelay, Timeout, DisableJitter, predicate, _maxDelay, _o);

        /// <summary>
        /// Sets the maximum delay between retries.
        /// Caps every computed backoff, jittered or fixed. Defaults to 30 seconds.
        /// A base delay above this ceiling is clamped down to it, not rejected,
        /// matching how the fixed 30 second cap has always behaved.
        /// </summary>
        /// <param name="maxDelay">The delay ceiling. Must be positive.</param>
        /// <returns>A new Bounce configuration with the specified maximum delay.</returns>
        public Bounce WithMaxDelay(TimeSpan maxDelay)
        {
            if (maxDelay <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be positive");
            return new Bounce(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, maxDelay, _o);
        }

        /// <summary>
        /// Sets the timeout for the operation.
        /// The timeout is enforced only by the asynchronous ShotAsync overloads.
        /// Passing a Bounce with a timeout to a synchronous Shot overload throws
        /// InvalidOperationException, because the sync path cannot enforce it.
        /// The timeout is delivered by a timer on the thread pool, like every .NET timer. While
        /// every pool thread is blocked it cannot fire, and the call ends when a thread is free.
        /// </summary>
        /// <param name="timeout">The timeout duration. At least 1 millisecond and at most
        /// int.MaxValue milliseconds, counted in whole milliseconds.</param>
        /// <returns>A new Bounce configuration with the specified timeout.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is zero, negative, shorter
        /// than 1 millisecond or longer than int.MaxValue milliseconds.</exception>
        public Bounce WithTimeout(TimeSpan timeout)
        {
            CheckTimeout(timeout);
            return new Bounce(Retries, BaseDelay, timeout, DisableJitter, ShouldBounce, _maxDelay, _o);
        }

        /// <summary>
        /// Sets a function that can name the delay before the next retry, for example the
        /// Retry-After a server sent. It receives the exception that failed the try. Return null
        /// to use the computed backoff. A returned delay replaces the computed delay (no jitter is
        /// added), is clamped to zero at the bottom and to <see cref="MaxDelay"/> at the top, and
        /// is still cut short by the overall timeout and by cancellation. A hint does not feed the
        /// jitter sequence, and a hint that throws is ignored. It applies to retries after an exception
        /// only, not to result-based retries.
        /// </summary>
        /// <param name="hint">Returns the delay to wait, or null for the computed backoff.</param>
        /// <returns>A new Bounce configuration with the specified delay hint.</returns>
        public Bounce WithDelayHint(Func<Exception, TimeSpan?> hint)
        {
            if (hint == null) throw new ArgumentNullException(nameof(hint));
            return new Bounce(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, _maxDelay, new Opts(hint, _o?.Sleep));
        }

        // One rule for every way a timeout gets in: WithTimeout on both Bounce types and the
        // timeout parameter of ShotAsync. Same messages as AddTimeout in Carom.DependencyInjection.
        internal static void CheckTimeout(TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive");
            // The runtime counts a timeout in whole milliseconds and drops the rest, so anything
            // under 1 ms is a timeout of zero, which cancels the call as soon as the timer runs.
            var milliseconds = (long)timeout.TotalMilliseconds;
            if (milliseconds < 1)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be at least 1 millisecond");
            // CancelAfter takes at most int.MaxValue milliseconds on the older runtimes
            // netstandard2.0 reaches. Past its limit it throws on every call.
            if (milliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout cannot exceed int.MaxValue milliseconds");
        }

        // Test seam: replaces Task.Delay so a fake clock can observe and release the waits.
        internal Bounce WithSleep(Func<TimeSpan, CancellationToken, Task> sleep) =>
            new Bounce(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, _maxDelay, new Opts(_o?.Hint, sleep));
    }

    /// <summary>
    /// A lightweight, immutable configuration struct for retry operations with result-based retry.
    /// Provides a fluent API for configuring retry behavior including result predicates.
    /// </summary>
    /// <typeparam name="T">The result type for result-based retry.</typeparam>
    public readonly struct Bounce<T>
    {
        /// <summary>
        /// The number of retry attempts.
        /// </summary>
        public int Retries { get; }

        /// <summary>
        /// The base delay between retries.
        /// </summary>
        public TimeSpan BaseDelay { get; }

        /// <summary>
        /// Whether to disable jitter (not recommended).
        /// </summary>
        public bool DisableJitter { get; }

        /// <summary>
        /// The exception predicate to determine if an exception should trigger a retry.
        /// </summary>
        public Func<Exception, bool>? ShouldBounce { get; }

        /// <summary>
        /// The result predicate to determine if a result should trigger a retry.
        /// Returns true if the result should cause a retry.
        /// </summary>
        public Func<T, bool>? ShouldRetryResult { get; }

        /// <summary>
        /// Optional timeout for the entire operation (including retries).
        /// </summary>
        public TimeSpan? Timeout { get; }

        /// <summary>
        /// Ceiling for any computed retry delay, jittered or fixed. Defaults to 30 seconds.
        /// A base delay above this ceiling is clamped to it.
        /// </summary>
        public TimeSpan MaxDelay => _maxDelay ?? JitterStrategy.DefaultMaxDelay;

        // Nullable backing so default(Bounce<T>) still reports the 30 second default.
        private readonly TimeSpan? _maxDelay;

        // Rarely used options live in one reference so a Bounce without them stays small.
        internal readonly Opts? _o;

        private Bounce(int retries, TimeSpan baseDelay, TimeSpan? timeout, bool disableJitter,
            Func<Exception, bool>? shouldBounce, Func<T, bool>? shouldRetryResult, TimeSpan? maxDelay = null, Opts? extras = null)
        {
            Retries = retries;
            BaseDelay = baseDelay;
            Timeout = timeout;
            DisableJitter = disableJitter;
            ShouldBounce = shouldBounce;
            ShouldRetryResult = shouldRetryResult;
            _maxDelay = maxDelay;
            _o = extras;
        }

        /// <summary>
        /// Creates a bounce configuration with the specified number of retries.
        /// </summary>
        /// <param name="count">The number of retry attempts (default: 3).</param>
        /// <returns>A new Bounce configuration.</returns>
        public static Bounce<T> Times(int count = 3) =>
            new Bounce<T>(count, JitterStrategy.DefaultBaseDelay, timeout: null, disableJitter: false,
                shouldBounce: null, shouldRetryResult: null);

        /// <summary>
        /// Creates a bounce configuration that retries on the specified exception type.
        /// </summary>
        /// <typeparam name="TException">The exception type to retry on.</typeparam>
        /// <param name="retries">The number of retry attempts (default: 3).</param>
        /// <returns>A new Bounce configuration.</returns>
        public static Bounce<T> On<TException>(int retries = 3) where TException : Exception =>
            new Bounce<T>(retries, JitterStrategy.DefaultBaseDelay, timeout: null, disableJitter: false,
                shouldBounce: ex => ex is TException, shouldRetryResult: null);

        /// <summary>
        /// Sets the base delay between retries.
        /// </summary>
        /// <param name="delay">The base delay. Must not be negative.</param>
        /// <returns>A new Bounce configuration with the specified delay.</returns>
        public Bounce<T> WithDelay(TimeSpan delay)
        {
            if (delay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delay), "Delay cannot be negative");
            return new Bounce<T>(Retries, delay, Timeout, DisableJitter, ShouldBounce, ShouldRetryResult, _maxDelay, _o);
        }

        /// <summary>
        /// Disables jitter, using fixed exponential backoff instead.
        /// WARNING: This can cause Thundering Herd issues and is not recommended.
        /// </summary>
        /// <returns>A new Bounce configuration with jitter disabled.</returns>
        public Bounce<T> WithoutJitter() =>
            new Bounce<T>(Retries, BaseDelay, Timeout, disableJitter: true, ShouldBounce, ShouldRetryResult, _maxDelay, _o);

        /// <summary>
        /// Sets a predicate to determine which exceptions should trigger a retry.
        /// A predicate that throws counts as "do not retry": the caller gets the exception
        /// the action threw, not the predicate's.
        /// </summary>
        /// <param name="predicate">The exception predicate.</param>
        /// <returns>A new Bounce configuration with the specified predicate.</returns>
        public Bounce<T> When(Func<Exception, bool> predicate) =>
            new Bounce<T>(Retries, BaseDelay, Timeout, DisableJitter, predicate, ShouldRetryResult, _maxDelay, _o);

        /// <summary>
        /// Sets a predicate to determine which results should trigger a retry.
        /// A predicate that throws ends the call with its exception. The action has succeeded
        /// by then and is not run again.
        /// </summary>
        /// <param name="predicate">The result predicate (returns true to retry).</param>
        /// <returns>A new Bounce configuration with the specified result predicate.</returns>
        public Bounce<T> WhenResult(Func<T, bool> predicate) =>
            new Bounce<T>(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, predicate, _maxDelay, _o);

        /// <summary>
        /// Sets the maximum delay between retries.
        /// Caps every computed backoff, jittered or fixed. Defaults to 30 seconds.
        /// A base delay above this ceiling is clamped down to it, not rejected,
        /// matching how the fixed 30 second cap has always behaved.
        /// </summary>
        /// <param name="maxDelay">The delay ceiling. Must be positive.</param>
        /// <returns>A new Bounce configuration with the specified maximum delay.</returns>
        public Bounce<T> WithMaxDelay(TimeSpan maxDelay)
        {
            if (maxDelay <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be positive");
            return new Bounce<T>(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, ShouldRetryResult, maxDelay, _o);
        }

        /// <summary>
        /// Sets the timeout for the operation.
        /// The timeout is enforced only by the asynchronous ShotAsync overloads.
        /// Passing a Bounce with a timeout to a synchronous Shot overload throws
        /// InvalidOperationException, because the sync path cannot enforce it.
        /// The timeout is delivered by a timer on the thread pool, like every .NET timer. While
        /// every pool thread is blocked it cannot fire, and the call ends when a thread is free.
        /// </summary>
        /// <param name="timeout">The timeout duration. At least 1 millisecond and at most
        /// int.MaxValue milliseconds, counted in whole milliseconds.</param>
        /// <returns>A new Bounce configuration with the specified timeout.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is zero, negative, shorter
        /// than 1 millisecond or longer than int.MaxValue milliseconds.</exception>
        public Bounce<T> WithTimeout(TimeSpan timeout)
        {
            Bounce.CheckTimeout(timeout);
            return new Bounce<T>(Retries, BaseDelay, timeout, DisableJitter, ShouldBounce, ShouldRetryResult, _maxDelay, _o);
        }

        /// <summary>
        /// Sets a function that can name the delay before the next retry, for example the
        /// Retry-After a server sent. It receives the exception that failed the try. Return null
        /// to use the computed backoff. A returned delay replaces the computed delay (no jitter is
        /// added), is clamped to zero at the bottom and to <see cref="MaxDelay"/> at the top, and
        /// is still cut short by the overall timeout and by cancellation. A hint does not feed the
        /// jitter sequence, and a hint that throws is ignored. It applies to retries after an exception
        /// only, not to result-based retries.
        /// </summary>
        /// <param name="hint">Returns the delay to wait, or null for the computed backoff.</param>
        /// <returns>A new Bounce configuration with the specified delay hint.</returns>
        public Bounce<T> WithDelayHint(Func<Exception, TimeSpan?> hint)
        {
            if (hint == null) throw new ArgumentNullException(nameof(hint));
            return new Bounce<T>(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, ShouldRetryResult, _maxDelay, new Opts(hint, _o?.Sleep));
        }

        // Test seam: replaces Task.Delay so a fake clock can observe and release the waits.
        internal Bounce<T> WithSleep(Func<TimeSpan, CancellationToken, Task> sleep) =>
            new Bounce<T>(Retries, BaseDelay, Timeout, DisableJitter, ShouldBounce, ShouldRetryResult, _maxDelay, new Opts(_o?.Hint, sleep));
    }
}

namespace Carom
{
    /// <summary>
    /// Optional Bounce settings, kept behind one reference so the common Bounce is unchanged.
    /// </summary>
    internal sealed class Opts
    {
        internal readonly Func<Exception, TimeSpan?>? Hint;
        internal readonly Func<TimeSpan, CancellationToken, Task>? Sleep;

        internal Opts(Func<Exception, TimeSpan?>? delayHint, Func<TimeSpan, CancellationToken, Task>? sleep)
        {
            Hint = delayHint;
            Sleep = sleep;
        }
    }
}
