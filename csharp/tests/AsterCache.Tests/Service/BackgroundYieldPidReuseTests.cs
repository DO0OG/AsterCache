using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보: 프로세스 번호가 다른 프로세스에 재사용돼도 옛 기록을 새 프로세스에 쓰지 않습니다. 물려받은 자식의 부모 근거는 살아 있고 생성 시각이 같은 부모뿐이고, 사용 표본은 생성 시각이 다르면 다른 프로세스로 셉니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldPidReuseTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) };

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    // 게임이 떠 있는 채 시작한 세션: big.exe (50) 가 낮춰짐 (원래 메모리 5, I/O 2).
    private BackgroundYield Running()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        return y;
    }

    // 세션이 열린 뒤 (after 초) 생겨 낮춘 값 (메모리 1, I/O 낮음) 을 가진 프로세스.
    private YieldWorld.Proc Low(int pid, string exe, int parent, int after)
    {
        YieldWorld.Proc p = _w.Add(pid, exe, priority: 1);
        (p.Parent, p.Created, p.Io) = (parent, _w.Start.ToFileTime() + (after * Second), 1);
        return p;
    }

    private void Finish(BackgroundYield y)
    {
        _w.Now = _w.Start.AddMinutes(3);
        y.End();
    }

    [Fact]
    public void AChildOfANumberTheLoweredProcessNoLongerOwnsIsNotRestoredFromTheOldRecord()
    {
        BackgroundYield y = Running();
        _ = _w.Procs.Remove(50); // 낮춘 프로세스가 끝나고
        YieldWorld.Proc reused = _w.Add(50, "big.exe"); // 같은 이름의 무관한 프로세스가 번호를 이어받아 (살아 있고 값은 보통)
        reused.Created = _w.Start.ToFileTime() + (30 * Second);
        YieldWorld.Proc kid = Low(61, "kid.exe", parent: 50, after: 40); // 그 프로세스의 자식이 낮은 값으로 남음

        Finish(y);

        Assert.Equal([1, 1], new[] { kid.Priority, kid.Io }); // 옛 부모의 원래 값을 쓰지 않음
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 61);
    }

    [Fact]
    public void AChildFirstJudgedAfterItsParentEndedIsNotRestoredAndIsCountedAsUnconfirmed()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);
        _ = _w.Procs.Remove(50); // 부모가 먼저 끝남 (자식과 함께 관측된 적 없음)

        _w.Now = _w.Start.AddMinutes(2);
        y.Tick(_w.Snapshot());
        Finish(y);

        Assert.Equal([1, 1], new[] { kid.Priority, kid.Io });
        Assert.True(Logged("memory priority restored for 0 processes (0 inherited)"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("no confirmed parent): kid.exe x1"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AChildJudgedWhileItsParentWasAliveIsStillRestoredAfterTheParentEnds()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);

        _w.Now = _w.Start.AddMinutes(2);
        y.Tick(_w.Snapshot()); // 유지가 부모가 살아 있는 동안 자식을 판정함
        Assert.Contains("\"pid\": 60", _w.State, StringComparison.Ordinal);
        _ = _w.Procs.Remove(50);
        Finish(y);

        Assert.Equal([5, 2], new[] { kid.Priority, kid.Io });
        Assert.True(Logged("memory priority restored for 1 processes (1 inherited)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AChildFoundAtTheEndWhileTheParentIsStillTheSameProcessIsRestoredAsBefore()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20); // 빠른 경로도 유지도 보기 전

        Finish(y);

        Assert.Equal([5, 2], new[] { kid.Priority, kid.Io });
        Assert.True(Logged("memory priority restored for 2 processes (1 inherited)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void WhenTheSystemQueryFailsTheParentIsUnknownSoTheChildIsDeferredAndJudgedAtTheNextMaintenance()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);
        _w.UsageFails = true; // 시스템 조회가 실패함

        _w.Now = _w.Start.AddMinutes(2);
        y.Tick(_w.Snapshot());
        Assert.DoesNotContain("\"pid\": 60", _w.State ?? string.Empty, StringComparison.Ordinal); // 아님으로 확정하지도 되돌리지도 않음

        _w.UsageFails = false;
        _w.Now = _w.Start.AddMinutes(4);
        y.Tick(_w.Snapshot()); // 다음 유지가 다시 판정

        Assert.Contains("\"pid\": 60", _w.State, StringComparison.Ordinal);
        Finish(y);
        Assert.Equal([5, 2], new[] { kid.Priority, kid.Io });
    }

    [Fact]
    public void AChildDeferredByAFailedQueryIsJudgedAtTheEndOfTheSessionToo()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);
        _w.UsageFails = true;
        _w.Now = _w.Start.AddMinutes(2);
        y.Tick(_w.Snapshot());
        _w.UsageFails = false;

        Finish(y);

        Assert.Equal([5, 2], new[] { kid.Priority, kid.Io });
    }

    [Fact]
    public void ARetryAfterTheEndDoesNotUseAParentRecordForANumberThatNoLongerBelongsToIt()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);
        _ = _w.DescribeFails.Add(60); // 끝날 때 자식을 읽지 못해 부모 기록을 재시도용으로 남김
        Finish(y);
        Assert.Equal(5, _w.Procs[50].Priority);

        _ = _w.Procs.Remove(50); // 부모가 끝나고 그 번호를 무관한 프로세스가 이어받아 자식 (이 프로세스) 을 남긴 뒤 끝남
        _ = _w.DescribeFails.Remove(60);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot());

        Assert.Equal([1, 1], new[] { kid.Priority, kid.Io });
    }

    [Fact]
    public void ARetryAfterTheEndStillRestoresAChildWhoseParentRecordIsTheSameLiveProcess()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);
        _ = _w.DescribeFails.Add(60);
        Finish(y);

        _ = _w.DescribeFails.Remove(60);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot()); // 부모는 살아 있고 생성 시각이 기록과 같음

        Assert.Equal([5, 2], new[] { kid.Priority, kid.Io });
    }

    [Fact]
    public void ACreationTimeOfZeroOrADifferentOneMeansUnknownAndCountsAsInUse()
    {
        var w = new UsageWindow();
        w.Add(TimeSpan.Zero, [U(1, 0, created: 100), U(2, 0, created: 0)]);
        w.Add(TimeSpan.FromSeconds(60), [U(1, 0, created: 100), U(2, 0, created: 0)]);

        Assert.False(w.IsInUse(1, 100)); // 같은 프로세스이고 쉼
        Assert.True(w.IsInUse(1, 300)); // 표본 이후 번호를 이어받은 대상
        Assert.True(w.IsInUse(1, 0)); // 대상의 생성 시각을 모름
        Assert.True(w.IsInUse(2, 100)); // 표본의 생성 시각을 모름
    }

    [Fact]
    public void TheSystemQueryCreationTimeOfThisProcessEqualsTheOpenedProcessCreationTime()
    {
        var all = new List<ProcessUsage>();

        Assert.True(ProcessFaults.Snapshot(all));

        ProcessUsage self = all.Single(u => u.Pid == Environment.ProcessId);
        Assert.NotEqual(0, self.CreateTime); // 이 PC 의 518개 프로세스에서 0 인 것은 없었음
        Assert.Equal(ProcessMemory.Describe(Environment.ProcessId)?.Created, self.CreateTime); // 열지 않는 조회와 연 프로세스의 생성 시각이 같아야 부모 확인에 쓸 수 있음
    }

    private static ProcessUsage U(int pid, long cpuTicks, long created) => new(pid, "p.exe", cpuTicks, 0, 0, 0, created);

    [Fact]
    public void AReusedPidWithLargerTotalsIsJudgedByItsOwnWholeTotalNotByTheDifferenceFromTheOldProcess()
    {
        var w = new UsageWindow();
        w.Add(TimeSpan.Zero, [U(1, 29_000_000, created: 100)]);
        w.Add(TimeSpan.FromSeconds(60), [U(1, 30_000_000, created: 200)]); // 번호를 이어받은 새 프로세스: 누계가 우연히 더 큼

        Assert.True(w.IsInUse(1, 200)); // 새 프로세스가 구간 안에 CPU 3 초를 썼음
    }

    [Fact]
    public void WithoutPidReuseTheSameProcessIsJudgedByTheDifferenceAsBefore()
    {
        var w = new UsageWindow();
        w.Add(TimeSpan.Zero, [U(1, 29_000_000, created: 100)]);
        w.Add(TimeSpan.FromSeconds(60), [U(1, 30_000_000, created: 100)]); // 같은 프로세스: 구간 동안 0.1 초

        Assert.False(w.IsInUse(1, 100));
    }
}
