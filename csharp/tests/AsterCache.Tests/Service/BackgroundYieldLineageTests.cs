using System.Diagnostics;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보: 낮춘 프로그램이 띄운 중간 프로세스가 잠깐 살다 끝나도, 세션 중 본 생성 기록으로 사슬을 이어 그 자손의 물려받은 값을 되돌립니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldLineageTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe")]);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    // 게임이 떠 있는 채 시작한 세션: big.exe (50) 가 낮춰지고 (원래 메모리 5, I/O 2), 빠른 경로의 기준 점검까지 끝낸 상태.
    private BackgroundYield Running()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        y.FastTick();
        return y;
    }

    // 세션이 열린 뒤 (after 초) 생겨 낮춘 값 (메모리 1, I/O 낮음) 을 물려받은 프로세스.
    private YieldWorld.Proc Inherited(int pid, string exe, int parent, int after)
    {
        YieldWorld.Proc p = _w.Add(pid, exe, priority: 1);
        (p.Parent, p.Created, p.Io) = (parent, _w.Start.ToFileTime() + (after * Second), 1);
        return p;
    }

    private static void Ticks(BackgroundYield y, int times)
    {
        for (int i = 0; i < times; i++)
        {
            y.FastTick();
        }
    }

    private void Finish(BackgroundYield y)
    {
        _w.Now = _w.Start.AddMinutes(2);
        y.End();
    }

    [Fact]
    public void AGrandchildWhoseMiddleProcessAlreadyEndedIsRecordedFromTheCreationRecordAndRestoredAtTheEnd()
    {
        BackgroundYield y = Running();
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 20);
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 21);
        y.FastTick(); // 둘 다 처음 보임: 부모 번호와 생성 시각을 기록
        _ = _w.Procs.Remove(70); // 중간 프로세스가 끝남
        y.FastTick(); // 자식이 두 번째로 보임: 사슬을 거슬러 낮춘 조상 (50) 에 이어짐

        Assert.Contains("\"pid\": 71", _w.State, StringComparison.Ordinal);

        Finish(y);

        Assert.Equal([5, 2], new[] { shell.Priority, shell.Io });
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.True(Logged("memory priority restored for 2 processes (1 inherited)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ALongerChainOfEndedMiddleProcessesIsFollowedToo()
    {
        BackgroundYield y = Running();
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 20);
        _ = Inherited(71, "wrapper2.exe", parent: 70, after: 21);
        YieldWorld.Proc tool = Inherited(72, "tool.exe", parent: 71, after: 22);
        y.FastTick();
        _ = _w.Procs.Remove(70);
        _ = _w.Procs.Remove(71);
        y.FastTick();

        Finish(y);

        Assert.Equal([5, 2], new[] { tool.Priority, tool.Io });
    }

    [Fact]
    public void AMiddleProcessTheServiceNeverSawLeavesTheChainUnverifiedAndTheProcessAlone()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 21); // 부모 70 은 점검 사이에 떴다 끝나 한 번도 안 보임
        Ticks(y, 2);

        Finish(y);

        Assert.Equal([1, 1], new[] { shell.Priority, shell.Io });
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 71);
        Assert.True(Logged("memory priority restored for 1 processes (0 inherited)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ARecordedLinkCreatedAfterTheChildIsAReusedNumberAndBreaksTheChain()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 20); // 진짜 부모는 이미 끝남
        _ = Inherited(70, "newer.exe", parent: 50, after: 30); // 그 번호를 나중에 다른 프로세스가 이어받음 (자식보다 늦게 생김)
        y.FastTick();
        Ticks(y, 1);
        _ = _w.Procs.Remove(70);
        Finish(y);

        Assert.Equal([1, 1], new[] { shell.Priority, shell.Io });
    }

    [Fact]
    public void AMiddleProcessCreatedBeforeTheAncestorWasLoweredPassesNothingOn()
    {
        BackgroundYield y = Running();
        _ = Inherited(70, "wrapper.exe", parent: 50, after: -10); // 조상이 낮춰지기 전에 생김: 낮은 값을 물려받지 않았음
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 21);
        y.FastTick();
        _ = _w.Procs.Remove(70);
        y.FastTick();
        Finish(y);

        Assert.Equal([1, 1], new[] { shell.Priority, shell.Io });
    }

    [Theory]
    [InlineData(3, 1)] // 메모리 값이 서비스 값이 아님: 스스로 정한 값
    [InlineData(1, 2)] // I/O 값은 보통: 물려받지 않았음 (그 쪽은 건드리지 않고 메모리 쪽만 되돌림)
    public void AValueThatIsNotTheServicesLowValueIsLeftAlone(int memory, int io)
    {
        BackgroundYield y = Running();
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 20);
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 21);
        (shell.Priority, shell.Io) = (memory, io);
        y.FastTick();
        _ = _w.Procs.Remove(70);
        y.FastTick();

        Finish(y);

        Assert.Equal(memory == 3 ? 3 : 5, shell.Priority); // I/O 만 물려받은 경우 메모리 값은 서비스 값 (1) 이라 되돌림
        Assert.Equal(2, shell.Io); // I/O 는 낮음이었으면 되돌리고 보통이었으면 그대로
    }

    [Fact]
    public void AProcessCreatedDuringTheGraceBetweenTheGameExitAndTheEndIsRestoredToo()
    {
        BackgroundYield y = Running();
        _ = _w.Procs.Remove(10); // 게임이 끝남: 종료 유예
        y.Tick(_w.Snapshot()); // 30초 틱이 게임이 사라진 것을 봄
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 40);
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 41);
        y.FastTick(); // 유예 중: 새로 낮추지는 않고 부모만 기록
        Assert.DoesNotContain(_w.Sets, s => s.Pid is 70 or 71);
        _ = _w.Procs.Remove(70);
        y.FastTick();

        Finish(y);

        Assert.Equal([5, 2], new[] { shell.Priority, shell.Io });
    }

    [Fact]
    public void TheOldOneLevelPathIsUnchanged()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Inherited(60, "kid.exe", parent: 50, after: 20);

        Finish(y);

        Assert.Equal([5, 2], new[] { kid.Priority, kid.Io });
        Assert.True(Logged("memory priority restored for 2 processes (1 inherited)"), string.Join(" | ", _log.Lines));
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
