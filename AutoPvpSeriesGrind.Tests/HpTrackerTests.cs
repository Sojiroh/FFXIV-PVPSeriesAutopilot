using AutoPvpSeriesGrind.Core.LimitBreak;
using Xunit;

namespace AutoPvpSeriesGrind.Tests;

public sealed class HpTrackerTests
{
    private const ulong Enemy = 1;
    private const long TickMs = 33;

    [Fact]
    public void SteadyLethalDropStaysDoomedAsTheWindowSlides()
    {
        var tracker = new HpTracker();
        for (var now = 0L; now <= 3000; now += TickMs)
        {
            // Exponential loss keeps the target about 600 ms from death at every sample.
            var hp = (uint)(1_000_000_000 * Math.Exp(-now / 600.0));
            tracker.Sample(Enemy, hp, now);
            if (now >= 250)
            {
                Assert.True(tracker.IsDoomed(Enemy, hp), $"not doomed at {now} ms");
            }
        }
    }

    [Fact]
    public void TargetThatStopsLosingHpIsClearedOnceTheDropLeavesTheWindow()
    {
        var tracker = new HpTracker();
        var hp = 40_000u;
        var now = 0L;
        for (; now <= 1000; now += TickMs)
        {
            hp = (uint)(40_000 - 20 * now);
            tracker.Sample(Enemy, hp, now);
        }

        Assert.True(tracker.IsDoomed(Enemy, hp));

        for (; now <= 2200; now += TickMs)
        {
            tracker.Sample(Enemy, hp, now);
        }

        Assert.False(tracker.IsDoomed(Enemy, hp));
    }

    [Fact]
    public void StableTargetIsNeverDoomed()
    {
        var tracker = new HpTracker();
        for (var now = 0L; now <= 3000; now += TickMs)
        {
            tracker.Sample(Enemy, 5_000, now);
            Assert.False(tracker.IsDoomed(Enemy, 5_000));
        }
    }

    [Fact]
    public void LossAcrossALongGapIsNotReadAsARate()
    {
        var tracker = new HpTracker();
        tracker.Sample(Enemy, 50_000, 0);
        tracker.Sample(Enemy, 1_000, 5_000);
        tracker.Sample(Enemy, 1_000, 5_300);

        Assert.False(tracker.IsDoomed(Enemy, 1_000));
    }
}
