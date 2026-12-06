using System.ComponentModel;
using System.Text;
using AsterCache.Core.Json;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class ResidentPlanExporterTests
{
    private static readonly GameSettings Game = Games.Make("exporter", "exporter-game.exe");

    private static (IReadOnlyList<(int Pid, string Exe)>, bool) Snapshot(bool complete, params string[] exes) => ([.. exes.Select((exe, i) => (i + 1, exe))], complete);

    [Fact]
    public void AnIncompleteProcessListCountsAsAGameRunningAndACompleteOneIsReadAsIs()
    {
        Assert.True(ResidentPlanExporter.AnyGameRunning([Game], Snapshot(false)));
        Assert.True(ResidentPlanExporter.AnyGameRunning([Game], Snapshot(true, "EXPORTER-GAME.EXE")));
        Assert.False(ResidentPlanExporter.AnyGameRunning([Game], Snapshot(true, "other.exe")));
    }

    [Fact]
    public void AFailedProcessListOnlyStampsAndNeverRebuildsTheWholePlan()
    {
        using var dir = new TempDir();
        var settings = new AsterSettings(1000, [Game]);
        var exporter = new ResidentPlanExporter(dir.Path, dir.Combine("config.json"), () => settings, new ListLog(),
            () => throw new Win32Exception(5));

        exporter.Rebuild();

        Assert.False(File.Exists(dir.Combine("resident_plan.json"))); // 새로 만들었다면 파일이 생겼을 것
    }

    private static readonly (IReadOnlyList<(int Pid, string Exe)>, bool) Idle = Snapshot(true);
    private static readonly (IReadOnlyList<(int Pid, string Exe)>, bool) Running = Snapshot(true, "exporter-game.exe");

    // 임시 폴더 아래 원점을 둔 게임: 전체 생성이 실제 D: 드라이브 조회에 기대지 않게 함.
    private static AsterSettings SettingsIn(TempDir dir) => new(1000, [Game with { OriginRoot = dir.Path, AllowedRoots = [dir.Path] }]);

    [Fact]
    public void AGameStartingWhileThePlanIsBuiltDropsTheBuildAndTheKeptRequestPublishesAfterTheGameEnds()
    {
        using var dir = new TempDir();
        AsterSettings settings = SettingsIn(dir);
        int calls = 0;
        bool gameUp = false;
        var exporter = new ResidentPlanExporter(dir.Path, dir.Combine("config.json"), () => settings, new ListLog(),
            () => ++calls == 1 ? Idle : gameUp ? Running : Idle);
        gameUp = true; // 첫 확인은 비어 있고 게임별 조회 직전의 확인부터 게임이 떠 있음

        exporter.Rebuild();

        Assert.False(File.Exists(dir.Combine("resident_plan.json"))); // 게시하지 않음
        Assert.True(exporter.Pending);

        gameUp = false;
        exporter.RetryPending(); // 게임이 모두 끝난 첫 틱

        Assert.True(File.Exists(dir.Combine("resident_plan.json")));
        Assert.False(exporter.Pending);
        Assert.False(File.Exists(dir.Combine("resident_plan.json.tmp")));
    }

    [Fact]
    public void ThePeriodicStampRetriesAPendingRebuildAndAStartWithAGameRunningStaysPendingWithoutAFile()
    {
        using var dir = new TempDir();
        AsterSettings settings = SettingsIn(dir);
        bool gameUp = true;
        var exporter = new ResidentPlanExporter(dir.Path, dir.Combine("config.json"), () => settings, new ListLog(), () => gameUp ? Running : Idle);

        exporter.Rebuild(); // 서비스 시작 때 문서가 없고 게임이 실행 중

        Assert.True(exporter.Pending);
        Assert.False(File.Exists(dir.Combine("resident_plan.json")));

        gameUp = false;
        exporter.Stamp(); // 10분 차례

        Assert.False(exporter.Pending);
        Assert.True(File.Exists(dir.Combine("resident_plan.json")));
    }

    [Fact]
    public void AConfigFileChangedWhileTheSettingsAreReadIsNotPublishedAndStaysPending()
    {
        using var dir = new TempDir();
        string config = dir.Combine("config.json");
        File.WriteAllText(config, "{}");
        AsterSettings settings = SettingsIn(dir);
        bool changeConfig = true;
        var exporter = new ResidentPlanExporter(dir.Path, config, () =>
        {
            if (changeConfig)
            {
                File.WriteAllText(config, "{\"changed\": true}"); // 설정을 읽는 사이에 바뀜: 길이가 달라짐
            }

            return settings;
        }, new ListLog(), () => Idle);

        exporter.Rebuild();

        Assert.False(File.Exists(dir.Combine("resident_plan.json")));
        Assert.True(exporter.Pending);

        changeConfig = false;
        exporter.RetryPending();

        Assert.False(exporter.Pending);
        JObject document = Assert.IsType<JObject>(JsonRead.ReadFile(dir.Combine("resident_plan.json")));
        JObject stamp = Assert.IsType<JObject>(document["config_stamp"]);
        Assert.Equal(new FileInfo(config).Length, stamp["length"]);
    }

    [Fact]
    public void FileLookupsStopOnceAGameIsRunning()
    {
        using var dir = new TempDir();
        string file = dir.Combine("a.bin");
        File.WriteAllBytes(file, new byte[16]);
        bool gameUp = false;
        var queries = new ResidentFileQueries { Abort = () => gameUp };

        _ = queries.Info(file);
        gameUp = true;

        _ = Assert.Throws<PlanAbortedException>(() => queries.Info(file));
    }

    [Fact]
    public void BatchFileLookupStopsBeforeReadingWhenAGameIsRunning()
    {
        using var dir = new TempDir();
        string file = dir.Combine("a.bin");
        File.WriteAllBytes(file, new byte[16]);
        var queries = new ResidentFileQueries { Abort = static () => true };

        _ = Assert.Throws<PlanAbortedException>(() => queries.BeginBatch().Info(file));
    }

    [Fact]
    public void InfoIsReadWithoutTheContentAndTheHeadAndLayoutAreReadOnlyWhenAsked()
    {
        using var dir = new TempDir();
        string file = dir.Combine("a.bin");
        byte[] content = new byte[1 << 16]; // 파일 안에 들어가는 작은 파일은 배치(extent)가 없음
        content[0] = (byte)'M';
        content[1] = (byte)'Z';
        File.WriteAllBytes(file, content);
        bool gameUp = false;
        var queries = new ResidentFileQueries { Abort = () => gameUp };
        ResidentFileQueries.Batch batch = queries.BeginBatch();

        ResidentPlanFileInfo info = Assert.IsType<ResidentPlanFileInfo>(batch.Info(file));
        Assert.Equal(content.Length, info.Length);
        Assert.NotEqual(0UL, info.FileReference);
        Assert.Equal([(byte)'M', (byte)'Z'], batch.Head(file)!);
        Assert.NotNull(batch.Layout(file));

        gameUp = true; // 이미 읽은 파일은 묶음 안에서 다시 조회하지 않지만, 새 파일의 내용은 게임이 뜬 뒤에는 읽지 않음
        string other = dir.Combine("b.bin");
        File.WriteAllBytes(other, [0, 0, 0]);
        _ = Assert.Throws<PlanAbortedException>(() => batch.Head(other));
    }

    private static JObject PlanWithSets(params (string Name, long? LastPlay)[] games) => new()
    {
        { "format", "astercache-resident-plan" },
        { "games", games.Select(g => (object?)new JObject
            {
                { "name", g.Name },
                { "last_play_end_filetime", g.LastPlay },
                { "allow", new JObject { { "idle_warm", true }, { "start_touch", true }, { "hold", true }, { "trace", true } } },
                { "allow_reasons", new JObject { { "idle_warm", "ok" }, { "start_touch", "ok" }, { "hold", "ok" }, { "trace", "ok" } } },
                { "set", new JObject { { "files", new string('x', 1000) } } },
            }).ToList() },
    };

    [Fact]
    public void AnOversizedPlanDropsTheSetOfTheGameWithTheOldestLastPlayFirstAndKeepsEveryGame()
    {
        JObject plan = PlanWithSets(("recent", 300), ("never", null), ("older", 100));
        int full = ResidentPlanExporter.FitToLimit(plan, long.MaxValue).Length;

        byte[] bytes = ResidentPlanExporter.FitToLimit(plan, full - 500); // 세트 하나(1,000자)를 비우면 한도 안

        Assert.True(bytes.Length <= full - 500);
        Assert.DoesNotContain((byte)10, bytes); // 들여쓰기 없음 (줄바꿈 바이트가 없어야 함)
        List<object?> games = Assert.IsType<List<object?>>(plan["games"]);
        Assert.Equal(3, games.Count);
        JObject never = Assert.IsType<JObject>(games[1]);
        Assert.Null(never["set"]);
        JObject allow = Assert.IsType<JObject>(never["allow"]);
        Assert.Equal(false, allow["idle_warm"]);
        Assert.Equal(false, allow["start_touch"]);
        Assert.Equal(false, allow["hold"]);
        Assert.Equal(true, allow["trace"]);
        JObject reasons = Assert.IsType<JObject>(never["allow_reasons"]);
        Assert.Equal("plan size limit", reasons["idle_warm"]);
        Assert.Equal("plan size limit", reasons["start_touch"]);
        Assert.Equal("plan size limit", reasons["hold"]);
        Assert.Equal("ok", reasons["trace"]);
        Assert.Equal("plan size limit", never["set_problem"]);
        Assert.NotNull(Assert.IsType<JObject>(games[0])["set"]);
        Assert.NotNull(Assert.IsType<JObject>(games[2])["set"]);

        byte[] tiny = ResidentPlanExporter.FitToLimit(plan, 1); // 한도가 아주 작아도 목록은 남고 세트만 모두 빔
        Assert.Equal(3, Assert.IsType<List<object?>>(plan["games"]).Count);
        Assert.All(games.OfType<JObject>(), game => Assert.Null(game["set"]));
        Assert.Contains("plan size limit", Encoding.UTF8.GetString(tiny), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOversizedPlanTrimsLowGradeMatchRangesBeforeDroppingTheSetAndReindexesFiles()
    {
        JObject set = new()
        {
            { "source", "load_phases" },
            { "bytes", 65_536L },
            { "files", new List<object?>
                {
                    new JObject { { "path", "base.pak" }, { "hold", true } },
                    new JObject { { "path", new string('x', 1000) }, { "hold", false } },
                    new JObject { { "path", "kept-match.pak" }, { "hold", false } },
                }
            },
            { "ranges", new List<object?> { new List<object?> { 0L, 0L, 65_536L, 7L } } },
            { "match_ranges", new List<object?>
                {
                    new List<object?> { 1L, 0L, 65_536L, 0L },
                    new List<object?> { 2L, 0L, 65_536L, 7L },
                }
            },
        };
        JObject plan = new()
        {
            { "games", new List<object?> { new JObject { { "name", "game" }, { "last_play_end_filetime", 1L }, { "set", set } } } },
        };
        int fullLength = ResidentPlanExporter.FitToLimit(plan, long.MaxValue).Length;

        byte[] fitted = ResidentPlanExporter.FitToLimit(plan, fullLength - 1);

        JObject game = Assert.IsType<JObject>(Assert.IsType<List<object?>>(plan["games"])[0]);
        JObject keptSet = Assert.IsType<JObject>(game["set"]);
        Assert.True(fitted.Length <= fullLength - 1);
        Assert.Equal(65_536L, keptSet["bytes"]);
        Assert.Single(Assert.IsType<List<object?>>(keptSet["ranges"]));
        List<JObject> files = [.. Assert.IsType<List<object?>>(keptSet["files"]).Select(row => Assert.IsType<JObject>(row))];
        Assert.Equal(["base.pak", "kept-match.pak"], files.Select(file => file["path"]));
        List<object?> matchRanges = Assert.IsType<List<object?>>(keptSet["match_ranges"]);
        Assert.Equal([1L, 0L, 65_536L, 7L], Assert.IsType<List<object?>>(matchRanges[0]));
    }

    private static JObject GameWithIdleOnly(long lastPlay, int idleRanges, int matchRanges = 0, int pad = 0)
    {
        var set = new JObject
        {
            { "source", "load_phases" },
            { "bytes", 65_536L },
            { "files", new List<object?> { new JObject { { "path", "base.pak" }, { "hold", true } }, new JObject { { "path", new string('p', pad) }, { "hold", false } } } },
            { "ranges", new List<object?> { new List<object?> { 0L, 0L, 65_536L, 7L } } },
        };
        if (matchRanges > 0)
        {
            set["match_ranges"] = Enumerable.Range(0, matchRanges).Select(i => (object?)new List<object?> { 1L, i * 65_536L, 65_536L, 3L }).ToList();
        }

        set["idle_only"] = new JObject
        {
            { "files", new List<object?> { new JObject { { "path", "idle-a.bin" }, { "hold", false } }, new JObject { { "path", "idle-b.bin" }, { "hold", false } } } },
            { "ranges", Enumerable.Range(0, idleRanges).Select(i => (object?)new List<object?> { i % 2 == 0 ? 0L : 1L, i * 65_536L, 65_536L }).ToList() },
        };
        return new JObject { { "name", $"g{lastPlay}" }, { "last_play_end_filetime", lastPlay }, { "set", set } };
    }

    [Fact]
    public void AnOversizedPlanDropsTheIdleOnlyItemsBeforeAnyMatchRangeOrSetAndOldestPlayFirst()
    {
        JObject plan = new() { { "games", new List<object?> { GameWithIdleOnly(200, 40, matchRanges: 3), GameWithIdleOnly(100, 40, matchRanges: 3) } } };
        int full = ResidentPlanExporter.FitToLimit(plan, long.MaxValue).Length;
        int oneIdleGone = Serialized(plan, dropIdleOf: 1);

        byte[] fitted = ResidentPlanExporter.FitToLimit(plan, oneIdleGone); // 항목 하나를 버리면 한도 안

        Assert.True(fitted.Length <= oneIdleGone && oneIdleGone < full);
        JObject newer = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(plan["games"])[0])["set"]);
        JObject older = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(plan["games"])[1])["set"]);
        Assert.True(newer.ContainsKey("idle_only") && !older.ContainsKey("idle_only"), "마지막 플레이가 오래된 게임의 항목부터 버림");
        Assert.Equal(3, Assert.IsType<List<object?>>(older["match_ranges"]).Count); // 경기 범위는 그대로
        Assert.NotNull(older["ranges"]);

        ResidentPlanExporter.FitToLimit(plan, 1);
        Assert.All(Assert.IsType<List<object?>>(plan["games"]).OfType<JObject>(), game => Assert.Null(game["set"])); // 항목을 모두 버려도 넘으면 지금처럼 집합을 비움
    }

    private static int Serialized(JObject plan, int dropIdleOf)
    {
        JObject copy = Assert.IsType<JObject>(JsonRead.Parse(PyJson.Dumps(plan, ensureAscii: false, compact: true)));
        JObject game = Assert.IsType<JObject>(Assert.IsType<List<object?>>(copy["games"])[dropIdleOf]);
        _ = Assert.IsType<JObject>(game["set"]).Remove("idle_only");
        return PyJson.Utf8.GetBytes(PyJson.Dumps(copy, ensureAscii: false, compact: true)).Length;
    }

    [Fact]
    public void AnIdleOnlyItemThatWouldPushThePlanOverTheStartRereadLimitIsTrimmedInsideItAndOnlyThenAndNeverWhenTheLimitWasAlreadyPassed()
    {
        JObject plan = new() { { "games", new List<object?> { GameWithIdleOnly(100, 400) } } };
        JObject withoutIdle = new() { { "games", new List<object?> { GameWithIdleOnly(100, 400) } } };
        _ = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(withoutIdle["games"])[0])["set"]).Remove("idle_only");
        int bare = ResidentPlanExporter.FitToLimit(withoutIdle, long.MaxValue, long.MaxValue).Length;
        long limit = bare + 3_000; // 항목을 빼면 경계 안, 더하면 경계를 넘는 경계

        byte[] fitted = ResidentPlanExporter.FitToLimit(plan, long.MaxValue, limit);

        Assert.True(fitted.Length <= limit);
        JObject idle = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(plan["games"])[0])["set"])["idle_only"]);
        List<object?> ranges = Assert.IsType<List<object?>>(idle["ranges"]);
        Assert.InRange(ranges.Count, 1, 399);
        Assert.All(ranges.OfType<List<object?>>(), row => Assert.InRange((long)row[0]!, 0, Assert.IsType<List<object?>>(idle["files"]).Count - 1)); // 파일 번호가 남은 파일 목록 안

        // 항목 없이도 경계를 넘은 지시 파일은 항목 탓이 아니므로 줄이지 않음
        JObject big = new() { { "games", new List<object?> { GameWithIdleOnly(100, 400, pad: 6_000) } } };
        byte[] kept = ResidentPlanExporter.FitToLimit(big, long.MaxValue, 5_000);
        JObject bigIdle = Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<JObject>(Assert.IsType<List<object?>>(big["games"])[0])["set"])["idle_only"]);
        Assert.Equal(400, Assert.IsType<List<object?>>(bigIdle["ranges"]).Count);
        Assert.True(kept.Length > 5_000);
    }
}
