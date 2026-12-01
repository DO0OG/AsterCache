using System.Diagnostics;
using AsterCache.Core.Trace;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 긴 프레임마다 걸친 디스크 요청을 한 줄씩 남기는 기록: 열·값, 요약 로그, 줄 수 상한, 디스크 기록이 없는 게임에서는 아무것도 만들지 않음.
public sealed class LongFrameLogTests : IDisposable
{
    private static readonly long F = Stopwatch.Frequency;
    private static readonly long Base = Stopwatch.GetTimestamp() - (60 * F);
    private static readonly DateTimeOffset StartedAt = new(2026, 12, 2, 1, 2, 3, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_longframes_" + Guid.NewGuid().ToString("N"));
    private readonly DiskRequestRegistry _registry = new();
    private readonly ListLog _log = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static long T(double seconds) => Base + (long)(seconds * F);

    private static FrameSecond Frame(double start, double end) => new(1, 10, (end - start) * 1000, 1, 1, LongFrames: [new LongFrame(T(start), T(end))]);

    private DiskRequestRing Ring()
    {
        DiskRequestRing ring = _registry.Open("Game X");
        ring.Begin(T(-1));
        return ring;
    }

    private LongFrameLog Log() => new(_dir, "Game X", StartedAt, Base, _registry, _log);

    private string[] Rows()
    {
        string path = Path.Combine(_dir, LongFrameLog.FileName("Game X", StartedAt));
        return File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void ALongFrameRowHasTheOverlappingRequestsTheLongestOnesAndThePriorWrites()
    {
        DiskRequestRing ring = Ring();
        ring.Add(true, T(9.4), 400_000, 1000);        // 직전 1초 안에 끝난 쓰기 (0.4 초)
        ring.Add(false, T(10.05), 50_000, 4096);      // 프레임 안
        ring.Add(false, T(10.30), 250_000, 8192);     // 가장 오래 걸린 읽기 (10.05~10.30)
        ring.Add(true, T(10.20), 150_000, 65536);     // 프레임에 걸친 쓰기
        LongFrameLog log = Log();

        log.Add(Frame(10.0, 10.25), LoadState.NotLoading);
        log.Close();

        string[] rows = Rows();
        Assert.Equal(LongFrameLog.Header, rows[0]);
        Assert.All(rows, r => Assert.Equal(18, r.Split(',').Length));
        Assert.Equal("10000.0,10250.0,250.0,not_loading,ok,2,12288,1,65536,10050.0,10300.0,8192,10050.0,10200.0,65536,1,400.0,0.0", rows[1]);
        Assert.Contains(_log.Lines, l => l.Contains("long frames (over 100 ms): 1 (outside loading 1, loading 0, load unknown 0); with a disk record 1: write overlapped 1, read overlapped 1, neither 0; no disk record 0"));
    }

    [Fact]
    public void FramesOutsideTheObservedSpanHaveEmptyDiskColumnsAndNoDiskRecordIsCounted()
    {
        DiskRequestRing ring = Ring();
        ring.Close(T(20));
        LongFrameLog log = Log();

        log.Add(Frame(30.0, 30.2), LoadState.Loading);
        log.Add(Frame(5.0, 5.2), LoadState.Unknown);
        log.Close();

        string[] rows = Rows();
        Assert.Equal("30000.0,30200.0,200.0,loading,none,,,,,,,,,,,,,0.0", rows[1]);
        Assert.Equal("5000.0,5200.0,200.0,,ok,0,0,0,0,,,,,,,0,,0.0", rows[2]);
        Assert.Contains(_log.Lines, l => l.Contains("1 (outside loading 0, loading 1, load unknown 1)") || l.Contains(": 2 (outside loading 0, loading 1, load unknown 1)"));
        Assert.Contains(_log.Lines, l => l.Contains("with a disk record 1") && l.Contains("neither 1") && l.Contains("no disk record 1"));
    }

    [Fact]
    public void NothingIsCreatedWhenTheGameHasNoDiskRecord()
    {
        LongFrameLog log = Log();

        log.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        log.Close();

        Assert.False(Directory.Exists(_dir));
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public void ASecondWithoutLongFramesCreatesNeitherAFileNorALogLine()
    {
        _ = Ring();
        LongFrameLog log = Log();

        log.Add(new FrameSecond(1, 60, 30, 0, 0), LoadState.NotLoading);
        log.Close();

        Assert.False(Directory.Exists(_dir));
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public void RowsAreCappedWhileEveryLongFrameIsStillCounted()
    {
        _ = Ring();
        LongFrameLog log = Log();
        for (int i = 0; i < LongFrameLog.MaxRows + 5; i++)
        {
            log.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        }

        log.Close();

        string[] rows = Rows();
        Assert.Equal(LongFrameLog.MaxRows + 2, rows.Length); // 머리줄 + 상한 + cap 표지 줄
        Assert.Contains(",cap,", rows[^1]);
        Assert.Equal(18, rows[^1].Split(',').Length);
        Assert.Contains(_log.Lines, l => l.Contains($"long frames (over 100 ms): {LongFrameLog.MaxRows + 5}") && l.Contains("(capped)"));
    }

    [Fact]
    public void TheRingIsReleasedAtCloseAndAnEventClockFarFromTheReceiveMomentIsFlagged()
    {
        DiskRequestRing ring = Ring();
        ring.Add(false, Stopwatch.GetTimestamp() + (30 * F), 1000, 1); // 이벤트 시각이 미래: 같은 시계가 아님
        LongFrameLog log = Log();

        log.Add(Frame(10.0, 10.2), LoadState.NotLoading);
        log.Close();

        Assert.Contains(",clock_off,", Rows()[1]);
        Assert.Contains(_log.Lines, l => l.Contains("(large against 100 ms)"));
        Assert.Null(_registry.TryGet("Game X"));
    }
}
