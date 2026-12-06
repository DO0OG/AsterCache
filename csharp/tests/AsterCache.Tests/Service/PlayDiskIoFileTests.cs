using AsterCache.Core.Trace;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class PlayDiskIoFileTests : IDisposable
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 2, 3, 4, 5, 250, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_diskio_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static DiskIoSecond Row(long t, string? top = null) =>
        new(t, 1, 2, 3, 4, 5, top, top is null ? 0 : 4, 2, 3000, 2500, 1, 700, 700, 1);

    [Fact]
    public void ARowHasTheTwentyColumnsEmptyMeansNoEventsAndTheNameIsMadeSafe()
    {
        string[] lines = PlayDiskIoFile.Format(new DiskIoSeriesSnapshot(Origin, true, false, 0, [Row(0, "a,\"b.exe"), new DiskIoSecond(1, 0, 0, 0, 0, 0, null, 0, 0, 0, 0, 0, 0, 0, 0, 400)])).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(PlayDiskIoFile.Header, lines[0]);
        Assert.All(lines, l => Assert.Equal(20, l.Split(',').Length));
        long ms = Origin.ToUnixTimeMilliseconds();
        Assert.Equal($"0,{ms},ok,1000,1,2,3,4,5,a__b.exe,4,2,1.50,2.50,1,0.70,0.70,1,,0", lines[1]);
        Assert.Equal($"1,{ms + 1000},ok,400,0,0,0,0,0,,,0,,,0,,,0,,0", lines[2]);
    }

    [Fact]
    public void LostEventsUnmappedDisksAndTheRowCapAreMarkedDistinctFromZero()
    {
        string lost = PlayDiskIoFile.Format(new DiskIoSeriesSnapshot(Origin, true, false, 4, [Row(0)]));
        Assert.Contains(",lost,", lost);

        string[] unmapped = PlayDiskIoFile.Format(new DiskIoSeriesSnapshot(Origin, false, false, 0, [])).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, unmapped.Length);
        Assert.StartsWith("0," + Origin.ToUnixTimeMilliseconds() + ",no_disk,,", unmapped[1]);
        Assert.Equal(20, unmapped[1].Split(',').Length);

        string[] capped = PlayDiskIoFile.Format(new DiskIoSeriesSnapshot(Origin, true, true, 0, [Row(0), Row(1)])).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith($"2,{Origin.ToUnixTimeMilliseconds() + 2000},cap,,", capped[^1]);
    }

    [Fact]
    public void AFailedReplacementLeavesNoTempFileAndKeepsTheOlderFiles()
    {
        Directory.CreateDirectory(_dir);
        var startedAt = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(_dir, "foo_20250101-000001.diskio.csv"), "old");
        Directory.CreateDirectory(Path.Combine(_dir, PlayDiskIoFile.FileName("foo", startedAt))); // 같은 이름이 폴더라 교체가 실패함

        Assert.ThrowsAny<Exception>(() => PlayDiskIoFile.SaveForStem(_dir, "foo", PlaySeriesFile.StemFor("foo", startedAt), new DiskIoSeriesSnapshot(Origin, true, false, 0, [Row(0)]), new ListLog()));

        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp"));
        Assert.True(File.Exists(Path.Combine(_dir, "foo_20250101-000001.diskio.csv")));
    }

    [Fact]
    public void SaveWritesOneFileAndKeepsOnlyTheNewestPerGame()
    {
        var log = new ListLog();
        Directory.CreateDirectory(_dir);
        for (int i = 1; i <= PlaySeriesFile.KeepPerGame + 2; i++)
        {
            File.WriteAllText(Path.Combine(_dir, $"foo_20260101-0000{i:00}.diskio.csv"), "x");
        }

        File.WriteAllText(Path.Combine(_dir, "foo_20260101-000001.csv"), "x"); // 초 단위 기록은 건드리지 않음
        File.WriteAllText(Path.Combine(_dir, "foobar_20260101-000001.diskio.csv"), "x"); // 다른 게임 키
        var startedAt = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

        PlayDiskIoFile.SaveForStem(_dir, "foo", PlaySeriesFile.StemFor("foo", startedAt), new DiskIoSeriesSnapshot(Origin, true, false, 0, [Row(0)]), log);

        string[] mine = [.. Directory.EnumerateFiles(_dir, "foo_*.diskio.csv").Select(Path.GetFileName).OfType<string>().Order()];
        Assert.Equal(PlaySeriesFile.KeepPerGame, mine.Length);
        Assert.Contains(PlayDiskIoFile.FileName("foo", startedAt), mine);
        Assert.DoesNotContain("foo_20260101-000001.diskio.csv", mine);
        Assert.True(File.Exists(Path.Combine(_dir, "foo_20260101-000001.csv")));
        Assert.True(File.Exists(Path.Combine(_dir, "foobar_20260101-000001.diskio.csv")));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp"));
    }
}
