using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 서비스 시작 때의 되돌리기 무결성: 쓰기 직전 생성 시각 대조, 조회 불명이면 기록 보존, 프로그램이 바꾼 값은 덮지 않음, 실패 사유별 집계와 오류 번호 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldRestoreTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe")]);

    private BackgroundYield Make() => _w.Yielder(() => _settings, _log);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    private bool InState(int pid) => _w.State?.Contains($"\"pid\": {pid}", StringComparison.Ordinal) == true;

    // 부모는 big.exe (원래 5, 낮춘 시각은 가짜 세계의 시작), 자식은 그 뒤에 떠서 낮은 값을 물려받은 프로세스.
    private YieldWorld.Proc Child(int pid, int parent, int priority = 1)
    {
        YieldWorld.Proc kid = _w.Add(pid, "kid.exe", priority: priority);
        (kid.Parent, kid.Created) = (parent, _w.Start.ToFileTime() + (20 * 10_000_000L));
        return kid;
    }

    [Theory]
    [InlineData(1, 4)] // 쉬는 값 1 로 낮춘 기록 위에서 쓰고 있는 값 4 로 바꾼 직후 죽음
    [InlineData(4, 1)] // 반대 방향
    public void ACrashDuringTheMemoryPrioritySwitchStillRestoresTheOriginalValueAtTheNextStart(int recordedApplied, int actual)
    {
        _ = _w.Add(50, "big.exe", priority: actual);
        _w.Seed(_w.Entry(50, "big.exe", extra: $", \"applied\": {recordedApplied}"));

        Make().Recover();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AValueOutsideTheTwoValuesTheServiceWritesIsLeftAloneAtRecover()
    {
        _ = _w.Add(50, "big.exe", priority: 3);
        _w.Seed(_w.Entry(50, "big.exe"));

        Make().Recover();

        Assert.Equal(3, _w.Procs[50].Priority);
        Assert.Empty(_w.Sets);
        Assert.Null(_w.State);
        Assert.True(Logged("1 left alone because the program changed them"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AChildWithNoRecordIsFoundWhenTheParentWasSwitchedToTheInUseValueAfterTheChildStarted()
    {
        _ = _w.Add(50, "big.exe", priority: 4); // 부모는 4 로 바뀌었고 기록의 적용값도 4
        _ = Child(60, 50, priority: 1); // 부모가 1 일 때 뜬 자식은 1 을 물려받음
        _w.Seed(_w.Entry(50, "big.exe", extra: ", \"applied\": 4"));

        Make().Recover();

        Assert.Equal([5, 5], new[] { _w.Procs[50].Priority, _w.Procs[60].Priority });
        Assert.Null(_w.State);
    }

    [Fact]
    public void ANumberTakenOverBetweenTheCheckAndTheWriteIsNeitherRestoredNorKept()
    {
        YieldWorld.Proc big = _w.Add(50, "big.exe", priority: 1);
        _w.DescribedCreated[50] = 1000; // 조회는 기록과 같은 생성 시각으로 보였지만
        big.Created = 2000; // 쓰는 순간에는 다른 프로세스
        _w.Seed(_w.Entry(50, "big.exe"));

        Make().Recover();

        Assert.Empty(_w.Sets);
        Assert.Null(_w.State);
        Assert.True(Logged("1 ended"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ARestoreDeniedAtWriteIsKeptInTheStateFileAndCountedAsDeniedWhileAnEndedOneIsDropped()
    {
        _ = _w.Add(50, "big.exe", priority: 1);
        _ = _w.Add(51, "other.exe", priority: 1);
        _w.DeniedPids.Add(50);
        _w.Seed(_w.Entry(50, "big.exe"), _w.Entry(51, "other.exe"), _w.Entry(52, "gone.exe"));

        Make().Recover();

        Assert.True(InState(50)); // 접근 거부: 다음 시작이 다시 시도
        Assert.False(InState(51));
        Assert.False(InState(52)); // 끝난 프로세스: 기록을 지움
        Assert.Equal(5, _w.Procs[51].Priority);
        Assert.True(Logged("1 left pending for a retry"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("1 access denied"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ARestoreThatFailsForAnotherReasonLogsItsErrorNumberAndKeepsTheEntry()
    {
        _ = _w.Add(50, "big.exe", priority: 1);
        _w.SetFails.Add(50);
        _w.FailureError = new ProcessWriteError(Win32Error: 8);
        _w.Seed(_w.Entry(50, "big.exe"));

        Make().Recover();

        Assert.True(InState(50));
        Assert.True(Logged("1 other: Win32 8"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AnEntryWhoseSessionOrDescriptionCannotBeReadIsKeptForTheNextStart()
    {
        _ = _w.Add(50, "big.exe", priority: 1);
        _ = _w.Add(51, "other.exe", priority: 1);
        _w.SessionUnknown.Add(50);
        _w.DescribeFails.Add(51);
        _w.Seed(_w.Entry(50, "big.exe"), _w.Entry(51, "other.exe"));

        Make().Recover();

        Assert.True(InState(50) && InState(51));
        Assert.Empty(_w.Sets);
        Assert.Equal([1, 1], new[] { _w.Procs[50].Priority, _w.Procs[51].Priority });
    }

    [Fact]
    public void AnEntryWhoseCurrentValueCannotBeReadIsKeptForEveryPartIncludingTheCpuClass()
    {
        _ = _w.Add(50, "big.exe", priority: 1);
        _w.ReadsFail.Add(50);
        _w.Seed(_w.Entry(50, "big.exe", extra: ", \"io_priority\": 2, \"cpu_priority\": 32"));

        Make().Recover();

        Assert.True(InState(50));
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"io_priority\": 2", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"cpu_priority\": 32", _w.State, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIncompleteProcessListNeverMakesTheEntriesLookEndedAndTheyAreRestoredAtTheNextCompleteStart()
    {
        _ = _w.Add(50, "big.exe", priority: 1);
        _w.HiddenFromEnumeration.Add(50); // 열거가 끝까지 가지 못해 목록에서 빠짐
        _w.Seed(_w.Entry(50, "big.exe"));

        Make().Recover();

        Assert.True(InState(50));
        Assert.Empty(_w.Sets);

        _w.HiddenFromEnumeration.Clear();
        Make().Recover();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void MemoryIoAndCpuAreEachRestoredOnlyWhenTheyHoldTheServicesLowValue()
    {
        YieldWorld.Proc big = _w.Add(50, "big.exe", priority: 1);
        (big.Io, big.Cpu) = (1, 0x4000);
        YieldWorld.Proc changed = _w.Add(51, "changed.exe", priority: 1);
        (changed.Io, changed.Cpu) = (2, 0x80); // I/O 와 CPU 는 그 사이 프로그램이 바꿈
        _w.Seed(_w.Entry(50, "big.exe", extra: ", \"io_priority\": 2, \"cpu_priority\": 32"), _w.Entry(51, "changed.exe", extra: ", \"io_priority\": 2, \"cpu_priority\": 32"));

        Make().Recover();

        Assert.Equal([5, 2, 0x20], new[] { big.Priority, big.Io, big.Cpu });
        Assert.Equal([5, 2, 0x80], new[] { changed.Priority, changed.Io, changed.Cpu });
        Assert.Null(_w.State);
    }
}
