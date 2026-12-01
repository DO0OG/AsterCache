using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 배경 양보의 빠른 경로: 새 번호가 있는 점검은 시스템 프로세스 조회 한 번으로 이름까지 얻고 프로세스 스냅숏은 찍지 않으며 (조회가 실패하면 수정 전처럼 스냅숏),
/// 같은 내용의 상태 파일은 다시 쓰지 않고, 번호 목록은 받은 집합에 채웁니다. 낮추는 대상·값·기록은 수정 전과 같습니다 (가짜 세계는 YieldWorld).
public sealed class BackgroundYieldFastQueryTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Games.Make("cod", "cod.exe")]);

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

        Assert.Equal(reads + 1, _w.UsageReads);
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
    }

    [Fact]
    public void AStateFileWithTheSameContentIsNotWrittenAgainWhileTheFileIsAsItWasWritten()
    {
        _w.StampState = true;
        BackgroundYield y = Running();
        int writes = _w.StateWrites;

        Assert.True(y.SaveState(durable: false)); // 쓴 그대로이고 직전 쓰기가 내구 쓰기라 건너뜀

        Assert.Equal(writes, _w.StateWrites);
    }

    [Fact]
    public void AChangedOrDeletedFileOrANewSessionOrADurableAfterACachedWriteIsWrittenAgain()
    {
        _w.StampState = true;
        BackgroundYield y = Running();
        int writes = _w.StateWrites;

        _w.TouchState(); // 밖에서 고침
        Assert.True(y.SaveState(durable: false));
        Assert.Equal(writes + 1, _w.StateWrites);

        Assert.True(y.SaveState(durable: true)); // 방금은 캐시만 쓰는 쓰기: 내구 쓰기는 같은 내용이어도 다시
        Assert.Equal(writes + 2, _w.StateWrites);

        _w.State = null; // 밖에서 지움
        Assert.True(y.SaveState(durable: true));
        Assert.Equal(writes + 3, _w.StateWrites);
        Assert.NotNull(_w.State);

        y.End();
        _w.Now = _w.Start.AddMinutes(5);
        y.Begin("game started", settle: false);
        Assert.NotNull(_w.State); // 세션 시작 뒤 첫 쓰기는 항상 씀
    }

    [Fact]
    public void WithoutAFileStampNothingIsSkipped()
    {
        BackgroundYield y = Running(); // 표지를 알 수 없는 환경 (기본)
        int writes = _w.StateWrites;

        Assert.True(y.SaveState(durable: true));

        Assert.Equal(writes + 1, _w.StateWrites);
    }

    [Fact]
    public void AFailedWriteIsNotRememberedAsWritten()
    {
        _w.StampState = true;
        BackgroundYield y = Running();
        _w.TouchState();
        _w.WriteFails = true;

        Assert.False(y.SaveState(durable: true));

        _w.WriteFails = false;
        int writes = _w.StateWrites;
        Assert.True(y.SaveState(durable: true));
        Assert.Equal(writes + 1, _w.StateWrites); // 실패 뒤에는 같은 내용이어도 다시 씀
    }
}
