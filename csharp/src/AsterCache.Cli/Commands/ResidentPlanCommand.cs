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
            });
        }

        return AsterCli.Emit(stdout, new JObject { { "out", output }, { "games", (long)settings.Games.Count }, { "sets", sets } });
    }

    private static IEnumerable<JObject> AssertGames(JObject document) =>
        document.TryGetValue("games", out object? value) && value is List<object?> games ? games.OfType<JObject>() : [];
}
