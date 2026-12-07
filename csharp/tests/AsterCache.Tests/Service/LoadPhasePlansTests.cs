using AsterCache.Core.Json;
using AsterCache.Core.Plan;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 구간별 집합 파일의 재계산과 예열 목록 교체: 실제 임시 파일로 집합을 만들고, 켜졌을 때만 (추적이 막힌 게임은 제외) 예열 목록·예산 기준이 집합으로 바뀌는지 시험합니다.
[Collection("LoadPhaseStatics")]
public sealed class LoadPhasePlansTests : IDisposable
{
    private const long Block = LoadBoundaries.Block;
    private static readonly DateTimeOffset Origin = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly string _root;
    private readonly string _plans;
    private readonly GameSettings _game;

    public LoadPhasePlansTests()
    {
        LoadPhasePlans.SetRowCacheRunningProbe(_ => false);
        _root = _dir.Combine("Game");
        _plans = _dir.Combine("plans");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_plans);
        foreach (string name in new[] { "a.bin", "b.bin", "c.bin", "match.bin" })
        {
            File.WriteAllBytes(Path.Combine(_root, name), new byte[4 << 20]);
        }

        _game = new GameSettings("Foo", ["foo.exe"], Path.Combine(_plans, "Foo.trace.json"), Path.Combine(_plans, "Foo.plan.json"), _root, [_root], "GAMES", 60);
    }

    public void Dispose()
    {
        PrefetchStreamer.PhaseRows = null;
        PrefetchStreamer.PhaseMark = null;
        LoadPhasePlans.SetRowCacheRunningProbe(_ => false);
        LoadPhasePlans.Forget(_game);
        _dir.Dispose();
    }

    // 플레이: a.bin 의 앞 1 MiB 를 1 초에, b.bin 의 앞 1 MiB 를 5 초에, extra 로 준 파일을 9 초에 읽음. 실행 파일은 starts (관찰 시작 뒤 마이크로초, 기본은 관찰 시작) 에 뜸. 세션 식별자를 돌려줌.
    private string WritePlay(int run, string[]? extra = null, long[]? starts = null, string[]? written = null, int? matchReadSec = null, bool marked = false)
    {
        string logical = Path.Combine(_plans, $"Foo.trace.run{run}.json");
        List<(string File, int Sec)> reads = [("a.bin", 1), ("b.bin", 5), .. (extra ?? []).Select(e => (e, 9))];
        if (matchReadSec is { } matchSecond)
        {
            reads.Add(("match.bin", matchSecond));
        }
        File.WriteAllText(logical, "[" + string.Join(",", reads.Select(r => $"{{\"path\":\"{Path.Combine(_root, r.File).Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"offset\":0,\"length\":1048576,\"t_ms\":{r.Sec * 1000}}}")) + "]");
        DateTimeOffset observed = Origin.AddHours(run);
        string session = Guid.NewGuid().ToString("N");
        string[] names = [.. reads.Select(r => r.File).Distinct()];
        var totals = new IoClassTotals(0, 0, 0);
        var quality = new IoSummaryQuality(totals, 0, totals, default, default, default, default, 0, 0, 0);
        IoSummaryStore.WriteForRun(logical, new IoSummary(observed, observed.AddHours(1), [new IoSummaryWindow(0, 600_000_000)], quality,
            [.. names.Select(n => marked ? Marked(Path.Combine(_root, n)) : new IoSummaryFile(Path.Combine(_root, n)))], [], session, null, 0, observed,
            [.. names.Select(n => new IoSummaryReadMode(Path.Combine(_root, n), 1, 1, 0, 0, 0, 0))], starts ?? [0],
            written is null ? null : [.. written.Select(n => new IoSummaryWriteFile(Path.Combine(_root, n), 1, 4096, 0, 0, 0, 0, [], false))]));
        return session;
    }

    // 추적 당시의 파일 세대 (ID·크기·수정 시각·ChangeTime) 를 남긴 집계의 파일 표 행: 지금 파일의 값.
    private static IoSummaryFile Marked(string path)
    {
        var info = new FileInfo(path);
        long changeTime = FileTimes.ChangeTimeOf(path)?.UtcDateTime.Ticks ?? -1;
        return new IoSummaryFile(path, false, UsnJournal.FileReference(path) ?? 0, info.Length, info.LastWriteTimeUtc.Ticks, changeTime);
    }

    // 지우고 같은 크기로 다시 만들어 수정 시각까지 되돌림: 크기·수정 시각만 보면 같은 파일이지만 파일 ID 는 달라짐.
    private void ReplaceKeepingSizeAndTime(string name)
    {
        string path = Path.Combine(_root, name);
        DateTime written = File.GetLastWriteTimeUtc(path);
        long length = new FileInfo(path).Length;
        File.Delete(path);
        File.WriteAllBytes(path, new byte[length]);
        File.SetLastWriteTimeUtc(path, written);
    }

    private void WriteSeries(int run)
    {
        DateTime local = Origin.AddHours(run).ToLocalTime().DateTime;
        string directory = _dir.Combine("play_series");
        Directory.CreateDirectory(directory);
        File.WriteAllLines(Path.Combine(directory, $"Foo_{local:yyyyMMdd-HHmmss}.csv"),
            ["t_s,game_read_bytes,avail_mib,game_ws_mib,load_phase", .. Enumerable.Range(0, 361).Select(t => $"{t},0,20000,1000,{(t < 60 ? "loading" : "not_loading")}")]);
    }

    [Fact]
    public void RebuildLearnsTheBlocksRepeatedInTwoPhasesAndLogsOnlyTheJustEndedSessionsShare()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        string last = WritePlay(3, ["c.bin"]); // c 는 한 플레이에만 있음

        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, last);

        Assert.StartsWith("load phase sets built from 3 plays (0 left out): 1:? 32 blocks/2 MiB from 3 phases, 0 gap observations", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("match ranges: 0.0 MiB/0 blocks from 0 plays (empty: needs two distinct covered plays; found 0)", lines[1], StringComparison.Ordinal);
        Assert.Equal(["load phase result run3 1:?: need 3 MiB, first reads in memory 100.0%, window 180 s, gap n/a"], lines.Where(line => line.StartsWith("load phase result ", StringComparison.Ordinal))); // 앞선 플레이 (run1·run2) 는 다시 보고하지 않음
        LoadPhaseSetFile file = LoadPhasePlans.Load(_game)!;
        Assert.Equal(["1:?"], file.Keys.Select(k => k.Key));
        Assert.Equal(180d, file.Keys[0].WindowS);
        Assert.Empty(file.MatchBlocks!); // 경기 기록이 없어도 기존 첫 로딩 학습은 그대로 남음
        List<TraceEvent> rows = LoadPhasePlans.Rows(_game)!;
        Assert.Equal(new[] { "a.bin", "b.bin" }, rows.Select(r => Path.GetFileName(r.Path)));
        Assert.All(rows, r => Assert.Equal(1L << 20, r.Length));
        Assert.Contains(LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch), line => line.StartsWith("match ranges: ", StringComparison.Ordinal)); // 세션을 주지 않으면 결과 줄은 없고 경기 집합 상태만 기록
    }

    [Fact]
    public void RunningRowsReuseFileAttributesUntilTheGameStops()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        Func<string, LoadRefillFileStat?> stat = LoadRefillPlans.StatOf(_game);
        int statCalls = 0;
        int referenceCalls = 0;
        Func<string, LoadRefillFileStat?> countedStat = path =>
        {
            statCalls++;
            return stat(path);
        };
        Func<string, ulong?> countedReference = path =>
        {
            referenceCalls++;
            return UsnJournal.FileReference(path);
        };
        LoadPhasePlans.SetRowCacheRunningProbe(_ => true);
        try
        {
            Assert.NotNull(LoadPhasePlans.Rows(_game, countedStat, countedReference));
            int firstStats = statCalls;
            int firstReferences = referenceCalls;
            Assert.NotNull(LoadPhasePlans.Rows(_game, countedStat, countedReference));
            Assert.Equal(firstStats, statCalls);
            Assert.Equal(firstReferences, referenceCalls);

            LoadPhasePlans.SetRowCacheRunningProbe(_ => false);
            Assert.NotNull(LoadPhasePlans.Rows(_game, countedStat, countedReference));
            Assert.Equal(firstStats * 2, statCalls);
            Assert.Equal(firstReferences * 2, referenceCalls);
        }
        finally
        {
            LoadPhasePlans.SetRowCacheRunningProbe(_ => false);
            LoadPhasePlans.Forget(_game);
        }
    }

    [Fact]
    public void APlayBoundaryClearsTheCachedFileGenerationChecks()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        Func<string, LoadRefillFileStat?> stat = LoadRefillPlans.StatOf(_game);
        int statCalls = 0;
        int referenceCalls = 0;
        LoadPhasePlans.SetRowCacheRunningProbe(_ => true);
        try
        {
            Assert.NotNull(LoadPhasePlans.Rows(_game, path =>
            {
                statCalls++;
                return stat(path);
            }, path =>
            {
                referenceCalls++;
                return UsnJournal.FileReference(path);
            }));
            int firstStats = statCalls;
            int firstReferences = referenceCalls;

            LoadPhasePlans.ForgetRows(_game);

            Assert.NotNull(LoadPhasePlans.Rows(_game, path =>
            {
                statCalls++;
                return stat(path);
            }, path =>
            {
                referenceCalls++;
                return UsnJournal.FileReference(path);
            }));
            Assert.Equal(firstStats * 2, statCalls);
            Assert.Equal(firstReferences * 2, referenceCalls);
        }
        finally
        {
            LoadPhasePlans.SetRowCacheRunningProbe(_ => false);
            LoadPhasePlans.Forget(_game);
        }
    }

    [Fact]
    public void RowsAndOpsShareFileGenerationChecksUntilThePlayBoundaryClearsThem()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        LoadPhaseSetFile file = LoadPhasePlans.Load(_game)!;
        string a = Path.Combine(_root, "a.bin");
        if (file.SavedFileReference(a) is null)
        {
            return;
        }

        LoadPhaseKeySet key = Assert.Single(file.Keys);
        Func<string, LoadRefillFileStat?> stat = LoadRefillPlans.StatOf(_game);
        LoadPhasePlans.SetRowCacheRunningProbe(_ => true);
        try
        {
            Assert.NotNull(LoadPhasePlans.Rows(_game, stat, UsnJournal.FileReference));
            ReplaceKeepingSizeAndTime("a.bin");

            List<ReadOp> cached = Assert.IsType<List<ReadOp>>(LoadPhasePlans.Ops(_game, file, key, null, CancellationToken.None));

            Assert.Contains(cached, op => string.Equals(op.Path, a, StringComparison.OrdinalIgnoreCase));

            LoadPhasePlans.ForgetRows(_game);
            List<ReadOp> afterBoundary = Assert.IsType<List<ReadOp>>(LoadPhasePlans.Ops(_game, file, key, null, CancellationToken.None));

            Assert.DoesNotContain(afterBoundary, op => string.Equals(op.Path, a, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(afterBoundary, op => string.Equals(op.Path, Path.Combine(_root, "b.bin"), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            LoadPhasePlans.SetRowCacheRunningProbe(_ => false);
            LoadPhasePlans.Forget(_game);
        }
    }

    [Fact]
    public void RebuildDoesNotReplaceTheSavedSetWhenCancelledJustBeforeSaving()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        string path = LoadPhasePlans.PathOf(_game);
        byte[] previous = File.ReadAllBytes(path);
        _ = WritePlay(3, ["c.bin"]);
        int checks = 0;

        Assert.Throws<OperationCanceledException>(() => LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, out _,
            cancelled: () => ++checks >= 6));

        Assert.Equal(previous, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void TheResultLogFiltersLikeTheEvaluationCommandSoMissingAndPastEndBlocksLeaveTheDenominator()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        string last = WritePlay(3, ["c.bin"]);
        File.WriteAllBytes(Path.Combine(_root, "c.bin"), new byte[64 << 10]); // 지금은 64 KiB 뿐: 1 MiB 읽기의 나머지 15 블록은 파일 끝 밖

        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, last);

        Assert.Contains("need 2 MiB", lines.Single(line => line.StartsWith("load phase result ", StringComparison.Ordinal)), StringComparison.Ordinal); // 2 MiB (a, b) + c 의 첫 블록 1개 = 2.06 → 정수 MiB 2
    }

    [Fact]
    public void RebuildGivesWayWhenAnotherGameStartsAndWritesNothing()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);

        Assert.Throws<OperationCanceledException>(() => LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, null, () => true));

        Assert.False(File.Exists(LoadPhasePlans.PathOf(_game)));
    }

    [Fact]
    public void RebuildCancelsWhileReadingPhaseInputsAndWritesNothing()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        int checks = 0;

        Assert.Throws<OperationCanceledException>(() => LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, null, () => ++checks >= 4));

        Assert.True(checks >= 4);
        Assert.False(File.Exists(LoadPhasePlans.PathOf(_game)));
    }

    [Fact]
    public void RebuildWithOnlyOnePlayRemovesTheStaleFileAndBuildsNothing()
    {
        _ = WritePlay(1);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        Assert.False(File.Exists(LoadPhasePlans.PathOf(_game)));

        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        Assert.True(File.Exists(LoadPhasePlans.PathOf(_game)));
        File.Delete(Path.Combine(_plans, "Foo.trace.run2.json.io.json"));
        string line = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch)[0];

        Assert.StartsWith("load phase sets: none built from 1 plays", line, StringComparison.Ordinal);
        Assert.False(File.Exists(LoadPhasePlans.PathOf(_game)));
    }

    [Fact]
    public void TheLearnedKeysUseTheSameBoundaryRuleAsTheRuntime()
    {
        // 실행 파일이 0 초, 52 초, 700 초에 뜸: 52 초는 열린 구간 (창 180 초) 안이라 흡수, 700 초는 새 구간 = 순서 2 (논리 기록 창 밖이라 쓰지는 못함)
        _ = WritePlay(1, starts: [0, 52_000_000, 700_000_000]);
        var skipped = new List<(string Id, string Reason)>();

        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(_plans, string.Empty, "Foo", 8, new LoadPhasePaths(), skipped);

        Assert.Equal(["1:?"], plays.SelectMany(p => p.Phases).Select(p => p.Key));
        Assert.Equal(("run1 2:?", "no cacheable blocks read in the phase"), Assert.Single(skipped));
    }

    [Fact]
    public void ThePrewarmListAndItsBudgetBasisBecomeThePhaseSetOnlyWhileEnabledAndNotTraceBlocked()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        bool enabled = false;
        bool blocked = false;
        LoadPhasePlans.Connect(() => enabled, _ => blocked);

        // 꺼짐: 계획 파일이 없는 게임이라 예산 기준을 알 수 없음 = 지금 동작
        Assert.Null(PrefetchStreamer.WarmBytes(_game));
        Assert.Null(LoadPhasePlans.SetsOf(_game, () => enabled, _ => blocked));

        enabled = true;
        Assert.Equal(2L << 20, PrefetchStreamer.WarmBytes(_game)); // 집합의 크기가 예열 예산의 기준
        List<ReadOp> ops = PrefetchStreamer.IncumbentPrewarmOps(_game, 0);
        Assert.Equal(2L << 20, ops.Sum(o => o.Length));
        Assert.Equal(2L << 20, PrefetchStreamer.IncumbentPrewarmOps(_game, 1L << 30).Sum(o => o.Length)); // 예산이 넉넉해도 틈을 메워 집합 밖을 더 읽지 않음
        Assert.Equal(new[] { "a.bin", "b.bin" }, ops.Select(o => Path.GetFileName(o.Path)).Order());
        Assert.NotNull(LoadPhasePlans.SetsOf(_game, () => enabled, _ => blocked));

        blocked = true; // 추적이 금지된 게임은 예전에 만든 집합 파일이 남아 있어도 들어가지 않음
        Assert.Null(PrefetchStreamer.WarmBytes(_game));
        Assert.Null(LoadPhasePlans.SetsOf(_game, () => enabled, _ => blocked));

        blocked = false;
        enabled = false; // 켰다 끔: 바로 예전 동작
        Assert.Null(PrefetchStreamer.WarmBytes(_game));
    }

    [Fact]
    public void AGameUpdateInvalidatesTheListAtOnceAndASetWithAllRowsGoneLeavesTheOldListAlone()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        LoadPhasePlans.Connect(() => true, _ => false);
        string before = LoadPhasePlans.ActiveMark(_game)!;
        Assert.Equal(2L << 20, PrefetchStreamer.WarmBytes(_game));

        File.WriteAllBytes(Path.Combine(_root, "b.bin"), new byte[5 << 20]); // 업데이트로 b 가 바뀜: 기다림 없이 바로 반영

        Assert.Equal(1L << 20, PrefetchStreamer.WarmBytes(_game));
        Assert.NotEqual(before, LoadPhasePlans.ActiveMark(_game));
        Assert.Equal(["a.bin"], LoadPhasePlans.Rows(_game)!.Select(r => Path.GetFileName(r.Path)));

        File.WriteAllBytes(Path.Combine(_root, "a.bin"), new byte[5 << 20]); // 남은 행이 모두 빠짐
        Assert.Null(LoadPhasePlans.Rows(_game));
        Assert.Null(LoadPhasePlans.ActiveMark(_game)); // 집합 파일이 남아 있어도 기존 목록의 동작이 달라지지 않음
        Assert.Null(PrefetchStreamer.WarmBytes(_game));
    }

    [Fact]
    public void MatchSelectionParticipatesInItsFingerprint()
    {
        LoadPhaseMatchBlock first = new(@"D:\game\a.bin", 1, 2, 100);
        LoadPhaseMatchBlock changed = first with { Block = 2 };

        Assert.NotEqual(LoadPhasePlans.MatchFingerprint([first]), LoadPhasePlans.MatchFingerprint([changed]));
    }

    [Fact]
    public void RebuildLogsOneMatchSummaryWithBytesBlocksAndContributingPlays()
    {
        string matchPath = Path.Combine(_root, "match.bin");
        File.SetLastWriteTimeUtc(matchPath, Origin.AddDays(-1).UtcDateTime);
        WriteSeries(1);
        WriteSeries(2);
        _ = WritePlay(1, matchReadSec: 300);
        _ = WritePlay(2, matchReadSec: 300);

        List<string> lines = LoadPhasePlans.Rebuild(_game, _dir.Combine("play_series"), DateTimeOffset.UnixEpoch);
        string matchLine = Assert.Single(lines, line => line.StartsWith("match ranges: ", StringComparison.Ordinal));

        Assert.StartsWith("match ranges: 1.0 MiB/16 blocks from 2 plays", matchLine, StringComparison.Ordinal);
        Assert.Equal(16, LoadPhasePlans.Load(_game)!.MatchBlocks!.Count);
    }

    // 디스크 읽기 기록 한 플레이: 경기 창 (60 초 ~ 360 초) 안에 match.bin 의 앞 1 MiB 를 캐시를 거쳐 읽음. 파일 세대는 지금 파일의 것.
    private void WriteDiskLogPlay(string series, int hour, string name = "match.bin")
    {
        DateTimeOffset start = Origin.AddHours(hour);
        string stem = $"Foo_{start.ToLocalTime():yyyyMMdd-HHmmss}";
        File.WriteAllLines(Path.Combine(series, stem + ".csv"), ["t_s,load_phase", .. Enumerable.Range(0, 401).Select(t => $"{t},{(t < 60 ? "loading" : "not_loading")}")]);
        string matchPath = Path.Combine(_root, name);
        const long tick0 = 5_000_000_000;
        var layout = new IoReadLayout([Marked(matchPath)], [new IoReadLayoutRange(1, 1_000_000, 0, 4 << 20, 0)]);
        var snapshot = new PerReadDiskReadSnapshot(start, start.AddSeconds(400),
            [new PerReadDiskRead(tick0 + (100 * System.Diagnostics.Stopwatch.Frequency), 1_000_000, 1, 1 << 20, 100, 0x02, ReadProcessAttribution.GameTree)], 0);

        Assert.True(PerReadDiskReadLogStore.StageForPlay(Path.Combine(series, stem + ".reads.bin"), snapshot, Guid.NewGuid().ToString("N"), new PlayOrigin(start, tick0),
            [_root], layout, 0, null, CancellationToken.None));
    }

    private static string KeysText(LoadPhaseSetFile file) => string.Join(";", file.Keys.Select(k =>
        $"{k.Key}|{k.Phases}|{string.Join(",", k.Blocks)}|{(k.ResidentBlocks is null ? "-" : string.Join(",", k.ResidentBlocks))}"));

    [Fact]
    public void RebuildUsesDiskReadLogsOnlyForMatchRangesAndLeavesTheFirstLoadSetAndVolatileMarksAsWithoutThem()
    {
        File.SetLastWriteTimeUtc(Path.Combine(_root, "match.bin"), Origin.AddDays(-1).UtcDateTime);
        _ = WritePlay(1);
        _ = WritePlay(2);
        string series = _dir.Combine("play_series");
        Directory.CreateDirectory(series);
        _ = LoadPhasePlans.Rebuild(_game, series, DateTimeOffset.UnixEpoch);
        string keysBefore = KeysText(LoadPhasePlans.Load(_game)!);
        Assert.Empty(LoadPhasePlans.Load(_game)!.MatchBlocks!);
        WriteDiskLogPlay(series, 10);
        WriteDiskLogPlay(series, 11);

        List<string> lines = LoadPhasePlans.Rebuild(_game, series, DateTimeOffset.UnixEpoch);

        Assert.Contains("disk read logs for match ranges: 2 used, 0 left out", lines);
        Assert.StartsWith("match ranges: 1.0 MiB/16 blocks from 2 plays", Assert.Single(lines, line => line.StartsWith("match ranges: ", StringComparison.Ordinal)), StringComparison.Ordinal);
        LoadPhaseSetFile file = LoadPhasePlans.Load(_game)!;
        Assert.Equal(16, file.MatchBlocks!.Count);
        Assert.Equal(keysBefore, KeysText(file)); // 첫 로딩 목록·지시 파일 전용 블록은 디스크 기록이 있어도 없어도 같음
        Assert.Equal(2, file.Plays);
        Assert.False(File.Exists(AutoTracer.VolatilePath(_game)));
    }

    // match.bin 의 앞 1 MiB (블록 16 개) 를 읽은 디스크 읽기 기록 한 플레이로 대기 시간 순위를 만들고, match.bin 에 주어진 가변 표시 사유를 붙여 둠 (null 이면 표시 없음).
    private List<string> RebuildWaitRankedWithMark(string? markReason)
    {
        string matchPath = Path.Combine(_root, "match.bin");
        File.SetLastWriteTimeUtc(matchPath, Origin.AddDays(-1).UtcDateTime); // 플레이가 관찰을 시작하기 전에 쓰인 파일
        string series = _dir.Combine("play_series");
        Directory.CreateDirectory(series);
        if (Directory.GetFiles(series, "*.reads.bin").Length == 0)
        {
            WriteDiskLogPlay(series, 10);
        }

        if (markReason is not null)
        {
            File.WriteAllText(AutoTracer.VolatilePath(_game), $"{{\"{Escape(matchPath)}\":\"{markReason}\"}}");
        }

        return LoadPhasePlans.Rebuild(_game, series, DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void AStaleChangeMarkDoesNotKeepAnUnchangedFileOutOfTheWaitRankedListButAWriteMarkStillDoes()
    {
        string matchPath = Path.Combine(_root, "match.bin");

        _ = RebuildWaitRankedWithMark(VolatileFiles.LegacyChangedReason);
        LoadPhaseSetFile stale = LoadPhasePlans.Load(_game)!;

        Assert.Equal(16, stale.WaitRanked!.Count);
        Assert.All(stale.WaitRanked, candidate => Assert.Equal(matchPath, candidate.Path, ignoreCase: true));
        Assert.Equal(100d, stale.WaitSummary!.Value.TotalScoreUs, 3); // 읽기 하나의 지연 (100 마이크로초) 이 블록 16 개에 나뉨

        List<string> lines = RebuildWaitRankedWithMark(VolatileFiles.DirectWriteReason);

        Assert.Null(LoadPhasePlans.Load(_game)?.WaitRanked); // 그 플레이에서 쓰인 파일은 그대로 뺌 (후보가 없으면 범위 목록 파일이 지워짐)
        Assert.Contains(lines, line => line.EndsWith("0.0% of the total wait score", StringComparison.Ordinal));
        Assert.Contains("wait-ranked ranges: left out of the total wait score: 100.0% opened for write", lines);
    }

    [Fact]
    public void ANewWriteObservedForAFileWithAStaleMarkReplacesTheStaleMarkAndTakesTheFileOutOfTheWaitRankedList()
    {
        string matchPath = Path.Combine(_root, "a.bin"); // 첫 로딩에서 읽힌 파일이라 쓰기 관측이 이 파일에 귀속됨
        File.SetLastWriteTimeUtc(matchPath, Origin.AddDays(-1).UtcDateTime);
        File.WriteAllText(AutoTracer.VolatilePath(_game), $"{{\"{Escape(matchPath)}\":\"{VolatileFiles.LegacyChangedReason}\"}}");
        string series = _dir.Combine("play_series");
        Directory.CreateDirectory(series);
        WriteDiskLogPlay(series, 10, "a.bin");
        WriteSeries(1);
        WriteSeries(2);
        _ = WritePlay(1, written: ["a.bin.tmp"]); // 게임이 임시 파일에 써서 a.bin 으로 바꿔 넣음
        _ = WritePlay(2, written: ["a.bin.tmp"]);

        List<string> lines = LoadPhasePlans.Rebuild(_game, series, DateTimeOffset.UnixEpoch);

        Assert.Equal(VolatileFiles.TempReplacedReason, AutoTracer.ReadVolatile(AutoTracer.VolatilePath(_game))[matchPath]); // 낡은 표시를 새 사유가 대신함
        Assert.Contains(lines, line => line.StartsWith("wait-ranked ranges: left out of the total wait score: 100.0% replaced through a temporary file", StringComparison.Ordinal));
        Assert.Null(LoadPhasePlans.Load(_game)?.WaitRanked);
    }

    [Fact]
    public void AFileOverwrittenWithTheSameSizeAndTimeAfterTheListWasSavedIsLeftOutOfTheExportedPlan()
    {
        _ = RebuildWaitRankedWithMark(VolatileFiles.LegacyChangedReason);
        string matchPath = Path.Combine(_root, "match.bin");
        Assert.NotNull(ExportedGame(_game)["set"]); // 바뀌지 않았으면 들어감
        DateTime written = File.GetLastWriteTimeUtc(matchPath);

        Thread.Sleep(50);
        File.WriteAllBytes(matchPath, new byte[4 << 20]); // 같은 크기로 제자리에 덮어쓰면 파일 ID 는 같고 ChangeTime 만 바뀜
        File.SetLastWriteTimeUtc(matchPath, written);

        Assert.Null(ExportedGame(_game)["set"]);
    }

    [Fact]
    public void TheFileQueriesReadTheChangeTimeAgainWhenOnlyItChanged()
    {
        string path = Path.Combine(_root, "c.bin");
        var queries = new ResidentFileQueries();
        DateTime written = File.GetLastWriteTimeUtc(path);
        long? before = queries.Info(path)!.ChangeTimeFileTime;

        Thread.Sleep(50);
        File.WriteAllBytes(path, new byte[4 << 20]);
        File.SetLastWriteTimeUtc(path, written);

        Assert.NotEqual(before, queries.Info(path)!.ChangeTimeFileTime);
    }

    [Fact]
    public void AnUnchangedFileWithAStaleChangeMarkIsExportedAsLiftOnlyAndTheOldRangesStillLeaveItOut()
    {
        _ = RebuildWaitRankedWithMark(VolatileFiles.LegacyChangedReason);

        JObject set = Assert.IsType<JObject>(ExportedGame(_game)["set"]);

        JObject file = Assert.IsType<JObject>(Assert.Single(Assert.IsType<List<object?>>(set["files"])));
        Assert.Equal((Path.Combine(_root, "match.bin"), false, 1L << 20), (file["path"], file["hold"], set["bytes"])); // 매핑은 유지하지 않고 예열만 함

        _ = RebuildWaitRankedWithMark(VolatileFiles.DirectWriteReason);

        Assert.Null(ExportedGame(_game)["set"]);
    }

    [Fact]
    public void TheFileStatOfTheWaitRankingIgnoresOnlyTheStaleChangeMark()
    {
        string a = Path.Combine(_root, "a.bin");
        string b = Path.Combine(_root, "b.bin");
        string c = Path.Combine(_root, "c.bin");
        File.WriteAllText(AutoTracer.VolatilePath(_game), $"{{\"{Escape(a)}\":\"{VolatileFiles.LegacyChangedReason}\",\"{Escape(b)}\":\"{VolatileFiles.DirectWriteReason}\"}}");

        Func<string, LoadRefillFileStat?> earlier = LoadRefillPlans.StatOf(_game);
        Func<string, LoadRefillFileStat?> waitRanked = LoadRefillPlans.StatOf(_game, waitRanked: true);
        Func<string, LoadPhaseWaitNote> note = LoadRefillPlans.WaitNoteOf(_game);

        Assert.Null(earlier(a)); // 기존 방식은 표시가 있으면 지금처럼 뺌
        Assert.NotNull(waitRanked(a));
        Assert.Null(waitRanked(b));
        Assert.NotNull(waitRanked(c));
        Assert.Equal(new LoadPhaseWaitNote(null, RequireFullGeneration: true), note(a));
        Assert.Equal(new LoadPhaseWaitNote(VolatileFiles.DirectWriteReason), note(b));
        Assert.Equal(default, note(c));
    }

    [Fact]
    public void MatchOnlyRebuildKeepsFirstLoadDataAndDropsStaleMatchPathsFromAnotherGeneration()
    {
        string matchPath = Path.Combine(_root, "match.bin");
        File.SetLastWriteTimeUtc(matchPath, Origin.AddDays(-1).UtcDateTime);
        WriteSeries(1);
        WriteSeries(2);
        _ = WritePlay(1, matchReadSec: 300, marked: true);
        _ = WritePlay(2, matchReadSec: 300, marked: true);
        _ = LoadPhasePlans.Rebuild(_game, _dir.Combine("play_series"), DateTimeOffset.UnixEpoch);
        LoadPhaseSetFile built = LoadPhasePlans.Load(_game)!;
        if (built.SavedFileReference(matchPath) is null)
        {
            return;
        }

        LoadPhaseSetFile firstLoad = built with { MatchBlocks = null, MatchPlays = 0 };
        LoadPhaseSetStore.Write(LoadPhasePlans.PathOf(_game), firstLoad);
        LoadPhasePlans.Forget(_game);
        ReplaceKeepingSizeAndTime("match.bin");

        _ = LoadPhasePlans.Rebuild(_game, _dir.Combine("play_series"), DateTimeOffset.UnixEpoch, out bool saved, matchOnly: true);

        LoadPhaseSetFile rebuilt = LoadPhaseSetStore.Read(LoadPhasePlans.PathOf(_game))!;
        Assert.True(saved);
        Assert.Equal(KeysText(firstLoad), KeysText(rebuilt));
        Assert.Equal(firstLoad.FirstLoadPaths().Order(StringComparer.OrdinalIgnoreCase), rebuilt.Files.Keys.Order(StringComparer.OrdinalIgnoreCase));
        Assert.True(rebuilt.FileReferences is null || !rebuilt.FileReferences.ContainsKey(matchPath));
        Assert.True(rebuilt.ChangeTimes is null || !rebuilt.ChangeTimes.ContainsKey(matchPath));
        Assert.Empty(rebuilt.MatchBlocks!);
    }

    [Fact]
    public void MatchOnlyRebuildRefreshesTheGenerationOfAPathOutsideTheFirstLoadSet()
    {
        string matchPath = Path.Combine(_root, "match.bin");
        File.SetLastWriteTimeUtc(matchPath, Origin.AddDays(-1).UtcDateTime);
        WriteSeries(1);
        WriteSeries(2);
        _ = WritePlay(1, matchReadSec: 300, marked: true);
        _ = WritePlay(2, matchReadSec: 300, marked: true);
        _ = LoadPhasePlans.Rebuild(_game, _dir.Combine("play_series"), DateTimeOffset.UnixEpoch);
        LoadPhaseSetFile built = LoadPhasePlans.Load(_game)!;
        if (built.SavedFileReference(matchPath) is not { } savedReference || FileTimes.ChangeTimeOf(matchPath) is not { } currentChangeTime)
        {
            return;
        }

        Assert.DoesNotContain(matchPath, built.FirstLoadPaths());
        var staleReferences = built.FileReferences!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        staleReferences[matchPath] = savedReference == ulong.MaxValue ? 1 : savedReference + 1;
        var staleChangeTimes = built.ChangeTimes!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        staleChangeTimes[matchPath] = currentChangeTime.UtcDateTime.Ticks - 1;
        LoadPhaseSetFile firstLoad = built with { MatchBlocks = null, MatchPlays = 0, FileReferences = staleReferences, ChangeTimes = staleChangeTimes };
        LoadPhaseSetStore.Write(LoadPhasePlans.PathOf(_game), firstLoad);
        LoadPhasePlans.Forget(_game);

        _ = LoadPhasePlans.Rebuild(_game, _dir.Combine("play_series"), DateTimeOffset.UnixEpoch, out bool saved, matchOnly: true);

        LoadPhaseSetFile rebuilt = LoadPhaseSetStore.Read(LoadPhasePlans.PathOf(_game))!;
        Assert.True(saved);
        Assert.Equal(2, rebuilt.MatchPlays);
        Assert.NotEmpty(rebuilt.MatchBlocks!);
        Assert.Equal(UsnJournal.FileReference(matchPath), rebuilt.SavedFileReference(matchPath));
        Assert.Equal(currentChangeTime.UtcDateTime.Ticks, rebuilt.SavedChangeTime(matchPath));
    }

    [Fact]
    public void AFileReplacedWithTheSameSizeAndTimeLeavesTheListAfterTheSetWasSavedAndThePlaysThatReadTheOldOneBeforeLearning()
    {
        _ = WritePlay(1, marked: true);
        _ = WritePlay(2, marked: true);
        if (UsnJournal.FileReference(Path.Combine(_root, "a.bin")) is null)
        {
            return; // 파일 ID 를 읽을 수 없는 볼륨
        }

        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        string a = Path.Combine(_root, "a.bin");
        string b = Path.Combine(_root, "b.bin");
        Assert.Equal([a, b], LoadPhasePlans.Load(_game)!.Keys.SelectMany(k => k.Blocks).Select(block => block.Path).Distinct().Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["a.bin", "b.bin"], LoadPhasePlans.Rows(_game)!.Select(row => Path.GetFileName(row.Path)));
        LoadPhasePlans.Connect(() => true, _ => false);
        string before = LoadPhasePlans.ActiveMark(_game)!;

        ReplaceKeepingSizeAndTime("a.bin"); // 집합을 저장한 뒤의 교체: 크기·수정 시각은 같고 ID 만 다름

        Assert.Equal(["b.bin"], LoadPhasePlans.Rows(_game)!.Select(row => Path.GetFileName(row.Path)));
        Assert.NotEqual(before, LoadPhasePlans.ActiveMark(_game));

        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch); // 학습 전의 교체: 두 플레이가 읽은 a.bin 은 지금 파일과 ID 가 다름

        Assert.Equal([b], LoadPhasePlans.Load(_game)!.Keys.SelectMany(k => k.Blocks).Select(block => block.Path).Distinct());
    }

    // 기본 설정 (load_phase_prewarm_enabled 꺼짐) 으로 지시 파일을 만들어 게임 한 칸을 돌려줌
    private JObject ExportedGame(GameSettings game)
    {
        JObject document = ResidentPlanExporter.BuildDocument(new AsterSettings(50, [game]), _dir.Combine("config.json"), _dir.Combine("play_samples.json"), 1, Origin);
        return Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
    }

    private void LearnFromTwoPlaysOfBigFiles()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        foreach (string name in new[] { "a.bin", "b.bin" })
        {
            File.WriteAllBytes(Path.Combine(_root, name), new byte[32 << 20]); // 내보내기는 16 MiB 미만의 작은 파일을 뺌
            File.SetLastWriteTimeUtc(Path.Combine(_root, name), Origin.UtcDateTime.AddDays(-1)); // 지시 파일 전용 블록은 파일이 바뀌기 전 플레이의 기록을 세지 않으므로 플레이보다 먼저 쓰인 파일로 만듦
        }

        File.WriteAllText(AutoTracer.RawTracePath(_game), "[]"); // 붙들기 규칙은 원시 기록이 있어야 만들어지고, 게임 파일보다 새로워야 함
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void WithTheKeyOffTheExportedPlanOfAnAllowedGameHasTheSetAndIdleWarm()
    {
        LearnFromTwoPlaysOfBigFiles();

        JObject game = ExportedGame(_game);

        Assert.True(game["set"] is not null, string.Join("; ", Assert.IsType<JObject>(game["allow_reasons"]).Select(r => $"{r.Key}={r.Value}")));
        Assert.Equal(true, Assert.IsType<JObject>(game["allow"])["idle_warm"]);
    }

    [Fact]
    public void AFileTheGameWritesInPlaceIsLearnedAsIdleBlocksAndExportedOnlyWhenTheKeyIsOnWithoutChangingTheRestOfTheSet()
    {
        string written = Path.Combine(_root, "w.bin");
        _ = WritePlay(1, ["w.bin"], written: ["w.bin"], marked: false);
        _ = WritePlay(2, ["w.bin"], written: ["w.bin"], marked: false);
        foreach (string name in new[] { "a.bin", "b.bin", "w.bin" })
        {
            File.WriteAllBytes(Path.Combine(_root, name), new byte[32 << 20]);
            File.SetLastWriteTimeUtc(Path.Combine(_root, name), Origin.UtcDateTime.AddDays(-1));
        }

        if (UsnJournal.FileReference(written) is not { } reference)
        {
            return; // 파일 ID 를 읽을 수 없는 볼륨
        }

        // 두 플레이가 같은 파일 (같은 ID) 을 읽었다는 추적 당시의 표지
        foreach (int run in new[] { 1, 2 })
        {
            string logical = Path.Combine(_plans, $"Foo.trace.run{run}.json");
            IoSummary io = IoSummaryStore.Read(IoSummaryStore.RunPath(logical))!;
            IoSummaryStore.WriteForRun(logical, io with { Files = [.. io.Files.Select(file => Marked(file.Path))] });
        }

        File.WriteAllText(AutoTracer.RawTracePath(_game), "[]");
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, out _, idleLift: false);
        LoadPhaseSetFile unlearned = LoadPhasePlans.Load(_game)!;
        Assert.Null(unlearned.IdleBlocks); // 설정이 꺼져 있으면 후보를 모으지 않고 파일 ID 도 남기지 않음
        Assert.Null(unlearned.IdleFileReferences);
        Assert.DoesNotContain("idle_", File.ReadAllText(LoadPhasePlans.PathOf(_game)), StringComparison.Ordinal); // 학습 파일의 모양이 이 기능이 없을 때와 같음
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, out _, idleLift: true);

        LoadPhaseSetFile learned = LoadPhasePlans.Load(_game)!;
        Assert.DoesNotContain(written, learned.Files.Keys, StringComparer.OrdinalIgnoreCase); // 읽기 목록과 파일 세대 표지에는 들어가지 않음
        Assert.DoesNotContain(written, learned.Keys.SelectMany(key => key.Blocks.Concat(key.ResidentBlocks ?? [])).Select(block => block.Path), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(16, learned.IdleBlocks!.Count); // 1 MiB = 64 KiB 블록 16 개, 두 플레이에 되풀이
        Assert.All(learned.IdleBlocks, block => Assert.Equal((written, 2), (block.Path, block.Plays)));
        Assert.Equal(reference, learned.IdleFileReferences![written]);

        JObject off = Assert.IsType<JObject>(ExportedGame(_game)["set"]);
        JObject onDocument = ExportedDocument(new AsterSettings(50, [_game]) { Memory = new MemorySettings(IdleLiftWrittenFiles: true) });
        JObject on = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(onDocument["games"])[0])["set"]);

        Assert.False(off.ContainsKey("idle_only"));
        JObject idle = Assert.IsType<JObject>(on["idle_only"]);
        JObject file = Assert.IsType<JObject>(Assert.Single(Assert.IsType<List<object?>>(idle["files"])));
        Assert.Equal((written, $"0x{reference:x16}", 32L << 20, false), (file["path"], file["file_ref"], file["length"], file["hold"]));
        Assert.Equal([[0L, 0L, 1L << 20]], Assert.IsType<List<object?>>(idle["ranges"]).Select(row => Assert.IsType<List<object?>>(row).Select(cell => Assert.IsType<long>(cell)).ToArray()));
        foreach (string key in new[] { "files", "ranges", "bytes", "cap_bytes", "plays" })
        {
            Assert.Equal(PyJson.Dumps(off[key]), PyJson.Dumps(on[key])); // 키를 켜도 기존 집합은 그대로
        }
    }

    [Fact]
    public void WithoutSetsOrAnyRawTraceTheOldPrewarmListGivesAPriorRangeSetThatKeepsSmallFilesAndLeavesOutOnlyVolatileMarks()
    {
        string a = Path.Combine(_root, "a.bin");
        string b = Path.Combine(_root, "b.bin");
        static string Row(string path) => $"{{\"path\":\"{path.Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"offset\":0,\"length\":1048576}}";
        File.WriteAllText(_game.Trace, $"[{Row(a)},{Row(b)}]"); // 파일은 4 MiB 라 16 MiB 미만이고 원시 기록(쥐기 판정의 바탕)은 없음
        File.WriteAllText(AutoTracer.VolatilePath(_game), $"{{\"{b.Replace("\\", "\\\\", StringComparison.Ordinal)}\":\"changed between runs\"}}");

        JObject set = Assert.IsType<JObject>(ExportedGame(_game)["set"]);

        Assert.Equal("prior_ranges", set["source"]);
        Assert.Equal([a], Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row)["path"]));
        Assert.Equal(1L << 20, set["bytes"]);
    }

    [Fact]
    public void AGameWithPrewarmTurnedOffGetsNoSetAndItsListIsNeverRead()
    {
        string a = Path.Combine(_root, "a.bin");
        File.WriteAllText(_game.Trace, $"[{{\"path\":\"{a.Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"offset\":0,\"length\":1048576}}]");

        JObject game = ExportedGame(_game with { Mode = GameMode.RelocateOnly });

        Assert.Null(game["set"]);
        Assert.Equal("game settings disable prewarm", game["set_problem"]);
        Assert.Equal(false, Assert.IsType<JObject>(game["allow"])["idle_warm"]);
    }

    [Fact]
    public void ARelocateOnlyGameTurnsOffIdleWarmStartTouchAndHoldEvenWithALearnedSetAndKeepsTracing()
    {
        LearnFromTwoPlaysOfBigFiles();
        JObject before = Assert.IsType<JObject>(ExportedGame(_game)["allow"]);
        Assert.Equal(true, before["idle_warm"]); // 같은 학습 결과에서 기본 설정은 예열을 허용함

        JObject game = ExportedGame(_game with { Mode = GameMode.RelocateOnly });

        Assert.Null(game["set"]);
        JObject allow = Assert.IsType<JObject>(game["allow"]);
        Assert.Equal(false, allow["idle_warm"]);
        Assert.Equal(false, allow["start_touch"]);
        Assert.Equal(false, allow["hold"]);
        Assert.Equal(true, allow["trace"]);
    }

    [Fact]
    public void ATraceForbiddenGameKeepsNoSetAndEveryPermissionFalseEvenWithTheSetFileLeftOver()
    {
        LearnFromTwoPlaysOfBigFiles();

        JObject game = ExportedGame(_game with { AntiCheat = "vanguard" });

        Assert.Null(game["set"]);
        JObject allow = Assert.IsType<JObject>(game["allow"]);
        Assert.All(new[] { "idle_warm", "start_touch", "hold", "trace" }, key => Assert.Equal(false, allow[key]));
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);

    [Fact]
    public void AFileTheGameReplacesThroughATemporaryNameIsMarkedVolatileAndLeavesTheSet()
    {
        _ = WritePlay(1, written: ["a.bin.tmp"]); // 게임이 a.bin.tmp 에 쓴 뒤 a.bin 으로 바꿔 넣음 (쓰기 기록에는 임시 이름만 남음)
        _ = WritePlay(2);

        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        string a = Path.Combine(_root, "a.bin");
        IReadOnlyDictionary<string, string> marks = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(_game));
        Assert.Equal(VolatileFiles.TempReplacedReason, marks[a]);
        Assert.Contains(lines, line => line.StartsWith("1 volatile file(s) marked from the plays", StringComparison.Ordinal));
        Assert.Equal([Path.Combine(_root, "b.bin")], LoadPhasePlans.Load(_game)!.Keys.SelectMany(k => k.Blocks).Select(b => b.Path).Distinct()); // 표시한 뒤 만든 집합에는 없음
    }

    [Fact]
    public void AFileChangedAloneBetweenTwoRebuildsIsMarkedVolatile()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        File.WriteAllBytes(Path.Combine(_root, "b.bin"), new byte[5 << 20]); // 한 파일만 (크기가 달라짐)
        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        Assert.Equal(VolatileFiles.ChangedAloneReason, AutoTracer.ReadVolatile(AutoTracer.VolatilePath(_game))[Path.Combine(_root, "b.bin")]); // 파일 ID 가 같은 제자리 덮어쓰기는 확인된 교체가 아님
        Assert.Contains(lines, line => line.StartsWith("1 volatile file(s) marked from the plays", StringComparison.Ordinal));
        Assert.Equal([Path.Combine(_root, "a.bin")], LoadPhasePlans.Load(_game)!.Keys.SelectMany(k => k.Blocks).Select(b => b.Path).Distinct());
    }

    [Fact]
    public void FourFilesChangedTogetherBetweenTwoRebuildsAreAnUpdateAndAreNotMarked()
    {
        File.WriteAllBytes(Path.Combine(_root, "d.bin"), new byte[4 << 20]);
        string[] extra = ["c.bin", "d.bin"];
        _ = WritePlay(1, extra);
        _ = WritePlay(2, extra);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        foreach (string name in new[] { "a.bin", "b.bin", "c.bin", "d.bin" })
        {
            File.WriteAllBytes(Path.Combine(_root, name), new byte[6 << 20]); // 몇 초 안에 넷이 함께 바뀜
        }

        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        Assert.False(File.Exists(AutoTracer.VolatilePath(_game)));
    }

    [Fact]
    public void DiskLogOnlyPathsDoNotBecomeRawReadPathsForVolatileClassification()
    {
        File.SetLastWriteTimeUtc(Path.Combine(_root, "match.bin"), Origin.AddDays(-1).UtcDateTime);
        _ = WritePlay(1, written: ["match.bin.tmp"]);
        _ = WritePlay(2);
        string series = _dir.Combine("play_series");
        Directory.CreateDirectory(series);
        WriteDiskLogPlay(series, 10);
        WriteDiskLogPlay(series, 11);

        List<string> lines = LoadPhasePlans.Rebuild(_game, series, DateTimeOffset.UnixEpoch);

        Assert.False(File.Exists(AutoTracer.VolatilePath(_game)));
        Assert.DoesNotContain(lines, line => line.StartsWith("1 volatile file(s) marked from the plays", StringComparison.Ordinal));
        Assert.NotEmpty(LoadPhasePlans.Load(_game)!.MatchBlocks!);
        Assert.DoesNotContain(Path.Combine(_root, "match.bin"), LoadPhasePlans.Load(_game)!.Keys.SelectMany(key => key.Blocks).Select(block => block.Path), StringComparer.OrdinalIgnoreCase);
    }

    private JObject ExportedDocument(AsterSettings settings) => ResidentPlanExporter.BuildDocument(settings, _dir.Combine("config.json"), _dir.Combine("play_samples.json"), 1, Origin);

    [Fact]
    public void TheExportedSetCarriesVersion3HoldFlagsGradesAndTheFloorFromTheMemorySettings()
    {
        LearnFromTwoPlaysOfBigFiles();

        JObject document = ExportedDocument(new AsterSettings(50, [_game]) { Memory = new MemorySettings(HoldFloorMib: 8192) });

        Assert.Equal(3L, document["version"]);
        Assert.Equal(8192L, Assert.IsType<JObject>(document["limits"])["hold_floor_mib"]);
        JObject set = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0])["set"]);
        Assert.All(Assert.IsType<List<object?>>(set["files"]), row => Assert.Equal(true, Assert.IsType<JObject>(row)["hold"])); // 원시 기록이 있고 32 MiB 라 쥘 수 있음
        Assert.All(Assert.IsType<List<object?>>(set["ranges"]), row => Assert.Equal(4, Assert.IsType<List<object?>>(row).Count));
        Assert.Equal(4096L, Assert.IsType<JObject>(ExportedDocument(new AsterSettings(50, [_game]) { Memory = new MemorySettings(HoldFloorMib: 100) })["limits"])["hold_floor_mib"]); // 범위 밖은 기본값
    }

    [Fact]
    public void WithoutAnyRawTraceTheLearnedFilesStayInTheSetAsLiftOnlyButAVolatileMarkStillLeavesThemOut()
    {
        LearnFromTwoPlaysOfBigFiles();
        File.Delete(AutoTracer.RawTracePath(_game)); // 쥐기 판정을 만들 수 없음
        string b = Path.Combine(_root, "b.bin");
        File.WriteAllText(AutoTracer.VolatilePath(_game), $"{{\"{Escape(b)}\":\"changed between runs\"}}");

        JObject set = Assert.IsType<JObject>(ExportedGame(_game)["set"]);

        Assert.Equal("load_phases", set["source"]);
        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        Assert.Equal([Path.Combine(_root, "a.bin")], files.Select(file => (string)file["path"]!));
        Assert.Equal(false, files[0]["hold"]);
    }

    [Fact]
    public void AStartupRebuildIsWantedOnlyForNewLogsWithoutARankedListAndNotRepeatedForTheSameLogs()
    {
        string series = _dir.Combine("play_series");
        Directory.CreateDirectory(series);

        Assert.False(LoadPhasePlans.WaitRankNeeded(_game, null, series, null)); // 읽기 기록이 없음
        File.WriteAllBytes(Path.Combine(series, "Foo_20261201-010000.reads.bin"), [1, 2, 3]); // 읽을 수 없는 기록
        Assert.True(LoadPhasePlans.WaitRankNeeded(_game, null, series, null));
        Assert.False(LoadPhasePlans.WaitRankNeeded(_game, new LoadPhaseSetFile(Origin, new Dictionary<string, LoadRefillFileStat>(), [], 0,
            WaitRanked: [new LoadPhaseCandidate(Path.Combine(_root, "a.bin"), 0, 1)]) { WaitRuleVersion = LoadPhaseWaitRank.RuleVersion }, series, null)); // 지금 규칙으로 고른 순위 목록이 이미 있음
        Assert.True(LoadPhasePlans.WaitRankNeeded(_game, new LoadPhaseSetFile(Origin, new Dictionary<string, LoadRefillFileStat>(), [], 0,
            WaitRanked: [new LoadPhaseCandidate(Path.Combine(_root, "a.bin"), 0, 1)]) { WaitRuleVersion = LoadPhaseWaitRank.RuleVersion - 1 }, series, null)); // 낮은 버전의 순위 목록은 다시 만듦

        _ = LoadPhasePlans.Rebuild(_game, series, Origin); // 후보가 나오지 않으면 같은 기록 목록의 지문을 적어 둠

        Assert.False(LoadPhasePlans.WaitRankNeeded(_game, null, series, null));
        string markPath = LoadPhasePlans.PathOf(_game) + ".waitrank";
        Assert.EndsWith($"|rule{LoadPhaseWaitRank.RuleVersion}", File.ReadAllText(markPath), StringComparison.Ordinal);
        File.WriteAllText(markPath, File.ReadAllText(markPath).Split('|')[0]); // 규칙 버전을 붙이기 전에 적은 지문
        Assert.True(LoadPhasePlans.WaitRankNeeded(_game, null, series, null)); // 선택 규칙이 바뀌었으니 같은 기록도 다시 시도
        _ = LoadPhasePlans.Rebuild(_game, series, Origin);
        File.WriteAllBytes(Path.Combine(series, "Foo_20261202-010000.reads.bin"), [1, 2, 3]); // 새 기록이 생김
        Assert.True(LoadPhasePlans.WaitRankNeeded(_game, null, series, null));
    }
}
