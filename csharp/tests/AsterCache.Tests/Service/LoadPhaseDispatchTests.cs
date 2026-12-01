using System.Diagnostics;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Prefetch;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 로딩 구간별 집합 경로: 켜짐·꺼짐, 대상 게임과 아닌 게임, 틈 예산과 관측 부족, 큰 읽기 시작, 흡수, 메모리 예산, 로그 형식을 가짜 시계와 가짜 스트리머로 시험합니다.
public sealed class LoadPhaseDispatchTests
{
    private static readonly GameSettings Game = Games.Make("cod", "cod.exe", "sp26-cod.exe", "Battle.net.exe");

    private readonly PhaseFakeStreamer _streamer = new();
    private readonly ListLog _log = new();
    private readonly List<(int Pid, string Exe, long Bytes)> _counters = [(5, "cod.exe", 0)];
    private double _sec;
    private bool _enabled = true;
    private long _available = 20_000;
    private double? _resident = 0.5;
    private IReadOnlyList<(int Pid, string Exe)> _processes = [(5, "cod.exe")];
    private LoadPhaseSetFile? _sets;

    public LoadPhaseDispatchTests()
    {
        _sets = SetFile([3, 4, 5]); // 틈 관측 셋: 아래 사분위 3 초
        _streamer.PhaseOps = [.. Enumerable.Range(0, 6).Select(i => new ReadOp($@"D:\Games\cod\p{i}.bin", 0, 64L << 20))]; // 384 MiB, 묶음마다 64 MiB
    }

    private static LoadPhaseSetFile SetFile(double[] gaps) =>
        new(DateTimeOffset.UnixEpoch, new Dictionary<string, LoadRefillFileStat>(), [new LoadPhaseKeySet("1:cod.exe", [(@"D:\Games\cod\p0.bin", 0, 1, 1)], gaps, 3)], 3);

    private GameDispatcher Dispatcher() =>
        new([Game], _streamer, _log, () => DateTimeOffset.UnixEpoch.AddSeconds(_sec), new DispatchEnv
        {
            OtherProcesses = (g, s) => DispatchEnv.RegisteredOthers(g, _processes, s.Pid),
            Age = s => TimeSpan.FromSeconds(_sec - s.Timestamp),
            ReadCounters = _ => [.. _counters.Select(c => (c.Pid, c.Bytes))],
            ReadCountersWithExeNames = _ => [.. _counters],
            Timestamp = () => (long)(_sec * Stopwatch.Frequency),
            Sleep = (span, _) => _sec += span.TotalSeconds,
            AvailableMib = () => _available,
            LoadPhasePrewarmEnabled = () => _enabled,
            ResidentShare = (_, _, _) => _resident,
            PhysicalRamMib = () => 32768,
        })
        {
            PhaseSets = _ => _sets,
        };

    private ProcessStart Start(int pid, string exe) => new(pid, exe, (long)_sec);

    private string? Line(string text) => _log.Lines.FirstOrDefault(l => l.Contains(text, StringComparison.Ordinal));

    private string? LastLine(string text) => _log.Lines.LastOrDefault(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void TurnedOffTheStartStreamRunsAsBeforeAndTheSetIsNeverPlanned()
    {
        _enabled = false;

        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["all"], _streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
        Assert.Null(Line("load phase"));
    }

    [Fact]
    public void ATargetGameReadsItsPhaseSetInsteadOfTheStartStreamAndLogsOneLine()
    {
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["p0.bin"], _streamer.Phases.Select(Path.GetFileName)); // 시작 스트림 ("all") 은 돌지 않음
        Assert.Equal(1, _streamer.PlanCalls);
        string line = Line("load phase prewarm key 1:cod.exe:")!;
        Assert.Contains("target 384 MiB in 6 ranges, in memory at start 50%", line, StringComparison.Ordinal);
        Assert.Contains("accepted 384 MiB", line, StringComparison.Ordinal);
        Assert.Contains("gap budget 3.0 s (3 observations)", line, StringComparison.Ordinal);
        Assert.Contains("actual gap not seen, stopped: done, method re-reference only", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AGameWithoutASetKeyOrALauncherStartKeepsTheCurrentPath()
    {
        _sets = null;
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Equal(["all"], _streamer.Phases);

        _streamer.Phases.Clear();
        _sets = new LoadPhaseSetFile(DateTimeOffset.UnixEpoch, new Dictionary<string, LoadRefillFileStat>(), [new LoadPhaseKeySet("2:cod.exe", [], [], 3)], 3);
        _sec = 100;
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe"))); // 열쇠 1 이 없는 집합
        Assert.Equal(["all"], _streamer.Phases);

        _streamer.Phases.Clear();
        _sets = SetFile([3, 4, 5]);
        _sec = 200;
        Assert.True(Dispatcher().Handle(Start(9, "Battle.net.exe"))); // 런처는 구간을 열지 않음
        Assert.Equal(["all"], _streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
    }

    [Fact]
    public void ReadingStopsAtTheGapBudgetMinusTheTimeAlreadyPassed()
    {
        _streamer.OnBatch = () => _sec += 2; // 묶음마다 2 초

        Dispatcher().Handle(Start(5, "cod.exe")); // 틈 예산 3 초: 첫 묶음 뒤 2 초, 둘째 묶음 뒤 4 초가 되어 멈춤

        string line = Line("load phase prewarm key 1:cod.exe:")!;
        Assert.Contains("stopped: gap budget", line, StringComparison.Ordinal);
        Assert.True(_streamer.Batches is >= 1 and <= 3, $"batches {_streamer.Batches}");
    }

    [Fact]
    public void WithFewerThanThreeGapObservationsItReadsOnlyWhenNearlyEverythingIsAlreadyInMemory()
    {
        _sets = SetFile([3, 4]);
        _resident = 0.95;
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Contains("gap budget withheld (2 observations)", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
        Assert.Equal(1, _streamer.PlanCalls);

        _streamer.Phases.Clear();
        _sec = 200;
        _resident = 0.5;
        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Empty(_streamer.Phases);
        Assert.Contains("skipped (gap budget withheld (2 observations, need 3) and only 50% of the set is in memory)", LastLine("skipped")!, StringComparison.Ordinal);

        _sec = 400;
        _resident = null;
        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Contains("residency unknown", LastLine("skipped")!, StringComparison.Ordinal);
    }

    [Fact]
    public void StopsWhenTheGamesBulkReadStartsAndReportsTheActualGap()
    {
        _streamer.OnBatch = () =>
        {
            _sec += 1.2;
            _counters[0] = (5, "cod.exe", _counters[0].Bytes + (60L << 20)); // 5초 창의 읽기 전송이 80 MiB 를 넘음
        };

        _ = Dispatcher().Handle(Start(5, "cod.exe"));
        string line = Line("load phase prewarm key 1:cod.exe:")!;

        Assert.Contains("stopped: bulk read started", line, StringComparison.Ordinal);
        Assert.DoesNotContain("actual gap not seen", line, StringComparison.Ordinal);
        Assert.True(_streamer.Batches < 6);
    }

    [Fact]
    public void AnExecutableStartedInsideAnOpenPhaseIsAbsorbedAndTheNextPlayStartsAtOrderOne()
    {
        GameDispatcher dispatcher = Dispatcher();
        Assert.True(dispatcher.Handle(Start(5, "cod.exe")));
        _streamer.Phases.Clear();

        _sec = 52;
        _processes = [(5, "cod.exe"), (7, "sp26-cod.exe")];
        Assert.False(dispatcher.Handle(Start(7, "sp26-cod.exe"))); // 열린 구간 (180 초) 안
        Assert.Empty(_streamer.Phases);
        Assert.NotNull(Line("start absorbed into the open phase"));

        _sec = 5000; // 게임이 모두 끝난 뒤 새 플레이
        _processes = [(11, "cod.exe")];
        _counters[0] = (11, "cod.exe", 0);
        Assert.True(dispatcher.Handle(Start(11, "cod.exe")));
        Assert.Equal(2, _streamer.PlanCalls); // 처음과 새 플레이만 집합을 계획함 (흡수된 시작은 읽지 않음)
    }

    [Fact]
    public void TheMemoryBudgetStopsTheReadBeforeAnyBatchWhenAvailableMemoryIsShort()
    {
        _available = 6000; // 가용 6,000 - 게임이 더 가져갈 양 (32,768 의 40%) 13,107 - 예비 1,024 < 0

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(0, _streamer.Batches);
        Assert.Contains("stopped: memory budget", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
    }

    [Fact]
    public void ARepeatedStartInsideTheCooldownIsSkipped()
    {
        GameDispatcher dispatcher = Dispatcher();
        Assert.True(dispatcher.Handle(Start(5, "cod.exe")));
        _sec = 10;
        _processes = [];

        Assert.False(dispatcher.Handle(Start(6, "cod.exe")));

        Assert.Equal(1, _streamer.PlanCalls);
        Assert.NotNull(Line("skipped (cooldown)"));
    }

    private sealed class PhaseFakeStreamer : IGameStreamer
    {
        public IReadOnlyList<ReadOp>? PhaseOps { get; set; }
        public int PlanCalls { get; private set; }
        public int Batches { get; private set; }
        public Action? OnBatch { get; set; }
        public List<string> Phases { get; } = [];

        public StreamStats Stream(GameSettings game) => new(0, 0, 0, 0);

        public IReadOnlyList<ReadOp>? PlanLoadPhase(GameSettings game, LoadPhaseSetFile set, LoadPhaseKeySet key, CancellationToken stop)
        {
            PlanCalls++;
            return PhaseOps;
        }

        public (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit)
        {
            Phases.Add("all");
            return (new StreamStats(0, 0, 0, 0), true);
        }

        public (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit)
        {
            Phases.Add(ops[0].Path);
            long total = ops.Sum(o => o.Length);
            long done = 0;
            (StreamStats Stats, bool Complete) r = FolderWarm.Read(ops, stop, batch =>
            {
                long bytes = batch.Sum(o => o.Length);
                if (!(admit?.Invoke(bytes) ?? canIssue()))
                {
                    return new StreamStats(0, 0, 0, 0, Aborted: true, RequestedBytes: bytes);
                }

                Batches++;
                OnBatch?.Invoke();
                done += bytes;
                progress?.Invoke(done, total);
                return new StreamStats(bytes, 1, 0, 0.01);
            });
            return !canIssue() ? (r.Stats with { Aborted = true }, false) : r;
        }

        public (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
            StreamOpsCoordinated(game, ops, stop, progress, canIssue, noteIssue, null);
    }
}
