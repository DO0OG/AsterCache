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

    // 매핑해서 읽는 파일: 기록에는 페이징 읽기만 (캐시 읽기 0)
    private IoSummaryReadMode PagingMode(string name) => new(Path.Combine(_dir.Path, name), 0, 0, 0, 0, 1, 1);

    [Fact]
    public void OnlyWrittenFilesWithoutUncachedReadsInTheFirstPhaseAreIdleCandidatesEvenWhenMappedAndTheirLatencyIsOfTheFirstPhaseOnly()
    {
        string[] names = ["data.bin", "xpak.bin", "uncached-xpak.bin", "mapped.bin", "mixed.bin", "cache1.bin", "late.bin"];
        WritePlay(names, [new IoSummaryWindow(0, 360_000_000)], [
            new("data.bin", 0, 1, TMs: 10_000), // 보통 파일: 읽기 목록의 입력
            new("xpak.bin", Block, 1, TMs: 20_000), // 쓰기가 관측된 파일: 후보
            new("xpak.bin", 2 * Block, 1, TMs: 21_000),
            new("uncached-xpak.bin", 0, 1, TMs: 22_000), // 쓰지만 캐시 없이 읽음
            new("mapped.bin", 0, 1, TMs: 23_000), // 쓰고 페이징 읽기로만 읽힘 (게임이 매핑해서 읽음): 후보
            new("mixed.bin", 0, 1, TMs: 24_000), // 캐시 없는 읽기가 섞임
            new("cache1.bin", 0, 1, TMs: 25_000), // 이름만 cache* 이고 쓰기는 관측되지 않음
            new("late.bin", 0, 1, TMs: 340_000), // 첫 구간 (창 180초) 밖
        ], [
            Mode("data.bin", cache: 1), Mode("xpak.bin", cache: 2), Mode("uncached-xpak.bin", noCache: 1), PagingMode("mapped.bin"), Mode("mixed.bin", cache: 1, noCache: 1), Mode("cache1.bin", cache: 1), Mode("late.bin", cache: 1),
        ], written: ["xpak.bin", "uncached-xpak.bin", "mapped.bin", "mixed.bin", "late.bin"], rows: [
            new IoSummaryRow(1, 1, 1, Block, 700, 700, 20_000_000, 0), new IoSummaryRow(1, 2, 1, Block, 300, 300, 21_000_000, 0),
            new IoSummaryRow(1, 2, 1, Block, 9_999, 9_999, 300_000_000, 0), // 같은 블록의 늦은 첫 읽기 줄은 합쳐 있지 않으므로 이 줄 하나만 시험: 구간 밖이라 더하지 않음
        ]);

        var table = new LoadPhasePaths();
        LoadPhasePlayRecord play = Assert.Single(LoadPhaseReader.Read(_plans, _series, "Foo", 8, table, [], collectIdle: true));
        LoadPhaseRecord phase = Assert.Single(play.Phases);

        Assert.Equal(["cache1.bin", "data.bin"], phase.Need.Keys.Select(key => Path.GetFileName(table.Paths[(int)(key >> 32)])).Order()); // 쓰는 파일은 Need 에 없음
        Assert.DoesNotContain(table.Paths, path => Path.GetFileName(path) is "xpak.bin" or "mapped.bin" or "mixed.bin" or "late.bin"); // 파일 번호표에도 오르지 않음
        Assert.Equal(["mapped.bin", "xpak.bin"], phase.IdleBlocks.Keys.Select(Path.GetFileName).Order());
        Assert.Equal(new Dictionary<long, long> { [1] = 700, [2] = 300 }, phase.IdleBlocks[Path.Combine(_dir.Path, "xpak.bin")]); // 블록 번호 → 첫 구간의 디스크 읽기 지연 합
    }

    [Fact]
    public void WithTheCollectionOffTheReaderKeepsNoIdleBlocksAndTheNeedIsTheSame()
    {
        WritePlay(["data.bin", "xpak.bin"], [new IoSummaryWindow(0, 360_000_000)], [new("data.bin", 0, 1, TMs: 10_000), new("xpak.bin", 0, 1, TMs: 20_000)],
            [Mode("data.bin", cache: 1), Mode("xpak.bin", cache: 1)], written: ["xpak.bin"]);

        var offTable = new LoadPhasePaths();
        LoadPhaseRecord off = Assert.Single(Assert.Single(LoadPhaseReader.Read(_plans, _series, "Foo", 8, offTable, [])).Phases);
        var onTable = new LoadPhasePaths();
        LoadPhaseRecord on = Assert.Single(Assert.Single(LoadPhaseReader.Read(_plans, _series, "Foo", 8, onTable, [], collectIdle: true)).Phases);

        Assert.Empty(off.IdleBlocks);
        Assert.Single(on.IdleBlocks);
        Assert.Equal(off.Need.Select(pair => (Path.GetFileName(offTable.Paths[(int)(pair.Key >> 32)]), pair.Key & 0xFFFFFFFFL, pair.Value)), on.Need.Select(pair => (Path.GetFileName(onTable.Paths[(int)(pair.Key >> 32)]), pair.Key & 0xFFFFFFFFL, pair.Value)));
        Assert.Equal(offTable.Paths.Select(Path.GetFileName), onTable.Paths.Select(Path.GetFileName));
    }

    [Fact]
    public void OnlyTheFirstOfSeveralPhasesCollectsIdleBlocks()
    {
        // 두 번 시작한 실행 파일: 첫 구간 (0초) 과 둘째 구간 (200초) 에서 같은 쓰는 파일을 읽음
        WritePlay(["data.bin", "xpak.bin"], [new IoSummaryWindow(0, 600_000_000)], [
            new("data.bin", 0, 1, TMs: 10_000), new("xpak.bin", 0, 1, TMs: 20_000), new("data.bin", Block, 1, TMs: 210_000), new("xpak.bin", Block, 1, TMs: 220_000),
        ], [Mode("data.bin", cache: 2), Mode("xpak.bin", cache: 2)], written: ["xpak.bin"], starts: [0, 200_000_000]);

        LoadPhasePlayRecord play = Assert.Single(LoadPhaseReader.Read(_plans, _series, "Foo", 8, new LoadPhasePaths(), [], collectIdle: true));

        Assert.True(play.Phases.Count >= 1);
        Assert.Equal([0L], Assert.Single(play.Phases.Single(phase => phase.Order == 1).IdleBlocks.Values).Keys);
        Assert.All(play.Phases.Where(phase => phase.Order != 1), phase => Assert.Empty(phase.IdleBlocks));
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

    [Fact]
    public void ASeriesWrittenUnderTheNewKeyRuleIsFoundForAGameWhoseNameHasUnderscores()
    {
        WritePlay(["cache.bin"], [new IoSummaryWindow(0, 360_000_000)], [new("cache.bin", 0, 1, TMs: 100_000)], [Mode("cache.bin", cache: 1)], game: "Call_of_Duty", writeSeries: false);
        string name = WriteSeries(PlaySeriesKeys.Key("Call_of_Duty"));

        Assert.Equal(name, ReadSeriesSource("Call_of_Duty"));
        Assert.StartsWith("Call__of__Duty_", name, StringComparison.Ordinal);
    }

    [Fact]
    public void ASeriesWrittenUnderTheOldKeyRuleIsStillFound()
    {
        WritePlay(["cache.bin"], [new IoSummaryWindow(0, 360_000_000)], [new("cache.bin", 0, 1, TMs: 100_000)], [Mode("cache.bin", cache: 1)], game: "Call_of_Duty", writeSeries: false);
        string name = WriteSeries(PlaySeriesKeys.LegacyKey("Call_of_Duty"));

        Assert.Equal(name, ReadSeriesSource("Call_of_Duty"));
    }

    [Fact]
    public void WhenTheSameStartIsInBothKeysOnlyTheNewKeyFileIsUsed()
    {
        WritePlay(["cache.bin"], [new IoSummaryWindow(0, 360_000_000)], [new("cache.bin", 0, 1, TMs: 100_000)], [Mode("cache.bin", cache: 1)], game: "Call_of_Duty", writeSeries: false);
        _ = WriteSeries(PlaySeriesKeys.LegacyKey("Call_of_Duty"));
        string current = WriteSeries(PlaySeriesKeys.Key("Call_of_Duty"));

        Assert.Equal(current, ReadSeriesSource("Call_of_Duty"));
    }

    [Fact]
    public void AGameWithASpaceAndAGameWithAnUnderscoreDoNotReadEachOthersSeries()
    {
        WritePlay(["cache.bin"], [new IoSummaryWindow(0, 360_000_000)], [new("cache.bin", 0, 1, TMs: 100_000)], [Mode("cache.bin", cache: 1)], game: "Duo_One", writeSeries: false);
        WritePlay(["cache.bin"], [new IoSummaryWindow(0, 360_000_000)], [new("cache.bin", 0, 1, TMs: 100_000)], [Mode("cache.bin", cache: 1)], game: "Duo One", writeSeries: false);
        string spaced = WriteSeries(PlaySeriesKeys.Key("Duo One")); // Duo_One_...: 이름에 밑줄이 든 게임의 옛 키와 같음

        string[] names = ["Duo One", "Duo_One"];
        Assert.Equal(spaced, ReadSeriesSource("Duo One", names));
        Assert.Equal("none", ReadSeriesSource("Duo_One", names));
    }

    private void WritePlay(string[] names, IReadOnlyList<IoSummaryWindow> windows, IReadOnlyList<TraceEvent> reads,
        IReadOnlyList<IoSummaryReadMode> modes, string[]? changed = null, string[]? written = null,
        int run = 1, int offsetSeconds = 0, bool writeSeries = true, IReadOnlyDictionary<string, (ulong Reference, long Size)>? marks = null, string game = "Foo", IReadOnlyList<IoSummaryRow>? rows = null, long[]? starts = null)
    {
        DateTimeOffset observed = Observed.AddSeconds(offsetSeconds);
        string logical = Path.Combine(_plans, $"{game}.trace.run{run}.json");
        File.WriteAllText(logical, "[" + string.Join(",", reads.Select(read =>
            $"{{\"path\":\"{Escape(Path.Combine(_dir.Path, read.Path))}\",\"offset\":{read.Offset},\"length\":{read.Length},\"t_ms\":{read.TMs}}}")) + "]");

        if (writeSeries)
        {
            _ = WriteSeries("Foo");
        }

        IoClassTotals totals = default;
        var quality = new IoSummaryQuality(totals, 0, totals, default, default, default, default, 0, 0, 0);
        IoSummary summary = new(observed, observed.AddSeconds(400), windows, quality,
            [.. names.Select(name => marks is not null && marks.TryGetValue(name, out (ulong Reference, long Size) mark)
                ? new IoSummaryFile(Path.Combine(_dir.Path, name), false, mark.Reference, mark.Size)
                : new IoSummaryFile(Path.Combine(_dir.Path, name), changed is not null && changed.Contains(name, StringComparer.OrdinalIgnoreCase)))], rows ?? [],
            Guid.NewGuid().ToString("N"), null, 0, observed, modes,
            starts ?? [0], written is null ? null : [.. written.Select(name => new IoSummaryWriteFile(Path.Combine(_dir.Path, name), 1, 1, 0, 0, 100_000, 100_000, [], false))]);
        IoSummaryStore.WriteForRun(logical, summary);
    }

    // 그 키로 초 단위 기록 csv 를 쓰고 파일 이름을 돌려줌
    private string WriteSeries(string key)
    {
        string name = $"{key}_{Observed.ToLocalTime().DateTime:yyyyMMdd-HHmmss}.csv";
        File.WriteAllLines(Path.Combine(_series, name), ["t_s,load_phase", .. Enumerable.Range(0, 361).Select(t => $"{t},{(t < 60 ? "loading" : "not_loading")}")]);
        return name;
    }

    // 그 게임의 플레이가 맞춘 초 단위 기록 csv 의 파일 이름 (맞는 csv 가 없으면 "none")
    private string ReadSeriesSource(string game, string[]? knownNames = null)
    {
        LoadPhasePlayRecord play = Assert.Single(LoadPhaseReader.Read(_plans, _series, game, 8, new LoadPhasePaths(), [], knownGameNames: knownNames ?? [game]));
        return play.MatchPlayId is { } id ? Path.GetFileName(id) : "none";
    }

    private IoSummaryReadMode Mode(string name, long cache = 0, long noCache = 0) =>
        new(Path.Combine(_dir.Path, name), cache, cache, noCache, noCache, 0, 0);

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    private const long Block = LoadBoundaries.Block;
}
