using System.Diagnostics;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Prefetch;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 로딩 구간별 집합 경로: 켜짐·꺼짐, 대상 게임과 아닌 게임, 추적 금지, 틈 예산과 이미 지난 틈, 관측 부족, 큰 읽기 시작, 흡수, 메모리 예산, 프로세스를 열지 않음을 가짜 시계와 가짜 스트리머로 시험합니다.
public sealed class LoadPhaseDispatchTests
{
    private static readonly GameSettings Game = Games.Make("cod", "cod.exe", "sp26-cod.exe", "Battle.net.exe");

    private readonly PhaseFakeStreamer _streamer = new();
    private readonly ListLog _log = new();
    private readonly List<(int Pid, string Exe, long Bytes)> _counters = [(5, "cod.exe", 0)];
    private double _sec;
    private bool _enabled = true;
    private bool _traceBlocked;
    private bool _autoTraceOnly;
    private bool _usageAvailable = true;
    private Action? _onSleep;
    private bool _forbidOpen = true; // 프로세스를 여는 읽기 카운터 (ReadCounters 계열) 가 불리면 시험 실패
    private int _usageCalls;
    private long _available = 20_000;
    private MemoryLists? _lists = new(long.MaxValue, 0); // 메모리 목록 조회 결과 (null 은 조회 실패)
    private const long Mib = 1L << 20;
    private (int Samples, int Slow)? _probe = (16, 8);
    private IReadOnlyList<(int Pid, string Exe)> _processes = [(5, "cod.exe")];
    private LoadPhaseSetFile? _sets;

    public LoadPhaseDispatchTests()
    {
        _sets = SetFile([3, 4, 5]); // 틈 관측 셋: 아래 사분위 3 초
        _streamer.PhaseOps = [.. Enumerable.Range(0, 6).Select(i => new ReadOp($@"D:\Games\cod\p{i}.bin", 0, 64L << 20))]; // 384 MiB, 묶음마다 64 MiB
    }

    private static LoadPhaseSetFile SetFile(double[] gaps, params string[] keys) =>
        new(DateTimeOffset.UnixEpoch, new Dictionary<string, LoadRefillFileStat>(),
            [.. (keys.Length == 0 ? ["1:cod.exe"] : keys).Select(k => new LoadPhaseKeySet(k, [(@"D:\Games\cod\p0.bin", 0, 1, 1)], gaps, 3, WindowS: 100))], 3);

    private GameDispatcher Dispatcher() =>
        new([Game], _streamer, _log, () => DateTimeOffset.UnixEpoch.AddSeconds(_sec), new DispatchEnv
        {
            OtherProcesses = (g, s) => DispatchEnv.RegisteredOthers(g, _processes, s.Pid),
            Age = s => TimeSpan.FromSeconds(_sec - s.Timestamp),
            ReadCounters = _ => _forbidOpen ? throw new InvalidOperationException("a process-opening read counter was used") : [.. _counters.Select(c => (c.Pid, c.Bytes))],
            PhaseUsage = _ =>
            {
                _usageCalls++;
                return _usageAvailable ? [.. _counters.Select(c => (c.Pid, c.Bytes, 1L << 30))] : null;
            },
            Timestamp = () => (long)(_sec * Stopwatch.Frequency),
            Sleep = (span, _) =>
            {
                _sec += span.TotalSeconds;
                _onSleep?.Invoke();
            },
            AvailableMib = () => _available,
            Lists = () => _lists,
            LoadPhasePrewarmEnabled = () => _enabled,
            TraceBlocked = _ => _traceBlocked,
            AutoTraceOnly = _ => _autoTraceOnly,
            ResidentProbe = (_, _, canIssue) => canIssue() ? _probe : null,
            PhysicalRamMib = () => 32768,
        })
        {
            PhaseSets = _ => _sets,
        };

    private ProcessStart Start(int pid, string exe, double ageSeconds = 0) => new(pid, exe, (long)(_sec - ageSeconds));

    private string? Line(string text) => _log.Lines.FirstOrDefault(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void TurnedOffTheStartStreamRunsAsBeforeAndTheSetIsNeverPlanned()
    {
        _enabled = false;
        _forbidOpen = false;

        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["all"], _streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
        Assert.Equal(0, _usageCalls);
        Assert.Null(Line("load phase"));
    }

    [Fact]
    public void ATargetGameReadsItsPhaseSetInsteadOfTheStartStreamWithoutOpeningAnyProcess()
    {
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe"))); // _forbidOpen: 프로세스를 여는 카운터가 불리면 예외

        Assert.Equal(["p0.bin"], _streamer.Phases.Select(Path.GetFileName)); // 시작 스트림 ("all") 은 돌지 않음
        Assert.True(_usageCalls > 0);
        string line = Line("load phase prewarm key 1:cod.exe:")!;
        Assert.Contains("target 384 MiB in 6 ranges, in memory at start 50% (16 samples, 8 read from disk)", line, StringComparison.Ordinal);
        Assert.Contains("accepted 384 MiB", line, StringComparison.Ordinal);
        Assert.Contains("estimated disk read 192 MiB", line, StringComparison.Ordinal);
        Assert.Contains("gap budget 3.0 s (3 observations)", line, StringComparison.Ordinal);
        Assert.Contains("actual gap not seen, stopped: done, method re-reference by start touch only", line, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutThePhaseUsageQueryThePathIsNotUsedAndTheCurrentPathRuns()
    {
        _usageAvailable = false;
        _forbidOpen = false; // 지금 경로 (시작 스트림) 는 기존 카운터를 씀

        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["all"], _streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
    }

    [Fact]
    public void ATraceBlockedGameNeverEntersThePathEvenWithAStaleSet()
    {
        _traceBlocked = true;
        _forbidOpen = false;

        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["all"], _streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
        Assert.Equal(0, _usageCalls);
    }

    [Fact]
    public void AGameAllowedOnlyTheAutomaticDiskTraceStartsNoStreamAndNeverQueriesItsProcesses()
    {
        _autoTraceOnly = true;
        _enabled = false; // 구간별 집합 경로가 아닌 시작·단계 스트림 경로를 확인
        _processes = [(5, "cod.exe"), (6, "sp26-cod.exe")];
        _counters.Add((6, "sp26-cod.exe", 0));

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.False(Dispatcher().Handle(Start(6, "sp26-cod.exe"))); // 같은 게임의 뒤 실행 파일 (_forbidOpen: 카운터 조회가 불리면 예외)

        Assert.Empty(_streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
        Assert.Contains(_log.Lines, l => l.Contains("start stream skipped (anti-cheat: only the automatic disk trace is allowed", StringComparison.Ordinal));
    }

    [Fact]
    public void AGameWithoutThatRestrictionKeepsTheStartStreamAsBefore()
    {
        _enabled = false;
        _forbidOpen = false;

        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["all"], _streamer.Phases);
    }

    [Fact]
    public void AGameWithoutASetKeyOrALauncherStartKeepsTheCurrentPath()
    {
        _forbidOpen = false;
        _sets = null;
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Equal(["all"], _streamer.Phases);

        _streamer.Phases.Clear();
        _sets = SetFile([3, 4, 5], "2:cod.exe"); // 열쇠 1 이 없는 집합
        _sec = 100;
        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Equal(["all"], _streamer.Phases);

        _streamer.Phases.Clear();
        _sets = SetFile([3, 4, 5]);
        _sec = 200;
        Assert.True(Dispatcher().Handle(Start(9, "Battle.net.exe"))); // 런처는 구간을 열지 않음
        Assert.Equal(["all"], _streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
    }

    [Fact]
    public void ReadingStopsAtTheGapBudgetCountedFromTheMomentTheExecutableWasNoticed()
    {
        _streamer.OnBatch = () => _sec += 2; // 묶음마다 2 초

        Dispatcher().Handle(Start(5, "cod.exe", ageSeconds: 1)); // 알아챈 지 1초: 남은 2초에서 첫 묶음 뒤 마감

        Assert.Contains("stopped: gap budget", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
        Assert.True(_streamer.Batches is >= 1 and <= 2, $"batches {_streamer.Batches}");
    }

    [Fact]
    public void AGapThatAlreadyPassedIsNotGivenAMinimumSecondAndNothingIsPlannedOrRead()
    {
        Assert.False(Dispatcher().Handle(Start(5, "cod.exe", ageSeconds: 3.5))); // 예산 3 초는 알아채기 전에 이미 지남

        Assert.Equal(0, _streamer.PlanCalls);
        Assert.Empty(_streamer.Phases); // 지금 경로의 시작 스트림도 돌지 않음 (이 경로가 맡음)
        Assert.NotNull(Line("the gap budget of 3.0 s has already passed"));
    }

    [Fact]
    public void SamplingTimeCountsAgainstTheDeadline()
    {
        GameDispatcher d = Dispatcher();
        _streamer.OnPlan = () => _sec += 2.5; // 계획에 2.5 초: 남은 0.5 초라 읽지 않음

        Assert.False(d.Handle(Start(5, "cod.exe")));

        Assert.Empty(_streamer.Phases);
        Assert.NotNull(Line("the gap budget ran out while sampling"));
    }

    [Fact]
    public void WithFewerThanThreeGapObservationsNothingIsReadAndTheStartStreamStillDoesNotRun()
    {
        _sets = SetFile([3, 4]);

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Empty(_streamer.Phases);
        Assert.Equal(0, _streamer.PlanCalls);
        Assert.Contains("gap budget withheld (2 observations, need 3)", Line("skipped")!, StringComparison.Ordinal);
    }

    [Fact]
    public void AReadThatStartedBeforePlanningIsNotMissedBecauseTheBaselineIsTakenWhenTheExecutableIsNoticed()
    {
        _streamer.OnPlan = () => _counters[0] = (5, "cod.exe", 120L << 20); // 계획 도중 게임이 120 MiB 를 읽음

        _ = Dispatcher().Handle(Start(5, "cod.exe"));

        string line = Line("load phase prewarm key 1:cod.exe:")!;
        Assert.Contains("stopped: bulk read started", line, StringComparison.Ordinal);
        Assert.DoesNotContain("actual gap not seen", line, StringComparison.Ordinal);
        Assert.Equal(0, _streamer.Batches);
    }

    [Fact]
    public void StopsWhenTheBulkReadStartsLaterAndReportsTheActualGap()
    {
        _streamer.OnBatch = () =>
        {
            _sec += 0.5;
            _counters[0] = (5, "cod.exe", _counters[0].Bytes + (60L << 20));
        };

        _ = Dispatcher().Handle(Start(5, "cod.exe"));

        Assert.Contains("stopped: bulk read started", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
        Assert.True(_streamer.Batches < 6);
        Assert.DoesNotContain("actual gap not seen", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExecutableStartedInsideAHandledPhaseIsAbsorbedAndTheNextPlayStartsAtOrderOne()
    {
        GameDispatcher dispatcher = Dispatcher();
        Assert.True(dispatcher.Handle(Start(5, "cod.exe")));
        _streamer.Phases.Clear();

        _sec = 52;
        _processes = [(5, "cod.exe"), (7, "sp26-cod.exe")];
        Assert.False(dispatcher.Handle(Start(7, "sp26-cod.exe"))); // 맡은 구간 (창 100 초) 안
        Assert.Empty(_streamer.Phases);
        Assert.NotNull(Line("start absorbed into the open phase"));

        _sec = 5000; // 게임이 모두 끝난 뒤 새 플레이
        _processes = [(11, "cod.exe")];
        _counters[0] = (11, "cod.exe", 0);
        Assert.True(dispatcher.Handle(Start(11, "cod.exe")));
        Assert.Equal(2, _streamer.PlanCalls); // 처음과 새 플레이만 집합을 계획함
    }

    [Fact]
    public void APhaseThePathDidNotTakeDoesNotBlockTheNextExecutablesStartPath()
    {
        _forbidOpen = false;
        _sets = SetFile([3, 4, 5], "2:cod.exe", "2:sp26-cod.exe"); // 첫 구간은 집합이 없어 이 경로가 맡지 않음
        GameDispatcher dispatcher = Dispatcher();
        Assert.True(dispatcher.Handle(Start(5, "cod.exe")));
        _streamer.Phases.Clear();

        _sec = 52;
        _processes = [(5, "cod.exe"), (7, "sp26-cod.exe")];
        _ = dispatcher.Handle(Start(7, "sp26-cod.exe")); // 시작 스트림 경로가 판정함 (막히지 않음)

        Assert.Null(Line("absorbed into the open phase"));
    }

    [Fact]
    public void TheRuntimeAndTheLearnedKeysUseTheSameBoundaryFunction()
    {
        // 학습의 구간 가르기와 같은 함수: 열린 구간 안은 흡수, 새 플레이는 1, 닫힌 뒤는 앞 순서 + 1
        Assert.True(LoadPhaseKeys.Absorbed(100, 52));
        Assert.False(LoadPhaseKeys.Absorbed(100, 100));
        Assert.False(LoadPhaseKeys.Absorbed(null, 5));
        Assert.Equal(1, LoadPhaseKeys.OrderOf(7, newPlay: true));
        Assert.Equal(3, LoadPhaseKeys.OrderOf(2, newPlay: false));

        // 같은 실행 순서 (0 초, 52 초, 1,191 초) 에 실행도 열쇠 1, 흡수, 열쇠 2 를 붙임 (창 100 초)
        _sets = SetFile([3, 4, 5], "1:cod.exe", "2:cod.exe");
        GameDispatcher dispatcher = Dispatcher();
        _ = dispatcher.Handle(Start(5, "cod.exe"));
        _sec = 52;
        _processes = [(5, "cod.exe"), (7, "sp26-cod.exe")];
        _ = dispatcher.Handle(Start(7, "sp26-cod.exe"));
        _sec = 1191;
        _processes = [(5, "cod.exe"), (9, "cod.exe")];
        _counters.Add((9, "cod.exe", 0));
        _ = dispatcher.Handle(Start(9, "cod.exe"));

        Assert.NotNull(Line("load phase prewarm key 1:cod.exe:"));
        Assert.NotNull(Line("load phase prewarm key 1:sp26-cod.exe: sp26-cod.exe start absorbed"));
        Assert.NotNull(Line("load phase prewarm key 2:cod.exe:"));
    }

    [Fact]
    public void TheMemoryBudgetStopsTheReadBeforeAnyBatchWhenAvailableMemoryIsShort()
    {
        _available = 6000; // 가용 6,000 - 게임이 더 가져갈 양 (32,768 의 40%) 13,107 - 예비 1,024 < 0

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(0, _streamer.Batches);
        Assert.Contains("stopped: memory budget", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
    }

    private string EndLine() => _log.Lines.Single(l => l.Contains("stream reads: ", StringComparison.Ordinal));

    [Fact]
    public void EnoughHeadroomIssuesEveryBatchWithoutWaitingAndRecordsTheMinimum()
    {
        _lists = new MemoryLists(10_000 * Mib, 0);
        GameDispatcher dispatcher = Dispatcher();
        dispatcher.LoadPhases = new LoadPhaseBoard(_log);

        Assert.True(dispatcher.Handle(Start(5, "cod.exe")));

        Assert.Equal(6, _streamer.Batches);
        Assert.EndsWith("; memory headroom held 0 batches 0.0 s, min 9680 MiB", EndLine(), StringComparison.Ordinal); // 묶음 다섯 개를 낸 뒤 조회 결과에서 낸 만큼 뺀 최솟값
    }

    [Fact]
    public void ShortHeadroomIssuesNoBatchAndTheReadStillEndsAtTheGapBudget()
    {
        _lists = new MemoryLists(64 * Mib + 255 * Mib, 0); // 묶음 + 여분 256 MiB 에 1 MiB 모자람
        GameDispatcher dispatcher = Dispatcher();
        dispatcher.LoadPhases = new LoadPhaseBoard(_log);

        _ = dispatcher.Handle(Start(5, "cod.exe"));

        Assert.Equal(0, _streamer.Batches);
        Assert.Contains("stopped: gap budget", Line("load phase prewarm key 1:cod.exe:")!, StringComparison.Ordinal);
        Assert.Contains("; memory headroom held 1 batches ", EndLine(), StringComparison.Ordinal);
        Assert.EndsWith("s, min 319 MiB", EndLine(), StringComparison.Ordinal);
    }

    [Fact]
    public void HeadroomThatReturnsLetsTheWaitingBatchGoAndTheRestFollow()
    {
        _lists = new MemoryLists(100 * Mib, 0);
        int sleeps = 0;
        _onSleep = () =>
        {
            if (++sleeps == 2)
            {
                _lists = new MemoryLists(10_000 * Mib, 0);
            }
        };
        GameDispatcher dispatcher = Dispatcher();
        dispatcher.LoadPhases = new LoadPhaseBoard(_log);

        Assert.True(dispatcher.Handle(Start(5, "cod.exe")));

        Assert.Equal(6, _streamer.Batches);
        Assert.EndsWith("; memory headroom held 1 batches 2.0 s, min 100 MiB", EndLine(), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedLookupHoldsEveryBatchAndLogsOnlyOncePerStream()
    {
        _lists = null;
        GameDispatcher dispatcher = Dispatcher();
        dispatcher.LoadPhases = new LoadPhaseBoard(_log);

        _ = dispatcher.Handle(Start(5, "cod.exe"));

        Assert.Equal(0, _streamer.Batches);
        Assert.Single(_log.Lines, l => l.Contains("stream memory lists unavailable", StringComparison.Ordinal));
        Assert.EndsWith("s, min none", EndLine(), StringComparison.Ordinal);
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
        public Action? OnPlan { get; set; }
        public List<string> Phases { get; } = [];

        public StreamStats Stream(GameSettings game) => new(0, 0, 0, 0);

        public IReadOnlyList<ReadOp>? PlanLoadPhase(GameSettings game, LoadPhaseSetFile set, LoadPhaseKeySet key, CancellationToken stop)
        {
            PlanCalls++;
            OnPlan?.Invoke();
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
