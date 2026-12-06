using System.Buffers.Binary;
using AsterCache.Core.Trace;
using AsterCache.Tracer;
using Xunit;

namespace AsterCache.Tests.Core.Trace;

public sealed class PerReadDiskReadLogStoreTests
{
    private static readonly DateTimeOffset PlayStart = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
    private const long Tick0 = 5_000_000_000; // 플레이 세션 시작 틱 (임의)
    private static readonly PlayOrigin Origin = new(PlayStart, Tick0);

    // 원점에서 us 마이크로초 뒤의 QPC 틱.
    private static long Ticks(long us) => Tick0 + (long)((Int128)us * System.Diagnostics.Stopwatch.Frequency / 1_000_000);

    [Fact]
    public void WriteAndReadRoundTripPreservesTheHeaderPathAndRecordFields()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        string session = Guid.NewGuid().ToString("N");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart.AddSeconds(1), PlayStart.AddSeconds(3),
            [new PerReadDiskRead(Ticks(1_250_000), 100, 3, 4, 500, 0x03, ReadProcessAttribution.GameTree)], 2);
        var layout = new IoReadLayout([new IoSummaryFile(@"D:\Games\a.bin")], [new IoReadLayoutRange(3, 100, 12, 4, 0)]);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, session, Origin, [@"D:\Games"], layout);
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

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [@"D:\Games"], layout);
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

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [@"D:\Games"], layout);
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

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [@"D:\Games"], null);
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

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [], null, null,
            PerReadDiskReadLogStore.HeaderSize + PerReadDiskReadLogStore.RecordSize);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Single(log.Records);
        Assert.Equal((7UL, 2UL), (log.MissingReads, log.TruncatedRecords));
        Assert.Equal(PerReadDiskReadLogStore.HeaderSize + PerReadDiskReadLogStore.RecordSize,
            new FileInfo(PerReadDiskReadLogStore.RunPath(runPath)).Length);
    }

    [Fact]
    public void ACompletionBeforeThePlayStartKeepsItsNegativeTime()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1),
            [new PerReadDiskRead(Ticks(-250_000), 0, 3, 4096, 10, 0, ReadProcessAttribution.GameTree)], 0);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [], null);

        Assert.Equal(-250_000L, Assert.Single(PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath)).Records).CompletionUs);
    }

    [Fact]
    public void ARequestThatDoesNotFitWithAllItsRowsIsOmittedWholeAndCountedInTheHeader()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        PerReadDiskRead[] reads =
        [
            new(Ticks(1), 500, 3, 4, 4, 0, ReadProcessAttribution.Unknown),
            new(Ticks(2), 100, 3, 8, 8, 0, ReadProcessAttribution.Unknown), // 두 구간에 걸쳐 두 행이 됨
        ];
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1), reads, 0);
        var layout = new IoReadLayout([new IoSummaryFile(@"D:\Games\a.bin")],
            [new IoReadLayoutRange(3, 100, 0, 4, 0), new IoReadLayoutRange(3, 104, 4, 4, 0)]);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [], layout, null,
            PerReadDiskReadLogStore.HeaderSize + (2 * PerReadDiskReadLogStore.RecordSize));
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Equal(1u, Assert.Single(log.Records).RequestNumber); // 둘째 요청의 한 행만 남지 않음
        Assert.Equal(2UL, log.TruncatedRecords);
    }

    [Fact]
    public void AStageThatReachedTheDiskLimitKeepsWhenItStoppedAndHowManyReadsWereDropped()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Path, "limit.reads.bin");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(9),
            [new PerReadDiskRead(Ticks(1_000_000), 100, 3, 4, 10, 0x02, ReadProcessAttribution.GameTree)], 1234, null, Ticks(8_500_000));
        var layout = new IoReadLayout([new IoSummaryFile(@"D:\Games\a.bin")], [new IoReadLayoutRange(3, 100, 0, 16, 0)]);

        Assert.True(PerReadDiskReadLogStore.StageForPlay(path, snapshot, Guid.NewGuid().ToString("N"), Origin, [@"D:\Games"], layout, 0, null, CancellationToken.None));
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(path);

        Assert.Equal(1234UL, log.MissingReads);
        Assert.Equal(8_500_000L, Assert.IsType<PerReadLearningMeta>(log.Learning).LimitReachedUs);
        Assert.Equal(-1L, Assert.IsType<PerReadLearningMeta>(PerReadDiskReadLogStore.Read(StageLearningFile(dir.Path, "none.reads.bin")).Learning).LimitReachedUs); // 상한에 닿지 않은 기록은 -1
    }

    [Fact]
    public void ReadsCompletedAfterTheObservationEndAreNotWrittenEvenWhenTheyAreMixedIntoTheMiddleOfTheList()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        PerReadDiskRead Read(long us) => new(Ticks(us), 100, 3, 4096, 10, 0, ReadProcessAttribution.GameTree);
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(5), [Read(1_000_000), Read(4_000_000), Read(2_000_000)], 0, null, null, Ticks(3_000_000));

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [], null);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Equal([1_000_000L, 2_000_000], log.Records.Select(r => r.CompletionUs));
        Assert.Equal(0UL, log.TruncatedRecords);
    }

    [Fact]
    public void ReadingMoreRowsThanTheCallerCanHoldInMemoryIsRejected()
    {
        using var dir = new TestDirectory();
        string path = StageLearningFile(dir.Path, "two.reads.bin");

        Assert.Equal(2, PerReadDiskReadLogStore.Read(path, 2).Records.Count);
        _ = Assert.Throws<InvalidDataException>(() => PerReadDiskReadLogStore.Read(path, 1));
    }

    [Fact]
    public void AFalseFinalCheckPublishesNothingAndRemovesTheTemporaryFile()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1),
            [new PerReadDiskRead(Ticks(1), 0, 3, 4096, 10, 0, ReadProcessAttribution.Unknown)], 0);

        bool published = PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [], null, () => false);

        Assert.False(published);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    private static string StageLearningFile(string directory, string name, long eventsLost = 5, bool changedDuringSession = false)
    {
        string path = Path.Combine(directory, name);
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(3),
        [
            new PerReadDiskRead(Ticks(1_000_000), 100, 3, 4, 10, 0x02, ReadProcessAttribution.GameTree),
            new PerReadDiskRead(Ticks(2_000_000), 108, 3, 4, 10, 0x02, ReadProcessAttribution.GameTree),
        ], 0);
        var layout = new IoReadLayout(
            [new IoSummaryFile(@"D:\Games\a.bin", changedDuringSession, 0xABCDUL, 70_000, 123_456, 654_321), new IoSummaryFile(@"D:\Games\b.bin")],
            [new IoReadLayoutRange(3, 100, 0, 16, 0)]);

        Assert.True(PerReadDiskReadLogStore.StageForPlay(path, snapshot, Guid.NewGuid().ToString("N"), Origin, [@"D:\Games"], layout, eventsLost,
            (_, offset, _, _) => offset == 8, CancellationToken.None)); // 둘째 읽기만 서비스 자신의 읽기와 겹침
        return path;
    }

    [Fact]
    public void ALearningStageWritesVersionThreeWithChangeTimeAndTheServiceReadMark()
    {
        using var dir = new TestDirectory();
        string path = StageLearningFile(dir.Path, "play.reads.bin");

        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(path);

        PerReadLearningMeta learning = Assert.IsType<PerReadLearningMeta>(log.Learning);
        Assert.Equal(5, learning.EventsLost);
        Assert.Equal([new PerReadFileGeneration(0xABCDUL, 70_000, 123_456, 654_321), new PerReadFileGeneration(0, -1, -1)], learning.Files); // 파일 표와 같은 순서, 모르는 세대는 0·-1·-1·-1
        Assert.Equal([@"D:\Games\a.bin", @"D:\Games\b.bin"], log.Files);
        Assert.Equal([0u, PerReadDiskReadLogStore.ServiceReadFlag], log.Records.Select(row => row.Flags & PerReadDiskReadLogStore.ServiceReadFlag));
        Assert.All(log.Records, row => Assert.Equal(0x02u, PerReadDiskReadLogStore.IrpFlagsOf(row.Flags)));
        Assert.All(log.Records, row => Assert.Equal(ReadProcessAttribution.GameTree, PerReadDiskReadLogStore.ProcessOf(row.Flags)));
    }

    [Fact]
    public void AFileChangedDuringLayoutObservationHasAnUnknownLearningGeneration()
    {
        using var dir = new TestDirectory();
        string path = StageLearningFile(dir.Path, "changed.reads.bin", changedDuringSession: true);

        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(path);

        PerReadLearningMeta learning = Assert.IsType<PerReadLearningMeta>(log.Learning);
        Assert.Equal(new PerReadFileGeneration(0, -1, -1), learning.Files[0]);
        Assert.Equal(new PerReadFileGeneration(0, -1, -1), learning.Files[1]);
    }

    [Fact]
    public void AVersion1FileHasNoLearningMetadataAndStaysReadableForDiagnostics()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1), [new PerReadDiskRead(Ticks(1), 0, 3, 4096, 10, 0, ReadProcessAttribution.Unknown)], 0);

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [], null);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Null(log.Learning);
        Assert.Single(log.Records);
    }

    [Fact]
    public void AVersionTwoFileKeepsLearningMetadataWithoutChangeTimes()
    {
        using var dir = new TestDirectory();
        string path = StageLearningFile(dir.Path, "version-two.reads.bin");
        byte[] current = File.ReadAllBytes(path);
        const int fileCount = 2;
        int trailerStart = current.Length - 28 - (fileCount * 32); // 현재 버전의 학습 메타데이터 머리는 20 바이트 + 상한 도달 시각 8 바이트
        using var legacy = new MemoryStream();
        legacy.Write(current, 0, trailerStart);
        legacy.Write(current, trailerStart, 20);
        for (int index = 0; index < fileCount; index++)
        {
            legacy.Write(current, trailerStart + 28 + (index * 32), 24);
        }

        byte[] versionTwo = legacy.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(versionTwo.AsSpan(8, sizeof(uint)), PerReadDiskReadLogStore.PreviousLearningVersion);
        File.WriteAllBytes(path, versionTwo);

        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(path);

        Assert.Equal([new PerReadFileGeneration(0xABCDUL, 70_000, 123_456), new PerReadFileGeneration(0, -1, -1)],
            Assert.IsType<PerReadLearningMeta>(log.Learning).Files);
    }

    [Fact]
    public void TheLearningTrailerIsKeptInsideTheSizeLimitAndRowsAreTruncatedInstead()
    {
        using var dir = new TestDirectory();
        string runPath = Path.Combine(dir.Path, "foo.trace.run1.json");
        PerReadDiskRead[] reads = [.. Enumerable.Range(1, 3).Select(i => new PerReadDiskRead(Ticks(i), 100, 3, 4, 10, 0x02, ReadProcessAttribution.GameTree))];
        var snapshot = new PerReadDiskReadSnapshot(PlayStart, PlayStart.AddSeconds(1), reads, 0);
        var layout = new IoReadLayout([new IoSummaryFile(@"D:\Games\a.bin", false, 7, 1000, 99)], [new IoReadLayoutRange(3, 100, 0, 16, 0)]);
        // 머리 96 + 파일 표 18 + 행 하나 40 + 학습용 메타데이터 60 (고정 28 + 파일 32)
        int limit = 96 + 18 + 40 + 60;

        PerReadDiskReadLogStore.WriteForRun(runPath, snapshot, Guid.NewGuid().ToString("N"), Origin, [@"D:\Games"], layout, null, limit, 0);
        PerReadDiskReadLog log = PerReadDiskReadLogStore.Read(PerReadDiskReadLogStore.RunPath(runPath));

        Assert.Equal(limit, new FileInfo(PerReadDiskReadLogStore.RunPath(runPath)).Length);
        Assert.Single(log.Records);
        Assert.Equal(2UL, log.TruncatedRecords);
        Assert.Equal(new PerReadFileGeneration(7, 1000, 99), Assert.Single(Assert.IsType<PerReadLearningMeta>(log.Learning).Files));
    }

    [Fact]
    public void ACutOrAlteredLearningTrailerIsRejectedAsDamaged()
    {
        using var dir = new TestDirectory();
        string path = StageLearningFile(dir.Path, "play.reads.bin");
        byte[] bytes = File.ReadAllBytes(path);

        File.WriteAllBytes(path, bytes[..^1]);
        Assert.Throws<InvalidDataException>(() => PerReadDiskReadLogStore.Read(path));

        byte[] altered = [.. bytes];
        altered[^(28 + (2 * 24))] ^= 0xFF; // 학습 메타데이터의 파일 수 첫 바이트
        File.WriteAllBytes(path, altered);
        Assert.Throws<InvalidDataException>(() => PerReadDiskReadLogStore.Read(path));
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

    [Fact]
    public void OnlyTheEightNewestPerPlayDiagnosticFilesAreRetained()
    {
        using var dir = new TestDirectory();
        for (int play = 0; play < 10; play++)
        {
            string stamp = $"20261201-0000{play:00}";
            File.WriteAllBytes(Path.Combine(dir.Path, $"foo_{stamp}.reads.bin"), []);
        }

        File.WriteAllBytes(Path.Combine(dir.Path, "bar_20261201-000010.reads.bin"), []);
        File.WriteAllBytes(Path.Combine(dir.Path, "foo_not-a-stamp.reads.bin"), []);
        PerReadDiskReadLogStore.KeepRecentPlayFiles(dir.Path, "foo");

        Assert.All(Enumerable.Range(0, 2), play => Assert.False(File.Exists(Path.Combine(dir.Path, $"foo_20261201-0000{play:00}.reads.bin"))));
        Assert.All(Enumerable.Range(2, 8), play => Assert.True(File.Exists(Path.Combine(dir.Path, $"foo_20261201-0000{play:00}.reads.bin"))));
        Assert.True(File.Exists(Path.Combine(dir.Path, "bar_20261201-000010.reads.bin")));
        Assert.True(File.Exists(Path.Combine(dir.Path, "foo_not-a-stamp.reads.bin")));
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
