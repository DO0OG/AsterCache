using AsterCache.Core.Json;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tests.Windows;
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
        _root = _dir.Combine("Game");
        _plans = _dir.Combine("plans");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_plans);
        foreach (string name in new[] { "a.bin", "b.bin", "c.bin" })
        {
            File.WriteAllBytes(Path.Combine(_root, name), new byte[4 << 20]);
        }

        _game = new GameSettings("Foo", ["foo.exe"], Path.Combine(_plans, "Foo.trace.json"), Path.Combine(_plans, "Foo.plan.json"), _root, [_root], "GAMES", 60);
    }

    public void Dispose()
    {
        PrefetchStreamer.PhaseRows = null;
        PrefetchStreamer.PhaseMark = null;
        LoadPhasePlans.Forget(_game);
        _dir.Dispose();
    }

    // 플레이: a.bin 의 앞 1 MiB 를 1 초에, b.bin 의 앞 1 MiB 를 5 초에, extra 로 준 파일을 9 초에 읽음. 실행 파일은 starts (관찰 시작 뒤 마이크로초, 기본은 관찰 시작) 에 뜸. 세션 식별자를 돌려줌.
    private string WritePlay(int run, string[]? extra = null, long[]? starts = null)
    {
        string logical = Path.Combine(_plans, $"Foo.trace.run{run}.json");
        List<(string File, int Sec)> reads = [("a.bin", 1), ("b.bin", 5), .. (extra ?? []).Select(e => (e, 9))];
        File.WriteAllText(logical, "[" + string.Join(",", reads.Select(r => $"{{\"path\":\"{Path.Combine(_root, r.File).Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"offset\":0,\"length\":1048576,\"t_ms\":{r.Sec * 1000}}}")) + "]");
        DateTimeOffset observed = Origin.AddHours(run);
        string session = Guid.NewGuid().ToString("N");
        string[] names = [.. reads.Select(r => r.File).Distinct()];
        var totals = new IoClassTotals(0, 0, 0);
        var quality = new IoSummaryQuality(totals, 0, totals, default, default, default, default, 0, 0, 0);
        IoSummaryStore.WriteForRun(logical, new IoSummary(observed, observed.AddHours(1), [new IoSummaryWindow(0, 600_000_000)], quality,
            [.. names.Select(n => new IoSummaryFile(Path.Combine(_root, n)))], [], session, null, 0, observed, [], starts ?? [0], null));
        return session;
    }

    [Fact]
    public void RebuildLearnsTheBlocksRepeatedInTwoPhasesAndLogsOnlyTheJustEndedSessionsShare()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        string last = WritePlay(3, ["c.bin"]); // c 는 한 플레이에만 있음

        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, last);

        Assert.StartsWith("load phase sets built from 3 plays (0 left out): 1:? 32 blocks/2 MiB from 3 phases, 0 gap observations", lines[0], StringComparison.Ordinal);
        Assert.Equal(["load phase result run3 1:?: need 3 MiB, first reads in memory 100.0%, window 180 s, gap n/a"], lines.Skip(1)); // 앞선 플레이 (run1·run2) 는 다시 보고하지 않음
        LoadPhaseSetFile file = LoadPhasePlans.Load(_game)!;
        Assert.Equal(["1:?"], file.Keys.Select(k => k.Key));
        Assert.Equal(180d, file.Keys[0].WindowS);
        List<TraceEvent> rows = LoadPhasePlans.Rows(_game)!;
        Assert.Equal(new[] { "a.bin", "b.bin" }, rows.Select(r => Path.GetFileName(r.Path)));
        Assert.All(rows, r => Assert.Equal(1L << 20, r.Length));
        Assert.Single(LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch)); // 세션을 주지 않으면 결과 줄이 없음
    }

    [Fact]
    public void TheResultLogFiltersLikeTheEvaluationCommandSoMissingAndPastEndBlocksLeaveTheDenominator()
    {
        _ = WritePlay(1);
        _ = WritePlay(2);
        string last = WritePlay(3, ["c.bin"]);
        File.WriteAllBytes(Path.Combine(_root, "c.bin"), new byte[64 << 10]); // 지금은 64 KiB 뿐: 1 MiB 읽기의 나머지 15 블록은 파일 끝 밖

        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch, last);

        Assert.Contains("need 2 MiB", lines[1], StringComparison.Ordinal); // 2 MiB (a, b) + c 의 첫 블록 1개 = 2.06 → 정수 MiB 2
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
    public void ATraceForbiddenGameKeepsNoSetAndEveryPermissionFalseEvenWithTheSetFileLeftOver()
    {
        LearnFromTwoPlaysOfBigFiles();

        JObject game = ExportedGame(_game with { AntiCheat = "vanguard" });

        Assert.Null(game["set"]);
        JObject allow = Assert.IsType<JObject>(game["allow"]);
        Assert.All(new[] { "idle_warm", "start_touch", "hold", "trace" }, key => Assert.Equal(false, allow[key]));
    }
}
