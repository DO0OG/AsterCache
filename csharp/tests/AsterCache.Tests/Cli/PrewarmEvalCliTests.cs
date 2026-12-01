using System.Globalization;
using AsterCache.Cli.Commands;
using AsterCache.Core.Json;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Cli;

[Collection(CliTests.VolumeSeam)]
public sealed class PrewarmEvalCliTests : IDisposable
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly Func<string, AsterSettings> _savedSettings = PrewarmEvalCommand.SettingsReader;
    private readonly Func<GameSettings, bool> _savedRunning = PrewarmEvalCommand.GameRunning;

    public void Dispose()
    {
        PrewarmEvalCommand.SettingsReader = _savedSettings;
        PrewarmEvalCommand.GameRunning = _savedRunning;
        _dir.Dispose();
    }

    private string Plans => Path.Combine(_dir.Path, "plans");

    private string FilePath(string name) => Path.Combine(_dir.Path, name);

    private static string Escape(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>
    /// 한 플레이: 논리 트레이스 (파일 name 의 첫 블록을 sec 초에 읽음) 와 그 지문을 단 집계. observed 는 집계의 관찰 시작이고 실행 파일은 그 시각에 뜸.
    /// rows 는 디스크 읽기 (파일 name, 블록 번호, 관찰 시작 뒤 마이크로초). coveredSeconds 는 논리 기록 창의 길이.
    /// </summary>
    private void WritePlay(int run, DateTimeOffset observed, (string File, int Sec)[] reads, (string File, long Block, long Us)[]? rows = null, int coveredSeconds = 600,
        long eventsLost = 0, string? sessionId = null, IReadOnlyList<IoSummaryReadMode>? readModes = null)
    {
        Directory.CreateDirectory(Plans);
        string logical = Path.Combine(Plans, $"Foo.trace.run{run}.json");
        File.WriteAllText(logical, "[" + string.Join(",", reads.Select(r => $"{{\"path\":\"{Escape(FilePath(r.File))}\",\"offset\":0,\"length\":65536,\"t_ms\":{r.Sec * 1000}}}")) + "]");
        string[] names = [.. reads.Select(r => r.File).Concat((rows ?? []).Select(r => r.File)).Distinct()];
        IoSummaryRow[] summaryRows = [.. (rows ?? []).Select(r => new IoSummaryRow(Array.IndexOf(names, r.File), r.Block, 1, 4096, 10, 10, r.Us, 1))];
        IoClassTotals totals = new(summaryRows.Length, summaryRows.Sum(r => r.Bytes), 0);
        var quality = new IoSummaryQuality(totals, 0, totals, default, default, default, default, 0, 0, eventsLost);
        IoSummaryStore.WriteForRun(logical, new IoSummary(observed, observed.AddHours(1), [new IoSummaryWindow(0, coveredSeconds * 1_000_000L)], quality,
            [.. names.Select(n => new IoSummaryFile(FilePath(n)))], summaryRows, sessionId ?? Guid.NewGuid().ToString("N"), null, 0, observed, readModes, [0], null));
    }

    private (int Code, string Out, string Err) Eval(params string[] extra) =>
        CliTests.Run([.. new[] { "prewarm-eval", "--game", "Foo", "--data-dir", _dir.Path, "--layout", "none", "--seek-ms", "10", "--transfer-mbps", "100" }, .. extra]);

    // 시간 순서 1~4: a, b 는 늘, c 는 앞 둘, x 는 셋째에만 있음. 마지막 플레이는 a, b, c 와 d (집합에 없음)
    private void WriteFour(int[] runNumbers)
    {
        WritePlay(runNumbers[0], Origin.AddHours(1), [("a.bin", 1), ("b.bin", 2), ("c.bin", 3)]);
        WritePlay(runNumbers[1], Origin.AddHours(2), [("a.bin", 1), ("b.bin", 2), ("c.bin", 3)]);
        WritePlay(runNumbers[2], Origin.AddHours(3), [("a.bin", 1), ("b.bin", 2), ("x.bin", 4)]);
        WritePlay(runNumbers[3], Origin.AddHours(4), [("a.bin", 1), ("b.bin", 2), ("c.bin", 3), ("d.bin", 9)]);
    }

    private static JObject PhaseAt(JObject root, int index) => (JObject)((List<object?>)root["phases"]!)[index]!;

    private static JObject MethodOf(JObject phase, string name) => ((List<object?>)phase["methods"]!).Cast<JObject>().Single(m => (string?)m["name"] == name);

    [Fact]
    public void EvaluatesTheLastPlayFromTheThreeBeforeItAndWritesTableAndJson()
    {
        WriteFour([1, 2, 3, 4]);
        string json = _dir.Combine("out.json");

        (int code, string output, string error) = Eval("--json", json);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.Contains("4 plays read in time order", output, StringComparison.Ordinal);
        Assert.Contains("1 evaluated", output, StringComparison.Ordinal);
        JObject root = (JObject)JsonRead.ReadFile(json)!;
        JObject phase = PhaseAt(root, 0);
        Assert.Equal("run4 1:?", phase["id"]);
        Assert.Equal(3L, phase["history_phases"]);
        JObject all = MethodOf(phase, "preloaded-100%"); // 앞선 셋에서 두 번 이상 나온 a, b, c 가 모두 남아 있으면 필요 4 블록 가운데 3 개
        Assert.Equal(0.75, (double)all["timely_share"]!, 9);
        Assert.Equal(0.0, (double)all["waste_share"]!, 9);
        JObject current = MethodOf(phase, "current"); // 디스크 읽기가 없으니 모두 제때, 잴 수 없는 값은 n/a (null)
        Assert.Equal(1.0, (double)current["timely_share"]!, 9);
        Assert.Null(current["peak_unused_mib"]);
        Assert.Null(current["evicted_mib"]);
    }

    [Fact]
    public void OrdersPlaysByTheTimeInTheirSummariesAndLeavesOutUnorderableAndDuplicateOnes()
    {
        // 회차 번호와 시간 순서가 반대, 세션이 같은 회차 하나, 집계가 없는 회차 하나
        WriteFour([4, 3, 2, 1]);
        string session = Guid.NewGuid().ToString("N");
        WritePlay(5, Origin.AddHours(5), [("a.bin", 1)], sessionId: session);
        WritePlay(6, Origin.AddHours(6), [("a.bin", 1)], sessionId: session);
        File.WriteAllText(Path.Combine(Plans, "Foo.trace.run7.json"), "[]");

        (_, string output, _) = Eval();

        Assert.Contains("skipped run6: duplicate of run5", output, StringComparison.Ordinal);
        Assert.Contains("skipped run7: no I/O summary: the play order cannot be known", output, StringComparison.Ordinal);
        // 시간순 넷째 (회차 1) 와 다섯째 (회차 5) 가 평가됨, 회차 4 는 가장 이른 플레이라 평가되지 않음
        Assert.Equal(["run1", "run5"], output.Split('\n').Where(l => l.StartsWith("run", StringComparison.Ordinal)).Select(l => l.Split(' ')[0]));
    }

    [Fact]
    public void ChangingTheLatestPlayNeverChangesEarlierEvaluations()
    {
        // 시간순으로 다섯째인 회차 1 (회차 번호는 가장 작음) 의 기록과 캐시 없는 읽기 목록을 바꿔도 넷째의 평가는 한 글자도 달라지지 않음
        WritePlay(5, Origin.AddHours(1), [("a.bin", 1), ("b.bin", 2)]);
        WritePlay(4, Origin.AddHours(2), [("a.bin", 1), ("b.bin", 2)]);
        WritePlay(3, Origin.AddHours(3), [("a.bin", 1), ("b.bin", 2)]);
        WritePlay(2, Origin.AddHours(4), [("a.bin", 1), ("b.bin", 2), ("c.bin", 3)]);
        string latestSession = Guid.NewGuid().ToString("N");
        WritePlay(1, Origin.AddHours(5), [("a.bin", 1), ("c.bin", 3)], sessionId: latestSession);
        string before = _dir.Combine("before.json");
        Eval("--json", before);

        WritePlay(1, Origin.AddHours(5), [("z.bin", 1), ("y.bin", 3), ("a.bin", 5)], sessionId: latestSession,
            readModes: [new IoSummaryReadMode(FilePath("a.bin"), 0, 0, 9, 65536 * 9, 0, 0)]);
        string after = _dir.Combine("after.json");
        Eval("--json", after);

        JObject first = (JObject)JsonRead.ReadFile(before)!;
        JObject second = (JObject)JsonRead.ReadFile(after)!;
        Assert.Equal(2, ((List<object?>)first["phases"]!).Count);
        Assert.Equal(PyJson.Dumps(PhaseAt(first, 0)), PyJson.Dumps(PhaseAt(second, 0)));
        Assert.NotEqual(PyJson.Dumps(PhaseAt(first, 1)), PyJson.Dumps(PhaseAt(second, 1))); // 마지막 플레이 자신의 평가는 달라짐
    }

    [Fact]
    public void TheExecutableStartIsTheZeroOfEverythingEvenWhenTheLoadingStartedEarlierAndSecondsAreMissing()
    {
        // 초 단위 기록은 시계 시각 12:00:00 에 시작, 로딩 판정은 0 초에 시작하고 실행 파일은 10 초에 뜸 (집계의 관찰 시작). 50 초 행이 빠져 있음
        DateTimeOffset csvStart = new(Origin.Year, Origin.Month, Origin.Day, 12, 0, 0, TimeSpan.Zero);
        DateTime local = csvStart.ToLocalTime().DateTime;
        Directory.CreateDirectory(Path.Combine(_dir.Path, "play_series"));
        string csv = Path.Combine(_dir.Path, "play_series", $"Foo_{local:yyyyMMdd-HHmmss}.csv");
        File.WriteAllLines(csv, ["t_s,game_read_bytes,avail_mib,game_ws_mib,load_phase", .. Enumerable.Range(0, 130).Where(t => t != 50).Select(t =>
            string.Create(CultureInfo.InvariantCulture, $"{t},{(t == 3 ? 500L << 20 : t == 14 ? 100L << 20 : 0L)},20000,1000,{(t <= 100 ? "loading" : "not_loading")}"))]);
        WritePlay(1, csvStart.AddSeconds(10), [("a.bin", 11), ("b.bin", 40)]);
        string json = _dir.Combine("out.json");

        Eval("--json", json);

        JObject input = (JObject)((List<object?>)((JObject)JsonRead.ReadFile(json)!)["inputs"]!)[0]!;
        Assert.Equal(90.0, (double)input["window_s"]!, 6); // 실행 파일이 뜬 10 초부터 로딩이 끝나는 100 초까지
        Assert.Equal(4.0, (double)input["gap_s"]!, 6); // 3 초의 500 MiB 는 실행 파일 앞이라 세지 않고, 14 초의 100 MiB 는 실행 파일 뒤 4초
        Assert.EndsWith(".csv", (string)input["window_source"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void CurrentMethodCountsOnlyDiskReadsThatMatchTheFirstLogicalRead()
    {
        WritePlay(1, Origin.AddHours(1), [("a.bin", 1)]);
        WritePlay(2, Origin.AddHours(2), [("a.bin", 1)]);
        WritePlay(3, Origin.AddHours(3), [("a.bin", 1)]);
        // 필요 블록 다섯 개: a(1초) 디스크 읽기 1.05초 = 기다림, b(50초) 디스크 읽기 5초 = 앞선 읽기라 이미 메모리에 있었음, c(3초) 디스크 읽기 30초 = 뒤의 다시 읽기,
        // d(4초) 디스크 읽기 4.2초 = 기다림, e(5초) 디스크 읽기 없음
        WritePlay(4, Origin.AddHours(4), [("a.bin", 1), ("b.bin", 50), ("c.bin", 3), ("d.bin", 4), ("e.bin", 5)],
            [("a.bin", 0, 1_050_000), ("b.bin", 0, 5_000_000), ("c.bin", 0, 30_000_000), ("d.bin", 0, 4_200_000)]);
        string json = _dir.Combine("out.json");

        Eval("--json", json);

        JObject current = MethodOf(PhaseAt((JObject)JsonRead.ReadFile(json)!, 0), "current");
        Assert.Equal(0.6, (double)current["timely_share"]!, 9);
    }

    [Fact]
    public void PlaysWhoseDiskSummaryCannotBeTrustedAreNotComparable()
    {
        WriteFour([1, 2, 3, 4]);
        WritePlay(4, Origin.AddHours(4), [("a.bin", 1), ("b.bin", 2), ("c.bin", 3), ("d.bin", 9)], eventsLost: 5);
        string json = _dir.Combine("out.json");

        (_, string output, _) = Eval("--json", json);

        JObject current = MethodOf(PhaseAt((JObject)JsonRead.ReadFile(json)!, 0), "current");
        Assert.Null(current["timely_share"]);
        Assert.Contains("disk events were lost", (string)current["note"]!, StringComparison.Ordinal);
        Assert.Contains("1 not comparable with the current method", output, StringComparison.Ordinal);
    }

    [Fact]
    public void NeverWritesToThePlansFolderAndNeverOverwritesAnExistingFile()
    {
        WriteFour([1, 2, 3, 4]);
        string trace = Path.Combine(Plans, "Foo.trace.run1.json");
        string traceBefore = File.ReadAllText(trace);
        string elsewhere = _dir.Combine("existing.json");
        File.WriteAllText(elsewhere, "keep");
        string[] before = [.. Directory.GetFiles(Plans).Order().Select(f => $"{f}|{new FileInfo(f).Length}|{File.GetLastWriteTimeUtc(f).Ticks}")];

        (int overTrace, _, string error) = Eval("--json", trace);
        (int overOther, _, _) = Eval("--json", elsewhere);
        (int insidePlans, _, _) = Eval("--json", Path.Combine(Plans, "new.json"));
        (int ok, _, _) = Eval("--json", _dir.Combine("fresh.json"));

        Assert.Equal(2, overTrace);
        Assert.Contains("never overwrites", error, StringComparison.Ordinal);
        Assert.Equal(2, overOther);
        Assert.Equal(2, insidePlans);
        Assert.Equal(0, ok);
        Assert.Equal(traceBefore, File.ReadAllText(trace));
        Assert.Equal("keep", File.ReadAllText(elsewhere));
        Assert.False(File.Exists(Path.Combine(Plans, "new.json")));
        Assert.Equal(before, Directory.GetFiles(Plans).Order().Select(f => $"{f}|{new FileInfo(f).Length}|{File.GetLastWriteTimeUtc(f).Ticks}"));
    }

    [Fact]
    public void ReportsFailureWhenThereAreTooFewPlaysAndSkipsPlaysTheTraceDoesNotCoverOrThatDoNotBelongToTheirSummary()
    {
        WritePlay(1, Origin.AddHours(1), [("a.bin", 1)]);
        WritePlay(2, Origin.AddHours(2), [("a.bin", 1)]);
        WritePlay(3, Origin.AddHours(3), [("a.bin", 1)], coveredSeconds: 10); // 창을 덮지 않음
        WritePlay(4, Origin.AddHours(4), [("a.bin", 1)]);
        File.WriteAllText(Path.Combine(Plans, "Foo.trace.run4.json"), "[{\"path\":\"x\",\"offset\":0,\"length\":65536,\"t_ms\":1}]"); // 집계의 지문과 달라짐

        (int code, string output, _) = Eval();

        Assert.Equal(1, code);
        Assert.Contains("run3 1:?: the logical trace does not cover the phase", output, StringComparison.Ordinal);
        Assert.Contains("skipped run4: the I/O summary is not of this trace", output, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOutOfRangeReadLengthLeavesThePlayOut()
    {
        string logical = Path.Combine(Plans, "Foo.trace.run1.json");
        WritePlay(1, Origin.AddHours(1), [("a.bin", 1)]);
        File.WriteAllText(logical, "[{\"path\":\"x\",\"offset\":0,\"length\":99999999999999,\"t_ms\":1}]");
        IoSummaryStore.WriteForRun(logical, IoSummaryStore.Read(IoSummaryStore.RunPath(logical))!); // 바뀐 트레이스의 지문으로 다시 씀

        (_, string output, _) = Eval();

        Assert.Contains("skipped run1: damaged trace (read range out of bounds", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesWithoutADiskModelAndRejectsBadOptions()
    {
        WriteFour([1, 2, 3, 4]);

        (int noModel, _, string error) = CliTests.Run("prewarm-eval", "--game", "Foo", "--data-dir", _dir.Path, "--layout", "none");
        (int badGap, _, _) = Eval("--gap", "soon");
        (int badLayout, _, _) = Eval("--layout", "maybe");

        Assert.Equal(2, noModel);
        Assert.Contains("no calibrated disk model", error, StringComparison.Ordinal);
        Assert.Equal(2, badGap);
        Assert.Equal(2, badLayout);
    }

    [Fact]
    public void LayoutQueryIsRefusedWhileARegisteredGameRuns()
    {
        WriteFour([1, 2, 3, 4]);
        File.WriteAllText(_dir.Combine("config.json"), "settings are supplied by the test reader");
        string root = _dir.Combine("game");
        Directory.CreateDirectory(root);
        var game = new GameSettings("Foo", ["foo.exe"], Path.Combine(Plans, "Foo.trace.json"), Path.Combine(Plans, "Foo.plan.json"), root, [root], "GAMES", 60);
        PrewarmEvalCommand.SettingsReader = _ => new AsterSettings(SettingsStore.DefaultPollMs, [game]);
        PrewarmEvalCommand.GameRunning = _ => true;

        (int code, string output, _) = CliTests.Run("prewarm-eval", "--game", "Foo", "--data-dir", _dir.Path, "--seek-ms", "10", "--transfer-mbps", "100");

        Assert.Equal(1, code);
        Assert.Contains("game_running", output, StringComparison.Ordinal);
    }
}
