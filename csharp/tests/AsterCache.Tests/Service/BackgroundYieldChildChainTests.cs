using System.Diagnostics;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보: 낮춘 프로그램의 자식은 두 번 보이기를 기다리지 않고 처음 보인 점검에서 바로 물려받은 값을 기록해, 잠깐 살다 끝나는 중간 프로세스와 그 자식도 놓치지 않습니다. 부모 관계는 같은 조회에서 확인된 것만 씁니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldChildChainTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) };

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    // 게임이 떠 있는 채 시작한 세션: big.exe (50) 가 낮춰지고 (원래 메모리 5, I/O 2), 빠른 경로의 기준 점검까지 끝난 상태.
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

    private void Finish(BackgroundYield y)
    {
        _w.Now = _w.Start.AddMinutes(2);
        y.End();
    }

    [Fact]
    public void AChildAndGrandchildSeenForTheFirstTimeAreRecordedAtOnceSoTheyAreRestoredEvenWhenTheMiddleProcessEndsBeforeASecondLook()
    {
        BackgroundYield y = Running();
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 20);
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 21);

        y.FastTick(); // 처음 보인 점검: 부모가 낮춘 기록의 같은 프로세스라 바로 판정함

        Assert.Contains("\"pid\": 70", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"pid\": 71", _w.State, StringComparison.Ordinal);
        _ = _w.Procs.Remove(70); // 중간 프로세스가 끝남
        y.FastTick();

        Finish(y);

        Assert.Equal([5, 2], new[] { shell.Priority, shell.Io });
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.True(Logged("memory priority restored for 2 processes (1 inherited)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ALongerChainSeenTogetherIsRecordedAtOnceToo()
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
    public void AMiddleProcessThatEndedBeforeTheFirstLookLeavesTheChildUnconfirmedAndUntouchedButCounted()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 21); // 부모 70 은 점검 사이에 떴다 끝나 한 번도 안 보임
        y.FastTick();
        y.FastTick();

        Finish(y);

        Assert.Equal([1, 1], new[] { shell.Priority, shell.Io });
        Assert.True(Logged("memory priority restored for 1 processes (0 inherited)"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("background yield: 1 processes started during this session still have a low memory or I/O priority and were not restored (no confirmed parent): bash.exe x1"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void WhenNothingIsLeftOrTheyExistedBeforeTheSessionNoUnconfirmedLineIsWritten()
    {
        BackgroundYield y = Running();
        _ = Inherited(60, "older.exe", parent: 900, after: -5); // 세션 전에 이미 있던 낮은 프로세스
        y.FastTick();
        y.FastTick();

        Finish(y);

        Assert.False(Logged("no confirmed parent"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ANumberTheRecordedParentNoLongerOwnsIsNotAParentAtTheFirstLook()
    {
        BackgroundYield y = Running();
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 20); // 낮춘 부모 아래 기록될 중간 프로세스
        y.FastTick();
        Assert.Contains("\"pid\": 70", _w.State, StringComparison.Ordinal);
        _ = _w.Procs.Remove(70); // 끝난 뒤
        YieldWorld.Proc reused = _w.Add(70, "other.exe"); // 그 번호를 무관한 프로세스가 이어받음 (부모는 다른 프로세스, 값은 보통)
        (reused.Parent, reused.Created) = (1234, _w.Start.ToFileTime() + (30 * Second));
        YieldWorld.Proc stranger = Inherited(71, "stranger.exe", parent: 70, after: 31);
        int reads = _w.PriorityReads.Count;

        y.FastTick(); // 새 70 과 71 이 처음 보임: 부모 번호가 기록과 같아도 생성 시각이 달라 바로 판정하지 않음

        Assert.Equal(reads, _w.PriorityReads.Count);
        Assert.DoesNotContain("\"pid\": 71", _w.State, StringComparison.Ordinal);
        Finish(y);
        Assert.Equal([1, 1], new[] { stranger.Priority, stranger.Io }); // 이어받은 번호의 자식이라 낮춘 조상의 자손으로 보지 않음
    }

    [Theory]
    [InlineData(3, 1)] // 메모리 값이 서비스 값이 아님: 스스로 정한 값
    [InlineData(1, 2)] // I/O 값은 보통: 물려받지 않았음
    public void EachPartIsRestoredOnlyWhenItIsTheServicesLowValue(int memory, int io)
    {
        BackgroundYield y = Running();
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 50, after: 21);
        (shell.Priority, shell.Io) = (memory, io);

        y.FastTick();
        Finish(y);

        Assert.Equal(memory == 3 ? 3 : 5, shell.Priority);
        Assert.Equal(2, shell.Io);
    }

    [Fact]
    public void ADuringTheGraceAfterTheGameExitOnlyChildrenOfLoweredProgramsAreRecordedAndNothingNewIsLowered()
    {
        BackgroundYield y = Running();
        _ = _w.Procs.Remove(10); // 게임이 끝남: 종료 유예
        y.Tick(_w.Snapshot()); // 30초 틱이 게임이 사라진 것을 봄
        _ = Inherited(70, "wrapper.exe", parent: 50, after: 40);
        YieldWorld.Proc shell = Inherited(71, "bash.exe", parent: 70, after: 41);
        YieldWorld.Proc plain = _w.Add(80, "plain.exe", wsMib: 100);
        (plain.Parent, plain.Created) = (900, _w.Start.ToFileTime() + (42 * Second));

        y.FastTick();
        _ = _w.Procs.Remove(70);
        y.FastTick();

        Assert.DoesNotContain(_w.Sets, s => s.Pid == 80); // 새로 낮추지 않음
        Finish(y);
        Assert.Equal([5, 2], new[] { shell.Priority, shell.Io });
    }

    [Fact]
    public void AProcessSeenDuringTheGraceIsStillLoweredOnlyAfterTwoLooksOnceTheGameIsBack()
    {
        BackgroundYield y = Running();
        _ = _w.Procs.Remove(10);
        y.Tick(_w.Snapshot()); // 유예
        YieldWorld.Proc plain = _w.Add(80, "plain.exe", wsMib: 100);
        (plain.Parent, plain.Created) = (900, _w.Start.ToFileTime() + (42 * Second));
        y.FastTick();
        y.FastTick();
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 80);

        _ = _w.Add(10, "cod.exe"); // 게임이 다시 뜸
        y.Tick(_w.Snapshot());
        y.FastTick();
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 80); // 다시 뜬 뒤 처음 보인 점검

        y.FastTick();
        Assert.Contains(_w.Sets, s => s.Pid == 80); // 평소처럼 두 번째 점검
    }

    [Fact]
    public void TheSystemQueryIsReadAtMostOncePerCheckAndOnlyWhenANewNumberAppearsAndSomethingIsRecorded()
    {
        BackgroundYield y = Running();
        int reads = _w.UsageReads;

        y.FastTick();
        y.FastTick();
        Assert.Equal(reads, _w.UsageReads); // 새 번호가 없으면 읽지 않음

        _ = Inherited(70, "wrapper.exe", parent: 50, after: 20);
        _ = Inherited(71, "bash.exe", parent: 70, after: 21);
        _ = Inherited(72, "tool.exe", parent: 71, after: 22);
        y.FastTick();
        Assert.Equal(reads + 2, _w.UsageReads); // 새 번호가 셋이어도 두 번: 바로 판정할 자식을 고르는 앞의 조회와 대상 선택 직전의 새 조회
    }

    [Fact]
    public void TheOldOneLevelPathOfAChildFoundOnlyAtTheEndIsUnchanged()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Inherited(60, "kid.exe", parent: 50, after: 20); // 빠른 경로가 보기 전에 끝남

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
