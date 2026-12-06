using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using AsterCache.Tray;
using Xunit;

namespace AsterCache.Tests.Tray;

public sealed class TrayViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aster_tray_" + Guid.NewGuid().ToString("N"));
    private readonly FakeService _service = new();
    private readonly FakeStreamer _streamer = new();
    private readonly FakeShell _shell = new();
    private readonly TrayViewModel _vm;
    private readonly MemoryLog _log = new();

    public TrayViewModelTests()
    {
        Directory.CreateDirectory(_dir);
        _vm = new TrayViewModel(new ConfigEditor(_dir), _service, _streamer, _shell, _log);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private GameInput Game(string name = "mw4") => new(
        name, ["game.exe"], Path.Combine(_dir, "plans", name + ".prefetch.json"), Path.Combine(_dir, "plans", name + ".plan.json"),
        Path.Combine(_dir, "Games", name), [Path.Combine(_dir, "Games")], "GAMES");

    [Theory]
    [InlineData("auto", "30", true, 0, 30)]
    [InlineData("AUTO", "0", true, 0, 0)]
    [InlineData(" 4096 ", "5", false, 4096, 5)]
    public void SpeedSettingsWriteTheZoneLimitAndTheKeepWarmInterval(string zone, string minutes, bool auto, int mib, int rewarm)
    {
        Assert.True(_vm.AddGame(Game()).Ok);

        Assert.True(_vm.SetSpeed(zone, minutes).Ok);

        AsterSettings s = new ConfigEditor(_dir).Load()!;
        Assert.Equal(auto, s.MaxZoneAuto);
        if (!auto)
        {
            Assert.Equal(mib, s.MaxZoneMib);
        }

        Assert.Equal(rewarm, s.Auto.RewarmMinutes);
        Assert.Equal(AutoSettings.Default.IdleMinutes, s.Auto.IdleMinutes); // 나머지 auto 값은 그대로
    }

    [Fact]
    public void ApplyAutoSavesTheFormValuesAndTheSpeedSettingsFromPlainValues()
    {
        var form = new AutoForm(false, true, false, true, 3, "a.exe, b.exe", "2048", "7");

        Assert.True(_vm.ApplyAuto(form).Ok);

        AsterSettings s = new ConfigEditor(_dir).Load()!;
        Assert.False(s.Auto.Enabled);
        Assert.True(s.Auto.Discover);
        Assert.True(s.Auto.Relocate);
        Assert.Equal(3, s.Auto.PrewarmRecent);
        Assert.Equal(["a.exe", "b.exe"], s.Auto.IgnoreExes);
        Assert.Equal(2048, s.MaxZoneMib);
        Assert.Equal(7, s.Auto.RewarmMinutes);
    }

    [Fact]
    public void ApplyAutoStopsAtTheFirstFailureAndKeepsTheSpeedSettings()
    {
        Assert.False(_vm.ApplyAuto(new AutoForm(true, true, true, true, 0, string.Empty, "big", "10")).Ok);
    }

    [Fact]
    public void ApplyAutoAlsoSavesTheSsdTierSwitchAndBudgetKeepingTheFolder()
    {
        new ConfigEditor(_dir).SetAuto(AutoSettings.Default with { SsdTier = new SsdTierSettings(false, 8, "E:/Tier") });
        var form = new AutoForm(true, true, true, true, 0, string.Empty, "2048", "10") { TierEnabled = true, TierBudget = " 16 " };

        Assert.True(_vm.ApplyAuto(form).Ok);

        Assert.Equal(new SsdTierSettings(true, 16, @"E:\Tier"), new ConfigEditor(_dir).Load()!.Auto.SsdTier);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("4097")]
    [InlineData("-1")]
    [InlineData("x")]
    [InlineData("")]
    public void SsdTierBudgetOutsideOneTo4096IsRejectedWithoutWriting(string budget)
    {
        Assert.True(_vm.AddGame(Game()).Ok);

        Assert.False(_vm.SetSsdTier(true, budget).Ok);

        Assert.False(new ConfigEditor(_dir).Load()!.Auto.SsdTier.Enabled);
    }

    [Fact]
    public void BriefShowsTheExceptionTypeAndTheFirstMessageLine()
    {
        Assert.Equal("InvalidOperationException: first", TrayViewModel.Brief(new InvalidOperationException("first\nsecond")));
        Assert.Equal("IOException", TrayViewModel.Brief(new IOException(string.Empty)));
    }

    [Theory]
    [InlineData("big", "10")]
    [InlineData("", "10")]
    [InlineData("4096", "-1")]
    [InlineData("4096", "x")]
    [InlineData("-5", "10")]
    public void SpeedSettingsRejectNonNumbersWithoutWriting(string zone, string minutes)
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        byte[] before = File.ReadAllBytes(Path.Combine(_dir, "config.json"));

        ActionResult r = _vm.SetSpeed(zone, minutes);

        Assert.False(r.Ok);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "config.json")));
    }

    [Fact]
    public void ApplyAutoSavesTheDailyRelocateGibKeepingTheRest()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        var form = new AutoForm(true, true, true, true, 0, string.Empty, "2048", "10") { RelocateGib = " 0 " };

        Assert.True(_vm.ApplyAuto(form).Ok);

        Assert.Equal(0, new ConfigEditor(_dir).Load()!.Auto.MaxRelocateGibPerDay);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("-1")]
    [InlineData("")]
    [InlineData("1048577")]
    public void RelocateGibOutOfRangeIsRejectedWithoutWriting(string gib)
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        byte[] before = File.ReadAllBytes(Path.Combine(_dir, "config.json"));

        Assert.False(_vm.SetRelocateGib(gib).Ok);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "config.json")));
    }

    [Fact]
    public void SpeedSettingsOutOfRangeAreRefusedByTheConfigCheck()
    {
        Assert.True(_vm.AddGame(Game()).Ok);

        Assert.False(_vm.SetSpeed("63", "10").Ok); // max_zone_mib 는 64 이상
    }

    [Fact]
    public void NotInstalledServiceIsShown()
    {
        _service.State = ServiceState.NotInstalled;
        _vm.Refresh();
        Assert.Equal("AsterCache: 기록 서비스 미설치 · 등록된 게임 없음", _vm.StatusText);
        Assert.Empty(_vm.Games);
    }

    [Fact]
    public void StatusShowsServiceStateAndGameCount()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        _service.State = ServiceState.Running;
        _vm.Refresh();
        Assert.Equal("AsterCache: 서비스 실행 중 · 게임 1개", _vm.StatusText);
        Assert.Equal(["mw4"], _vm.Games);
    }

    [Fact]
    public void RefreshReusesSettingsUntilTheConfigFileChanges()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        AsterSettings loaded = Assert.IsType<AsterSettings>(_vm.Settings);

        _vm.Refresh();
        Assert.Same(loaded, _vm.Settings);

        new ConfigEditor(_dir).SetAuto(AutoSettings.Default with { IdleMinutes = 7 });
        _vm.Refresh();
        Assert.NotSame(loaded, _vm.Settings);
        Assert.Equal(7, _vm.Settings!.Auto.IdleMinutes);
    }

    [Fact]
    public void BrokenConfigIsShownNotThrown()
    {
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{\"games\": 5}");
        _vm.Refresh();
        Assert.Contains("설정 오류", _vm.StatusText);
        Assert.Empty(_vm.Games);
    }

    [Fact]
    public void RemovingAnAutoGameLogsWhenIgnoreExesPushedOutOldNames()
    {
        var editor = new ConfigEditor(_dir);
        editor.Add(Game("a") with { Source = "auto" });
        editor.SetAuto(AutoSettings.Default with { IgnoreExes = Enumerable.Range(0, 64).Select(i => $"e{i}.exe").ToList() });
        _vm.Refresh();

        Assert.True(_vm.RemoveGame("a").Ok);

        Assert.Contains(_log.Lines, l => l.Contains("e0.exe", StringComparison.Ordinal));
        Assert.Contains("game.exe", editor.Load()!.Auto.IgnoreExes);
    }

    [Fact]
    public void SetAutoAndSetSpeedKeepValuesChangedInTheFileAfterTheLastRefresh()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        new ConfigEditor(_dir).SetAuto(AutoSettings.Default with { IdleMinutes = 7, TraceCapMib = 128 }); // 화면이 모르는 사이에 바뀐 값

        Assert.True(_vm.SetAuto(true, true, true, true, 2, string.Empty).Ok);
        Assert.True(_vm.SetSpeed("auto", "5").Ok);

        AutoSettings a = new ConfigEditor(_dir).Load()!.Auto;
        Assert.Equal((7, 128, 2, 5), (a.IdleMinutes, a.TraceCapMib, a.PrewarmRecent, a.RewarmMinutes));
    }

    [Fact]
    public void AddThenRemoveGame()
    {
        Assert.True(_vm.AddGame(Game("a")).Ok);
        Assert.True(_vm.AddGame(Game("b") with { ExeNames = ["other.exe"] }).Ok);
        Assert.Equal(["a", "b"], _vm.Games);
        Assert.True(_vm.RemoveGame("a").Ok);
        Assert.Equal(["b"], _vm.Games);
    }

    [Fact]
    public void ValidationRejectsOutsideAllowedRootsAndLeavesFileUntouched()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        byte[] before = File.ReadAllBytes(Path.Combine(_dir, "config.json"));
        ActionResult outside = _vm.AddGame(Game("evil") with { OriginRoot = Path.Combine(_dir, "Elsewhere", "x") });
        Assert.False(outside.Ok);
        Assert.Contains("origin_root", outside.Message);
        Assert.False(_vm.AddGame(Game("mw4")).Ok); // 이름 중복
        Assert.False(_vm.AddGame(Game("p") with { Plan = Path.Combine(_dir, "other", "p.json") }).Ok); // plans 폴더 밖
        Assert.False(_vm.AddGame(Game("..\\x")).Ok); // 이름 문자
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "config.json")));
    }

    [Fact]
    public void RemoveUnknownIsRejectedButLastGameCanBeRemoved()
    {
        Assert.False(_vm.RemoveGame("nope").Ok);
        Assert.True(_vm.AddGame(Game()).Ok);
        _service.State = ServiceState.Running;
        ActionResult last = _vm.RemoveGame("mw4"); // 빈 목록은 정상 설정: 서비스는 대기만 함
        Assert.True(last.Ok);
        Assert.Empty(_vm.Games);
        Assert.Equal("AsterCache: 서비스 실행 중 · 등록된 게임 없음", _vm.StatusText);
        Assert.True(_vm.AddGame(Game("again")).Ok);
    }

    [Fact]
    public void SaveDeniedByFolderPermissionsAsksForAdministratorAndKeepsConfig()
    {
        Assert.True(_vm.AddGame(Game("a")).Ok);
        byte[] before = File.ReadAllBytes(Path.Combine(_dir, "config.json"));
        Directory.CreateDirectory(Path.Combine(_dir, "config.json.tmp")); // 임시 파일 자리를 폴더로 막아 UnauthorizedAccessException 을 흉내

        ActionResult add = _vm.AddGame(Game("b") with { ExeNames = ["b.exe"] });
        ActionResult remove = _vm.RemoveGame("a");

        Assert.False(add.Ok);
        Assert.False(remove.Ok);
        Assert.Contains("관리자 권한으로 트레이를 다시 실행", add.Message);
        Assert.Contains("관리자 권한으로 트레이를 다시 실행", remove.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, "config.json")));
    }

    [Fact]
    public void StreamNowStreamsTheSelectedGameOnly()
    {
        _vm.AddGame(Game("a"));
        _vm.AddGame(Game("b") with { ExeNames = ["b.exe"] });
        Assert.True(_vm.StreamNow("B").Ok);
        Assert.Equal(["b"], _streamer.Streamed);
        Assert.False(_vm.StreamNow("zzz").Ok);
    }

    [Fact]
    public void StreamFailureIsReportedNotThrown()
    {
        _vm.AddGame(Game());
        _streamer.Fail = true;
        ActionResult r = _vm.StreamNow("mw4");
        Assert.False(r.Ok);
        Assert.Contains("스트림 실패", r.Message);
    }

    [Fact]
    public void ServiceRequestsAndCancelledUac()
    {
        Assert.True(_vm.StartService().Ok);
        Assert.Equal(1, _service.Starts);
        _service.Cancel = true;
        ActionResult r = _vm.StopService();
        Assert.False(r.Ok);
        Assert.Contains("취소", r.Message);
    }

    [Fact]
    public void ServiceVersionDifferingFromTrayShowsReinstallNeeded()
    {
        var vm = new TrayViewModel(new ConfigEditor(_dir), _service, _streamer, _shell, new MemoryLog(), trayVersion: "1.3.0.0");
        _service.State = ServiceState.Running;
        _service.Version = "1.2.0.0";
        vm.Refresh();
        Assert.True(vm.ServiceReinstallNeeded);
        Assert.Contains("서비스 재설치 필요 (서비스 1.2.0.0, 트레이 1.3.0.0)", vm.StatusText);

        _service.Version = "1.3.0"; // 4번째 자리가 없어도 같은 버전
        vm.Refresh();
        Assert.False(vm.ServiceReinstallNeeded);
        Assert.DoesNotContain("재설치", vm.StatusText);

        _service.Version = null; // 읽지 못하면 비교하지 않음
        vm.Refresh();
        Assert.False(vm.ServiceReinstallNeeded);
        _service.Version = "9.9.9.9";
        _service.State = ServiceState.NotInstalled; // 서비스가 없으면 "미설치"가 먼저
        vm.Refresh();
        Assert.False(vm.ServiceReinstallNeeded);
    }

    [Fact]
    public void OpenLogsOpensLogsFolder()
    {
        Assert.True(_vm.OpenLogs().Ok);
        Assert.Equal(Path.Combine(_dir, "logs"), _shell.Opened);
    }

    private static AutoForm Plain() => new(true, true, true, true, 0, string.Empty, "2048", "10");

    private static AdvancedForm Adv(string cache = "0", string games = "2", string max = "1024", string exit = "2", string relocations = "4", string idle = "30", string cap = "120") =>
        new(cache, games, max, exit, relocations, idle, cap);

    private byte[] ConfigBytes() => File.ReadAllBytes(Path.Combine(_dir, "config.json"));

    [Fact]
    public void ApplyAutoSavesStartStreamHoursAndAdvancedValuesInOneSave()
    {
        Assert.True(_vm.AddGame(Game("a")).Ok);
        Assert.True(_vm.AddGame(Game("b") with { ExeNames = ["b.exe"] }).Ok);
        var form = Plain() with
        {
            Enabled = false,
            StartStream = false,
            RelocateHours = TrayViewModel.HoursBetween(22, 6),
            Advanced = Adv("4096", "5", "2048", "7", "9", "90", "0"),
        };

        Assert.True(_vm.ApplyAuto(form).Ok);

        AsterSettings s = new ConfigEditor(_dir).Load()!;
        Assert.False(s.Auto.Enabled);
        Assert.False(s.Auto.StartStreamEnabled);
        Assert.Equal([22, 23, 0, 1, 2, 3, 4, 5], s.Auto.RelocateHours);
        Assert.Equal((5, 2048, 7, 9, 90, 0), (s.Auto.StartupWarmGames, s.Auto.StartupWarmMaxMib, s.Auto.RewarmAfterExitMin, s.Auto.MaxRelocationsPerDay, s.Auto.IdleSeconds, s.Auto.StartStreamCapSeconds));
        Assert.All(s.Games, g => Assert.Equal(4096, g.Prewarm.MaxCacheMib)); // 공유 예산: 모든 게임에 같은 값
        Assert.Equal(4096, TrayViewModel.CacheMib(_vm.Settings));
    }

    [Fact]
    public void ApplyAutoKeepsStartStreamHoursAndAdvancedWhenTheFormOmitsThem()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        var editor = new ConfigEditor(_dir);
        editor.SetStartStreamEnabled(false);
        editor.SetRelocateHours([1, 5, 9]);

        Assert.True(_vm.ApplyAuto(Plain() with { Enabled = false }).Ok);

        AutoSettings a = editor.Load()!.Auto;
        Assert.False(a.Enabled);
        Assert.False(a.StartStreamEnabled);
        Assert.Equal([1, 5, 9], a.RelocateHours); // 한 구간이 아닌 값은 화면이 건드리지 않으면 그대로
        Assert.Equal(AutoSettings.Default.StartupWarmGames, a.StartupWarmGames);
    }

    [Fact]
    public void ApplyAutoWithAnEmptyHourListAndDefaultsRemovesTheKeys()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        var editor = new ConfigEditor(_dir);
        editor.SetStartStreamEnabled(false);
        editor.SetRelocateHours([3, 4]);

        Assert.True(_vm.ApplyAuto(Plain() with { StartStream = true, RelocateHours = [], Advanced = Adv() }).Ok);

        string text = File.ReadAllText(Path.Combine(_dir, "config.json"));
        Assert.DoesNotContain("start_stream_enabled", text, StringComparison.Ordinal);
        Assert.DoesNotContain("relocate_hours", text, StringComparison.Ordinal);
        Assert.DoesNotContain("max_cache_mib", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("33", "1024", "30")] // startup_warm_games 0..32
    [InlineData("2", "0", "30")] // startup_warm_max_mib 1..
    [InlineData("2", "1024", "9")] // idle_seconds 10..
    public void AdvancedValueOutsideTheRangeSavesNothingNotEvenTheOtherValues(string games, string max, string idle)
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        byte[] before = ConfigBytes();

        ActionResult r = _vm.ApplyAuto(Plain() with { Enabled = false, StartStream = false, Advanced = Adv(games: games, max: max, idle: idle) });

        Assert.False(r.Ok);
        Assert.Contains("auto.", r.Message, StringComparison.Ordinal);
        Assert.Equal(before, ConfigBytes());
    }

    [Theory]
    [InlineData("x")]
    [InlineData("-1")]
    [InlineData("")]
    public void AdvancedNonNumberIsRejectedWithoutWriting(string bad)
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        byte[] before = ConfigBytes();

        Assert.False(_vm.ApplyAuto(Plain() with { Advanced = Adv(relocations: bad) }).Ok);
        Assert.False(_vm.ApplyAuto(Plain() with { Advanced = Adv(cache: bad) }).Ok);

        Assert.Equal(before, ConfigBytes());
    }

    [Fact]
    public void IdleSecondsUnchangedLeavesAnIdleMinutesOnlyFileAndChangedWinsOverIt()
    {
        Assert.True(_vm.AddGame(Game()).Ok);
        var editor = new ConfigEditor(_dir);
        editor.UpdateAuto(a => a with { IdleMinutes = 5, IdleMinutesSet = true });
        Assert.DoesNotContain("idle_seconds", File.ReadAllText(Path.Combine(_dir, "config.json")), StringComparison.Ordinal);

        Assert.True(_vm.ApplyAuto(Plain() with { Advanced = Adv(idle: "300") }).Ok); // 화면에 보인 유효 값 (5 분) 그대로
        Assert.DoesNotContain("idle_seconds", File.ReadAllText(Path.Combine(_dir, "config.json")), StringComparison.Ordinal);

        Assert.True(_vm.ApplyAuto(Plain() with { Advanced = Adv(idle: "60") }).Ok);
        Assert.Equal(TimeSpan.FromSeconds(60), editor.Load()!.Auto.IdleWindow);
    }

    [Fact]
    public void CacheBudgetNeedsARegisteredGameAndUnchangedValueTouchesNoGame()
    {
        Assert.False(_vm.ApplyAuto(Plain() with { Advanced = Adv("1024") }).Ok); // 게임이 없으면 둘 곳이 없음
        Assert.True(_vm.AddGame(Game()).Ok);

        Assert.True(_vm.ApplyAuto(Plain() with { Advanced = Adv("0") }).Ok);

        Assert.DoesNotContain("\"prewarm\"", File.ReadAllText(Path.Combine(_dir, "config.json")), StringComparison.Ordinal);
    }

    [Fact]
    public void UntouchedFieldsAreNullAndKeepValuesThatChangedInTheFileAfterTheScreenWasFilled()
    {
        Assert.True(_vm.AddGame(Game("a")).Ok);
        Assert.True(_vm.AddGame(Game("b") with { ExeNames = ["b.exe"] }).Ok);
        var editor = new ConfigEditor(_dir); // 화면을 채운 뒤 다른 곳 (CLI·파일) 에서 바뀐 값
        editor.UpdateAuto(a => a with { StartStreamEnabled = false, RelocateHours = [3, 4], StartupWarmGames = 7, StartupWarmMaxMib = 512, RewarmAfterExitMin = 9, MaxRelocationsPerDay = 6, StartStreamCapSeconds = 33 }, maxCacheMib: 4096);
        _vm.Refresh();
        var untouched = new AdvancedForm(null, null, null, null, null, null, null);

        Assert.True(_vm.ApplyAuto(Plain() with { Enabled = false, StartStream = null, RelocateHours = null, Advanced = untouched }).Ok);

        AsterSettings s = editor.Load()!;
        Assert.False(s.Auto.Enabled);
        Assert.False(s.Auto.StartStreamEnabled);
        Assert.Equal([3, 4], s.Auto.RelocateHours);
        Assert.Equal((7, 512, 9, 6, 33), (s.Auto.StartupWarmGames, s.Auto.StartupWarmMaxMib, s.Auto.RewarmAfterExitMin, s.Auto.MaxRelocationsPerDay, s.Auto.StartStreamCapSeconds));
        Assert.All(s.Games, g => Assert.Equal(4096, g.Prewarm.MaxCacheMib)); // 캐시 칸을 건드리지 않았으면 쓰지 않음

        Assert.True(_vm.ApplyAuto(Plain() with { Advanced = untouched with { StartupGames = "8" } }).Ok); // 건드린 칸만 바뀜
        Assert.Equal((8, 512), (editor.Load()!.Auto.StartupWarmGames, editor.Load()!.Auto.StartupWarmMaxMib));
    }

    [Theory]
    [InlineData(22, 6, new[] { 22, 23, 0, 1, 2, 3, 4, 5 })]
    [InlineData(2, 7, new[] { 2, 3, 4, 5, 6 })]
    [InlineData(0, 23, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22 })]
    public void HoursBetweenAndRangeOfRoundTripOneRangeAcrossMidnight(int from, int to, int[] hours)
    {
        Assert.Equal(hours, TrayViewModel.HoursBetween(from, to));
        Assert.Equal((from, to), TrayViewModel.RangeOf(hours));
        Assert.Equal((from, to), TrayViewModel.RangeOf(hours.Reverse().ToArray())); // 순서와 무관
    }

    [Fact]
    public void RangeOfRefusesWhatOneRangeCannotExpress()
    {
        Assert.Null(TrayViewModel.RangeOf([]));
        Assert.Null(TrayViewModel.RangeOf([1, 5, 9]));
        Assert.Null(TrayViewModel.RangeOf([1, 2, 5, 6]));
        Assert.Null(TrayViewModel.RangeOf(Enumerable.Range(0, 24).ToArray()));
        Assert.Empty(TrayViewModel.HoursBetween(4, 4));
    }

    [Fact]
    public void SetGameOptionsSavesPolicyPauseAndNamesTogetherAndKeepsTheInternalName()
    {
        Assert.True(_vm.AddGame(Game("mw4")).Ok);

        ActionResult r = _vm.SetGameOptions("mw4", GameMode.PrewarmOnly, true, " Modern Warfare ", "모던 워페어", "");

        Assert.True(r.Ok);
        GameSettings g = new ConfigEditor(_dir).Load()!.Games.Single();
        Assert.Equal(("mw4", GameMode.PrewarmOnly, true, "Modern Warfare"), (g.Name, g.Mode, g.Paused, g.DisplayName));
        Assert.Equal("모던 워페어", g.DisplayNames!["ko"]);
        Assert.False(g.DisplayNames.ContainsKey("en"));
        Assert.Equal("일시 중지됨 · 예열만", ManageViewModel.PolicyText(g));

        Assert.True(_vm.SetGameOptions("mw4", GameMode.Inherit, false, "", "", "").Ok); // 기본값과 빈 이름이면 키가 사라짐
        string text = File.ReadAllText(Path.Combine(_dir, "config.json"));
        foreach (string key in new[] { "\"mode\"", "paused", "display_name" })
        {
            Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        }

        Assert.Equal(string.Empty, ManageViewModel.PolicyText(new ConfigEditor(_dir).Load()!.Games.Single()));
    }

    [Fact]
    public void SetGameOptionsRejectsABadNameWithoutChangingAnything()
    {
        Assert.True(_vm.AddGame(Game("mw4")).Ok);
        byte[] before = ConfigBytes();

        ActionResult bad = _vm.SetGameOptions("mw4", GameMode.Off, true, "a\tb", "", "");
        ActionResult missing = _vm.SetGameOptions("nope", GameMode.Off, true, "", "", "");

        Assert.False(bad.Ok);
        Assert.False(missing.Ok);
        Assert.Equal(before, ConfigBytes());
    }

    [Fact]
    public void SettingsScreenSavesAreDeniedLikeOtherEditsWhenTheFolderIsNotWritable()
    {
        Assert.True(_vm.AddGame(Game("a")).Ok);
        byte[] before = ConfigBytes();
        Directory.CreateDirectory(Path.Combine(_dir, "config.json.tmp")); // 관리자 권한이 없을 때를 흉내

        ActionResult options = _vm.SetGameOptions("a", GameMode.Off, false, "", "", "");
        ActionResult auto = _vm.ApplyAuto(Plain() with { StartStream = false, Advanced = Adv(games: "3") });

        Assert.False(options.Ok);
        Assert.False(auto.Ok);
        Assert.Contains("관리자 권한으로 트레이를 다시 실행", options.Message, StringComparison.Ordinal);
        Assert.Contains("관리자 권한으로 트레이를 다시 실행", auto.Message, StringComparison.Ordinal);
        Assert.Equal(before, ConfigBytes());
    }

    [Fact]
    public void PrepareGame_보내고_오류번호별_안내를_고른다()
    {
        Assert.True(_vm.PrepareGame().Ok);
        Assert.Equal(1, _service.Prepares);

        foreach ((int code, string text) in new[] { (5, "권한이 없음"), (1062, "실행 중이 아님"), (1053, "응답하지 않음"), (9, "(9)") })
        {
            _service.PrepareError = code;
            ActionResult r = _vm.PrepareGame();
            Assert.False(r.Ok);
            Assert.Contains(text, r.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void 설치_프로그램은_상주_서비스에_사용자_정의_제어_권한만_더한다()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "packaging", "windows", "aster.iss")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        string iss = File.ReadAllText(Path.Combine(dir, "packaging", "windows", "aster.iss"));
        Assert.Contains("sdshow {#ResidentName}", iss, StringComparison.Ordinal);
        Assert.Contains("(A;;CR;;;IU)", iss, StringComparison.Ordinal);
        Assert.DoesNotContain("(A;;RP", iss, StringComparison.Ordinal);
        Assert.DoesNotContain("(A;;WP", iss, StringComparison.Ordinal);
        Assert.Equal(128, ScmServiceControl.PrepareGameCommand);
    }

    internal sealed class FakeService : IServiceControl
    {
        public ServiceState State { get; set; } = ServiceState.Stopped;

        public int Starts { get; private set; }

        public int Stops { get; private set; }

        public string? Version { get; set; }

        public bool Cancel { get; set; }

        public int Prepares { get; private set; }

        public int PrepareError { get; set; }

        public void RequestPrepareGame()
        {
            Prepares++;
            if (PrepareError != 0)
            {
                throw new System.ComponentModel.Win32Exception(PrepareError);
            }
        }

        public ServiceState Query() => State;

        public string? InstalledVersion() => Version;

        public void RequestStart() => Starts++;

        public void RequestStop()
        {
            Stops++;
            Throw();
        }

        public void RequestInstall(string serviceExe, string dataDir)
        {
        }

        public void RequestUninstall()
        {
        }

        private void Throw()
        {
            if (Cancel)
            {
                throw new System.ComponentModel.Win32Exception(1223);
            }
        }
    }

    internal sealed class FakeStreamer : IGameStreamer
    {
        public List<string> Streamed { get; } = [];

        public bool Fail { get; set; }

        public StreamStats Stream(GameSettings game)
        {
            if (Fail)
            {
                throw new IOException("boom");
            }

            Streamed.Add(game.Name);
            return new StreamStats(1 << 20, 1, 0, 0.01);
        }
    }

    internal sealed class FakeShell : IShell
    {
        public string? Opened { get; private set; }

        public void Open(string path) => Opened = path;
    }

    internal sealed class MemoryLog : ILog
    {
        public List<string> Lines { get; } = [];

        public void Write(LogLevel level, string message, Exception? exception = null) => Lines.Add(message);
    }
}
