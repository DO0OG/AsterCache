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
            sets.Add(new JObject
            {
                { "name", game.TryGetValue("name", out object? name) ? name : null },
                { "source", set is not null && set.TryGetValue("source", out object? source) ? source : null },
                { "files", set is not null && set.TryGetValue("files", out object? files) && files is List<object?> list ? (long)list.Count : 0L },
                { "bytes", set is not null && set.TryGetValue("bytes", out object? bytes) && bytes is long size ? size : 0L },
                { "hold", Split(set, hold: true) },
                { "lift_only", Split(set, hold: false) },
                { "grade_bytes", GradeBytes(set) },
                { "ranges", set is not null && set.TryGetValue("ranges", out object? ranges) && ranges is List<object?> rangeList ? (long)rangeList.Count : 0L },
            });
        }

        return AsterCli.Emit(stdout, new JObject
        {
            { "out", output },
            { "games", (long)settings.Games.Count },
            { "hold_floor_mib", (long)settings.Memory.EffectiveHoldFloorMib },
            { "sets", sets },
        });
    }

    /// 쥐는 몫 (hold: true 파일) 또는 올리기 전용 몫 (hold: false 파일) 의 파일 수와 범위 길이의 합.
    private static JObject Split(JObject? set, bool hold)
    {
        long files = 0;
        long bytes = 0;
        if (set is not null && set.TryGetValue("files", out object? fileValue) && fileValue is List<object?> fileRows
            && set.TryGetValue("ranges", out object? rangeValue) && rangeValue is List<object?> rangeRows)
        {
            bool[] wanted = [.. fileRows.Select(row => row is JObject file && file.TryGetValue("hold", out object? flag) && flag is bool on && on == hold)];
            files = wanted.Count(w => w);
            bytes = rangeRows.OfType<List<object?>>().Where(r => r is [long index, _, _, ..] && index >= 0 && index < wanted.Length && wanted[index]).Sum(r => r[2] as long? ?? 0);
        }

        return new JObject { { "files", files }, { "bytes", bytes } };
    }

    /// 등급 0~7 의 범위 길이 합 (인덱스가 등급).
    private static List<object?> GradeBytes(JObject? set)
    {
        var sums = new long[8];
        if (set is not null && set.TryGetValue("ranges", out object? rangeValue) && rangeValue is List<object?> rangeRows)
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

    private static IEnumerable<JObject> AssertGames(JObject document) =>
        document.TryGetValue("games", out object? value) && value is List<object?> games ? games.OfType<JObject>() : [];
}
