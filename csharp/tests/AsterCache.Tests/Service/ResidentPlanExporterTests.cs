using System.ComponentModel;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class ResidentPlanExporterTests
{
    private static readonly GameSettings Game = Games.Make("exporter", "exporter-game.exe");

    private static (IReadOnlyList<(int Pid, string Exe)>, bool) Snapshot(bool complete, params string[] exes) => ([.. exes.Select((exe, i) => (i + 1, exe))], complete);

    [Fact]
    public void AnIncompleteProcessListCountsAsAGameRunningAndACompleteOneIsReadAsIs()
    {
        Assert.True(ResidentPlanExporter.AnyGameRunning([Game], Snapshot(false)));
        Assert.True(ResidentPlanExporter.AnyGameRunning([Game], Snapshot(true, "EXPORTER-GAME.EXE")));
        Assert.False(ResidentPlanExporter.AnyGameRunning([Game], Snapshot(true, "other.exe")));
    }

    [Fact]
    public void AFailedProcessListOnlyStampsAndNeverRebuildsTheWholePlan()
    {
        using var dir = new TempDir();
        var settings = new AsterSettings(1000, [Game]);
        var exporter = new ResidentPlanExporter(dir.Path, dir.Combine("config.json"), () => settings, new ListLog(),
            () => throw new Win32Exception(5));

        exporter.Rebuild();

        Assert.False(File.Exists(dir.Combine("resident_plan.json"))); // 새로 만들었다면 파일이 생겼을 것
    }
}
