using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Core.Trace;

/// 플레이 전체의 읽기 기록을 메모리 버퍼 크기와 무관하게 임시 파일로 흘려 쓰는 저장소.
public sealed class RecordSpoolTests
{
    // 버퍼 한 쪽을 채울 때마다 쓰기가 끝나기를 기다려, 쓰기 속도와 무관하게 버림 없이 쌓는 흐름을 만든다 (서비스에서는 이벤트 속도가 쓰기보다 훨씬 느림).
    private static void AddAll(RecordSpool<long> spool, long count, int half, long stampBase = 0)
    {
        for (long i = 0; i < count; i++)
        {
            _ = spool.Add(i, stampBase + i);
            if (i % half == half - 1)
            {
                spool.DrainWrites();
            }
        }
    }

    [Fact]
    public void AMillionsOfRecordsLongerThanTheBufferAreAllKeptInOrder()
    {
        using var dir = new TempDir();
        const long total = 3_000_000;
        using var spool = new RecordSpool<long>(new long[8192], Path.Combine(dir.Path, "play.spool"), long.MaxValue);

        AddAll(spool, total, 4096);
        using SpooledRecords<long> records = spool.Complete();

        Assert.Equal(total, spool.Count);
        Assert.Equal((0L, 0L, null), (spool.StalledDrops, spool.CapDrops, spool.CapStamp));
        Assert.Equal((int)total, records.Count);
        long expected = 0;
        foreach (long value in records)
        {
            Assert.Equal(expected++, value);
        }

        Assert.Equal(total, expected);
        Assert.Equal(total - 1, records[(int)total - 1]); // 임의 위치 접근도 같은 값
        Assert.Equal(12_345L, records[12_345]);
    }

    [Fact]
    public void TheSpoolStopsAtTheDiskLimitAndRemembersWhenItWasReached()
    {
        using var dir = new TempDir();
        using var spool = new RecordSpool<long>(new long[1024], Path.Combine(dir.Path, "play.spool"), maxBytes: 1_000_000 * sizeof(long));

        AddAll(spool, 3_000_000, 512, stampBase: 7_000);
        using SpooledRecords<long> records = spool.Complete();

        Assert.Equal(1_000_000, records.Count);
        Assert.Equal(7_000L + 1_000_000, spool.CapStamp); // 상한을 넘긴 첫 기록의 시각 값
        Assert.Equal(2_000_000L, spool.CapDrops);
        Assert.Equal(999_999L, records[records.Count - 1]);
    }

    [Fact]
    public void AWriteThatIsStillRunningWhenTheOtherHalfFillsDropsTheRecordAndCountsIt()
    {
        using var dir = new TempDir();
        using var spool = new RecordSpool<long>(new long[4], Path.Combine(dir.Path, "play.spool"), long.MaxValue);
        int accepted = 0;

        for (int i = 0; i < 200_000; i++)
        {
            accepted += spool.Add(i) ? 1 : 0; // 쓰기를 기다리지 않는 빠른 생산자
        }

        using SpooledRecords<long> records = spool.Complete();

        Assert.Equal(accepted, records.Count);
        Assert.Equal(200_000L, accepted + spool.StalledDrops + spool.CapDrops);
        Assert.True(spool.StalledDrops > 0);
    }

    [Fact]
    public void RecordsThatCouldNotBeWrittenBecauseTheDiskFailedAreCountedAsLost()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "play.spool");
        using var spool = new RecordSpool<long>(new long[8], path, long.MaxValue);
        for (long i = 0; i < 5; i++)
        {
            _ = spool.Add(i); // 앞 절반 (0~3) 은 정상으로 쓰임
        }

        spool.DrainWrites();
        SpooledRecords<long> records;
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // 이후의 쓰기는 모두 실패함 (디스크 공간 소진과 같은 실패 경로)
        {
            for (long i = 5; i < 20; i++)
            {
                _ = spool.Add(i);
                spool.DrainWrites();
            }

            records = spool.Complete();
        }

        using (records)
        {
            Assert.True(spool.WriteFailed);
            Assert.Equal(spool.Count, records.Count + spool.WriteFailedDrops); // 받은 수 = 저장한 수 + 쓰기 실패로 잃은 수
            Assert.True(spool.WriteFailedDrops > 0);
            Assert.Equal([0L, 1, 2, 3], records); // 저장된 앞부분은 그대로
        }
    }

    [Fact]
    public void WithoutAFileTheSpoolStopsWhenTheBufferIsFullLikeTheOldBuffer()
    {
        using var spool = new RecordSpool<long>(new long[3], null, long.MaxValue);

        _ = spool.Add(1, 10);
        _ = spool.Add(2, 20);
        _ = spool.Add(3, 30);
        Assert.False(spool.Add(4, 40));
        using SpooledRecords<long> records = spool.Complete();

        Assert.Equal([1L, 2, 3], records);
        Assert.Equal((40L, 1L), (spool.CapStamp, spool.CapDrops));
    }

    [Fact]
    public void DisposingTheSnapshotRemovesTheTemporaryFile()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "play.spool");
        var spool = new RecordSpool<long>(new long[8], path, long.MaxValue);
        _ = spool.Add(1);
        SpooledRecords<long> records = spool.Complete();
        Assert.True(File.Exists(path));

        records.Dispose();

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TruncateCutsRecordsFromTheEnd()
    {
        using var spool = new RecordSpool<long>(new long[8], null, long.MaxValue);
        for (long i = 0; i < 5; i++)
        {
            _ = spool.Add(i);
        }

        using SpooledRecords<long> records = spool.Complete();
        records.Truncate(3);

        Assert.Equal([0L, 1, 2], records);
    }

    [Fact]
    public void LostSecondsKeepTheIncreaseOfEachSecondOnly()
    {
        var tracker = new LostSecondTracker();

        tracker.Note(1, 0);
        tracker.Note(2, 5);
        tracker.Note(3, 5);
        tracker.Note(4, 9);
        tracker.Note(5, 3); // 줄어든 값은 무시

        Assert.Equal(new Dictionary<long, long> { [2] = 5, [4] = 4 }, tracker.BySecond);
        Assert.Equal(9, tracker.Total);
    }
}
