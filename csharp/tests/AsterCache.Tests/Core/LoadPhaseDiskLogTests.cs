using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Core;

/// 디스크 읽기 기록 (.reads.bin) 을 경기 구간 학습 입력으로 읽는 규칙: 플레이 단위로 쓰거나 빼는 조건과 행 단위로 거르는 조건.
public sealed class LoadPhaseDiskLogTests : IDisposable
{
    private const long Block = LoadBoundaries.Block;
    private const long Tick0 = 5_000_000_000;
    private const long DiskBase = 1_000_000; // 파일 오프셋 0 이 놓인 디스크 오프셋
    private const string GamePath = @"D:\Games\a.bin";
    private static readonly DateTimeOffset First = new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly string _series;

    public LoadPhaseDiskLogTests()
    {
        _series = _dir.Combine("play_series");
        Directory.CreateDirectory(_series);
    }

    public void Dispose() => _dir.Dispose();

    // 플레이 시작은 번호마다 한 시간씩 뒤: 파일 이름의 시각이 서로 달라짐.
    private static DateTimeOffset Start(int play) => First.AddHours(play);

    private static string Stem(int play) => $"Foo_{Start(play).ToLocalTime():yyyyMMdd-HHmmss}";

    private string CsvPath(int play) => Path.Combine(_series, Stem(play) + ".csv");

    private string LogPath(int play) => Path.Combine(_series, Stem(play) + ".reads.bin");

    // 60 초 동안 loading 이고 그 뒤로 not_loading: 경기 창은 60 초에서 360 초.
    private void WriteSeries(int play, int loadingSeconds = 60) =>
        File.WriteAllLines(CsvPath(play), ["t_s,load_phase", .. Enumerable.Range(0, 401).Select(t => $"{t},{(t < loadingSeconds ? "loading" : "not_loading")}")]);

    private static long TickAt(double seconds) => Tick0 + (long)(seconds * System.Diagnostics.Stopwatch.Frequency);

    private static PerReadDiskRead Read(double seconds, long fileOffset, uint irp = 0x02, ReadProcessAttribution who = ReadProcessAttribution.GameTree) =>
        new(TickAt(seconds), DiskBase + fileOffset, 1, 4096, 100, irp, who);

    private static IoReadLayout Layout(long size = 8 * Block, long mtime = 777, ulong reference = 9, long changeTime = 888) =>
        new([new IoSummaryFile(GamePath, false, reference, size, mtime, changeTime)], [new IoReadLayoutRange(1, DiskBase, 0, 1 << 20, 0)]);

    /// 판 2 (학습용 메타데이터 있음) 기록을 그 플레이의 파일 이름으로 둡니다. 관찰은 시작 뒤 observedFromUs 부터 observedUntilUs 까지.
    private void WriteLog(int play, IReadOnlyList<PerReadDiskRead> reads, long eventsLost = 0, long dropped = 0, long observedFromUs = 0, long observedUntilUs = 400_000_000,
        IoReadLayout? layout = null, Func<string, long, long, long, bool>? service = null)
    {
        DateTimeOffset start = Start(play);
        var snapshot = new PerReadDiskReadSnapshot(start.AddTicks(observedFromUs * 10), start.AddTicks(observedUntilUs * 10), reads, dropped);
        Assert.True(PerReadDiskReadLogStore.StageForPlay(LogPath(play), snapshot, Guid.NewGuid().ToString("N"), new PlayOrigin(start, Tick0), [@"D:\Games"], layout ?? Layout(),
            eventsLost, service, CancellationToken.None));
    }

    private List<LoadPhasePlayRecord> ReadAll(LoadPhasePaths table, List<(string Id, string Reason)> skipped) =>
        LoadPhaseReader.ReadDiskLogs(_series, "Foo", table, skipped);

    [Fact]
    public void OnlyCacheableGameTreeRowsInsideTheWindowOfAFileWithAKnownGenerationAreCounted()
    {
        WriteSeries(1);
        WriteLog(1,
        [
            Read(100, 0), // 블록 0: 씀 (창 시작 60 초 기준 40 초)
            Read(100, Block, irp: 0x01), // 캐시 없는 직접 읽기 (페이징 표시 없음)
            Read(100, 2 * Block, who: ReadProcessAttribution.Other), // 다른 프로세스
            Read(100, 2 * Block, who: ReadProcessAttribution.Unknown), // 귀속 불명
            Read(59.9, 3 * Block), // 창 시작 전
            Read(360, 3 * Block), // 창 끝 (포함하지 않음)
            Read(359.9, 3 * Block), // 블록 3: 씀
            new PerReadDiskRead(TickAt(100), 50, 1, 4096, 100, 0x02, ReadProcessAttribution.GameTree), // 파일 구간 밖 (경로 미매핑)
            Read(100, 9 * Block), // 저장한 파일 크기 (8 블록) 밖
            Read(150, 4 * Block + 4096), // 서비스 자신의 읽기와 겹침
        ], service: (_, offset, _, _) => offset == (4 * Block) + 4096);
        var table = new LoadPhasePaths();
        var skipped = new List<(string Id, string Reason)>();

        LoadPhasePlayRecord play = Assert.Single(ReadAll(table, skipped));

        Assert.Empty(skipped);
        Assert.True(play.FromDiskLog);
        Assert.True(play.MatchWindowCovered);
        Assert.Null(play.MatchSkipReason);
        Assert.Empty(play.Phases); // 첫 로딩 구간·읽기 방식에는 들어가지 않음
        Assert.Equal(Path.GetFullPath(CsvPath(1)), play.MatchPlayId);
        Assert.Equal([0L, 3L], play.MatchNeed.Keys.Select(key => key & 0xFFFFFFFFL).Order());
        Assert.Equal(40f, play.MatchNeed[LoadPhaseSet.KeyOf(0, 0)]);
        Assert.InRange(play.MatchNeed[LoadPhaseSet.KeyOf(0, 3)], 299.8f, 300f);
        IoSummaryFile traced = play.TraceFiles[GamePath];
        Assert.Equal((9UL, 8 * Block, 777L, 888L), (traced.FileReference, traced.Size, traced.MTimeTicks, traced.ChangeTimeTicks));
    }

    [Fact]
    public void ALogThatIsOldLossyDamagedOrTruncatedIsLeftOutWholeWithItsReason()
    {
        string old = Path.Combine(_dir.Path, "old.json");
        for (int play = 1; play <= 5; play++)
        {
            WriteSeries(play);
        }

        // 1: 학습용 메타데이터가 없는 판 1 (진단용)
        var snapshot = new PerReadDiskReadSnapshot(Start(1), Start(1).AddSeconds(400), [Read(100, 0)], 0);
        PerReadDiskReadLogStore.WriteForRun(old, snapshot, Guid.NewGuid().ToString("N"), new PlayOrigin(Start(1), Tick0), [@"D:\Games"], Layout());
        File.Move(PerReadDiskReadLogStore.RunPath(old), LogPath(1));
        WriteLog(2, [Read(100, 0)], eventsLost: 3); // 2: ETW 이벤트 유실
        WriteLog(3, [Read(100, 0)], dropped: 2); // 3: 버퍼 누락
        // 4: 행 잘림 (행이 하나만 들어가는 크기)
        string truncated = Path.Combine(_dir.Path, "truncated.json");
        var many = new PerReadDiskReadSnapshot(Start(4), Start(4).AddSeconds(400), [Read(100, 0), Read(101, Block), Read(102, 2 * Block)], 0);
        PerReadDiskReadLogStore.WriteForRun(truncated, many, Guid.NewGuid().ToString("N"), new PlayOrigin(Start(4), Tick0), [@"D:\Games"], Layout(), null, 96 + 18 + 40 + 44, 0);
        File.Move(PerReadDiskReadLogStore.RunPath(truncated), LogPath(4));
        File.WriteAllBytes(LogPath(5), [1, 2, 3]); // 5: 손상
        var skipped = new List<(string Id, string Reason)>();

        List<LoadPhasePlayRecord> plays = ReadAll(new LoadPhasePaths(), skipped);

        Assert.Empty(plays);
        Assert.Equal(5, skipped.Count);
        Assert.Contains("no learning metadata", skipped.Single(item => item.Id == Stem(1)).Reason, StringComparison.Ordinal);
        Assert.All(new[] { 2, 3, 4 }, play => Assert.Contains("lost data", skipped.Single(item => item.Id == Stem(play)).Reason, StringComparison.Ordinal));
        Assert.Contains("damaged", skipped.Single(item => item.Id == Stem(5)).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLogMustCoverTheWholeMatchWindowOfItsOwnPlaySeriesCsvToTheMicrosecond()
    {
        WriteSeries(1); // 정상: 정확히 60 초부터 360 초까지 관찰 (경계 포함)
        WriteLog(1, [Read(100, 0)], observedFromUs: 60_000_000, observedUntilUs: 360_000_000);
        WriteSeries(2);
        WriteLog(2, [Read(100, 0)], observedUntilUs: 359_999_999); // 1 µs 모자람
        WriteSeries(3);
        WriteLog(3, [Read(100, 0)], observedFromUs: 60_000_001); // 1 µs 늦게 시작
        WriteLog(4, [Read(100, 0)]); // 같은 이름의 플레이 기록 (csv) 이 없음
        WriteSeries(5, loadingSeconds: 30); // 60 초 이상 이어진 loading 이 없음
        WriteLog(5, [Read(100, 0)]);
        var skipped = new List<(string Id, string Reason)>();

        List<LoadPhasePlayRecord> plays = ReadAll(new LoadPhasePaths(), skipped);

        Assert.Equal([Path.GetFullPath(CsvPath(1))], plays.Select(play => play.MatchPlayId));
        Assert.Equal(4, skipped.Count);
        Assert.Contains("does not cover", skipped.Single(item => item.Id == Stem(2)).Reason, StringComparison.Ordinal);
        Assert.Contains("does not cover", skipped.Single(item => item.Id == Stem(3)).Reason, StringComparison.Ordinal);
        Assert.Contains("no matching play_series", skipped.Single(item => item.Id == Stem(4)).Reason, StringComparison.Ordinal);
        Assert.Contains("no completed loading segment", skipped.Single(item => item.Id == Stem(5)).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void RowsOfAFileWhoseGenerationIsUnknownAreNotUsed()
    {
        WriteSeries(1);
        WriteLog(1, [Read(100, 0)], layout: Layout(size: -1, mtime: -1, reference: 0)); // 크기·수정 시각을 모르면 지금 파일과 대조할 수 없음

        LoadPhasePlayRecord play = Assert.Single(ReadAll(new LoadPhasePaths(), []));

        Assert.True(play.MatchWindowCovered);
        Assert.Empty(play.MatchNeed);
        Assert.Empty(play.TraceFiles);
        Assert.Equal("no cacheable reads in the covered match window", play.MatchSkipReason);
    }

    [Fact]
    public void AReadThatExtendsPastTheSavedFileEndIsNotClippedIntoALearnedBlock()
    {
        WriteSeries(1);
        WriteLog(1, [Read(100, (8 * Block) - 2048)]);

        LoadPhasePlayRecord play = Assert.Single(ReadAll(new LoadPhasePaths(), []));

        Assert.Empty(play.MatchNeed);
        Assert.Equal("no cacheable reads in the covered match window", play.MatchSkipReason);
    }

    [Fact]
    public void ADiskLogOnlyPlayCountsAsOneVoteAndTheRawTraceOfTheSamePlayTakesItsPlace()
    {
        // 플레이 1·2 는 디스크 기록만 (블록 0), 플레이 2 에는 원시 트레이스 기록도 있음 (블록 1 만 읽음)
        WriteSeries(1);
        WriteSeries(2);
        WriteLog(1, [Read(100, 0)]);
        WriteLog(2, [Read(100, 0)]);
        var table = new LoadPhasePaths();
        List<LoadPhasePlayRecord> disk = ReadAll(table, []);
        LoadPhasePlayRecord rawOfSecond = new(1, "raw-2", Start(2), [], new HashSet<string>())
        {
            MatchNeed = new Dictionary<long, float> { [LoadPhaseSet.KeyOf(table.Id(GamePath), 1)] = 1 },
            MatchWindowCovered = true,
            MatchPlayId = Path.GetFullPath(CsvPath(2)), // 원시 쪽의 식별자는 csv 경로: 디스크 기록의 GUID 와 달라도 같은 플레이로 묶임
        };
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [GamePath] = new LoadRefillFileStat(8 * Block, 777) };

        List<LoadPhaseMatchBlock> alone = LoadPhaseSet.SelectMatchRanges(disk, table.Paths, current, long.MaxValue, null, _ => 9, _ => 888);
        List<LoadPhaseMatchBlock> withRaw = LoadPhaseSet.SelectMatchRanges([.. disk, rawOfSecond], table.Paths, current, long.MaxValue, null, _ => 9, _ => 888);

        Assert.Equal([(0L, 2)], alone.Select(block => (block.Block, block.Appearances))); // 서로 다른 두 플레이가 같은 블록
        Assert.Empty(withRaw); // 플레이 2 는 원시 기록만 쓰므로 블록 0 은 한 플레이에서만 나옴
        Assert.Equal(2, LoadPhaseSet.MatchSessions([.. disk, rawOfSecond]).Count);
    }

    [Fact]
    public void AReplacedFileOfADiskLogPlayIsLeftOutByItsRecordedGeneration()
    {
        for (int play = 1; play <= 3; play++)
        {
            WriteSeries(play);
        }

        WriteLog(1, [Read(100, 0)]); // 기록한 파일 ID 9 (교체 전)
        WriteLog(2, [Read(100, 0)], layout: Layout(reference: 10));
        WriteLog(3, [Read(100, 0)], layout: Layout(reference: 10));
        var table = new LoadPhasePaths();
        List<LoadPhasePlayRecord> plays = ReadAll(table, []);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [GamePath] = new LoadRefillFileStat(8 * Block, 777) };

        LoadPhaseMatchBlock block = Assert.Single(LoadPhaseSet.SelectMatchRanges(plays, table.Paths, current, long.MaxValue, null, _ => 10, _ => 888));

        Assert.Equal(2, block.Appearances); // 지금 ID 는 10: 플레이 1 은 교체 전 기록이라 세지 않음
        Assert.Empty(LoadPhaseSet.SelectMatchRanges(plays, table.Paths, current, long.MaxValue, null, _ => null, _ => 888)); // 지금 ID 를 읽지 못하면 확인할 수 없어 모두 뺌
    }

    [Fact]
    public void AChangedChangeTimeOfADiskLogPlayIsLeftOutOfMatchLearning()
    {
        for (int play = 1; play <= 3; play++)
        {
            WriteSeries(play);
        }

        WriteLog(1, [Read(100, 0)], layout: Layout(changeTime: 888));
        WriteLog(2, [Read(100, 0)], layout: Layout(changeTime: 999));
        WriteLog(3, [Read(100, 0)], layout: Layout(changeTime: 999));
        var table = new LoadPhasePaths();
        List<LoadPhasePlayRecord> plays = ReadAll(table, []);
        var current = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase) { [GamePath] = new LoadRefillFileStat(8 * Block, 777) };

        LoadPhaseMatchBlock block = Assert.Single(LoadPhaseSet.SelectMatchRanges(plays, table.Paths, current, long.MaxValue, null, _ => 9, _ => 999));

        Assert.Equal(2, block.Appearances);
    }
}
