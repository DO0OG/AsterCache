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
}
