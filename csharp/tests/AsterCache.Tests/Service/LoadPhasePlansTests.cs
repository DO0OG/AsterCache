using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 구간별 집합 파일의 재계산과 예열 목록 교체: 실제 임시 파일로 집합을 만들고, 켜졌을 때만 예열 목록·예산 기준이 집합으로 바뀌는지 시험합니다.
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

    // 플레이: a.bin 의 앞 1 MiB 를 1 초에, b.bin 의 앞 1 MiB 를 5 초에, extra 로 준 파일을 9 초에 읽음. 실행 파일은 관찰 시작에 뜸.
    private void WritePlay(int run, params string[] extra)
    {
        string logical = Path.Combine(_plans, $"Foo.trace.run{run}.json");
        List<(string File, int Sec)> reads = [("a.bin", 1), ("b.bin", 5), .. extra.Select(e => (e, 9))];
        File.WriteAllText(logical, "[" + string.Join(",", reads.Select(r => $"{{\"path\":\"{Path.Combine(_root, r.File).Replace("\\", "\\\\", StringComparison.Ordinal)}\",\"offset\":0,\"length\":1048576,\"t_ms\":{r.Sec * 1000}}}")) + "]");
        DateTimeOffset observed = Origin.AddHours(run);
        string[] names = [.. reads.Select(r => r.File).Distinct()];
        var totals = new IoClassTotals(0, 0, 0);
        var quality = new IoSummaryQuality(totals, 0, totals, default, default, default, default, 0, 0, 0);
        IoSummaryStore.WriteForRun(logical, new IoSummary(observed, observed.AddHours(1), [new IoSummaryWindow(0, 600_000_000)], quality,
            [.. names.Select(n => new IoSummaryFile(Path.Combine(_root, n)))], [], Guid.NewGuid().ToString("N"), null, 0, observed, [], [0], null));
    }

    [Fact]
    public void RebuildLearnsTheBlocksRepeatedInTwoPhasesAndLogsEachPhasesFirstReadShare()
    {
        WritePlay(1);
        WritePlay(2);
        WritePlay(3, "c.bin"); // c 는 한 플레이에만 있음

        List<string> lines = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        Assert.StartsWith("load phase sets built from 3 plays (0 left out): 1:? 32 blocks/2 MiB from 3 phases, 0 gap observations", lines[0], StringComparison.Ordinal);
        Assert.Equal("load phase result run3 1:?: need 3 MiB, first reads in memory 100.0%, window 180 s, gap n/a", lines[1]);
        LoadPhaseSetFile file = LoadPhasePlans.Load(_game)!;
        Assert.Equal(["1:?"], file.Keys.Select(k => k.Key));
        List<TraceEvent> rows = LoadPhasePlans.Rows(_game)!;
        Assert.Equal(new[] { "a.bin", "b.bin" }, rows.Select(r => Path.GetFileName(r.Path)));
        Assert.All(rows, r => Assert.Equal(1L << 20, r.Length));
    }

    [Fact]
    public void RebuildWithOnlyOnePlayRemovesTheStaleFileAndBuildsNothing()
    {
        WritePlay(1);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        Assert.False(File.Exists(LoadPhasePlans.PathOf(_game)));

        WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        Assert.True(File.Exists(LoadPhasePlans.PathOf(_game)));
        File.Delete(Path.Combine(_plans, "Foo.trace.run2.json.io.json"));
        string line = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch)[0];

        Assert.StartsWith("load phase sets: none built from 1 plays", line, StringComparison.Ordinal);
        Assert.False(File.Exists(LoadPhasePlans.PathOf(_game)));
    }

    [Fact]
    public void ThePrewarmListAndItsBudgetBasisBecomeThePhaseSetOnlyWhileTheHooksAreConnected()
    {
        WritePlay(1);
        WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);

        // 연결 전 (꺼짐): 계획 파일이 없는 게임이라 예산 기준을 알 수 없음 = 지금 동작
        Assert.Null(PrefetchStreamer.WarmBytes(_game));

        PrefetchStreamer.PhaseMark = g => LoadPhasePlans.Load(g) is { Keys.Count: > 0 } ? LoadPhasePlans.Mark(g) : null;
        PrefetchStreamer.PhaseRows = LoadPhasePlans.Rows;

        Assert.Equal(2L << 20, PrefetchStreamer.WarmBytes(_game)); // 집합의 크기가 예열 예산의 기준
        List<ReadOp> ops = PrefetchStreamer.IncumbentPrewarmOps(_game, 0);
        Assert.Equal(2L << 20, ops.Sum(o => o.Length));
        Assert.Equal(new[] { "a.bin", "b.bin" }, ops.Select(o => Path.GetFileName(o.Path)).Order());
        Assert.All(ops, o => Assert.StartsWith(_root, o.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AFileChangedAfterTheSetWasBuiltLosesItsBlocksFromTheList()
    {
        WritePlay(1);
        WritePlay(2);
        _ = LoadPhasePlans.Rebuild(_game, string.Empty, DateTimeOffset.UnixEpoch);
        File.WriteAllBytes(Path.Combine(_root, "b.bin"), new byte[5 << 20]); // 업데이트로 파일이 바뀜
        LoadPhasePlans.Forget(_game);

        List<TraceEvent> rows = LoadPhasePlans.Rows(_game)!;

        Assert.Equal(["a.bin"], rows.Select(r => Path.GetFileName(r.Path)));
    }
}
