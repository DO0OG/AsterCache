using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보의 쓰기·복원 무결성: 쓰기 직전 생성 시각 대조, 조회 불명이면 기록 보존과 상한 있는 재시도, 프로그램이 바꾼 값은 덮지 않음, 실패 사유별 집계 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldRestoreTests
{
    private const long Mib = YieldWorld.Mib;
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe")]) with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) };

    private BackgroundYield Make() => _w.Yielder(() => _settings, _log);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void ANumberTakenOverBetweenTheCheckAndTheWriteIsNeverLoweredOrTrimmed()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _w.DescribedCreated[50] = 1000; // 조회는 고른 때의 생성 시각을 알려 줌
        _w.Procs[50].Created = 2000; // 그 뒤 번호를 다른 프로세스가 이어받음

        Make().Begin("trigger", settle: false);

        Assert.Empty(_w.Sets);
        Assert.Empty(_w.IoSets);
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Equal(2, _w.Procs[50].Io);
        Assert.Equal(500 * Mib, _w.Procs[50].Ws); // 비우지 않음
        Assert.Null(_w.State); // 쓰지 못한 쪽은 기록에서 지움
    }

    [Fact]
    public void ANumberTakenOverBetweenTheRestoreCheckAndTheWriteIsNeitherRestoredNorKept()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        int sets = _w.Sets.Count;
        _w.DescribedCreated[50] = 1000;
        _w.Procs[50].Created = 2000; // 같은 이름의 다른 프로세스가 이어받음

        y.End();

        Assert.Equal(sets, _w.Sets.Count); // 새 프로세스에는 쓰지 않음
        Assert.Equal(1, _w.Procs[50].Priority);
        Assert.Null(_w.State);
        Assert.True(Logged("2 failed (0 access denied, 2 ended, 0 other)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AnEntryWhoseSessionOrDescriptionCannotBeReadIsKeptAndRestoredByALaterTick()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(51, "other.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.SessionUnknown.Add(50);
        _ = _w.DescribeFails.Add(51);

        y.End();

        Assert.Equal([1, 1], new[] { _w.Procs[50].Priority, _w.Procs[51].Priority }); // 같은 프로세스인지 알 수 없어 쓰지 않음
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"pid\": 51", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("2 left pending"), string.Join(" | ", _log.Lines));

        _ = _w.SessionUnknown.Remove(50);
        _ = _w.DescribeFails.Remove(51);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot()); // 세션이 끝난 뒤의 30초 틱이 다시 시도

        Assert.Equal([5, 5], new[] { _w.Procs[50].Priority, _w.Procs[51].Priority });
        Assert.Equal([2, 2], new[] { _w.Procs[50].Io, _w.Procs[51].Io });
        Assert.Null(_w.State);
        Assert.True(Logged("retried restoring after the session ended (1/10)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AnEntryWhoseCurrentValuesCannotBeReadIsKeptForEveryPartIncludingTheCpuClass()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        Assert.Equal([1, 1, 0x4000], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
        _ = _w.ReadsFail.Add(50);

        y.End();

        Assert.Equal([1, 1, 0x4000], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
        Assert.Contains("\"cpu_priority\": 32", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"io_priority\": 2", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);

        _ = _w.ReadsFail.Remove(50);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot());

        Assert.Equal([5, 2, 0x20], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
        Assert.Null(_w.State);
    }

    [Fact]
    public void TheRetryStopsAtTheCountLimitKeepsTheEntryInTheStateFileAndWritesItOnlyWhenItChanges()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.SessionUnknown.Add(50);
        y.End();
        int writes = _w.StateWrites;

        for (int i = 0; i < BackgroundYield.RestoreRetryTries + 3; i++)
        {
            _w.Now += BackgroundYield.RestoreRetryEvery;
            y.Tick(_w.Snapshot());
        }

        Assert.Equal(BackgroundYield.RestoreRetryTries, _log.Lines.Count(l => l.Contains("retried restoring", StringComparison.Ordinal)));
        Assert.True(Logged("giving up restoring after the session ended, 1 left in the state file"), string.Join(" | ", _log.Lines));
        Assert.Equal(writes, _w.StateWrites); // 바뀐 것이 없으면 상태 파일을 다시 쓰지 않음
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);

        _ = _w.SessionUnknown.Remove(50);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot());
        Assert.Equal(1, _w.Procs[50].Priority); // 상한 뒤에는 틱이 더 시도하지 않음

        Make().Recover(); // 다음 시작의 복구가 다시 시도
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void TheRetryAlsoStopsAtThePeriodLimit()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.SessionUnknown.Add(50);
        y.End();

        for (int i = 0; i < 4; i++)
        {
            _w.Now += BackgroundYield.RestoreRetryMax / 2;
            y.Tick(_w.Snapshot());
        }

        Assert.Equal(1, _log.Lines.Count(l => l.Contains("retried restoring", StringComparison.Ordinal))); // 5분 뒤 한 번, 10분 뒤에는 기한을 먼저 확인해 조회·쓰기 없이 멈춤
        Assert.True(Logged("giving up"));
    }

    [Fact]
    public void RestoreRetriesRunEvenWhenTheSettingIsTurnedOffAfterTheSessionEnded()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        AsterSettings on = _settings;
        AsterSettings current = on;
        BackgroundYield y = _w.Yielder(() => current, _log);
        y.Begin("trigger", settle: false);
        _ = _w.SessionUnknown.Add(50);
        y.End();
        current = on with { Memory = new MemorySettings(BackgroundYield: false) };
        _ = _w.SessionUnknown.Remove(50);
        _w.Now += BackgroundYield.RestoreRetryEvery;

        y.Tick(_w.Snapshot());

        Assert.Equal(5, _w.Procs[50].Priority);
    }

    [Fact]
    public void ValuesTheProgramChangedItselfAreNotOverwrittenAtRestore()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(51, "other.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        (_w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu) = (3, 0, 0x80); // 프로그램이 셋 모두 스스로 바꿈
        int before = _w.Sets.Count + _w.IoSets.Count + _w.CpuSets.Count;

        y.End();

        Assert.Equal([3, 0, 0x80], new[] { _w.Procs[50].Priority, _w.Procs[50].Io, _w.Procs[50].Cpu });
        Assert.Equal([5, 2, 0x20], new[] { _w.Procs[51].Priority, _w.Procs[51].Io, _w.Procs[51].Cpu }); // 건드리지 않은 쪽은 정상 복원
        Assert.Equal(before + 3, _w.Sets.Count + _w.IoSets.Count + _w.CpuSets.Count); // 51 의 셋만 씀
        Assert.Null(_w.State);
        Assert.True(Logged("3 left alone because the program changed them"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ARestoreDeniedAtWriteIsKeptAndCountedAsDeniedWhileAnEndedOneIsDropped()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.DeniedPids.Add(50);

        y.End();

        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("2 failed (2 access denied, 0 ended, 0 other)"), string.Join(" | ", _log.Lines)); // 메모리와 I/O 두 쪽
        Assert.True(Logged("2 left pending") || Logged("1 left pending"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void TheMaintenanceLineSplitsWriteFailuresByReasonAcrossTheFirstApplyAndTheDeferredMemoryApply()
    {
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        _ = _w.Add(60, "failing.exe");
        _ = _w.Add(61, "denied.exe");
        _ = _w.Add(62, "taken.exe");
        _ = _w.SetFails.Add(60);
        _ = _w.DeniedPids.Add(61);
        _w.DescribedCreated[62] = 1000;
        _w.Procs[62].Created = 2000;
        y.FastTick();
        y.FastTick();
        y.FastTick();
        _w.Now += TimeSpan.FromMinutes(2);

        y.Tick(_w.Snapshot());

        // 60: 메모리 쓰기 실패가 처음 적용과 보류 메모리 적용에서 각각 한 번 (그 밖 2), 61: 메모리·I/O·CPU 가 처음에, 메모리가 보류 적용에서 한 번 더 (거부 4), 62: 같은 순서로 (종료 4)
        Assert.True(Logged("10 failed (4 access denied, 4 ended, 2 other)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void TheLateCpuApplyUsesTheSameApplyPathAndReportsWriteFailuresByReason()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false); // 게임이 없어 CPU 는 낮추지 않음
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        _ = _w.Add(10, "cod.exe"); // 게임이 뜸
        _ = _w.CpuSetFails.Add(50);
        _w.Now += BackgroundYield.MaintainEvery;
        long applied = y.AppliedTotal;

        y.Tick(_w.Snapshot());

        Assert.True(Logged("CPU priority lowered for 0 processes (game started), 1 failed (0 access denied, 0 ended, 1 other)"), string.Join(" | ", _log.Lines));
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.DoesNotContain("cpu_priority", _w.State, StringComparison.Ordinal); // 못 낮춘 쪽은 기록에서 지움
        Assert.Equal(applied, y.AppliedTotal);
    }

    // 부모는 big.exe (원래 5, 낮춘 시각은 가짜 시계의 시작), 자식은 그 뒤에 떠서 낮은 값을 물려받은 프로세스.
    private YieldWorld.Proc Child(int pid, int parent, int priority = 1)
    {
        YieldWorld.Proc kid = _w.Add(pid, "kid.exe", priority: priority);
        (kid.Parent, kid.Created) = (parent, _w.Start.ToFileTime() + (20 * 10_000_000L));
        return kid;
    }

    private string StateOf(int pid, int original, int applied) =>
        $"{{\"lowered\": [{{\"pid\": {pid}, \"exe\": \"big.exe\", \"created\": 1000, \"lowered_at\": {_w.Start.ToFileTime()}, \"priority\": {original}, \"applied\": {applied}}}]}}";

    [Theory]
    [InlineData(1, 4)] // 쉬는 값 1 로 낮춘 기록 위에서 쓰고 있는 값 4 로 바꾼 직후 죽음
    [InlineData(4, 1)] // 반대 방향
    public void ACrashDuringTheMemoryPrioritySwitchStillRestoresTheOriginalValueAtTheNextStart(int recordedApplied, int actual)
    {
        _ = _w.Add(50, "big.exe", priority: actual);
        _w.State = StateOf(50, 5, recordedApplied);

        Make().Recover();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AValueOutsideTheTwoValuesTheServiceWritesIsLeftAloneAtRecover()
    {
        _ = _w.Add(50, "big.exe", priority: 3);
        _w.State = StateOf(50, 5, 1);

        Make().Recover();

        Assert.Equal(3, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AChildWithNoRecordIsFoundWhenTheParentWasSwitchedToTheInUseValueAfterTheChildStarted()
    {
        _ = _w.Add(50, "big.exe", priority: 4); // 부모는 4 로 바뀌었고 기록의 적용값도 4
        _ = Child(60, 50, priority: 1); // 부모가 1 일 때 뜬 자식은 1 을 물려받음
        _w.State = StateOf(50, 5, 4);

        Make().Recover();

        Assert.Equal([5, 5], new[] { _w.Procs[50].Priority, _w.Procs[60].Priority });
        Assert.Null(_w.State);
    }

    [Fact]
    public void AChildThatCouldNotBeReadAtTheEndIsFoundAgainByTheRetry()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = Child(60, 50);
        _ = _w.DescribeFails.Add(60);

        y.End();

        Assert.Equal([5, 1], new[] { _w.Procs[50].Priority, _w.Procs[60].Priority }); // 자식은 아직 가리지 못함
        _ = _w.DescribeFails.Remove(60);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot());

        Assert.Equal(5, _w.Procs[60].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AnIncompleteProcessListNeverMakesTheEntriesLookEndedAndTheyAreRestoredOnceTheListIsComplete()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.HiddenFromEnumeration.Add(50);

        y.End();

        Assert.Equal(1, _w.Procs[50].Priority);
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);
        _ = _w.HiddenFromEnumeration.Remove(50);
        _w.Now += BackgroundYield.RestoreRetryEvery;
        y.Tick(_w.Snapshot());

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void TheRetryDeadlineIsCheckedBeforeAnyLookupOrWrite()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.SessionUnknown.Add(50);
        y.End();
        _ = _w.SessionUnknown.Remove(50);
        int sets = _w.Sets.Count;
        _w.Now += BackgroundYield.RestoreRetryMax + TimeSpan.FromSeconds(1); // 첫 틱이 기한 뒤에 옴

        y.Tick(_w.Snapshot());

        Assert.Equal(sets, _w.Sets.Count);
        Assert.Equal(1, _w.Procs[50].Priority);
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal); // 상태 파일에 남아 다음 시작이 처리
        Assert.True(Logged("giving up"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ARetryRecordLeftWhenANewSessionStartsKeepsTheOriginalValueAndIsRestoredAtItsEnd()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.SessionUnknown.Add(50);
        y.End();
        _ = _w.SessionUnknown.Remove(50);

        y.Begin("trigger again", settle: false);

        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal); // 낮춘 값 1 이 원래 값으로 기록되지 않음
        Assert.DoesNotContain("\"priority\": 1", _w.State, StringComparison.Ordinal);
        y.End();
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AProcessWhoseImageNameDiffersFromTheListedNameIsNotSelectedBecauseItsNumberWasTakenOver()
    {
        _ = _w.Add(50, "big.exe", path: @"C:\Users\u\AppData\Local\Programs\app\other.exe", wsMib: 500); // 목록은 big.exe, 연 핸들의 경로는 다른 이름

        Make().Begin("trigger", settle: false);

        Assert.Empty(_w.Sets);
        Assert.Empty(_w.IoSets);
        Assert.Empty(_w.Trimmed);
        Assert.Null(_w.State);
    }
}
