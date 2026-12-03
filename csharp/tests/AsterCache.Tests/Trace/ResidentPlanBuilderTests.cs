using AsterCache.Core.Json;
using AsterCache.Core.Model;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Trace;

public sealed class ResidentPlanBuilderTests
{
    private const long Mib = 1L << 20;
    private const long BlockBytes = 64L << 10;
    private static readonly DateTimeOffset BuiltAt = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PlanHasTheRequiredShapeAndLeavesOutEveryUncertainOrExcludedFile()
    {
        string[] paths =
        [
            @"D:\game\good.pak", @"D:\game\variable.pak", @"D:\game\cacheless.pak", @"D:\game\compressed.pak",
            @"D:\game\sparse.pak", @"D:\game\image.pak", @"D:\game\EasyAntiCheat.exe", @"D:\game\small.pak",
            @"D:\game\unknown.pak", @"D:\game\layout-unknown.pak",
        ];
        var saved = paths.ToDictionary(path => path, path => new LoadRefillFileStat(path.EndsWith("small.pak", StringComparison.Ordinal) ? (16 * Mib) - 1 : 32 * Mib, 123), StringComparer.OrdinalIgnoreCase);
        var source = new LoadPhaseSetFile(BuiltAt, saved, [new LoadPhaseKeySet("1:game.exe", [], [], 3)], 5);
        List<TraceEvent> rows = [.. paths.Select(path => new TraceEvent(path, 0, BlockBytes))];
        rows.Add(new TraceEvent(paths[0], 2 * BlockBytes, BlockBytes));
        var exclusions = paths.ToDictionary(path => path, path => (string?)null, StringComparer.OrdinalIgnoreCase);
        exclusions[@"D:\game\variable.pak"] = "variable";
        exclusions[@"D:\game\cacheless.pak"] = "cacheless";

        ResidentPlanInput input = Input(Game(source, rows, exclusions, capBytes: 2 * BlockBytes) with
        {
            PriorRows = [new TraceEvent(@"D:\game\unused.pak", 0, BlockBytes)],
            PriorBuiltAtFileTime = 55,
        });
        ResidentPlanFileInfo Info(string path) => new(42, saved[path].Size, saved[path].MTimeTicks, 134090208000000000, path switch
        {
            var p when p.EndsWith("compressed.pak", StringComparison.Ordinal) => 0x800,
            var p when p.EndsWith("sparse.pak", StringComparison.Ordinal) => 0x200,
            _ => 0,
        });
        JObject document = ResidentPlanBuilder.Build(input,
            path => path.EndsWith("unknown.pak", StringComparison.Ordinal) ? null : Info(path),
            path => path.EndsWith("image.pak", StringComparison.Ordinal) ? [(byte)'M', (byte)'Z'] : [0, 0],
            path => path.EndsWith("layout-unknown.pak", StringComparison.Ordinal) ? null : Layout(100));

        Assert.Equal("astercache-resident-plan", document["format"]);
        Assert.Equal(2L, document["version"]);
        Assert.Equal(2L, document["generation"]);
        Assert.True(document.ContainsKey("service_version"));
        Assert.True(document.ContainsKey("stamped_at_filetime"));
        Assert.True(document.ContainsKey("built_at_filetime"));
        Assert.True(document.ContainsKey("config_stamp"));
        Assert.IsType<JObject>(document["config_stamp"]);
        List<object?> games = Assert.IsType<List<object?>>(document["games"]);
        JObject game = Assert.IsType<JObject>(games[0]);
        foreach (string key in new[] { "name", "exe_names", "launcher_names", "update_process_names", "origin_root", "allowed_roots", "volume", "disk_numbers", "last_play_end_filetime", "allow", "allow_reasons", "set", "set_problem" })
        {
            Assert.True(game.ContainsKey(key), key);
        }

        JObject set = Assert.IsType<JObject>(game["set"]);
        Assert.Equal("load_phases", set["source"]);
        Assert.Null(game["set_problem"]);
        Assert.Equal(5L, set["plays"]);
        Assert.Equal(BlockBytes * 2, set["bytes"]);
        Assert.Equal(BlockBytes * 2, set["cap_bytes"]);
        List<object?> files = Assert.IsType<List<object?>>(set["files"]);
        Assert.Equal([@"D:\game\good.pak"], files.Select(row => Assert.IsType<JObject>(row)["path"]));
        JObject savedFile = Assert.IsType<JObject>(files[0]);
        Assert.Equal("0x000000000000002a", savedFile["file_ref"]);
        Assert.Equal(32 * Mib, savedFile["length"]);
        Assert.Equal(134090208000000000L, savedFile["mtime_filetime"]);
        List<object?> ranges = Assert.IsType<List<object?>>(set["ranges"]);
        Assert.Equal(2, ranges.Count);
        Assert.Collection(ranges,
            row => Assert.Equal(new object?[] { 0L, 0L, BlockBytes }, Assert.IsType<List<object?>>(row)),
            row => Assert.Equal(new object?[] { 0L, 2 * BlockBytes, BlockBytes }, Assert.IsType<List<object?>>(row)));
    }

    [Fact]
    public void CapIsAppliedAfterPhysicalOrderingAndTraceBlockSetsEveryPermissionFalse()
    {
        const string later = @"D:\game\a.pak";
        const string earlier = @"D:\game\z.pak";
        LoadPhaseSetFile source = SetFile(later, earlier);
        List<TraceEvent> rows = [new(later, 0, BlockBytes), new(earlier, 0, BlockBytes)];
        var exclusions = new Dictionary<string, string?> { [later] = null, [earlier] = null };
        ResidentPlanInput input = Input(Game(source, rows, exclusions, BlockBytes));
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [later] = Layout(8),
            [earlier] = Layout(2),
        };

        JObject document = ResidentPlanBuilder.Build(input, path => Info(32 * Mib), _ => [0, 0], path => layouts[path]);
        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        JObject set = Assert.IsType<JObject>(exportedGame["set"]);
        JObject file = Assert.IsType<JObject>(Assert.IsType<List<object?>>(set["files"])[0]);
        Assert.Equal(earlier, file["path"]);
        Assert.Equal(BlockBytes, set["bytes"]);

        ResidentPlanGameInput blocked = Game(source, rows, exclusions, BlockBytes) with { RegisteredAntiCheat = "vanguard" };
        JObject blockedDocument = ResidentPlanBuilder.Build(Input(blocked), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        JObject blockedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(blockedDocument["games"])[0]);
        Assert.Null(blockedGame["set"]);
        JObject allow = Assert.IsType<JObject>(blockedGame["allow"]);
        Assert.All(new[] { "idle_warm", "start_touch", "hold", "trace" }, key => Assert.Equal(false, allow[key]));
    }

    [Fact]
    public void StampChangesOnlyTheStampAndPreservesTheGenerationAndSet()
    {
        JObject original = ResidentPlanBuilder.Build(Input(Game(SetFile(@"D:\game\x.pak"), [new(@"D:\game\x.pak", 0, BlockBytes)], new Dictionary<string, string?> { [@"D:\game\x.pak"] = null }, BlockBytes)),
            _ => Info(32 * Mib), _ => [0, 0], _ => Layout(1));

        JObject stamped = ResidentPlanBuilder.Stamp(original, 999);

        Assert.Equal(2L, stamped["generation"]);
        Assert.Equal(999L, stamped["stamped_at_filetime"]);
        Assert.Same(original["games"], stamped["games"]);
        Assert.Equal(original["built_at_filetime"], stamped["built_at_filetime"]);
    }

    [Fact]
    public void PriorRangesUseSavedOrderForTheCapThenPhysicalOrderForOutputAndCurrentMetadata()
    {
        const string later = @"D:\game\z.pak";
        const string earlier = @"D:\game\a.pak";
        var exclusions = new Dictionary<string, string?> { [later] = null, [earlier] = null };
        ResidentPlanGameInput game = Game(null, null, exclusions, 128 * 1024) with
        {
            PriorRows = [new(later, 0, 64 * 1024), new(later, 32 * 1024, 64 * 1024), new(earlier, 0, 64 * 1024)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject document = ResidentPlanBuilder.Build(Input(game, minFileBytes: 0), path => path == later
            ? new ResidentPlanFileInfo(42, 96 * 1024, 900, 9000, 0)
            : new ResidentPlanFileInfo(43, 64 * 1024, 800, 8000, 0), _ => [0, 0], path => Layout(path == later ? 10 : 1));

        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        JObject set = Assert.IsType<JObject>(exportedGame["set"]);
        Assert.Equal("prior_ranges", set["source"]);
        Assert.Equal(1234L, set["built_at_filetime"]);
        Assert.Equal(0L, set["plays"]);
        Assert.Equal(128 * 1024L, set["bytes"]);
        List<object?> files = Assert.IsType<List<object?>>(set["files"]);
        Assert.Equal([earlier, later], files.Select(row => Assert.IsType<JObject>(row)["path"]));
        Assert.Equal(9000L, Assert.IsType<JObject>(files[1])["mtime_filetime"]);
        JObject allow = Assert.IsType<JObject>(exportedGame["allow"]);
        Assert.Equal(true, allow["idle_warm"]);
        Assert.Equal(false, allow["start_touch"]); // 옛 예열 범위는 올리기만 하고 게임이 뜬 뒤에는 매핑하지 않음
        Assert.Equal(false, allow["hold"]);
        Assert.Equal("set source is prior_ranges", Assert.IsType<JObject>(exportedGame["allow_reasons"])["start_touch"]);
        Assert.Equal(new object?[] { 0L, 0L, 32 * 1024L }, Assert.IsType<List<object?>>(Assert.IsType<List<object?>>(set["ranges"])[0]));
        Assert.Equal(new object?[] { 1L, 0L, 96 * 1024L }, Assert.IsType<List<object?>>(Assert.IsType<List<object?>>(set["ranges"])[1]));
    }

    [Fact]
    public void PriorRangesKeepSmallFilesAndPathsWithoutAHoldVerdictButDropImagesSparseCompressedVolatileAndOutsidePaths()
    {
        string[] paths =
        [
            @"D:\game\small.pak", @"D:\game\image.pak", @"D:\game\Randgrid.sys", @"D:\game\sparse.pak",
            @"D:\game\compressed.pak", @"D:\game\variable.pak", @"D:\elsewhere\outside.pak", @"D:\game\good.pak",
        ];
        // 가변 목록에 사유가 있는 파일만 제외 목록에 있고, 나머지는 판정이 아예 없음 (쥐기 판정이 없어도 탈락하지 않아야 함)
        var exclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [paths[5]] = "volatile" };
        ResidentPlanGameInput game = Game(null, null, exclusions, 8 * BlockBytes) with
        {
            PriorRows = [.. paths.Select(path => new TraceEvent(path, 0, BlockBytes))],
            PriorBuiltAtFileTime = 1234,
        };

        JObject document = ResidentPlanBuilder.Build(Input(game), path => new ResidentPlanFileInfo(42, path == paths[0] ? 1 * Mib : 32 * Mib, 123, 456, path switch
        {
            var p when p == paths[3] => FileHoldRules.SparseAttribute,
            var p when p == paths[4] => FileHoldRules.CompressedAttribute,
            _ => 0,
        }), path => path == paths[1] ? [(byte)'M', (byte)'Z'] : [0, 0], _ => Layout(1),
            (_, path) => path != paths[6]);

        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        JObject set = Assert.IsType<JObject>(exportedGame["set"]);
        Assert.Equal("prior_ranges", set["source"]);
        Assert.Equal([paths[7], paths[0]], Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row)["path"]).Order());
    }

    [Theory]
    [InlineData("eac", true)]
    [InlineData("battleye", true)]
    [InlineData("vanguard", false)]
    [InlineData("kernel", false)]
    [InlineData("unknown", false)]
    public void ResidentPermissionsAreScopedWhileIdleWarmKeepsTheBaselineRule(string antiCheat, bool scopedAllowed)
    {
        const string path = @"D:\game\good.pak";
        var exclusions = new Dictionary<string, string?> { [path] = null };
        ResidentPlanGameInput game = Game(SetFile(path), [new TraceEvent(path, 0, BlockBytes)], exclusions, BlockBytes) with
        {
            RegisteredAntiCheat = antiCheat,
            PriorRows = [new TraceEvent(path, 0, BlockBytes)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject document = ResidentPlanBuilder.Build(Input(game), _ => Info(32 * Mib), _ => [0, 0], _ => Layout(1));

        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        JObject allow = Assert.IsType<JObject>(exportedGame["allow"]);
        Assert.Equal(true, allow["idle_warm"]);
        Assert.Equal(scopedAllowed, allow["start_touch"]);
        Assert.Equal(scopedAllowed, allow["hold"]);
        Assert.Equal(scopedAllowed, allow["trace"]);
        Assert.Equal("existing read-only path", Assert.IsType<JObject>(exportedGame["allow_reasons"])["idle_warm"]);
    }

    [Fact]
    public void AProhibitedDetectedKindOverridesAnAllowedRegisteredKindForResidentPermissions()
    {
        const string path = @"D:\game\good.pak";
        ResidentPlanGameInput game = Game(SetFile(path), [new TraceEvent(path, 0, BlockBytes)], new Dictionary<string, string?> { [path] = null }, BlockBytes) with
        {
            RegisteredAntiCheat = "eac",
            DetectedAntiCheat = "vanguard",
            PriorRows = [new TraceEvent(path, 0, BlockBytes)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject document = ResidentPlanBuilder.Build(Input(game), _ => Info(32 * Mib), _ => [0, 0], _ => Layout(1));

        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        JObject allow = Assert.IsType<JObject>(exportedGame["allow"]);
        Assert.Equal(true, allow["idle_warm"]);
        Assert.Equal(false, allow["start_touch"]);
        Assert.Equal(false, allow["hold"]);
        Assert.Equal(false, allow["trace"]);
    }

    [Fact]
    public void AGameWithoutPriorRangesReportsTheMissingListReason()
    {
        ResidentPlanGameInput game = Game(null, null, new Dictionary<string, string?>(), BlockBytes) with { PriorProblem = "prior range lists missing" };

        JObject document = ResidentPlanBuilder.Build(Input(game), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());

        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        Assert.Null(exportedGame["set"]);
        Assert.Equal("prior range lists missing", exportedGame["set_problem"]);
    }

    [Fact]
    public void RangesStayOnTheFourKiBGridWhenTheFirst4KiBLiesInTwoFragmentsOf2KiBClusters()
    {
        const string split = @"D:\game\split.pak";
        const string other = @"D:\game\other.pak";
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [split] = new([new Extent(0, 1000, 1), new Extent(1, 10, 4000)], 2048), // 처음 2 KiB 는 먼 곳, 나머지는 파일 밖의 가까운 곳
            [other] = new([new Extent(0, 500, 4000)], 2048),
        };
        var exclusions = new Dictionary<string, string?> { [split] = null, [other] = null };
        List<TraceEvent> rows = [new(split, 0, BlockBytes), new(other, 0, BlockBytes)];
        var learned = Game(SetFile(split, other), rows, exclusions, 8 * BlockBytes);
        var prior = Game(null, null, exclusions, 8 * BlockBytes) with { PriorRows = rows, PriorBuiltAtFileTime = 1234 };

        foreach ((ResidentPlanGameInput game, string source) in new[] { (learned, "load_phases"), (prior, "prior_ranges") })
        {
            JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), _ => Info(32 * Mib), _ => [0, 0], path => layouts[path]));

            Assert.Equal(source, set["source"]);
            AssertTheResidentServiceAccepts(set);
            List<object?> ranges = Assert.IsType<List<object?>>(set["ranges"]);
            Assert.Equal(2, ranges.Count); // 클러스터 조각 경계(2,048)에서 자르지 않음
            Assert.Equal(new object?[] { 0L, 0L, BlockBytes }, Assert.IsType<List<object?>>(ranges[0])); // 둘째 조각이 가장 앞선 물리 자리라 이 파일이 먼저
            Assert.Equal(new object?[] { 1L, 0L, BlockBytes }, Assert.IsType<List<object?>>(ranges[1]));
        }
    }

    [Fact]
    public void PriorRangesWithUnalignedLengthsKeepEveryPieceOnTheGridAndEndAtMostAtTheFileEnd()
    {
        const string a = @"D:\game\a.pak";
        const string b = @"D:\game\b.pak";
        var exclusions = new Dictionary<string, string?> { [a] = null, [b] = null };
        ResidentPlanGameInput game = Game(null, null, exclusions, 8 * BlockBytes) with
        {
            PriorRows = [new(a, 0, 100), new(a, 4096, 8192), new(a, 0, 12288), new(a, 100, 1000), new(b, 8192, 4096)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => new ResidentPlanFileInfo(42, path == b ? 10_000 : Mib, 123, 456, 0), _ => [0, 0], _ => Layout(1)));

        AssertTheResidentServiceAccepts(set);
        Assert.Equal(
            [new object?[] { 0L, 0L, 12288L }, new object?[] { 1L, 8192L, 1808L }],
            Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).ToArray()));
    }

    [Fact]
    public void AFortyThousandRowListInOneFileIsProcessedWithinASecondAndStopsAtTheCap()
    {
        const string path = @"D:\game\big.pak";
        const int fullRows = 40_960; // 64 KiB 행 40,960개가 상한(2,560 MiB)과 같음
        var exclusions = new Dictionary<string, string?> { [path] = null };
        var inputs = new Dictionary<string, List<TraceEvent>>
        {
            ["gaps, twice the cap"] = [.. Enumerable.Range(0, 2 * fullRows).Select(i => new TraceEvent(path, i * 2 * BlockBytes, BlockBytes))],
            ["reversed and adjacent"] = [.. Enumerable.Range(0, fullRows).Reverse().Select(i => new TraceEvent(path, i * BlockBytes, BlockBytes))],
        };

        foreach ((string label, List<TraceEvent> rows) in inputs)
        {
            ResidentPlanGameInput game = Game(null, null, exclusions, fullRows * BlockBytes) with { PriorRows = rows, PriorBuiltAtFileTime = 1234 };
            var clock = System.Diagnostics.Stopwatch.StartNew();

            JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), _ => new ResidentPlanFileInfo(42, 16L << 30, 123, 456, 0), _ => [0, 0], _ => Layout(1)));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{label}: {clock.Elapsed.TotalMilliseconds:F0} ms");
            Assert.Equal(fullRows * BlockBytes, set["bytes"]);
            AssertTheResidentServiceAccepts(set);
        }
    }

    [Fact]
    public void PriorRowsPastTheCapAreNeverLookedAtAndHeadsAreReadOnlyForFilesThatReachedTheCap()
    {
        string[] paths = [.. Enumerable.Range(0, 10).Select(i => $@"D:\game\f{i}.pak")];
        var exclusions = paths.ToDictionary(path => path, _ => (string?)null);
        ResidentPlanGameInput game = Game(null, null, exclusions, 2 * BlockBytes) with
        {
            PriorRows = [.. paths.Select(path => new TraceEvent(path, 0, BlockBytes))],
            PriorBuiltAtFileTime = 1234,
        };
        var infoCalls = new List<string>();
        var headCalls = new List<string>();

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path =>
        {
            infoCalls.Add(path);
            return Info(32 * Mib);
        }, path =>
        {
            headCalls.Add(path);
            return [0, 0];
        }, _ => Layout(1)));

        Assert.Equal(2 * BlockBytes, set["bytes"]);
        Assert.Equal(paths[..2], infoCalls);
        Assert.Equal(paths[..2], headCalls);
    }

    [Fact]
    public void ALongPriorListChecksForARunningGameAndStopsTheBuild()
    {
        const string path = @"D:\game\big.pak";
        var exclusions = new Dictionary<string, string?> { [path] = null };
        ResidentPlanGameInput game = Game(null, null, exclusions, 1L << 30) with
        {
            PriorRows = [.. Enumerable.Range(0, 10_000).Select(i => new TraceEvent(path, i * 2 * BlockBytes, BlockBytes))],
            PriorBuiltAtFileTime = 1234,
        };

        _ = Assert.Throws<OperationCanceledException>(() => ResidentPlanBuilder.Build(Input(game), _ => Info(16L << 30), _ => [0, 0], _ => Layout(1), cancelled: () => true));
    }

    private static JObject ExportedSet(JObject document) =>
        Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0])["set"]);

    // 상주 서비스(rust/resident/src/plan.rs convert_set)의 검사: 오프셋은 4,096 의 배수, 길이는 0 보다 크고 오프셋+길이가 파일 길이 이하(파일 끝만 4,096 의 배수가 아니어도 됨),
    // 한 파일 안에서 겹치지 않고 길이의 합이 bytes 와 같음.
    private static void AssertTheResidentServiceAccepts(JObject set)
    {
        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        var spans = new Dictionary<long, List<(long Start, long End)>>();
        long total = 0;
        foreach (object? row in Assert.IsType<List<object?>>(set["ranges"]))
        {
            List<object?> range = Assert.IsType<List<object?>>(row);
            long file = Assert.IsType<long>(range[0]);
            long offset = Assert.IsType<long>(range[1]);
            long length = Assert.IsType<long>(range[2]);
            Assert.Equal(0, offset % 4096);
            Assert.True(length > 0);
            Assert.True(offset + length <= Assert.IsType<long>(files[(int)file]["length"]), $"range [{file}, {offset}, {length}] is outside the file");
            if (!spans.TryGetValue(file, out List<(long Start, long End)>? list))
            {
                spans[file] = list = [];
            }

            list.Add((offset, offset + length));
            total += length;
        }

        Assert.Equal(total, Assert.IsType<long>(set["bytes"]));
        Assert.True(total <= Assert.IsType<long>(set["cap_bytes"]));
        foreach (List<(long Start, long End)> list in spans.Values)
        {
            list.Sort();
            for (int i = 1; i < list.Count; i++)
            {
                Assert.True(list[i - 1].End <= list[i].Start, "ranges overlap inside a file");
            }
        }
    }

    private static ResidentPlanInput Input(ResidentPlanGameInput game, long minFileBytes = 16 * Mib) => new(2, "test", 111, 222, new ResidentPlanConfigStamp(8, 9), [game], minFileBytes);

    private static ResidentPlanGameInput Game(LoadPhaseSetFile? source, IReadOnlyList<TraceEvent>? rows, IReadOnlyDictionary<string, string?> exclusions, long capBytes) =>
        new("Test Game", ["game.exe"], ["launcher.exe"], ["update.exe"], @"D:\game", [@"D:\game"], "D:", [1], null, null, null, true, source, rows, exclusions, capBytes);

    private static LoadPhaseSetFile SetFile(params string[] paths) => new(BuiltAt,
        paths.ToDictionary(path => path, _ => new LoadRefillFileStat(32 * Mib, 123), StringComparer.OrdinalIgnoreCase),
        [new LoadPhaseKeySet("1:game.exe", [], [], 3)], 5);

    private static ResidentPlanFileInfo Info(long length) => new(42, length, 123, 134090208000000000, 0);

    private static FileLayoutInfo Layout(long lcn) => new([new Extent(0, lcn, 8192)], 4096);
}
