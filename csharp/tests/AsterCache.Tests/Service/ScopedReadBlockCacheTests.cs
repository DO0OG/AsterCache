using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;

namespace AsterCache.Tests.Service;

public sealed class ScopedReadBlockCacheTests
{
    private static ScopedReadBlockCache Cache(Func<GameSettings, string?> detect) => new(g => AutoTraceVerdict.FromKind(detect(g)));

    [Theory]
    [InlineData("eac")]
    [InlineData("battleye")]
    [InlineData("ricochet")]
    [InlineData(null)]
    public void TheScopedCacheAllowsOnlyTheRequestedKinds(string? kind)
    {
        var cache = Cache(_ => kind);

        Assert.Null(cache.Of(Games.Make("g", "g.exe")));
    }

    [Theory]
    [InlineData("vanguard")]
    [InlineData("kernel")]
    [InlineData("unknown")]
    public void TheScopedCacheBlocksEveryForbiddenKind(string kind)
    {
        var cache = Cache(_ => kind);

        Assert.Equal(kind, cache.Of(Games.Make("g", "g.exe")));
    }

    [Fact]
    public void AProhibitedDetectedKindOverridesAnAllowedRegisteredKind()
    {
        var cache = Cache(_ => "vanguard");
        GameSettings game = Games.Make("g", "g.exe") with { AntiCheat = "eac" };

        Assert.Equal("vanguard", cache.Of(game));
    }

    [Fact]
    public void AProhibitedRegisteredKindDoesNotDependOnFolderDetection()
    {
        var cache = Cache(_ => throw new InvalidOperationException("registration must block first"));
        GameSettings game = Games.Make("g", "g.exe") with { AntiCheat = "kernel" };

        Assert.Equal("kernel", cache.Of(game));
    }

    [Fact]
    public void AFolderDetectionFailureFailsClosedAsUnknown()
    {
        var cache = Cache(_ => throw new InvalidOperationException("cannot inspect folder"));

        Assert.Equal(AutoEnv.AntiCheatUnknown, cache.Of(Games.Make("g", "g.exe")));
    }

    [Fact]
    public void ACachedAllowIsDroppedWhenRefreshFindsALaterInstalledKindAndTheChangeIsReported()
    {
        string? kind = "eac";
        var cache = Cache(_ => kind);
        GameSettings game = Games.Make("g", "g.exe");
        Assert.Null(cache.Of(game));

        kind = "vanguard"; // 같은 경로에 안티치트가 나중에 설치됨
        Assert.Null(cache.Of(game)); // 다시 탐지하기 전까지는 낡은 값
        Assert.True(cache.Refresh(game));

        Assert.Equal("vanguard", cache.Of(game));
        Assert.False(cache.Refresh(game)); // 그대로이면 바뀐 것이 아님
    }

    [Fact]
    public void TheEvidenceOfEacOrBattlEyeStaysEvenWhenAStricterKindIsAlsoPresent()
    {
        var cache = new ScopedReadBlockCache(_ => new AutoTraceVerdict("vanguard", true));

        Assert.True(cache.HasEacOrBattlEye(Games.Make("g", "g.exe")));
        Assert.Equal("vanguard", cache.Of(Games.Make("g", "g.exe")));
        Assert.True(Cache(_ => null).HasEacOrBattlEye(Games.Make("g", "g.exe") with { AntiCheat = "battleye" }));
        Assert.False(Cache(_ => "vanguard").HasEacOrBattlEye(Games.Make("g", "g.exe")));
    }

    [Fact]
    public void ARiotGameWithAnotherRegisteredKindIsVanguardWhenVanguardIsInstalled()
    {
        GameSettings game = Games.Make("lol", "League of Legends.exe") with { AntiCheat = "battleye", OriginRoot = @"D:\Riot Games\League of Legends" };

        AutoTraceVerdict verdict = AutoEnv.DetectAutoTraceVerdict(game, () => true, (_, _) => ([], true));

        Assert.Equal("vanguard", verdict.Blocked);
        Assert.Null(AutoEnv.DetectAutoTraceVerdict(game, () => false, (_, _) => ([], true)).Blocked);
    }

    [Fact]
    public void AnIncompleteFolderListingWithoutAnyKindIsUnknownButEacAloneIsAllowed()
    {
        GameSettings game = Games.Make("g", "g.exe");

        Assert.Equal("unknown", AutoEnv.DetectAutoTraceVerdict(game, () => false, (_, _) => (["Game.exe"], false)).Blocked);
        AutoTraceVerdict eac = AutoEnv.DetectAutoTraceVerdict(game, () => false, (_, _) => (["EasyAntiCheat_EOS", "EasyAntiCheat_x64.dll", "EasyAntiCheat_EOS/Settings.json"], true));
        Assert.Null(eac.Blocked);
        Assert.True(eac.EacOrBattlEye);
        AutoTraceVerdict battleye = AutoEnv.DetectAutoTraceVerdict(game, () => false, (_, _) => (["BattlEye", "BEService_x64.exe", "BEClient_x64.dll"], true));
        Assert.Null(battleye.Blocked);
        Assert.True(battleye.EacOrBattlEye);
        Assert.Equal("unknown", AutoEnv.DetectAutoTraceVerdict(game, () => false, (_, _) => (["EasyAntiCheat_EOS", "SomeOther-AntiCheat.dll"], true)).Blocked);
    }

    [Fact]
    public void AChangedDetectionOnTheSamePathCallsTheChangeHookSoThePlanIsRebuilt()
    {
        using var rig = new AutoRig();
        string root = @"D:\Games\Foo";
        GameSettings game = Games.Make("g", "g.exe") with { OriginRoot = root };
        rig.World.AntiCheats[root] = "eac";
        AutoEnv env = rig.World.Env();
        int changed = 0;
        env.AutoTraceVerdictChanged = () => changed++;
        Assert.Null(env.AutoTraceBlocker(game));
        Assert.True(env.IsAutoTraceScopedKind(game));

        env.RefreshAutoTraceVerdict(game);
        Assert.Equal(0, changed);

        rig.World.AntiCheats[root] = "vanguard"; // 같은 경로에 나중에 설치됨
        env.RefreshAutoTraceVerdict(game);

        Assert.Equal(1, changed);
        Assert.Equal("vanguard", env.AutoTraceBlocker(game));
    }

    [Fact]
    public void AnUnknownVerdictIsDetectedOnceForTenMinutesThenAgainAndRefreshDetectsAtOnce()
    {
        DateTimeOffset clock = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
        int calls = 0;
        var cache = new ScopedReadBlockCache(_ => { calls++; return AutoTraceVerdict.FromKind("unknown"); }, () => clock);
        GameSettings game = Games.Make("g", "g.exe");

        Assert.Equal("unknown", cache.Of(game));
        clock += TimeSpan.FromMinutes(9);
        Assert.Equal("unknown", cache.Of(game));
        Assert.Equal(1, calls); // 10분 안에는 다시 탐지하지 않음

        clock += TimeSpan.FromMinutes(2);
        _ = cache.Of(game);
        Assert.Equal(2, calls); // 10분이 지나면 다시 탐지함

        _ = cache.Refresh(game);
        Assert.Equal(3, calls); // Refresh 는 즉시 다시 탐지함
    }

    [Fact]
    public void AKnownVerdictIsStillCachedWithoutExpiry()
    {
        DateTimeOffset clock = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
        int calls = 0;
        var cache = new ScopedReadBlockCache(_ => { calls++; return AutoTraceVerdict.FromKind("eac"); }, () => clock);
        GameSettings game = Games.Make("g", "g.exe");

        _ = cache.Of(game);
        clock += TimeSpan.FromHours(5);
        _ = cache.Of(game);

        Assert.Equal(1, calls);
    }

    [Fact]
    public void TheTraceBlockCacheKeepsAnUnknownForTenMinutesAndAKnownResultForGood()
    {
        DateTimeOffset clock = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
        int calls = 0;
        string found = AutoEnv.AntiCheatUnknown;
        var cache = new TraceBlockCache(_ => { calls++; return found; }, () => clock);
        GameSettings game = Games.Make("g", "g.exe");

        _ = cache.Of(game);
        clock += TimeSpan.FromMinutes(9);
        _ = cache.Of(game);
        Assert.Equal(1, calls);

        clock += TimeSpan.FromMinutes(2);
        found = "vanguard";
        Assert.Equal("vanguard", cache.Of(game));
        Assert.Equal(2, calls);

        clock += TimeSpan.FromHours(5);
        Assert.Equal("vanguard", cache.Of(game));
        Assert.Equal(2, calls);
    }
}
