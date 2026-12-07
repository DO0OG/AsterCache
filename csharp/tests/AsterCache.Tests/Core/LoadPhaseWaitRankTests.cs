using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Core;

/// 플레이 전체 읽기 기록의 디스크 대기 시간으로 예열 범위를 고르는 규칙: 블록 점수 배분, 기록 읽기, 여러 플레이 합치기와 상한, 파일 세대 대조, 범위 목록 파일 저장.
public sealed class LoadPhaseWaitRankTests : IDisposable
{
    private const long Block = LoadBoundaries.Block;
    private const long Tick0 = 5_000_000_000;
    private const long DiskBase = 1_000_000;
    private const string GamePath = @"D:\Games\a.bin";
    private static readonly DateTimeOffset First = new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly string _series;

    public LoadPhaseWaitRankTests()
    {
        _series = _dir.Combine("play_series");
        Directory.CreateDirectory(_series);
    }

    public void Dispose() => _dir.Dispose();

    private static DateTimeOffset Start(int play) => First.AddHours(play);

    private string LogPath(int play, string key = "Foo") => Path.Combine(_series, $"{key}_{Start(play).ToLocalTime():yyyyMMdd-HHmmss}.reads.bin");

    private static long TickAt(double seconds) => Tick0 + (long)(seconds * System.Diagnostics.Stopwatch.Frequency);

    private static PerReadDiskRead Read(double seconds, long fileOffset, uint latencyUs = 100, uint length = 4096, uint irp = 0x02, ReadProcessAttribution who = ReadProcessAttribution.GameTree) =>
        new(TickAt(seconds), DiskBase + fileOffset, 1, length, latencyUs, irp, who);

    private static IoReadLayout Layout(long size = 8 * Block) =>
        new([new IoSummaryFile(GamePath, false, 9, size, 777, 888)], [new IoReadLayoutRange(1, DiskBase, 0, 1 << 20, 0)]);

    // 플레이 기록 (csv) 없이 읽기 기록만 둡니다: 이 규칙은 플레이 전체를 쓰므로 경기 창과 csv 를 보지 않음.
    private void WriteLog(int play, IReadOnlyList<PerReadDiskRead> reads, long eventsLost = 0, Func<string, long, long, long, bool>? service = null, string key = "Foo")
    {
        DateTimeOffset start = Start(play);
        var snapshot = new PerReadDiskReadSnapshot(start, start.AddSeconds(400), reads, 0);
        Assert.True(PerReadDiskReadLogStore.StageForPlay(LogPath(play, key), snapshot, Guid.NewGuid().ToString("N"), new PlayOrigin(start, Tick0), [@"D:\Games"], Layout(),
            eventsLost, service, CancellationToken.None));
    }

    private static long Key(int file, long block) => LoadPhaseSet.KeyOf(file, block);

    // 한 번에 같은 기록을 읽어 플레이 전체의 대기 점수 기록만 꺼냅니다 (경기 구간 학습용 기록은 이 테스트에서 쓰지 않음).
    private List<LoadPhasePlayRecord> ReadWaits(LoadPhasePaths table, List<(string Id, string Reason)> skipped, string game = "Foo", string[]? known = null)
    {
        var wait = new LoadPhaseWaitLogs();
        _ = LoadPhaseReader.ReadDiskLogs(_series, game, table, [], null, known, wait);
        skipped.AddRange(wait.Skipped);
        return wait.Plays;
    }

    private static LoadPhasePlayRecord Play(int run, params (int File, long Block, float WaitUs)[] waits) =>
        new(run, $"s{run}", DateTimeOffset.UnixEpoch.AddHours(run), [], new HashSet<string>())
        {
            WaitUs = waits.ToDictionary(wait => Key(wait.File, wait.Block), wait => (double)wait.WaitUs),
        };

    private static LoadPhasePaths Table(params string[] paths)
    {
        var table = new LoadPhasePaths();
        foreach (string path in paths)
        {
            _ = table.Id(path);
        }

        return table;
    }

    private static LoadRefillFileStat? AnyFile(string path) => new LoadRefillFileStat(100 * Block, 1);

    [Fact]
    public void ALatencyIsSplitByTheBytesOverlappingEachBlock()
    {
        var scores = new Dictionary<long, double>();

        LoadPhaseWaitRank.Spread(scores, 3, Block - 4096, 8192, 1000); // 블록 0 에 4096 바이트, 블록 1 에 4096 바이트
        LoadPhaseWaitRank.Spread(scores, 3, 4 * Block, Block, 600); // 블록 4 에 통째로
        LoadPhaseWaitRank.Spread(scores, 3, (4 * Block) + 100, 100, 50); // 같은 블록을 다시 읽으면 더함

        Assert.Equal(500f, scores[Key(3, 0)]);
        Assert.Equal(500f, scores[Key(3, 1)]);
        Assert.Equal(650f, scores[Key(3, 4)]);
        Assert.Equal(3, scores.Count);
    }

    [Fact]
    public void TheLogOfAWholePlayIsScoredWithoutAWindowAndOnlyDirectReadsOfTheServiceOrOfUnknownProcessesAreLeftOut()
    {
        WriteLog(1,
        [
            Read(5, 0, latencyUs: 200), // 첫 로딩보다 앞이라도 플레이 전체이므로 셈
            Read(390, 0, latencyUs: 300), // 같은 블록을 다시 읽음: 더함
            Read(100, Block, latencyUs: 9000, irp: 0x01), // 캐시를 거치지 않는 직접 읽기 (캐시 없음만 켜짐): 점수에 안 들어감
            Read(100, 2 * Block, latencyUs: 150, who: ReadProcessAttribution.Other), // 캐시 관리자가 게임 대신 낸 읽기는 게임 프로세스가 아닌 행으로 기록되므로 셈
            Read(100, 3 * Block, latencyUs: 700, length: 8192), // 블록 3 의 앞 8 KiB
            Read(100, 5 * Block, latencyUs: 80, who: ReadProcessAttribution.Unknown), // 프로세스를 모르는 행
            Read(100, 6 * Block, latencyUs: 60, irp: 0x08), // 캐시 없음 표시가 꺼진 읽기: 파일 캐시를 거침
            Read(100, 4 * Block + 4096, latencyUs: 5000), // 서비스 자신의 읽기와 겹침
            Read(100, 9 * Block, latencyUs: 400), // 저장한 파일 크기 (8 블록) 밖
            Read(100, 0, latencyUs: 900, length: 0), // 길이 0 인 행
            Read(100, (8 * Block) - 4096, latencyUs: 40), // 파일 끝에 정확히 닿는 행: 블록 7 에 셈
        ], service: (_, offset, _, _) => offset == (4 * Block) + 4096);
        var skipped = new List<(string Id, string Reason)>();

        LoadPhasePlayRecord play = Assert.Single(ReadWaits(new LoadPhasePaths(), skipped));

        Assert.Empty(skipped);
        Assert.Equal(5, play.WaitUs!.Count);
        Assert.Equal(40f, play.WaitUs[Key(0, 7)]);
        Assert.Equal(500f, play.WaitUs[Key(0, 0)]);
        Assert.Equal(150f, play.WaitUs[Key(0, 2)]);
        Assert.Equal(700f, play.WaitUs[Key(0, 3)]);
        Assert.Equal(60f, play.WaitUs[Key(0, 6)]);
        Assert.False(play.MatchWindowCovered); // 경기 범위 학습에는 들어가지 않음
        Assert.Empty(play.Phases);
        IoSummaryFile traced = play.TraceFiles[GamePath];
        Assert.Equal((9UL, 8 * Block, 777L, 888L), (traced.FileReference, traced.Size, traced.MTimeTicks, traced.ChangeTimeTicks));
    }

    [Fact]
    public void ALogThatLostDataIsLeftOutWithItsReason()
    {
        WriteLog(1, [Read(5, 0)], eventsLost: 3);
        var skipped = new List<(string Id, string Reason)>();

        Assert.Empty(ReadWaits(new LoadPhasePaths(), skipped));

        Assert.Contains("lost data", Assert.Single(skipped).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AHighLatencyBlockIsChosenBeforeBlocksThatAppearMoreOften()
    {
        LoadPhasePaths table = Table(GamePath);
        LoadPhasePlayRecord[] plays =
        [
            Play(1, (0, 1, 5000f), (0, 2, 100f)), // 블록 1 은 한 플레이에서만, 지연이 큼
            Play(2, (0, 2, 100f), (0, 3, 100f)),
        ];

        LoadPhaseWaitSelection selection = LoadPhaseWaitRank.Select(plays, table, AnyFile, 1);

        LoadPhaseCandidate chosen = Assert.Single(selection.Ranked);
        Assert.Equal((GamePath, 1L), (chosen.Path, chosen.Block));
        Assert.Equal(5000 * 0.8 / 1.8, chosen.Score, 3); // 오래된 플레이의 가중 0.8 ÷ 가중 합 1.8
        Assert.Equal(3, selection.Summary.CandidateBlocks);
        Assert.Equal(2, selection.Summary.Plays);
        Assert.True(selection.Summary.SelectedScoreUs < selection.Summary.TotalScoreUs);
    }

    [Fact]
    public void TheListNeverPassesTheCapAndOrdersByScoreThenKey()
    {
        LoadPhasePaths table = Table(GamePath);
        LoadPhasePlayRecord play = Play(1, (0, 0, 10f), (0, 1, 50f), (0, 2, 30f), (0, 3, 50f), (0, 4, 20f));

        LoadPhaseWaitSelection selection = LoadPhaseWaitRank.Select([play], table, AnyFile, 3);

        Assert.Equal([1L, 3L, 2L], selection.Ranked.Select(block => block.Block)); // 점수가 같은 1 과 3 은 블록 번호 순
        Assert.Equal(3, selection.Summary.SelectedBlocks);
        Assert.Empty(LoadPhaseWaitRank.Select([play], table, AnyFile, 0).Ranked);
    }

    [Fact]
    public void ABlockOfAFileThatChangedSinceThePlayIsLeftOutOfThatPlay()
    {
        LoadPhasePaths table = Table(GamePath, @"D:\Games\b.bin");
        IoSummaryFile Traced(string path) => new(path, false, 0, 100 * Block, 1, -1);
        var plays = new[] { 1, 2 }.Select(run => Play(run, (0, 0, 100f), (1, 0, 100f)) with
        {
            TraceFiles = new Dictionary<string, IoSummaryFile> { [GamePath] = Traced(GamePath), [@"D:\Games\b.bin"] = Traced(@"D:\Games\b.bin") },
        }).ToArray();

        // b.bin 은 지금 크기가 플레이가 읽을 때와 다름
        LoadRefillFileStat? Stat(string path) => path.EndsWith("b.bin", StringComparison.Ordinal) ? new LoadRefillFileStat(101 * Block, 1) : new LoadRefillFileStat(100 * Block, 1);
        LoadPhaseWaitSelection selection = LoadPhaseWaitRank.Select(plays, table, Stat, 10);

        Assert.Equal([GamePath], selection.Ranked.Select(block => block.Path));
        Assert.Equal([GamePath], selection.Files.Keys);
        Assert.Empty(LoadPhaseWaitRank.Select(plays, table, path => path == GamePath ? new LoadRefillFileStat(100 * Block, DateTimeOffset.UnixEpoch.AddDays(1).UtcTicks) : null, 10).Ranked); // 플레이 뒤에 수정됨, 없는 파일
    }

    private static LoadPhasePlayRecord PlayWithGeneration(int run, ulong fileReference, long changeTime, params (int File, long Block, float WaitUs)[] waits) => Play(run, waits) with
    {
        TraceFiles = new Dictionary<string, IoSummaryFile> { [GamePath] = new(GamePath, false, fileReference, 100 * Block, 1, changeTime) },
    };

    [Fact]
    public void AFileKeptDespiteAStaleMarkIsUsedOnlyWhenItsFileIdAndChangeTimeWereRecordedAndStillMatch()
    {
        LoadPhasePaths table = Table(GamePath);
        Func<string, LoadPhaseWaitNote> note = _ => new LoadPhaseWaitNote(null, RequireFullGeneration: true);

        LoadPhaseWaitSelection same = LoadPhaseWaitRank.Select([PlayWithGeneration(1, 9, 888, (0, 1, 100f))], table, AnyFile, 8, _ => 9UL, _ => 888L, note: note);
        LoadPhaseWaitSelection noId = LoadPhaseWaitRank.Select([PlayWithGeneration(1, 0, 888, (0, 1, 100f))], table, AnyFile, 8, _ => 9UL, _ => 888L, note: note);
        LoadPhaseWaitSelection noChangeTime = LoadPhaseWaitRank.Select([PlayWithGeneration(1, 9, -1, (0, 1, 100f))], table, AnyFile, 8, _ => 9UL, _ => 888L, note: note);
        LoadPhaseWaitSelection otherId = LoadPhaseWaitRank.Select([PlayWithGeneration(1, 9, 888, (0, 1, 100f))], table, AnyFile, 8, _ => 10UL, _ => 888L, note: note);
        LoadPhaseWaitSelection noNote = LoadPhaseWaitRank.Select([PlayWithGeneration(1, 0, -1, (0, 1, 100f))], table, AnyFile, 8); // 표시와 상관없는 기존 호출은 값이 없어도 전과 같이 씀

        Assert.Single(same.Ranked);
        Assert.Empty(noId.Ranked);
        Assert.Equal(LoadPhaseWaitRank.GenerationNotRecordedReason, Assert.Single(noId.Summary.LeftOut!).Reason);
        Assert.Empty(noChangeTime.Ranked);
        Assert.Empty(otherId.Ranked);
        Assert.Equal(LoadPhaseWaitRank.ChangedSinceReadReason, Assert.Single(otherId.Summary.LeftOut!).Reason);
        Assert.Single(noNote.Ranked);
    }

    [Fact]
    public void TheTotalScoreCountsEveryScoredReadAndTheLeftOutScoreIsSplitByReason()
    {
        LoadPhasePaths table = Table(GamePath, @"D:\Games\b.bin", @"D:\Games\c.bin");
        LoadPhasePlayRecord play = Play(1, (0, 1, 300f), (1, 0, 500f), (2, 0, 100f), (0, 200, 40f), (0, 2, 0f)); // 파일 0 의 블록 200 은 파일 끝 밖, 점수 0 은 셈하지 않음
        LoadRefillFileStat? Stat(string path) => path.EndsWith("b.bin", StringComparison.Ordinal) ? null : new LoadRefillFileStat(100 * Block, 1);
        LoadPhaseWaitNote Note(string path) => path.EndsWith("b.bin", StringComparison.Ordinal) ? new LoadPhaseWaitNote("opened for write") : default;

        LoadPhaseWaitSelection selection = LoadPhaseWaitRank.Select([play], table, Stat, 10, note: Note);

        LoadPhaseWaitSummary summary = selection.Summary;
        Assert.Equal(400, summary.SelectedScoreUs, 3); // 파일 0 의 블록 1 (300) 과 파일 2 (100)
        Assert.Equal(940, summary.TotalScoreUs, 3); // 점수 대상 읽기 전부: 400 + 500 (파일 b, 표시로 뺌) + 40 (파일 끝 밖)
        Assert.Equal([("opened for write", 500d), (LoadPhaseWaitRank.PastEndReason, 40d)], summary.LeftOut!.Select(item => (item.Reason, Math.Round(item.ScoreUs, 3))));
    }

    [Fact]
    public void ABlockThatOnlyTheCachedReadsTouchedIsChosenEvenWhenTheSameFileHasUncachedReads()
    {
        WriteLog(1,
        [
            Read(10, 0, latencyUs: 9000, irp: 0x01), // 캐시를 거치지 않는 읽기가 대부분인 파일
            Read(10, Block, latencyUs: 100),
        ]);
        var table = new LoadPhasePaths();
        List<LoadPhasePlayRecord> plays = ReadWaits(table, []);

        LoadPhaseWaitSelection selection = LoadPhaseWaitRank.Select(plays, table, path => new LoadRefillFileStat(8 * Block, 777), 8, _ => 9UL, _ => 888L);

        LoadPhaseCandidate chosen = Assert.Single(selection.Ranked);
        Assert.Equal((GamePath, 1L), (chosen.Path, chosen.Block));
    }

    [Fact]
    public void OnePlayIsEnoughForTheBuilderAndGamesWithoutFullPlayLogsKeepTheCurrentList()
    {
        LoadPhasePaths table = Table(GamePath);
        LoadPhasePlayRecord[] waitPlays = [Play(1, (0, 7, 40f), (0, 2, 90f))];

        LoadPhaseSetFile with = LoadPhaseSetBuilder.Build([], table, AnyFile, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch, waitPlays: waitPlays, waitCapBlocks: 8);
        LoadPhaseSetFile without = LoadPhaseSetBuilder.Build([], table, AnyFile, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch);

        Assert.Empty(with.Keys);
        Assert.True(with.HasPlanCandidates);
        Assert.Equal([2L, 7L], with.Candidates().Select(candidate => candidate.Block));
        Assert.Equal(new LoadRefillFileStat(100 * Block, 1), with.Files[GamePath]);
        Assert.Equal(2, with.WaitSummary!.Value.SelectedBlocks);
        Assert.False(without.HasPlanCandidates);
        Assert.Null(without.WaitRanked);
        Assert.Null(without.WaitSummary);
    }

    [Fact]
    public void TheRankedListSurvivesTheRangeListFileAndAMatchOnlyUpdate()
    {
        string path = _dir.Combine("a.loadphases.json");
        var files = new Dictionary<string, LoadRefillFileStat> { [GamePath] = new(100 * Block, 5) };
        var saved = new LoadPhaseSetFile(DateTimeOffset.UnixEpoch, files, [], 1, WaitRanked: [new LoadPhaseCandidate(GamePath, 4, 1234), new LoadPhaseCandidate(GamePath, 1, 99)]);

        LoadPhaseSetStore.Write(path, saved);
        LoadPhaseSetFile read = LoadPhaseSetStore.Read(path)!;

        Assert.Equal(saved.WaitRanked, read.WaitRanked);
        Assert.True(read.HasPlanCandidates);

        var firstLoad = new LoadPhaseSetFile(DateTimeOffset.UnixEpoch, new Dictionary<string, LoadRefillFileStat>(), [new LoadPhaseKeySet("1:cod.exe", [], [], 2)], 2);
        LoadPhaseSetFile merged = firstLoad.WithMatchRangesFrom(read);

        Assert.Equal(read.WaitRanked, merged.WaitRanked); // 경기 범위만 갱신해도 새로 고른 순위 목록은 따라옴
        Assert.Single(merged.Keys);
        LoadPhaseSetStore.Write(path, firstLoad);
        Assert.Null(LoadPhaseSetStore.Read(path)!.WaitRanked); // 없을 때는 기존 파일과 같은 모양
        Assert.DoesNotContain("wait_ranked", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRuleVersionSurvivesTheRangeListFileAndIsZeroWithoutTheField()
    {
        string path = _dir.Combine("v.loadphases.json");
        var files = new Dictionary<string, LoadRefillFileStat> { [GamePath] = new(100 * Block, 5) };
        var saved = new LoadPhaseSetFile(DateTimeOffset.UnixEpoch, files, [], 1, WaitRanked: [new LoadPhaseCandidate(GamePath, 4, 1234)]) { WaitRuleVersion = LoadPhaseWaitRank.RuleVersion };

        LoadPhaseSetStore.Write(path, saved);

        Assert.Equal(LoadPhaseWaitRank.RuleVersion, LoadPhaseSetStore.Read(path)!.WaitRuleVersion);
        LoadPhaseSetStore.Write(path, saved with { WaitRuleVersion = 0 });
        Assert.Equal(0, LoadPhaseSetStore.Read(path)!.WaitRuleVersion);
        Assert.Equal(LoadPhaseWaitRank.RuleVersion, LoadPhaseSetBuilder.Build([], Table(GamePath), AnyFile, _ => false, 8, LoadPhaseSetRule.Default, DateTimeOffset.UnixEpoch,
            waitPlays: [Play(1, (0, 2, 90f))], waitCapBlocks: 8).WaitRuleVersion); // 새로 만든 목록은 지금 규칙의 버전
    }

    [Fact]
    public void APartialUpdateRecountsTheRankedSummaryAfterCandidatesThatCouldNotBeAdoptedAreDropped()
    {
        const string other = @"D:\Games\other.bin";
        var baseFiles = new Dictionary<string, LoadRefillFileStat> { [GamePath] = new(100 * Block, 1) };
        var firstLoad = new LoadPhaseSetFile(DateTimeOffset.UnixEpoch, baseFiles, [new LoadPhaseKeySet("1:cod.exe", [(GamePath, 0L, 0.9, 1d)], [], 2)], 2,
            FileReferences: new Dictionary<string, ulong> { [GamePath] = 7 }, ChangeTimes: new Dictionary<string, long> { [GamePath] = 9 });
        var updateFiles = new Dictionary<string, LoadRefillFileStat> { [GamePath] = new(100 * Block, 2), [other] = new(10 * Block, 1) }; // 첫 로딩이 쓰는 파일은 세대가 다름
        var update = new LoadPhaseSetFile(DateTimeOffset.UnixEpoch, updateFiles, [], 2, WaitRanked: [new LoadPhaseCandidate(GamePath, 1, 10), new LoadPhaseCandidate(other, 1, 20)])
        {
            WaitSummary = new LoadPhaseWaitSummary(1, 2, 2, 30, 100),
            WaitRuleVersion = LoadPhaseWaitRank.RuleVersion,
        };

        LoadPhaseSetFile merged = firstLoad.WithMatchRangesFrom(update);

        Assert.Equal([other], merged.WaitRanked!.Select(candidate => candidate.Path));
        Assert.Equal((1L, 20d, 100d), (merged.WaitSummary!.Value.SelectedBlocks, merged.WaitSummary.Value.SelectedScoreUs, merged.WaitSummary.Value.TotalScoreUs));
        Assert.Equal(LoadPhaseWaitRank.RuleVersion, merged.WaitRuleVersion);
    }

    [Fact]
    public void GradesFollowTheCumulativeBytesFilledInScoreOrder()
    {
        Assert.Equal(LoadPhaseWaitRank.TopGrade, LoadPhaseWaitRank.GradeOf(0));
        Assert.Equal(LoadPhaseWaitRank.TopGrade, LoadPhaseWaitRank.GradeOf(LoadPhaseWaitRank.TopTierBytes - 1));
        Assert.Equal(LoadPhaseWaitRank.MidGrade, LoadPhaseWaitRank.GradeOf(LoadPhaseWaitRank.TopTierBytes));
        Assert.Equal(LoadPhaseWaitRank.LowGrade, LoadPhaseWaitRank.GradeOf(LoadPhaseWaitRank.MidTierBytes));
        Assert.InRange(LoadPhaseWaitRank.LowGrade, 0, LoadPhaseWaitRank.MidGrade);
        Assert.InRange(LoadPhaseWaitRank.TopGrade, LoadPhaseWaitRank.MidGrade, LoadPhaseRules.GradeCount - 1);
    }

    [Fact]
    public void ABlockNumberThatDoesNotFitIn32BitsOrARangeThatOverflowsIsSkippedAndSumsKeepTheirPrecision()
    {
        var scores = new Dictionary<long, double>();

        LoadPhaseWaitRank.Spread(scores, 1, (uint.MaxValue + 1L) * Block, 4096, 10); // 블록 번호 2^32: 키의 32비트에 담기지 않음
        LoadPhaseWaitRank.Spread(scores, 1, long.MaxValue - 100, 4096, 10); // 끝 위치가 넘침
        LoadPhaseWaitRank.Spread(scores, 1, 0, 0, 10); // 길이 0
        Assert.Empty(scores);

        LoadPhaseWaitRank.Spread(scores, 1, uint.MaxValue * Block, 4096, 10); // 마지막으로 표현되는 블록
        Assert.Equal(10d, scores[Key(1, uint.MaxValue)]);

        scores[Key(2, 0)] = 16_777_216d; // float 로는 1 을 더해도 변하지 않는 크기
        LoadPhaseWaitRank.Spread(scores, 2, 0, 4096, 1);
        Assert.Equal(16_777_217d, scores[Key(2, 0)]);
    }

    [Fact]
    public void TheNewestLogsAreChosenByStartTimeEvenWhenTheGameKeyOfTheirNameDiffers()
    {
        const string game = "Call_of_Duty"; // 새 이름 Call__of__Duty_ 와 옛 이름 Call_of_Duty_ 이 섞임
        WriteLog(1, [Read(5, 0)], key: "Call_of_Duty"); // 가장 오래된 기록이지만 이름 순으로는 앞섬
        for (int play = 2; play <= 9; play++)
        {
            WriteLog(play, [Read(5, 0)], key: "Call__of__Duty");
        }

        List<LoadPhasePlayRecord> plays = ReadWaits(new LoadPhasePaths(), [], game, [game]);

        Assert.Equal(LoadPhaseRules.ReadPlays, plays.Count);
        Assert.Equal(Enumerable.Range(2, 8).Select(play => Start(play).UtcDateTime), plays.Select(play => play.ObservedAtUtc.UtcDateTime)); // 가장 오래된 첫 기록이 빠짐
    }

    [Fact]
    public void TheLogListFingerprintChangesWithTheLogsAndIsEmptyWithoutAny()
    {
        Assert.Equal(string.Empty, LoadPhaseReader.DiskLogFingerprint(_series, "Foo"));
        WriteLog(1, [Read(5, 0)]);
        string one = LoadPhaseReader.DiskLogFingerprint(_series, "Foo");
        WriteLog(2, [Read(5, 0)]);

        Assert.NotEqual(string.Empty, one);
        Assert.NotEqual(one, LoadPhaseReader.DiskLogFingerprint(_series, "Foo"));
    }

    [Fact]
    public void ACancelRequestStopsReadingTheRowsOfALog()
    {
        WriteLog(1, [Read(5, 0)]);

        _ = Assert.Throws<OperationCanceledException>(() => PerReadDiskReadLogStore.Read(LogPath(1), cancelled: () => true));
    }
}
