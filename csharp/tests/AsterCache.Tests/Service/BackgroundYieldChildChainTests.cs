using System.Diagnostics;
using AsterCache.Core.Settings;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 서비스 시작 때의 복구: 낮춘 프로그램이 띄운 자식과 손자는 낮은 값을 물려받으므로 부모의 기록을 근거로 함께 되돌립니다. 부모 관계는 같은 조회에서 확인된 것만 씁니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldChildChainTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe"), Games.Make("lol", "lol.exe") with { OriginRoot = @"D:\Games\lol" }]);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    // 낮춘 부모 big.exe (50, 원래 메모리 우선순위 5) 의 기록이 상태 파일에 있고 부모는 낮은 값 (1) 으로 떠 있음.
    private void LoweredParent() => _ = _w.Add(50, "big.exe", priority: 1);

    // 낮춘 시각 뒤 (after 초) 에 생겨 낮은 값 (메모리 1) 을 물려받은 프로세스.
    private YieldWorld.Proc Inherited(int pid, string exe, int parent, int after, string? path = null)
    {
        YieldWorld.Proc p = _w.Add(pid, exe, priority: 1, path: path);
        (p.Parent, p.Created) = (parent, _w.Start.ToFileTime() + (after * Second));
        return p;
    }

    [Fact]
    public void AChildAndGrandchildOfALoweredProcessAreRestoredWithTheAncestorsOriginalValue()
    {
        LoweredParent();
        YieldWorld.Proc child = Inherited(60, "kid.exe", parent: 50, after: 20);
        YieldWorld.Proc grandchild = Inherited(61, "grandkid.exe", parent: 60, after: 30);
        _w.Seed(_w.Entry(50, "big.exe"));

        _w.Yielder(() => _settings, _log).Recover();

        Assert.Equal([5, 5, 5], new[] { _w.Procs[50].Priority, child.Priority, grandchild.Priority });
        Assert.Null(_w.State);
        Assert.True(Logged("restored memory priority for 3 processes left by the previous run"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AProcessCreatedBeforeTheParentWasLoweredIsLeftAlone()
    {
        LoweredParent();
        YieldWorld.Proc older = Inherited(60, "older.exe", parent: 50, after: -20);
        _w.Seed(_w.Entry(50, "big.exe"));

        _w.Yielder(() => _settings, _log).Recover();

        Assert.Equal(1, older.Priority);
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 60);
    }

    [Fact]
    public void GamesLaunchersAntiCheatSessionZeroAndGameFolderChildrenOfALoweredProcessAreNeverWritten()
    {
        LoweredParent();
        _ = Inherited(60, "cod.exe", parent: 50, after: 20);
        _ = Inherited(61, "steam.exe", parent: 50, after: 20);
        _ = Inherited(62, "vgtray.exe", parent: 50, after: 20);
        Inherited(63, "svc.exe", parent: 50, after: 20).Session = 0;
        _ = Inherited(64, "tool.exe", parent: 50, after: 20, path: @"D:\Games\lol\tool.exe");
        _w.Seed(_w.Entry(50, "big.exe"));

        _w.Yielder(() => _settings, _log).Recover();

        Assert.Equal([(50, 5)], _w.Sets);
        Assert.Empty(_w.Described.Intersect([60, 61, 62, 63])); // 이름·세션 단계에서 걸러져 열지도 않음 (게임 폴더 아래 64 는 경로를 읽어서 거름)
    }

    [Fact]
    public void TheSystemQueryReportsTheRealParentOfThisProcess()
    {
        var all = new List<ProcessUsage>();

        Assert.True(ProcessFaults.Snapshot(all));

        ProcessUsage self = all.Single(u => u.Pid == Environment.ProcessId);
        Assert.Equal(ProcessMemory.Describe(Environment.ProcessId)?.Parent, self.ParentPid);
        Assert.True(self.ParentPid > 4, $"parent {self.ParentPid}, process {Process.GetCurrentProcess().ProcessName}");
    }
}
