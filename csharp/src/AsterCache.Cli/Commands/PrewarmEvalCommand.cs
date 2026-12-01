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
/// 게임 데이터 파일은 읽지 않고 (파일 속성·배치 조회만) 계획 폴더에 아무것도 쓰지 않습니다. 서비스 동작과 무관한 읽기 전용 평가입니다.
/// </summary>
internal static class PrewarmEvalCommand
{
    private const double Mib = 1048576;
    private const long Block = LoadBoundaries.Block;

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

    private sealed class PlayData(int run, string windowSource)
    {
        public int Run { get; } = run;
        public string WindowSource { get; } = windowSource;
        public DateTimeOffset? ObservedAtUtc { get; init; }
        public double WindowS { get; init; }
        public double? GapS { get; init; }
        public Dictionary<long, float> Need { get; init; } = [];
        public HashSet<long>? DiskRead { get; init; }
        public List<PlaySecond>? Seconds { get; init; }
        public double? ServiceReadMib { get; init; }
    }

    private sealed record Series(string Path, DateTimeOffset StartUtc, List<double> T, List<double> GameRead, List<double> Avail, List<double> Ws, List<bool> Loading, List<double> Service, bool HasService);

    private sealed record FileMeta(long Length, IReadOnlyList<Extent>? Extents, int Cluster);

    public static int Run(ParsedArgs a, TextWriter stdout)
    {
        var clock = Stopwatch.StartNew();
        string game = a.Text("game")!;
        string dataDir = PathText.Str(a.Text("data-dir") ?? SettingsStore.DefaultDataDir);
        string plans = Path.Combine(dataDir, "plans");
        long minHistory = a.Int("min-history") ?? 3;
        long maxPlays = a.Int("max-plays") ?? 8;
        if (minHistory < 1 || maxPlays < 2)
        {
            throw new ArgException("--min-history must be at least 1 and --max-plays at least 2");
        }

        (LoadPhaseGapMode gapMode, double? fixedGap) = ParseGap(a.Text("gap")!);
        LoadPhaseSetRule rule = a.Text("rule") == "plain2" ? LoadPhaseSetRule.Plain2 : LoadPhaseSetRule.Default;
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
                return AsterCli.Emit(stdout, new JObject { { "error", "game_running" }, { "game", running.Name }, { "detail", "a registered game is running; use --layout none or quit it" } }, 1);
            }
        }

        LoadPhaseDisk disk = ReadDisk(a, dataDir, registered);
        var table = new PathTable();
        var skipped = new List<(int Run, string Reason)>();
        List<PlayData> plays = ReadPlays(plans, Path.Combine(dataDir, "play_series"), game, (int)maxPlays, table, skipped);
        Func<long, long> physical = key => Synthetic(key);
        var notes = new List<string>();
        if (useLayout)
        {
            (plays, physical) = ApplyFiles(plays, table, Path.Combine(plans, game + ".trace.json"), notes);
        }
        else
        {
            notes.Add("layout none: files are not queried, so sparse, missing and rewritten files are not left out and chunks follow path and offset order");
        }

        double ramMib = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / Mib;
        var options = new LoadPhaseEvalOptions(rule, (int)minHistory, disk, physical, ramMib, gapMode, fixedGap);
        List<LoadPhasePlay> evalInput = [.. plays.Select(p => new LoadPhasePlay($"run{p.Run}", p.WindowS, p.GapS, p.Need, p.DiskRead, p.Seconds, p.ServiceReadMib))];
        List<LoadPhaseEvalPlay> results = LoadPhaseEval.Evaluate(evalInput, options);
        List<LoadPhaseMethodSummary> summary = LoadPhaseEval.Summarize(results);
        double peakMib = Process.GetCurrentProcess().PeakWorkingSet64 / Mib;

        stdout.Write(Table(game, plays, skipped, disk, options, results, summary, notes, clock.Elapsed.TotalSeconds, peakMib));
        if (a.Text("json") is { Length: > 0 } jsonPath)
        {
            File.WriteAllText(jsonPath, PyJson.Dumps(Json(game, plays, skipped, disk, options, results, summary, notes, clock.Elapsed.TotalSeconds, peakMib), indent: 1, ensureAscii: false) + "\n", new UTF8Encoding(false));
        }

        return results.Count == 0 ? 1 : 0;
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

    /// <summary>계획 폴더의 회차 트레이스 가운데 가장 새 maxPlays 개를 읽어 구간 기록으로 만듭니다 (오래된 순으로 돌려줌).</summary>
    private static List<PlayData> ReadPlays(string plans, string seriesDir, string game, int maxPlays, PathTable table, List<(int Run, string Reason)> skipped)
    {
        var pattern = new Regex($@"^{Regex.Escape(game)}\.trace\.run(\d+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        int[] runs = Directory.Exists(plans)
            ? [.. Directory.EnumerateFiles(plans).Select(f => pattern.Match(Path.GetFileName(f))).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Order().TakeLast(maxPlays)]
            : [];
        List<Series> series = ReadSeries(seriesDir, game);
        var plays = new List<PlayData>();
        HashSet<string>? fallbackNoCache = null; // 집계가 없는 플레이는 집계가 있는 가장 새 플레이의 캐시 없는 읽기 파일을 씁니다
        foreach (int run in runs.OrderDescending())
        {
            string logical = Path.Combine(plans, $"{game}.trace.run{run}.json");
            IoSummary? io = IoSummaryStore.Read(IoSummaryStore.RunPath(logical));
            if (io is not null)
            {
                fallbackNoCache ??= NoCacheFiles(io);
            }

            PlayData? play = ReadPlay(run, logical, io, series, fallbackNoCache ?? [], table, out string? reason);
            if (play is null)
            {
                skipped.Add((run, reason!));
            }
            else
            {
                plays.Add(play);
            }
        }

        return [.. plays.AsEnumerable().Reverse()];
    }

    private static PlayData? ReadPlay(int run, string logical, IoSummary? io, List<Series> series, HashSet<string> fallbackNoCache, PathTable table, out string? reason)
    {
        reason = null;
        TraceFileRows trace = TraceFile.Read(logical);
        if (trace.Rows is null)
        {
            reason = "bad trace file";
            return null;
        }

        long zeroUs = io?.RawTraceZeroUs ?? 0;
        long startUs = io?.TargetStartsUs is { Count: > 0 } starts ? starts[0] : 0;
        LoadPhaseSpan? span = null;
        Series? matched = null;
        if (io is not null)
        {
            DateTimeOffset point = io.ObservedAtUtc.AddTicks(startUs * TimeSpan.TicksPerMicrosecond);
            matched = series.LastOrDefault(s => s.StartUtc <= point && s.T.Count > 0 && (point - s.StartUtc).TotalSeconds <= s.T[^1] + 5);
            span = matched is null ? null : LoadPhaseSet.Split(matched.Rows(), (point - matched.StartUtc).TotalSeconds);
        }

        double windowS = span?.WindowS ?? LoadPhaseRules.PhaseSeconds;
        HashSet<string> excluded = io is null ? fallbackNoCache : new(NoCacheFiles(io).Concat((io.WriteFiles ?? []).Select(w => w.Path)), StringComparer.OrdinalIgnoreCase);
        var need = new Dictionary<long, float>();
        double lastT = 0;
        foreach (TraceEvent e in trace.Rows)
        {
            if (e.TMs is not { } tMs)
            {
                continue;
            }

            double t = ((tMs * 1000L) + zeroUs - startUs) / 1e6;
            lastT = Math.Max(lastT, t);
            if (t < 0 || t >= windowS || excluded.Contains(e.Path))
            {
                continue;
            }

            int file = table.Id(e.Path);
            for (long b = e.Offset / Block; b <= (e.Offset + Math.Max(1, e.Length) - 1) / Block; b++)
            {
                long key = LoadPhaseSet.KeyOf(file, b);
                if (!need.TryGetValue(key, out float old) || old > t)
                {
                    need[key] = (float)t;
                }
            }
        }

        bool covered = io is { RawWindows.Count: > 0 }
            ? io.RawWindows.Any(w => w.StartedUs <= startUs && w.EndedUs >= startUs + (long)(windowS * 1e6))
            : lastT >= windowS;
        if (!covered || need.Count == 0)
        {
            reason = need.Count == 0 ? "no cacheable blocks read in the phase" : "the logical trace does not cover the phase";
            return null;
        }

        HashSet<long>? diskRead = null;
        if (io is not null)
        {
            diskRead = [];
            foreach (IoSummaryRow row in io.Rows)
            {
                double t = (row.FirstSessionUs - startUs) / 1e6;
                if (t >= 0 && t < windowS + 5 && table.Find(io.Files[row.FileNumber].Path) is { } file && need.ContainsKey(LoadPhaseSet.KeyOf(file, row.BlockNumber)))
                {
                    diskRead.Add(LoadPhaseSet.KeyOf(file, row.BlockNumber));
                }
            }
        }

        List<PlaySecond>? seconds = null;
        double? serviceMib = null;
        if (span is not null && matched is not null)
        {
            seconds = [.. matched.Rows().Where(s => s.T >= span.StartS && s.T <= span.StartS + windowS + 5).Select(s => s with { T = s.T - span.StartS })];
            serviceMib = !matched.HasService ? null : matched.Service.Where((_, i) => matched.T[i] >= span.StartS && matched.T[i] <= span.StartS + windowS).Sum() / Mib;
        }

        return new PlayData(run, span is null ? "assumed 180 s" : Path.GetFileName(matched!.Path))
        {
            ObservedAtUtc = io?.ObservedAtUtc,
            WindowS = windowS,
            GapS = span?.GapS,
            Need = need,
            DiskRead = diskRead,
            Seconds = seconds,
            ServiceReadMib = serviceMib,
        };
    }

    /// <summary>캐시 없는 읽기 바이트가 그 파일 읽기의 절반 이상인 파일 (캐시로 미리 올려도 게임이 쓰지 못함).</summary>
    private static HashSet<string> NoCacheFiles(IoSummary io) =>
        new(io.ReadModes?.Where(m => m.NoCacheBytes * 2 >= m.CacheBytes + m.NoCacheBytes + m.PagingBytes && m.NoCacheBytes > 0).Select(m => m.Path) ?? [], StringComparer.OrdinalIgnoreCase);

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

    /// <summary>지금 파일의 속성·크기·배치를 조회해 스파스·없어진·다시 쓰인·캐시 없이 읽히는 파일의 블록을 빼고, 물리 위치 함수를 만듭니다 (파일 데이터는 읽지 않음).</summary>
    private static (List<PlayData> Plays, Func<long, long> Physical) ApplyFiles(List<PlayData> plays, PathTable table, string rawTracePath, List<string> notes)
    {
        int[] ids = [.. plays.SelectMany(p => p.Need.Keys).Select(k => (int)(k >> 32)).Distinct()];
        var metas = new Dictionary<int, FileMeta?>();
        int missing = 0, sparse = 0, unbuffered = 0;
        HashSet<string> unbufferedPaths = UnbufferedFileStore.Read(UnbufferedFileStore.PathFor(rawTracePath))?.StillValid(Stat) is { } valid ? valid : [];
        foreach (int id in ids)
        {
            string path = table.Paths[id];
            if (unbufferedPaths.Contains(path))
            {
                unbuffered++;
            }
            else if (Stat(path) is null)
            {
                missing++;
            }
            else if (FileGuards.IsSparse(path))
            {
                sparse++;
            }
            else
            {
                metas[id] = new FileMeta(new FileInfo(path).Length, FileLayout.AllocatedExtents(path), FileLayout.ClusterBytes(path) ?? 0);
            }
        }

        notes.Add($"files queried {ids.Length}: left out {missing} missing, {sparse} sparse, {unbuffered} read without the cache; blocks past the current end of a file are dropped");
        foreach (PlayData p in plays)
        {
            foreach (long key in p.Need.Keys.Where(k => !metas.TryGetValue((int)(k >> 32), out FileMeta? m) || m is null || (k & 0xFFFFFFFFL) > (m.Length - 1) / Block).ToList())
            {
                p.Need.Remove(key);
            }
        }

        long Physical(long key)
        {
            int id = (int)(key >> 32);
            long offset = (key & 0xFFFFFFFFL) * Block;
            if (metas.TryGetValue(id, out FileMeta? m) && m?.Extents is { Count: > 0 } extents && m.Cluster > 0)
            {
                long vcn = offset / m.Cluster;
                int lo = 0, hi = extents.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    Extent e = extents[mid];
                    if (vcn < e.Vcn)
                    {
                        hi = mid - 1;
                    }
                    else if (vcn >= e.Vcn + e.Clusters)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        return (((e.Lcn + (vcn - e.Vcn)) * m.Cluster) + (offset % m.Cluster));
                    }
                }
            }

            return Synthetic(key);
        }

        return (plays, Physical);

        static LoadRefillFileStat? Stat(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new LoadRefillFileStat(info.Length, info.LastWriteTimeUtc.Ticks) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }

    private static string Pct(double? v) => v is { } x ? (x * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "n/a";

    private static string Num(double? v, string format = "0.0") => v is { } x ? x.ToString(format, CultureInfo.InvariantCulture) : "n/a";

    private static string Table(string game, List<PlayData> plays, List<(int Run, string Reason)> skipped, LoadPhaseDisk disk, LoadPhaseEvalOptions o,
        List<LoadPhaseEvalPlay> results, List<LoadPhaseMethodSummary> summary, List<string> notes, double seconds, double peakMib)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"prewarm-eval {game}: {plays.Count} plays read, {results.Count} evaluated (history {o.MinHistory}-{LoadPhaseRules.HistoryPlays} plays), disk model seek {disk.SeekMs:0.0} ms{(disk.NearSeek ? " (near seeks 8 ms)" : string.Empty)} / {disk.MBps:0.0} MB/s, RAM {o.RamMib:0} MiB, {seconds:0.0} s, peak {peakMib:0} MiB");
        foreach ((int run, string reason) in skipped)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  skipped run{run}: {reason}");
        }

        foreach (PlayData p in plays)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  run{p.Run}: need {p.Need.Count * 64d / 1024:0} MiB, window {p.WindowS:0} s ({p.WindowSource}), gap {Num(p.GapS)} s, disk summary {(p.DiskRead is null ? "none" : "yes")}, per-second record {(p.Seconds is null ? "none" : "yes")}");
        }

        sb.AppendLine();
        sb.AppendLine("play    history  need MiB  set MiB  gap s  budget s | method            timely  start   waste   read s  pre-read s  loaded MiB  peak MiB  evicted MiB");
        foreach (LoadPhaseEvalPlay p in results)
        {
            bool first = true;
            foreach (LoadPhaseMethodResult m in p.Methods)
            {
                string head = first ? $"{p.Id,-7} {p.HistoryPlays,7}  {p.NeedMib,8:0}  {p.SetMib,7:0}  {Num(p.GapS),5}  {Num(p.GapBudgetS),8}" : new string(' ', 49);
                sb.AppendLine(CultureInfo.InvariantCulture, $"{head} | {m.Name,-17} {Pct(m.TimelyShare),7} {Pct(m.StartShare),7} {Pct(m.WasteShare),7} {Num(m.ReadSeconds),7} {Num(m.PreReadSeconds),10} {Num(m.LoadedMib, "0"),11} {m.PeakMib,9:0} {m.EvictedMib,12:0}{(m.Note is null ? string.Empty : "  (" + m.Note + ")")}");
                first = false;
            }
        }

        sb.AppendLine();
        sb.AppendLine("medians over evaluated plays:");
        sb.AppendLine("method             plays  timely  start   waste   read s  not below current  start minus current (median / min)");
        foreach (LoadPhaseMethodSummary s in summary)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{s.Name,-18} {s.Plays,5} {Pct(s.MedianTimely),7} {Pct(s.MedianStart),7} {Pct(s.MedianWaste),7} {Num(s.MedianReadSeconds),7}  {s.NotBelowCurrent}/{s.Comparable,-15} {Pct(s.MedianStartMinusCurrent)} / {Pct(s.MinStartMinusCurrent)}");
        }

        foreach (string note in notes.Concat(Assumptions))
        {
            sb.AppendLine("note: " + note);
        }

        return sb.ToString();
    }

    private static readonly string[] Assumptions =
    [
        "current: share of need blocks with no disk read in the same window, from the I/O summary; start share is not recorded for it. read s and loaded MiB columns show the service's own reads (per-second record) for it",
        "gap-only and preloaded: modelled with the disk model, not measured; a chunk counts only if its read finishes before the bulk read starts; filler blocks between set blocks are read but not counted as hits",
        "preloaded-N%: the precise set is assumed to have been loaded earlier and N% of its blocks (chosen by a fixed hash of the block) still resident when the executable starts; the rest is read in the gap",
        "eviction: unused loaded blocks are dropped oldest first when available memory minus the game's remaining growth (this play's own peak working set) falls below them",
    ];

    private static JObject Json(string game, List<PlayData> plays, List<(int Run, string Reason)> skipped, LoadPhaseDisk disk, LoadPhaseEvalOptions o,
        List<LoadPhaseEvalPlay> results, List<LoadPhaseMethodSummary> summary, List<string> notes, double seconds, double peakMib) => new()
        {
            { "version", 1L },
            { "game", game },
            { "elapsed_s", seconds },
            { "peak_working_set_mib", peakMib },
            { "ram_mib", o.RamMib },
            { "disk_model", new JObject { { "seek_ms", disk.SeekMs }, { "mbps", disk.MBps }, { "near_seek_8ms", disk.NearSeek } } },
            { "min_history", (long)o.MinHistory },
            { "inputs", plays.Select(p => (object?)new JObject
                {
                    { "run", (long)p.Run },
                    { "observed_at_utc", p.ObservedAtUtc?.ToString("O", CultureInfo.InvariantCulture) },
                    { "window_s", p.WindowS },
                    { "window_source", p.WindowSource },
                    { "gap_s", p.GapS },
                    { "need_mib", p.Need.Count * 64d / 1024 },
                    { "disk_summary", p.DiskRead is not null },
                    { "per_second_record", p.Seconds is not null },
                    { "service_read_mib", p.ServiceReadMib },
                }).ToList() },
            { "skipped", skipped.Select(s => (object?)new JObject { { "run", (long)s.Run }, { "reason", s.Reason } }).ToList() },
            { "plays", results.Select(p => (object?)new JObject
                {
                    { "id", p.Id },
                    { "history_plays", (long)p.HistoryPlays },
                    { "need_mib", p.NeedMib },
                    { "set_mib", p.SetMib },
                    { "window_s", p.WindowS },
                    { "gap_s", p.GapS },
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
                    { "plays", (long)s.Plays },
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
