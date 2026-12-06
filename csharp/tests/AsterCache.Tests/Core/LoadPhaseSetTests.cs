using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class LoadPhaseSetTests
{
    private const long Mib = 1 << 20;

    private static PlaySecond Sec(double t, bool loading, double readMib = 0) => new(t, readMib * Mib, 10_000, 1_000, loading);

    private static IReadOnlyDictionary<long, float> Play(params (long Block, float T)[] blocks) =>
        blocks.ToDictionary(b => LoadPhaseSet.KeyOf(0, b.Block), b => b.T);

    // 0..299 초, 로딩은 [0,24] [39,158] [200,250], 31 초부터 매초 20 MiB 를 읽음
    private static List<PlaySecond> Series() =>
        [.. Enumerable.Range(0, 300).Select(t => Sec(t, t <= 24 || t is >= 39 and <= 158 || t is >= 200 and <= 250, t >= 31 ? 20 : 0))];

    private const string IdlePath = "D:\\g\\cache1.xpakdata";

    // 플레이 하나: 추적 당시 IdlePath 의 파일 ID 는 reference, 구간 하나에서 읽힌 블록은 (블록 번호, 읽기 지연 합)
    private static LoadPhasePlayRecord IdlePlay(int run, ulong reference, params (long Block, long LatencyUs)[] blocks)
    {
        var phase = new LoadPhaseRecord(run, 1, "game.exe");
        phase.IdleBlocks[IdlePath] = blocks.ToDictionary(b => b.Block, b => b.LatencyUs);
        return new LoadPhasePlayRecord(run, $"s{run}", DateTimeOffset.UnixEpoch.AddHours(run), [phase], new HashSet<string>())
        {
            TraceFiles = new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase) { [IdlePath] = new IoSummaryFile(IdlePath, false, reference, 100, 1) },
        };
    }

    [Fact]
    public void IdleBlocksNeedTwoPlaysOfTheSameFileAndSortByPlayCountThenLatencyThenPlace()
    {
        LoadPhasePlayRecord[] plays = [IdlePlay(1, 7, (1, 10), (2, 5), (3, 5)), IdlePlay(2, 7, (1, 10), (2, 50), (4, 99)), IdlePlay(3, 7, (1, 1), (3, 5))];

        List<LoadPhaseIdleBlock> selected = LoadPhaseSet.SelectIdleBlocks(plays, _ => 7UL, 100);

        // 블록 4 는 한 플레이뿐이라 빠짐. 1 은 세 번, 3 은 두 번 (지연 합 10), 2 는 두 번 (지연 합 55)
        Assert.Equal([(1L, 3, 21L), (2L, 2, 55L), (3L, 2, 10L)], selected.Select(block => (block.Block, block.Plays, block.LatencyUs)));
        Assert.Equal([(1L, 3, 21L)], LoadPhaseSet.SelectIdleBlocks(plays, _ => 7UL, 1).Select(block => (block.Block, block.Plays, block.LatencyUs))); // 상한
    }

    [Fact]
    public void IdleBlocksIgnoreAPlayWhoseTracedFileIsNotTheCurrentOneAndFilesTheCallerDoesNotAllow()
    {
        // 플레이 2 가 읽은 파일의 ID 는 지금 파일과 다름 (그 사이 새로 만들어짐): 그 플레이는 세지 않아 한 번만 나온 블록이 됨
        LoadPhasePlayRecord[] plays = [IdlePlay(1, 7, (1, 1)), IdlePlay(2, 8, (1, 1)), IdlePlay(3, 7, (2, 1))];
        Assert.Empty(LoadPhaseSet.SelectIdleBlocks(plays, _ => 7UL, 100));
        Assert.Empty(LoadPhaseSet.SelectIdleBlocks(plays, _ => null, 100)); // 지금 ID 를 알 수 없음
        Assert.Empty(LoadPhaseSet.SelectIdleBlocks([IdlePlay(1, 0, (1, 1)), IdlePlay(2, 0, (1, 1))], _ => 0UL, 100)); // 추적 당시 ID 를 모름

        LoadPhasePlayRecord[] repeated = [IdlePlay(1, 7, (1, 1)), IdlePlay(2, 7, (1, 1))];
        Assert.Single(LoadPhaseSet.SelectIdleBlocks(repeated, _ => 7UL, 100));
        Assert.Empty(LoadPhaseSet.SelectIdleBlocks(repeated, _ => 7UL, 100, eligible: _ => false));
    }

    [Fact]
    public void IdleBlocksLookAtTheLastEightPlaysOnly()
    {
        // 블록 5 는 가장 오래된 두 플레이에만 있고 플레이는 열 개: 최근 여덟 플레이 (3~10) 에는 나오지 않음
        LoadPhasePlayRecord[] plays = [.. Enumerable.Range(1, 10).Select(run => IdlePlay(run, 7, run <= 2 ? [(5L, 1L)] : [(6L, 1L)]))];

        Assert.Equal([6L], LoadPhaseSet.SelectIdleBlocks(plays, _ => 7UL, 100).Select(block => block.Block));
    }

    [Fact]
    public void SplitEndsAtTheLastLoadingStartedWithinTheWindowAndFindsTheBulkReadStart()
    {
        LoadPhaseSpan span = LoadPhaseSet.Split(Series(), 0)!;

        Assert.Equal(0, span.StartS);
        Assert.Equal(158, span.WindowS); // 200 초에 시작한 로딩은 180 초 창 밖
        Assert.Equal(34, span.GapS); // 31~34 초 네 번 × 20 MiB = 80 MiB 가 5초 창에 처음 닿는 초
    }

    [Fact]
    public void SplitCountsFromTheExecutableStartEvenWhenTheLoadingStartedEarlier()
    {
        // 로딩 판정은 100 초에 시작했고 실행 파일은 105 초에 뜸. 99 초의 500 MiB 와 로딩 안이어도 실행 파일 앞의 읽기는 세지 않음
        List<PlaySecond> secs = [.. Enumerable.Range(0, 400).Select(t => Sec(t, t is >= 100 and <= 260, t == 99 ? 500 : t == 103 ? 500 : t >= 108 ? 30 : 0))];

        LoadPhaseSpan span = LoadPhaseSet.Split(secs, 105)!;

        Assert.Equal(105, span.StartS);
        Assert.Equal(155, span.WindowS); // 구간은 실행 파일 시각부터 로딩이 끝나는 260 초까지
        Assert.Equal(5, span.GapS); // 108~110 초에 90 MiB, 실행 파일 시각 105 초 기준
    }

    [Fact]
    public void SplitMeasuresTheBulkReadWindowInRecordedSecondsNotRows()
    {
        // 30, 31, 40, 41 초에 30 MiB 씩: 행 다섯 개로 재면 120 MiB 지만 5초 창에는 60 MiB 뿐
        List<PlaySecond> secs = [.. Enumerable.Range(0, 61).Where(t => t is < 32 or > 39).Select(t => Sec(t, true, t is 30 or 31 or 40 or 41 ? 30 : 0))];

        Assert.Null(LoadPhaseSet.Split(secs, 0)!.GapS);
    }

    [Fact]
    public void SplitFindsNoPhaseWhenNoLoadingNearThePointOrTheBulkReadIsTooLate()
    {
        Assert.Null(LoadPhaseSet.Split(Series(), 300)); // 이 시각 이후 로딩 없음
        Assert.Null(LoadPhaseSet.Split([.. Enumerable.Range(0, 400).Select(t => Sec(t, t is >= 200 and <= 250))], 50)); // 90 초 넘게 뒤에 시작
        List<PlaySecond> late = [.. Enumerable.Range(0, 300).Select(t => Sec(t, t <= 200, t >= 130 ? 40 : 0))];
        Assert.Null(LoadPhaseSet.Split(late, 0)!.GapS); // 큰 읽기가 120 초 뒤
    }

    [Fact]
    public void TheFrequencyRuleFillsSingleSightingsAfterTheRepeatedBlocksAndReadsAllEightPlays()
    {
        var history = new List<IReadOnlyDictionary<long, float>> { Play((1, 1), (2, 1)), Play((1, 2), (3, 1)), Play((1, 3)) };

        List<LoadPhaseSetBlock> set = LoadPhaseSet.Select(history, 100, LoadPhaseSetRule.FillByFrequency);

        Assert.Equal([1L, 3L, 2L], set.Select(b => b.Key)); // 여러 번 나온 것이 먼저, 한 번만 나온 것은 최근 플레이의 것이 먼저
        Assert.Equal([3, 1, 1], set.Select(b => b.Appearances));
        var eight = Enumerable.Range(0, 8).Select(i => i == 0 ? Play((1, 1), (9, 1)) : Play((1, 1))).ToList();
        Assert.Contains(9L, LoadPhaseSet.Select(eight, 100, LoadPhaseSetRule.FillByFrequency).Select(b => b.Key)); // 가장 오래된 여덟째 플레이도 씀
        Assert.Equal(2, LoadPhaseSet.Select(history, 2, LoadPhaseSetRule.FillByFrequency).Count); // 상한
        Assert.DoesNotContain(9L, LoadPhaseSet.Select(eight, 100, LoadPhaseSetRule.Default).Select(b => b.Key)); // 지금 규칙은 그대로 (최근 다섯 플레이, 두 번 이상)
    }

    [Fact]
    public void SelectKeepsBlocksSeenTwiceAndDropsSingleSightings()
    {
        var history = new List<IReadOnlyDictionary<long, float>> { Play((1, 1), (2, 1)), Play((1, 2), (3, 1)), Play((1, 3)) };

        List<LoadPhaseSetBlock> set = LoadPhaseSet.Select(history, 100, LoadPhaseSetRule.Default);

        Assert.Equal([LoadPhaseSet.KeyOf(0, 1)], set.Select(b => b.Key));
        Assert.Equal(1, set[0].Score);
        Assert.Equal(2, set[0].TauS); // 처음 읽힌 초의 중앙값
    }

    [Fact]
    public void SelectWithOnePlayTakesEverythingItRead()
    {
        List<LoadPhaseSetBlock> set = LoadPhaseSet.Select([Play((1, 1), (2, 1))], 100, LoadPhaseSetRule.Default);

        Assert.Equal(2, set.Count);
    }

    [Fact]
    public void SelectWeighsRecentPlaysMoreAndOnlyTheLastFiveCount()
    {
        // 가장 오래된 두 플레이에만 나온 블록 5: 점수 (0.4096 + 0.512) / 3.4616 = 0.266 < 0.35
        var five = new List<IReadOnlyDictionary<long, float>> { Play((5, 1)), Play((5, 1)), Play((2, 1)), Play((3, 1)), Play((4, 1)) };
        Assert.DoesNotContain(LoadPhaseSet.KeyOf(0, 5), LoadPhaseSet.Select(five, 100, LoadPhaseSetRule.Default).Select(b => b.Key));
        Assert.Contains(LoadPhaseSet.KeyOf(0, 5), LoadPhaseSet.Select(five, 100, LoadPhaseSetRule.Plain2).Select(b => b.Key)); // 가중 없이 두 번이면 듦

        // 여섯 번째로 오래된 플레이는 보지 않음: 블록 7 은 가장 오래된 두 플레이에 있어도 앞의 한 플레이가 잘려 한 번만 셈
        var six = new List<IReadOnlyDictionary<long, float>> { Play((7, 1)), Play((7, 1)), Play((2, 1)), Play((3, 1)), Play((4, 1)), Play((6, 1)) };
        Assert.DoesNotContain(LoadPhaseSet.KeyOf(0, 7), LoadPhaseSet.Select(six, 100, LoadPhaseSetRule.Plain2).Select(b => b.Key));
    }

    [Fact]
    public void SelectOrdersByScoreThenFirstReadTimeAndCuts()
    {
        var history = new List<IReadOnlyDictionary<long, float>>
        {
            Play((1, 9), (2, 5), (3, 1), (4, 1)),
            Play((1, 9), (2, 5), (3, 1)),
            Play((1, 9), (2, 5)),
        };

        List<LoadPhaseSetBlock> set = LoadPhaseSet.Select(history, 100, LoadPhaseSetRule.Default);

        Assert.Equal([2L, 1, 3], set.Select(b => b.Key & 0xFFFFFFFFL).ToArray()); // 점수 같은 1·2 는 처음 읽힌 초가 이른 2 가 먼저, 점수 낮은 3 이 뒤
        Assert.Equal(2, LoadPhaseSet.Select(history, 2, LoadPhaseSetRule.Default).Count); // 상한
        Assert.Empty(LoadPhaseSet.Select(history, 0, LoadPhaseSetRule.Default));
    }

    [Fact]
    public void CapBlocksIsTheSmallerOfTwoAndAHalfGibAndEightPercentOfMemory()
    {
        Assert.Equal(2560L * 16, LoadPhaseRules.CapBlocks(64 * 1024)); // 64 GiB 의 8% 는 상한 2,560 MiB 보다 큼
        Assert.Equal(1280, LoadPhaseRules.CapBlocks(1000)); // 80 MiB
    }

    [Fact]
    public void MatchSelectionRequiresTwoDistinctCoveredSessionsAndRanksFrequencyThenRecency()
    {
        const long blockBytes = LoadBoundaries.Block;
        string[] paths = [@"D:\game\a.bin"];
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase)
        {
            [paths[0]] = new LoadRefillFileStat(8 * blockBytes, 0),
        };
        LoadPhasePlayRecord Play(int run, string session, int hour, params long[] blocks)
        {
            var need = new Dictionary<long, float>();
            foreach (long block in blocks)
            {
                need[LoadPhaseSet.KeyOf(0, block)] = 1;
            }

            return new LoadPhasePlayRecord(run, session, DateTimeOffset.UnixEpoch.AddHours(hour), [], new HashSet<string>())
            {
                MatchNeed = need,
                MatchWindowCovered = true,
                MatchPlayId = session, // 같은 플레이 (같은 play_series csv) 로 이어진 추적은 식별자가 같음
            };
        }

        LoadPhasePlayRecord[] plays =
        [
            Play(1, "session-1", 1, 0, 1, 2),
            Play(2, "session-2", 2, 0, 1, 2),
            Play(3, "session-3", 3, 0, 2),
            Play(4, "session-3", 4, 2), // 같은 플레이의 두 기록은 한 번만 세지만 해당 플레이의 블록은 합침
        ];

        List<LoadPhaseMatchBlock> selected = LoadPhaseSet.SelectMatchRanges(plays, paths, current, 2 * blockBytes);

        Assert.Equal([2L, 0L], selected.Select(block => block.Block));
        Assert.Equal([3, 3], selected.Select(block => block.Appearances));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddHours(4).UtcTicks, selected[0].LastSeenUtcTicks);
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([plays[0]], paths, current, 8 * blockBytes));
    }

    [Fact]
    public void MatchSelectionExcludesFilesChangedAfterAPlayAndCapsAt512Mib()
    {
        const long blockBytes = LoadBoundaries.Block;
        const int candidateCount = (int)(LoadPhaseRules.MatchCapBytes / blockBytes) + 1;
        string path = @"D:\game\a.bin";
        var table = new LoadPhasePaths();
        int file = table.Id(path);
        var all = Enumerable.Range(0, candidateCount).ToDictionary(block => LoadPhaseSet.KeyOf(file, block), _ => 1f);
        var previous = new LoadPhasePlayRecord(1, "old", DateTimeOffset.UnixEpoch.AddHours(1), [], new HashSet<string>())
        {
            MatchNeed = all,
            MatchWindowCovered = true,
            MatchPlayId = "old",
        };
        var latest = new LoadPhasePlayRecord(2, "new", DateTimeOffset.UnixEpoch.AddHours(3), [], new HashSet<string>())
        {
            MatchNeed = all,
            MatchWindowCovered = true,
            MatchPlayId = "new",
        };
        var changed = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase)
        {
            [path] = new LoadRefillFileStat((long)candidateCount * blockBytes, DateTimeOffset.UnixEpoch.AddHours(2).UtcTicks),
        };

        Assert.Empty(LoadPhaseSet.SelectMatchRanges([previous, latest], table.Paths, changed, long.MaxValue));

        var unchanged = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase)
        {
            [path] = new LoadRefillFileStat((long)candidateCount * blockBytes, 0),
        };
        List<LoadPhaseMatchBlock> kept = LoadPhaseSet.SelectMatchRanges([previous, latest], table.Paths, unchanged, long.MaxValue);

        Assert.Equal((int)(LoadPhaseRules.MatchCapBytes / blockBytes), kept.Count);
        Assert.DoesNotContain(kept, block => block.Block >= candidateCount - 1);
        Assert.Single(LoadPhaseSet.SelectMatchRanges([previous, latest], table.Paths, unchanged, blockBytes));
    }

    [Fact]
    public void MatchSelectionKeepsSparseCandidatesAsWarmOnlyRanges()
    {
        const string path = @"D:\game\sparse.bin";
        const long blockBytes = LoadBoundaries.Block;
        var table = new LoadPhasePaths();
        long key = LoadPhaseSet.KeyOf(table.Id(path), 0);
        LoadPhasePlayRecord Play(int run, string session) => new(run, session, DateTimeOffset.UnixEpoch.AddHours(run), [], new HashSet<string>())
        {
            MatchNeed = new Dictionary<long, float> { [key] = 1 },
            MatchWindowCovered = true,
            MatchPlayId = session,
        };

        LoadPhaseSetFile selected = LoadPhaseSetBuilder.Build(
            [Play(1, "first"), Play(2, "second")],
            table,
            _ => new LoadRefillFileStat(blockBytes, 0),
            _ => true, // 첫 로딩의 기존 선택은 스파스 파일을 제외함
            0,
            LoadPhaseSetRule.Default,
            DateTimeOffset.UnixEpoch,
            residentRule: LoadPhaseSetRule.FillByFrequency,
            residentCapBlocks: 0,
            residentExcluded: _ => false);

        Assert.Empty(selected.Keys);
        Assert.Equal([new LoadPhaseMatchBlock(path, 0, 2, DateTimeOffset.UnixEpoch.AddHours(2).UtcTicks)], selected.MatchBlocks);
        Assert.Equal(2, selected.MatchPlays);
    }

    private static LoadPhasePlayRecord MatchPlay(int run, string session, string playId, DateTimeOffset observed, long key, IReadOnlyDictionary<string, IoSummaryFile>? traced = null) =>
        new(run, session, observed, [], new HashSet<string>())
        {
            MatchNeed = new Dictionary<long, float> { [key] = 1 },
            MatchWindowCovered = true,
            MatchPlayId = playId,
            TraceFiles = traced ?? new Dictionary<string, IoSummaryFile>(),
        };

    [Fact]
    public void TwoTracesOfOnePlayCsvAreOnePlayEvenWithDifferentSessionIds()
    {
        const string path = @"D:\game\a.bin";
        var table = new LoadPhasePaths();
        long key = LoadPhaseSet.KeyOf(table.Id(path), 0);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [path] = new LoadRefillFileStat(LoadBoundaries.Block, 0) };
        LoadPhasePlayRecord first = MatchPlay(1, "session-1", "play-1.csv", DateTimeOffset.UnixEpoch.AddHours(1), key);
        LoadPhasePlayRecord second = MatchPlay(2, "session-2", "play-1.csv", DateTimeOffset.UnixEpoch.AddHours(2), key);
        LoadPhasePlayRecord other = MatchPlay(3, "session-3", "play-2.csv", DateTimeOffset.UnixEpoch.AddHours(3), key);

        Assert.Empty(LoadPhaseSet.SelectMatchRanges([first, second], table.Paths, current, long.MaxValue)); // 한 플레이만이면 비움
        Assert.Single(LoadPhaseSet.SelectMatchRanges([first, second, other], table.Paths, current, long.MaxValue));
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([first, MatchPlayWithoutId(second)], table.Paths, current, long.MaxValue)); // 플레이 식별자가 없으면 세지 않음
    }

    private static LoadPhasePlayRecord MatchPlayWithoutId(LoadPhasePlayRecord play) => play with { MatchPlayId = null };

    [Fact]
    public void SameGenerationUsesChangeTimeForFirstLoadAndMatchLearningWhenSizeTimeAndIdMatch()
    {
        const string path = @"D:\game\asset.bin";
        const long block = LoadBoundaries.Block;
        const long mtime = 10;
        const long tracedChangeTime = 20;
        var table = new LoadPhasePaths();
        long key = LoadPhaseSet.KeyOf(table.Id(path), 0);
        var currentStat = new LoadRefillFileStat(2 * block, mtime);
        LoadPhasePlayRecord Play(int run, bool changedDuringSession = false)
        {
            var phase = new LoadPhaseRecord(run, 1, "game.exe");
            phase.Need[key] = 1;
            return new LoadPhasePlayRecord(run, $"session-{run}", DateTimeOffset.UnixEpoch.AddHours(run), [phase], new HashSet<string>())
            {
                MatchNeed = new Dictionary<long, float> { [key] = 1 },
                MatchWindowCovered = true,
                MatchPlayId = $"play-{run}",
                TraceFiles = new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase)
                {
                    [path] = new IoSummaryFile(path, changedDuringSession, 8, currentStat.Size, mtime, tracedChangeTime),
                },
            };
        }

        LoadPhasePlayRecord[] plays = [Play(1), Play(2)];
        LoadPhaseSetFile Build(long currentChangeTime) => LoadPhaseSetBuilder.Build(plays, table, _ => currentStat, _ => false, 1,
            LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, fileReference: _ => 8, currentChangeTime: _ => currentChangeTime);

        LoadPhaseSetFile changed = Build(tracedChangeTime + 1);
        LoadPhaseSetFile same = Build(tracedChangeTime);

        Assert.Empty(changed.Keys.Single().Blocks);
        Assert.Empty(changed.MatchBlocks!);
        Assert.Equal(0, changed.MatchPlays);
        Assert.Single(same.Keys.Single().Blocks);
        Assert.Single(same.MatchBlocks!);
        Assert.Equal(2, same.MatchPlays);

        LoadPhasePlayRecord[] changedDuringSessionPlays = [Play(1, changedDuringSession: true), Play(2, changedDuringSession: true)];
        LoadPhaseSetFile changedDuringSession = LoadPhaseSetBuilder.Build(changedDuringSessionPlays, table, _ => currentStat, _ => false, 1,
            LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, fileReference: _ => 8, currentChangeTime: _ => tracedChangeTime);

        Assert.Empty(changedDuringSession.Keys.Single().Blocks);
        Assert.Empty(changedDuringSession.MatchBlocks!);
        Assert.Equal(0, changedDuringSession.MatchPlays);
    }

    [Fact]
    public void ABlockOfAFileReplacedSinceTheTraceIsLeftOutByTheTraceTimeMarkButOldRecordsFallBackToTimeAndSize()
    {
        const string path = @"D:\game\a.bin";
        const long block = LoadBoundaries.Block;
        var table = new LoadPhasePaths();
        long key = LoadPhaseSet.KeyOf(table.Id(path), 0);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [path] = new LoadRefillFileStat(4 * block, 0) };
        IReadOnlyDictionary<string, IoSummaryFile> Traced(ulong reference, long size) => new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase) { [path] = new IoSummaryFile(path, false, reference, size) };
        LoadPhasePlayRecord Play(int run, IReadOnlyDictionary<string, IoSummaryFile>? traced) => MatchPlay(run, $"s{run}", $"p{run}", DateTimeOffset.UnixEpoch.AddHours(run), key, traced);

        // 같은 크기·같은 수정 시각이어도 파일 ID 가 다르면 (교체) 그 플레이의 블록은 세지 않음
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(7, 4 * block)), Play(2, Traced(8, 4 * block))], table.Paths, current, long.MaxValue, null, _ => 8));
        Assert.Single(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(8, 4 * block)), Play(2, Traced(8, 4 * block))], table.Paths, current, long.MaxValue, null, _ => 8));
        // 추적 당시 크기가 지금과 다르면 (갱신) 뺌
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(8, 3 * block)), Play(2, Traced(8, 4 * block))], table.Paths, current, long.MaxValue, null, _ => 8));
        // 표지가 없는 옛 집계는 지금과 같은 방식 (수정 시각·크기만) 으로 거름: 두 플레이 모두 남음
        Assert.Single(LoadPhaseSet.SelectMatchRanges([Play(1, null), Play(2, null)], table.Paths, current, long.MaxValue, null, _ => 99));
    }

    [Fact]
    public void AMarkedPlayWithADifferentSavedModifiedTimeOrAnIdThatCannotBeReadNowIsLeftOutButAnIdlessMarkIsNot()
    {
        const string path = @"D:\game\a.bin";
        const long block = LoadBoundaries.Block;
        var table = new LoadPhasePaths();
        long key = LoadPhaseSet.KeyOf(table.Id(path), 0);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [path] = new LoadRefillFileStat(4 * block, 50) };
        IReadOnlyDictionary<string, IoSummaryFile> Traced(ulong reference, long mtime) => new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase) { [path] = new IoSummaryFile(path, false, reference, 4 * block, mtime) };
        LoadPhasePlayRecord Play(int run, IReadOnlyDictionary<string, IoSummaryFile> traced) => MatchPlay(run, $"s{run}", $"p{run}", DateTimeOffset.UnixEpoch.AddHours(run), key, traced);
        LoadPhasePlayRecord good = Play(2, Traced(8, 50));

        // 같은 크기·같은 ID 여도 저장한 수정 시각이 지금과 다르면 (제자리 수정) 그 플레이는 세지 않음
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(8, 49)), good], table.Paths, current, long.MaxValue, null, _ => 8));
        // ID 를 남긴 플레이는 지금 ID 를 읽지 못하거나 (null) 조회 함수가 없으면 확인할 수 없어 세지 않음
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(8, 50)), good], table.Paths, current, long.MaxValue, null, _ => null));
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(8, 50)), good], table.Paths, current, long.MaxValue));
        // ID 가 없는 표지 (조회에 실패했던 추적) 는 크기·수정 시각만 봄
        Assert.Single(LoadPhaseSet.SelectMatchRanges([Play(1, Traced(0, 50)), Play(2, Traced(0, 50))], table.Paths, current, long.MaxValue));
    }

    [Fact]
    public void ADiskLogRecordOfAPlayThatAlsoHasARawTraceRecordIsNotUsedOrCountedTwice()
    {
        const string path = @"D:\game\a.bin";
        var table = new LoadPhasePaths();
        long first = LoadPhaseSet.KeyOf(table.Id(path), 0);
        long second = LoadPhaseSet.KeyOf(table.Id(path), 1);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [path] = new LoadRefillFileStat(4 * LoadBoundaries.Block, 0) };
        LoadPhasePlayRecord Raw(int run, string playId, params long[] keys) => MatchPlay(run, $"raw-{run}", playId, DateTimeOffset.UnixEpoch.AddHours(run), keys[0]) with { MatchNeed = keys.ToDictionary(k => k, _ => 1f) };
        LoadPhasePlayRecord Disk(int run, string playId, params long[] keys) => Raw(run, playId, keys) with { SessionId = $"disk-{run}", FromDiskLog = true };

        // 플레이 1 은 원시 기록 (첫 블록) 과 디스크 기록 (첫·둘째 블록) 이 모두 있음: 원시만 쓰므로 둘째 블록은 한 번만 나옴
        LoadPhasePlayRecord rawOne = Raw(1, "csv-1", first);
        LoadPhasePlayRecord diskOne = Disk(1, "csv-1", first, second);
        LoadPhasePlayRecord rawTwo = Raw(2, "csv-2", first, second);
        Assert.Equal([0L], LoadPhaseSet.SelectMatchRanges([rawOne, diskOne, rawTwo], table.Paths, current, long.MaxValue).Select(block => block.Block));
        Assert.Equal([2], LoadPhaseSet.SelectMatchRanges([rawOne, diskOne, rawTwo], table.Paths, current, long.MaxValue).Select(block => block.Appearances)); // 같은 플레이 두 기록을 두 번 세지 않음

        // 디스크 기록만 있는 플레이는 같은 규칙 (플레이당 한 표, 두 플레이 이상) 으로 셈
        LoadPhasePlayRecord diskThree = Disk(3, "csv-3", first, second);
        Assert.Equal([0L, 1L], LoadPhaseSet.SelectMatchRanges([rawOne, rawTwo, diskThree], table.Paths, current, long.MaxValue).Select(block => block.Block).Order());
        Assert.Empty(LoadPhaseSet.SelectMatchRanges([diskThree], table.Paths, current, long.MaxValue));
    }
}
