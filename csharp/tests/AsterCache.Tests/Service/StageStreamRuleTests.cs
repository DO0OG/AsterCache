using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class StageStreamRuleTests
{
    [Fact]
    public void MemoryBoundariesAreDeterministic()
    {
        Assert.False(StageStreamRule.MemoryStop(4160, 4096, 64L << 20));
        Assert.True(StageStreamRule.MemoryStop(4159, 4096, 64L << 20));
        Assert.True(StageStreamRule.MemoryStop(4096, 4096, 1));
    }
}
