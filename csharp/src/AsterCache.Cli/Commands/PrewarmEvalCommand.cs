using System.Diagnostics;
using System.Globalization;
using System.Text;
using AsterCache.Core.Json;
using AsterCache.Core.Model;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Windows;

namespace AsterCache.Cli.Commands;

/// <summary>
/// 지금 있는 기록 (회차별 논리 추적 기록·디스크 읽기 집계·초 단위 기록) 만으로, 앞선 플레이들로 배워 다음 플레이에 적용했을 때의
/// 로딩 구간 제때 비율·쓰이지 않은 읽기의 비율·읽는 시간을 방식 셋 (지금 방식의 잰 값, 틈 읽기만, 미리 예열하고 틈에서 캐시에 없는 것만 채움) 에 대해 냅니다.
/// 게임 데이터 파일은 읽지 않고 (파일 속성·배치 조회만) 입력 기록을 고치지 않으며 출력은 새 파일에만 씁니다. 서비스 동작과 무관한 읽기 전용 평가입니다.
/// </summary>
internal static class PrewarmEvalCommand
{
    private const double Mib = 1048576;
    private const long Block = LoadBoundaries.Block;

    /// <summary>미리 예열한 핫 범위 목록 가운데 게임이 시작될 때 남아 있던 비율: 2026-12-02 00:59:17 서비스 로그의 시작 예열 5,324/11,936 MiB (플레이 한 번의 관측).</summary>
    private const double ObservedResidentShare = 5324d / 11936;

    public static readonly ArgOption[] Options =
    [
        new("game", Required: true),
        new("data-dir"),
        new("min-history", Type: ArgType.Int, Default: "3"),
        new("max-plays", Type: ArgType.Int, Default: "8"), // LoadPhaseRules.ReadPlays 와 같은 값
        new("layout", Default: "current", Choices: ["current", "none"]),
        new("seek", Default: "calibrated", Choices: ["calibrated", "near8"]),
        new("seek-ms", Type: ArgType.Double),
        new("transfer-mbps", Type: ArgType.Double),
        new("gap", Default: "q25"),
        new("rule", Default: "default", Choices: ["default", "plain2"]),
        new("json"),
    ];

    /// <summary>설정 파일 읽기와 장치 보정값 읽기 (테스트가 바꿈). 보정값은 plan estimate 와 같은 읽기 전용 경로입니다.</summary>
    internal static Func<string, AsterSettings> SettingsReader { get; set; } = path => AntiCheatGuard.Load(path, Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "plans"));

    internal static Func<string, string, RelocationEstimateCommand.DeviceCalibrationValues?> CalibrationReader { get; set; } = (dataDir, root) => RelocationEstimateCommand.CalibrationReader(dataDir, root);

    /// <summary>등록 게임이 실행 중인지 (배치 조회 단계를 거절하는 데 씀). 테스트가 바꿉니다.</summary>
    internal static Func<GameSettings, bool> GameRunning { get; set; } = g => OrbitBenchCommand.GameRunning(g);

    private sealed record FileMeta(long Length, IReadOnlyList<Extent>? Extents, int Cluster);

    /// <summary>입력을 읽다가 등록 게임이 실행 중인 것을 알았을 때.</summary>
    private sealed class GameRunningException(string name) : Exception(name);

    public static int Run(ParsedArgs a, TextWriter stdout)
    {
        var clock = Stopwatch.StartNew();
        string game = a.Text("game")!;
        string dataDir = PathText.Str(a.Text("data-dir") ?? SettingsStore.DefaultDataDir);
        string plans = Path.Combine(dataDir, "plans");
        string seriesDir = Path.Combine(dataDir, "play_series");
        long minHistory = a.Int("min-history") ?? 3;
        long maxPlays = a.Int("max-plays") ?? LoadPhaseRules.ReadPlays;
        if (minHistory < 1 || maxPlays < 2)
        {
            throw new ArgException("--min-history must be at least 1 and --max-plays at least 2");
        }

        (LoadPhaseGapMode gapMode, double? fixedGap) = ParseGap(a.Text("gap")!);
        LoadPhaseSetRule rule = a.Text("rule") == "plain2" ? LoadPhaseSetRule.Plain2 : LoadPhaseSetRule.Default;
        string? jsonPath = CheckOutputPath(a.Text("json"), dataDir, plans, seriesDir);
        bool useLayout = a.Text("layout") == "current";
        string config = Path.Combine(dataDir, "config.json");
        AsterSettings? settings = File.Exists(config) ? SettingsReader(config) : null;
        GameSettings? registered = settings?.Games.FirstOrDefault(g => string.Equals(g.Name, game, StringComparison.OrdinalIgnoreCase));
        if (useLayout)
        {
            if (registered is null)
            {
                throw new ArgException("--layout current needs the game to be registered in config.json (or use --layout none)");
            }

            if (AntiCheatGuard.RefuseTrace(stdout, registered.OriginRoot, registered.ExeNames) is { } refused)
            {
                return refused;
            }

            if (settings!.Games.FirstOrDefault(GameRunning) is { } running)
            {
                return RunningError(stdout, running.Name);
            }
        }

        LoadPhaseDisk disk = ReadDisk(a, dataDir, registered);
        var table = new LoadPhasePaths();
        var skipped = new List<(string Id, string Reason)>();
        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(plans, seriesDir, game, (int)maxPlays, table, skipped, knownGameNames: settings?.Games.Select(g => g.Name).ToArray() ?? [game]);
        List<LoadPhaseRecord> phases = [.. plays.SelectMany(p => p.Phases)];
        Func<long, IReadOnlyList<LoadPhaseSegment>> segments = key => [new LoadPhaseSegment(Synthetic(key), Block)];
        var notes = new List<string>();
        if (useLayout)
        {
            try
            {
                segments = ApplyFiles(phases, table, () => settings!.Games.FirstOrDefault(GameRunning)?.Name, notes);
            }
            catch (GameRunningException e)
            {
                return RunningError(stdout, e.Message);
            }
        }
        else
        {
            notes.Add("layout none: files are not queried, so sparse, missing, rewritten and other-volume files are not left out and chunks follow path and offset order");
        }

        double ramMib = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / Mib;
        Func<long, double> hash = key => PathHash(table.Paths[(int)(key >> 32)], key & 0xFFFFFFFFL);
        var options = new LoadPhaseEvalOptions(rule, (int)minHistory, disk, segments, ramMib, gapMode, fixedGap, [0, ObservedResidentShare, 0.5, 1], hash);
        var results = new List<LoadPhaseEvalPlay>();
        foreach (IGrouping<string, LoadPhaseRecord> key in phases.GroupBy(p => p.Key))
        {
            results.AddRange(LoadPhaseEval.Evaluate([.. key.Select(p => new LoadPhasePlay(p.Id, p.WindowS, p.GapS, p.Need, p.DiskWaited, p.Seconds, p.ServiceReadMib, p.DiskNote))], options));
        }

        List<LoadPhaseMethodSummary> summary = LoadPhaseEval.Summarize(results);
        double peakMib = Process.GetCurrentProcess().PeakWorkingSet64 / Mib;
        notes.AddRange(Counts(results));

        stdout.Write(Table(game, plays, phases, skipped, disk, options, results, summary, notes, clock.Elapsed.TotalSeconds, peakMib));
        if (jsonPath is not null)
        {
            using var file = new FileStream(jsonPath, FileMode.CreateNew, FileAccess.Write); // 이미 있으면 덮어쓰지 않고 실패
            byte[] bytes = new UTF8Encoding(false).GetBytes(PyJson.Dumps(Json(game, plays, phases, skipped, disk, options, results, summary, notes, clock.Elapsed.TotalSeconds, peakMib), indent: 1, ensureAscii: false) + "\n");
            file.Write(bytes);
        }

        return results.Count == 0 ? 1 : 0;
    }

    private static int RunningError(TextWriter stdout, string name) =>
        AsterCli.Emit(stdout, new JObject { { "error", "game_running" }, { "game", name }, { "detail", "a registered game is running; use --layout none or quit it" } }, 1);

    /// <summary>--json 은 새 파일만 받습니다: 이미 있는 파일, 계획 폴더·초 단위 기록 폴더 안, 설정 파일은 거부합니다 (입력 기록을 덮어쓰지 않음).</summary>
    private static string? CheckOutputPath(string? path, string dataDir, string plans, string seriesDir)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string full = Path.GetFullPath(PathText.Str(path));
        bool Inside(string folder) => full.StartsWith(Path.GetFullPath(folder).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        if (File.Exists(full) || Directory.Exists(full) || Inside(plans) || Inside(seriesDir) || string.Equals(full, Path.GetFullPath(Path.Combine(dataDir, "config.json")), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgException("--json must name a new file outside the plans and play_series folders; it never overwrites a file");
        }

        return full;
    }

    private static (LoadPhaseGapMode Mode, double? Fixed) ParseGap(string text)
    {
        if (text == "q25")
        {
            return (LoadPhaseGapMode.Q25, null);
        }

        if (text == "min")
        {
            return (LoadPhaseGapMode.Min, null);
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 && double.IsFinite(seconds))
        {
            return (LoadPhaseGapMode.Q25, seconds);
        }

        throw new ArgException("--gap must be q25, min or a positive number of seconds");
    }

    private static LoadPhaseDisk ReadDisk(ParsedArgs a, string dataDir, GameSettings? game)
    {
        RelocationEstimateCommand.DeviceCalibrationValues? calibration = game is null ? null : CalibrationReader(dataDir, game.OriginRoot);
        double? seekMs = a.Double("seek-ms") ?? calibration?.SeekHatMs;
        double? mbps = a.Double("transfer-mbps") ?? calibration?.ThroughputMBps;
        if (seekMs is not > 0 || mbps is not > 0)
        {
            throw new ArgException("no calibrated disk model for this game: give --seek-ms and --transfer-mbps");
        }

        return new LoadPhaseDisk(seekMs.Value, mbps.Value, a.Text("seek") == "near8");
    }

    /// <summary>레이아웃을 모를 때 쓰는 가짜 물리 위치: 파일마다 떨어진 구역에 오프셋 순으로 놓습니다.</summary>
    private static long Synthetic(long key) => (1L << 50) + ((key >> 32) << 36) + ((key & 0xFFFFFFFFL) * Block);

    /// <summary>경로 (대소문자 무시) 와 블록 번호로 정하는 0~1 값. 읽는 플레이가 늘어 파일 번호가 달라져도 같은 블록은 같은 값입니다.</summary>
    private static double PathHash(string path, long block)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in path.ToUpperInvariant())
        {
            h = (h ^ c) * 1099511628211UL;
        }

        return LoadPhaseEval.Unit((long)h ^ (block * 0x9E3779B97F4A7C1L));
    }

    /// <summary>
    /// 지금 파일의 속성·크기·배치를 조회해 스파스·없어진·다른 볼륨·파일 끝을 넘는 블록을 빼고 (파일 데이터는 읽지 않음), 블록마다 물리 조각을 돌려주는 함수를 만듭니다.
    /// 조회는 파일 상태에 대한 것이라 플레이 기록이 아니며 모든 구간에 같게 적용됩니다. 조회 사이사이 등록 게임이 실행 중인지 다시 확인하고 실행 중이면 GameRunningException 입니다.
    /// </summary>
    private static Func<long, IReadOnlyList<LoadPhaseSegment>> ApplyFiles(List<LoadPhaseRecord> phases, LoadPhasePaths table, Func<string?> runningGame, List<string> notes)
    {
        int[] ids = [.. phases.SelectMany(p => p.Need.Keys).Select(k => (int)(k >> 32)).Distinct()];
        var metas = new Dictionary<int, FileMeta>();
        var reason = new Dictionary<int, string>();
        string? volume = ids.Select(id => Path.GetPathRoot(table.Paths[id])?.ToUpperInvariant()).GroupBy(r => r).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        int visited = 0;
        foreach (int id in ids)
        {
            if (visited++ % 64 == 0 && runningGame() is { } name)
            {
                throw new GameRunningException(name);
            }

            string path = table.Paths[id];
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if (!string.Equals(Path.GetPathRoot(path)?.ToUpperInvariant(), volume, StringComparison.Ordinal))
                {
                    reason[id] = "other volume";
                }
                else if (FileGuards.IsSparse(path))
                {
                    reason[id] = "sparse";
                }
                else if ((attributes & FileAttributes.Directory) != 0)
                {
                    reason[id] = "not a file";
                }
                else
                {
                    metas[id] = new FileMeta(new FileInfo(path).Length, FileLayout.AllocatedExtents(path), FileLayout.ClusterBytes(path) ?? 0);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                reason[id] = "missing";
            }
        }

        notes.Add($"files queried {ids.Length}: left out {reason.Values.Count(r => r == "missing")} missing, {reason.Values.Count(r => r == "sparse")} sparse, {reason.Values.Count(r => r == "other volume")} on another volume; blocks past the current end of a file are dropped");
        foreach (LoadPhaseRecord p in phases)
        {
            var removed = new Dictionary<string, int>();
            foreach (long key in p.Need.Keys.ToList())
            {
                int id = (int)(key >> 32);
                string? why = reason.TryGetValue(id, out string? r) ? r : metas.TryGetValue(id, out FileMeta? m) && (key & 0xFFFFFFFFL) > (m.Length - 1) / Block ? "past end" : null;
                if (why is not null)
                {
                    p.Need.Remove(key);
                    p.DiskWaited?.Remove(key);
                    removed[why] = removed.GetValueOrDefault(why) + 1;
                }
            }

            p.FileNote = removed.Count == 0 ? null : "left out blocks: " + string.Join(", ", removed.Select(kv => $"{kv.Value} {kv.Key}"));
        }

        return key =>
        {
            int id = (int)(key >> 32);
            long offset = (key & 0xFFFFFFFFL) * Block;
            if (!metas.TryGetValue(id, out FileMeta? m) || m.Extents is not { Count: > 0 } extents || m.Cluster <= 0)
            {
                return [new LoadPhaseSegment(Synthetic(key), Block)];
            }

            long end = Math.Min(offset + Block, m.Length);
            var pieces = new List<LoadPhaseSegment>();
            foreach (Extent e in extents)
            {
                long from = Math.Max(offset, e.Vcn * m.Cluster);
                long to = Math.Min(end, (e.Vcn + e.Clusters) * m.Cluster);
                if (from < to)
                {
                    pieces.Add(new LoadPhaseSegment((e.Lcn * m.Cluster) + (from - (e.Vcn * m.Cluster)), to - from));
                }
            }

            return pieces.Count == 0 || pieces.Sum(s => s.Length) != end - offset ? [new LoadPhaseSegment(Synthetic(key), Block)] : pieces;
        };
    }

    private static IEnumerable<string> Counts(List<LoadPhaseEvalPlay> results)
    {
        int notComparable = results.Count(r => r.Methods[0].TimelyShare is null);
        int withheld = results.Count(r => r.GapBudgetS is null);
        yield return $"evaluated phases {results.Count}: {notComparable} not comparable with the current method (no usable disk summary), {withheld} with the gap budget withheld (fewer than {LoadPhaseRules.MinGapObservations} earlier gap observations)";
        foreach (LoadPhaseEvalPlay r in results.Where(r => r.Methods[0].TimelyShare is null))
        {
            yield return $"  {r.Id}: not comparable ({r.Methods[0].Note})";
        }
    }

    private static string Pct(double? v) => v is { } x ? (x * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "n/a";

    private static string Num(double? v, string format = "0.0") => v is { } x ? x.ToString(format, CultureInfo.InvariantCulture) : "n/a";

    private static string Table(string game, List<LoadPhasePlayRecord> plays, List<LoadPhaseRecord> phases, List<(string Id, string Reason)> skipped, LoadPhaseDisk disk, LoadPhaseEvalOptions o,
        List<LoadPhaseEvalPlay> results, List<LoadPhaseMethodSummary> summary, List<string> notes, double seconds, double peakMib)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"prewarm-eval {game}: {plays.Count} plays read in time order, {phases.Count} phases, {results.Count} evaluated (history {o.MinHistory}-{LoadPhaseRules.HistoryPlays} phases of the same key), disk model seek {disk.SeekMs:0.0} ms{(disk.NearSeek ? " (near seeks 8 ms)" : string.Empty)} / {disk.MBps:0.0} MB/s, RAM {o.RamMib:0} MiB, {seconds:0.0} s, peak {peakMib:0} MiB");
        foreach ((string id, string reason) in skipped)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  skipped {id}: {reason}");
        }

        foreach (LoadPhaseRecord p in phases)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {p.Id}: need {p.Need.Count * 64d / 1024:0} MiB, window {p.WindowS:0} s ({p.WindowSource}), gap {Num(p.GapS)} s, disk summary {(p.DiskWaited is null ? "not usable (" + (p.DiskNote ?? "none") + ")" : "yes")}, per-second record {(p.Seconds is null ? "none" : "yes")}{(p.FileNote is null ? string.Empty : "; " + p.FileNote)}");
        }

        sb.AppendLine();
        sb.AppendLine("phase           history  need MiB  set MiB  gap s  gap obs  budget s | method            timely  start   waste   read s  pre-read s  loaded MiB  peak MiB  evicted MiB");
        foreach (LoadPhaseEvalPlay p in results)
        {
            bool first = true;
            foreach (LoadPhaseMethodResult m in p.Methods)
            {
                string head = first ? $"{p.Id,-15} {p.HistoryPlays,7}  {p.NeedMib,8:0}  {p.SetMib,7:0}  {Num(p.GapS),5}  {p.GapObservations,7}  {(p.GapBudgetS is null ? "withheld" : Num(p.GapBudgetS)),8}" : new string(' ', 70);
                sb.AppendLine(CultureInfo.InvariantCulture, $"{head} | {m.Name,-17} {Pct(m.TimelyShare),7} {Pct(m.StartShare),7} {Pct(m.WasteShare),7} {Num(m.ReadSeconds),7} {Num(m.PreReadSeconds),10} {Num(m.LoadedMib, "0"),11} {Num(m.PeakMib, "0"),9} {Num(m.EvictedMib, "0"),12}{(m.Note is null ? string.Empty : "  (" + m.Note + ")")}");
                first = false;
            }
        }

        sb.AppendLine();
        sb.AppendLine("medians over evaluated phases:");
        sb.AppendLine("method             phases  timely  start   waste   read s  not below current  start minus current (median / min)");
        foreach (LoadPhaseMethodSummary s in summary)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{s.Name,-18} {s.Plays,6} {Pct(s.MedianTimely),7} {Pct(s.MedianStart),7} {Pct(s.MedianWaste),7} {Num(s.MedianReadSeconds),7}  {s.NotBelowCurrent}/{s.Comparable,-15} {Pct(s.MedianStartMinusCurrent)} / {Pct(s.MinStartMinusCurrent)}");
        }

        foreach (string note in notes.Concat(Assumptions))
        {
            sb.AppendLine((note.StartsWith("  ", StringComparison.Ordinal) ? string.Empty : "note: ") + note);
        }

        return sb.ToString();
    }

    private static readonly string[] Assumptions =
    [
        "current: share of need blocks whose first logical read had no matching disk read (first disk read of the block from 1 s before to 10 s after the first logical read); only this and the service reads are measured, every other column is n/a for it",
        "order: plays are ordered by the time in their I/O summary; plays without a summary of their own trace cannot be ordered and are left out; each phase learns only from earlier phases of the same key (order of the phase in the play, executable)",
        "gap-only and preloaded: modelled with the disk model, not measured; a read range counts only if it finishes before the bulk read starts; read time, loaded amount, waste and memory all use the same read ranges (filler blocks between set blocks included, split at file and extent boundaries)",
        "preloaded-N%: the precise set is assumed to have been loaded earlier and N% of its blocks (chosen by a hash of the file path and offset) still resident when the executable starts; the rest is read in the gap. 45% is the share observed once in the service log (5,324 of 11,936 MiB of the old hot set)",
        "eviction: unused loaded blocks are dropped oldest first when available memory minus the game's remaining growth (this phase's own peak working set) falls below them",
        "file state (sparse, missing, past end, other volume) is read from the files as they are now, not from play records",
    ];

    private static JObject Json(string game, List<LoadPhasePlayRecord> plays, List<LoadPhaseRecord> phases, List<(string Id, string Reason)> skipped, LoadPhaseDisk disk, LoadPhaseEvalOptions o,
        List<LoadPhaseEvalPlay> results, List<LoadPhaseMethodSummary> summary, List<string> notes, double seconds, double peakMib) => new()
        {
            { "version", 2L },
            { "game", game },
            { "elapsed_s", seconds },
            { "peak_working_set_mib", peakMib },
            { "ram_mib", o.RamMib },
            { "disk_model", new JObject { { "seek_ms", disk.SeekMs }, { "mbps", disk.MBps }, { "near_seek_8ms", disk.NearSeek } } },
            { "min_history", (long)o.MinHistory },
            { "plays", plays.Select(p => (object?)new JObject { { "run", (long)p.Run }, { "session_id", p.SessionId }, { "observed_at_utc", p.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture) } }).ToList() },
            { "inputs", phases.Select(p => (object?)new JObject
                {
                    { "id", p.Id },
                    { "run", (long)p.Run },
                    { "key", p.Key },
                    { "window_s", p.WindowS },
                    { "window_source", p.WindowSource },
                    { "gap_s", p.GapS },
                    { "need_mib", p.Need.Count * 64d / 1024 },
                    { "disk_summary_usable", p.DiskWaited is not null },
                    { "disk_summary_note", p.DiskNote },
                    { "per_second_record", p.Seconds is not null },
                    { "service_read_mib", p.ServiceReadMib },
                    { "file_note", p.FileNote },
                }).ToList() },
            { "skipped", skipped.Select(s => (object?)new JObject { { "id", s.Id }, { "reason", s.Reason } }).ToList() },
            { "phases", results.Select(p => (object?)new JObject
                {
                    { "id", p.Id },
                    { "history_phases", (long)p.HistoryPlays },
                    { "need_mib", p.NeedMib },
                    { "set_mib", p.SetMib },
                    { "window_s", p.WindowS },
                    { "gap_s", p.GapS },
                    { "gap_observations", (long)p.GapObservations },
                    { "gap_budget_s", p.GapBudgetS },
                    { "methods", p.Methods.Select(m => (object?)new JObject
                        {
                            { "name", m.Name },
                            { "timely_share", m.TimelyShare },
                            { "start_share", m.StartShare },
                            { "waste_share", m.WasteShare },
                            { "read_s", m.ReadSeconds },
                            { "pre_read_s", m.PreReadSeconds },
                            { "loaded_mib", m.LoadedMib },
                            { "peak_unused_mib", m.PeakMib },
                            { "evicted_mib", m.EvictedMib },
                            { "note", m.Note },
                        }).ToList() },
                }).ToList() },
            { "summary", summary.Select(s => (object?)new JObject
                {
                    { "name", s.Name },
                    { "phases", (long)s.Plays },
                    { "median_timely", s.MedianTimely },
                    { "median_start", s.MedianStart },
                    { "median_waste", s.MedianWaste },
                    { "median_read_s", s.MedianReadSeconds },
                    { "not_below_current", (long)s.NotBelowCurrent },
                    { "comparable", (long)s.Comparable },
                    { "median_start_minus_current", s.MedianStartMinusCurrent },
                    { "min_start_minus_current", s.MinStartMinusCurrent },
                }).ToList() },
            { "notes", notes.Concat(Assumptions).Select(n => (object?)n).ToList() },
        };
}
