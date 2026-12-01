using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보: 이전 세션이 못 되돌려 재시도 중인 항목이 남은 채 새 세션이 열려도, 그 항목은 세션 중 정리와 추가 적용에서 빠지고 세션이 끝날 때 원래 값으로 되돌아갑니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldPendingRestoreTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe")]);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    // 첫 세션이 big.exe (50) 를 낮추고 끝났지만 되돌리기 한 쪽이 실패해 항목이 재시도 목록에 남은 상태의 배경 양보.
    private BackgroundYield WithPendingEntry(Action fail, Action heal)
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        fail();
        y.End();
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);
        heal();
        return y;
    }

    private BackgroundYield WithPendingMemory(out Action reopen)
    {
        BackgroundYield y = WithPendingEntry(() => _ = _w.SetFails.Add(50), () => _ = _w.SetFails.Remove(50));
        reopen = () => y.Begin("game started", settle: false);
        return y;
    }

    // 2분 뒤의 30초 틱 (유지가 도는 틱): list 가 그 틱이 받은 프로세스 목록.
    private void MaintainTick(BackgroundYield y, IReadOnlyList<(int Pid, string Exe)> list)
    {
        _w.Now += TimeSpan.FromMinutes(2);
        y.Tick(list);
    }

    [Fact]
    public void AnIncompleteProcessListInTheMaintenanceNeverErasesThePendingEntryAndTheSessionEndRestoresIt()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        Assert.Equal(1, _w.Procs[50].Priority); // 낮춘 값이 남아 있음
        reopen();
        Assert.Equal([(50, 1), (50, 5)], _w.Sets); // 첫 세션의 낮추기와 끝의 되돌리기 시도뿐: 새 세션은 다시 낮추지도 원래 값을 새로 적지도 않음

        _ = _w.HiddenFromEnumeration.Add(50); // 열거가 끝까지 가지 못해 50 이 목록에 없음
        MaintainTick(y, [.. _w.Snapshot().Where(p => p.Pid != 50)]);

        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal); // 대기 항목은 남음

        _ = _w.HiddenFromEnumeration.Remove(50);
        y.End();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void EvenWithACompleteListThePendingEntryIsLeftToTheRestorePathAndNotPruned()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();

        MaintainTick(y, [.. _w.Snapshot().Where(p => p.Pid != 50)]); // 목록은 끝까지 읽혔지만 틱이 받은 목록에는 이름이 없음

        y.End(); // 파일은 다음에 쓸 때 줄어드므로 기록이 남았는지는 세션 끝의 되돌리기로 확인함

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void ThisSessionsOwnEntryIsPrunedOnlyWhenTheListIsConfirmedCompleteAndTheProcessEnded()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(51, "own.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        Assert.Contains("\"pid\": 51", _w.State, StringComparison.Ordinal);

        _ = _w.HiddenFromEnumeration.Add(51);
        MaintainTick(y, [.. _w.Snapshot().Where(p => p.Pid != 51)]);
        Assert.Contains("\"pid\": 51", _w.State, StringComparison.Ordinal); // 끝까지 읽지 못한 목록: 지우지 않음

        _ = _w.HiddenFromEnumeration.Remove(51);
        _ = _w.Procs.Remove(51); // 정말 끝남
        MaintainTick(y, _w.Snapshot());
        y.End();
        Assert.Null(_w.State); // 기존과 같이 기록이 정리됨
    }

    [Fact]
    public void TheLateCpuLoweringNeverWritesToThePendingEntry()
    {
        _settings = _settings with { Memory = new MemorySettings(BackgroundCpuPriority: false) };
        BackgroundYield y = WithPendingEntry(() => _ = _w.IoSetFails.Add(50), () => _ = _w.IoSetFails.Remove(50)); // I/O 쪽만 남음
        _settings = _settings with { Memory = new MemorySettings(BackgroundCpuPriority: true) };
        y.Begin("game started", settle: false);

        MaintainTick(y, _w.Snapshot());

        Assert.DoesNotContain(_w.CpuSets, s => s.Pid == 50);
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        y.End();
        Assert.Equal([5, 2, 0x20], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
    }

    [Fact]
    public void AnInUseSwitchAndADeferredLoweringAlsoSkipThePendingEntry()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        _w.Procs[50].CpuTicks += 120 * Second * 10; // 그 사이 CPU 를 많이 씀: 쓰는 중으로 판정되면 메모리 값을 4 로 바꿀 상황
        _w.Sets.Clear();

        MaintainTick(y, _w.Snapshot());

        Assert.Empty(_w.Sets); // 새로 쓰지 않음
        y.End();
        Assert.Equal(5, _w.Procs[50].Priority);
    }

    [Fact]
    public void ALongSessionDoesNotUseUpTheRetryLimitSoARestoreThatFailsAgainAtTheEndIsStillRetried()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        _w.Now += TimeSpan.FromMinutes(30); // 재시도 기한 (10분) 보다 긴 세션
        y.Tick(_w.Snapshot());
        _ = _w.SessionUnknown.Add(50); // 끝날 때 다시 못 읽음
        y.End();
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);

        _ = _w.SessionUnknown.Remove(50);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot()); // 끝난 뒤의 재시도는 끝난 시각부터 셈

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.True(Logged("retried restoring after the session ended (1/10)"), string.Join(" | ", _log.Lines));
        Assert.Null(_w.State);
    }

    [Fact]
    public void WithNothingPendingTheRecordedOriginalValueAndTheEndResultAreUnchanged()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _settings = _settings with { Memory = new MemorySettings(BackgroundCpuPriority: true) };
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);

        MaintainTick(y, _w.Snapshot());
        y.End();

        Assert.Equal([5, 2, 0x20], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
        Assert.Null(_w.State);
    }
}
