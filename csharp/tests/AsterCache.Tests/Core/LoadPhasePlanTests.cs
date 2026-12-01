using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class LoadPhasePlanTests
{
    private const long Block = LoadBoundaries.Block;
    private static readonly LoadPhaseDisk Disk = new(10, 100); // 시크 10 ms, 100 MB/s

    // 파일마다 1 TiB 떨어진 구역에 오프셋 순, 블록 하나가 한 조각
    private static IReadOnlyList<LoadPhaseSegment> Physical(long key) => [new(((key >> 32) << 40) + ((key & 0xFFFFFFFFL) * Block), Block)];

    private static LoadPhaseSetBlock B(int file, long block, double tau = 1) => new(LoadPhaseSet.KeyOf(file, block), 1, tau);

    [Fact]
    public void ChunksJoinBlocksWithinOneMibAndKeepTheEarliestFirstRead()
    {
        // 블록 0, 2 (빈 곳 한 블록), 20 (빈 곳 17 블록 = 1.06 MiB 라 따로), 다른 파일의 블록 0
        List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks([B(0, 20, 7), B(0, 0, 5), B(0, 2, 3), B(1, 0)], Physical);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(3 * Block, chunks[0].Length);
        Assert.Equal(3, chunks[0].TauMinS);
        Assert.Equal([LoadPhaseSet.KeyOf(0, 0), LoadPhaseSet.KeyOf(0, 1), LoadPhaseSet.KeyOf(0, 2)], chunks[0].Keys); // 사이의 빈 곳 블록도 올라감
        Assert.Equal(20 * Block, chunks[1].Start);
        Assert.Equal(Block, chunks[1].Length);
        Assert.Equal(1L << 40, chunks[2].Start);
    }

    [Fact]
    public void ChunksNeverJoinAcrossFilesOrAcrossAPhysicalBreakInsideTheGap()
    {
        // 파일 0 의 끝과 파일 1 의 처음이 물리적으로 이어져 있어도 따로, 같은 파일의 블록 0 과 2 사이가 물리적으로 끊겨 있으면 따로
        IReadOnlyList<LoadPhaseSegment> Layout(long key) => (key >> 32, key & 0xFFFFFFFFL) switch
        {
            (0, 0) => [new(0, Block)],
            (1, 0) => [new(Block, Block)],
            (2, 0) => [new(10 * Block, Block)],
            _ => [new(500 * Block, Block)], // 파일 2 의 블록 2: 사이 블록 한 개 자리가 물리적으로 이어지지 않음
        };

        List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks([B(0, 0), B(1, 0), B(2, 0), B(2, 2)], Layout);

        Assert.Equal(4, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(Block, c.Length));
    }

    [Fact]
    public void AFragmentedBlockIsReadPieceByPieceNotFromItsFirstCluster()
    {
        IReadOnlyList<LoadPhaseSegment> Layout(long key) => (key & 0xFFFFFFFFL) == 1
            ? [new(10 * Block, Block / 2), new(900 * Block, Block / 2)]
            : [new((key & 0xFFFFFFFFL) * Block, Block)];

        List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks([B(0, 0), B(0, 1), B(0, 2)], Layout);

        Assert.Equal(3, chunks.Count); // 조각난 블록은 이웃과 묶이지 않고 조각마다 읽음
        LoadPhaseChunk fragmented = chunks.Single(c => c.Segments.Count == 2);
        Assert.Equal([LoadPhaseSet.KeyOf(0, 1)], fragmented.Keys);
        Assert.Equal(Block, fragmented.Length);
        Assert.Equal((2 * 0.010) + (Block / 100e6), LoadPhasePlanner.DoneTimes([fragmented], Disk, 0)[0], 9); // 조각마다 시크 한 번
    }

    [Fact]
    public void DoneTimesAddOneSeekAndTheTransferPerChunkAndNearSeeksCanBeCheaper()
    {
        List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks([B(0, 0), B(0, 100), B(1, 0)], Physical);

        double[] done = LoadPhasePlanner.DoneTimes(chunks, Disk, 2);

        double each = 0.010 + (Block / 100e6);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(2 + ((i + 1) * each), done[i], 9);
        }

        Assert.Equal(3 * each, LoadPhasePlanner.ModelSeconds(chunks, Disk), 9);
        Assert.Equal(0, LoadPhasePlanner.ModelSeconds([], Disk));

        var near = new LoadPhaseDisk(10, 100, NearSeek: true);
        double nearEach = 0.008 + (Block / 100e6);
        Assert.Equal(each + nearEach + each, LoadPhasePlanner.ModelSeconds(chunks, near), 9); // 같은 파일 안 (6.4 MB 떨어짐) 의 둘째 덩어리만 8 ms
    }

    [Fact]
    public void GapPrefixTakesChunksInFirstReadOrderUntilTheBudgetIsSpentAndReturnsThemInPhysicalOrder()
    {
        List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks([B(0, 0, 9), B(1, 0, 1), B(2, 0, 5), B(3, 0, 2)], Physical);
        double each = 0.010 + (Block / 100e6);

        List<LoadPhaseChunk> picked = LoadPhasePlanner.GapPrefix(chunks, 2.5 * each, Disk);

        Assert.Equal([1L << 40, 3L << 40], picked.Select(c => c.Start)); // 가장 이른 둘 (파일 1, 3) 이 물리 순으로
        Assert.Empty(LoadPhasePlanner.GapPrefix(chunks, 0.5 * each, Disk));
        Assert.Equal(4, LoadPhasePlanner.GapPrefix(chunks, 100, Disk).Count);
    }

    [Fact]
    public void BudgetLimitIsTheSmallerOfTheCapAndAvailableMinusGrowthMinusTheReserve()
    {
        Assert.Equal(2560, LoadPhaseBudget.LimitMib(20_000, 5_000, 2560));
        Assert.Equal(1_976, LoadPhaseBudget.LimitMib(5_000, 2_000, 2560));
        Assert.Equal(0, LoadPhaseBudget.LimitMib(1_500, 2_000, 2560));
        Assert.True(LoadPhaseBudget.CanRead(2_000, 560, 2560));
        Assert.False(LoadPhaseBudget.CanRead(2_000, 561, 2560));
    }

    [Fact]
    public void GameGrowthIsTheMedianOfPastPeaksMinusTheCurrentWorkingSetOrFortyPercentWithoutRecords()
    {
        Assert.Equal(4_000, LoadPhaseBudget.GameGrowthMib([12_000, 10_000, 14_000], 8_000, 32_000));
        Assert.Equal(3_000, LoadPhaseBudget.GameGrowthMib([12_000, 10_000], 8_000, 32_000)); // 짝수 개는 가운데 둘의 평균 11,000
        Assert.Equal(0, LoadPhaseBudget.GameGrowthMib([12_000], 13_000, 32_000));
        Assert.Equal(12_800, LoadPhaseBudget.GameGrowthMib([], 8_000, 32_000));
    }
}
