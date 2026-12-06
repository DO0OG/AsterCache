using AsterCache.Core.Json;
using AsterCache.Core.Settings;
using AsterCache.Service;

namespace AsterCache.Cli.Commands;

internal static class ResidentPlanCommand
{
    public static readonly ArgOption[] Options = [new("out", Required: true), new("data-dir")];

    public static int Run(ParsedArgs args, TextWriter stdout)
    {
        string dataDir = Path.GetFullPath(args.Text("data-dir") ?? SettingsStore.DefaultDataDir);
        string configPath = Path.Combine(dataDir, "config.json");
        string output = Path.GetFullPath(args.Text("out")!);
        if (string.Equals(Path.GetFileName(output), "resident_plan.json", StringComparison.OrdinalIgnoreCase)) // 입력 폴더와 무관하게 서비스 전용 파일 이름은 거부
        {
            throw new ArgException("--out must not name a resident_plan.json (the service's own file name)");
        }

        AsterSettings settings = AntiCheatGuard.Load(configPath, Path.Combine(dataDir, "plans"));
        JObject document = ResidentPlanExporter.BuildDocument(settings, configPath, Path.Combine(dataDir, "play_samples.json"), 1, DateTimeOffset.UtcNow);
        if (!ResidentPlanExporter.WriteAtomic(output, document))
        {
            throw new IOException("resident plan output could not be replaced");
        }

        List<object?> sets = [];
        foreach (JObject game in AssertGames(document))
        {
            JObject? set = game.TryGetValue("set", out object? value) ? value as JObject : null;
            sets.Add(SummarizeSet(game.TryGetValue("name", out object? name) ? name : null, set));
        }

        return AsterCli.Emit(stdout, new JObject
        {
            { "out", output },
            { "games", (long)settings.Games.Count },
            { "hold_floor_mib", (long)settings.Memory.EffectiveHoldFloorMib },
            { "sets", sets },
        });
    }

    internal static JObject SummarizeSet(object? name, JObject? set) => new()
    {
        { "name", name },
        { "source", set is not null && set.TryGetValue("source", out object? source) ? source : null },
        { "files", set is not null && set.TryGetValue("files", out object? files) && files is List<object?> list ? (long)list.Count : 0L },
        { "bytes", set is not null && set.TryGetValue("bytes", out object? bytes) && bytes is long size ? size : 0L },
        { "hold", Split(set, hold: true) },
        { "lift_only", Split(set, hold: false) },
        { "grade_bytes", GradeBytes(set) },
        { "ranges", RangeCount(set, "ranges") },
        { "match_bytes", RangeBytes(set, "match_ranges") },
        { "match_grade_bytes", GradeBytes(set, "match_ranges") },
        { "match_ranges", RangeCount(set, "match_ranges") },
    };

    /// 매핑을 유지하는 부분 (hold: true 파일) 또는 예열 전용 부분 (hold: false 파일) 의 파일 수와 범위 길이의 합.
    private static JObject Split(JObject? set, bool hold)
    {
        long files = 0;
        long bytes = 0;
        if (set is not null && set.TryGetValue("files", out object? fileValue) && fileValue is List<object?> fileRows
            && set.TryGetValue("ranges", out object? rangeValue) && rangeValue is List<object?> rangeRows)
        {
            bool[] wanted = [.. fileRows.Select(row => row is JObject file && file.TryGetValue("hold", out object? flag) && flag is bool on && on == hold)];
            var referenced = new HashSet<int>();
            foreach (List<object?> range in rangeRows.OfType<List<object?>>())
            {
                if (range is [long index, _, long length, ..] && index >= 0 && index < wanted.Length && wanted[(int)index])
                {
                    referenced.Add((int)index);
                    bytes += length;
                }
            }

            files = referenced.Count;
        }

        return new JObject { { "files", files }, { "bytes", bytes } };
    }

    /// 등급 0~7 의 범위 길이 합 (인덱스가 등급).
    private static List<object?> GradeBytes(JObject? set, string field = "ranges")
    {
        var sums = new long[8];
        if (set is not null && set.TryGetValue(field, out object? rangeValue) && rangeValue is List<object?> rangeRows)
        {
            foreach (List<object?> row in rangeRows.OfType<List<object?>>())
            {
                if (row is [_, _, long length, long grade] && grade is >= 0 and < 8)
                {
                    sums[grade] += length;
                }
            }
        }

        return [.. sums.Select(sum => (object?)sum)];
    }

    private static long RangeBytes(JObject? set, string field) =>
        set is not null && set.TryGetValue(field, out object? value) && value is List<object?> rows
            ? rows.OfType<List<object?>>().Where(row => row.Count >= 3 && row[2] is long).Sum(row => (long)row[2]!)
            : 0;

    private static long RangeCount(JObject? set, string field) =>
        set is not null && set.TryGetValue(field, out object? value) && value is List<object?> rows ? rows.Count : 0;

    private static IEnumerable<JObject> AssertGames(JObject document) =>
        document.TryGetValue("games", out object? value) && value is List<object?> games ? games.OfType<JObject>() : [];
}
