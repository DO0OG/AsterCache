using AsterCache.Core.Settings;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 서비스 시작 때의 복구: 프로세스 번호가 다른 프로세스에 재사용돼도 옛 기록을 새 프로세스에 쓰지 않습니다. 물려받은 자식의 부모 근거는 살아 있고 생성 시각이 같은 부모뿐입니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldPidReuseTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe")]);

    // 낮춘 시각 뒤 (after 초) 에 생겨 낮은 값 (메모리 1) 을 가진 프로세스.
    private YieldWorld.Proc Low(int pid, string exe, int parent, int after)
    {
        YieldWorld.Proc p = _w.Add(pid, exe, priority: 1);
        (p.Parent, p.Created) = (parent, _w.Start.ToFileTime() + (after * Second));
        return p;
    }

    [Fact]
    public void AChildOfANumberTheLoweredProcessNoLongerOwnsIsNotRestoredFromTheOldRecord()
    {
        YieldWorld.Proc reused = _w.Add(50, "big.exe"); // 낮춘 프로세스는 끝나고 같은 이름의 무관한 프로세스가 번호를 이어받음 (값은 보통)
        reused.Created = _w.Start.ToFileTime() + (30 * Second);
        YieldWorld.Proc kid = Low(61, "kid.exe", parent: 50, after: 40); // 그 프로세스의 자식이 낮은 값으로 남음
        _w.Seed(_w.Entry(50, "big.exe"));

        _w.Yielder(() => _settings, _log).Recover();

        Assert.Equal(1, kid.Priority); // 옛 부모의 원래 값을 쓰지 않음
        Assert.Empty(_w.Sets);
        Assert.Null(_w.State);
    }

    [Fact]
    public void WhenTheSystemQueryFailsTheParentIsUnknownSoTheChildIsLeftAlone()
    {
        _ = _w.Add(50, "big.exe", priority: 1);
        YieldWorld.Proc kid = Low(60, "kid.exe", parent: 50, after: 20);
        _w.UsageFails = true;
        _w.Seed(_w.Entry(50, "big.exe"));

        _w.Yielder(() => _settings, _log).Recover();

        Assert.Equal(1, kid.Priority);
        Assert.Equal([(50, 5)], _w.Sets); // 기록이 있는 부모만 되돌림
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
}
