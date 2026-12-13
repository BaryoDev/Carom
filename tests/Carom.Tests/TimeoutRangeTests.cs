using System;
using System.Threading.Tasks;
using Xunit;

namespace Carom.Tests
{
    /// <summary>
    /// The runtime counts a timeout in whole milliseconds and takes at most int.MaxValue of
    /// them. A positive timeout under 1 ms used to be accepted and became a timeout of zero,
    /// which cancelled a fast call about one run in fifteen. A timeout over the limit was
    /// accepted and then failed every call with ArgumentOutOfRangeException from the timer.
    /// Both are rejected where the timeout is set, with the rule AddTimeout already has.
    /// </summary>
    public class TimeoutRangeTests
    {
        private const long TicksPerMillisecond = TimeSpan.TicksPerMillisecond;
        private const long LimitTicks = int.MaxValue * TicksPerMillisecond;

        [Theory]
        [InlineData(1L)]
        [InlineData(5000L)]
        [InlineData(9999L)]
        public void WithTimeout_RejectsLessThanOneMillisecond(long ticks)
        {
            var timeout = TimeSpan.FromTicks(ticks);

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => Bounce.Times(3).WithTimeout(timeout));
            Assert.Equal("timeout", ex.ParamName);
            Assert.StartsWith("Timeout must be at least 1 millisecond", ex.Message);

            var typed = Assert.Throws<ArgumentOutOfRangeException>(() => Bounce<int>.Times(3).WithTimeout(timeout));
            Assert.Equal("timeout", typed.ParamName);
            Assert.StartsWith("Timeout must be at least 1 millisecond", typed.Message);
        }

        [Theory]
        [InlineData(LimitTicks + TicksPerMillisecond)]
        [InlineData(30 * TimeSpan.TicksPerDay)]
        [InlineData(long.MaxValue)]
        public void WithTimeout_RejectsMoreThanIntMaxValueMilliseconds(long ticks)
        {
            var timeout = TimeSpan.FromTicks(ticks);

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => Bounce.Times(3).WithTimeout(timeout));
            Assert.Equal("timeout", ex.ParamName);
            Assert.StartsWith("Timeout cannot exceed int.MaxValue milliseconds", ex.Message);

            var typed = Assert.Throws<ArgumentOutOfRangeException>(() => Bounce<int>.Times(3).WithTimeout(timeout));
            Assert.Equal("timeout", typed.ParamName);
            Assert.StartsWith("Timeout cannot exceed int.MaxValue milliseconds", typed.Message);
        }

        // The edges that stay valid. The fraction of a millisecond is dropped, as the runtime
        // drops it, so int.MaxValue ms plus 9999 ticks is still int.MaxValue ms.
        [Theory]
        [InlineData(TicksPerMillisecond)]
        [InlineData(TicksPerMillisecond + 1)]
        [InlineData(LimitTicks)]
        [InlineData(LimitTicks + 9999)]
        public void WithTimeout_TakesOneMillisecondUpToIntMaxValueMilliseconds(long ticks)
        {
            var timeout = TimeSpan.FromTicks(ticks);

            Assert.Equal(timeout, Bounce.Times(3).WithTimeout(timeout).Timeout);
            Assert.Equal(timeout, Bounce<int>.Times(3).WithTimeout(timeout).Timeout);
        }

        [Fact]
        public async Task ShotAsync_AcceptedLongTimeout_RunsTheAction()
        {
            var bounce = Bounce.Times(0).WithTimeout(TimeSpan.FromTicks(LimitTicks + 9999));

            Assert.Equal(42, await Carom.ShotAsync(() => Task.FromResult(42), bounce));
        }

        [Fact]
        public async Task ShotAsync_TimeoutParameterUnderOneMillisecond_IsRejectedEveryRun()
        {
            // Accepted, it raced the action and won some of the runs, so this loops.
            for (int i = 0; i < 200; i++)
            {
                var started = 0;
                var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                    Carom.ShotAsync(
                        async () => { started++; await Task.Yield(); return 42; },
                        retries: 0,
                        timeout: TimeSpan.FromTicks(5000)));
                Assert.Equal("timeout", ex.ParamName);
                Assert.Equal(0, started);
            }
        }

        [Fact]
        public async Task ShotAsync_VoidOverload_TimeoutParameterUnderOneMillisecond_IsRejectedEveryRun()
        {
            for (int i = 0; i < 200; i++)
            {
                var started = 0;
                var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                    Carom.ShotAsync(
                        async () => { started++; await Task.Yield(); },
                        retries: 0,
                        timeout: TimeSpan.FromTicks(5000)));
                Assert.Equal("timeout", ex.ParamName);
                Assert.Equal(0, started);
            }
        }

        [Fact]
        public async Task ShotAsync_TimeoutParameterOverTheLimit_IsRejectedAsTheTimeoutArgument()
        {
            var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                Carom.ShotAsync(() => Task.FromResult(42), retries: 0, timeout: TimeSpan.MaxValue));
            Assert.Equal("timeout", ex.ParamName);

            var fromVoid = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                Carom.ShotAsync(() => Task.CompletedTask, retries: 0, timeout: TimeSpan.MaxValue));
            Assert.Equal("timeout", fromVoid.ParamName);
        }
    }
}
