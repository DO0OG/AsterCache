using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 서비스가 다시 시작될 때의 우선순위 복구: 직전 실행이 낮춰 두고 죽은 값은 시작 때 한 번 되돌리고, 게임이 떠 있어도 새로 낮추지는 않습니다 (가짜 세계는 YieldWorld).
[Collection("LoadPhaseStatics")] // Worker 생성자가 구간별 범위 목록 연결의 정적 값을 덮어쓰므로 범위 목록 계획 테스트와 차례로 실행함
public sealed class BackgroundYieldServiceRestartTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe"), Games.Make("lol", "lol.exe")]);

    // 직전 실행이 pid 50 (원래 메모리 우선순위 5) 을 낮추고 죽으면서 남긴 상태 파일.
    private string PreviousRunState() =>
        $"{{\"lowered\": [{{\"pid\": 50, \"exe\": \"big.exe\", \"created\": 1000, \"lowered_at\": {_w.Start.ToFileTime()}, \"priority\": 5}}]}}";

    private static async Task<bool> WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 2000 && !condition(); i++)
        {
            await Task.Delay(5);
        }

        return condition();
    }

    [Fact]
    public async Task TheWorkerRestoresThePreviousRunsPriorityAtStartButNeverLowersAnythingNewWhileAGameRuns()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        _w.State = PreviousRunState();
        var worker = new Worker(_settings, _log, new IdleWatcher(), null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), _log), backgroundYield: _w.Yielder(() => _settings, _log), recordOnly: true);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => _w.Procs[50].Priority == 5)); // 복구는 돎
            await Task.Delay(200);

            Assert.Equal([(50, 5)], _w.Sets); // 게임이 떠 있어도 새로 낮추지 않음
            Assert.Null(_w.State); // 되돌린 기록은 지움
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
