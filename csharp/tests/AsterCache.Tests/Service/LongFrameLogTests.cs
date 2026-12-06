using System.Diagnostics;
using AsterCache.Core.Trace;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 긴 프레임마다 걸친 디스크 요청을 한 줄씩 남기는 기록: 열·값, 대조를 미뤘다가 늦게 끝난 요청까지 넣기, 불완전·덮임 표시와 요약의 "둘 다 없음", 줄 수 상한, 기록이 없는 게임과 낡은 고리에서 아무것도 만들지 않음.
public sealed class LongFrameLogTests : IDisposable
{
    private static readonly long F = Stopwatch.Frequency;
    private static readonly long Base = Stopwatch.GetTimestamp() - (40 * F); // 모든 시각은 40 초 전 기준 (받은 순간보다 앞서므로 같은 시계로 보임)
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 2, 1, 2, 3, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_longframes_" + Guid.NewGuid().ToString("N"));
    private readonly DiskRequestRegistry _registry = new();
    private readonly ListLog _log = new();
    private long _now = Base;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static long T(double seconds) => Base + (long)(seconds * F);

    private static FrameSecond Frame(double start, double end) => new(1, 10, (end - start) * 1000, 1, 1, LongFrames: [new LongFrame(T(start), T(end))]);

    private static FrameSecond NoFrames() => new(2, 60, 20, 0, 0);

    private DiskRequestRing Ring()
    {
        DiskRequestRing ring = _registry.Open("Game X");
        ring.Begin(T(-1));
        return ring;
    }

    private LongFrameLog Log() => new(_dir, "Game X", StartedAt, Base, _registry, _log, () => _now);

    private string[] Rows()
    {
        string path = Path.Combine(_dir, LongFrameLog.FileName("Game X", StartedAt));
        return File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private string[] StagedRows() => File.ReadAllText(LongFrameLog.StagePath(_dir, "Game X"))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static void Req(DiskRequestRing ring, bool write, double start, double end, long bytes) => ring.Add(write, T(end), (long)((end - start) * F), bytes);

    private string Summary() => Assert.Single(_log.Lines, l => l.Contains("long frames (100 ms or more)", StringComparison.Ordinal));

    [Fact]
    public void ALongFrameRowHasTheOverlappingRequestsTheLongestOnesAndThePriorWritesAfterTheDeferral()
    {
        DiskRequestRing ring = Ring();
        ring.Add(true, T(9.4), (long)(0.4 * F), 1000);        // 직전 1초 안에 끝난 쓰기 (0.4 초)
        Req(ring, false, 10.0, 10.05, 4096);                  // 프레임 안
        Req(ring, false, 10.05, 10.30, 8192);                 // 가장 오래 걸린 읽기 (10.05~10.30)
        Req(ring, true, 10.05, 10.20, 65536);                 // 프레임에 걸친 쓰기
        ring.Touch(T(16));                                    // 그 뒤로도 디스크 이벤트가 전달됨
        LongFrameLog log = Log();

        _now = T(10.25 + 1);
        log.Add(Frame(10.0, 10.25), LoadState.NotLoading);
        _now = T(10.25 + LongFrameLog.DeferSeconds + 1);
        log.Add(NoFrames(), LoadState.NotLoading);          // 미룬 시간이 지나 줄이 됨
        log.Close();

        string[] rows = Rows();
        Assert.Equal(LongFrameLog.Header, rows[0]);
        Assert.All(rows, r => Assert.Equal(20, r.Split(',').Length));
        Assert.Equal("10000.0,10250.0,250.0,not_loading,ok,2,12288,1,65536,10050.0,10300.0,8192,10050.0,10200.0,65536,1,400.0,0.0,,", rows[1]);
        Assert.Contains("long frames (100 ms or more): 1 (outside loading 1, loading 0, load unknown 0); with a disk record 1: write overlapped 1, read overlapped 1, neither 0 (verified), unverified without overlap 0 (incomplete 0, ring partial 0); no disk record 0", Summary());
    }

    [Fact]
    public void ARequestThatCompletesAfterTheFrameWasSettledIsStillCountedBecauseTheCheckIsDeferred()
    {
        DiskRequestRing ring = Ring();
        LongFrameLog log = Log();
        _now = T(10.25 + 1);
        log.Add(Frame(10.0, 10.25), LoadState.NotLoading); // 이 시점에는 요청이 아직 끝나지 않음

        Req(ring, true, 10.1, 10.9, 32768);                 // 프레임 안에서 시작해 프레임이 확정된 뒤에 끝난 쓰기 (0.8 초)
        ring.Touch(T(17));
        _now = T(10.25 + LongFrameLog.DeferSeconds + 1);
        log.Close();

        Assert.Equal("10000.0,10250.0,250.0,not_loading,ok,0,0,1,32768,,,,10100.0,10900.0,32768,0,,0.0,,", Rows()[1]);
        Assert.Contains("write overlapped 1, read overlapped 0, neither 0 (verified)", Summary());
    }

    [Fact]
    public void ALineClosedBeforeTheDeferralPassedIsIncompleteAndNotCountedAsNeither()
    {
        _ = Ring();
        LongFrameLog log = Log();
        _now = T(10.25 + 1);
        log.Add(Frame(10.0, 10.25), LoadState.Loading);
        log.Close(); // 미룬 시간이 안 됐는데 플레이가 끝남

        Assert.Equal("10000.0,10250.0,250.0,loading,incomplete,0,0,0,0,,,,,,,0,,0.0,,", Rows()[1]);
        Assert.Contains("neither 0 (verified), unverified without overlap 1 (incomplete 1, ring partial 0)", Summary());
    }

    [Fact]
    public void AnObservationClosedBeforeTheDeferralEndedIsIncomplete()
    {
        DiskRequestRing ring = Ring();
        ring.Touch(T(30));
        ring.Close(T(15)); // 프레임 끝 + 미룬 시간 (20.25) 전에 관찰이 끝남: 그때 끝나지 않은 요청은 알 수 없음
        LongFrameLog log = Log();

        _now = T(40);
        log.Add(Frame(10.0, 10.25), LoadState.NotLoading);
        log.Close();

        Assert.Contains(",incomplete,", Rows()[1]);
        Assert.Contains("neither 0 (verified), unverified without overlap 1", Summary());
    }

    [Fact]
    public void WithoutDiskEventsDeliveredLongAfterTheFrameTheLineIsIncomplete()
    {
        DiskRequestRing ring = Ring();
        Req(ring, false, 1, 2, 1); // 가장 늦은 전달된 이벤트가 프레임 끝 + 5 초에 못 미침
        LongFrameLog log = Log();

        _now = T(40);
        log.Add(Frame(10.0, 10.25), LoadState.NotLoading);
        log.Close();

        Assert.Contains(",incomplete,", Rows()[1]);
    }

    [Fact]
    public void OverwrittenRequestsMarkTheRowPartialAndItIsNotCountedAsNeither()
    {
        DiskRequestRing ring = Ring();
        for (int i = 0; i < 10; i++)
        {
            ring.Add(false, T(0.5 + (i * 0.0001)), 1000, 1); // 앞으로 덮일 요청 (끝 0.5 초 안팎)
        }

        for (int i = 0; i < DiskRequestRing.Capacity; i++)
        {
            ring.Add(i % 2 == 0, T(10 + (i * 0.0001)), 1000, 1); // 한 바퀴를 채워 앞의 10건을 덮음
        }

        LongFrameLog log = Log();
        _now = T(40);
        log.Add(Frame(1.0, 1.1), LoadState.NotLoading); // 덮인 요청은 이 프레임 직전 1초 (0 초 이후) 안에 끝났을 수 있고, 남은 요청 중에는 걸친 것이 없음
        log.Close();

        Assert.Contains(",partial,", Rows()[1]);
        Assert.Contains("neither 0 (verified), unverified without overlap 1 (incomplete 0, ring partial 1)", Summary());
    }

    [Fact]
    public void FramesOutsideTheObservedSpanHaveEmptyDiskColumnsAndNoDiskRecordIsCounted()
    {
        DiskRequestRing ring = Ring();
        ring.Close(T(20));
        LongFrameLog log = Log();

        _now = T(60);
        log.Add(Frame(30.0, 30.2), LoadState.Loading);
        log.Add(Frame(5.0, 5.2), LoadState.Unknown);
        log.Close();

        string[] rows = Rows();
        Assert.Equal("30000.0,30200.0,200.0,loading,none" + new string(',', 13) + "0.0,,", rows[1]);
        Assert.Equal("5000.0,5200.0,200.0,,incomplete,0,0,0,0,,,,,,,0,,0.0,,", rows[2]); // 관찰 안이지만 그 뒤로 디스크 이벤트가 전달되지 않아 확인하지 못함
        Assert.Contains("(outside loading 0, loading 1, load unknown 1)", Summary());
        Assert.Contains("with a disk record 1", Summary());
        Assert.Contains("no disk record 1", Summary());
    }

    [Fact]
    public void NothingIsCreatedWhenTheGameHasNoDiskRecordOrTheRingBelongsToAnEarlierPlay()
    {
        LongFrameLog none = Log();
        _now = T(60);
        none.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        none.Close();
        Assert.False(Directory.Exists(_dir));
        Assert.Empty(_log.Lines);

        DiskRequestRing stale = Ring();
        stale.Close(T(-5)); // 이 플레이가 시작하기 전에 닫힌 고리 (앞 플레이의 것)
        LongFrameLog next = Log();
        next.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        next.Close();
        Assert.False(Directory.Exists(_dir));
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public void APlayWithoutLongFramesLeavesNoFileNoLogLineAndLeavesTheRingToItsOwner()
    {
        DiskRequestRing ring = Ring();
        LongFrameLog log = Log();

        _now = T(60);
        log.Add(NoFrames(), LoadState.NotLoading);
        log.Close();

        Assert.False(Directory.Exists(_dir));
        Assert.Empty(_log.Lines);
        Assert.Same(ring, _registry.TryGet("Game X")); // 고리는 ETW 세션 소유자가 닫고 뺍니다.
    }

    [Fact]
    public void ADiagnosticPlayWritesAHeaderWhenMeasuredButHasNoLongFrames()
    {
        DiskRequestRing ring = _registry.Open("Game X", diskReadLogOnly: true);
        ring.Begin(Base);
        LongFrameLog log = Log();

        log.Close("measured");
        Assert.True(LongFrameLog.StagePending(_dir, "Game X", ring, CancellationToken.None, "game exit"));

        string[] rows = StagedRows();
        Assert.Equal(2, rows.Length);
        Assert.Equal(LongFrameLog.Header, rows[0]);
        Assert.Equal("measured", rows[1].Split(',')[4]);
        Assert.Equal("0", rows[1].Split(',')[18]);
        Assert.Equal("game exit", rows[1].Split(',')[19]);
    }

    [Fact]
    public void AStagedDiagnosticTableStaysUntilDiscardedSoARepublishAfterAPauseHasTheSameContents()
    {
        DiskRequestRing ring = _registry.Open("Game X", diskReadLogOnly: true);
        ring.Begin(Base);
        Req(ring, false, 10.0, 10.05, 4096);
        ring.Touch(T(30));
        LongFrameLog log = Log();

        _now = T(10.25 + 1);
        log.Add(Frame(10.0, 10.25), LoadState.NotLoading);
        _now = T(10.25 + LongFrameLog.DeferSeconds + 1);
        log.Close("measured");
        Assert.True(LongFrameLog.StagePending(_dir, "Game X", ring, CancellationToken.None, "game exit"));
        string first = File.ReadAllText(LongFrameLog.StagePath(_dir, "Game X"));
        File.Delete(LongFrameLog.StagePath(_dir, "Game X")); // 게시 직전에 보류되면 임시 파일만 지워짐

        Assert.True(LongFrameLog.StagePending(_dir, "Game X", ring, CancellationToken.None, "game exit"));

        Assert.Equal(first, File.ReadAllText(LongFrameLog.StagePath(_dir, "Game X")));
        Assert.Equal(3, StagedRows().Length); // 머리 줄, 긴 프레임 줄, 요약 줄
        LongFrameLog.DiscardPending("Game X");
        Assert.False(LongFrameLog.StagePending(_dir, "Game X", ring, CancellationToken.None, "game exit")); // 버린 뒤에는 표가 없어 불가용 표지만 남김
        Assert.Contains("not_measured", File.ReadAllText(LongFrameLog.StagePath(_dir, "Game X")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("not_measured")]
    public void ADiagnosticPlayMarksPartialOrUnmeasuredFrames(string status)
    {
        DiskRequestRing ring = _registry.Open("Game X", diskReadLogOnly: true);
        ring.Begin(Base);
        LongFrameLog log = Log();

        log.Close(status, 3);
        Assert.True(LongFrameLog.StagePending(_dir, "Game X", ring, CancellationToken.None, "game exit"));

        string[] rows = StagedRows();
        Assert.Equal(2, rows.Length);
        Assert.Equal(status, rows[1].Split(',')[4]);
        Assert.Equal("3", rows[1].Split(',')[18]);
        Assert.Equal("game exit", rows[1].Split(',')[19]);
        Assert.Equal(20, rows[1].Split(',').Length);
    }

    [Fact]
    public void ADiscardedDiagnosticRingDoesNotPublishALongFrameFile()
    {
        DiskRequestRing ring = _registry.Open("Game X", diskReadLogOnly: true);
        ring.Begin(Base);
        ring.MarkDiscarded();

        Log().Close("not_measured");

        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void RowsAreCappedWhileEveryLongFrameIsStillCounted()
    {
        DiskRequestRing ring = Ring();
        ring.Touch(T(30));
        LongFrameLog log = Log();
        _now = T(60);
        for (int i = 0; i < LongFrameLog.MaxRows + 5; i++)
        {
            log.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        }

        log.Close();

        string[] rows = Rows();
        Assert.Equal(LongFrameLog.MaxRows + 2, rows.Length); // 머리줄 + 상한 + cap 표지 줄
        Assert.Contains(",cap,", rows[^1]);
        Assert.Equal(20, rows[^1].Split(',').Length);
        Assert.Contains($"long frames (100 ms or more): {LongFrameLog.MaxRows + 5}", Summary());
        Assert.Contains("(capped)", Summary());
        Assert.Contains($"neither {LongFrameLog.MaxRows + 5} (verified)", Summary()); // 줄을 못 남긴 프레임도 대조해 셈
    }

    [Fact]
    public void AnEventClockFarFromTheReceiveMomentIsFlaggedOnTheRowAndInTheSummary()
    {
        DiskRequestRing ring = Ring();
        ring.Add(false, Stopwatch.GetTimestamp() + (30 * F), 1000, 1); // 이벤트 시각이 미래: 같은 시계가 아님
        LongFrameLog log = Log();

        _now = T(60);
        log.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        log.Close();

        Assert.Contains(",clock_off,", Rows()[1]);
        Assert.Contains("(large against 100 ms)", Summary());
        Assert.Contains("unverified without overlap 1", Summary());
    }
}
