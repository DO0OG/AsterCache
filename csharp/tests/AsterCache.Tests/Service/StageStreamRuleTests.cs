using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class StageStreamRuleTests
{
    [Fact]
    public void PriorityStartsLowRaisesOnlyAfterQuietLongEnoughAndDropsAtOnceWhenBusyAgain()
    {
        DateTimeOffset t = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        (bool low, DateTimeOffset? quiet) = StageStreamRule.NextPriority(true, null, false, t);
        Assert.True(low); // 조용해진 지 얼마 안 됨
        Assert.Equal(t, quiet);

        (low, quiet) = StageStreamRule.NextPriority(low, quiet, false, t + StageStreamRule.QuietToRaise - TimeSpan.FromMilliseconds(1));
        Assert.True(low);

        (low, quiet) = StageStreamRule.NextPriority(low, quiet, false, t + StageStreamRule.QuietToRaise);
        Assert.False(low);

        (low, quiet) = StageStreamRule.NextPriority(low, quiet, false, t + TimeSpan.FromMinutes(1));
        Assert.False(low); // 계속 조용하면 보통 유지

        (low, quiet) = StageStreamRule.NextPriority(low, quiet, true, t + TimeSpan.FromMinutes(2));
        Assert.True(low);
        Assert.Null(quiet);

        (low, _) = StageStreamRule.NextPriority(low, quiet, false, t + TimeSpan.FromMinutes(2));
        Assert.True(low); // 다시 조용해진 시각부터 새로 셈
    }

    [Fact]
    public void YieldAndMemoryBoundariesAreDeterministic()
    {
        Assert.False(StageStreamRule.WantLow(4L << 20, 1.1));
        Assert.True(StageStreamRule.WantLow(8L << 20, 2));
        Assert.False(StageStreamRule.WantLow(8L << 20, 0));
        Assert.False(StageStreamRule.MemoryStop(4160, 4096, 64L << 20));
        Assert.True(StageStreamRule.MemoryStop(4159, 4096, 64L << 20));
        Assert.True(StageStreamRule.MemoryStop(4096, 4096, 1));
    }
}
