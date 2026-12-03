using System.Globalization;
using AsterCache.Core.Apply;
using AsterCache.Core.Json;
using AsterCache.Core.Plan;

namespace AsterCache.Core.Settings;

/// %ProgramData%\AsterCache\config.json 읽기와 검증. 설정 파일은 신뢰 경계라 알려진 키만, 정확한 형으로만 받습니다.
/// plan·trace 는 plansDir (관리자·SYSTEM 전용 ACL 폴더) 안에 있어야 하고, origin_root 는 allowed_roots 중 하나 안에 있어야 합니다.
public static class SettingsStore
{
    public const int DefaultPollMs = 50;
    public const int DefaultReapplyMinutes = 1440;
    public const int DefaultMaxStreamMib = 4096;
    public const int DefaultMaxZoneMib = 2048;
    public const string DefaultSource = "manual";

    /// 프로세스 시작 감지: "poll" (기본, 지연이 짧음) 또는 "etw" (관리자, 실시간 세션이라 지연이 더 길 수 있음).
    public const string DefaultWatcher = "poll";

    /// 화면·명령줄 언어: "auto" (OS 표시 언어를 따름, 기본), "ko", "en".
    public const string DefaultLanguage = "auto";
    public const long MaxFileBytes = 1 << 20;
    public const int MaxGames = 32;

    private static readonly string[] TopKeys = ["games", "poll_ms", "watcher", "language", "auto", "max_zone_mib", "riot", "update", "memory", "play"];
    private static readonly string[] MemoryKeys = ["background_yield", "standby_ladder", "background_io_priority", "background_cpu_priority", "keep_hold", "keep_hold_written_files", "keep_sparse", "background_yield_fast", "background_in_use_memory_priority", "hold_floor_mib"];
    private static readonly string[] PlayKeys = ["frame_times", "series"];
    private static readonly string[] RiotKeys = ["champ_select_prewarm", "champ_select_budget_mib"];
    private static readonly string[] GameKeys =
        ["name", "exe_names", "trace", "plan", "origin_root", "allowed_roots", "volume_label", "reapply_interval_minutes", "prewarm", "max_stream_mib", "source", "anticheat", "display_name", "display_names", "mode", "paused", "layout"];
    private static readonly string[] AutoKeys =
    [
        "enabled", "discover", "trace", "relocate", "prewarm_recent", "idle_minutes", "trace_cap_seconds", "trace_cap_mib", "start_stream_cap_seconds", "trace_late_interval_min", "trace_late_window_seconds", "trace_late_windows",
        "max_relocations_per_day", "trace_runs", "trace_merge_min_mib", "trace_target_coverage", "trace_runs_max", "ignore_exes", "rewarm_minutes", "idle_seconds", "learn", "full_prewarm", "full_prewarm_max_mib", "engine_profiles", "shared_profiles",
        "ssd_tier", "post_update_delay_min", "recovery_max_min", "recovery_hard_max_min", "relocate_chunk_mib", "relocate_parallel", "relocate_io_priority", "relocate_verify", "relocate_order", "relocate_layout", "max_relocate_gib_per_day", "post_relocate_recovery", "keep_awake", "keep_stream_on_game_start", "load_boundary", "restream_cooldown_min", "quick_exit_seconds", "rewarm_after_exit_min", "startup_warm_games", "startup_warm_max_mib",
        "start_stream_enabled", "stage_stream_enabled", "load_phase_prewarm_enabled", "io_summary_enabled", "relocate_hours", "idle_read_gib_per_day",
    ];
    private static readonly string[] PrewarmKeys = ["on_service_start", "trigger_exes", "min_free_ram_mib", "cooldown_min", "pin", "max_cache_mib"];
    private static readonly string[] UpdateKeys = ["mode", "prerelease"];
    private static readonly string[] LearnKeys = ["enabled", "window_mib", "max_total_mib", "mode", "saturation_mbps"];
    private static readonly string[] SharedProfilesKeys = ["enabled", "url"];
    private static readonly string[] SsdTierKeys = ["enabled", "budget_gib", "root"];
    private const int MaxUrlChars = 2048;
    public const int MaxDisplayChars = 128;

    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AsterCache");

    public static AsterSettings Load(string configPath, string plansDir)
    {
        if (new FileInfo(configPath).Length > MaxFileBytes)
        {
            throw new SettingsException("config: file too large");
        }

        try
        {
            return Parse(JsonRead.ReadFile(configPath), plansDir);
        }
        catch (PyValueException e)
        {
            throw new SettingsException("config: " + e.Message);
        }
    }

    /// 언어만 느슨하게 읽습니다 (명령줄·트레이가 시작할 때 쓰며, 다른 칸이 잘못돼도 언어는 읽음). "ko"/"en" 이 아니거나 읽지 못하면 null.
    public static string? ReadLanguage(string configPath)
    {
        try
        {
            return File.Exists(configPath) && new FileInfo(configPath).Length <= MaxFileBytes && JsonRead.ReadFile(configPath) is JObject o
                && o.TryGetValue("language", out object? v) && v is "ko" or "en" ? (string)v : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    public static AsterSettings Parse(string json, string plansDir)
    {
        try
        {
            return Parse(JsonRead.Parse(json), plansDir);
        }
        catch (PyValueException e)
        {
            throw new SettingsException("config: " + e.Message);
        }
    }

    private static AsterSettings Parse(object? root, string plansDir)
    {
        JObject top = root as JObject ?? throw new SettingsException("config: object expected");
        Unknown(top, TopKeys, "config");
        string watcher = DefaultWatcher;
        if (top.TryGetValue("watcher", out object? w))
        {
            watcher = w is "etw" or "poll" ? (string)w : throw new SettingsException("watcher: \"etw\" or \"poll\" expected");
        }

        string language = DefaultLanguage;
        if (top.TryGetValue("language", out object? lang))
        {
            language = lang is "auto" or "ko" or "en" ? (string)lang : throw new SettingsException("language: \"auto\", \"ko\" or \"en\" expected");
        }

        AutoSettings auto = top.TryGetValue("auto", out object? au) ? ParseAuto(au) : AutoSettings.Default;
        RiotSettings riot = top.TryGetValue("riot", out object? rt) ? ParseRiot(rt) : RiotSettings.Default;
        MemorySettings memory = top.TryGetValue("memory", out object? mem) ? ParseMemory(mem) : MemorySettings.Default;
        PlaySettings play = top.TryGetValue("play", out object? pl) ? ParsePlay(pl) : PlaySettings.Default;
        UpdateSettings update = top.TryGetValue("update", out object? up) ? ParseUpdate(up) : UpdateSettings.Default;
        bool zoneAuto = top.TryGetValue("max_zone_mib", out object? mz) && mz is "auto";
        int maxZone = top.ContainsKey("max_zone_mib") && !zoneAuto ? Int(top["max_zone_mib"], "max_zone_mib", 64, 65536) : DefaultMaxZoneMib;
        int poll = top.ContainsKey("poll_ms") ? Int(top["poll_ms"], "poll_ms", 50, 5000) : DefaultPollMs;
        if (!top.TryGetValue("games", out object? g) || g is not List<object?> games || games.Count > MaxGames)
        {
            throw new SettingsException($"games: list of 0..{MaxGames} expected"); // 빈 목록은 정상: 서비스는 대기만 함
        }

        string plans = FullPath(plansDir, "plans_dir");
        var result = new List<GameSettings>();
        for (int i = 0; i < games.Count; i++)
        {
            result.Add(ParseGame(games[i], $"games[{i}]", plans));
        }

        CheckUnique(result.Select(x => x.Name), "games: duplicate name");
        CheckUnique(result.SelectMany(x => x.ExeNames), "games: exe name used twice");
        return new AsterSettings(poll, result, watcher, language) { Auto = auto, Riot = riot, Memory = memory, Play = play, Update = update, MaxZoneMib = maxZone, MaxZoneAuto = zoneAuto };
    }

    private static RiotSettings ParseRiot(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("riot: object expected");
        Unknown(o, RiotKeys, "riot");
        RiotSettings d = RiotSettings.Default;
        bool prewarm = o.TryGetValue("champ_select_prewarm", out object? p) ? p as bool? ?? throw new SettingsException("riot.champ_select_prewarm: true or false expected") : d.ChampSelectPrewarm;
        int budget = o.TryGetValue("champ_select_budget_mib", out object? b) ? Int(b, "riot.champ_select_budget_mib", 64, 16384) : d.ChampSelectBudgetMib;
        return new RiotSettings(prewarm, budget);
    }

    private static MemorySettings ParseMemory(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("memory: object expected");
        Unknown(o, MemoryKeys, "memory");
        MemorySettings d = MemorySettings.Default;
        bool backgroundYield = o.TryGetValue("background_yield", out object? y) ? y as bool? ?? throw new SettingsException("memory.background_yield: true or false expected") : d.BackgroundYield;
        bool ladder = o.TryGetValue("standby_ladder", out object? l) ? l as bool? ?? throw new SettingsException("memory.standby_ladder: true or false expected") : d.StandbyLadder;
        bool ioPriority = o.TryGetValue("background_io_priority", out object? i) ? i as bool? ?? throw new SettingsException("memory.background_io_priority: true or false expected") : d.BackgroundIoPriority;
        bool cpuPriority = o.TryGetValue("background_cpu_priority", out object? c) ? c as bool? ?? throw new SettingsException("memory.background_cpu_priority: true or false expected") : d.BackgroundCpuPriority;
        bool keepHold = o.TryGetValue("keep_hold", out object? k) ? k as bool? ?? throw new SettingsException("memory.keep_hold: true or false expected") : d.KeepHold;
        bool keepHoldWritten = o.TryGetValue("keep_hold_written_files", out object? w) ? w as bool? ?? throw new SettingsException("memory.keep_hold_written_files: true or false expected") : d.KeepHoldWrittenFiles;
        bool keepSparse = o.TryGetValue("keep_sparse", out object? sp) ? sp as bool? ?? throw new SettingsException("memory.keep_sparse: true or false expected") : d.KeepSparse;
        bool yieldFast = o.TryGetValue("background_yield_fast", out object? yf) ? yf as bool? ?? throw new SettingsException("memory.background_yield_fast: true or false expected") : d.BackgroundYieldFast;
        bool inUseMemory = o.TryGetValue("background_in_use_memory_priority", out object? um) ? um as bool? ?? throw new SettingsException("memory.background_in_use_memory_priority: true or false expected") : d.BackgroundInUseMemoryPriority;
        // 정수가 아니면 설정 오류, 정수인데 범위 밖이면 그대로 두고 쓰는 쪽 (MemorySettings.EffectiveHoldFloorMib) 이 기본값으로 대신해 경고를 남김.
        int holdFloor = o.TryGetValue("hold_floor_mib", out object? hf) ? hf is long floor ? (int)Math.Clamp(floor, int.MinValue, int.MaxValue) : throw new SettingsException("memory.hold_floor_mib: integer expected") : d.HoldFloorMib;
        return new MemorySettings(backgroundYield, ladder, ioPriority, cpuPriority, keepHold, keepHoldWritten, keepSparse, yieldFast, inUseMemory, holdFloor);
    }

    private static PlaySettings ParsePlay(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("play: object expected");
        Unknown(o, PlayKeys, "play");
        bool frameTimes = o.TryGetValue("frame_times", out object? f) ? f as bool? ?? throw new SettingsException("play.frame_times: true or false expected") : PlaySettings.Default.FrameTimes;
        bool series = o.TryGetValue("series", out object? se) ? se as bool? ?? throw new SettingsException("play.series: true or false expected") : PlaySettings.Default.Series;
        return new PlaySettings(frameTimes, series);
    }

    private static UpdateSettings ParseUpdate(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("update: object expected");
        Unknown(o, UpdateKeys, "update");
        UpdateSettings d = UpdateSettings.Default;
        UpdateMode mode = o.TryGetValue("mode", out object? m)
            ? m switch
            {
                "auto" => UpdateMode.Auto,
                "notify" => UpdateMode.Notify,
                "off" => UpdateMode.Off,
                _ => throw new SettingsException("update.mode: \"auto\", \"notify\" or \"off\" expected"),
            }
            : d.Mode;
        bool prerelease = o.TryGetValue("prerelease", out object? p) ? p as bool? ?? throw new SettingsException("update.prerelease: true or false expected") : d.Prerelease;
        return new UpdateSettings(mode, prerelease);
    }

    private static AutoSettings ParseAuto(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("auto: object expected");
        Unknown(o, AutoKeys, "auto");
        AutoSettings d = AutoSettings.Default;
        int maxRelocateGib = OptInt(o, "max_relocate_gib_per_day", 0, 1048576, d.MaxRelocateGibPerDay);
        List<string> ignore = [];
        if (o.TryGetValue("ignore_exes", out object? ig))
        {
            if (ig is not List<object?> list || list.Count > 64)
            {
                throw new SettingsException("auto.ignore_exes: list of 0..64 expected");
            }

            ignore = list.Select((e, k) => ExeName(e, $"auto.ignore_exes[{k}]")).ToList();
            CheckUnique(ignore, "auto.ignore_exes: duplicate");
        }

        IReadOnlyList<int> hours = d.RelocateHours;
        if (o.TryGetValue("relocate_hours", out object? rh))
        {
            if (rh is not List<object?> hl || hl.Count > 24)
            {
                throw new SettingsException("auto.relocate_hours: list of 0..24 expected");
            }

            if (hl.Count > 0)
            {
                List<int> parsed = hl.Select((e, k) => Int(e, $"auto.relocate_hours[{k}]", 0, 23)).ToList();
                if (parsed.Distinct().Count() != parsed.Count)
                {
                    throw new SettingsException("auto.relocate_hours: duplicate");
                }

                hours = parsed;
            }
        }

        LearnSettings learn = o.TryGetValue("learn", out object? ln) ? ParseLearn(ln) : LearnSettings.Default;
        int recent = OptInt(o, "prewarm_recent", -1, 32, d.PrewarmRecent);
        int idleMin = OptInt(o, "idle_minutes", 1, 1440, d.IdleMinutes);
        // beta.3 트레이가 항상 쓰던 기본 (1, 3 분) 은 새 기본으로 해석 (파일은 다음 저장 때 새 형식으로 바뀜)
        bool migrated = !o.ContainsKey("learn") && o.ContainsKey("prewarm_recent") && o.ContainsKey("idle_minutes") && recent == 1 && idleMin == 3;
        if (migrated)
        {
            recent = d.PrewarmRecent;
        }

        return new AutoSettings(
            OptBool(o, "enabled", d.Enabled), OptBool(o, "discover", d.Discover), OptBool(o, "trace", d.Trace), OptBool(o, "relocate", d.Relocate),
            recent, idleMin,
            OptInt(o, "trace_cap_seconds", 30, 7200, d.TraceCapSeconds), OptInt(o, "trace_cap_mib", 64, 65536, d.TraceCapMib),
            OptInt(o, "max_relocations_per_day", 0, 24, d.MaxRelocationsPerDay), ignore)
        {
            StartStreamEnabled = OptBool(o, "start_stream_enabled", d.StartStreamEnabled),
            StageStreamEnabled = OptBool(o, "stage_stream_enabled", d.StageStreamEnabled),
            LoadPhasePrewarmEnabled = OptBool(o, "load_phase_prewarm_enabled", d.LoadPhasePrewarmEnabled),
            IoSummaryEnabled = OptBool(o, "io_summary_enabled", d.IoSummaryEnabled),
            RelocateHours = hours,
            TraceRuns = OptInt(o, "trace_runs", 1, 32, d.TraceRuns),
            StartStreamCapSeconds = OptInt(o, "start_stream_cap_seconds", 0, 7200, d.StartStreamCapSeconds),
            TraceLateIntervalMin = OptInt(o, "trace_late_interval_min", 1, 1440, d.TraceLateIntervalMin),
            TraceLateWindowSeconds = OptInt(o, "trace_late_window_seconds", 1, 7200, d.TraceLateWindowSeconds),
            TraceLateWindows = OptInt(o, "trace_late_windows", 0, 32, d.TraceLateWindows),
            TraceMergeMinMib = OptInt(o, "trace_merge_min_mib", 1, 65536, d.TraceMergeMinMib),
            TraceTargetCoverage = OptInt(o, "trace_target_coverage", 1, 100, d.TraceTargetCoverage),
            TraceRunsMax = OptInt(o, "trace_runs_max", 1, 32, d.TraceRunsMax),
            RewarmMinutes = OptInt(o, "rewarm_minutes", 0, 1440, d.RewarmMinutes),
            RestreamCooldownMin = OptInt(o, "restream_cooldown_min", 0, 1440, d.RestreamCooldownMin),
            QuickExitSeconds = OptInt(o, "quick_exit_seconds", 10, 600, d.QuickExitSeconds),
            RewarmAfterExitMin = OptInt(o, "rewarm_after_exit_min", 0, 1440, d.RewarmAfterExitMin),
            StartupWarmGames = OptInt(o, "startup_warm_games", 0, 32, d.StartupWarmGames),
            StartupWarmMaxMib = OptInt(o, "startup_warm_max_mib", 1, 1048576, d.StartupWarmMaxMib),
            PostUpdateDelayMin = OptInt(o, "post_update_delay_min", 0, 1440, d.PostUpdateDelayMin),
            RecoveryMaxMin = OptInt(o, "recovery_max_min", 1, 1440, d.RecoveryMaxMin),
            RecoveryHardMaxMin = OptInt(o, "recovery_hard_max_min", 1, 1440, d.RecoveryHardMaxMin),
            PostRelocateRecovery = o.TryGetValue("post_relocate_recovery", out object? prr) && prr is AutoSettings.RecoveryProbe or AutoSettings.RecoveryFixed or AutoSettings.RecoveryOff ? (string)prr : d.PostRelocateRecovery,
            KeepAwake = OptBool(o, "keep_awake", d.KeepAwake),
            KeepStreamOnGameStart = OptBool(o, "keep_stream_on_game_start", d.KeepStreamOnGameStart),
            LoadBoundary = OptBool(o, "load_boundary", d.LoadBoundary),
            IdleSeconds = OptInt(o, "idle_seconds", 10, 86400, d.IdleSeconds),
            IdleSecondsSet = o.ContainsKey("idle_seconds"),
            IdleMinutesSet = o.ContainsKey("idle_minutes") && !migrated,
            Migrated = migrated,
            Learn = learn,
            SharedProfiles = o.TryGetValue("shared_profiles", out object? sp) ? ParseSharedProfiles(sp) : SharedProfilesSettings.Default,
            FullPrewarm = OptBool(o, "full_prewarm", d.FullPrewarm),
            FullPrewarmMaxMib = OptInt(o, "full_prewarm_max_mib", 0, 1048576, d.FullPrewarmMaxMib),
            EngineProfiles = OptBool(o, "engine_profiles", d.EngineProfiles),
            RelocateChunkMib = OptInt(o, "relocate_chunk_mib", 1, 256, d.RelocateChunkMib),
            RelocateParallel = OptInt(o, "relocate_parallel", 1, 8, d.RelocateParallel),
            RelocateParallelSet = o.ContainsKey("relocate_parallel"),
            RelocateIoPriority = o.TryGetValue("relocate_io_priority", out object? io) && io is AutoSettings.IoLow or AutoSettings.IoNormal ? (string)io : d.RelocateIoPriority,
            RelocateVerify = o.TryGetValue("relocate_verify", out object? rv) && rv is string rvs && VerifyMode.IsValid(rvs) ? rvs : d.RelocateVerify,
            RelocateOrder = o.TryGetValue("relocate_order", out object? ro) && ro is string ros && RelocateOrder.IsValidSetting(ros) ? ros : d.RelocateOrder,
            RelocateLayout = o.TryGetValue("relocate_layout", out object? rl) && rl is string rls && RelocateLayouts.IsValid(rls) ? rls : d.RelocateLayout,
            MaxRelocateGibPerDay = maxRelocateGib,
            MaxRelocateGibPerDaySet = o.ContainsKey("max_relocate_gib_per_day") && maxRelocateGib != d.MaxRelocateGibPerDay, // 8 은 기본값으로 취급 (SMR 기본 2 유지)
            IdleReadGibPerDay = OptInt(o, "idle_read_gib_per_day", 0, 1048576, d.IdleReadGibPerDay),
            SsdTier = o.TryGetValue("ssd_tier", out object? tier) ? ParseSsdTier(tier) : SsdTierSettings.Default,
        };
    }

    private static LearnSettings ParseLearn(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("auto.learn: object expected");
        Unknown(o, LearnKeys, "auto.learn");
        LearnSettings d = LearnSettings.Default;
        bool enabled = o.TryGetValue("enabled", out object? b) ? b as bool? ?? throw new SettingsException("auto.learn.enabled: true or false expected") : d.Enabled;
        int window = o.TryGetValue("window_mib", out object? wm) ? Int(wm, "auto.learn.window_mib", 1, 1024) : d.WindowMib;
        int total = o.TryGetValue("max_total_mib", out object? mt) ? Int(mt, "auto.learn.max_total_mib", 0, 65536) : d.MaxTotalMib;
        string mode = o.TryGetValue("mode", out object? m) ? m is LearnSettings.StreamMode or LearnSettings.GapMode or LearnSettings.BoundedMode or LearnSettings.AdaptiveMode ? (string)m : throw new SettingsException("auto.learn.mode: \"stream\", \"gap\", \"bounded\" or \"adaptive\" expected") : d.Mode;
        int saturation = o.TryGetValue("saturation_mbps", out object? sm) ? Int(sm, "auto.learn.saturation_mbps", 1, 10000) : d.SaturationMbps;
        return new LearnSettings(enabled, window, total) { Mode = mode, SaturationMbps = saturation };
    }

    private static SharedProfilesSettings ParseSharedProfiles(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("auto.shared_profiles: object expected");
        Unknown(o, SharedProfilesKeys, "auto.shared_profiles");
        SharedProfilesSettings d = SharedProfilesSettings.Default;
        bool enabled = o.TryGetValue("enabled", out object? b) ? b as bool? ?? throw new SettingsException("auto.shared_profiles.enabled: true or false expected") : d.Enabled;
        string url = o.TryGetValue("url", out object? u)
            ? u is string s && s.Length <= MaxUrlChars && Uri.TryCreate(s, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
                ? s
                : throw new SettingsException("auto.shared_profiles.url: https URL expected")
            : d.Url;
        return new SharedProfilesSettings(enabled, url);
    }

    private static SsdTierSettings ParseSsdTier(object? v)
    {
        JObject o = v as JObject ?? throw new SettingsException("auto.ssd_tier: object expected");
        Unknown(o, SsdTierKeys, "auto.ssd_tier");
        SsdTierSettings d = SsdTierSettings.Default;
        bool enabled = o.TryGetValue("enabled", out object? b) ? b as bool? ?? throw new SettingsException("auto.ssd_tier.enabled: true or false expected") : d.Enabled;
        int budget = o.TryGetValue("budget_gib", out object? g) ? Int(g, "auto.ssd_tier.budget_gib", 1, 4096) : d.BudgetGib;
        string root = d.Root;
        if (o.TryGetValue("root", out object? r) && r is not SsdTierSettings.AutoRoot)
        {
            root = FullPath(r, "auto.ssd_tier.root");
            if (SamePath(root, Path.GetPathRoot(root)!))
            {
                throw new SettingsException("auto.ssd_tier.root: a whole drive is too broad");
            }
        }

        return new SsdTierSettings(enabled, budget, root);
    }

    private static bool OptBool(JObject o, string key, bool dflt) =>
        o.TryGetValue(key, out object? v) ? v as bool? ?? throw new SettingsException($"auto.{key}: true or false expected") : dflt;

    private static int OptInt(JObject o, string key, int min, int max, int dflt) =>
        o.TryGetValue(key, out object? v) ? Int(v, $"auto.{key}", min, max) : dflt;

    private static GameSettings ParseGame(object? v, string at, string plansDir)
    {
        JObject g = v as JObject ?? throw new SettingsException($"{at}: object expected");
        Unknown(g, GameKeys, at);
        string name = Str(Need(g, "name", at), $"{at}.name");
        if (name.Length > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            throw new SettingsException($"{at}.name: 1..64 chars of letters, digits, . _ -");
        }

        if (Need(g, "exe_names", at) is not List<object?> exes || exes.Count == 0 || exes.Count > 16)
        {
            throw new SettingsException($"{at}.exe_names: list of 1..16 expected");
        }

        List<string> exeNames = exes.Select((e, k) => ExeName(e, $"{at}.exe_names[{k}]")).ToList();
        CheckUnique(exeNames, $"{at}.exe_names: duplicate");
        string trace = FullPath(Need(g, "trace", at), $"{at}.trace");
        string plan = FullPath(Need(g, "plan", at), $"{at}.plan");
        foreach ((string p, string field) in new[] { (trace, "trace"), (plan, "plan") })
        {
            if (!p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || !PlanGuards.Inside(p, [plansDir], Path.GetFullPath) || SamePath(p, plansDir))
            {
                throw new SettingsException($"{at}.{field}: must be a .json file inside the plans folder");
            }
        }

        string origin = FullPath(Need(g, "origin_root", at), $"{at}.origin_root");
        if (Need(g, "allowed_roots", at) is not List<object?> roots || roots.Count == 0 || roots.Count > 16)
        {
            throw new SettingsException($"{at}.allowed_roots: list of 1..16 expected");
        }

        List<string> allowed = roots.Select((r, k) => FullPath(r, $"{at}.allowed_roots[{k}]")).ToList();
        string drive = PlanFile.SplitDrive(origin).ToUpperInvariant();
        for (int k = 0; k < allowed.Count; k++)
        {
            if (SamePath(allowed[k], Path.GetPathRoot(allowed[k])!))
            {
                throw new SettingsException($"{at}.allowed_roots[{k}]: a whole drive is too broad");
            }

            if (PlanFile.SplitDrive(allowed[k]).ToUpperInvariant() != drive)
            {
                throw new SettingsException($"{at}.allowed_roots[{k}]: must be on the same drive as origin_root");
            }
        }

        if (!PlanGuards.Inside(origin, allowed, Path.GetFullPath))
        {
            throw new SettingsException($"{at}.origin_root: outside allowed_roots");
        }

        string label = Str(Need(g, "volume_label", at), $"{at}.volume_label");
        if (label.Length > 32)
        {
            throw new SettingsException($"{at}.volume_label: 1..32 chars");
        }

        int minutes = g.ContainsKey("reapply_interval_minutes")
            ? Int(g["reapply_interval_minutes"], $"{at}.reapply_interval_minutes", 5, 10080)
            : DefaultReapplyMinutes;
        PrewarmSettings prewarm = g.TryGetValue("prewarm", out object? pw) ? ParsePrewarm(pw, $"{at}.prewarm") : PrewarmSettings.Default;
        int maxStream = g.ContainsKey("max_stream_mib") ? Int(g["max_stream_mib"], $"{at}.max_stream_mib", 64, 1 << 20) : DefaultMaxStreamMib;
        string source = DefaultSource;
        if (g.TryGetValue("source", out object? src))
        {
            source = src is "manual" or "auto" ? (string)src : throw new SettingsException($"{at}.source: \"manual\" or \"auto\" expected");
        }

        string? antiCheat = null;
        if (g.TryGetValue("anticheat", out object? ac))
        {
            antiCheat = ac is "eac" or "battleye" or "vanguard" or "kernel" or "ricochet" or "unknown"
                ? (string)ac : throw new SettingsException($"{at}.anticheat: \"eac\", \"battleye\", \"vanguard\", \"kernel\", \"ricochet\" or \"unknown\" expected");
        }

        GameMode mode = GameMode.Inherit;
        if (g.TryGetValue("mode", out object? gm))
        {
            mode = gm switch
            {
                "inherit" => GameMode.Inherit,
                "prewarm_only" => GameMode.PrewarmOnly,
                "relocate_only" => GameMode.RelocateOnly,
                "off" => GameMode.Off,
                _ => throw new SettingsException($"{at}.mode: \"inherit\", \"prewarm_only\", \"relocate_only\" or \"off\" expected"),
            };
        }

        bool paused = g.TryGetValue("paused", out object? pz) ? pz as bool? ?? throw new SettingsException($"{at}.paused: true or false expected") : false;
        string? layout = g.TryGetValue("layout", out object? lo) ? lo is string ls && RelocateLayouts.IsValid(ls) ? ls : throw new SettingsException($"{at}.layout: \"whole_file\" or \"ranges\" expected") : null;
        string? displayName = g.TryGetValue("display_name", out object? dn) ? DisplayText(dn, $"{at}.display_name") : null;
        Dictionary<string, string>? displayNames = null;
        if (g.TryGetValue("display_names", out object? dns))
        {
            JObject names = dns as JObject ?? throw new SettingsException($"{at}.display_names: object expected");
            Unknown(names, ["ko", "en"], $"{at}.display_names");
            displayNames = names.ToDictionary(kv => kv.Key, kv => DisplayText(kv.Value, $"{at}.display_names.{kv.Key}"));
        }

        return new GameSettings(name, exeNames, trace, plan, origin, allowed, label, minutes)
        {
            DisplayName = displayName,
            DisplayNames = displayNames,
            Prewarm = prewarm,
            MaxStreamMib = maxStream,
            MaxStreamSet = g.ContainsKey("max_stream_mib"),
            Source = source,
            AntiCheat = antiCheat,
            Mode = mode,
            Paused = paused,
            Layout = layout,
        };
    }

    private static PrewarmSettings ParsePrewarm(object? v, string at)
    {
        JObject o = v as JObject ?? throw new SettingsException($"{at}: object expected");
        Unknown(o, PrewarmKeys, at);
        PrewarmSettings d = PrewarmSettings.Default;
        bool onStart = o.TryGetValue("on_service_start", out object? b) ? b as bool? ?? throw new SettingsException($"{at}.on_service_start: true or false expected") : d.OnServiceStart;
        List<string> triggers = [];
        if (o.TryGetValue("trigger_exes", out object? t))
        {
            if (t is not List<object?> list || list.Count > 16)
            {
                throw new SettingsException($"{at}.trigger_exes: list of 0..16 expected");
            }

            triggers = list.Select((e, k) => ExeName(e, $"{at}.trigger_exes[{k}]")).ToList();
            CheckUnique(triggers, $"{at}.trigger_exes: duplicate");
        }

        int minFree = o.TryGetValue("min_free_ram_mib", out object? m) ? Int(m, $"{at}.min_free_ram_mib", 0, 1 << 20) : d.MinFreeRamMib;
        int cooldown = o.TryGetValue("cooldown_min", out object? c) ? Int(c, $"{at}.cooldown_min", 0, 10080) : d.CooldownMin;
        bool pin = o.TryGetValue("pin", out object? pn) ? pn as bool? ?? throw new SettingsException($"{at}.pin: true or false expected") : d.Pin;
        int maxCache = o.TryGetValue("max_cache_mib", out object? mc) ? Int(mc, $"{at}.max_cache_mib", 0, 1 << 20) : d.MaxCacheMib;
        return new PrewarmSettings(onStart, triggers, minFree, cooldown) { Pin = pin, PinSet = o.ContainsKey("pin"), MaxCacheMib = maxCache };
    }

    private static object? Need(JObject o, string key, string at) =>
        o.TryGetValue(key, out object? v) ? v : throw new SettingsException($"{at}.{key}: missing");

    private static void Unknown(JObject o, string[] known, string at)
    {
        foreach (KeyValuePair<string, object?> kv in o)
        {
            if (Array.IndexOf(known, kv.Key) < 0)
            {
                throw new SettingsException($"{at}: unknown key {kv.Key}");
            }
        }
    }

    private static string DisplayText(object? v, string field) =>
        v is string { Length: > 0 and <= MaxDisplayChars } s && !string.IsNullOrWhiteSpace(s) && !s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            ? s : throw new SettingsException($"{field}: 1..{MaxDisplayChars} chars, not blank, without control or format characters expected");

    private static string Str(object? v, string field) =>
        v is string s && s.Length > 0 ? s : throw new SettingsException($"{field}: non-empty string expected");

    private static int Int(object? v, string field, int min, int max) =>
        v is long n && n >= min && n <= max ? (int)n : throw new SettingsException($"{field}: integer {min}..{max} expected");

    private static void CheckUnique(IEnumerable<string> values, string message)
    {
        if (values.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1))
        {
            throw new SettingsException(message);
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// 파일 이름만 (경로·드라이브·스트림 표기 없음), .exe 로 끝남.
    private static string ExeName(object? v, string field)
    {
        string s = Str(v, field);
        if (s.Length > 255 || s != Path.GetFileName(s) || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || s.Length == 4)
        {
            throw new SettingsException($"{field}: bare file name ending in .exe expected");
        }

        return s;
    }

    /// 드라이브 문자 절대 경로 (X:\ 또는 X:/ 로 시작, UNC·장치 경로·상대 경로·'..' 조각 거부)를 정규화해 돌려줍니다.
    private static string FullPath(object? v, string field)
    {
        string s = Str(v, field);
        if (s.Length > 1024 || s.Length < 3 || !char.IsAsciiLetter(s[0]) || s[1] != ':' || s[2] is not ('\\' or '/')
            || s.IndexOfAny(['\0', '*', '?', '"', '<', '>', '|']) >= 0 || s.IndexOf(':', 2) >= 0
            || s.Split('\\', '/').Contains(".."))
        {
            throw new SettingsException($"{field}: absolute local path (X:\\...) without '..' expected");
        }

        string full = Path.GetFullPath(s);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }
}
