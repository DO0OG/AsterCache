using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 등록 게임이 떠 있는 채로 서비스가 다시 시작됐을 때의 배경 양보: 직전 실행의 복구가 끝난 뒤 한 번만, 안전한 경우에만 시작합니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldServiceRestartTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe"), Games.Make("lol", "lol.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) };

    private BackgroundYield Make() => _w.Yielder(() => _settings, _log);

    private int StartLines => _log.Lines.Count(l => l.Contains("memory priority lowered for", StringComparison.Ordinal));

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    // 직전 실행이 pid 50 (원래 메모리 우선순위 5) 을 낮추고 죽으면서 남긴 상태 파일.
    private string PreviousRunState() =>
        $"{{\"lowered\": [{{\"pid\": 50, \"exe\": \"big.exe\", \"created\": 1000, \"lowered_at\": {_w.Start.ToFileTime()}, \"priority\": 5}}]}}";

    [Fact]
    public void ARunningGameStartsOneSessionAndTheGameExitRestoresEverythingTheRestartLowered()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();

        y.BeginIfGameRunning("service restarted");

        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal(1, StartLines);
        Assert.True(Logged("background yield (service restarted):"), string.Join(" | ", _log.Lines));

        y.End();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void WithNoRegisteredGameRunningNothingStarts()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(11, "codlauncher.exe"); // 런처·트리거 프로그램만으로는 시작하지 않음

        Make().BeginIfGameRunning("service restarted");

        Assert.Empty(_w.Sets);
        Assert.Empty(_w.IoSets);
        Assert.Null(_w.State);
        Assert.Equal(0, StartLines);
    }

    [Fact]
    public void AValueTheCrashedRunLoweredIsRestoredFirstSoTheOriginalValueIsNotTheLoweredOne()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1); // 직전 실행이 낮춰 둔 값
        _w.State = PreviousRunState();
        BackgroundYield y = Make();

        y.Recover();
        Assert.Equal(5, _w.Procs[50].Priority);
        y.BeginIfGameRunning("service restarted");
        Assert.Equal([(50, 5), (50, 1)], _w.Sets); // 되돌린 뒤에 새로 낮춤
        y.End();

        Assert.Equal(5, _w.Procs[50].Priority); // 낮춰진 1 이 원래 값으로 남지 않음
        Assert.Null(_w.State);
    }

    [Fact]
    public void WhileAnEntryOfThePreviousRunIsStillWaitingToBeRestoredNothingStartsAndTheEntryStaysForTheRetry()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        _ = _w.SetFails.Add(50); // 복구의 쓰기가 실패해 다시 시도 목록에 남음
        BackgroundYield y = Make();
        y.Recover();
        _ = _w.SetFails.Remove(50);

        y.BeginIfGameRunning("service restarted");

        Assert.Equal([(50, 5)], _w.Sets); // 직전 실행의 복구 시도 하나뿐: 새로 낮추지 않음
        Assert.Equal(0, StartLines);
        Assert.True(Logged("background yield (service restarted): not started, 1 entries of the previous run are still waiting to be restored"), string.Join(" | ", _log.Lines));
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);

        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot()); // 지금(main)과 같이 틱의 재시도가 되돌림

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void WhenTheRecoverCouldNotReadThePreviousRunsRecordNothingStartsAndTheFileIsNotOverwritten()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        _w.ReadStateFails = true;
        BackgroundYield y = Make();
        y.Recover();

        y.BeginIfGameRunning("service restarted");

        Assert.Empty(_w.Sets);
        Assert.Equal(PreviousRunState(), _w.State); // 이전 원래 값이 든 파일을 덮어쓰지 않음
        Assert.True(Logged("background yield (service restarted): not started, the state file of the previous run could not be read"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ARecoverWithNoStateFileDoesNotBlockTheStart()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Recover();

        y.BeginIfGameRunning("service restarted");

        Assert.Equal([(50, 1)], _w.Sets);
    }

    [Fact]
    public void TheCallbackReasonBlocksTheStartAndIsLoggedAndItRunsOnlyWhenAGameIsRunning()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        IReadOnlyList<(int Pid, string Exe)>? seen = null;
        BackgroundYield y = Make();

        y.BeginIfGameRunning("service restarted", p =>
        {
            seen = p;
            return "quick exit back-off";
        });

        Assert.Empty(_w.Sets);
        Assert.Contains((10, "cod.exe"), seen!);
        Assert.True(Logged("background yield (service restarted): not started, quick exit back-off"), string.Join(" | ", _log.Lines));

        y.BeginIfGameRunning("service restarted", _ => null); // 사유가 없으면 시작
        Assert.Equal([(50, 1)], _w.Sets);

        BackgroundYield idle = Make();
        _ = _w.Procs.Remove(10);
        bool called = false;
        idle.BeginIfGameRunning("service restarted", _ =>
        {
            called = true;
            return null;
        });
        Assert.False(called); // 게임이 없으면 부르지 않음
    }

    [Fact]
    public void AStartEventThatAlreadyOpenedTheSessionLeavesNoRestartLineAndNoSecondSession()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        bool called = false;

        y.BeginIfGameRunning("service restarted", _ =>
        {
            called = true;
            return null;
        });

        Assert.False(called);
        Assert.Equal(1, StartLines);
        Assert.False(Logged("service restarted"));
    }

    [Fact]
    public void AnOverlappingStartEventAfterTheRestartStartIsStoppedByTheSixtySecondLimit()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();

        y.BeginIfGameRunning("service restarted");
        y.Begin("game started", settle: false);

        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal(1, StartLines);
    }

    [Fact]
    public void TheSixtySecondLimitOfTheStartEventPathIsUnchangedAndEndResetsIt()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        _w.Now += TimeSpan.FromSeconds(59);
        y.Begin("game started", settle: false);
        Assert.Equal(1, StartLines); // 60초 안의 겹침은 세션 하나

        _w.Now += TimeSpan.FromSeconds(2);
        y.Begin("game started", settle: false);
        Assert.Equal(2, StartLines); // 60초가 지나면 시작 처리가 다시 돎 (기존 동작)

        y.End();
        y.Begin("game started", settle: false);
        Assert.Equal(3, StartLines); // End 가 제한을 초기화함
    }

    [Fact]
    public async Task AStopRequestBlocksTheStartAndAShutdownOverlappingTheStartStillRestoresEverything()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        BackgroundYield y = Make();
        y.BeginIfGameRunning("service restarted", ct: cancelled.Token);
        Assert.Empty(_w.Sets);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task start = Task.Run(() => y.BeginIfGameRunning("service restarted", _ =>
        {
            entered.Set(); // 양보 쪽 락 안: 종료가 이 사이에 도착함
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            return null;
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        Task stop = Task.Run(y.Shutdown); // 락을 기다림
        release.Set();
        await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(5, _w.Procs[50].Priority); // 시작한 뒤 종료가 되돌림
        Assert.Null(_w.State);
        y.BeginIfGameRunning("service restarted");
        Assert.Equal([(50, 1), (50, 5)], _w.Sets); // 종료 뒤에는 시작하지 않음
    }

    [Fact]
    public void ThePollThatTheRestartRunsAheadOfTheTickDoesNotChangeWhatTheTickReturns()
    {
        GameSettings[] games = [Games.Make("cod", "cod.exe"), Games.Make("lol", "lol.exe")];
        HashSet<string> up = new(["cod.exe"], StringComparer.OrdinalIgnoreCase);
        HashSet<string> none = new(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset time = DateTimeOffset.UnixEpoch;
        var once = new GameExitTracker(() => time);
        var twice = new GameExitTracker(() => time);
        _ = twice.Poll(games, up); // 재시작 경로가 앞당긴 Poll

        List<string> results = [];
        foreach (GameExitTracker t in new[] { once, twice })
        {
            time = DateTimeOffset.UnixEpoch;
            _ = t.Poll(games, up); // 첫 틱
            time += TimeSpan.FromSeconds(30);
            _ = t.Poll(games, none); // 게임이 사라진 것을 처음 봄
            time += GameExitTracker.Grace;
            List<GameSettings> unseen = [];
            IReadOnlyList<GameSettings> exited = t.Poll(games, none, unseen);
            results.Add(string.Join(",", exited.Select(g => g.Name)) + "|" + string.Join(",", unseen.Select(g => g.Name)) + "|" + string.Join(",", t.RunningNames) + "|" + t.ExitedAt("cod"));
        }

        Assert.Equal(results[0], results[1]);
        Assert.StartsWith("cod||", results[0], StringComparison.Ordinal);
    }

    private static async Task<bool> WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 2000 && !condition(); i++)
        {
            await Task.Delay(5);
        }

        return condition();
    }

    private Worker NewWorker(BackgroundYield yielder, QuickExitGuard? quickExit = null, Func<DateTimeOffset>? now = null) =>
        new(_settings, _log, new IdleWatcher(), null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), _log), now: now, backgroundYield: yielder, quickExit: quickExit);

    [Fact]
    public async Task TheWorkerRecoversThePreviousRunFirstAndThenBeginsOnceWhenAGameIsAlreadyRunning()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        Worker worker = NewWorker(Make());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => StartLines == 1)); // 시작 줄은 낮춘 뒤에 남음

            Assert.Equal([(50, 5), (50, 1)], _w.Sets); // 복구가 먼저, 그 뒤 한 번 낮춤
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(5, _w.Procs[50].Priority); // 서비스 종료가 재시작 뒤 낮춘 것까지 되돌림
    }

    [Fact]
    public async Task ARecordOnlyWorkerStillRestoresThePreviousRunsPriorityButNeverLowersAnythingNew()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        var worker = new Worker(_settings, _log, new IdleWatcher(), null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), _log), backgroundYield: Make(), recordOnly: true);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => _w.Procs[50].Priority == 5)); // 복구는 돎
            await Task.Delay(200);

            Assert.Equal([(50, 5)], _w.Sets); // 게임이 떠 있어도 새로 낮추지 않음
            Assert.Equal(0, StartLines);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheWorkerDoesNotStartTheYieldForARunningGameThatTheQuickExitGuardBacksOffFrom()
    {
        DateTimeOffset now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new QuickExitGuard(new QuickExitEnv { Now = () => now }, _log);
        _ = guard.BeginSession("cod");
        now = now.AddSeconds(20);
        Assert.True(guard.EndSession("cod")); // 짧은 종료 하나
        now = now.AddMinutes(1);
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        Worker worker = NewWorker(Make(), guard, () => now);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => Logged("not started, quick exit back-off")));

            Assert.Empty(_w.Sets);
            Assert.False(guard.IsBackingOff("cod")); // 세션을 열지도 횟수를 소비하지도 않음
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheWorkerTracksTheRunningGameSoAnExitBeforeTheFirstCheckStillEndsTheSession()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        DateTimeOffset now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
        Worker worker = NewWorker(Make(), now: () => now);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => StartLines == 1));
            Assert.Equal([(50, 1)], _w.Sets);

            _ = _w.Procs.Remove(10); // 게임이 첫 틱 전에 끝남 (틱은 이 PC 의 실제 목록을 보므로 등록 게임이 없음)
            worker.NoteGameExits(); // 사라진 것을 처음 봄
            now += GameExitTracker.Grace;
            worker.NoteGameExits(); // 유예가 지나 종료 확정 → End

            Assert.True(await WaitUntil(() => _w.Sets.Contains((50, 5))));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class IdleWatcher : IProcessWatcher
    {
        public async Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 종료
            }
        }
    }
}
