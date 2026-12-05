using System.Diagnostics;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 시작 스트림 디스패처: 가짜 시계·가짜 읽기 카운터·가짜 스트리머로 시작 스트림의 메모리 게이트·상한·양보 가드·쿨다운·기록을 시험합니다.
public sealed class StageStreamDispatchTests
{
    private static readonly GameSettings Game = Games.Make("cod", "cod.exe", "sp26-cod.exe", "Battle.net.exe");
    private static readonly ReadOp A = new(@"D:\Games\cod\a.bin", 0, 192L << 20);
    private static readonly ReadOp B = new(@"D:\Games\cod\b.bin", 0, 192L << 20);

    private readonly StageFakeStreamer _streamer = new();
    private readonly ListLog _log = new();
    private readonly List<(bool Low, int Thread)> _io = [];
    private readonly List<(int Pid, string Exe, long Bytes)> _counters = [];
    private double _sec;
    private long _available = 20_000;
    private bool _backingOff;
    private int _lookups; // 프로세스·읽기 카운터 조회 횟수
    private ManualResetEventSlim? _samplerGate; // 있으면 표본 스레드가 시계를 읽다가 멈춤 (진행 중인 표본을 흉내)
    private readonly ManualResetEventSlim _samplerEntered = new(); // 표본 스레드가 시계 읽기에 들어섰음을 알림
    private Thread? _handleThread; // Handle 을 부르는 (시험) 스레드
    private MemoryLists? _lists = new(long.MaxValue, 0); // 메모리 목록 조회 결과 (null 은 조회 실패)
    private IReadOnlyList<(int Pid, string Exe)> _processes = [];

    private GameDispatcher Dispatcher()
    {
        _handleThread = Thread.CurrentThread;
        return Create();
    }

    private GameDispatcher Create() =>
        new([Game, Games.Make("other", "other.exe")], _streamer, _log, () => DateTimeOffset.UnixEpoch.AddSeconds(_sec), new DispatchEnv
        {
            BackingOff = _ => _backingOff,
            OtherProcesses = (g, s) =>
            {
                _lookups++;
                return DispatchEnv.RegisteredOthers(g, _processes, s.Pid);
            },
            Age = s => TimeSpan.FromSeconds(_sec - s.Timestamp),
            ReadCounters = _ =>
            {
                _lookups++;
                return [.. _counters.Select(c => (c.Pid, c.Bytes))];
            },
            Timestamp = () =>
            {
                if (_samplerGate is { } gate && Thread.CurrentThread != _handleThread)
                {
                    _samplerEntered.Set();
                    gate.Wait();
                }

                return (long)(_sec * Stopwatch.Frequency);
            },
            Sleep = (span, _) =>
            {
                _sec += span.TotalSeconds;
            },
            SetReadIoLow = low =>
            {
                _io.Add((low, Environment.CurrentManagedThreadId));
                return true;
            },
            AvailableMib = () => _available,
            Lists = () => _lists,
        });

    private ProcessStart Start(int pid, string exe) => new(pid, exe, (long)_sec);

    private bool Contains(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    private void RunningFirst()
    {
        _processes = [(5, "cod.exe")];
        _counters.Add((5, "cod.exe", 0));
    }

    [Fact]
    public void FirstExeWithoutStageInfoStreamsTheWholeListAsBefore()
    {
        RunningFirst();

        Assert.True(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(["all"], _streamer.Phases);
        Assert.Contains(_log.Lines, l => l.Contains("streamed ", StringComparison.Ordinal) && l.EndsWith("MB/s)", StringComparison.Ordinal));
        Assert.Empty(_io);
    }

    [Fact]
    public void DisabledSettingStillSkipsALaterExeAsAlreadyRunning()
    {
        RunningFirst();
        GameDispatcher d = Dispatcher();
        Assert.True(d.Handle(Start(5, "cod.exe")));
        _sec = 100;
        _processes = [(5, "cod.exe"), (6, "sp26-cod.exe")];

        Assert.False(d.Handle(Start(6, "sp26-cod.exe")));

        Assert.Contains(_log.Lines, l => l.Contains("start stream skipped (game already running: cod.exe(5))", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("stage stream", StringComparison.Ordinal));
    }

    [Fact]
    public void MemoryGateStopsTheFirstStreamAndNeverTouchesTheReserve()
    {
        RunningFirst();
        _available = 4096 + 10; // 예비량 4,096 MiB 를 빼면 10 MiB: 다음 묶음 (64 MiB) 보다 작음
        _streamer.OnBatch = (_, _) => _sec += 2;

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Contains(_log.Lines, l => l.Contains("start stream stopped at memory reserve after ", StringComparison.Ordinal));
        Assert.Empty(_streamer.BatchCount);
    }

    [Fact]
    public void FirstStreamWithTheGateReadsTheCutStartListAndStopsMidwayOnMemory()
    {
        RunningFirst();
        ReadOp big = new(@"D:\Games\codig.bin", 0, 384L << 20);
        _streamer.StartOpsList = [big];
        _streamer.OnBatch = (_, index) =>
        {
            _sec += 2;
            if (index == 2)
            {
                _available = 4096 + 10;
            }
        };

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Equal(3, _streamer.BatchCount[big.Path]);
        Assert.Contains(_log.Lines, l => l.Contains("start stream stopped at memory reserve after ", StringComparison.Ordinal));
    }

    [Fact]
    public void PlanningTimeCountsTowardsTheCapAndTheLoggedTimeLikeInTheOriginalOrder()
    {
        RunningFirst();
        _streamer.StartOpsList = [A];
        _streamer.OnStartOps = _ => _sec += 130; // 계획이 상한 (120 초) 을 넘김
        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));
        Assert.Contains(_log.Lines, l => l.Contains("start stream stopped at cap after ", StringComparison.Ordinal));
        Assert.Empty(_streamer.BatchCount);
        Assert.True(_streamer.StartOpsToken.CanBeCanceled); // 상한 취소에 연결된 토큰으로 계획을 만듦

        var other = new StageStreamDispatchTests();
        other.RunningFirst();
        other._streamer.StartOpsList = [A];
        other._streamer.OnStartOps = _ => other._sec += 5;
        other._streamer.OnBatch = (_, _) => other._sec += 2;
        Assert.True(other.Dispatcher().Handle(other.Start(5, "cod.exe")));
        Assert.Contains(other._log.Lines, l => l.Contains(", 11.000 s (", StringComparison.Ordinal)); // 계획 5 초 + 묶음 6 초
    }

    [Fact]
    public void BackingOffSessionStreamsNothingForTheFirstOrALaterExeAndDoesNotLookAtProcesses()
    {
        RunningFirst();
        _backingOff = true;
        GameDispatcher d = Dispatcher();

        Assert.False(d.Handle(Start(5, "cod.exe")));
        _sec = 100;
        _processes = [(5, "cod.exe"), (6, "sp26-cod.exe")];
        _counters.Add((6, "sp26-cod.exe", 500L << 20));
        Assert.False(d.Handle(Start(6, "sp26-cod.exe")));

        Assert.Equal(2, _log.Lines.Count(l => l.Contains("cod: start stream skipped (quick exit guard: backing off)", StringComparison.Ordinal)));
        Assert.Empty(_streamer.Phases); // 스트림·증거 대기 없음
        Assert.Equal(0, _lookups); // 프로세스·읽기 카운터 조회도 없음
        Assert.DoesNotContain(_log.Lines, l => l.Contains("stage stream", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisabledStreamReportsTheCapWhenTheSampleInFlightWhileTheSamplerStopsSetsIt()
    {
        RunningFirst();
        _streamer.FinalCheck = false;
        var gate = new ManualResetEventSlim();
        _samplerGate = gate;
        Thread handle = Thread.CurrentThread;
        int hookDone = 0;
        Task<(bool Entered, bool Blocked)>? helper = null;
        _streamer.OnBatch = (phase, index) =>
        {
            if (index == 0)
            {
                // 표본 스레드가 시계 읽기에서 멈추면, 스트림이 돌아간 뒤 Handle 스레드가 표본 합류 (또는 잠금) 에서 막힌 것을 보고 풀어 줌.
                // 한계: 제품 코드가 "합류 도중" 을 알리는 지점이 없어 Handle 스레드의 대기 상태로 식별함. 게이트는 어떤 경우에도 finally 에서 풀어 시험이 멈추지 않게 하고, 시간 초과는 아래에서 실패로 단언함
                helper = Task.Run(() =>
                {
                    bool entered = false;
                    bool blocked = false;
                    try
                    {
                        entered = _samplerEntered.Wait(TimeSpan.FromSeconds(30));
                        blocked = SpinWait.SpinUntil(() => Volatile.Read(ref hookDone) != 0 && (handle.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30));
                    }
                    finally
                    {
                        _sec = 500; // 풀린 표본이 읽는 시각은 상한을 넘음
                        gate.Set();
                    }

                    return (entered, blocked);
                });
            }

            if (index == 2)
            {
                Assert.True(_samplerEntered.Wait(TimeSpan.FromSeconds(30))); // 실제 표본 스레드가 시계를 읽다 멈출 때까지
                Volatile.Write(ref hookDone, 1);
            }
        };

        bool streamed = Dispatcher().Handle(Start(5, "cod.exe"));

        Assert.NotNull(helper);
        Assert.Equal((true, true), await helper.WaitAsync(TimeSpan.FromSeconds(60))); // 표본 진입과 합류 대기를 모두 실제로 봄 (시간 초과는 실패)
        Assert.False(streamed);
        Assert.Contains(_log.Lines, l => l.Contains("start stream stopped at cap after ", StringComparison.Ordinal)); // 표본 합류 뒤에 플래그를 읽음
        Assert.DoesNotContain(_log.Lines, l => l.Contains("start stream cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public void SameStartGroupDoesNotBecomeALaterExeWhenTheFirstStreamRunsLong()
    {
        RunningFirst();
        _streamer.OnBatch = (_, _) => _sec += 15; // 첫 스트림이 45 초
        GameDispatcher d = Dispatcher();
        Assert.True(d.Handle(Start(5, "cod.exe")));
        _streamer.Phases.Clear();
        _processes = [(5, "cod.exe"), (6, "sp26-cod.exe")];
        _counters.Add((6, "sp26-cod.exe", 900L << 20));

        Assert.False(d.Handle(new ProcessStart(6, "sp26-cod.exe", 2))); // 첫 exe 와 2 초 차이로 뜬 같은 시작 무리

        Assert.Empty(_streamer.Phases);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("stage stream", StringComparison.Ordinal) || l.Contains("already running", StringComparison.Ordinal)); // 60 초 쿨다운이 조용히 건너뜀
    }

    [Fact]
    public void RestartOfTheOnlyProcessWithTheStageSettingOnTakesTheOldPath()
    {
        RunningFirst();
        GameDispatcher d = Dispatcher();
        Assert.True(d.Handle(Start(5, "cod.exe")));
        _sec = 700; // 쿨다운 밖, 이전 프로세스는 끝남
        _processes = [(7, "cod.exe")];
        _counters.Clear();
        _counters.Add((7, "cod.exe", 0));

        Assert.True(d.Handle(Start(7, "cod.exe")));

        Assert.Equal(["all", "all"], _streamer.Phases);
        Assert.Equal(2, _log.Lines.Count(l => l.Contains(": streamed ", StringComparison.Ordinal)));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("stage stream", StringComparison.Ordinal));
    }

    [Fact]
    public void DisabledStreamKeepsTheCancelledWordingWhenOnlyTheFinalCheckHitsTheCap()
    {
        RunningFirst();
        _streamer.FinalCheck = false; // 스트리머가 끝 확인을 하지 않아, 디스패처의 마지막 확인에서 처음 상한을 만남
        _streamer.OnBatch = (_, index) =>
        {
            if (index == 2)
            {
                _sec += 200;
            }
        };

        Assert.False(Dispatcher().Handle(Start(5, "cod.exe")));

        Assert.Contains(_log.Lines, l => l.Contains("start stream cancelled after ", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("stopped at cap", StringComparison.Ordinal));
    }

    private string EndLine() => _log.Lines.Single(l => l.Contains("stream reads: ", StringComparison.Ordinal));

    private sealed class StageFakeStreamer : IGameStreamer
    {
        public Action<string, int>? OnBatch { get; set; }
        public IReadOnlyList<ReadOp>? StartOpsList { get; set; }
        public Action<CancellationToken>? OnStartOps { get; set; }
        public CancellationToken StartOpsToken { get; private set; }
        public List<string> Phases { get; } = [];
        public Dictionary<string, int> BatchCount { get; } = [];
        public bool FinalCheck { get; set; } = true;
        public int CanIssueCalls { get; private set; }

        public StreamStats Stream(GameSettings game) => new(0, 0, 0, 0);

        public IReadOnlyList<ReadOp>? StartOps(GameSettings game, CancellationToken stop)
        {
            StartOpsToken = stop;
            OnStartOps?.Invoke(stop);
            return StartOpsList;
        }

        public (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
            Run("all", 192L << 20, progress, canIssue, null);

        public (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit) =>
            Run("all", 192L << 20, progress, canIssue, admit);

        public (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
            StreamOpsCoordinated(game, ops, stop, progress, canIssue, noteIssue, null);

        // FolderWarm.Read 로 실제 묶음 규칙 (64 MiB 이상이 모일 때까지 op 단위) 을 그대로 따름. admit 는 실제 스트리머처럼 묶음 앞에서 그 크기로 부르고 (canIssue 를 대신함), 종료 확인은 canIssue 만 씀.
        public (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit)
        {
            string phase = ops[0].Path;
            Phases.Add(phase);
            long total = ops.Sum(o => o.Length);
            long done = 0;
            int index = 0;
            (StreamStats Stats, bool Complete) r = FolderWarm.Read(ops, stop, batch =>
            {
                CanIssueCalls++;
                long bytes = batch.Sum(o => o.Length);
                if (!(admit?.Invoke(bytes) ?? canIssue()))
                {
                    return new StreamStats(0, 0, 0, 0, Aborted: true, RequestedBytes: bytes);
                }

                BatchCount[phase] = index + 1;
                OnBatch?.Invoke(phase, index++);
                done += bytes;
                progress?.Invoke(done, total);
                return new StreamStats(bytes, 1, 0, 0.01);
            });
            return !canIssue() ? (r.Stats with { Aborted = true }, false) : r;
        }

        private (StreamStats Stats, bool Complete) Run(string phase, long total, Action<long, long>? progress, Func<bool> canIssue, Func<long, bool>? admit)
        {
            Phases.Add(phase);
            const int batches = 3;
            long done = 0;
            for (int i = 0; i < batches; i++)
            {
                if (!(admit?.Invoke(total / batches) ?? canIssue()))
                {
                    return (new StreamStats(done, 1, 0, 0.01, Aborted: true), false);
                }

                BatchCount[phase] = i + 1;
                OnBatch?.Invoke(phase, i);
                done += total / batches;
                progress?.Invoke(done, total);
            }

            return !FinalCheck || canIssue() ? (new StreamStats(done, 1, 0, 0.01), true) : (new StreamStats(done, 1, 0, 0.01, Aborted: true), false);
        }
    }
}
