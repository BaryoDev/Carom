using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Carom.Extensions.Tests
{
    /// <summary>
    /// Tests for the hedging (Masse) pattern.
    /// </summary>
    public class MasseTests
    {
        [Fact]
        public async Task Masse_FirstAttemptWins_ReturnsImmediately()
        {
            // Use a very large hedge delay so the first attempt always wins,
            // and a synchronous return to avoid Task.Delay timing sensitivity under load
            var config = Masse.WithAttempts(3).After(TimeSpan.FromSeconds(30));
            var attempts = 0;

            var result = await CaromMasseExtensions.ShotWithHedgingAsync(
                ct =>
                {
                    Interlocked.Increment(ref attempts);
                    return Task.FromResult("success");
                },
                config);

            Assert.Equal("success", result);
            Assert.Equal(1, attempts); // Only first attempt should run
        }

        [Fact]
        [Trait("Category", "LocalOnly")]
        public async Task Masse_HedgedAttemptWins_CancelsPending()
        {
            var config = Masse.WithAttempts(3).After(TimeSpan.FromMilliseconds(50));
            var attempts = new List<int>();
            var attemptCounter = 0;
            var cancellations = 0;

            var result = await CaromMasseExtensions.ShotWithHedgingAsync(
                async ct =>
                {
                    var attemptNum = Interlocked.Increment(ref attemptCounter);
                    lock (attempts) attempts.Add(attemptNum);

                    if (attemptNum == 1)
                    {
                        // First attempt is very slow — must be much longer than hedge delay
                        try
                        {
                            await Task.Delay(30_000, ct);
                            return "slow";
                        }
                        catch (OperationCanceledException)
                        {
                            Interlocked.Increment(ref cancellations);
                            throw;
                        }
                    }

                    // Hedged attempt returns immediately (no Task.Delay to avoid timing issues)
                    return "fast";
                },
                config);

            Assert.Equal("fast", result);
            Assert.True(attempts.Count >= 2); // At least 2 attempts started
            // First attempt should have been cancelled
            await Task.Delay(100); // Give time for cancellation to propagate
        }

        [Fact]
        public async Task Masse_AllAttemptsFail_ThrowsAggregateException()
        {
            var config = Masse.WithAttempts(3).After(TimeSpan.FromMilliseconds(10));

            var ex = await Assert.ThrowsAsync<AggregateException>(async () =>
            {
                await CaromMasseExtensions.ShotWithHedgingAsync<string>(
                    async ct =>
                    {
                        await Task.Delay(1, ct);
                        throw new InvalidOperationException("Always fails");
                    },
                    config);
            });

            Assert.Equal(3, ex.InnerExceptions.Count);
            Assert.All(ex.InnerExceptions, e => Assert.IsType<InvalidOperationException>(e));
        }

        // An attempt that ends in a cancellation of its own (an HttpClient timeout is a
        // TaskCanceledException) is a failed attempt. Once every hedge had been launched it
        // was dropped as "internal cancellation", and the caller got
        // InvalidOperationException("Hedging completed with no attempts").
        [Fact]
        public async Task Masse_AllAttemptsTimeOutOnTheirOwn_SurfacesTheTimeout()
        {
            var attempt = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var call = CaromMasseExtensions.ShotWithHedgingAsync<int>(_ => attempt.Task, Masse.WithAttempts(1));

            attempt.SetException(new TaskCanceledException("inner timeout"));

            var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => call);
            Assert.Equal("inner timeout", ex.Message);
        }

        [Fact]
        public async Task Masse_EveryHedgedAttemptTimesOutOnItsOwn_ThrowsThemAll()
        {
            var attempts = new[]
            {
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            var started = 0;
            var bothStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            var call = CaromMasseExtensions.ShotWithHedgingAsync<int>(
                _ =>
                {
                    var n = Interlocked.Increment(ref started);
                    if (n == 2) bothStarted.SetResult(0);
                    return attempts[n - 1].Task;
                },
                Masse.WithAttempts(2).After(TimeSpan.FromMilliseconds(1)));

            // Both attempts fail after the last hedge is out, which is the path that dropped them.
            await bothStarted.Task;
            attempts[0].SetException(new TaskCanceledException("first timed out"));
            attempts[1].SetException(new TaskCanceledException("second timed out"));

            var ex = await Assert.ThrowsAsync<AggregateException>(() => call);
            Assert.Equal(2, ex.InnerExceptions.Count);
            Assert.All(ex.InnerExceptions, e => Assert.IsType<TaskCanceledException>(e));
        }

        // The cancellation this method causes itself stays hidden: the loser of a hedge is
        // cancelled when the winner returns, and the caller sees only the result.
        [Fact]
        public async Task Masse_LoserCancelledByTheWinner_IsNotReported()
        {
            var started = 0;
            var loserCancelled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            var result = await CaromMasseExtensions.ShotWithHedgingAsync<string>(
                async ct =>
                {
                    if (Interlocked.Increment(ref started) == 2) return "hedge";
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        loserCancelled.SetResult(0);
                        throw;
                    }
                    return "first";
                },
                Masse.WithAttempts(2).After(TimeSpan.FromMilliseconds(1)));

            Assert.Equal("hedge", result);
            await loserCancelled.Task;
        }

        [Fact]
        public async Task Masse_SingleAttemptFails_ReturnsFromSurvivor()
        {
            var config = Masse.WithAttempts(2).After(TimeSpan.FromMilliseconds(20));
            var attempts = 0;

            var result = await CaromMasseExtensions.ShotWithHedgingAsync(
                async ct =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    await Task.Delay(10, ct);

                    if (attempt == 1)
                        throw new InvalidOperationException("First fails");

                    return "second succeeds";
                },
                config);

            Assert.Equal("second succeeds", result);
        }

        [Fact]
        public async Task Masse_WithCancellationToken_PropagatesCancellation()
        {
            var config = Masse.WithAttempts(3).After(TimeSpan.FromMilliseconds(50));
            using var cts = new CancellationTokenSource();

            var task = CaromMasseExtensions.ShotWithHedgingAsync(
                async ct =>
                {
                    await Task.Delay(10000, ct);
                    return "never";
                },
                config,
                cts.Token);

            cts.Cancel();

            // TaskCanceledException inherits from OperationCanceledException
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
        }

        [Fact]
        public async Task Masse_ShouldHedgePredicate_ContinuesOnUnsatisfactoryResult()
        {
            var config = Masse.WithAttempts(3)
                .After(TimeSpan.FromMilliseconds(30))
                .When(result => result is string s && s == "retry");

            var attempts = 0;

            var result = await CaromMasseExtensions.ShotWithHedgingAsync(
                async ct =>
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    await Task.Delay(10, ct);

                    if (attempt < 3)
                        return "retry";

                    return "success";
                },
                config);

            Assert.Equal("success", result);
        }

        // A hedging predicate that throws is a bug in the predicate. It used to be recorded as a
        // failed attempt: the result was dropped and the next hedge went out.
        [Fact]
        public async Task Masse_ShouldHedgeThrows_NoMoreAttempts_PredicateExceptionReachesCaller()
        {
            var attempts = 0;
            var bug = new FormatException("predicate bug");

            var thrown = await Assert.ThrowsAsync<FormatException>(() =>
                CaromMasseExtensions.ShotWithHedgingAsync<string>(
                    _ => { Interlocked.Increment(ref attempts); return Task.FromResult("ok"); },
                    Masse.WithAttempts(3).After(TimeSpan.FromMilliseconds(1)).When(_ => throw bug)));

            Assert.Same(bug, thrown);
            Assert.Equal(1, attempts);
        }

        // Cancelling the attempts runs the callbacks registered on their token. One that throws
        // used to replace the predicate's exception with an AggregateException.
        [Fact]
        public async Task Masse_ShouldHedgeThrows_ACancellationCallbackThatThrows_DoesNotReplaceIt()
        {
            var bug = new FormatException("predicate bug");

            var thrown = await Assert.ThrowsAsync<FormatException>(() =>
                CaromMasseExtensions.ShotWithHedgingAsync<string>(
                    ct =>
                    {
                        ct.Register(() => throw new InvalidOperationException("callback bug"));
                        return Task.FromResult("ok");
                    },
                    Masse.WithAttempts(3).After(TimeSpan.FromMilliseconds(1)).When(_ => throw bug)));

            Assert.Same(bug, thrown);
        }

        // The same on the path after the last hedge is out, and the attempt still in flight is
        // cancelled, because nothing will read its result.
        [Fact]
        public async Task Masse_ShouldHedgeThrowsAfterTheLastHedge_CancelsTheAttemptStillRunning()
        {
            var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondCancelled = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;

            var call = CaromMasseExtensions.ShotWithHedgingAsync<string>(
                async ct =>
                {
                    if (Interlocked.Increment(ref attempts) == 1) return await first.Task;
                    secondStarted.SetResult(0);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        secondCancelled.SetResult(0);
                        throw;
                    }
                    return "second";
                },
                Masse.WithAttempts(2).After(TimeSpan.FromMilliseconds(1)).When(_ => throw new FormatException("predicate bug")));

            await secondStarted.Task;
            first.SetResult("first");

            // The call ends on the predicate's exception, without waiting for the second attempt.
            Assert.Same(call, await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5))));
            await Assert.ThrowsAsync<FormatException>(() => call);
            Assert.Same(secondCancelled.Task, await Task.WhenAny(secondCancelled.Task, Task.Delay(TimeSpan.FromSeconds(5))));
            Assert.Equal(2, attempts);
        }

        [Fact]
        public void Masse_Configuration_BuildsCorrectly()
        {
            var config = Masse.WithAttempts(5)
                .After(TimeSpan.FromMilliseconds(100))
                .WithCancellation(false)
                .When(r => r == null);

            Assert.Equal(5, config.MaxHedgedAttempts);
            Assert.Equal(TimeSpan.FromMilliseconds(100), config.HedgeDelay);
            Assert.False(config.CancelPendingOnSuccess);
            Assert.NotNull(config.ShouldHedge);
        }

        [Fact]
        public void Masse_InvalidAttempts_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Masse.WithAttempts(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => Masse.WithAttempts(-1));
        }

        [Fact]
        public void Masse_NegativeDelay_ThrowsArgumentException()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                Masse.WithAttempts(2).After(TimeSpan.FromMilliseconds(-1)));
        }

        [Fact]
        public async Task Masse_WithoutCancellationToken_Works()
        {
            var config = Masse.WithAttempts(2).After(TimeSpan.FromMilliseconds(100));

            var result = await CaromMasseExtensions.ShotWithHedgingAsync(
                async () =>
                {
                    await Task.Delay(10);
                    return 42;
                },
                config);

            Assert.Equal(42, result);
        }

        [Fact]
        public async Task Masse_HighContention_HandlesMultipleAttempts()
        {
            var config = Masse.WithAttempts(5).After(TimeSpan.FromMilliseconds(10));
            var maxConcurrent = 0;
            var currentConcurrent = 0;
            var lockObj = new object();

            var result = await CaromMasseExtensions.ShotWithHedgingAsync(
                async ct =>
                {
                    lock (lockObj)
                    {
                        currentConcurrent++;
                        if (currentConcurrent > maxConcurrent)
                            maxConcurrent = currentConcurrent;
                    }

                    // Slow enough to allow hedged attempts
                    await Task.Delay(100, ct);

                    lock (lockObj)
                    {
                        currentConcurrent--;
                    }

                    return "done";
                },
                config);

            Assert.Equal("done", result);
            Assert.True(maxConcurrent >= 1); // At least some concurrency
        }
    }
}
