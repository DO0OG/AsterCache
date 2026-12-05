using AsterCache.Core.Settings;
using Xunit;

namespace AsterCache.Tests.Core;

/// auto.stage_stream_enabled 는 없어진 기능의 옛 키: 설정 파일에 남아 있어도 읽고 무시하며, 편집기는 그 키를 새로 쓰지 않고, 다른 모르는 키는 지금처럼 거부함.
public sealed class StageStreamSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_stage_" + Guid.NewGuid().ToString("N"));

    public StageStreamSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void TheOldKeyIsReadAndIgnoredButOtherUnknownKeysAreRejected()
    {
        Assert.True(SettingsStore.Parse("""{"games":[],"auto":{"stage_stream_enabled":false}}""", _dir).Auto.StartStreamEnabled);
        Assert.True(SettingsStore.Parse("""{"games":[],"auto":{"stage_stream_enabled":true}}""", _dir).Auto.StartStreamEnabled);
        Assert.Throws<SettingsException>(() => SettingsStore.Parse("""{"games":[],"auto":{"stage_stream_enabeld":false}}""", _dir));
    }

    [Fact]
    public void TheEditorNeverWritesTheOldKey()
    {
        var editor = new ConfigEditor(_dir);
        editor.Add(new GameInput("a", ["a.exe"], Path.Combine(_dir, "plans", "a.prefetch.json"), Path.Combine(_dir, "plans", "a.plan.json"),
            Path.Combine(_dir, "Games", "a"), [Path.Combine(_dir, "Games")], "게임"));
        editor.SetAuto(AutoSettings.Default with { StartStreamEnabled = false });

        Assert.DoesNotContain("stage_stream_enabled", File.ReadAllText(editor.ConfigPath), StringComparison.Ordinal);
    }
}
