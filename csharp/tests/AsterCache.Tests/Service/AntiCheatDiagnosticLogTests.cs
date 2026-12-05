using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

/// 안티치트 판정이 불명일 때의 진단 로그: 실패한 경로와 예외 종류를 남기고, 같은 게임·같은 결과는 한 번만 찍음. 판정 값은 그대로.
public sealed class AntiCheatDiagnosticLogTests
{
    private const string Dir = @"D:\Games\Sample";

    private static (List<string> Names, bool Complete) Incomplete(string dir, int depth) => ([], false);

    private static (List<string> Names, bool Complete) Denied(string dir, int depth) => throw new UnauthorizedAccessException("no access");

    [Fact]
    public void AnIncompleteScanStaysUnknownAndLogsOnlyOncePerGameWhenAskedToDedupe()
    {
        var log = new ListLog();
        HashSet<string> seen = [];
        bool First(string game, string result) => seen.Add(game + result);

        string? first = AutoEnv.DetectAntiCheat(Dir, Incomplete, log, First);
        string? second = AutoEnv.DetectAntiCheat(Dir, Incomplete, log, First);

        Assert.Equal(AutoEnv.AntiCheatUnknown, first);
        Assert.Equal(AutoEnv.AntiCheatUnknown, second);
        Assert.Single(log.Lines, line => line.Contains("anti-cheat check incomplete"));
    }

    [Fact]
    public void ALookupThatThrowsLogsThePathAndTheExceptionKindAndStaysUnknown()
    {
        var log = new ListLog();

        string? found = AutoEnv.DetectAntiCheat(Dir, Denied, log);

        Assert.Equal(AutoEnv.AntiCheatUnknown, found);
        Assert.Contains(log.Lines, line => line.Contains(Dir) && line.Contains("UnauthorizedAccessException"));
    }

    [Fact]
    public void TheAutoTraceVerdictLogsOnceAndStaysUnknown()
    {
        var log = new ListLog();
        HashSet<string> seen = [];
        var game = new GameSettings("Sample", ["sample.exe"], "x.json", "y.json", Dir, [Dir], "GAMES", 60);

        AutoTraceVerdict first = AutoEnv.DetectAutoTraceVerdict(game, () => false, Incomplete, log, shouldLog: (g, r) => seen.Add(g + r));
        AutoTraceVerdict second = AutoEnv.DetectAutoTraceVerdict(game, () => false, Incomplete, log, shouldLog: (g, r) => seen.Add(g + r));

        Assert.Equal(AutoEnv.AntiCheatUnknown, first.Blocked);
        Assert.Equal(AutoEnv.AntiCheatUnknown, second.Blocked);
        Assert.Single(log.Lines, line => line.Contains("anti-cheat check incomplete"));
    }
}
