using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 서비스 시작 때 트레이스 보관본 정리 위임이 한 번 불리고, 위임이 예외를 던져도 감시 루프가 계속 도는지.
[Collection("LoadPhaseStatics")] // Worker 생성자가 구간별 범위 목록 연결의 정적 값을 덮어쓰므로 범위 목록 계획 테스트와 차례로 실행함
public sealed class WorkerTraceArchiveCleanupTests
{
    private sealed class CapturingWatcher : IProcessWatcher
    {
        public volatile bool Started;

        public async Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken)
        {
            Started = true;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 종료
            }
        }
    }

    private static async Task<(int Calls, bool WatcherStarted, ListLog Log)> RunAsync(Action<CancellationToken> clean)
    {
        var log = new ListLog();
        var watcher = new CapturingWatcher();
        int calls = 0;
        var worker = new Worker(new AsterSettings(1000, [Games.Make("g", "g.exe")]), log, watcher, null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), log),
            cleanTraceArchives: ct =>
            {
                _ = Interlocked.Increment(ref calls);
                clean(ct);
            });
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (int i = 0; i < 400 && (!watcher.Started || Volatile.Read(ref calls) == 0); i++)
            {
                await Task.Delay(25);
            }

            await Task.Delay(200); // 위임이 던진 예외의 기록이 남을 때까지
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        return (Volatile.Read(ref calls), watcher.Started, log);
    }

    [Fact]
    public async Task TheCleanupDelegateIsCalledOnceAtStartup()
    {
        (int calls, bool started, _) = await RunAsync(_ => { });

        Assert.Equal(1, calls);
        Assert.True(started);
    }

    [Fact]
    public async Task AThrowingCleanupDelegateIsLoggedAndTheServiceLoopKeepsRunning()
    {
        (int calls, bool started, ListLog log) = await RunAsync(_ => throw new IOException("boom"));

        Assert.Equal(1, calls);
        Assert.True(started);
        Assert.Contains(log.Lines, l => l.Contains("trace archive cleanup failed (IOException: boom)", StringComparison.Ordinal));
    }
}
