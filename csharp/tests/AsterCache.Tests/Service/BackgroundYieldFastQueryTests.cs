using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보의 빠른 경로: 새 번호가 있는 점검은 시스템 프로세스 조회 한 번으로 이름까지 얻고 프로세스 스냅숏은 찍지 않으며 (조회가 실패하면 수정 전처럼 스냅숏),
/// 번호 목록은 받은 집합에 채웁니다. 낮추는 대상·값·기록은 수정 전과 같습니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldFastQueryTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private AsterSettings _settings = new AsterSettings(1000, [Games.Make("cod", "cod.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) };

    // 게임이 떠 있는 채 시작한 세션: big.exe (50) 가 낮춰지고 빠른 경로의 기준 점검까지 끝난 상태.
    private BackgroundYield Running(YieldWorld? world = null)
    {
        YieldWorld w = world ?? _w;
        _ = w.Add(10, "cod.exe");
        _ = w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        y.FastTick();
        return y;
    }

    [Fact]
    public void ANewChildIsReadWithOneSystemQueryAndNoSnapshot()
    {
        BackgroundYield y = Running();
        YieldWorld.Proc kid = _w.Add(70, "kid.exe", priority: 1);
        (kid.Parent, kid.Created, kid.Io) = (50, _w.Start.ToFileTime() + 200_000_000, 1);
        int reads = _w.UsageReads;
        int snapshots = _w.ProcessListCalls;

        y.FastTick();

        Assert.Equal(reads + 2, _w.UsageReads); // 앞의 조회 (바로 판정할 자식을 고름) 와 열기 직전의 새 조회
        Assert.Equal(snapshots, _w.ProcessListCalls); // 스냅숏 0번
        Assert.Contains("\"pid\": 70", _w.State, StringComparison.Ordinal);
    }

    [Fact]
    public void AProcessSeenTwiceIsLoweredFromTheSystemQueryWithoutASnapshot()
    {
        BackgroundYield y = Running();
        _ = _w.Add(80, "tool.exe", wsMib: 300);
        int snapshots = _w.ProcessListCalls;

        y.FastTick(); // 처음 보임: 기다림
        y.FastTick(); // 두 번째: 처리

        Assert.Equal(snapshots, _w.ProcessListCalls);
        Assert.Contains(_w.Sets, s => s.Pid == 80); // 쓰고 있는 것으로 보이면 메모리 우선순위를 한 단계만 낮춤 (값은 수정 전과 같음)
        Assert.Contains("\"pid\": 80", _w.State, StringComparison.Ordinal);
    }

    [Fact]
    public void WhenTheSystemQueryFailsTheSnapshotOfBeforeIsUsedAndTheOutcomeIsTheSame()
    {
        var scanned = new YieldWorld();
        var fallback = new YieldWorld();
        BackgroundYield a = Running(scanned);
        BackgroundYield b = Running(fallback);
        _ = scanned.Add(80, "tool.exe", wsMib: 300);
        _ = fallback.Add(80, "tool.exe", wsMib: 300);
        a.FastTick();
        b.FastTick();
        fallback.UsageFails = true; // 두 번째 점검에서 시스템 조회가 실패함
        int snapshots = fallback.ProcessListCalls;

        a.FastTick();
        b.FastTick();

        Assert.Equal(snapshots + 1, fallback.ProcessListCalls); // 수정 전처럼 스냅숏
        Assert.Equal(scanned.Sets, fallback.Sets);
        Assert.Equal(scanned.IoSets, fallback.IoSets);
        Assert.Equal(scanned.State, fallback.State);
    }

    [Fact]
    public void TheProcessNumbersAreReadIntoTheSameSetEveryTick()
    {
        BackgroundYield y = Running();
        int calls = _w.ProcessIdCalls;

        y.FastTick();
        y.FastTick();

        Assert.Equal(calls + 2, _w.ProcessIdCalls);
        Assert.Single(_w.IdSets); // 점검마다 새 집합을 만들지 않고 같은 인스턴스를 비우고 채움
    }

    [Fact]
    public void WithNothingLoweredYetOneSystemQueryIsReadAtTheMomentOfSelectionAndNoSnapshot()
    {
        _ = _w.Add(10, "cod.exe"); // 낮출 대상이 없는 세션: 낮춘 기록이 비어 앞의 조회를 건너뜀
        BackgroundYield y = _w.Yielder(() => _settings, _log);
        y.Begin("game started", settle: false);
        y.FastTick();
        _ = _w.Add(80, "tool.exe", wsMib: 300);
        y.FastTick(); // 처음 보임: 기다림
        int reads = _w.UsageReads;
        int snapshots = _w.ProcessListCalls;

        y.FastTick(); // 두 번째: 처리

        Assert.Equal(reads + 1, _w.UsageReads);
        Assert.Equal(snapshots, _w.ProcessListCalls);
        Assert.Contains(_w.Sets, s => s.Pid == 80);
    }

    [Fact]
    public void ANumberThatBecomesAGameBetweenTheTwoQueriesIsNotOpened()
    {
        BackgroundYield y = Running();
        _ = _w.Add(80, "tool.exe", wsMib: 300);
        y.FastTick(); // 처음 보임
        int firstRead = _w.UsageReads + 1; // 다음 점검의 앞의 조회
        _w.BeforeUsageRead = n =>
        {
            if (n == firstRead + 1)
            {
                _w.Procs[80].Exe = "cod.exe"; // 두 조회 사이에 같은 번호를 게임이 이어받음 (새 조회는 이 이름을 봄)
            }
        };

        y.FastTick();

        Assert.DoesNotContain(80, _w.Described);
        Assert.DoesNotContain(_w.Sets, s => s.Pid == 80);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheCpuClassFollowsTheGameCheckOfTheSecondQuery(bool gameEnds)
    {
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) };
        BackgroundYield y = Running();
        _ = _w.Add(80, "tool.exe", wsMib: 300);
        y.FastTick();
        int firstRead = _w.UsageReads + 1;
        _w.BeforeUsageRead = n =>
        {
            if (gameEnds && n == firstRead + 1)
            {
                _ = _w.Procs.Remove(10); // 두 조회 사이에 마지막 게임이 끝남
            }
        };

        y.FastTick();

        Assert.Contains(_w.Sets, s => s.Pid == 80); // 메모리 쪽은 그대로 판정
        Assert.Equal(!gameEnds, _w.CpuSets.Any(s => s.Pid == 80)); // 게임 실행 확인도 같은 (새) 조회로: 게임이 없으면 CPU 등급은 낮추지 않음 (수정 전 스냅숏과 같은 자리)
    }

    [Fact]
    public void ANumberMissingFromTheSecondQueryIsNotOpenedAndIsNotRevisited()
    {
        BackgroundYield y = Running();
        _ = _w.Add(80, "tool.exe", wsMib: 300);
        y.FastTick();
        int firstRead = _w.UsageReads + 1;
        _w.BeforeUsageRead = n =>
        {
            if (n == firstRead + 1)
            {
                _ = _w.Procs.Remove(80); // 두 조회 사이에 끝남
            }
        };

        y.FastTick();
        _w.BeforeUsageRead = null;
        _ = _w.Add(80, "tool.exe", wsMib: 300); // 같은 번호의 다른 프로세스가 다시 생김 (수정 전에도 이미 처리한 번호로 셈)
        int described = _w.Described.Count(p => p == 80);
        y.FastTick();

        Assert.Equal(0, described);
        Assert.Equal(0, _w.Described.Count(p => p == 80)); // 수정 전과 같은 처리: 처리한 번호로 남아 같은 점검에서 다시 열지 않음
    }
}
