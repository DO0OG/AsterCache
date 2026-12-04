using AsterCache.Core.Trace;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class LoadPhaseReaderMatchTests : IDisposable
{
    private static readonly DateTimeOffset Observed = new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly string _plans;
    private readonly string _series;

    public LoadPhaseReaderMatchTests()
    {
        _plans = _dir.Combine("plans");
        _series = _dir.Combine("play_series");
        Directory.CreateDirectory(_plans);
        Directory.CreateDirectory(_series);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void FirstLongLoadingEndUsesTheNextStateRowAndIgnoresShortOrOpenSegments()
    {
        Assert.Equal(60d, LoadPhaseReader.FirstLongLoadingEnd([0, 59, 60, 70, 130, 131], [true, true, false, true, true, false]));
        Assert.Equal(131d, LoadPhaseReader.FirstLongLoadingEnd([0, 58, 59, 70, 130, 131], [true, true, false, true, true, false]));
        Assert.Null(LoadPhaseReader.FirstLongLoadingEnd([0, 30, 59], [true, true, true]));
        Assert.Null(LoadPhaseReader.FirstLongLoadingEnd([0, 59], [true, true]));
        Assert.Null(LoadPhaseReader.FirstLongLoadingEnd([0, 58, 59], [true, true, false]));
    }

    [Fact]
    public void MatchWindowUsesOnlyCoveredCacheableReadsBetweenLoadingEndAndTheExclusive300SecondEnd()
    {
        string[] names = ["cache.bin", "uncached.bin", "mixed.bin", "changed.bin", "written.bin"];
        WritePlay(names, [new IoSummaryWindow(0, 360_000_000)], [
            new("cache.bin", 0, 1, TMs: 59_000),
            new("cache.bin", Block, 1, TMs: 60_000),
            new("cache.bin", 2 * Block, 1, TMs: 359_000),
            new("cache.bin", 3 * Block, 1, TMs: 360_000),
            new("uncached.bin", 0, 1, TMs: 100_000),
            new("mixed.bin", 0, 512, TMs: 100_000),
            new("mixed.bin", 1, 1, TMs: 101_000),
            new("changed.bin", 0, 1, TMs: 100_000),
            new("written.bin", 0, 1, TMs: 100_000),
        ], [
            Mode("cache.bin", cache: 4),
            Mode("uncached.bin", noCache: 1),
            Mode("mixed.bin", cache: 1, noCache: 1),
            Mode("changed.bin", cache: 1),
            Mode("written.bin", cache: 1),
        ], changed: ["changed.bin"], written: ["written.bin"]);

        var table = new LoadPhasePaths();
        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(_plans, _series, "Foo", 8, table, []);
        LoadPhasePlayRecord play = Assert.Single(plays);

        Assert.True(play.MatchWindowCovered);
        Assert.Null(play.MatchSkipReason);
        Assert.Equal(
            [("cache.bin", 1L), ("cache.bin", 2L), ("mixed.bin", 0L)],
            play.MatchNeed.Keys.Select(key => (Path.GetFileName(table.Paths[(int)(key >> 32)]), key & 0xFFFFFFFFL)).OrderBy(row => row.Item1).ThenBy(row => row.Item2));
    }

    [Fact]
    public void MatchWindowIsEmptyWhenRawTraceDoesNotCoverAll300Seconds()
    {
        WritePlay(["cache.bin"], [new IoSummaryWindow(0, 359_999_999)], [new("cache.bin", 0, 1, TMs: 100_000)], [Mode("cache.bin", cache: 1)]);

        LoadPhasePlayRecord play = Assert.Single(LoadPhaseReader.Read(_plans, _series, "Foo", 8, new LoadPhasePaths(), []));

        Assert.False(play.MatchWindowCovered);
        Assert.Empty(play.MatchNeed);
        Assert.Equal("the logical trace does not cover the 300-second match window", play.MatchSkipReason);
    }

    [Fact]
    public void TwoTracesThatShareOnePlaySeriesCsvGetTheSamePlayIdAndKeepTheirTraceTimeFileMarks()
    {
        string[] names = ["cache.bin"];
        IoSummaryWindow[] windows = [new IoSummaryWindow(0, 400_000_000)];
        TraceEvent[] reads = [new("cache.bin", 0, 1, TMs: 100_000)];
        IoSummaryReadMode[] modes = [Mode("cache.bin", cache: 1)];
        WritePlay(names, windows, reads, modes, marks: new Dictionary<string, (ulong, long)> { ["cache.bin"] = (7UL, 4096) });
        WritePlay(names, windows, reads, modes, run: 2, offsetSeconds: 20, writeSeries: false); // 같은 csv 에 이어진 두 번째 추적: 세션 식별자는 다름

        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(_plans, _series, "Foo", 8, new LoadPhasePaths(), []);

        Assert.Equal(2, plays.Count);
        Assert.NotEqual(plays[0].SessionId, plays[1].SessionId);
        Assert.All(plays, play => Assert.True(play.MatchWindowCovered));
        Assert.Single(plays.Select(play => play.MatchPlayId).Distinct(StringComparer.OrdinalIgnoreCase));
        Assert.EndsWith(".csv", plays[0].MatchPlayId, StringComparison.OrdinalIgnoreCase);
        IoSummaryFile traced = plays.Single(play => play.Run == 1).TraceFiles[Path.Combine(_dir.Path, "cache.bin")];
        Assert.Equal((7UL, 4096L), (traced.FileReference, traced.Size));
        Assert.Empty(plays.Single(play => play.Run == 2).TraceFiles); // 표지가 없는 옛 집계
    }

    private void WritePlay(string[] names, IReadOnlyList<IoSummaryWindow> windows, IReadOnlyList<TraceEvent> reads,
        IReadOnlyList<IoSummaryReadMode> modes, string[]? changed = null, string[]? written = null,
        int run = 1, int offsetSeconds = 0, bool writeSeries = true, IReadOnlyDictionary<string, (ulong Reference, long Size)>? marks = null)
    {
        DateTimeOffset observed = Observed.AddSeconds(offsetSeconds);
        string logical = Path.Combine(_plans, $"Foo.trace.run{run}.json");
        File.WriteAllText(logical, "[" + string.Join(",", reads.Select(read =>
            $"{{\"path\":\"{Escape(Path.Combine(_dir.Path, read.Path))}\",\"offset\":{read.Offset},\"length\":{read.Length},\"t_ms\":{read.TMs}}}")) + "]");

        DateTime local = Observed.ToLocalTime().DateTime;
        string csv = Path.Combine(_series, $"Foo_{local:yyyyMMdd-HHmmss}.csv");
        if (writeSeries)
        {
            File.WriteAllLines(csv, ["t_s,load_phase", .. Enumerable.Range(0, 361).Select(t => $"{t},{(t < 60 ? "loading" : "not_loading")}")]);
        }

        IoClassTotals totals = default;
        var quality = new IoSummaryQuality(totals, 0, totals, default, default, default, default, 0, 0, 0);
        IoSummary summary = new(observed, observed.AddSeconds(400), windows, quality,
            [.. names.Select(name => marks is not null && marks.TryGetValue(name, out (ulong Reference, long Size) mark)
                ? new IoSummaryFile(Path.Combine(_dir.Path, name), false, mark.Reference, mark.Size)
                : new IoSummaryFile(Path.Combine(_dir.Path, name), changed is not null && changed.Contains(name, StringComparer.OrdinalIgnoreCase)))], [],
            Guid.NewGuid().ToString("N"), null, 0, observed, modes,
            [0], written is null ? null : [.. written.Select(name => new IoSummaryWriteFile(Path.Combine(_dir.Path, name), 1, 1, 0, 0, 100_000, 100_000, [], false))]);
        IoSummaryStore.WriteForRun(logical, summary);
    }

    private IoSummaryReadMode Mode(string name, long cache = 0, long noCache = 0) =>
        new(Path.Combine(_dir.Path, name), cache, cache, noCache, noCache, 0, 0);

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    private const long Block = LoadBoundaries.Block;
}
