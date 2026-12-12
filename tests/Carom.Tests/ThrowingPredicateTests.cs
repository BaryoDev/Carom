using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Carom.Tests
{
    /// <summary>
    /// A predicate the caller wrote can throw. That is a bug in the predicate, and it must not
    /// change what the retry does to the action: a result predicate that throws used to be taken
    /// for a failed attempt, so an action that had succeeded ran again, and a retry predicate
    /// that throws used to replace the exception the action threw.
    /// </summary>
    public class ThrowingPredicateTests
    {
        private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(1);

        [Fact]
        public void Shot_ResultPredicateThrows_ActionRunsOnce_PredicateExceptionReachesCaller()
        {
            var calls = 0;
            var bug = new FormatException("predicate bug");

            var thrown = Assert.Throws<FormatException>(() => Carom.Shot(
                () => { calls++; return "ok"; },
                Bounce<string>.Times(2).WithDelay(Short).WhenResult(_ => throw bug)));

            Assert.Same(bug, thrown);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task ShotAsync_ResultPredicateThrows_ActionRunsOnce_PredicateExceptionReachesCaller()
        {
            var calls = 0;
            var bug = new FormatException("predicate bug");

            var thrown = await Assert.ThrowsAsync<FormatException>(() => Carom.ShotAsync(
                () => { calls++; return Task.FromResult("ok"); },
                Bounce<string>.Times(2).WithDelay(Short).WhenResult(_ => throw bug)));

            Assert.Same(bug, thrown);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task ShotAsync_WithToken_ResultPredicateThrows_ActionRunsOnce()
        {
            var calls = 0;
            using var cts = new CancellationTokenSource();

            await Assert.ThrowsAsync<FormatException>(() => Carom.ShotAsync(
                async ct => { calls++; await Task.Yield(); return "ok"; },
                Bounce<string>.Times(2).WithDelay(Short).WhenResult(_ => throw new FormatException("predicate bug")),
                cts.Token));

            Assert.Equal(1, calls);
        }

        // The predicate asked for one retry and threw on the second result. The first retry is
        // the predicate's own decision and still happens. Nothing runs after the throw.
        [Fact]
        public void Shot_ResultPredicateThrowsOnTheSecondResult_NoThirdRun()
        {
            var calls = 0;

            Assert.Throws<FormatException>(() => Carom.Shot(
                () => ++calls,
                Bounce<int>.Times(5).WithDelay(Short).WhenResult(n => n == 1 ? true : throw new FormatException("predicate bug"))));

            Assert.Equal(2, calls);
        }

        // An action that fails after the predicate asked for a retry is still retried: the
        // predicate returning normally must leave the retry loop as it was.
        [Fact]
        public async Task ShotAsync_ActionFailsAfterAResultRetry_IsStillRetried()
        {
            var calls = 0;

            var result = await Carom.ShotAsync(
                () =>
                {
                    calls++;
                    if (calls == 2) throw new IOException("transient");
                    return Task.FromResult(calls);
                },
                Bounce<int>.Times(5).WithDelay(Short).WhenResult(n => n == 1));

            Assert.Equal(3, result);
            Assert.Equal(3, calls);
        }

        [Fact]
        public void Shot_RetryPredicateThrows_ActionExceptionReachesCaller_NoRetry()
        {
            var calls = 0;
            var failure = new IOException("io");

            var thrown = Assert.Throws<IOException>(() => Carom.Shot<int>(
                () => { calls++; throw failure; },
                retries: 2,
                baseDelay: Short,
                shouldBounce: ex => ((InvalidOperationException)ex).Message.Length > 0));

            Assert.Same(failure, thrown);
            Assert.Equal(1, calls);
        }

        [Fact]
        public void Shot_VoidAction_RetryPredicateThrows_ActionExceptionReachesCaller_NoRetry()
        {
            var calls = 0;
            var failure = new IOException("io");

            var thrown = Assert.Throws<IOException>(() => Carom.Shot(
                () => { calls++; throw failure; },
                Bounce.Times(2).WithDelay(Short).When(ex => ((InvalidOperationException)ex).Message.Length > 0)));

            Assert.Same(failure, thrown);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task ShotAsync_RetryPredicateThrows_ActionExceptionReachesCaller_NoRetry()
        {
            var calls = 0;
            var failure = new IOException("io");

            var thrown = await Assert.ThrowsAsync<IOException>(() => Carom.ShotAsync<int>(
                () => { calls++; throw failure; },
                Bounce.Times(2).WithDelay(Short).When(ex => ((InvalidOperationException)ex).Message.Length > 0)));

            Assert.Same(failure, thrown);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task ShotAsync_VoidAction_RetryPredicateThrows_ActionExceptionReachesCaller_NoRetry()
        {
            var calls = 0;
            var failure = new IOException("io");

            var thrown = await Assert.ThrowsAsync<IOException>(() => Carom.ShotAsync(
                () => { calls++; return Task.FromException(failure); },
                Bounce.Times(2).WithDelay(Short).When(ex => ((InvalidOperationException)ex).Message.Length > 0)));

            Assert.Same(failure, thrown);
            Assert.Equal(1, calls);
        }
    }
}
