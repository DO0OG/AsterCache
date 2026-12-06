using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using AsterCache.Tracer;
using Xunit;

namespace AsterCache.Tests.Tracer;

/// 파일 열기·읽기 (요청과 완료)·닫기를 플레이 전체에 남기는 수집기와 그 파일 형식의 왕복.
public sealed class FileEventCollectorTests
{
    private const string Game = @"\Device\HarddiskVolume3\Games\a.bin";
    private const int GamePid = 10;
    private const int OtherPid = 99;

    private static (FileEventCollector Collector, RecordSpool<FileEventRecord> Spool) Create()
    {
        var tree = new ProcessTree(["game.exe"], trackAttribution: true);
        _ = tree.Start(GamePid, 1, "game.exe");
        _ = tree.Start(OtherPid, 1, "other.exe");
        var spool = new RecordSpool<FileEventRecord>(new FileEventRecord[20_000], null, long.MaxValue);
        return (new FileEventCollector(spool, tree, name => name.Replace(@"\Device\HarddiskVolume3", "D:", StringComparison.Ordinal)), spool);
    }

    [Fact]
    public void AReadGetsItsCompletionTimeAndStatusFromTheOperationEndWithTheSameIrp()
    {
        (FileEventCollector c, _) = Create();
        c.OnCreate(100, GamePid, 0xF1, Game, createOptions: 0x28, shareAccess: 1, createDisposition: 1);
        c.OnRead(200, GamePid, irp: 0xA, fileObject: 0xF1, key: 5, offset: 4096, size: 8192, ioFlags: 0x60900);
        c.OnOperationEnd(260, 0xA, ntStatus: 0, extraInfo: 8192);
        c.OnClose(300, 0xF1);

        using SpooledRecords<FileEventRecord> records = c.Complete(out long withoutCompletion);

        Assert.Equal(0, withoutCompletion);
        Assert.Equal([FileEventKind.Open, FileEventKind.Read, FileEventKind.Close], records.Select(r => r.Kind));
        FileEventRecord read = records[1];
        Assert.Equal((200L, 260L, 4096L, 8192u, 0x60900u, 0u, 8192u), (read.Qpc, read.EndQpc, read.Offset, read.Size, read.Flags, read.Status, read.ExtraInfo));
        Assert.Equal((0x28u, 1u, 1u), (records[0].Flags, records[0].Status, records[0].ExtraInfo)); // 열기 옵션·공유 방식·생성 방식
        Assert.Equal(records[0].NameId, records[2].NameId);
        Assert.Equal([@"D:\Games\a.bin"], c.Names);
    }

    [Fact]
    public void AReadWithoutACompletionEventIsCountedAndSavedWithZeroEndTime()
    {
        (FileEventCollector c, _) = Create();
        c.OnName(5, Game); // 열기 이벤트를 못 본 파일은 이름 이벤트 (파일 열쇠) 로 풂
        c.OnRead(200, GamePid, 0xA, 0xF1, 5, 0, 4096, 0);
        c.OnRead(210, GamePid, 0xB, 0xF1, 5, 4096, 4096, 0);
        c.OnOperationEnd(250, 0xB, 0, 4096);

        using SpooledRecords<FileEventRecord> records = c.Complete(out long withoutCompletion);

        Assert.Equal(1, withoutCompletion);
        Assert.Equal([210L, 200L], records.Select(r => r.Qpc)); // 완료 순서: 완료된 것이 먼저, 완료 없는 것은 끝에서
        Assert.Equal(0L, records[1].EndQpc);
        Assert.All(records, r => Assert.Equal(1u, r.NameId));
    }

    [Fact]
    public void AReusedIrpAndAFullPendingTableMarkTheReadsWhoseCompletionCannotBeKnownSeparatelyFromReadsWithoutCompletion()
    {
        (FileEventCollector c, _) = Create();
        c.OnRead(100, GamePid, irp: 0xA, 1, 5, 0, 10, 0);
        c.OnRead(110, GamePid, irp: 0xA, 1, 5, 10, 10, 0); // 같은 IRP 주소가 겹침: 앞 요청의 완료를 짝지을 수 없음
        for (int i = 0; i < FileEventCollector.MaxPendingReads; i++)
        {
            c.OnRead(200 + i, GamePid, irp: 0x1000UL + (ulong)i, 1, 5, 0, 1, 0); // 대기 표를 채워 넘침
        }

        using SpooledRecords<FileEventRecord> records = c.Complete(out long withoutCompletion);

        // 겹친 요청 하나 + 표가 넘칠 때 내보낸 8,192건 (겹친 둘째 요청 포함) 은 완료 여부를 알 수 없음, 넘친 뒤 들어온 마지막 한 건만 끝까지 완료가 오지 않음
        Assert.Equal(1 + FileEventCollector.MaxPendingReads, c.CompletionUnknownReads);
        Assert.Equal(1, withoutCompletion);
        Assert.Equal(1 + FileEventCollector.MaxPendingReads, records.Count(r => r.Reserved == 1));
    }

    [Fact]
    public void ACompletionAfterTheObservationEndKeepsTheRequestWithoutACompletionTime()
    {
        (FileEventCollector c, _) = Create();
        c.OnRead(100, GamePid, 0xA, 1, 5, 0, 10, 0);
        c.StopObservationAt(150);
        c.OnOperationEnd(200, 0xA, 0, 10);

        using SpooledRecords<FileEventRecord> records = c.Complete(out long withoutCompletion);

        FileEventRecord read = Assert.Single(records);
        Assert.Equal((100L, 0L, 0L), (read.Qpc, read.EndQpc, withoutCompletion));
    }

    [Fact]
    public void TheOpenAndCloseOfAFileShareAnOpenNumberInsteadOfTheKernelObjectAddress()
    {
        (FileEventCollector c, _) = Create();
        c.OnCreate(100, GamePid, 0xFFFF_AAAA_0000_1234, Game, 0, 1, 1);
        c.OnCreate(110, GamePid, 0xFFFF_AAAA_0000_5678, Game, 0, 1, 1);
        c.OnClose(200, 0xFFFF_AAAA_0000_5678);
        c.OnClose(210, 0xFFFF_AAAA_0000_1234);

        using SpooledRecords<FileEventRecord> records = c.Complete(out _);

        Assert.Equal([1L, 2, 2, 1], records.Select(r => r.Offset));
    }

    [Fact]
    public void EventsMixedIntoTheMiddleOfTheListAfterTheObservationEndAreNotWrittenAndAreNotCountedAsLost()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "play.fileio.bin");
        var origin = new PlayOrigin(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero), 0);
        long f = System.Diagnostics.Stopwatch.Frequency;
        FileEventRecord[] records =
        [
            new(f, 0, 1, 1, 0, 0, 0, 0, FileEventKind.Open, ReadProcessAttribution.GameTree),
            new(5 * f, 0, 0, 1, 10, 0, 0, 0, FileEventKind.Read, ReadProcessAttribution.GameTree), // 종료 (3 초) 뒤: 목록 중간에 섞임
            new(2 * f, 3 * f + 1, 0, 1, 10, 0, 0, 10, FileEventKind.Read, ReadProcessAttribution.GameTree), // 종료 뒤에 완료
            new(2 * f, 0, 1, 1, 0, 0, 0, 0, FileEventKind.Close, ReadProcessAttribution.GameTree),
        ];

        FileEventLogStore.Write(path, new FileEventLogData(Guid.NewGuid().ToString("N"), origin, origin.StartedAtUtc, origin.StartedAtUtc.AddSeconds(3), records, ["a"], 0, null, 0, ObservationEndTick: 3 * f, CompletionUnknownReads: 4), CancellationToken.None);
        FileEventLog log = FileEventLogStore.Read(path);

        Assert.Equal([1_000_000L, 2_000_000, 2_000_000], log.Records.Select(r => r.Us));
        Assert.Equal(FileEventLogStore.NoCompletion, log.Records[1].EndUs);
        Assert.Equal((0UL, 4u), (log.DroppedRecords, log.CompletionUnknownReads));
    }

    [Fact]
    public void OtherProcessesAreNotRecordedAndTheirClosesAreIgnored()
    {
        (FileEventCollector c, _) = Create();
        c.OnCreate(100, OtherPid, 0xF2, @"\Device\HarddiskVolume3\other.txt", 0, 1, 1);
        c.OnRead(110, OtherPid, 0xC, 0xF2, 6, 0, 10, 0);
        c.OnOperationEnd(120, 0xC, 0, 10);
        c.OnClose(130, 0xF2);

        using SpooledRecords<FileEventRecord> records = c.Complete(out _);

        Assert.Empty(records);
        Assert.Empty(c.Names);
    }

    [Fact]
    public void EventsAfterTheObservationEndAreDropped()
    {
        (FileEventCollector c, _) = Create();
        c.StopObservationAt(150);
        c.OnCreate(100, GamePid, 0xF1, Game, 0, 1, 1);
        c.OnCreate(200, GamePid, 0xF3, Game, 0, 1, 1);
        c.OnRead(210, GamePid, 0xA, 0xF3, 0, 0, 1, 0);

        using SpooledRecords<FileEventRecord> records = c.Complete(out _);

        Assert.Equal([100L], records.Select(r => r.Qpc));
    }

    [Fact]
    public void TheFileEventLogRoundTripKeepsNamesTimesAndTheNoCompletionMark()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "play.fileio.bin");
        string session = Guid.NewGuid().ToString("N");
        long tick0 = 5_000_000_000;
        var origin = new PlayOrigin(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero), tick0);
        long Ticks(long us) => tick0 + (long)((Int128)us * System.Diagnostics.Stopwatch.Frequency / 1_000_000);
        FileEventRecord[] records =
        [
            new(Ticks(1_000), 0, 0xF1, 1, 0, 0x28, 1, 1, FileEventKind.Open, ReadProcessAttribution.GameTree),
            new(Ticks(2_000), Ticks(2_450), 4096, 1, 8192, 0x60900, 0, 8192, FileEventKind.Read, ReadProcessAttribution.GameTree),
            new(Ticks(3_000), 0, 8192, 1, 4096, 0, 0, 0, FileEventKind.Read, ReadProcessAttribution.GameTree),
            new(Ticks(4_000), 0, 0xF1, 1, 0, 0, 0, 0, FileEventKind.Close, ReadProcessAttribution.GameTree),
        ];

        FileEventLogStore.Write(path, new FileEventLogData(session, origin, origin.StartedAtUtc.AddSeconds(1), origin.StartedAtUtc.AddSeconds(9), records, [@"D:\Games\a.bin"], 3, Ticks(8_000_000), 2),
            CancellationToken.None);
        FileEventLog log = FileEventLogStore.Read(path);

        Assert.Equal((session, 3UL, 8_000_000L, 2L, 1UL), (log.SessionId, log.DroppedRecords, log.LimitReachedUs, log.EventsLost, log.ReadsWithoutCompletion));
        Assert.Equal([@"D:\Games\a.bin"], log.Names);
        Assert.Equal([1_000L, 2_000, 3_000, 4_000], log.Records.Select(r => r.Us));
        Assert.Equal((2_450L, FileEventLogStore.NoCompletion), (log.Records[1].EndUs, log.Records[2].EndUs));
        Assert.Equal((4096L, 8192u, 0x60900u, 8192u), (log.Records[1].Offset, log.Records[1].Size, log.Records[1].Flags, log.Records[1].ExtraInfo));
        Assert.Equal((0x28u, 1u, 1u, 0xF1L), (log.Records[0].Flags, log.Records[0].Status, log.Records[0].ExtraInfo, log.Records[0].Offset));
    }
}
