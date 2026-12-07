using AsterCache.Core.Json;
using AsterCache.Core.Model;
using AsterCache.Core.Plan;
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
    public void PlanHasTheRequiredShapeLiftsSparseSmallAndJudgedFilesAndLeavesOutEveryUncertainOrExcludedFile()
    {
        string[] paths =
        [
            @"D:\game\good.pak", @"D:\game\variable.pak", @"D:\game\cacheless.pak", @"D:\game\compressed.pak",
            @"D:\game\sparse.pak", @"D:\game\image.pak", @"D:\game\EasyAntiCheat.exe", @"D:\game\small.pak",
            @"D:\game\unknown.pak", @"D:\game\layout-unknown.pak", @"D:\game\judged.pak",
        ];
        var saved = paths.ToDictionary(path => path, path => new LoadRefillFileStat(path.EndsWith("small.pak", StringComparison.Ordinal) ? (16 * Mib) - 1 : 32 * Mib, 123), StringComparer.OrdinalIgnoreCase);
        var blocks = new List<(string Path, long Block, double Score)>(paths.Select(path => (path, 0L, 0.5)))
        {
            (paths[0], 2, 0.5), // good.pak 는 떨어진 두 블록
        };
        LoadPhaseSetFile source = SetOf(saved, blocks);
        var exclusions = paths.ToDictionary(path => path, path => (string?)null, StringComparer.OrdinalIgnoreCase);
        exclusions[@"D:\game\variable.pak"] = "variable";
        exclusions[@"D:\game\cacheless.pak"] = "cacheless";

        ResidentPlanInput input = Input(Game(source, exclusions, 8 * BlockBytes) with
        {
            PriorRows = [new TraceEvent(@"D:\game\unused.pak", 0, BlockBytes)],
            PriorBuiltAtFileTime = 55,
            LiftOnlyPaths = new HashSet<string>([paths[10]], StringComparer.OrdinalIgnoreCase), // 쥐면 손해라고 판정된 파일
        });
        ResidentPlanFileInfo Info(string path) => new(ReferenceOf(path), saved[path].Size, saved[path].MTimeTicks, 134090208000000000, path switch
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
        Assert.Equal(3L, document["version"]);
        Assert.Equal(4096L, Assert.IsType<JObject>(document["limits"])["hold_floor_mib"]);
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
        Assert.Equal(5 * BlockBytes, set["bytes"]); // good 2 + sparse + judged + small (작은 파일과 스파스 파일도 빼지 않음)
        Assert.Equal(8 * BlockBytes, set["cap_bytes"]);
        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        Assert.Equal(
            [(@"D:\game\good.pak", true), (@"D:\game\judged.pak", false), (@"D:\game\small.pak", false), (@"D:\game\sparse.pak", false)],
            files.Select(file => ((string)file["path"]!, (bool)file["hold"]!)).Order());
        JObject savedFile = files.Single(file => file["path"] is @"D:\game\good.pak");
        Assert.Equal($"0x{ReferenceOf(@"D:\game\good.pak"):x16}", savedFile["file_ref"]);
        Assert.Equal(32 * Mib, savedFile["length"]);
        Assert.Equal(134090208000000000L, savedFile["mtime_filetime"]);
        List<List<object?>> ranges = [.. Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row))];
        Assert.Equal(5, ranges.Count);
        Assert.All(ranges, range => Assert.Equal(4, range.Count));
    }

    [Fact]
    public void BlocksFillByScoreAndTheHoldShareFillsFirstWhileTheRestGoesToLiftOnlyFiles()
    {
        const string held = @"D:\game\a.pak";
        const string lifted = @"D:\game\b.pak";
        LoadPhaseSetFile source = SetOf(
        [
            (held, 0, 1.0), (held, 1, 0.9), (held, 2, 0.8), // 쥐는 몫 (상한 2 블록) 은 둘째 블록에서 참
            (lifted, 0, 0.7), (lifted, 1, 0.6), (lifted, 2, 0.5),
        ]);
        var exclusions = new Dictionary<string, string?> { [held] = null, [lifted] = null };
        ResidentPlanGameInput game = Game(source, exclusions, 2 * BlockBytes) with
        {
            TotalCapBytes = 4 * BlockBytes,
            LiftOnlyPaths = new HashSet<string>([lifted], StringComparer.OrdinalIgnoreCase),
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        Assert.Equal(4 * BlockBytes, set["bytes"]);
        Assert.Equal(4 * BlockBytes, set["cap_bytes"]);
        Assert.Equal(
            [(held, 2 * BlockBytes, true), (lifted, 2 * BlockBytes, false)],
            Spans(set).Select(s => (s.Path, s.Bytes, s.Hold)).OrderBy(s => s.Path, StringComparer.Ordinal));
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void GradesAreByteOctilesOfTheFillOrderAndOnlyNeighboursOfTheSameFileAndGradeJoin()
    {
        const string path = @"D:\game\a.pak";
        // 블록 0~15 의 점수가 낮아지는 순서 = 채우는 순서: 두 블록씩 같은 등급 (7,7,6,6,...,0,0)
        LoadPhaseSetFile source = SetOf([.. Enumerable.Range(0, 16).Select(b => (path, (long)b, 16d - b))]);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(Game(source, new Dictionary<string, string?> { [path] = null }, 16 * BlockBytes)), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        Assert.Equal(
            [.. Enumerable.Range(0, 8).Select(i => new object?[] { 0L, 2 * i * BlockBytes, 2 * BlockBytes, 7L - i })],
            Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).ToArray()));
    }

    [Fact]
    public void MatchRangesRemoveFirstLoadOverlapAppendMatchOnlyFilesAndKeepBytesAsTheFirstLoadSum()
    {
        const string first = @"D:\game\first.pak";
        const string shared = @"D:\game\shared.pak";
        const string matchOnly = @"D:\game\match-only.pak";
        string[] paths = [first, shared, matchOnly];
        var saved = paths.ToDictionary(path => path, _ => new LoadRefillFileStat(32 * Mib, 123), StringComparer.OrdinalIgnoreCase);
        var source = new LoadPhaseSetFile(BuiltAt, saved,
            [new LoadPhaseKeySet("1:game.exe", [(first, 0, 1d, 1d), (shared, 0, 0.9d, 2d)], [], 3)], 5, 2,
            [new LoadPhaseMatchBlock(shared, 0, 3, 300), new LoadPhaseMatchBlock(shared, 1, 3, 300), new LoadPhaseMatchBlock(matchOnly, 0, 4, 400)]);
        var exclusions = paths.ToDictionary(path => path, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        ResidentPlanGameInput game = Game(source, exclusions, 4 * BlockBytes);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        Assert.Equal(matchOnly, files[^1]["path"]);
        Assert.Equal(false, files[^1]["hold"]);
        Assert.Equal(2 * BlockBytes, set["bytes"]);
        List<object?> firstRanges = Assert.IsType<List<object?>>(set["ranges"]);
        Assert.Equal(firstRanges.Sum(row => (long)Assert.IsType<List<object?>>(row)[2]!), set["bytes"]);

        List<object?> matchRanges = Assert.IsType<List<object?>>(set["match_ranges"]);
        Assert.Equal(
            [(shared, BlockBytes), (matchOnly, 0L)],
            matchRanges.Select(row =>
            {
                List<object?> cells = Assert.IsType<List<object?>>(row);
                return ((string)files[(int)(long)cells[0]!]["path"]!, (long)cells[1]!);
            }));
        Assert.True(firstRanges.Sum(row => (long)Assert.IsType<List<object?>>(row)[2]!)
            + matchRanges.Sum(row => (long)Assert.IsType<List<object?>>(row)[2]!) <= (long)set["cap_bytes"]!);
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void MatchRangesUseOnlyTheRemainingTotalCap()
    {
        const string path = @"D:\game\shared.pak";
        LoadPhaseSetFile source = SetOf([(path, 0, 1d)]) with
        {
            MatchPlays = 2,
            MatchBlocks = [new LoadPhaseMatchBlock(path, 1, 3, 300), new LoadPhaseMatchBlock(path, 2, 2, 200)],
        };
        ResidentPlanGameInput game = Game(source, new Dictionary<string, string?> { [path] = null }, 2 * BlockBytes);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        Assert.Equal(BlockBytes, set["bytes"]);
        List<object?> matchRanges = Assert.IsType<List<object?>>(set["match_ranges"]);
        Assert.Equal(BlockBytes, matchRanges.Sum(row => (long)Assert.IsType<List<object?>>(row)[2]!));
        Assert.Equal(2 * BlockBytes, (long)set["bytes"]! + matchRanges.Sum(row => (long)Assert.IsType<List<object?>>(row)[2]!));
    }

    [Fact]
    public void AMatchOnlySetKeepsThePriorRangesInsteadOfPublishingEmptyRanges()
    {
        const string matchOnly = @"D:\game\match-only.pak";
        const string prior = @"D:\game\prior.pak";
        LoadPhaseSetFile source = new(BuiltAt,
            new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [matchOnly] = new LoadRefillFileStat(32 * Mib, 123) },
            [], 3, 2, [new LoadPhaseMatchBlock(matchOnly, 0, 2, 200)]);
        var exclusions = new Dictionary<string, string?> { [matchOnly] = null, [prior] = null };
        ResidentPlanGameInput game = Game(source, exclusions, 4 * BlockBytes) with { PriorRows = [new TraceEvent(prior, 0, BlockBytes)], PriorBuiltAtFileTime = 55 };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        Assert.Equal("prior_ranges", set["source"]);
        Assert.Equal(BlockBytes, set["bytes"]);
        Assert.False(set.ContainsKey("match_ranges"));
        Assert.Equal([prior], Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row)["path"]));

        JObject withoutPrior = Assert.IsType<JObject>(Assert.IsType<List<object?>>(ResidentPlanBuilder.Build(Input(Game(source, exclusions, 4 * BlockBytes)), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1))["games"])[0]);
        Assert.Null(withoutPrior["set"]); // 경기 블록만으로는 첫 로딩 범위가 비어 있는 집합을 만들지 않음
    }

    [Fact]
    public void MatchBlocksThatAreAllFilteredLeaveTheFirstLoadSetExactlyAsWithoutThem()
    {
        const string first = @"D:\game\first.pak";
        const string unknown = @"D:\game\unknown.pak";
        string[] paths = [first, unknown];
        var saved = paths.ToDictionary(path => path, _ => new LoadRefillFileStat(32 * Mib, 123), StringComparer.OrdinalIgnoreCase);
        var exclusions = paths.ToDictionary(path => path, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        LoadPhaseSetFile plain = new(BuiltAt, saved, [new LoadPhaseKeySet("1:game.exe", [(first, 0, 1d, 1d)], [], 3)], 5);
        LoadPhaseSetFile withMatch = plain with { MatchPlays = 2, MatchBlocks = [new LoadPhaseMatchBlock(unknown, 0, 2, 200), new LoadPhaseMatchBlock(unknown, 1, 2, 200)] };
        ResidentPlanFileInfo? InfoOf(string path) => path == unknown ? null : Info(path, 32 * Mib);

        JObject expected = ExportedSet(ResidentPlanBuilder.Build(Input(Game(plain, exclusions, 4 * BlockBytes)), InfoOf, _ => [0, 0], _ => Layout(1)));
        JObject actual = ExportedSet(ResidentPlanBuilder.Build(Input(Game(withMatch, exclusions, 4 * BlockBytes)), InfoOf, _ => [0, 0], _ => Layout(1)));

        Assert.False(actual.ContainsKey("match_ranges"));
        Assert.Equal(PyJson.Dumps(expected, sortKeys: true), PyJson.Dumps(actual, sortKeys: true));
    }

    [Fact]
    public void OneFileUnderTwoPathsIsListedOnceAndItsFirstLoadAndMatchRangesShareTheNumber()
    {
        const string path = @"D:\game\a.pak";
        const string link = @"D:\game\link\a.pak"; // 같은 파일 (하드 링크)
        const string other = @"D:\game\b.pak";
        string[] paths = [path, link, other];
        var saved = paths.ToDictionary(p => p, _ => new LoadRefillFileStat(32 * Mib, 123), StringComparer.OrdinalIgnoreCase);
        var exclusions = paths.ToDictionary(p => p, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        var source = new LoadPhaseSetFile(BuiltAt, saved,
            [new LoadPhaseKeySet("1:game.exe", [(path, 0, 1d, 1d), (link, 0, 0.9d, 2d), (link, 1, 0.8d, 3d)], [], 3)], 5, 2,
            [new LoadPhaseMatchBlock(link, 2, 3, 300), new LoadPhaseMatchBlock(path, 2, 3, 300), new LoadPhaseMatchBlock(other, 0, 4, 400)]);
        ResidentPlanFileInfo InfoOf(string p) => p == other ? new(2, 32 * Mib, 123, 134090208000000000, 0) : new(1, 32 * Mib, 123, 134090208000000000, 0);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(Game(source, exclusions, 8 * BlockBytes)), InfoOf, _ => [0, 0], _ => Layout(1)));

        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        Assert.Equal([(path, true), (other, false)], files.Select(file => ((string)file["path"]!, (bool)file["hold"]!)));
        Assert.Equal(2 * BlockBytes, set["bytes"]); // 같은 블록 (link 의 블록 0) 을 두 번 세지 않음
        Assert.All(Assert.IsType<List<object?>>(set["ranges"]), row => Assert.Equal(0L, Assert.IsType<List<object?>>(row)[0]));
        Assert.Equal(
            [(0L, 2 * BlockBytes), (1L, 0L)], // 쥐는 파일 A 의 다른 구간은 A 의 번호 그대로, 경기 전용 파일 B 는 끝에 hold: false
            Assert.IsType<List<object?>>(set["match_ranges"]).Select(row => (Assert.IsType<long>(Assert.IsType<List<object?>>(row)[0]), Assert.IsType<long>(Assert.IsType<List<object?>>(row)[1]))));
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void AFileWhoseCurrentIdDiffersFromTheIdTheSetAdoptedIsLeftOutForFirstLoadAndMatchRangesWhileASetWithoutIdsKeepsTheSizeAndTimeCheck()
    {
        const string same = @"D:\game\same.pak";
        const string replaced = @"D:\game\replaced.pak"; // 크기·수정 시각이 같아도 집합이 채택한 ID 와 다른 파일 (교체됨)
        const string legacy = @"D:\game\legacy.pak"; // ID 없이 만든 옛 기록: 크기·수정 시각만 봄
        string[] paths = [same, replaced, legacy];
        var saved = paths.ToDictionary(path => path, _ => new LoadRefillFileStat(32 * Mib, 123), StringComparer.OrdinalIgnoreCase);
        var exclusions = paths.ToDictionary(path => path, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        LoadPhaseSetFile source = SetOf(saved, [(same, 0, 1d), (replaced, 0, 0.9d), (legacy, 0, 0.8d)]) with
        {
            FileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [same] = ReferenceOf(same), [replaced] = 1 },
            MatchPlays = 2,
            MatchBlocks = [new LoadPhaseMatchBlock(replaced, 1, 2, 200), new LoadPhaseMatchBlock(same, 1, 2, 200)],
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(Game(source, exclusions, 8 * BlockBytes)), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        Assert.Equal([legacy, same], files.Select(file => (string)file["path"]!).Order(StringComparer.Ordinal));
        Assert.Equal(
            [same],
            Assert.IsType<List<object?>>(set["match_ranges"]).Select(row => (string)files[(int)Assert.IsType<long>(Assert.IsType<List<object?>>(row)[0])]["path"]!));
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void TheSharedMatchRangeFixtureIsExactlyWhatTheBuilderPublishes()
    {
        string text = File.ReadAllText(FixturePath());

        Assert.Equal(PyJson.Dumps(JsonRead.Parse(text), indent: 2, sortKeys: true), PyJson.Dumps(FixtureDocument(), indent: 2, sortKeys: true));
    }

    // Rust 쪽 시험이 같은 파일을 읽습니다 (rust/resident 의 판 3 파서): 첫 로딩에 hold: true 로 실린 파일 A 의 앞 64 KiB, 같은 A 의 다음 64 KiB 가 경기 범위, 경기 전용 파일 B 가 hold: false 로 끝에 붙고 경기 범위 하나.
    private static JObject FixtureDocument()
    {
        const string a = @"D:\game\a.pak";
        const string b = @"D:\game\b.pak";
        var saved = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [a] = new(32 * Mib, 123), [b] = new(32 * Mib, 123) };
        var source = new LoadPhaseSetFile(BuiltAt, saved, [new LoadPhaseKeySet("1:game.exe", [(a, 0, 1d, 1d)], [], 3)], 5, 2,
            [new LoadPhaseMatchBlock(a, 1, 3, 300), new LoadPhaseMatchBlock(b, 0, 4, 400)]);
        var exclusions = new Dictionary<string, string?> { [a] = null, [b] = null };
        return ResidentPlanBuilder.Build(Input(Game(source, exclusions, 8 * BlockBytes)),
            path => new ResidentPlanFileInfo(path == a ? 1UL : 2UL, 32 * Mib, 123, 134090208000000000, 0), _ => [0, 0], _ => Layout(1));
    }

    private static string FixturePath()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "testdata", "resident_plan_v3_match_ranges.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("testdata/resident_plan_v3_match_ranges.json was not found above the test binaries");
    }

    [Fact]
    public void ARangeCountThatGrowsTooLargeIsBoundedByGradingBiggerUnits()
    {
        const string path = @"D:\game\a.pak";
        const int blocks = 20_000; // 인접 블록의 등급이 모두 달라 64 KiB 단위로는 범위가 20,000 개
        LoadPhaseSetFile source = SetOf([.. Enumerable.Range(0, blocks).Select(b => (path, (long)b, (b % 8) / 8d))], size: 2L << 30);
        ResidentPlanGameInput game = Game(source, new Dictionary<string, string?> { [path] = null }, blocks * BlockBytes);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 2L << 30), _ => [0, 0], _ => Layout(1)));

        Assert.Equal(blocks * BlockBytes, set["bytes"]);
        Assert.InRange(Assert.IsType<List<object?>>(set["ranges"]).Count, 1, 16384);
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void ScatteredLoadPhaseRangesAreTrimmedToTheFinalRangeLimitByScore()
    {
        const string path = @"D:\game\scattered.pak";
        const int candidates = 16_385;
        long fileLength = (2L * candidates + 1) * BlockBytes;
        LoadPhaseSetFile source = SetOf([.. Enumerable.Range(0, candidates).Select(i => (path, 2L * i, (double)(candidates - i)))], size: fileLength) with
        {
            MatchPlays = 2,
            MatchBlocks = [new LoadPhaseMatchBlock(path, 1, 2, 200)],
        };
        ResidentPlanGameInput game = Game(source, new Dictionary<string, string?> { [path] = null }, candidates * BlockBytes);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, fileLength), _ => [0, 0], _ => Layout(1)));

        List<object?> ranges = Assert.IsType<List<object?>>(set["ranges"]);
        Assert.Equal(16_384, ranges.Count);
        Assert.Equal(16_384L * BlockBytes, set["bytes"]);
        Assert.False(set.ContainsKey("match_ranges")); // 전체 항목 수 상한에서는 경기 확장분부터 비웁니다
        Assert.Equal(2L * (candidates - 2) * BlockBytes, Assert.IsType<long>(Assert.IsType<List<object?>>(ranges[^1])[1])); // 가장 낮은 점수 후보 하나를 덜어 냄
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void TheCapKeepsTheHighestScoreBlocksNotTheEarliestPhysicalOnesAndTraceBlockSetsEveryPermissionFalse()
    {
        const string later = @"D:\game\a.pak";
        const string earlier = @"D:\game\z.pak";
        LoadPhaseSetFile source = SetOf([(later, 0, 1.0), (earlier, 0, 0.5)]);
        var exclusions = new Dictionary<string, string?> { [later] = null, [earlier] = null };
        ResidentPlanInput input = Input(Game(source, exclusions, BlockBytes));
        var layouts = new Dictionary<string, FileLayoutInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [later] = Layout(8),
            [earlier] = Layout(2),
        };

        JObject document = ResidentPlanBuilder.Build(input, path => Info(path, 32 * Mib), _ => [0, 0], path => layouts[path]);
        JObject exportedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(document["games"])[0]);
        JObject set = Assert.IsType<JObject>(exportedGame["set"]);
        JObject file = Assert.IsType<JObject>(Assert.IsType<List<object?>>(set["files"])[0]);
        Assert.Equal(later, file["path"]);
        Assert.Equal(BlockBytes, set["bytes"]);

        ResidentPlanGameInput blocked = Game(source, exclusions, BlockBytes) with { RegisteredAntiCheat = "vanguard" };
        JObject blockedDocument = ResidentPlanBuilder.Build(Input(blocked), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        JObject blockedGame = Assert.IsType<JObject>(Assert.IsType<List<object?>>(blockedDocument["games"])[0]);
        Assert.Null(blockedGame["set"]);
        JObject allow = Assert.IsType<JObject>(blockedGame["allow"]);
        Assert.All(new[] { "idle_warm", "start_touch", "hold", "trace" }, key => Assert.Equal(false, allow[key]));
    }

    [Fact]
    public void StampChangesOnlyTheStampAndPreservesTheGenerationAndSet()
    {
        JObject original = ResidentPlanBuilder.Build(Input(Game(SetOf([(@"D:\game\x.pak", 0, 1.0)]), new Dictionary<string, string?> { [@"D:\game\x.pak"] = null }, BlockBytes)),
            path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1));

        JObject stamped = ResidentPlanBuilder.Stamp(original, 999);

        Assert.Equal(2L, stamped["generation"]);
        Assert.Equal(3L, stamped["version"]);
        Assert.Same(original["limits"], stamped["limits"]);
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
        ResidentPlanGameInput game = Game(null, exclusions, 128 * 1024) with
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
        Assert.All(files, row => Assert.Equal(false, Assert.IsType<JObject>(row)["hold"])); // 옛 예열 범위는 모두 올리기 전용
        // 저장 순서 (later 0~96 KiB, earlier 0~32 KiB, 전체 128 KiB) 의 8분위 (16 KiB) 마다 등급 7 에서 0: 등급이 다른 이웃은 합치지 않음
        Assert.Equal(
            [
                new object?[] { 0L, 0L, 16384L, 1L }, new object?[] { 0L, 16384L, 16384L, 0L },
                new object?[] { 1L, 0L, 16384L, 7L }, new object?[] { 1L, 16384L, 16384L, 6L }, new object?[] { 1L, 32768L, 16384L, 5L },
                new object?[] { 1L, 49152L, 16384L, 4L }, new object?[] { 1L, 65536L, 16384L, 3L }, new object?[] { 1L, 81920L, 16384L, 2L },
            ],
            Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).ToArray()));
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
        ResidentPlanGameInput game = Game(null, exclusions, 8 * BlockBytes) with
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
        ResidentPlanGameInput game = Game(SetOf([(path, 0, 1.0)]), exclusions, BlockBytes) with
        {
            RegisteredAntiCheat = antiCheat,
            PriorRows = [new TraceEvent(path, 0, BlockBytes)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject document = ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1));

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
        ResidentPlanGameInput game = Game(SetOf([(path, 0, 1.0)]), new Dictionary<string, string?> { [path] = null }, BlockBytes) with
        {
            RegisteredAntiCheat = "eac",
            DetectedAntiCheat = "vanguard",
            PriorRows = [new TraceEvent(path, 0, BlockBytes)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject document = ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1));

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
        ResidentPlanGameInput game = Game(null, new Dictionary<string, string?>(), BlockBytes) with { PriorProblem = "prior range lists missing" };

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
        var learned = Game(SetOf([(split, 0, 1.0), (other, 0, 0.5)]), exclusions, 8 * BlockBytes);
        var prior = Game(null, exclusions, 8 * BlockBytes) with { PriorRows = rows, PriorBuiltAtFileTime = 1234 };

        foreach ((ResidentPlanGameInput game, string source) in new[] { (learned, "load_phases"), (prior, "prior_ranges") })
        {
            JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), _ => [0, 0], path => layouts[path]));

            Assert.Equal(source, set["source"]);
            AssertTheResidentServiceAccepts(set);
            List<object?> ranges = Assert.IsType<List<object?>>(set["ranges"]);
            if (source == "load_phases")
            {
                Assert.Equal(2, ranges.Count); // 클러스터 조각 경계(2,048)에서 자르지 않음
                Assert.Equal(new object?[] { 0L, 0L, BlockBytes, 7L }, Assert.IsType<List<object?>>(ranges[0])); // 둘째 조각이 가장 앞선 물리 자리라 이 파일이 먼저
                Assert.Equal(new object?[] { 1L, 0L, BlockBytes, 3L }, Assert.IsType<List<object?>>(ranges[1]));
            }
            else
            {
                Assert.Equal(8, ranges.Count); // 8분위 경계 (16 KiB) 에서만 나뉘고 클러스터 조각 경계(2,048)에서는 나뉘지 않음
                Assert.Equal(new long[] { 0, 16384, 32768, 49152, 0, 16384, 32768, 49152 }, ranges.Select(row => Assert.IsType<long>(Assert.IsType<List<object?>>(row)[1])));
            }
        }
    }

    [Fact]
    public void PriorRangesWithUnalignedLengthsKeepEveryPieceOnTheGridAndEndAtMostAtTheFileEnd()
    {
        const string a = @"D:\game\a.pak";
        const string b = @"D:\game\b.pak";
        var exclusions = new Dictionary<string, string?> { [a] = null, [b] = null };
        ResidentPlanGameInput game = Game(null, exclusions, 8 * BlockBytes) with
        {
            PriorRows = [new(a, 0, 100), new(a, 4096, 8192), new(a, 0, 12288), new(a, 100, 1000), new(b, 8192, 4096)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => new ResidentPlanFileInfo(ReferenceOf(path), path == b ? 10_000 : Mib, 123, 456, 0), _ => [0, 0], _ => Layout(1)));

        AssertTheResidentServiceAccepts(set);
        Assert.Equal(
            [new object?[] { 0L, 0L, 4096L, 7L }, new object?[] { 0L, 4096L, 4096L, 5L }, new object?[] { 0L, 8192L, 4096L, 3L }, new object?[] { 1L, 8192L, 1808L, 1L }],
            Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).ToArray()));
    }

    [Fact]
    public void AFortyThousandRowListInOneFileIsProcessedWithinASecondAndStopsAtTheCap()
    {
        const string path = @"D:\game\big.pak";
        const int fullRows = 40_960; // 64 KiB 행 40,960개가 상한(2,560 MiB)과 같음
        const int maxRanges = 16_384; // 서로 떨어진 범위는 범위 수 상한까지만 남음
        var exclusions = new Dictionary<string, string?> { [path] = null };
        var expectedBytes = new Dictionary<string, long> { ["gaps, twice the cap"] = maxRanges * BlockBytes, ["reversed and adjacent"] = fullRows * BlockBytes };
        var inputs = new Dictionary<string, List<TraceEvent>>
        {
            ["gaps, twice the cap"] = [.. Enumerable.Range(0, 2 * fullRows).Select(i => new TraceEvent(path, i * 2 * BlockBytes, BlockBytes))],
            ["reversed and adjacent"] = [.. Enumerable.Range(0, fullRows).Reverse().Select(i => new TraceEvent(path, i * BlockBytes, BlockBytes))],
        };

        foreach ((string label, List<TraceEvent> rows) in inputs)
        {
            ResidentPlanGameInput game = Game(null, exclusions, fullRows * BlockBytes) with { PriorRows = rows, PriorBuiltAtFileTime = 1234 };
            var clock = System.Diagnostics.Stopwatch.StartNew();

            JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), _ => new ResidentPlanFileInfo(42, 16L << 30, 123, 456, 0), _ => [0, 0], _ => Layout(1)));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{label}: {clock.Elapsed.TotalMilliseconds:F0} ms");
            Assert.Equal(expectedBytes[label], set["bytes"]);
            AssertTheResidentServiceAccepts(set);
        }
    }

    [Fact]
    public void ScatteredPriorRangesAreTrimmedToTheFinalRangeLimitAndBytesMatchTheKeptRanges()
    {
        const string path = @"D:\game\scattered-prior.pak";
        const int candidates = 16_385;
        long fileLength = 2L * candidates * 4096;
        ResidentPlanGameInput game = Game(null, new Dictionary<string, string?> { [path] = null }, candidates * 4096L) with
        {
            PriorRows = [.. Enumerable.Range(0, candidates).Select(i => new TraceEvent(path, 2L * i * 4096, 4096))],
            PriorBuiltAtFileTime = 1234,
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game, minFileBytes: 0), _ => Info(fileLength), _ => [0, 0], _ => Layout(1)));

        List<object?> ranges = Assert.IsType<List<object?>>(set["ranges"]);
        Assert.Equal(16_384, ranges.Count);
        Assert.Equal(16_384L * 4096, set["bytes"]);
        Assert.DoesNotContain(ranges, row => Assert.IsType<long>(Assert.IsType<List<object?>>(row)[1]) == 2L * (candidates - 1) * 4096);
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void PriorRangesDoNotCountARejectedRangeTowardTheByteTotal()
    {
        const string partial = @"D:\game\partial.pak";
        const string next = @"D:\game\next.pak";
        ResidentPlanGameInput game = Game(null, new Dictionary<string, string?> { [partial] = null, [next] = null }, 4098) with
        {
            PriorRows = [new(partial, 0, 4097), new(next, 0, 4096)],
            PriorBuiltAtFileTime = 1234,
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game, minFileBytes: 0), path => new ResidentPlanFileInfo(42, path == partial ? 4097 : 8192, 123, 456, 0), _ => [0, 0], _ => Layout(1)));

        Assert.Equal(4098L, set["cap_bytes"]);
        Assert.Equal(4097L, set["bytes"]);
        Assert.Equal(
            [new object?[] { 0L, 0L, 4096L, 7L }, new object?[] { 0L, 4096L, 1L, 0L }],
            Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).ToArray()));
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void PriorRowsPastTheCapAreNeverLookedAtAndHeadsAreReadOnlyForFilesThatReachedTheCap()
    {
        string[] paths = [.. Enumerable.Range(0, 10).Select(i => $@"D:\game\f{i}.pak")];
        var exclusions = paths.ToDictionary(path => path, _ => (string?)null);
        ResidentPlanGameInput game = Game(null, exclusions, 2 * BlockBytes) with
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
        ResidentPlanGameInput game = Game(null, exclusions, 1L << 30) with
        {
            PriorRows = [.. Enumerable.Range(0, 10_000).Select(i => new TraceEvent(path, i * 2 * BlockBytes, BlockBytes))],
            PriorBuiltAtFileTime = 1234,
        };

        _ = Assert.Throws<OperationCanceledException>(() => ResidentPlanBuilder.Build(Input(game), _ => Info(16L << 30), _ => [0, 0], _ => Layout(1), cancelled: () => true));
    }

    private const string Written = @"D:\game\xpak_cache\cache1.xpakdata";

    // 게임이 쓰는 파일의 되풀이 블록 (유휴 전용 후보): 블록마다 (블록 번호, 플레이 수, 읽기 지연 합), 집합을 만들 때의 파일 ID 는 ReferenceOf(path).
    private static LoadPhaseSetFile WithIdleBlocks(LoadPhaseSetFile source, string path, params (long Block, int Plays, long LatencyUs)[] blocks) => source with
    {
        IdleBlocks = [.. blocks.Select(block => new LoadPhaseIdleBlock(path, block.Block, block.Plays, block.LatencyUs))],
        IdleFileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [path] = ReferenceOf(path) },
    };

    private static JObject IdleDocument(LoadPhaseSetFile source, IReadOnlyDictionary<string, string?>? idleExclusions, long capBytes = 64 * BlockBytes, Func<string, ResidentPlanFileInfo?>? info = null,
        Func<bool>? cancelled = null, Action<string>? onHead = null)
    {
        const string held = @"D:\game\a.pak";
        var exclusions = new Dictionary<string, string?> { [held] = null };
        ResidentPlanGameInput game = Game(source, exclusions, capBytes) with { IdleLiftExclusions = idleExclusions };
        return ResidentPlanBuilder.Build(Input(game), info ?? (path => Info(path, 32 * Mib)), path =>
        {
            onHead?.Invoke(path);
            return [0, 0];
        }, _ => Layout(1), cancelled: cancelled);
    }

    private static LoadPhaseSetFile SourceWithIdle(params (long Block, int Plays, long LatencyUs)[] blocks) =>
        WithIdleBlocks(SetOf([(@"D:\game\a.pak", 0L, 1.0), (@"D:\game\a.pak", 1L, 0.9)]), Written, blocks);

    private static Dictionary<string, string?> AllowIdle(params string[] paths) => paths.ToDictionary(path => path, _ => (string?)null, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void IdleOnlyIsLeftOutWithoutExclusionsAndNeverChangesTheFilesRangesOrBytesOfTheSet()
    {
        LoadPhaseSetFile source = SourceWithIdle((0, 3, 500), (1, 2, 100));
        JObject without = ExportedSet(IdleDocument(WithIdleBlocks(SetOf([(@"D:\game\a.pak", 0L, 1.0), (@"D:\game\a.pak", 1L, 0.9)]), Written), null));
        JObject off = ExportedSet(IdleDocument(source, null)); // 설정이 꺼져 있으면 호출자가 사유 목록을 주지 않음
        JObject on = ExportedSet(IdleDocument(source, AllowIdle(Written)));

        Assert.False(off.ContainsKey("idle_only"));
        Assert.True(on.ContainsKey("idle_only"));
        foreach (string key in new[] { "source", "plays", "cap_bytes", "bytes", "files", "ranges" })
        {
            Assert.Equal(PyJson.Dumps(without[key]), PyJson.Dumps(off[key])); // 항목이 없는 지시 파일과 같음
            Assert.Equal(PyJson.Dumps(without[key]), PyJson.Dumps(on[key])); // 켜져 있어도 기존 집합은 그대로
        }

        Assert.False(without.ContainsKey("match_ranges") || on.ContainsKey("match_ranges"));
        AssertTheResidentServiceAccepts(on);
    }

    [Fact]
    public void IdleOnlyCarriesTheCurrentFileStampAndTheRepeatedBlocksOrderedByFilePlacement()
    {
        // 블록 0·1·2 는 이어져 한 범위, 블록 9 는 떨어진 범위. 우선순위 (플레이 수, 지연 합) 는 범위 합침과 상관없이 선택에만 쓰임.
        LoadPhaseSetFile source = SourceWithIdle((9, 2, 10), (0, 4, 5), (1, 3, 5), (2, 3, 6));
        JObject set = ExportedSet(IdleDocument(source, AllowIdle(Written), info: path => path == Written ? new ResidentPlanFileInfo(ReferenceOf(path), 10 * Mib, 77, 134090208000000099, 0, 555) : Info(path, 32 * Mib)));
        JObject idle = Assert.IsType<JObject>(set["idle_only"]);
        AssertTheResidentServiceAccepts(set);

        JObject file = Assert.IsType<JObject>(Assert.Single(Assert.IsType<List<object?>>(idle["files"])));
        Assert.Equal(Written, file["path"]);
        Assert.Equal($"0x{ReferenceOf(Written):x16}", file["file_ref"]);
        Assert.Equal(10 * Mib, file["length"]);
        Assert.Equal(134090208000000099L, file["mtime_filetime"]);
        Assert.Equal(false, file["hold"]);
        Assert.Equal(555L, file["change_time_filetime"]); // 속성 전용 핸들에서 읽은 ChangeTime
        List<List<object?>> ranges = [.. Assert.IsType<List<object?>>(idle["ranges"]).Select(row => Assert.IsType<List<object?>>(row))];
        Assert.Equal([(0L, 0L, 3 * BlockBytes), (0L, 9 * BlockBytes, BlockBytes)], ranges.Select(range => (Assert.IsType<long>(range[0]), Assert.IsType<long>(range[1]), Assert.IsType<long>(range[2]))).OrderBy(range => range.Item2));
        Assert.All(ranges, range => Assert.Equal(3, range.Count)); // [파일 번호, 오프셋, 길이] (등급 없음)
    }

    [Fact]
    public void IdleOnlyKeepsToTheShareTheSetCapLeavesAndPicksMoreRepeatedBlocksFirst()
    {
        // 전체 상한 3 블록 중 기존 집합이 2 블록을 쓰므로 남는 몫은 1 블록: 되풀이가 가장 많은 블록이, 같으면 읽기 지연 합이 큰 블록이 들어감.
        LoadPhaseSetFile source = SourceWithIdle((4, 2, 999), (5, 3, 1), (6, 3, 50));
        JObject capped = ExportedSet(IdleDocument(source, AllowIdle(Written), capBytes: 3 * BlockBytes));
        AssertTheResidentServiceAccepts(capped);
        JObject idle = Assert.IsType<JObject>(capped["idle_only"]);
        List<List<object?>> ranges = [.. Assert.IsType<List<object?>>(idle["ranges"]).Select(row => Assert.IsType<List<object?>>(row))];
        Assert.Equal([(6 * BlockBytes, BlockBytes)], ranges.Select(range => (Assert.IsType<long>(range[1]), Assert.IsType<long>(range[2]))));

        // 남는 몫이 없으면 항목이 없음
        Assert.False(ExportedSet(IdleDocument(source, AllowIdle(Written), capBytes: 2 * BlockBytes)).ContainsKey("idle_only"));
    }

    [Fact]
    public void IdleOnlyDropsFilesThatAreNotAllowedChangedIdentityPartOfTheSetOrUnsafeToLift()
    {
        const string a = @"D:\game\a.pak";
        LoadPhaseSetFile source = SourceWithIdle((0, 2, 1));
        Assert.False(ExportedSet(IdleDocument(source, new Dictionary<string, string?>())).ContainsKey("idle_only")); // 목록에 없음
        Assert.False(ExportedSet(IdleDocument(source, new Dictionary<string, string?> { [Written] = "replaced through a temporary file" })).ContainsKey("idle_only")); // 뺄 사유
        Assert.False(ExportedSet(IdleDocument(source, AllowIdle(Written), info: path => path == Written ? new ResidentPlanFileInfo(ReferenceOf(path) + 1, 10 * Mib, 1, 2, 0) : Info(path, 32 * Mib))).ContainsKey("idle_only")); // 파일이 새로 만들어짐
        Assert.False(ExportedSet(IdleDocument(source, AllowIdle(Written), info: path => path == Written ? new ResidentPlanFileInfo(ReferenceOf(path), 10 * Mib, 1, 2, 0x800) : Info(path, 32 * Mib))).ContainsKey("idle_only")); // 압축
        Assert.False(ExportedSet(IdleDocument(source, AllowIdle(Written), info: path => path == Written ? new ResidentPlanFileInfo(ReferenceOf(path), 10 * Mib, 1, 2, 0x200) : Info(path, 32 * Mib))).ContainsKey("idle_only")); // 스파스
        Assert.False(ExportedSet(IdleDocument(source, AllowIdle(Written), info: path => path == Written ? null : Info(path, 32 * Mib))).ContainsKey("idle_only")); // 파일을 조회할 수 없음

        // 기존 집합에 든 파일 (같은 경로) 은 항목에 넣지 않음
        LoadPhaseSetFile overlapping = WithIdleBlocks(SetOf([(a, 0L, 1.0)]), a, (5, 3, 1));
        Assert.False(ExportedSet(IdleDocument(overlapping, AllowIdle(a))).ContainsKey("idle_only"));
        Assert.True(ExportedSet(IdleDocument(overlapping, AllowIdle(a))).ContainsKey("files"));
    }

    [Fact]
    public void IdleOnlyNeverReadsTheDataOfAFileAndHasNoChangeTimeFieldWhenItCouldNotBeRead()
    {
        var headReads = new List<string>();
        JObject set = ExportedSet(IdleDocument(SourceWithIdle((0, 3, 1)), AllowIdle(Written), onHead: headReads.Add));
        JObject file = Assert.IsType<JObject>(Assert.Single(Assert.IsType<List<object?>>(Assert.IsType<JObject>(set["idle_only"])["files"])));

        Assert.DoesNotContain(Written, headReads); // 유휴 전용 후보는 실행 이미지 판정용 2바이트도 읽지 않음
        Assert.False(file.ContainsKey("change_time_filetime")); // ChangeTime 을 읽지 못한 파일 정보에는 필드를 적지 않음 (상주 서비스는 ID·길이·수정 시각만 대조)
    }

    [Fact]
    public void IdleOnlyCountsTheRangesAfterNeighbouringBlocksAreJoined()
    {
        // 이어진 블록 20,000 개는 한 범위로 합쳐지므로 범위 수 한도 (16,384 - 기존 범위) 에 걸리지 않고 모두 들어감
        LoadPhaseSetFile source = SourceWithIdle([.. Enumerable.Range(100, 20_000).Select(block => ((long)block, 2, 1L))]);
        JObject set = ExportedSet(IdleDocument(source, AllowIdle(Written), capBytes: 40_000 * BlockBytes, info: path => path == Written ? new ResidentPlanFileInfo(ReferenceOf(path), 4L << 30, 77, 1, 0) : Info(path, 32 * Mib)));

        JObject idle = Assert.IsType<JObject>(set["idle_only"]);
        List<object?> ranges = Assert.IsType<List<object?>>(idle["ranges"]);
        Assert.Equal([0L, 100 * BlockBytes, 16_384 * BlockBytes], Assert.IsType<List<object?>>(Assert.Single(ranges))); // 크기 상한 1 GiB 까지 한 범위
        AssertTheResidentServiceAccepts(set);
    }

    [Fact]
    public void IdleOnlyIsEmptyWhileARegisteredGameRunsAndTheSetItselfIsUnchanged()
    {
        LoadPhaseSetFile source = SourceWithIdle((0, 3, 1));
        JObject running = ExportedSet(IdleDocument(source, AllowIdle(Written), cancelled: () => true));
        Assert.False(running.ContainsKey("idle_only"));
        Assert.Equal(PyJson.Dumps(ExportedSet(IdleDocument(source, null))["ranges"]), PyJson.Dumps(running["ranges"]));
    }

    [Fact]
    public void WaitRankedBlocksFillInScoreOrderWithoutAFirstLoadKeyAndLeaveOutTheMatchRanges()
    {
        const string path = @"D:\game.pak";
        var files = new Dictionary<string, LoadRefillFileStat> { [path] = new(32 * Mib, 123) };
        var source = new LoadPhaseSetFile(BuiltAt, files, [], 3, MatchPlays: 2, MatchBlocks: [new LoadPhaseMatchBlock(path, 20, 2, 1)],
            WaitRanked: [new LoadPhaseCandidate(path, 7, 900), new LoadPhaseCandidate(path, 3, 500), new LoadPhaseCandidate(path, 4, 100)]);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(Game(source, new Dictionary<string, string?> { [path] = null }, 8 * BlockBytes)), _ => Info(path, 32 * Mib), _ => [0, 0], _ => Layout(1)));

        Assert.Equal("load_phases", set["source"]);
        Assert.False(set.ContainsKey("match_ranges")); // 경기 중 읽기도 순위의 점수에 이미 들어 있음
        Assert.Equal(3 * BlockBytes, set["bytes"]);
        List<List<object?>> ranges = [.. Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row))];
        Assert.Equal([(3L, 2 * BlockBytes), (7L, BlockBytes)], ranges.Select(range => ((long)range[1]! / BlockBytes, (long)range[2]!))); // 블록 3 과 4 는 이어져 한 범위
        Assert.Equal([(long)LoadPhaseWaitRank.TopGrade], ranges.Select(range => (long)range[3]!).Distinct());
        AssertTheResidentServiceAccepts(set);
    }

    private const string Image = @"D:\game\image.pak";
    private const string Data = @"D:\game\data.pak";

    // 대기 시간 순위의 저장 후보: image.pak 의 블록 0..3 이 가장 높은 점수이고 (실행 이미지라 검사에서 빠짐), 그 뒤에 data.pak 의 블록 0..1.
    private static LoadPhaseSetFile WaitSet(params LoadPhaseKeySet[] keys) => new(BuiltAt,
        new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [Image] = new(32 * Mib, 123), [Data] = new(32 * Mib, 123) }, keys, 3,
        WaitRanked: [.. Enumerable.Range(0, 4).Select(block => new LoadPhaseCandidate(Image, block, 900 - block)), new LoadPhaseCandidate(Data, 0, 50), new LoadPhaseCandidate(Data, 1, 40)])
    {
        WaitSummary = new LoadPhaseWaitSummary(2, 6, 6, 3500, 4000),
    };

    private static JObject BuildWait(LoadPhaseSetFile source, long capBytes, List<LoadPhaseWaitFinal> finals, IReadOnlyList<TraceEvent>? prior = null)
    {
        var exclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Image] = null, [Data] = null, [@"D:\game\keyed.pak"] = null, [@"D:\game\prior.pak"] = null };
        ResidentPlanGameInput game = Game(source, exclusions, capBytes) with { PriorRows = prior, PriorBuiltAtFileTime = prior is null ? null : 55, OnWaitFinal = finals.Add };
        return ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, 32 * Mib), path => path == Image ? [(byte)'M', (byte)'Z'] : [0, 0], _ => Layout(1)));
    }

    [Fact]
    public void CandidatesThatFailTheFinalChecksAreReplacedByTheNextOnesUpToTheCap()
    {
        var finals = new List<LoadPhaseWaitFinal>();

        JObject set = BuildWait(WaitSet(), 2 * BlockBytes, finals);

        Assert.Equal(2 * BlockBytes, set["bytes"]); // 점수가 높은 실행 이미지 네 블록이 빠져도 data.pak 두 블록으로 상한을 채움
        Assert.Equal([(Data, 2 * BlockBytes)], Spans(set).Select(span => (span.Path, span.Bytes)));
        LoadPhaseWaitFinal final = Assert.Single(finals);
        Assert.Equal((6L, 2L, 2 * BlockBytes, 90d, 4000d, false), (final.StoredBlocks, final.Blocks, final.Bytes, final.ScoreUs, final.TotalScoreUs, final.FellBack));
        AssertTheResidentServiceAccepts(set);
    }

    // 한 칸씩 띄운 블록 (0, 2, 4, ...) 을 count 개 고른 대기 시간 순위: 이웃 블록이 없어 블록마다 범위 하나가 되고 틈은 모두 블록 하나
    private static List<List<long>> WaitRangesOfSparseBlocks(int count, long capBytes)
    {
        const long length = 3L << 30;
        var files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [Data] = new(length, 123) };
        var source = new LoadPhaseSetFile(BuiltAt, files, [], 3, WaitRanked: [.. Enumerable.Range(0, count).Select(i => new LoadPhaseCandidate(Data, 2L * i, count - i))]);
        ResidentPlanGameInput game = Game(source, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Data] = null }, capBytes);

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, length), _ => [0, 0], _ => Layout(1)));

        AssertTheResidentServiceAccepts(set);
        return [.. Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).Select(cell => (long)cell!).ToList())];
    }

    private const long SparseLength = 3L << 30;
    private const int SparseCount = 16500;

    private static LoadPhaseSetFile SparseWaitSet(params LoadPhaseCandidate[] extra) => new(BuiltAt,
        new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [Data] = new(SparseLength, 123), [Image] = new(32 * Mib, 123) }, [], 3,
        WaitRanked: [.. Enumerable.Range(0, SparseCount).Select(i => new LoadPhaseCandidate(Data, 2L * i, SparseCount - i + 10)), .. extra]);

    [Fact]
    public void WhenOnlyTheKeepMappedCapIsPassedOnlyRangesOfFilesThatKeepTheMappingAreDropped()
    {
        // image.pak (예열 전용) 의 범위는 점수가 가장 낮아도 남고, 매핑을 유지하는 data.pak 의 범위가 점수 순으로 빠짐
        LoadPhaseCandidate[] lifted = [.. Enumerable.Range(0, 100).Select(i => new LoadPhaseCandidate(Image, 2L * i, 1))];
        ResidentPlanGameInput plain = Game(SparseWaitSet(lifted), new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Data] = null, [Image] = null }, SparseCount * BlockBytes);
        ResidentPlanGameInput game = plain with { TotalCapBytes = 4L << 30, LiftOnlyPaths = new HashSet<string>([Image], StringComparer.OrdinalIgnoreCase) };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, path == Data ? SparseLength : 32 * Mib), _ => [0, 0], _ => Layout(1)));

        AssertTheResidentServiceAccepts(set);
        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        long dataFile = files.FindIndex(file => file["path"] is Data);
        long imageFile = files.FindIndex(file => file["path"] is Image);
        List<List<long>> ranges = [.. Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row).Select(cell => (long)cell!).ToList())];
        Assert.Equal(100, ranges.Count(range => range[0] == imageFile));
        Assert.True(ranges.Count <= 16384 && ranges.Where(range => range[0] == dataFile).Sum(range => range[2]) <= SparseCount * BlockBytes);
    }

    [Fact]
    public void TheFinalLogNumbersCountOnlyTheBlocksLeftInTheFinalRangesAndShowTheFilledGapBytesSeparately()
    {
        var finals = new List<LoadPhaseWaitFinal>();
        ResidentPlanGameInput game = Game(SparseWaitSet(), new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Data] = null }, SparseCount * BlockBytes) with { OnWaitFinal = finals.Add };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, SparseLength), _ => [0, 0], _ => Layout(1)));

        LoadPhaseWaitFinal final = Assert.Single(finals);
        Assert.True(final.Blocks < SparseCount); // 틈을 메워 바이트 상한을 넘어서 점수가 낮은 범위가 빠짐
        Assert.Equal(final.Bytes, final.Blocks * BlockBytes + final.FilledGapBytes); // 최종 바이트는 남은 블록과 메운 틈의 합
        Assert.Equal(set["bytes"], final.Bytes);
        Assert.True(final.FilledGapBytes > 0 && final.Bytes <= SparseCount * BlockBytes);
    }

    [Fact]
    public void AFileThatLostAllItsRangesToTheTrimmingStaysAvailableToIdleOnly()
    {
        // data.pak 를 합치면 매핑을 유지하는 상한을 넘어 점수가 가장 낮은 image.pak 의 한 블록이 먼저 빠짐: 그 파일은 idle_only 에 들 수 있어야 함
        LoadPhaseSetFile source = SparseWaitSet(new LoadPhaseCandidate(Image, 0, 1)) with
        {
            IdleBlocks = [new LoadPhaseIdleBlock(Image, 3, 2, 100)],
            IdleFileReferences = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [Image] = ReferenceOf(Image) },
        };
        ResidentPlanGameInput game = Game(source, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Data] = null, [Image] = null }, (SparseCount + 1) * BlockBytes)
            with
        {
            TotalCapBytes = 4L << 30,
            IdleLiftExclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Image] = null },
        };

        JObject set = ExportedSet(ResidentPlanBuilder.Build(Input(game), path => Info(path, path == Data ? SparseLength : 32 * Mib), _ => [0, 0], _ => Layout(1)));

        List<string> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => (string)Assert.IsType<JObject>(row)["path"]!)];
        Assert.DoesNotContain(Image, files); // 일반 범위에서는 빠짐
        JObject idle = Assert.IsType<JObject>(set["idle_only"]);
        Assert.Equal(Image, Assert.IsType<JObject>(Assert.Single(Assert.IsType<List<object?>>(idle["files"])))["path"]);
    }

    private static ResidentPlanFileInfo WithChangeTime(string path, long changeTimeFileTime) => Info(path, 32 * Mib) with { ChangeTimeFileTime = changeTimeFileTime };

    [Fact]
    public void AFileKeptDespiteAStaleMarkNeedsTheSavedIdAndChangeTimeBothAndEqualToTheValuesJustRead()
    {
        const long fileTime = 134090208000000555;
        long ticks = DateTime.FromFileTimeUtc(fileTime).Ticks;
        LoadPhaseSetFile Source(bool withId, bool withChangeTime) => new LoadPhaseSetFile(BuiltAt,
            new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [Data] = new(32 * Mib, 123) }, [], 3, WaitRanked: [new LoadPhaseCandidate(Data, 1, 900)],
            FileReferences: withId ? new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase) { [Data] = ReferenceOf(Data) } : null,
            ChangeTimes: withChangeTime ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [Data] = ticks } : null);
        bool Kept(LoadPhaseSetFile source, long currentChangeTime, bool stale = true)
        {
            ResidentPlanGameInput plain = Game(source, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Data] = null }, 8 * BlockBytes);
            ResidentPlanGameInput game = plain with { StaleMarkedPaths = stale ? new HashSet<string>([Data], StringComparer.OrdinalIgnoreCase) : null };
            JObject game0 = Assert.IsType<JObject>(Assert.IsType<List<object?>>(ResidentPlanBuilder.Build(Input(game), path => WithChangeTime(path, currentChangeTime), _ => [0, 0], _ => Layout(1))["games"])[0]);
            return game0["set"] is not null;
        }

        Assert.True(Kept(Source(true, true), fileTime));
        Assert.False(Kept(Source(true, true), fileTime + 1)); // 같은 크기·수정 시각으로 덮어써 ChangeTime 만 바뀜
        Assert.False(Kept(Source(true, false), fileTime)); // 저장한 ChangeTime 이 없는 옛 목록
        Assert.False(Kept(Source(false, true), fileTime)); // 저장한 파일 ID 가 없는 옛 목록
        Assert.True(Kept(Source(false, false), fileTime + 1, stale: false)); // 낡은 표시와 상관없는 파일은 지금까지와 같음
    }

    [Fact]
    public void OverTheRangeLimitTheSmallGapsAreFilledWithinTheByteCapAndInsideTheLimitNothingChanges()
    {
        const int count = 16500;

        List<List<long>> inside = WaitRangesOfSparseBlocks(100, 2L << 30);
        List<List<long>> filled = WaitRangesOfSparseBlocks(count, 2L << 30);
        List<List<long>> trimmed = WaitRangesOfSparseBlocks(count, count * BlockBytes);

        Assert.Equal(100, inside.Count); // 상한 안: 틈을 메우지 않음
        Assert.All(inside, range => Assert.Equal((BlockBytes, (long)LoadPhaseWaitRank.TopGrade), (range[2], range[3])));
        Assert.Equal(16384, filled.Count);
        Assert.Equal(count + (count - 16384), filled.Sum(range => range[2]) / BlockBytes); // 합친 쌍마다 틈의 블록 하나가 더해짐
        Assert.All(Enumerable.Range(0, count), i => Assert.Contains(filled, range => range[1] <= 2L * i * BlockBytes && 2L * i * BlockBytes < range[1] + range[2])); // 고른 블록은 모두 범위 안에 있음
        Assert.True(trimmed.Count <= 16384 && trimmed.Sum(range => range[2]) <= count * BlockBytes); // 틈을 메워 바이트 상한을 넘으면 점수가 낮은 범위부터 뺌
        Assert.True(trimmed.Sum(range => range[2]) > 0.99 * count * BlockBytes);
    }

    [Fact]
    public void WaitRankedCandidatesUseTheirOwnExclusionsAndWithoutThemTheOriginalExclusionsApply()
    {
        var original = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Image] = null, [Data] = VolatileFiles.LegacyChangedReason };
        var waitOnly = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Image] = null, [Data] = null }; // 낡은 변경 표시만 있는 파일은 대기 시간 순위에서만 빼지 않음
        ResidentPlanGameInput game = Game(WaitSet(), original, 4 * BlockBytes);
        JObject Build(ResidentPlanGameInput input) => ResidentPlanBuilder.Build(Input(input), path => Info(path, 32 * Mib), path => path == Image ? [(byte)'M', (byte)'Z'] : [0, 0], _ => Layout(1));

        JObject with = ExportedSet(Build(game with { WaitRankedExclusions = waitOnly }));
        JObject without = Assert.IsType<JObject>(Assert.IsType<List<object?>>(Build(game)["games"])[0]);

        Assert.Equal([(Data, 2 * BlockBytes)], Spans(with).Select(span => (span.Path, span.Bytes)));
        Assert.Null(without["set"]); // 따로 주지 않으면 원래 제외 사유가 그대로 적용됨
    }

    [Fact]
    public void WhenNoCandidateSurvivesTheEarlierRangesAreUsed()
    {
        LoadPhaseSetFile onlyImage = WaitSet() with
        {
            WaitRanked = [new LoadPhaseCandidate(Image, 0, 900), new LoadPhaseCandidate(Image, 1, 800)],
        };
        const string keyed = @"D:\game\keyed.pak";
        LoadPhaseSetFile withKey = onlyImage with
        {
            Files = new Dictionary<string, LoadRefillFileStat>(StringComparer.OrdinalIgnoreCase) { [Image] = new(32 * Mib, 123), [keyed] = new(32 * Mib, 123) },
            Keys = [new LoadPhaseKeySet("1:game.exe", [(keyed, 5L, 0.9, 1d)], [], 3)],
        };
        var keyedFinals = new List<LoadPhaseWaitFinal>();
        var priorFinals = new List<LoadPhaseWaitFinal>();

        JObject firstLoad = BuildWait(withKey, 4 * BlockBytes, keyedFinals); // 첫 로딩 키가 있으면 그 범위
        JObject prior = BuildWait(onlyImage with { WaitSummary = null }, 4 * BlockBytes, priorFinals, [new TraceEvent(@"D:\game\prior.pak", 0, BlockBytes)]); // 키가 없으면 기존 예열 범위

        Assert.Equal("load_phases", firstLoad["source"]);
        Assert.Equal([(keyed, BlockBytes)], Spans(firstLoad).Select(span => (span.Path, span.Bytes)));
        Assert.True(Assert.Single(keyedFinals).FellBack);
        Assert.Equal("prior_ranges", prior["source"]);
        Assert.True(Assert.Single(priorFinals).FellBack);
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
        int rangeCount = 0;
        foreach (object? row in Assert.IsType<List<object?>>(set["ranges"]))
        {
            rangeCount++;
            List<object?> range = Assert.IsType<List<object?>>(row);
            long file = Assert.IsType<long>(range[0]);
            long offset = Assert.IsType<long>(range[1]);
            long length = Assert.IsType<long>(range[2]);
            Assert.Equal(0, offset % 4096);
            Assert.True(length > 0);
            Assert.InRange(Assert.IsType<long>(range[3]), 0L, 7L);
            Assert.True(offset + length <= Assert.IsType<long>(files[(int)file]["length"]), $"range [{file}, {offset}, {length}] is outside the file");
            if (!spans.TryGetValue(file, out List<(long Start, long End)>? list))
            {
                spans[file] = list = [];
            }

            list.Add((offset, offset + length));
            total += length;
        }

        Assert.Equal(total, Assert.IsType<long>(set["bytes"]));
        Assert.Equal(files.Count, files.Select(file => file["file_ref"]).Distinct().Count()); // 같은 파일은 files[] 에 한 번만 (rust plan.rs: 같은 file_ref 가 둘이면 경기 범위를 버림)
        long matchTotal = 0;
        int matchCount = 0;
        long previousFile = -1;
        long previousEnd = -1;
        if (set.TryGetValue("match_ranges", out object? matchValue) && matchValue is List<object?> matchRows)
        {
            foreach (object? row in matchRows)
            {
                matchCount++;
                List<object?> range = Assert.IsType<List<object?>>(row);
                long file = Assert.IsType<long>(range[0]);
                long offset = Assert.IsType<long>(range[1]);
                long length = Assert.IsType<long>(range[2]);
                Assert.InRange(file, 0L, files.Count - 1L);
                Assert.Equal(0, offset % 4096);
                Assert.True(length > 0);
                Assert.InRange(Assert.IsType<long>(range[3]), 0L, 7L);
                Assert.True(offset + length <= Assert.IsType<long>(files[(int)file]["length"]), $"match range [{file}, {offset}, {length}] is outside the file");
                Assert.True(file > previousFile || file == previousFile && offset >= previousEnd, "match ranges are not sorted by file and offset");
                previousFile = file;
                previousEnd = offset + length;
                if (!spans.TryGetValue(file, out List<(long Start, long End)>? list))
                {
                    spans[file] = list = [];
                }

                list.Add((offset, offset + length));
                matchTotal += length;
            }
        }

        int idleCount = 0;
        long idleTotal = 0;
        if (set.TryGetValue("idle_only", out object? idleValue)) // rust plan.rs convert_idle_only 의 검사: 기존 파일과 겹치지 않고, 정렬·길이·겹침, 전체 상한과 범위 수 상한
        {
            JObject idle = Assert.IsType<JObject>(idleValue);
            List<JObject> idleFiles = [.. Assert.IsType<List<object?>>(idle["files"]).Select(row => Assert.IsType<JObject>(row))];
            Assert.All(idleFiles, file =>
            {
                Assert.DoesNotContain(files, other => string.Equals((string)other["path"]!, (string)file["path"]!, StringComparison.OrdinalIgnoreCase) || other["file_ref"]!.Equals(file["file_ref"]));
                Assert.Equal(false, file["hold"]);
            });
            Assert.Equal(idleFiles.Count, idleFiles.Select(file => file["file_ref"]).Distinct().Count());
            var idleSpans = new List<(long File, long Start, long End)>();
            foreach (object? row in Assert.IsType<List<object?>>(idle["ranges"]))
            {
                idleCount++;
                List<object?> range = Assert.IsType<List<object?>>(row);
                Assert.Equal(3, range.Count); // 등급 없음
                long file = Assert.IsType<long>(range[0]);
                long offset = Assert.IsType<long>(range[1]);
                long length = Assert.IsType<long>(range[2]);
                Assert.Equal(0, offset % 4096);
                Assert.True(length > 0 && offset + length <= Assert.IsType<long>(idleFiles[(int)file]["length"]));
                idleSpans.Add((file, offset, offset + length));
                idleTotal += length;
            }

            idleSpans.Sort();
            for (int i = 1; i < idleSpans.Count; i++)
            {
                Assert.True(idleSpans[i - 1].File != idleSpans[i].File || idleSpans[i - 1].End <= idleSpans[i].Start, "idle_only ranges overlap inside a file");
            }
        }

        Assert.InRange(rangeCount + matchCount + idleCount, 1, 16_384);
        Assert.True(total + matchTotal + idleTotal <= Assert.IsType<long>(set["cap_bytes"]));
        foreach (List<(long Start, long End)> list in spans.Values)
        {
            list.Sort();
            for (int i = 1; i < list.Count; i++)
            {
                Assert.True(list[i - 1].End <= list[i].Start, "ranges overlap inside a file");
            }
        }
    }

    private static ResidentPlanInput Input(ResidentPlanGameInput game, long minFileBytes = 16 * Mib) => new(2, "test", 111, 222, new ResidentPlanConfigStamp(8, 9), [game], minFileBytes, 4096);

    // capBytes 는 쥐는 몫과 전체 상한 둘 다에 쓰고, 둘을 다르게 하는 시험은 with 로 TotalCapBytes 를 바꿉니다.
    private static ResidentPlanGameInput Game(LoadPhaseSetFile? source, IReadOnlyDictionary<string, string?> exclusions, long capBytes) =>
        new("Test Game", ["game.exe"], ["launcher.exe"], ["update.exe"], @"D:\game", [@"D:\game"], "D:", [1], null, null, null, true, source, exclusions, capBytes, capBytes);

    // 구간 하나 (1:game.exe) 의 집합: 블록마다 (경로, 블록 번호, 점수), 파일은 모두 size 바이트·수정 시각 틱 123 으로 저장됨.
    private static LoadPhaseSetFile SetOf(IEnumerable<(string Path, long Block, double Score)> blocks, long size = 32 * Mib)
    {
        (string Path, long Block, double Score)[] list = [.. blocks];
        return SetOf(list.Select(b => b.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(path => path, _ => new LoadRefillFileStat(size, 123), StringComparer.OrdinalIgnoreCase), list);
    }

    private static LoadPhaseSetFile SetOf(Dictionary<string, LoadRefillFileStat> saved, IEnumerable<(string Path, long Block, double Score)> blocks) => new(BuiltAt,
        new Dictionary<string, LoadRefillFileStat>(saved, StringComparer.OrdinalIgnoreCase),
        [new LoadPhaseKeySet("1:game.exe", [.. blocks.Select((b, i) => (b.Path, b.Block, b.Score, (double)i))], [], 3)], 5);

    // 파일별 (경로, 범위 길이의 합, hold)
    private static IEnumerable<(string Path, long Bytes, bool Hold)> Spans(JObject set)
    {
        List<JObject> files = [.. Assert.IsType<List<object?>>(set["files"]).Select(row => Assert.IsType<JObject>(row))];
        return Assert.IsType<List<object?>>(set["ranges"]).Select(row => Assert.IsType<List<object?>>(row))
            .GroupBy(range => (int)Assert.IsType<long>(range[0]))
            .Select(group => ((string)files[group.Key]["path"]!, group.Sum(range => (long)range[2]!), (bool)files[group.Key]["hold"]!));
    }

    private static ResidentPlanFileInfo Info(long length) => new(42, length, 123, 134090208000000000, 0);

    // 파일마다 다른 파일 ID: 같은 ID 의 경로는 같은 파일 (하드 링크) 로 합쳐지므로 경로가 여럿인 시험은 이것을 씁니다.
    private static ResidentPlanFileInfo Info(string path, long length) => new(ReferenceOf(path), length, 123, 134090208000000000, 0);

    private static ulong ReferenceOf(string path) => 1000UL + (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path);

    private static FileLayoutInfo Layout(long lcn) => new([new Extent(0, lcn, 8192)], 4096);
}
