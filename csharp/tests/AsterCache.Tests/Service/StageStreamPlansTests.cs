using AsterCache.Core.Prefetch;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 스트림이 읽을 목록을 묶음 크기로 자르는 순수 함수.
public sealed class StageStreamPlansTests
{
    private const long Mib = 1L << 20;

    [Fact]
    public void SplitCutsBigOpsIntoPiecesInOrderWithoutChangingTheBytesAndLeavesSmallOnesAlone()
    {
        ReadOp big = new("big.bin", 100, 80 * Mib);
        ReadOp small = new("small.bin", 0, 5 * Mib);

        List<ReadOp> pieces = StageStreamPlans.Split([small, big]);

        Assert.Equal([small, new ReadOp("big.bin", 100, 32 * Mib), new ReadOp("big.bin", 100 + 32 * Mib, 32 * Mib), new ReadOp("big.bin", 100 + 64 * Mib, 16 * Mib)], pieces);
        Assert.All(pieces, piece => Assert.True(piece.Length <= StageStreamPlans.PieceBytes));
    }
}
