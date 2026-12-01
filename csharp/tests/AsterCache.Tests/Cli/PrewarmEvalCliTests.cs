using AsterCache.Cli.Commands;
using AsterCache.Core.Json;
using AsterCache.Core.Settings;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Cli;

[Collection(CliTests.VolumeSeam)]
public sealed class PrewarmEvalCliTests : IDisposable
{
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

    // 한 플레이의 논리 트레이스: 파일 file 의 첫 블록을 sec 초에 읽음. 마지막 줄은 구간 창 (180 초) 밖의 읽기로, 트레이스가 창을 덮었다는 표시입니다.
    private void WriteRun(int run, params (string File, int Sec)[] reads)
    {
        Directory.CreateDirectory(Plans);
        string rows = string.Join(",", reads.Select(r => $"{{\"path\":\"{Escape(Path.Combine(_dir.Path, r.File))}\",\"offset\":0,\"length\":65536,\"t_ms\":{r.Sec * 1000}}}"));
        File.WriteAllText(Path.Combine(Plans, $"Foo.trace.run{run}.json"), $"[{rows},{{\"path\":\"{Escape(Path.Combine(_dir.Path, "late.bin"))}\",\"offset\":0,\"length\":65536,\"t_ms\":200000}}]");
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);

    private (int Code, string Out, string Err) Eval(params string[] extra) =>
        CliTests.Run([.. new[] { "prewarm-eval", "--game", "Foo", "--data-dir", _dir.Path, "--layout", "none", "--seek-ms", "10", "--transfer-mbps", "100" }, .. extra]);

    private void WriteFourRuns()
    {
        WriteRun(1, ("a.bin", 1), ("b.bin", 2), ("c.bin", 3));
        WriteRun(2, ("a.bin", 1), ("b.bin", 2), ("c.bin", 3));
        WriteRun(3, ("a.bin", 1), ("b.bin", 2), ("x.bin", 4));
        WriteRun(4, ("a.bin", 1), ("b.bin", 2), ("c.bin", 3), ("d.bin", 9));
    }

    [Fact]
    public void EvaluatesTheLastPlayFromTheThreeBeforeItAndWritesTableAndJson()
    {
        WriteFourRuns();
        string json = _dir.Combine("out.json");

        (int code, string output, string error) = Eval("--json", json);

        Assert.Equal(0, code);
        Assert.Equal(string.Empty, error);
        Assert.Contains("4 plays read, 1 evaluated", output, StringComparison.Ordinal);
        Assert.Contains("preloaded-100%", output, StringComparison.Ordinal);
        JObject root = (JObject)JsonRead.ReadFile(json)!;
        JObject play = (JObject)((List<object?>)root["plays"]!)[0]!;
        Assert.Equal("run4", play["id"]);
        Assert.Equal(3L, play["history_plays"]);
        List<object?> methods = (List<object?>)play["methods"]!;
        JObject all = (JObject)methods[^1]!; // preloaded-100%: 앞선 셋에서 두 번 이상 나온 a, b, c 가 모두 남아 있으면 필요 4 블록 가운데 3 개
        Assert.Equal("preloaded-100%", all["name"]);
        Assert.Equal(0.75, (double)all["timely_share"]!, 9);
        Assert.Equal(0.0, (double)all["waste_share"]!, 9);
        Assert.Equal(0.0, (double)((JObject)methods[0]!)["peak_unused_mib"]!, 9);
    }

    [Fact]
    public void NeverWritesToThePlansFolder()
    {
        WriteFourRuns();
        string[] before = [.. Directory.GetFiles(Plans).Order().Select(f => $"{f}|{new FileInfo(f).Length}|{File.GetLastWriteTimeUtc(f).Ticks}")];

        Eval("--json", _dir.Combine("out.json"));

        Assert.Equal(before, Directory.GetFiles(Plans).Order().Select(f => $"{f}|{new FileInfo(f).Length}|{File.GetLastWriteTimeUtc(f).Ticks}"));
        Assert.Equal(4, Directory.GetFiles(Plans).Length);
    }

    [Fact]
    public void ReportsFailureWhenThereAreTooFewPlaysAndSkipsPlaysTheTraceDoesNotCover()
    {
        WriteRun(1, ("a.bin", 1));
        WriteRun(2, ("a.bin", 1));
        File.WriteAllText(Path.Combine(Plans, "Foo.trace.run3.json"), "[{\"path\":\"x\",\"offset\":0,\"length\":65536,\"t_ms\":5000}]"); // 창을 덮지 않음

        (int code, string output, _) = Eval();

        Assert.Equal(1, code);
        Assert.Contains("skipped run3: the logical trace does not cover the phase", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesWithoutADiskModelAndRejectsBadOptions()
    {
        WriteFourRuns();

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
        WriteFourRuns();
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
