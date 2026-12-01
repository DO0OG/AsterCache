using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class DiskIoSeriesTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private const int ServicePid = 50;
    private const int GamePid = 10;
    private const uint GameDisk = 3;

    private static DiskIoSeries Series(bool mapped = true)
    {
        var series = new DiskIoSeries(Origin, mapped ? new HashSet<uint> { GameDisk } : null, ServicePid, pid => pid == GamePid);
        series.StartProcess(4, "System");
        series.StartProcess(77, @"C:\Tools\backup.exe");
        series.StartProcess(88, "other.exe");
        return series;
    }

    private static long Us(double seconds) => (long)(seconds * 1_000_000);

    private static DiskIoSeriesSnapshot End(DiskIoSeries s, double seconds = 10, long lost = 0) => s.Snapshot(Origin.AddSeconds(seconds), lost);

    [Fact]
    public void WriteBytesSplitByWriterKindAndTheTopOtherProcessIsNamed()
    {
        DiskIoSeries s = Series();
        s.AddWrite(3, GamePid, 1000, 2000, Us(0.1));
        s.AddWrite(3, ServicePid, 200, 1000, Us(0.2));
        s.AddWrite(3, 4, 300, 3000, Us(0.3)); // System (PID 4)
        s.AddWrite(3, 77, 400, 1000, Us(0.4));
        s.AddWrite(3, 88, 900, 4000, Us(0.5));
        s.AddWrite(3, 77, 600, 1000, Us(0.6)); // backup.exe 합계 1000 > other.exe 900
        s.AddWrite(3, -1, 50, 1000, Us(0.7)); // 헤더 PID 가 빔
        s.AddWrite(3, 999, 60, 1000, Us(0.8)); // 시작을 못 본 프로세스

        DiskIoSecond row = End(s, 1).Rows[0];

        Assert.Equal((1000L, 200L, 300L, 1900L, 110L), (row.GameWriteBytes, row.ServiceWriteBytes, row.SystemWriteBytes, row.OtherWriteBytes, row.UnknownWriteBytes));
        Assert.Equal(("backup.exe", 1000L), (row.OtherTopName, row.OtherTopBytes));
        Assert.Equal((8L, 14000L, 4000L), (row.WriteCount, row.WriteLatencySumUs, row.WriteLatencyMaxUs));
    }

    [Fact]
    public void SecondBoundariesGapsAndLateEventsGoToTheRightRows()
    {
        DiskIoSeries s = Series();
        s.AddWrite(3, GamePid, 100, 1000, Us(0.999999));
        s.AddWrite(3, GamePid, 200, 1000, Us(1.0)); // 경계는 다음 초
        s.AddWrite(3, GamePid, 400, 1000, Us(3.5)); // 2 초는 빈 초
        s.AddWrite(3, GamePid, 800, 1000, Us(2.9)); // 늦게 온 이벤트는 현재 (3) 초에 넣음

        DiskIoSeriesSnapshot snapshot = End(s, 4.2);

        Assert.Equal([0L, 1, 2, 3, 4], snapshot.Rows.Select(r => r.T));
        Assert.Equal([100L, 200, 0, 1200, 0], snapshot.Rows.Select(r => r.GameWriteBytes));
        Assert.False(snapshot.Capped);
    }

    [Fact]
    public void AReusedPidTakesTheNewImageAndAStoppedPidBecomesUnknown()
    {
        DiskIoSeries s = Series();
        s.AddWrite(3, 88, 100, 1000, Us(0.1));
        s.StopProcess(88);
        s.AddWrite(3, 88, 10, 1000, Us(0.2)); // 종료한 PID
        s.StartProcess(88, @"D:\x\new.exe"); // 재사용
        s.AddWrite(3, 88, 1000, 1000, Us(1.1));

        DiskIoSeriesSnapshot snapshot = End(s, 2);

        Assert.Equal(("other.exe", 100L, 10L), (snapshot.Rows[0].OtherTopName, snapshot.Rows[0].OtherTopBytes, snapshot.Rows[0].UnknownWriteBytes));
        Assert.Equal(("new.exe", 1000L), (snapshot.Rows[1].OtherTopName, snapshot.Rows[1].OtherTopBytes));
    }

    [Fact]
    public void TheSameProcessInTwoSecondsRestartsItsTopBytesEachSecond()
    {
        DiskIoSeries s = Series();
        s.AddWrite(3, 88, 500, 1000, Us(0.1));
        s.AddWrite(3, 88, 7, 1000, Us(1.1));

        DiskIoSeriesSnapshot snapshot = End(s, 2);

        Assert.Equal([500L, 7], snapshot.Rows.Take(2).Select(r => r.OtherTopBytes));
    }

    [Fact]
    public void OnlyTheGamePhysicalDiskCountsAndOnlyGameReadsAreCountedWithFlushes()
    {
        DiskIoSeries s = Series();
        s.AddWrite(5, GamePid, 100, 1000, Us(0.1)); // 다른 디스크
        s.AddRead(5, GamePid, 1000, Us(0.1));
        s.AddRead(3, GamePid, 1500, Us(0.2));
        s.AddRead(3, GamePid, 500, Us(0.3));
        s.AddRead(3, 88, 9000, Us(0.4)); // 게임이 아닌 읽기
        s.AddFlush(3, Us(0.5));
        s.AddFlush(5, Us(0.5));

        DiskIoSecond row = End(s, 1).Rows[0];

        Assert.Equal((0L, 0L), (row.WriteCount, row.GameWriteBytes));
        Assert.Equal((2L, 2000L, 1500L, 1L), (row.GameReadCount, row.GameReadLatencySumUs, row.GameReadLatencyMaxUs, row.FlushCount));
    }

    [Fact]
    public void AnUnmappedDiskIsNotObservedAndEventsBeforeTheOriginAreIgnored()
    {
        DiskIoSeries unmapped = Series(mapped: false);
        unmapped.AddWrite(3, GamePid, 100, 1000, Us(0.1));
        DiskIoSeriesSnapshot none = End(unmapped);
        Assert.False(none.Mapped);
        Assert.Empty(none.Rows);

        DiskIoSeries s = Series();
        s.AddWrite(3, GamePid, 100, 1000, -5);
        Assert.Equal(0, End(s, 1).Rows[0].WriteCount);
    }

    [Fact]
    public void RowsStopAtTheCapAndSaySo()
    {
        DiskIoSeries s = Series();
        s.AddWrite(3, GamePid, 1, 1000, Us(DiskIoSeries.MaxRows - 1));
        s.AddWrite(3, GamePid, 1, 1000, Us(DiskIoSeries.MaxRows + 5));

        DiskIoSeriesSnapshot snapshot = End(s, DiskIoSeries.MaxRows + 100, lost: 2);

        Assert.Equal(DiskIoSeries.MaxRows, snapshot.Rows.Count);
        Assert.True(snapshot.Capped);
        Assert.Equal(1, snapshot.Rows[^1].GameWriteBytes);
        Assert.Equal(2, snapshot.EventsLost);
    }

    [Fact]
    public void PidFourIsSystemEvenWithoutAStartEventAndAnImageNamedSystemOnAnotherPidIsOther()
    {
        var s = new DiskIoSeries(Origin, new HashSet<uint> { GameDisk }, ServicePid, pid => pid == GamePid);
        s.StartProcess(99, "System"); // 이름만 System 인 다른 PID
        s.AddWrite(3, 4, 100, 1000, Us(0.1)); // 시작 이벤트를 못 본 PID 4
        s.AddWrite(3, 99, 7, 1000, Us(0.2));

        DiskIoSecond row = End(s, 1).Rows[0];

        Assert.Equal((100L, 7L, 0L), (row.SystemWriteBytes, row.OtherWriteBytes, row.UnknownWriteBytes));
    }

    [Fact]
    public void ACompletionOfARequestIssuedBeforeThePidWasReusedIsUnknown()
    {
        DiskIoSeries s = Series();
        s.StartProcess(88, "new.exe", Us(5)); // PID 재사용: 5 초에 시작
        s.AddWrite(3, 88, 100, 2_000_000, Us(6)); // 요청은 4 초에 나감 (앞 주인)
        s.AddWrite(3, 88, 10, 500_000, Us(6.5)); // 요청 6 초

        DiskIoSeriesSnapshot snapshot = End(s, 7);

        Assert.Equal((100L, 10L), (snapshot.Rows[6].UnknownWriteBytes, snapshot.Rows[6].OtherWriteBytes));
    }

    [Fact]
    public void ObservationEndsAtTheStopTimeAndTheLastSecondIsMarkedPartial()
    {
        DiskIoSeries s = Series();
        s.AddWrite(3, GamePid, 1, 1000, Us(0.5));
        s.AddWrite(3, GamePid, 2, 1000, Us(2.25));

        DiskIoSeriesSnapshot snapshot = End(s, 2.3); // 멈춘 뒤 처리 스레드가 끝난 시각은 넘기지 않음

        Assert.Equal([0L, 1, 2], snapshot.Rows.Select(r => r.T));
        Assert.Equal([1000L, 1000, 300], snapshot.Rows.Select(r => r.ObservedMs));
        Assert.Equal(2, End(Series(), 2.0).Rows.Count); // 초 경계에서 멈추면 길이 0 인 초는 행이 없음
    }

    [Fact]
    public void TheTopOtherProcessNeedsNoPerSecondListEvenWhenManyProcessesComeAndGo()
    {
        DiskIoSeries s = Series();
        for (int pid = 2000; pid < 2500; pid++)
        {
            s.StartProcess(pid, $"p{pid}.exe");
            s.AddWrite(3, pid, pid - 1999, 1000, Us(0.1));
            s.StopProcess(pid);
        }

        DiskIoSecond row = End(s, 1).Rows[0];

        Assert.Equal(("p2499.exe", 500L), (row.OtherTopName, row.OtherTopBytes));
    }

    [Fact]
    public void TheProcessTableIsBounded()
    {
        DiskIoSeries s = Series();
        for (int pid = 1000; pid < 1000 + DiskIoSeries.MaxProcesses + 10; pid++)
        {
            s.StartProcess(pid, "p.exe");
        }

        s.AddWrite(3, 1000 + DiskIoSeries.MaxProcesses + 5, 100, 1000, Us(0.1)); // 표가 가득 차 못 담은 프로세스

        Assert.Equal(100, End(s, 1).Rows[0].UnknownWriteBytes);
    }

    [Fact]
    public void OnlyGameRequestsWithAnEventTickGoToTheRequestRingAndUnmappedDisksDoNotObserve()
    {
        var ring = new DiskRequestRing();
        var s = new DiskIoSeries(Origin, new HashSet<uint> { GameDisk }, ServicePid, pid => pid == GamePid, ring);
        s.StartProcess(88, "other.exe");
        long now = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;
        s.AddWrite(3, GamePid, 1000, 2000, Us(0.1), now);
        s.AddWrite(3, 88, 1000, 2000, Us(0.2), now);        // 게임 밖 쓰기
        s.AddRead(3, GamePid, 3000, Us(0.3), 4096, now);
        s.AddRead(3, 88, 3000, Us(0.4), 4096, now);         // 게임 밖 읽기
        s.AddRead(3, GamePid, 3000, Us(0.5), 4096);         // 이벤트 틱이 없음 (0)
        s.AddWrite(4, GamePid, 1000, 2000, Us(0.6), now);   // 다른 디스크

        Assert.Equal(2, ring.Total);

        var unmapped = new DiskRequestRing();
        var u = new DiskIoSeries(Origin, null, ServicePid, pid => pid == GamePid, unmapped);
        u.AddWrite(3, GamePid, 1000, 2000, Us(0.1), now);
        Assert.Equal(0, unmapped.Total);
        Assert.False(unmapped.Covers(now, now + 1));
    }

    [Fact]
    public void TheRequestRingKeepsUpdatingAfterThePerSecondRowsReachTheirCap()
    {
        var ring = new DiskRequestRing();
        var s = new DiskIoSeries(Origin, new HashSet<uint> { GameDisk }, ServicePid, pid => pid == GamePid, ring);
        long now = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;
        s.AddWrite(3, GamePid, 1000, 2000, Us(1), now);
        s.AddWrite(3, GamePid, 1000, 2000, Us(DiskIoSeries.MaxRows + 5), now + 10); // 행 상한 (7,200 초) 을 넘은 뒤의 요청
        s.AddRead(3, GamePid, 3000, Us(DiskIoSeries.MaxRows + 6), 4096, now + 20);

        DiskIoSeriesSnapshot snapshot = End(s, DiskIoSeries.MaxRows + 10);

        Assert.True(snapshot.Capped);
        Assert.Equal(3, ring.Total); // 초별 행은 담지 않아도 요청 고리는 플레이 끝까지 갱신
    }

    [Fact]
    public void ARequestOfAReusedPidIsNotCountedAndNonGameEventsOnlyAdvanceTheWatermark()
    {
        var ring = new DiskRequestRing();
        var s = new DiskIoSeries(Origin, new HashSet<uint> { GameDisk }, ServicePid, pid => pid == GamePid, ring);
        s.StartProcess(GamePid, "game.exe", Us(5)); // 이 번호의 지금 프로세스는 5 초에 시작
        s.StartProcess(88, "other.exe");
        long now = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;

        s.AddWrite(3, GamePid, 1000, Us(0.5), Us(5.1), now);       // 4.6 초에 나간 요청: 앞 주인의 것
        s.AddRead(3, GamePid, Us(0.5), Us(5.2), 4096, now + 1);    // 같은 이유로 세지 않음
        s.AddWrite(3, 88, 1000, 2000, Us(6), now + 5_000);          // 게임 밖: 요청이 아니라 전달 표시만
        s.AddWrite(3, GamePid, 1000, Us(0.1), Us(6.1), now + 9_000); // 게임 프로세스 시작 뒤의 요청

        Assert.Equal(1, ring.Total);
        Assert.Equal(now + 9_000, ring.Watermark);
    }
}
