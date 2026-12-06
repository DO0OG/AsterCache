using AsterCache.Core.Apply;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tracer;
using Xunit;

namespace AsterCache.Tests.Service;

/// 업데이트가 치운 트레이스 보관본 (.stale, .stale.update) 의 정리: 정확한 이름·14 일·허용 게임만.
public sealed partial class AutoRelocatorTests
{
    private string Raw => AutoTracer.RawTracePath(_game);

    private string[] OldArchives() =>
    [
        Raw + ".stale",
        TraceWriter.RunPath(Raw, 1) + ".stale.update",
        TraceStageIndex.IndexPath(Raw) + ".stale",
        TraceStageIndex.RunMarksPath(TraceWriter.RunPath(Raw, 1)) + ".stale",
        IoSummaryStore.RunPath(TraceWriter.RunPath(Raw, 1)) + ".stale",
    ];

    private void Age(string path, double days)
    {
        _w.Files.Add(path);
        _w.FileTimes[path] = _w.Now - TimeSpan.FromDays(days);
    }

    private int Clean() => AutoRelocator.CleanTraceArchives(WorldEnv(), () => _settings, _log, CancellationToken.None, p => _w.Files.Remove(p));

    [Fact]
    public void OnlyTheExactArchivesOlderThanFourteenDaysAreRemoved()
    {
        UseAntiCheat(null);
        string[] old = OldArchives();
        foreach (string p in old)
        {
            Age(p, 20);
        }

        string young = TraceWriter.RunPath(Raw, 2) + ".stale";
        string sameName = Raw + "2.stale"; // 이름이 같은 접두사로 시작하는 다른 게임의 보관본
        string planStale = _game.Plan + AutoRelocator.StaleSuffix;
        string activeRun = TraceWriter.RunPath(Raw, 1);
        Age(young, 3);
        Age(sameName, 40);
        Age(planStale, 40);
        Age(activeRun, 40);

        Assert.Equal(old.Length, Clean());

        Assert.All(old, p => Assert.DoesNotContain(p, _w.Files));
        Assert.All(new[] { young, sameName, planStale, activeRun, Raw }, p => Assert.Contains(p, _w.Files));
        Assert.Contains(_log.Lines, l => l.Contains($"trace archives: removed {old.Length} files", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("forbidden")]
    [InlineData("unknown")]
    [InlineData("running")]
    [InlineData("locked")]
    [InlineData("young")]
    [InlineData("noraw")]
    public void NothingIsRemovedWhenTheGameIsNotCleanable(string why)
    {
        UseAntiCheat(why == "forbidden" ? "vanguard" : why == "unknown" ? AutoEnv.AntiCheatUnknown : null);
        foreach (string p in OldArchives())
        {
            Age(p, why == "young" ? 3 : 20);
        }

        if (why == "running")
        {
            _w.Running = true;
        }

        if (why == "noraw")
        {
            _w.Files.Remove(Raw);
        }

        using FileStream? hold = why == "locked" ? new FileStream(DataLock.PathFor(_game.Plan), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;

        Assert.Equal(0, Clean());

        Assert.All(OldArchives(), p => Assert.Contains(p, _w.Files));
    }

    [Fact]
    public void NothingIsRemovedWhileAnotherRegisteredGameRuns()
    {
        UseAntiCheat(null);
        AddOtherGame(Root);
        foreach (string p in OldArchives())
        {
            Age(p, 20);
        }

        _w.RunningExes.Add("other.exe");

        Assert.Equal(0, Clean());

        Assert.All(OldArchives(), p => Assert.Contains(p, _w.Files));
        Assert.Contains(_log.Lines, l => l.Contains("trace archives: skipped", StringComparison.Ordinal));
    }
}
