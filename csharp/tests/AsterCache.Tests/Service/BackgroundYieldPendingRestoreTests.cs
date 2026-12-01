using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보: 이전 세션이 못 되돌려 재시도 중인 항목이 남은 채 새 세션이 열려도, 그 항목은 세션 중 정리와 추가 적용에서 빠지고 세션이 끝날 때 함께 되돌리기를 시도합니다. 기록을 지우는 것은 목록을 끝까지 읽어 끝났다고 확인됐을 때만 합니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldPendingRestoreTests
{
    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) };

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    private bool InState(int pid) => _w.State?.Contains($"\"pid\": {pid}", StringComparison.Ordinal) == true;

    // 첫 세션이 big.exe (50) 를 낮추고 끝났지만 되돌리기 한 쪽이 실패해 항목이 재시도 목록에 남은 상태의 배경 양보.
    private BackgroundYield WithPendingEntry(Action fail, Action heal)
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        fail();
        y.End();
        Assert.True(InState(50));
        heal();
        return y;
    }

    private BackgroundYield WithPendingMemory(out Action reopen)
    {
        BackgroundYield y = WithPendingEntry(() => _ = _w.SetFails.Add(50), () => _ = _w.SetFails.Remove(50));
        reopen = () => y.Begin("game started", settle: false);
        return y;
    }

    // 유지에서 새로 낮출 프로세스 하나: 낮춘 기록이 바뀌어 상태 파일이 다시 쓰이므로, 그 파일로 유지가 기록을 지웠는지 직접 볼 수 있음.
    private void AddFresh(int pid) => _ = _w.Add(pid, $"fresh{pid}.exe", wsMib: 100);

    // 2분 뒤의 30초 틱 (유지가 도는 틱): list 가 그 틱이 받은 프로세스 목록.
    private void MaintainTick(BackgroundYield y, IReadOnlyList<(int Pid, string Exe)> list)
    {
        _w.Now += TimeSpan.FromMinutes(2);
        y.Tick(list);
    }

    // 유지는 낮춘 기록을 쓴 뒤에 정리하므로 (정리만으로는 파일을 다시 쓰지 않음), 정리 결과는 새 프로세스를 하나 더 낮추는 다음 유지의 파일에서 보임.
    private void MaintainTwice(BackgroundYield y, Func<IReadOnlyList<(int Pid, string Exe)>> list)
    {
        MaintainTick(y, list());
        AddFresh(_nextFresh++);
        MaintainTick(y, list());
    }

    private int _nextFresh = 80;

    private IReadOnlyList<(int Pid, string Exe)> Without(int pid) => [.. _w.Snapshot().Where(p => p.Pid != pid)];

    [Fact]
    public void AnIncompleteProcessListInTheMaintenanceNeverErasesThePendingEntryAndTheSessionEndRestoresIt()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        Assert.Equal(1, _w.Procs[50].Priority); // 낮춘 값이 남아 있음
        reopen();
        Assert.Equal([(50, 1), (50, 5)], _w.Sets); // 첫 세션의 낮추기와 끝의 되돌리기 시도뿐: 새 세션은 다시 낮추지도 원래 값을 새로 적지도 않음
        AddFresh(70);
        _ = _w.HiddenFromEnumeration.Add(50); // 열거가 끝까지 가지 못해 50 이 목록에 없음

        MaintainTwice(y, () => Without(50));

        Assert.True(InState(70)); // 유지는 파일을 다시 썼고
        Assert.True(InState(50)); // 대기 항목은 남음

        _ = _w.HiddenFromEnumeration.Remove(50);
        y.End();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AListReadToTheEndThatShowsThePendingProcessEndedPrunesItJustLikeBefore()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        AddFresh(70);
        _ = _w.Procs.Remove(50); // 되돌릴 프로세스가 정말 끝남

        MaintainTwice(y, _w.Snapshot);

        Assert.True(InState(70));
        Assert.False(InState(50));
    }

    [Fact]
    public void ANumberTakenOverByAnotherProcessOfTheSameNameIsPrunedFromThePendingEntriesOnlyWhenTheCreationTimeDiffers()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        AddFresh(70);
        _w.Procs[50].Created += 5 * Second; // 같은 이름의 다른 프로세스가 번호를 이어받음 (살아 있고 목록에도 있음)

        MaintainTwice(y, _w.Snapshot);

        Assert.True(InState(70));
        Assert.False(InState(50)); // 넘어온 항목은 생성 시각까지 확인해 지움
    }

    [Fact]
    public void AStaleTickListThatMissesALiveSameProcessDoesNotPruneThePendingEntry()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        AddFresh(70);

        MaintainTwice(y, () => Without(50)); // 틱이 받은 목록에는 없지만 다시 읽은 목록에는 같은 프로세스가 있음

        Assert.True(InState(70));
        Assert.True(InState(50));
    }

    [Fact]
    public void ThisSessionsOwnEntryIsKeptOnAnIncompleteListAndPrunedWhenTheListIsCompleteAndTheProcessEnded()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(51, "own.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        AddFresh(70);
        _ = _w.HiddenFromEnumeration.Add(51);
        MaintainTwice(y, () => Without(51));
        Assert.True(InState(70));
        Assert.True(InState(51)); // 끝까지 읽지 못한 목록: 지우지 않음

        _ = _w.HiddenFromEnumeration.Remove(51);
        _ = _w.Procs.Remove(51); // 정말 끝남
        MaintainTwice(y, _w.Snapshot);

        Assert.False(InState(51)); // 기존과 같이 정리됨
    }

    [Fact]
    public void AnEnumerationThatThrowsKeepsTheRecordsAndTheRestOfTheMaintenanceGoesOn()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        AddFresh(70);
        _w.ListThrows = true;

        MaintainTwice(y, () => Without(50));

        Assert.Contains(_w.Sets, s => s.Pid == 70); // 새 프로세스를 낮추는 일은 계속됨
        Assert.True(InState(50)); // 기록은 보존됨
        Assert.True(Logged("the process list could not be read, records are kept"), string.Join(" | ", _log.Lines));

        _w.ListThrows = false;
        y.End();
        Assert.Equal(5, _w.Procs[50].Priority);
    }

    [Fact]
    public void AChildOfAReusedNumberIsNotRestoredFromTheOldPendingRecordOfTheEndedProcess()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        _ = _w.Procs.Remove(50); // 대기 항목의 프로세스가 끝나고, 그 번호를 무관한 프로세스가 이어받아 자식을 남기고 끝남
        YieldWorld.Proc kid = _w.Add(61, "kid.exe", priority: 1);
        (kid.Parent, kid.Created, kid.Io) = (50, _w.Start.ToFileTime() + (90 * Second), 1);

        _w.Now = _w.Start.AddMinutes(3);
        y.End();

        Assert.Equal([1, 1], new[] { kid.Priority, kid.Io }); // 자식에는 쓰지 않음
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 61);
    }

    [Fact]
    public void AChildOfThePendingProcessThatIsStillTheSameProcessIsRestoredAsBefore()
    {
        BackgroundYield y = WithPendingMemory(out Action reopen);
        reopen();
        YieldWorld.Proc kid = _w.Add(61, "kid.exe", priority: 1);
        (kid.Parent, kid.Created, kid.Io) = (50, _w.Start.ToFileTime() + (90 * Second), 1);

        _w.Now = _w.Start.AddMinutes(3);
        y.End();

        Assert.Equal([5, 1], new[] { kid.Priority, kid.Io }); // 부모가 살아 있고 생성 시각이 기록과 같음: 부모 기록에 있는 쪽 (메모리) 만 되돌림
    }

    [Fact]
    public void TheLateCpuLoweringNeverWritesToThePendingEntry()
    {
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: false) };
        BackgroundYield y = WithPendingEntry(() => _ = _w.IoSetFails.Add(50), () => _ = _w.IoSetFails.Remove(50)); // I/O 쪽만 남음
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) };
        y.Begin("game started", settle: false);

        MaintainTick(y, _w.Snapshot());

        Assert.DoesNotContain(_w.CpuSets, s => s.Pid == 50);
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        y.End();
        Assert.Equal([5, 2, 0x20], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
    }

    [Fact]
    public void AnInUseSwitchSkipsThePendingEntry()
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
    public void ADeferredMemoryLoweringFilledByTheFastPathSkipsThePendingEntry()
    {
        BackgroundYield y = WithPendingEntry(() => _ = _w.IoSetFails.Add(50), () => _ = _w.IoSetFails.Remove(50)); // 메모리는 되돌렸고 I/O 쪽만 남음
        YieldWorld.Proc pending = _w.Procs[50];
        _ = _w.Procs.Remove(50); // 새 세션이 열릴 때는 없었다가
        y.Begin("game started", settle: false);
        _w.Procs[50] = pending; // 같은 프로세스로 (생성 시각이 같음) 나중에 보임
        y.FastTick();
        y.FastTick(); // 빠른 경로가 고르지만 이미 기록된 항목이라 낮추지 않고 메모리 쪽을 미룬 목록에 올림
        _w.Sets.Clear();

        MaintainTick(y, _w.Snapshot());

        Assert.Empty(_w.Sets); // 미룬 낮추기도 대기 항목에는 쓰지 않음
        Assert.Equal(5, _w.Procs[50].Priority);
    }

    [Fact]
    public void ARevalidateOnAnIncompleteListKeepsTheRecordOfAProcessThatBecameExcluded()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(51, "own.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe"), Games.Make("own", "own.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) }; // 세션 중 그 프로그램이 게임으로 등록됨: 제외 대상이 되어 되돌려야 함
        _ = _w.HiddenFromEnumeration.Add(51);

        MaintainTick(y, Without(51));

        Assert.True(InState(51)); // 열거가 끝까지 가지 못해 빠진 번호는 끝난 것이 아니라 모름: 기록을 남김
    }

    [Fact]
    public void TheIoSettingTurnedOffReleaseKeepsTheIoRecordWhenTheListIsIncomplete()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(51, "own.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundIoPriority: false) };
        _ = _w.HiddenFromEnumeration.Add(51);

        y.Tick(Without(51));

        Assert.Contains("\"io_priority\"", _w.State, StringComparison.Ordinal); // 되돌리지 못한 쪽은 기록에 남음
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
        Assert.True(InState(50));

        _ = _w.SessionUnknown.Remove(50);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot()); // 끝난 뒤의 재시도는 끝난 시각부터 셈

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.True(Logged("retried restoring after the session ended (1/10)"), string.Join(" | ", _log.Lines));
        Assert.Null(_w.State);
    }

    [Fact]
    public void TheRetryLimitIsGivenAnewAtEverySessionEndSoAnEntryThatKeepsFailingIsRetriedAgainEachTime()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        for (int session = 0; session < 2; session++)
        {
            y.Begin("game started", settle: false);
            _ = _w.SessionUnknown.Add(50); // 되돌릴 때마다 읽지 못함
            y.End();
            for (int i = 0; i < BackgroundYield.RestoreRetryTries + 2; i++)
            {
                _w.Now += BackgroundYield.RestoreRetryEvery;
                y.Tick(_w.Snapshot());
            }
        }

        Assert.Equal(2 * BackgroundYield.RestoreRetryTries, _log.Lines.Count(l => l.Contains("retried restoring after the session ended", StringComparison.Ordinal)));
        Assert.Equal(2, _log.Lines.Count(l => l.Contains("giving up restoring after the session ended", StringComparison.Ordinal)));
    }

    [Fact]
    public void WithNothingPendingTheRecordedOriginalValueAndTheEndResultAreUnchanged()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) };
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);

        MaintainTick(y, _w.Snapshot());
        y.End();

        Assert.Equal([5, 2, 0x20], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
        Assert.Null(_w.State);
    }
}
