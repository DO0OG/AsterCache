using AsterCache.Core.Prefetch;
using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Core;

/// 대기 시간 순위로 고른 블록을 범위로 묶고, 범위 수가 상한을 넘으면 작은 틈부터 메워 합치는 규칙.
public sealed class WaitRankedRangeFitTests
{
    private const long Block = LoadBoundaries.Block;
    private const string A = "D:/game/a.pak";
    private const string B = "D:/game/b.pak";

    private static (string Path, long Block, long Length, double Score) At(string path, long block, double score = 10) => (path, block, Block, score);

    // 블록 번호 목록으로 만든 선택: 번호가 이어지면 하나의 범위로 묶임
    private static (string Path, long Block, long Length, double Score)[] Pick(string path, params long[] blocks) => [.. blocks.Select(block => At(path, block))];

    [Fact]
    public void InsideTheLimitNoGapIsFilledAndContiguousBlocksFormOneRange()
    {
        var ranges = WaitRankedRangeFit.Merge(Pick(A, 0, 1, 2, 5, 9), 3, WaitRankedRangeFit.MaxGapBytes * 100);

        Assert.Equal([(0L, 3 * Block), (5 * Block, Block), (9 * Block, Block)], ranges.Select(range => (range.Range.Offset, range.Range.Length)));
    }

    [Fact]
    public void OverTheLimitTheSmallestGapsAreFilledFirstAndOnlyAsManyAsNeeded()
    {
        // 틈: 블록 1 개 (0 과 2 사이), 3 개 (2 와 6 사이), 2 개 (6 과 9 사이): 범위 4 개를 2 개로 줄이려면 작은 두 틈을 메우고 가장 큰 틈은 남음
        var ranges = WaitRankedRangeFit.Merge(Pick(A, 0, 2, 6, 9), 2, 10 * Block);

        Assert.Equal([(0L, 3 * Block), (6 * Block, 4 * Block)], ranges.Select(range => (range.Range.Offset, range.Range.Length)));
    }

    [Fact]
    public void AGapLargerThanTheMaximumIsNeverFilledAndRangesOfOtherFilesAreNeverJoined()
    {
        var ranges = WaitRankedRangeFit.Merge([.. Pick(A, 0, 4), .. Pick(B, 5, 6, 20)], 1, 2 * Block);

        // a.pak 의 틈 (블록 3 개) 과 b.pak 의 틈 (블록 13 개) 은 최대 크기를 넘고, a.pak 의 마지막과 b.pak 의 처음은 다른 파일이라 합치지 않음
        Assert.Equal([(A, 0L, Block), (A, 4 * Block, Block), (B, 5 * Block, 2 * Block), (B, 20 * Block, Block)], ranges.Select(range => (range.Range.Path, range.Range.Offset, range.Range.Length)));
    }

    [Fact]
    public void AMergedRangeScoresTheBlockScoreSumOverItsLengthIncludingTheGapAndTheResultIsDeterministic()
    {
        (string Path, long Block, long Length, double Score)[] picked = [At(A, 0, 8), At(A, 2, 4), At(A, 4, 6), At(A, 6, 2)]; // 틈의 크기가 모두 같아 앞의 쌍부터 합침

        var first = WaitRankedRangeFit.Merge(picked, 3, Block);
        var again = WaitRankedRangeFit.Merge(picked, 3, Block);

        Assert.Equal(first, again);
        Assert.Equal([(0L, 3 * Block), (4 * Block, Block), (6 * Block, Block)], first.Select(range => (range.Range.Offset, range.Range.Length)));
        Assert.Equal(12d / (3 * Block), first[0].Score, 12);
    }

    [Fact]
    public void ALongRangeThatCrossesAGradeBoundaryGetsOneGradeForItsWholeLength()
    {
        long tier = LoadPhaseWaitRank.TopTierBytes;
        var input = new List<(ReadRange Range, int Grade, double Score)>
        {
            (new(A, 0, 4 * tier), 0, 9), // 점수가 가장 높고 등급 7 의 경계 (512 MiB) 를 가로지름: 범위 전체가 등급 7
            (new(B, 0, tier), 0, 5), // 앞에서 2 GiB 를 채운 뒤라 등급 1 (2 GiB 경계)
        };

        List<(ReadRange Range, int Grade, double Score)> regraded = WaitRankedRangeFit.Regrade(input);

        Assert.Equal([LoadPhaseWaitRank.TopGrade, LoadPhaseWaitRank.LowGrade], regraded.Select(range => range.Grade));
        Assert.Equal(input.Select(range => range.Range), regraded.Select(range => range.Range)); // 범위를 쪼개지 않음
    }

    [Fact]
    public void CoveredCountsOnlyTheSelectedBlocksInsideTheFinalRangesAndTheFilledGapBytes()
    {
        (string Path, long Block, long Length, double Score)[] picked = [At(A, 0, 8), At(A, 2, 4), At(A, 9, 1), At(B, 0, 2)];
        var ranges = new List<(ReadRange Range, int Grade, double Score)> { (new(A, 0, 3 * Block), 0, 1), (new(B, 0, Block), 0, 1) }; // a.pak 의 블록 9 는 최종 범위에 없음

        (long blocks, long blockBytes, double score, long gapBytes) = WaitRankedRangeFit.Covered(picked, ranges);

        Assert.Equal((3L, 3 * Block, 14d, Block), (blocks, blockBytes, score, gapBytes)); // 틈은 a.pak 의 블록 1
    }

    [Fact]
    public void ACancelRequestStopsMergingAndRegrading()
    {
        _ = Assert.Throws<OperationCanceledException>(() => WaitRankedRangeFit.Merge(Pick(A, 0, 2, 4), 1, Block, () => true));
        _ = Assert.Throws<OperationCanceledException>(() => WaitRankedRangeFit.Regrade([(new ReadRange(A, 0, Block), 0, 1d)], () => true));
    }

    [Fact]
    public void RegradeGivesTheHighestScoresTheTopGradeUntilTheTierBytesAreFilled()
    {
        long tier = LoadPhaseWaitRank.TopTierBytes;
        var input = new List<(ReadRange Range, int Grade, double Score)>
        {
            (new(A, 0, tier), 0, 1), // 점수가 가장 낮음
            (new(A, tier, tier), 0, 9),
            (new(B, 0, tier), 0, 5),
            (new(B, tier, tier * 8), 0, 3),
        };

        List<int> grades = [.. WaitRankedRangeFit.Regrade(input).Select(range => range.Grade)];

        Assert.Equal([LoadPhaseWaitRank.LowGrade, LoadPhaseWaitRank.TopGrade, LoadPhaseWaitRank.MidGrade, LoadPhaseWaitRank.MidGrade], grades); // 점수 순 누적 크기: 0, 1 tier, 2 tier, 10 tier
    }
}
