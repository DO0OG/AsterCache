using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 등록 게임이 떠 있는 채로 서비스가 다시 시작됐을 때의 배경 양보: 직전 실행의 복구가 끝난 뒤 한 번만 시작하고 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldServiceRestartTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe"), Games.Make("lol", "lol.exe")]);

    private BackgroundYield Make() => _w.Yielder(() => _settings, _log);

    private int StartLines => _log.Lines.Count(l => l.Contains("memory priority lowered for", StringComparison.Ordinal));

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
        Assert.Contains(_log.Lines, l => l.Contains("background yield (service restarted):", StringComparison.Ordinal));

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
    public void AnEntryTheRecoverCouldNotRestoreKeepsItsRecordedOriginalValueAndIsNotRecordedAgain()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        _ = _w.SetFails.Add(50); // 복구의 쓰기가 실패해 다시 시도 목록에 남음
        BackgroundYield y = Make();
        y.Recover();
        _ = _w.SetFails.Remove(50);
        Assert.Equal(1, _w.Procs[50].Priority);

        y.BeginIfGameRunning("service restarted");
        Assert.Equal([(50, 5)], _w.Sets); // 낮춰진 값 1 을 원래 값으로 새로 적지 않고 새로 낮추지도 않음 (직전 실행의 시도 하나만 있음)
        y.End();

        Assert.Equal(5, _w.Procs[50].Priority); // 기록된 원래 값 5 로 되돌아감
        Assert.Null(_w.State);
    }

    [Fact]
    public void SeveralRunningGamesAndAnOverlappingStartEventStillMakeOneSession()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(11, "lol.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();

        y.BeginIfGameRunning("service restarted");
        y.Begin("game started", settle: false); // 같은 순간 도착한 시작 이벤트
        y.BeginIfGameRunning("service restarted");

        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal(1, StartLines);

        BackgroundYield other = Make();
        _w.Sets.Clear();
        _w.Procs[50].Priority = 5;
        other.Begin("game started", settle: false);
        other.BeginIfGameRunning("service restarted"); // 시작 이벤트가 먼저여도 같음

        Assert.Equal([(50, 1)], _w.Sets);
    }

    [Fact]
    public void AGameThatEndedBeforeTheCheckStartsNothingAndShutdownOrDisabledSettingsBlockIt()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        _ = _w.Procs.Remove(10); // 첫 목록을 잡기 전에 게임이 끝남
        y.BeginIfGameRunning("service restarted");
        Assert.Empty(_w.Sets);

        _w.Procs[10] = new YieldWorld.Proc { Exe = "cod.exe" };
        BackgroundYield off = _w.Yielder(() => _settings with { Memory = new MemorySettings(false) }, _log);
        off.BeginIfGameRunning("service restarted");
        Assert.Empty(_w.Sets);

        y.Shutdown();
        y.BeginIfGameRunning("service restarted");
        Assert.Empty(_w.Sets);
    }

    [Fact]
    public void TheStartEventPathStillBeginsWithoutTheRunningGameCheck()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500); // 게임 프로세스가 목록에 없어도 시작 이벤트가 부르는 Begin 은 그대로 시작함

        Make().Begin("game started", settle: false);

        Assert.Equal([(50, 1)], _w.Sets);
    }

    [Fact]
    public async Task TheWorkerRecoversThePreviousRunFirstAndThenBeginsOnceWhenAGameIsAlreadyRunning()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        var worker = new Worker(_settings, _log, new IdleWatcher(), null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), _log), backgroundYield: Make());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (int i = 0; i < 400 && !_w.Sets.Contains((50, 1)); i++)
            {
                await Task.Delay(5);
            }

            Assert.Equal([(50, 5), (50, 1)], _w.Sets); // 복구가 먼저, 그 뒤 한 번 낮춤
            Assert.Equal(1, StartLines);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(5, _w.Procs[50].Priority); // 서비스 종료가 재시작 뒤 낮춘 것까지 되돌림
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
