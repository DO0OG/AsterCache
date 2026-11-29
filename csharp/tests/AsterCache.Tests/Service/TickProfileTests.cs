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
    [Fact]
    public void ReportsOnlyProcessesStartedAfterTheBaseline()
    {
        var scanner = new PidScanner();
        scanner.Scan(null);
        var seen = new List<int>();
        scanner.Scan(seen.Add);
        seen.Clear(); // 기준선 직후 사이에 우연히 뜬 다른 프로세스는 버림

        using Process child = Process.Start(new ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true })!; // 입력을 닫을 때까지 사는 cmd (ping 자식은 감지 시험이 오인함)
        for (int i = 0; i < 100 && !seen.Contains(child.Id); i++)
        {
            scanner.Scan(seen.Add);
            Thread.Sleep(50);
        }

        Assert.Contains(child.Id, seen);
        seen.Clear();
        scanner.Scan(seen.Add);
        Assert.DoesNotContain(child.Id, seen); // 이미 알린 PID 는 다시 알리지 않음
        child.StandardInput.Close();
        child.WaitForExit();
    }
}
