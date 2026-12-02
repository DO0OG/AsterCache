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
        string actualPlan = Path.GetFullPath(Path.Combine(dataDir, "resident_plan.json"));
        if (string.Equals(output, actualPlan, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgException("--out must not name the service's resident_plan.json");
        }

        AsterSettings settings = AntiCheatGuard.Load(configPath, Path.Combine(dataDir, "plans"));
        JObject document = ResidentPlanExporter.BuildDocument(settings, configPath, Path.Combine(dataDir, "play_samples.json"), 1, DateTimeOffset.UtcNow);
        if (!ResidentPlanExporter.WriteAtomic(output, document))
        {
            throw new IOException("resident plan output could not be replaced");
        }

        return AsterCli.Emit(stdout, new JObject { { "out", output }, { "games", (long)settings.Games.Count } });
    }
}
