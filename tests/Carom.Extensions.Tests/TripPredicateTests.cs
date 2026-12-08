// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Threading.Tasks;
using Carom.Extensions;
using Xunit;

namespace Carom.Extensions.Tests
{
    /// <summary>
    /// CAR-01: the breaker counted every exception, so a bug in calling code could
    /// open the circuit for a healthy dependency. CushionBuilder.When decides which
    /// exceptions are the dependency's fault; the rest pass through without
    /// touching the circuit. Default: everything except OperationCanceledException.
    /// </summary>
    public class TripPredicateTests
    {
        private class DependencyDownException : Exception { }

        [Fact]
        public void Excluded_exceptions_never_open_the_circuit()
        {
            var key = "car01-excluded-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 5)
                .When(ex => ex is DependencyDownException)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            // Caller-side bugs the full width of the sampling window.
            for (int i = 0; i < 5; i++)
            {
                Assert.Throws<ArgumentException>(() =>
                    CaromCushionExtensions.Shot<int>(
                        () => throw new ArgumentException("caller bug"), cushion, retries: 0));
            }

            Assert.Equal(CircuitState.Closed, Cushion.GetState(key));

            // Real dependency failures still open it.
            for (int i = 0; i < 2; i++)
            {
                Assert.Throws<DependencyDownException>(() =>
                    CaromCushionExtensions.Shot<int>(
                        () => throw new DependencyDownException(), cushion, retries: 0));
            }

            Assert.Equal(CircuitState.Open, Cushion.GetState(key));
        }

        [Fact]
        public async Task Excluded_exceptions_never_open_the_circuit_async()
        {
            var key = "car01-excluded-async-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 5)
                .When(ex => ex is DependencyDownException)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            for (int i = 0; i < 5; i++)
            {
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    CaromCushionExtensions.ShotAsync<int>(
                        () => throw new ArgumentException("caller bug"), cushion, retries: 0));
            }

            Assert.Equal(CircuitState.Closed, Cushion.GetState(key));

            for (int i = 0; i < 2; i++)
            {
                await Assert.ThrowsAsync<DependencyDownException>(() =>
                    CaromCushionExtensions.ShotAsync<int>(
                        () => throw new DependencyDownException(), cushion, retries: 0));
            }

            Assert.Equal(CircuitState.Open, Cushion.GetState(key));
        }

        [Fact]
        public void Default_predicate_ignores_cancellation_and_trips_on_everything_else()
        {
            var key = "car01-default-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 5)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            for (int i = 0; i < 5; i++)
            {
                Assert.Throws<OperationCanceledException>(() =>
                    CaromCushionExtensions.Shot<int>(
                        () => throw new OperationCanceledException(), cushion, retries: 0));
            }

            Assert.Equal(CircuitState.Closed, Cushion.GetState(key));

            for (int i = 0; i < 2; i++)
            {
                Assert.Throws<InvalidOperationException>(() =>
                    CaromCushionExtensions.Shot<int>(
                        () => throw new InvalidOperationException("boom"), cushion, retries: 0));
            }

            Assert.Equal(CircuitState.Open, Cushion.GetState(key));
        }

        [Fact]
        public void When_rejects_a_null_predicate()
        {
            Assert.Throws<ArgumentNullException>(() =>
                Cushion.ForService("car01-null-" + Guid.NewGuid()).When(null!));
        }

        [Fact]
        public async Task Default_predicate_counts_Bounce_timeouts_as_failures()
        {
            var key = "timeout-trips-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 4)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));
            var bounce = Bounce.Times(0).WithTimeout(TimeSpan.FromMilliseconds(50));

            for (int i = 0; i < 2; i++)
            {
                await Assert.ThrowsAsync<TimeoutRejectedException>(() =>
                    CaromCushionExtensions.ShotAsync<int>(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30));
                        return 1;
                    }, cushion, bounce));
            }

            Assert.Equal(CircuitState.Open, Cushion.GetState(key));
        }

        [Fact]
        public async Task Default_predicate_ignores_caller_cancellation()
        {
            var key = "cancel-ignored-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 4)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));
            var bounce = Bounce.Times(0).WithTimeout(TimeSpan.FromSeconds(30));
            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();

            for (int i = 0; i < 4; i++)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    CaromCushionExtensions.ShotAsync<int>(
                        () => throw new OperationCanceledException(cts.Token), cushion, bounce, cts.Token));
            }

            Assert.Equal(CircuitState.Closed, Cushion.GetState(key));
        }

        // Throws InvalidCastException on anything but DependencyDownException.
        private static bool CastingPredicate(Exception ex) =>
            ((DependencyDownException)ex).Message.Length > 0;

        [Fact]
        public void A_predicate_that_throws_counts_as_a_failure_and_keeps_the_callers_exception()
        {
            var key = "predicate-throws-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 4)
                .When(CastingPredicate)
                .WithClock(() => 100L * System.Diagnostics.Stopwatch.Frequency)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            var callerFailure = new ArgumentException("not the type the predicate casts to");

            var first = Assert.Throws<ArgumentException>(() =>
                cushion.Execute<int>(() => throw callerFailure));
            Assert.Same(callerFailure, first);
            Assert.Equal(CircuitState.Closed, Cushion.GetState(key));

            var second = Assert.Throws<ArgumentException>(() =>
                cushion.Execute<int>(() => throw callerFailure));
            Assert.Same(callerFailure, second);

            // The predicate threw, so the default decided, and the default counts
            // everything but plain cancellation. The second failure opened the circuit.
            Assert.Equal(CircuitState.Open, Cushion.GetState(key));
            Assert.Throws<CircuitOpenException>(() => cushion.Execute(() => 1));
        }

        [Fact]
        public async Task A_predicate_that_throws_counts_as_a_failure_and_keeps_the_callers_exception_async()
        {
            var key = "predicate-throws-async-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 4)
                .When(CastingPredicate)
                .WithClock(() => 100L * System.Diagnostics.Stopwatch.Frequency)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            var callerFailure = new ArgumentException("not the type the predicate casts to");
            Func<Task<int>> failing = async () =>
            {
                await Task.Yield();
                throw callerFailure;
            };

            var first = await Assert.ThrowsAsync<ArgumentException>(() => cushion.ExecuteAsync(failing));
            Assert.Same(callerFailure, first);
            Assert.Equal(CircuitState.Closed, Cushion.GetState(key));

            var second = await Assert.ThrowsAsync<ArgumentException>(() => cushion.ExecuteAsync(failing));
            Assert.Same(callerFailure, second);

            Assert.Equal(CircuitState.Open, Cushion.GetState(key));
            await Assert.ThrowsAsync<CircuitOpenException>(() => cushion.ExecuteAsync(() => Task.FromResult(1)));
        }

        [Fact]
        public void A_predicate_that_throws_does_not_let_cancellation_open_the_circuit()
        {
            var key = "predicate-throws-cancel-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 4)
                .When(CastingPredicate)
                .WithClock(() => 100L * System.Diagnostics.Stopwatch.Frequency)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            var cancellation = new OperationCanceledException(cts.Token);

            // Twice the threshold, the full width of the window.
            for (int i = 0; i < 4; i++)
            {
                var thrown = Assert.Throws<OperationCanceledException>(() =>
                    cushion.Execute<int>(() => throw cancellation));
                Assert.Same(cancellation, thrown);
                Assert.Equal(CircuitState.Closed, Cushion.GetState(key));
            }

            Assert.Equal(42, cushion.Execute(() => 42));
        }

        [Fact]
        public async Task A_predicate_that_throws_does_not_let_cancellation_open_the_circuit_async()
        {
            var key = "predicate-throws-cancel-async-" + Guid.NewGuid();
            var cushion = Cushion.ForService(key)
                .OpenAfter(failures: 2, trackingLast: 4)
                .When(CastingPredicate)
                .WithClock(() => 100L * System.Diagnostics.Stopwatch.Frequency)
                .HalfOpenAfter(TimeSpan.FromMinutes(10));

            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            var cancellation = new OperationCanceledException(cts.Token);
            Func<Task<int>> cancelled = async () =>
            {
                await Task.Yield();
                throw cancellation;
            };

            for (int i = 0; i < 4; i++)
            {
                var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    cushion.ExecuteAsync(cancelled));
                Assert.Same(cancellation, thrown);
                Assert.Equal(CircuitState.Closed, Cushion.GetState(key));
            }

            Assert.Equal(42, await cushion.ExecuteAsync(() => Task.FromResult(42)));
        }
    }
}
