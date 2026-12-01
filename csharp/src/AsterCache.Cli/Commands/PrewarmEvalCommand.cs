using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AsterCache.Core.Json;
using AsterCache.Core.Model;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Windows;

namespace AsterCache.Cli.Commands;

/// <summary>
/// 지금 있는 기록 (회차별 논리 트레이스·디스크 읽기 집계·초 단위 기록) 만으로, 앞선 플레이들로 배워 다음 플레이에 적용했을 때의
/// 로딩 구간 제때 비율·헛읽는 비율·읽는 시간을 방식 셋 (지금 방식의 잰 값, 틈 읽기만, 미리 올려 두고 틈에서 빠진 것만 채움) 에 대해 냅니다.
/// 게임 데이터 파일은 읽지 않고 (파일 속성·배치 조회만) 입력 기록을 고치지 않으며 출력은 새 파일에만 씁니다. 서비스 동작과 무관한 읽기 전용 평가입니다.
/// </summary>
internal static class PrewarmEvalCommand
{
    private const double Mib = 1048576;
    private const long Block = LoadBoundaries.Block;

    /// <summary>한 읽기의 길이 상한: 이보다 긴 행은 깨진 기록으로 보고 그 플레이를 평가에서 뺍니다.</summary>
    private const long MaxReadBytes = 1L << 36;

    /// <summary>미리 올린 핫 집합 가운데 게임이 시작될 때 남아 있던 몫: 2026-12-02 00:59:17 서비스 로그의 시작 예열 5,324/11,936 MiB (플레이 한 번의 관측).</summary>
    private const double ObservedResidentShare = 5324d / 11936;

    public static readonly ArgOption[] Options =
    [
        new("game", Required: true),
        new("data-dir"),
        new("min-history", Type: ArgType.Int, Default: "3"),
        new("max-plays", Type: ArgType.Int, Default: "8"),
        new("layout", Default: "current", Choices: ["current", "none"]),
        new("seek", Default: "calibrated", Choices: ["calibrated", "near8"]),
        new("seek-ms", Type: ArgType.Double),
        new("transfer-mbps", Type: ArgType.Double),
        new("gap", Default: "q25"),
        new("rule", Default: "default", Choices: ["default", "plain2"]),
        new("json"),
    ];

    /// <summary>설정 파일 읽기와 장치 보정값 읽기 (시험이 바꿈). 보정값은 plan estimate 와 같은 읽기 전용 경로입니다.</summary>
    internal static Func<string, AsterSettings> SettingsReader { get; set; } = path => AntiCheatGuard.Load(path, Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "plans"));

    internal static Func<string, string, RelocationEstimateCommand.DeviceCalibrationValues?> CalibrationReader { get; set; } = (dataDir, root) => RelocationEstimateCommand.CalibrationReader(dataDir, root);

    /// <summary>등록 게임이 실행 중인지 (배치 조회 단계를 거절하는 데 씀). 시험이 바꿉니다.</summary>
    internal static Func<GameSettings, bool> GameRunning { get; set; } = g => OrbitBenchCommand.GameRunning(g);

    private sealed class PathTable
    {
        private readonly Dictionary<string, int> _ids = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Paths { get; } = [];

        public int Id(string path)
        {
            if (!_ids.TryGetValue(path, out int id))
            {
                _ids[path] = id = Paths.Count;
                Paths.Add(path);
            }

            return id;
        }

        public int? Find(string path) => _ids.TryGetValue(path, out int id) ? id : null;
    }

    /// <summary>플레이 하나가 연 구간 하나. Key 는 (그 플레이에서 구간을 연 순서, 실행 파일 이름) 입니다.</summary>
    private sealed class Phase(int run, int order, string exe)
    {
        public int Run { get; } = run;
        public int Order { get; } = order;
        public string Exe { get; } = exe;
        public string Key => $"{Order}:{Exe}";
        public string Id => $"run{Run} {Key}";
        public string WindowSource { get; set; } = string.Empty;
        public double WindowS { get; set; }
        public double? GapS { get; set; }
        public Dictionary<long, float> Need { get; } = [];
        public HashSet<long>? DiskWaited { get; set; }
        public string? DiskNote { get; set; }
        public List<PlaySecond>? Seconds { get; set; }
        public double? ServiceReadMib { get; set; }
        public string? FileNote { get; set; }
    }

    private sealed record PlayRead(int Run, string SessionId, DateTimeOffset ObservedAtUtc, List<Phase> Phases);

    private sealed record Series(string Path, DateTimeOffset StartUtc, List<double> T, List<double> GameRead, List<double> Avail, List<double> Ws, List<bool> Loading, List<double> Service, bool HasService);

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
        long maxPlays = a.Int("max-plays") ?? 8;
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
        var table = new PathTable();
        var skipped = new List<(string Id, string Reason)>();
        List<PlayRead> plays = ReadPlays(plans, seriesDir, game, (int)maxPlays, table, skipped);
        List<Phase> phases = [.. plays.SelectMany(p => p.Phases)];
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
        foreach (IGrouping<string, Phase> key in phases.GroupBy(p => p.Key))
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

    /// <summary>계획 폴더의 회차 트레이스 가운데 번호가 가장 새 maxPlays 개를 읽어, 집계에 든 시각과 세션 식별자로 순서를 정하고 같은 세션의 중복을 거릅니다 (오래된 순).</summary>
    private static List<PlayRead> ReadPlays(string plans, string seriesDir, string game, int maxPlays, PathTable table, List<(string Id, string Reason)> skipped)
    {
        var pattern = new Regex($@"^{Regex.Escape(game)}\.trace\.run(\d+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        int[] runs = Directory.Exists(plans)
            ? [.. Directory.EnumerateFiles(plans).Select(f => pattern.Match(Path.GetFileName(f))).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Order().TakeLast(maxPlays)]
            : [];
        List<Series> series = ReadSeries(seriesDir, game);
        var plays = new List<PlayRead>();
        foreach (int run in runs)
        {
            PlayRead? play = ReadPlay(run, Path.Combine(plans, $"{game}.trace.run{run}.json"), series, table, skipped, out string? reason);
            if (play is null)
            {
                skipped.Add(($"run{run}", reason!));
            }
            else
            {
                plays.Add(play);
            }
        }

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<PlayRead>();
        foreach (PlayRead p in plays)
        {
            if (seen.TryGetValue(p.SessionId, out int first))
            {
                skipped.Add(($"run{p.Run}", $"duplicate of run{first} (same session id): not counted twice"));
            }
            else
            {
                seen[p.SessionId] = p.Run;
                kept.Add(p);
            }
        }

        return [.. kept.OrderBy(p => p.ObservedAtUtc).ThenBy(p => p.SessionId, StringComparer.Ordinal)];
    }

    private static PlayRead? ReadPlay(int run, string logical, List<Series> series, PathTable table, List<(string Id, string Reason)> skipped, out string? reason)
    {
        reason = null;
        IoSummary? io = IoSummaryStore.Read(IoSummaryStore.RunPath(logical));
        if (io is null)
        {
            reason = "no I/O summary: the play order cannot be known";
            return null;
        }

        if (io.RawFingerprint is null || !string.Equals(io.RawFingerprint, IoSummaryStore.RawFingerprint(logical), StringComparison.OrdinalIgnoreCase))
        {
            reason = "the I/O summary is not of this trace (fingerprint differs): the play order cannot be known";
            return null;
        }

        TraceFileRows trace = TraceFile.Read(logical);
        if (trace.Rows is null || trace.RowError is not null)
        {
            reason = $"damaged trace ({trace.RowError?.Message ?? "not a list of reads"}): left out";
            return null;
        }

        if (trace.Rows.FirstOrDefault(e => e.Offset < 0 || e.Length < 0 || e.Length > MaxReadBytes) is { Path: not null } bad)
        {
            reason = $"damaged trace (read range out of bounds at offset {bad.Offset} length {bad.Length}): left out";
            return null;
        }

        long zeroUs = io.RawTraceZeroUs ?? 0;
        IReadOnlyList<StageMark> marks = TraceStageIndex.ReadMarks(logical) ?? [];
        long[] starts = io.TargetStartsUs is { Count: > 0 } ts ? [.. ts.Distinct().Order()] : [0];
        var phases = new List<(Phase Phase, long StartUs, long WindowUs, bool Covered)>();
        long openUntilUs = long.MinValue;
        int order = 0;
        foreach (long startUs in starts)
        {
            if (startUs < openUntilUs)
            {
                continue; // 열린 구간 안에서 다시 뜬 실행 파일은 새 구간을 열지 않음
            }

            order++;
            DateTimeOffset point = io.ObservedAtUtc.AddTicks(startUs * TimeSpan.TicksPerMicrosecond);
            Series? matched = series.LastOrDefault(s => s.StartUtc <= point && s.T.Count > 0 && (point - s.StartUtc).TotalSeconds <= s.T[^1] + 5);
            LoadPhaseSpan? span = matched is null ? null : LoadPhaseSet.Split(matched.Rows(), (point - matched.StartUtc).TotalSeconds);
            double windowS = span?.WindowS ?? LoadPhaseRules.PhaseSeconds;
            string exe = marks.Where(m => Math.Abs(((m.TMs * 1000) + zeroUs) - startUs) <= 3_000_000).Select(m => m.Exe).FirstOrDefault() ?? "?";
            var phase = new Phase(run, order, exe) { WindowS = windowS, GapS = span?.GapS, WindowSource = span is null ? "assumed 180 s" : Path.GetFileName(matched!.Path) };
            if (span is not null && matched is not null)
            {
                phase.Seconds = [.. matched.Rows().Where(s => s.T >= span.StartS && s.T <= span.StartS + windowS + 5).Select(s => s with { T = s.T - span.StartS })];
                phase.ServiceReadMib = matched.HasService ? matched.Service.Where((_, i) => matched.T[i] >= span.StartS && matched.T[i] <= span.StartS + windowS).Sum() / Mib : null;
            }

            long windowUs = (long)(windowS * 1e6);
            openUntilUs = startUs + windowUs;
            phases.Add((phase, startUs, windowUs, io.RawWindows.Any(w => w.StartedUs <= startUs && w.EndedUs >= startUs + windowUs)));
        }

        HashSet<string> excluded = new(NoCacheFiles(io).Concat((io.WriteFiles ?? []).Select(w => w.Path)), StringComparer.OrdinalIgnoreCase);
        foreach (TraceEvent e in trace.Rows)
        {
            if (e.TMs is not { } tMs || excluded.Contains(e.Path))
            {
                continue;
            }

            long abs = (tMs * 1000) + zeroUs;
            int index = phases.FindIndex(p => abs >= p.StartUs && abs < p.StartUs + p.WindowUs);
            if (index < 0)
            {
                continue;
            }

            Phase phase = phases[index].Phase;
            double t = (abs - phases[index].StartUs) / 1e6;
            int file = table.Id(e.Path);
            for (long b = e.Offset / Block; b <= (e.Offset + Math.Max(1, e.Length) - 1) / Block; b++)
            {
                long key = LoadPhaseSet.KeyOf(file, b);
                if (!phase.Need.TryGetValue(key, out float old) || old > t)
                {
                    phase.Need[key] = (float)t;
                }
            }
        }

        int?[] fileIds = [.. io.Files.Select(f => table.Find(f.Path))];
        var waited = phases.ToDictionary(p => p.Phase, _ => new HashSet<long>());
        foreach (IoSummaryRow row in io.Rows)
        {
            if (fileIds[row.FileNumber] is not { } file)
            {
                continue;
            }

            long key = LoadPhaseSet.KeyOf(file, row.BlockNumber);
            foreach ((Phase phase, long startUs, _, _) in phases)
            {
                // 그 블록의 첫 디스크 읽기가 첫 논리 읽기 앞뒤 일정 시간 안에 있으면 게임이 디스크를 기다린 것입니다 (그보다 앞선 읽기는 이미 메모리에 있던 것, 뒤의 읽기는 다시 읽기)
                if (phase.Need.TryGetValue(key, out float first) && (row.FirstSessionUs - startUs) / 1e6 is { } d && d >= first - LoadPhaseRules.MatchLeadSeconds && d <= first + LoadPhaseRules.MatchLagSeconds)
                {
                    waited[phase].Add(key);
                }
            }
        }

        var result = new List<Phase>();
        foreach ((Phase phase, long startUs, long windowUs, bool covered) in phases)
        {
            if (!covered || phase.Need.Count == 0)
            {
                skipped.Add((phase.Id, phase.Need.Count == 0 ? "no cacheable blocks read in the phase" : "the logical trace does not cover the phase"));
                continue;
            }

            phase.DiskNote = io.Quality.EventsLost > 0 ? "disk events were lost" : io.Quality.Truncated ? "the disk summary is truncated"
                : startUs + windowUs + 10_000_000 > (io.EndedAtUtc - io.ObservedAtUtc).Ticks / TimeSpan.TicksPerMicrosecond ? "the disk summary ends before the phase does" : null;
            phase.DiskWaited = phase.DiskNote is null ? waited[phase] : null;
            result.Add(phase);
        }

        return new PlayRead(run, io.SessionId, io.ObservedAtUtc, result);
    }

    /// <summary>캐시 없는 읽기 바이트가 그 파일 읽기의 절반 이상인 파일 (캐시로 미리 올려도 게임이 쓰지 못함). 이 플레이 자신의 집계만 씁니다.</summary>
    private static IEnumerable<string> NoCacheFiles(IoSummary io) =>
        io.ReadModes?.Where(m => m.NoCacheBytes * 2 >= m.CacheBytes + m.NoCacheBytes + m.PagingBytes && m.NoCacheBytes > 0).Select(m => m.Path) ?? [];

    private static List<Series> ReadSeries(string directory, string game)
    {
        var all = new List<Series>();
        if (!Directory.Exists(directory))
        {
            return all;
        }

        string key = new(game.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_').ToArray());
        var pattern = new Regex($@"^{Regex.Escape(key)}_(\d{{8}}-\d{{6}})\.csv$", RegexOptions.CultureInvariant);
        foreach (string path in Directory.EnumerateFiles(directory, key + "_*.csv"))
        {
            Match m = pattern.Match(Path.GetFileName(path));
            if (!m.Success)
            {
                continue;
            }

            DateTime local = DateTime.ParseExact(m.Groups[1].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string[] lines = File.ReadAllLines(path);
            string[] header = lines.Length > 0 ? lines[0].Split(',') : [];
            int Col(string name) => Array.IndexOf(header, name);
            int t = Col("t_s");
            int phase = Col("load_phase");
            if (t < 0 || phase < 0)
            {
                continue; // 구간을 가를 수 없는 옛 기록
            }

            int read = Col("game_read_bytes");
            int avail = Col("avail_mib");
            int ws = Col("game_ws_mib");
            int serviceRead = Col("service_read_bytes");
            int accepted = Col("service_stream_accepted_bytes");
            var s = new Series(path, new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)), [], [], [], [], [], [], serviceRead >= 0 || accepted >= 0);
            double lastAvail = 0;
            double lastWs = 0;
            foreach (string line in lines.Skip(1))
            {
                string[] f = line.Split(',');
                if (f.Length <= phase || !double.TryParse(f[t], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
                {
                    continue;
                }

                s.T.Add(seconds);
                s.GameRead.Add(Cell(f, read));
                lastAvail = Cell(f, avail, lastAvail); // 비어 있는 초는 앞 초의 값을 이어 씀 (0 으로 읽으면 가용이 없는 것으로 보임)
                lastWs = Cell(f, ws, lastWs);
                s.Avail.Add(lastAvail);
                s.Ws.Add(lastWs);
                s.Loading.Add(f[phase] == "loading");
                s.Service.Add(Cell(f, serviceRead) + Cell(f, accepted));
            }

            all.Add(s);
        }

        return [.. all.OrderBy(s => s.StartUtc)];
    }

    private static double Cell(string[] f, int index, double blank = 0) =>
        index >= 0 && index < f.Length && double.TryParse(f[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : blank;

    private static List<PlaySecond> Rows(this Series s) =>
        [.. s.T.Select((t, i) => new PlaySecond(t, s.GameRead[i], s.Avail[i], s.Ws[i], s.Loading[i]))];

    /// <summary>
    /// 지금 파일의 속성·크기·배치를 조회해 스파스·없어진·다른 볼륨·파일 끝을 넘는 블록을 빼고 (파일 데이터는 읽지 않음), 블록마다 물리 조각을 돌려주는 함수를 만듭니다.
    /// 조회는 파일 상태에 대한 것이라 플레이 기록이 아니며 모든 구간에 같게 적용됩니다. 조회 사이사이 등록 게임이 실행 중인지 다시 확인하고 실행 중이면 GameRunningException 입니다.
    /// </summary>
    private static Func<long, IReadOnlyList<LoadPhaseSegment>> ApplyFiles(List<Phase> phases, PathTable table, Func<string?> runningGame, List<string> notes)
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
        foreach (Phase p in phases)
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

    private static string Table(string game, List<PlayRead> plays, List<Phase> phases, List<(string Id, string Reason)> skipped, LoadPhaseDisk disk, LoadPhaseEvalOptions o,
        List<LoadPhaseEvalPlay> results, List<LoadPhaseMethodSummary> summary, List<string> notes, double seconds, double peakMib)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"prewarm-eval {game}: {plays.Count} plays read in time order, {phases.Count} phases, {results.Count} evaluated (history {o.MinHistory}-{LoadPhaseRules.HistoryPlays} phases of the same key), disk model seek {disk.SeekMs:0.0} ms{(disk.NearSeek ? " (near seeks 8 ms)" : string.Empty)} / {disk.MBps:0.0} MB/s, RAM {o.RamMib:0} MiB, {seconds:0.0} s, peak {peakMib:0} MiB");
        foreach ((string id, string reason) in skipped)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  skipped {id}: {reason}");
        }

        foreach (Phase p in phases)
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

    private static JObject Json(string game, List<PlayRead> plays, List<Phase> phases, List<(string Id, string Reason)> skipped, LoadPhaseDisk disk, LoadPhaseEvalOptions o,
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
