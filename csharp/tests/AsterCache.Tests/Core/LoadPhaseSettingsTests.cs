using AsterCache.Core.Settings;
using Xunit;

namespace AsterCache.Tests.Core;

public sealed class LoadPhaseSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_phase_setting_" + Guid.NewGuid().ToString("N"));

    public LoadPhaseSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void TheSwitchIsOffByDefaultAndAcceptedOnlyAsABoolean()
    {
        Assert.False(AutoSettings.Default.LoadPhasePrewarmEnabled);
        Assert.False(SettingsStore.Parse("""{"games":[]}""", _dir).Auto.LoadPhasePrewarmEnabled);
        Assert.True(SettingsStore.Parse("""{"games":[],"auto":{"load_phase_prewarm_enabled":true}}""", _dir).Auto.LoadPhasePrewarmEnabled);
        Assert.Throws<SettingsException>(() => SettingsStore.Parse("""{"games":[],"auto":{"load_phase_prewarm_enabled":"yes"}}""", _dir));
    }

    [Fact]
    public void TheDefaultIsNeverWrittenSoTheSavedFileStaysTheSameAndTrueRoundTrips()
    {
        var editor = new ConfigEditor(_dir);
        editor.Add(new GameInput("a", ["a.exe"], Path.Combine(_dir, "plans", "a.prefetch.json"), Path.Combine(_dir, "plans", "a.plan.json"),
            Path.Combine(_dir, "Games", "a"), [Path.Combine(_dir, "Games")], "게임"));
        editor.SetAuto(AutoSettings.Default);
        string before = File.ReadAllText(editor.ConfigPath);

        editor.UpdateAuto(auto => auto with { Relocate = auto.Relocate });
        Assert.Equal(before, File.ReadAllText(editor.ConfigPath));
        Assert.DoesNotContain("load_phase_prewarm_enabled", before, StringComparison.Ordinal);

        editor.UpdateAuto(auto => auto with { LoadPhasePrewarmEnabled = true });
        Assert.Contains("\"load_phase_prewarm_enabled\": true", File.ReadAllText(editor.ConfigPath), StringComparison.Ordinal);
        Assert.True(editor.Load()!.Auto.LoadPhasePrewarmEnabled);

        editor.UpdateAuto(auto => auto with { LoadPhasePrewarmEnabled = false });
        Assert.DoesNotContain("load_phase_prewarm_enabled", File.ReadAllText(editor.ConfigPath), StringComparison.Ordinal);
    }
}
