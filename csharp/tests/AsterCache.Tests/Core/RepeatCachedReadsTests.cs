using AsterCache.Core.Json;
using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Core;

/// 이전 플레이에서 캐시를 거친 읽기로 되풀이해 읽힌 범위: 기록 읽기 (되풀이 페이지 판정), 여러 플레이 합치기·순위·상한, 보관 파일, 계획 파일 항목.
public sealed class RepeatCachedReadsTests : IDisposable
{
    private const long Block = LoadBoundaries.Block;
    private const long Tick0 = 5_000_000_000;
    private const long DiskBase = 1_000_000;
    private const string GamePath = @"D:\Games\a.bin";
    private static readonly DateTimeOffset First = new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly string _series;

    public RepeatCachedReadsTests()
    {
        _series = _dir.Combine("play_series");
        Directory.CreateDirectory(_series);
    }

    public void Dispose() => _dir.Dispose();

    private static DateTimeOffset Start(int play) => First.AddHours(play);

    private static long TickAt(double seconds) => Tick0 + (long)(seconds * System.Diagnostics.Stopwatch.Frequency);

    private static PerReadDiskRead Read(double seconds, long fileOffset, uint latencyUs = 100, uint length = 4096, uint irp = 0x02, ReadProcessAttribution who = ReadProcessAttribution.GameTree) =>
        new(TickAt(seconds), DiskBase + fileOffset, 1, length, latencyUs, irp, who);

    private static IoReadLayout Layout(long size = 8 * Block) =>
        new([new IoSummaryFile(GamePath, false, 9, size, 777, 888)], [new IoReadLayoutRange(1, DiskBase, 0, 1 << 20, 0)]);

    private List<RepeatCachedPlay> Learn(IReadOnlyList<PerReadDiskRead> reads, Func<string, long, long, long, bool>? service = null)
    {
        DateTimeOffset start = Start(1);
        string path = Path.Combine(_series, $"Foo_{start.ToLocalTime():yyyyMMdd-HHmmss}.reads.bin");
        var snapshot = new PerReadDiskReadSnapshot(start, start.AddSeconds(400), reads, 0);
        Assert.True(PerReadDiskReadLogStore.StageForPlay(path, snapshot, Guid.NewGuid().ToString("N"), new PlayOrigin(start, Tick0), [@"D:\Games"], Layout(), 0, service, CancellationToken.None));
        var wait = new LoadPhaseWaitLogs();
        _ = LoadPhaseReader.ReadDiskLogs(_series, "Foo", new LoadPhasePaths(), [], null, null, wait);
        return wait.Repeat;
    }

    [Fact]
    public void OnlyPagesReadAgainThroughTheFileCacheCountAndTheSecondReadsLatencyIsTheWaitScore()
    {
        List<RepeatCachedPlay> plays = Learn(
        [
            Read(1, 0, latencyUs: 50, length: 16384), Read(2, 0, latencyUs: 400, length: 16384), // 블록 0: 되풀이 페이지 4개, 대기는 두 번째 읽기의 지연
            Read(1, Block, length: 4096), Read(2, Block, latencyUs: 700), // 블록 1: 되풀이 페이지 1개뿐이라 기준 (4개) 미달
            Read(1, 2 * Block, irp: 0x01, length: 16384), Read(2, 2 * Block, irp: 0x01, length: 16384), // 캐시 없는 직접 읽기: 파일 캐시로 줄일 수 없음
            Read(1, 3 * Block, length: 16384), Read(2, 3 * Block + 4096, length: 16384), // 겹친 페이지가 3개
            Read(1, 4 * Block, length: 16384, who: ReadProcessAttribution.Other), Read(2, 4 * Block, latencyUs: 80, length: 16384, who: ReadProcessAttribution.Other), // 캐시 관리자가 낸 읽기도 셈
            Read(1, 5 * Block, length: 16384), Read(2, 5 * Block, length: 16384, who: ReadProcessAttribution.Unknown), // 프로세스를 모르는 행은 뺌
            Read(1, 6 * Block, length: 16384), Read(2, 6 * Block + 4096, length: 4096), // 서비스 자신의 읽기와 겹침
        ], service: (_, offset, _, _) => offset == (6 * Block) + 4096);

        RepeatCachedPlay play = Assert.Single(plays);

        Assert.Equal([0L, 4L], play.Blocks.Select(block => block.Block));
        Assert.Equal(4, play.Blocks[0].RepeatedPages);
        Assert.Equal(400, play.Blocks[0].WaitUs);
        Assert.Equal(80, play.Blocks[1].WaitUs);
        Assert.Equal(new RepeatCachedFile(9, 8 * Block, 777, 888), play.Files[GamePath]);
    }

    private static RepeatCachedPlay PlayOf(int number, string path, RepeatCachedFile file, params (long Block, double Wait)[] blocks) =>
        new($"s{number}", Start(number), new Dictionary<string, RepeatCachedFile> { [path] = file }, [.. blocks.Select(block => new RepeatCachedBlock(path, block.Block, 4, block.Wait))]);

    private static readonly RepeatCachedFile Gen = new(9, 8 * Block, 777, 888);

    [Fact]
    public void BlocksAreRankedByWaitThenByPlaysAndCutAtTheByteCapAndOnlyTheNewestPlaysCount()
    {
        RepeatCachedPlay[] plays =
        [
            PlayOf(1, GamePath, Gen, (0, 100), (1, 900), (2, 300)),
            PlayOf(2, GamePath, Gen, (0, 100), (2, 300)),
            PlayOf(3, GamePath, Gen, (2, 50)),
        ];

        RepeatCachedList all = RepeatCachedMerger.Merge(plays, (_, _) => true);
        Assert.Equal([1L, 2L, 0L], all.Blocks.Select(block => block.Block)); // 대기 합 900, 650, 200
        Assert.Equal([1, 3, 2], all.Blocks.Select(block => block.Plays));
        Assert.Equal(3, all.Plays);

        RepeatCachedList capped = RepeatCachedMerger.Merge(plays, (_, _) => true, capBytes: 2 * Block);
        Assert.Equal([1L, 2L], capped.Blocks.Select(block => block.Block));
        Assert.Equal(2 * Block, capped.Bytes);

        RepeatCachedList newest = RepeatCachedMerger.Merge(plays, (_, _) => true, maxPlays: 1);
        Assert.Equal([2L], newest.Blocks.Select(block => block.Block));
    }

    [Fact]
    public void AFileThatChangedBetweenPlaysOrIsRejectedByTheCallerLeavesNoBlocks()
    {
        RepeatCachedPlay[] plays =
        [
            PlayOf(1, GamePath, Gen with { MTimeTicks = 1 }, (0, 500)), // 오래된 플레이의 파일 세대가 다름
            PlayOf(2, GamePath, Gen, (0, 100), (1, 100)),
            PlayOf(3, @"D:\Games\sparse.bin", Gen, (0, 100)),
        ];

        RepeatCachedList list = RepeatCachedMerger.Merge(plays, (path, _) => !path.Contains("sparse", StringComparison.Ordinal));

        Assert.All(list.Blocks, block => Assert.Equal(GamePath, block.Path));
        Assert.Equal(100, list.Blocks.Single(block => block.Block == 0).WaitUs);
        Assert.Empty(RepeatCachedMerger.Merge([], (_, _) => true).Blocks);
    }

    [Fact]
    public void TheStoredListRoundTripsAndAnUnknownVersionOrBrokenFileReadsAsNothing()
    {
        RepeatCachedList list = RepeatCachedMerger.Merge([PlayOf(1, GamePath, Gen, (0, 100), (3, 900))], (_, _) => true);
        string path = _dir.Combine("Foo.trace.json" + RepeatCachedStore.Suffix);

        RepeatCachedStore.Write(path, list, DateTimeOffset.UnixEpoch);
        RepeatCachedList? read = RepeatCachedStore.Read(path);

        Assert.NotNull(read);
        Assert.Equal(list.Blocks, read.Blocks);
        Assert.Equal(Gen, read.Files[GamePath]);

        File.WriteAllText(path, File.ReadAllText(path).Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal));
        Assert.Null(RepeatCachedStore.Read(path));
        File.WriteAllText(path, "{ broken");
        Assert.Null(RepeatCachedStore.Read(path));
        Assert.Null(RepeatCachedStore.Read(_dir.Combine("missing.json")));
    }

    private static ResidentPlanGameInput Game(RepeatCachedList? list, IReadOnlyDictionary<string, string?>? exclusions = null) =>
        new("g", ["a.exe"], [], [], @"D:\Games", [@"D:\Games"], "D:", [0], null, null, null, true, null, new Dictionary<string, string?>(), 1 << 30, 1 << 30,
            RepeatReads: list, RepeatExclusions: exclusions);

    [Fact]
    public void ThePlanItemKeepsRankOrderAsGradesMergesNeighboursAndLeavesOutChangedSparseOrExcludedFiles()
    {
        RepeatCachedList list = RepeatCachedMerger.Merge(
        [
            PlayOf(1, GamePath, Gen, (0, 900), (1, 800), (4, 100)),
            PlayOf(1, @"D:\Games\sparse.bin", Gen, (0, 700)),
            PlayOf(1, @"D:\Games\changed.bin", Gen, (0, 600)),
            PlayOf(1, @"D:\Games\volatile.bin", Gen, (0, 500)),
        ], (_, _) => true);
        var exclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [GamePath] = null,
            [@"D:\Games\sparse.bin"] = null,
            [@"D:\Games\changed.bin"] = null,
            [@"D:\Games\volatile.bin"] = "volatile",
        };
        ResidentPlanFileInfo? Info(string path) => path switch
        {
            GamePath => new ResidentPlanFileInfo(9, 8 * Block, 777, 100, 0),
            @"D:\Games\sparse.bin" => new ResidentPlanFileInfo(9, 8 * Block, 777, 100, 0x200),
            @"D:\Games\changed.bin" => new ResidentPlanFileInfo(9, 8 * Block, 778, 100, 0),
            _ => new ResidentPlanFileInfo(9, 8 * Block, 777, 100, 0),
        };

        JObject? item = ResidentPlanBuilder.BuildRepeatOnly(Game(list, exclusions), Info, null, null);

        Assert.NotNull(item);
        var files = Assert.IsType<List<object?>>(item["files"]);
        Assert.Equal(GamePath, Assert.IsType<JObject>(files.Single())["path"]);
        var ranges = Assert.IsType<List<object?>>(item["ranges"]).Cast<List<object?>>().ToList();
        Assert.Equal(3, ranges.Count); // 이웃한 블록 0·1 도 등급이 다르면 합쳐지지 않음
        Assert.Equal(0L, ranges[0][1]);
        Assert.Equal(Block, ranges[0][2]);
        Assert.True((long)ranges[0][3]! >= (long)ranges[1][3]!, "앞선 순위가 높은 등급");
        Assert.Equal(Block, ranges[1][1]);
        Assert.Equal(4 * Block, ranges[2][1]);
        Assert.Null(ResidentPlanBuilder.BuildRepeatOnly(Game(null), Info, null, null));
        Assert.Null(ResidentPlanBuilder.BuildRepeatOnly(Game(list, exclusions), Info, null, () => true)); // 등록 게임이 실행 중이면 만들지 않음
    }
}
