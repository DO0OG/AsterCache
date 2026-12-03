using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class ProcessCounterDetailsTests
{
    [Fact]
    public void DetailedReadCountersRetainExeNamesAndSkipUnregisteredOrUnreadableProcesses()
    {
        IReadOnlyList<(int Pid, string ExeName, long ReadBytes)> counters = ProcessSnapshot.SelectReadCountersWithExeNames(
            [(10, "launcher.exe"), (11, "game.exe"), (12, "helper.exe")],
            ["LAUNCHER.EXE", "game.exe"],
            pid => pid == 11 ? null : pid * 100L);

        Assert.Equal([(10, "launcher.exe", 1000L)], counters);
    }

    [Fact]
    public void AutomaticTraceCountersCanBeSelectedFromTheSystemSnapshotWithoutOpeningPids()
    {
        IReadOnlyList<(int Pid, long ReadBytes)>? counters = ProcessSnapshot.SelectReadCountersWithoutOpeningProcesses(
            [new ProcessUsage(10, "launcher.exe", 0, 0, 120), new ProcessUsage(11, "GAME.EXE", 0, 0, 240), new ProcessUsage(12, "helper.exe", 0, 0, 360)],
            ["game.exe"]);

        Assert.Equal([(11, 240L)], counters);
    }

    [Fact]
    public void AnInvalidSystemReadCounterFailsClosedInsteadOfFallingBackToOpeningThePid()
    {
        IReadOnlyList<(int Pid, long ReadBytes)>? counters = ProcessSnapshot.SelectReadCountersWithoutOpeningProcesses(
            [new ProcessUsage(11, "game.exe", 0, 0, -1)], ["game.exe"]);

        Assert.Null(counters);
    }
}
