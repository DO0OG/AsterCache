using System.Diagnostics;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class TickProfileTests
{
    private static long Ms(long ms) => ms * Stopwatch.Frequency / 1000;

    [Fact]
    public void LogsOnlyTicksOverTheThresholdAndAtMostOncePerInterval()
    {
        long now = 0;
        var log = new ListLog();
        var profile = new TickProfile(log, "t", () => now, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(10));

        void Tick(long first, long second)
        {
            profile.Begin();
            now += Ms(first);
            profile.Mark("a");
            now += Ms(second);
            profile.Mark("b");
            profile.End();
        }

        Tick(30, 40); // 70 ms: 문턱 아래
        Assert.Empty(log.Lines);

        Tick(150, 5); // 155 ms: 줄을 남김, 1 ms 미만 단계는 빠짐
        Assert.Equal("Info: t took 155 ms: a 150 ms, b 5 ms", Assert.Single(log.Lines));

        now += Ms(60_000);
        Tick(200, 0); // 10분 안의 같은 종류는 남기지 않음
        Assert.Single(log.Lines);

        now += Ms(10 * 60_000);
        Tick(120, 0);
        Assert.Equal(2, log.Lines.Count);
    }

    [Fact]
    public void ATickExactlyAtTheThresholdIsNotLoggedButOneMillisecondOverIs()
    {
        long now = 0;
        var log = new ListLog();
        var profile = new TickProfile(log, "t", () => now, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(10));

        profile.Begin();
        now += Ms(100);
        profile.Mark("a");
        profile.End();
        Assert.Empty(log.Lines);

        profile.Begin();
        now += Ms(101);
        profile.Mark("a");
        profile.End();
        Assert.Equal("Info: t took 101 ms: a 101 ms", Assert.Single(log.Lines));
    }

    [Fact]
    public void ALogThatThrowsDoesNotReachTheTickAndTheIntervalStillApplies()
    {
        long now = 0;
        var log = new ThrowingLog();
        var profile = new TickProfile(log, "t", () => now, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(10));

        for (int i = 0; i < 2; i++)
        {
            profile.Begin();
            now += Ms(500);
            profile.Mark("a");
            profile.End(); // 예외가 나오면 시험이 실패
        }

        Assert.Equal(1, log.Attempts); // 실패한 시도도 10분 간격에 셈
    }

    private sealed class ThrowingLog : AsterCache.Core.Logging.ILog
    {
        public int Attempts { get; private set; }

        public void Write(AsterCache.Core.Logging.LogLevel level, string message, Exception? exception = null)
        {
            Attempts++;
            throw new IOException("log sink failed");
        }
    }

    [Fact]
    public void MarkWithoutBeginIsIgnored()
    {
        var log = new ListLog();
        var profile = new TickProfile(log, "t", () => 0);

        profile.Mark("x");
        profile.End();

        Assert.Empty(log.Lines);
    }
}

public sealed class PidScannerTests
{
    // 고정된 PID 목록을 차례로 돌려주는 조회: 버퍼가 모자라면 실제 조회처럼 두 배로 키워 돌려줌 (조회 때의 버퍼 길이를 lengths 에 남김)
    private static (PidReader Read, List<int> BufferLengths) Reader(params int[][] steps)
    {
        int call = 0;
        var lengths = new List<int>();
        int Read(ref uint[] ids)
        {
            int[] pids = steps[Math.Min(call++, steps.Length - 1)];
            while (ids.Length < pids.Length)
            {
                ids = new uint[ids.Length * 2];
            }

            lengths.Add(ids.Length);
            for (int i = 0; i < pids.Length; i++)
            {
                ids[i] = (uint)pids[i];
            }

            return pids.Length;
        }

        return (Read, lengths);
    }

    [Fact]
    public void BaselineIsNotReportedAndOnlyNewPidsAre()
    {
        (PidReader read, _) = Reader([1, 2, 3], [1, 2, 3], [1, 2, 3, 4], [1, 2, 3, 4]);
        var scanner = new PidScanner(read);
        var seen = new List<int>();

        scanner.Scan(null);
        scanner.Scan(seen.Add);
        Assert.Empty(seen);

        scanner.Scan(seen.Add);
        Assert.Equal([4], seen);

        scanner.Scan(seen.Add); // 이미 알린 PID 는 다시 알리지 않음
        Assert.Equal([4], seen);
    }

    [Fact]
    public void AShrunkListForgetsEndedPidsSoAReusedPidIsReportedAgain()
    {
        (PidReader read, _) = Reader([1, 2, 3, 4], [1, 2], [1, 2, 4]);
        var scanner = new PidScanner(read);
        var seen = new List<int>();

        scanner.Scan(null);
        scanner.Scan(seen.Add); // 3·4 가 끝남: 알릴 것 없음
        Assert.Empty(seen);

        scanner.Scan(seen.Add); // 4 가 다시 나타남
        Assert.Equal([4], seen);
    }

    [Fact]
    public void AGrownBufferIsKeptAndEveryPidInTheReturnedRangeIsSeen()
    {
        int[] big = [.. Enumerable.Range(1, 5000)];
        (PidReader read, List<int> lengths) = Reader([1, 2, 3], big, [.. big, 9999]);
        var scanner = new PidScanner(read);
        var seen = new List<int>();

        scanner.Scan(null);
        scanner.Scan(seen.Add);
        Assert.Equal(4997, seen.Count); // 기준선 3개 뒤 5000개 중 새 4997개
        Assert.Equal(big[3..], seen);

        seen.Clear();
        scanner.Scan(seen.Add);
        Assert.Equal([9999], seen);
        Assert.Equal([2048, 8192, 8192], lengths); // 늘린 버퍼를 다음 틱이 그대로 씀
    }
}
