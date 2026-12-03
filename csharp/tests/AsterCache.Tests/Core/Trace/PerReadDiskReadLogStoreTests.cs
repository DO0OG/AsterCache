using AsterCache.Core.Trace;
using AsterCache.Tracer;
using Xunit;

namespace AsterCache.Tests.Core.Trace;

public sealed class PerReadDiskReadLogStoreTests
{
    private static readonly DateTimeOffset PlayStart = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WriteAndReadRoundTripPreservesTheHeaderPathAndRecordFields()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        string session = Guid.NewGuid().ToString("N");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart.AddSeconds(1), PlayStart.AddSeconds(3),
            [new PerReadDiskRead(250_000, 100, 3, 4, 500, 0x03, ReadProcessAttribution.GameTree)], 2);
        var layout = new IoReadLayout([new IoSummaryFile(@"D:\Games\a.bin")], [new IoReadLayoutRange(3, 100, 12, 4, 0)]);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, session, PlayStart, [@"D:\Games"], layout);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Equal(session, log.SessionId);
        Assert.Equal(PlayStart, log.PlayStartedAtUtc);
        Assert.Equal((1_000_000L, 3_000_000L, 2UL, 0UL),
            (log.ObservationStartedUs, log.ObservationEndedUs, log.MissingReads, log.TruncatedRecords));
        Assert.Equal([@"D:\Games\a.bin"], log.Files);
        PerReadDiskReadRow row = Assert.Single(log.Records);
        Assert.Equal((1_250_000L, 12L, 1u, 3u, 1u, 4u, 500u),
            (row.CompletionUs, row.Offset, row.RequestNumber, row.DiskNumber, row.FileNumber, row.Length, row.LatencyUs));
        Assert.Equal(ReadProcessAttribution.GameTree, PerReadDiskReadLogStore.ProcessOf(row.Flags));
        Assert.Equal(0x03u, PerReadDiskReadLogStore.IrpFlagsOf(row.Flags));
    }

    [Fact]
    public void RequestsAcrossFileExtentsAreSplitWithTheSameRequestNumberAndPreservedTotals()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run2.json");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1),
            [new PerReadDiskRead(0, 102, 3, 6, 101, 0, ReadProcessAttribution.Unknown)], 0);
        var layout = new IoReadLayout(
            [new IoSummaryFile(@"D:\Games\a.bin"), new IoSummaryFile(@"D:\Games\b.bin")],
            [new IoReadLayoutRange(3, 100, 10, 4, 0), new IoReadLayoutRange(3, 104, 20, 2, 1)]);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), PlayStart, [@"D:\Games"], layout);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Equal([1u, 1, 1], log.Records.Select(r => r.RequestNumber));
        Assert.Equal([1u, 2, 0], log.Records.Select(r => r.FileNumber));
        Assert.Equal([12L, 20, 106], log.Records.Select(r => r.Offset));
        Assert.Equal(6L, log.Records.Sum(r => (long)r.Length));
        Assert.Equal(101L, log.Records.Sum(r => (long)r.LatencyUs));
    }

    [Fact]
    public void PathsOutsideAllowedRootsAreNotExposedAsFiles()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1),
            [new PerReadDiskRead(0, 200, 3, 8, 10, 0, ReadProcessAttribution.Unknown)], 0);
        var layout = new IoReadLayout(
            [new IoSummaryFile(@"D:\Games\allowed.bin"), new IoSummaryFile(@"D:\Other\private.bin")],
            [new IoReadLayoutRange(3, 100, 0, 16, 0), new IoReadLayoutRange(3, 200, 4096, 16, 1)]);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), PlayStart, [@"D:\Games"], layout);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Equal([@"D:\Games\allowed.bin"], log.Files);
        Assert.Equal((200L, 0u), (Assert.Single(log.Records).Offset, log.Records[0].FileNumber));
    }

    [Fact]
    public void UnlinkedRequestsUseTheDiskOffsetAndFileNumberZero()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1),
            [new PerReadDiskRead(0, 12345, 7, 4096, 20, 0, ReadProcessAttribution.Other)], 0);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), PlayStart, [@"D:\Games"], null);
        PerReadDiskReadRow row = Assert.Single(PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath)).Records);

        Assert.Equal((12345L, 0u, 4096u), (row.Offset, row.FileNumber, row.Length));
        Assert.Equal(ReadProcessAttribution.Other, PerReadDiskReadLogStore.ProcessOf(row.Flags));
    }

    [Fact]
    public void OutputLimitTruncatesRowsAndKeepsMissingAndTruncatedCountsInTheHeader()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        PerReadDiskRead[] reads =
        [
            new(0, 0, 1, 1, 1, 0, ReadProcessAttribution.Unknown),
            new(1, 1, 1, 1, 1, 0, ReadProcessAttribution.Unknown),
            new(2, 2, 1, 1, 1, 0, ReadProcessAttribution.Unknown),
        ];
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1), reads, 7);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), PlayStart, [], null,
            PerReadDiskReadLogStore.HeaderSize + PerReadDiskReadLogStore.RecordSize);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Single(log.Records);
        Assert.Equal((7UL, 2UL), (log.MissingReads, log.TruncatedRecords));
        Assert.Equal(PerReadDiskReadLogStore.HeaderSize + PerReadDiskReadLogStore.RecordSize,
            new FileInfo(PerReadDiskReadLogStore.RunPath(runPath)).Length);
    }

    [Fact]
    public void OnlyTheEightHighestRunNumbersAreRetained()
    {
        using var dir = new TestDirectory();
        string raw = Path.Combine(dir.Path, "foo.trace.json");
        for (int run = 1; run <= 10; run++)
        {
            string sidecar = PerReadDiskReadLogStore.RunPath(TraceWriter.RunPath(raw, run));
            File.WriteAllBytes(sidecar, []);
        }

        PerReadDiskReadLogStore.KeepRecentForGame(raw);

        Assert.All(Enumerable.Range(1, 2), run => Assert.False(File.Exists(PerReadDiskReadLogStore.RunPath(TraceWriter.RunPath(raw, run)))));
        Assert.All(Enumerable.Range(3, 8), run => Assert.True(File.Exists(PerReadDiskReadLogStore.RunPath(TraceWriter.RunPath(raw, run)))));
    }

    private sealed class TestDirectory : IDisposable
    {
        public TestDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AsterCache.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
