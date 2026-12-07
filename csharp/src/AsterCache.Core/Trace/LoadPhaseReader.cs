using System.Globalization;
using System.Text.RegularExpressions;

namespace AsterCache.Core.Trace;

/// 파일 경로 (대소문자 무시) 에 평가 안에서만 쓰는 번호를 붙입니다. 블록 키 (파일 번호 << 32 | 블록 번호) 의 파일 번호입니다.
public sealed class LoadPhasePaths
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

/// 플레이 하나가 연 구간 하나. Key 는 (그 플레이에서 구간을 연 순서, 실행 파일 이름) 입니다. 시각은 모두 구간을 연 실행 파일이 실행된 때를 0 으로 한 초입니다.
public sealed class LoadPhaseRecord(int run, int order, string exe)
{
    public int Run { get; } = run;
    public int Order { get; } = order;
    public string Exe { get; } = exe;
    public string Key => LoadPhaseKeys.KeyOf(Order, Exe);
    public string Id => $"run{Run} {Key}";
    public string WindowSource { get; set; } = string.Empty;
    public double WindowS { get; set; }
    public double? GapS { get; set; }
    public Dictionary<long, float> Need { get; } = [];

    /// 게임이 실행 중이 아닐 때만 예열하는 후보 파일 (게임이 쓰는 파일 가운데 캐시를 거쳐 읽힌 것) 의 구간 안 블록: 경로 → (블록 번호 → 그 블록의 디스크 읽기 지연 합, 마이크로초).
    /// 게임이 쓰는 파일은 Need 에 들지 않으므로 여기에만 들고, 이름 규칙 등으로 후보가 된 파일은 Need 에도 그대로 듭니다.
    public Dictionary<string, Dictionary<long, long>> IdleBlocks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<long>? DiskWaited { get; set; }
    public string? DiskNote { get; set; }
    public List<PlaySecond>? Seconds { get; set; }
    public double? ServiceReadMib { get; set; }
    public string? FileNote { get; set; }

    /// 지금 파일 상태 등으로 쓸 수 없는 블록을 필요 블록과 디스크 대기 표시에서 뺍니다 (평가 명령과 서비스의 결과 로그가 같은 입력 필터를 씀). 뺀 블록 수를 돌려줍니다.
    public int Without(Func<long, bool> drop)
    {
        long[] gone = [.. Need.Keys.Where(drop)];
        foreach (long key in gone)
        {
            _ = Need.Remove(key);
            _ = DiskWaited?.Remove(key);
        }

        return gone.Length;
    }
}

/// 읽은 플레이 하나: 집계에 든 시각·세션 식별자와 그 플레이가 연 구간들. NoCachePaths 는 그 플레이에서 한 번이라도 캐시 없이 읽힌 파일, WrittenPaths 는 게임이 쓴 파일 (집계가 남긴 것, 옛 집계는 null) 입니다.
public sealed record LoadPhasePlayRecord(int Run, string SessionId, DateTimeOffset ObservedAtUtc, List<LoadPhaseRecord> Phases, IReadOnlySet<string> NoCachePaths, IReadOnlySet<string>? WrittenPaths = null)
{
    public IReadOnlyDictionary<long, float> MatchNeed { get; init; } = new Dictionary<long, float>();
    public bool MatchWindowCovered { get; init; }
    public string? MatchSkipReason { get; init; }

    /// 플레이 기록 csv 로 이어진 플레이 식별자: 같은 csv 에 이어진 두 추적은 한 플레이입니다 (SessionId 는 추적마다 달라 플레이를 가르지 못함). 경기 창 전체를 포함하지 못한 플레이는 null.
    public string? MatchPlayId { get; init; }

    /// 추적 당시의 파일 ID·크기·수정 시각 (집계가 남긴 것만, 옛 집계에는 없음).
    public IReadOnlyDictionary<string, IoSummaryFile> TraceFiles { get; init; } = new Dictionary<string, IoSummaryFile>();

    /// 디스크 읽기 기록 (.reads.bin) 에서 만든 경기 중 로딩 구간 전용 기록인가: 같은 플레이에 원시 추적 기록이 있으면 쓰지 않고, 구간 (Phases) 은 없어 첫 로딩 학습에는 들어가지 않습니다.
    public bool FromDiskLog { get; init; }

    /// 플레이 전체의 디스크 대기 점수 (LoadPhaseReader.ReadWaitLogs 가 만든 기록에만 있음): 블록 키 → 그 블록에 겹친, 캐시를 거치는 읽기의 지연 합 (마이크로초).
    public IReadOnlyDictionary<long, double>? WaitUs { get; init; }
}

/// 계획 폴더의 회차별 논리 추적 기록과 집계, 초 단위 기록에서 플레이마다 로딩 구간 기록을 읽습니다 (파일 시스템 조회 없음, 게임 데이터 파일은 읽지 않음).
/// 플레이는 집계에 든 시각과 세션 식별자로 순서를 정하고, 자기 추적 기록의 지문과 맞는 집계가 없으면 순서를 정할 수 없어 뺍니다. 평가 명령과 서비스의 범위 목록 계산이 같은 코드를 씁니다.
public static partial class LoadPhaseReader
{
    private const double Mib = 1048576;
    private const long Block = LoadBoundaries.Block;

    /// 한 읽기의 길이 상한: 이보다 긴 행은 깨진 기록으로 보고 그 플레이를 뺍니다.
    private const long MaxReadBytes = 1L << 36;

    private sealed record Series(string Path, DateTimeOffset StartUtc, List<double> T, List<double> GameRead, List<double> Avail, List<double> Ws, List<bool> Loading, List<double> Service, bool HasService)
    {
        public List<PlaySecond> Rows() => [.. T.Select((t, i) => new PlaySecond(t, GameRead[i], Avail[i], Ws[i], Loading[i]))];
    }

    /// 번호가 가장 새 maxPlays 개의 회차를 읽어 집계의 시각 순 (오래된 순) 으로 돌려줍니다. 읽지 못한 회차와 그 이유는 skipped 에 더합니다.
    /// knownGameNames: 설정의 게임 이름 전체 (옛 키의 초 단위 기록이 다른 게임의 것인지 가림). 없으면 새 키 기록만 읽습니다.
    /// collectIdle: 게임이 실행 중이 아닐 때만 예열하는 후보 (그 플레이에서 게임이 쓴 파일 가운데 캐시를 거치지 않는 읽기가 없고 캐시 읽기나 페이징 읽기가 있는 파일의, 첫 구간에서 읽힌 블록) 를 모읍니다. 꺼져 있으면 (기본) 아무것도 모으지 않아 이 기능이 없을 때와 같습니다.
    public static List<LoadPhasePlayRecord> Read(string plans, string seriesDir, string game, int maxPlays, LoadPhasePaths table, List<(string Id, string Reason)> skipped, Func<bool>? cancelled = null, IReadOnlyCollection<string>? knownGameNames = null,
        bool collectIdle = false)
    {
        CheckCancelled(cancelled);
        var pattern = new Regex($@"^{Regex.Escape(game)}\.trace\.run(\d+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var runNumbers = new List<int>();
        if (Directory.Exists(plans))
        {
            foreach (string file in Directory.EnumerateFiles(plans))
            {
                CheckCancelled(cancelled);
                Match match = pattern.Match(Path.GetFileName(file));
                if (match.Success)
                {
                    runNumbers.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
                }
            }
        }

        int[] runs = [.. runNumbers.Order().TakeLast(maxPlays)];
        List<Series> series = ReadSeries(seriesDir, game, knownGameNames, cancelled);
        var plays = new List<LoadPhasePlayRecord>();
        foreach (int run in runs)
        {
            CheckCancelled(cancelled);

            LoadPhasePlayRecord? play = ReadPlay(run, Path.Combine(plans, $"{game}.trace.run{run}.json"), series, table, skipped, cancelled, out string? reason, collectIdle);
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
        var kept = new List<LoadPhasePlayRecord>();
        foreach (LoadPhasePlayRecord p in plays)
        {
            CheckCancelled(cancelled);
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

        CheckCancelled(cancelled);
        List<LoadPhasePlayRecord> ordered = [.. kept.OrderBy(p => p.ObservedAtUtc).ThenBy(p => p.SessionId, StringComparer.Ordinal)];
        CheckCancelled(cancelled);
        return ordered;
    }

    private static LoadPhasePlayRecord? ReadPlay(int run, string logical, List<Series> series, LoadPhasePaths table, List<(string Id, string Reason)> skipped,
        Func<bool>? cancelled, out string? reason, bool collectIdle)
    {
        CheckCancelled(cancelled);
        reason = null;
        IoSummary? io = IoSummaryStore.Read(IoSummaryStore.RunPath(logical));
        CheckCancelled(cancelled);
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
        CheckCancelled(cancelled);
        if (trace.Rows is null || trace.RowError is not null)
        {
            reason = $"damaged trace ({trace.RowError?.Message ?? "not a list of reads"}): left out";
            return null;
        }

        TraceEvent bad = default;
        bool hasBad = false;
        for (int rowIndex = 0; rowIndex < trace.Rows.Count; rowIndex++)
        {
            if (rowIndex % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            TraceEvent row = trace.Rows[rowIndex];
            if (row.Offset >= 0 && row.Length >= 0 && row.Length <= MaxReadBytes && row.Offset <= long.MaxValue - row.Length)
            {
                continue;
            }

            bad = row;
            hasBad = true;
            break;
        }

        if (hasBad)
        {
            reason = $"damaged trace (read range out of bounds at offset {bad.Offset} length {bad.Length}): left out";
            return null;
        }

        long zeroUs = io.RawTraceZeroUs ?? 0;
        IReadOnlyList<StageMark> marks = TraceStageIndex.ReadMarks(logical) ?? [];
        CheckCancelled(cancelled);
        long[] starts = io.TargetStartsUs is { Count: > 0 } ts ? [.. ts.Distinct().Order()] : [0];
        var phases = new List<(LoadPhaseRecord Phase, long StartUs, long WindowUs, bool Covered)>();
        double? openUntilS = null;
        int order = 0;
        foreach (long startUs in starts)
        {
            CheckCancelled(cancelled);
            if (LoadPhaseKeys.Absorbed(openUntilS, startUs / 1e6))
            {
                continue; // 열린 구간 안에서 다시 실행된 실행 파일은 새 구간을 열지 않음
            }

            order = LoadPhaseKeys.OrderOf(order, order == 0);
            DateTimeOffset point = io.ObservedAtUtc.AddTicks(startUs * TimeSpan.TicksPerMicrosecond);
            Series? matched = series.LastOrDefault(s => s.StartUtc <= point && s.T.Count > 0 && (point - s.StartUtc).TotalSeconds <= s.T[^1] + 5);
            LoadPhaseSpan? span = matched is null ? null : LoadPhaseSet.Split(matched.Rows(), (point - matched.StartUtc).TotalSeconds);
            double windowS = span?.WindowS ?? LoadPhaseRules.PhaseSeconds;
            string exe = marks.Where(m => Math.Abs(((m.TMs * 1000) + zeroUs) - startUs) <= 3_000_000).Select(m => m.Exe).FirstOrDefault() ?? "?";
            var phase = new LoadPhaseRecord(run, order, exe) { WindowS = windowS, GapS = span?.GapS, WindowSource = span is null ? "assumed 180 s" : Path.GetFileName(matched!.Path) };
            if (span is not null && matched is not null)
            {
                phase.Seconds = [.. matched.Rows().Where(s => s.T >= span.StartS && s.T <= span.StartS + windowS + 5).Select(s => s with { T = s.T - span.StartS })];
                phase.ServiceReadMib = matched.HasService ? matched.Service.Where((_, i) => matched.T[i] >= span.StartS && matched.T[i] <= span.StartS + windowS).Sum() / Mib : null;
            }

            long windowUs = (long)(windowS * 1e6);
            openUntilS = (startUs + windowUs) / 1e6;
            phases.Add((phase, startUs, windowUs, io.RawWindows.Any(w => w.StartedUs <= startUs && w.EndedUs >= startUs + windowUs)));
        }

        HashSet<string> noCache = new(NoCacheFiles(io), StringComparer.OrdinalIgnoreCase);
        HashSet<string> writtenInPlay = new((io.WriteFiles ?? []).Select(w => w.Path), StringComparer.OrdinalIgnoreCase);
        var idleVerdict = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var modes = new Dictionary<string, IoSummaryReadMode>(StringComparer.OrdinalIgnoreCase);
        foreach (IoSummaryReadMode mode in io.ReadModes ?? [])
        {
            modes[mode.Path] = mode;
        }

        int checkedReads = 0;
        foreach (TraceEvent e in trace.Rows)
        {
            if (++checkedReads % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            if (e.TMs is not { } tMs || noCache.Contains(e.Path))
            {
                continue;
            }

            bool writtenFile = writtenInPlay.Contains(e.Path);
            bool idleFile = false;
            if (writtenFile && collectIdle && !idleVerdict.TryGetValue(e.Path, out idleFile))
            {
                // 쓰기가 관측된 파일 가운데 캐시를 거치지 않는 읽기 (페이징이 아닌 무캐시 읽기) 가 없고 캐시 읽기나 페이징 읽기가 하나 이상 있는 파일만 (무캐시 읽기가 섞이면 블록별로 가릴 근거가 없어 파일째 뺌).
                // 페이징 읽기는 빼지 않습니다: 게임이 매핑해서 읽는 캐시 파일은 기록에 페이징 읽기로 잡히고, 서비스가 파일 캐시에 미리 읽어 둔 데이터는 매핑 읽기에서도 그대로 쓰입니다.
                // 실행 이미지를 가리던 조건이었지만 후보는 이미 게임의 쓰기가 관측된 파일뿐이라 실행 이미지가 들어올 길이 사실상 없고, 들어와도 예열하는 양을 낭비할 뿐 해가 없습니다.
                idleVerdict[e.Path] = idleFile = modes.TryGetValue(e.Path, out IoSummaryReadMode? readMode) && readMode.NoCacheRequests == 0 && readMode.CacheRequests + readMode.PagingRequests > 0;
            }

            long abs = (tMs * 1000) + zeroUs;
            int index = phases.FindIndex(p => abs >= p.StartUs && abs < p.StartUs + p.WindowUs);
            if (index < 0)
            {
                continue;
            }

            LoadPhaseRecord phase = phases[index].Phase;
            double t = (abs - phases[index].StartUs) / 1e6;
            if (writtenFile)
            {
                // 쓰는 파일은 읽기 목록 (Need) 과 파일 번호표에 올리지 않습니다 (이 변경 전과 같음). 게임이 실행 중이 아닐 때만 예열하는 후보는 첫 구간에서 읽힌 블록만 모읍니다.
                if (idleFile && phase.Order == 1)
                {
                    if (!phase.IdleBlocks.TryGetValue(e.Path, out Dictionary<long, long>? idleBlocks))
                    {
                        phase.IdleBlocks[e.Path] = idleBlocks = [];
                    }

                    for (long b = e.Offset / Block; b <= (e.Offset + Math.Max(1, e.Length) - 1) / Block; b++)
                    {
                        if (((b - (e.Offset / Block)) & 4095) == 0)
                        {
                            CheckCancelled(cancelled);
                        }

                        _ = idleBlocks.TryAdd(b, 0);
                    }
                }

                continue;
            }

            int file = table.Id(e.Path);
            for (long b = e.Offset / Block; b <= (e.Offset + Math.Max(1, e.Length) - 1) / Block; b++)
            {
                if (((b - (e.Offset / Block)) & 4095) == 0)
                {
                    CheckCancelled(cancelled);
                }

                long key = LoadPhaseSet.KeyOf(file, b);
                if (!phase.Need.TryGetValue(key, out float old) || old > t)
                {
                    phase.Need[key] = (float)t;
                }
            }
        }

        int?[] fileIds = [.. io.Files.Select(f => table.Find(f.Path))];
        var waited = phases.ToDictionary(p => p.Phase, _ => new HashSet<long>());
        int checkedRows = 0;
        foreach (IoSummaryRow row in io.Rows)
        {
            if (++checkedRows % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            // 읽기 지연은 그 블록의 첫 디스크 읽기가 첫 구간 안에 있을 때만 더합니다 (집계는 블록마다 합이라 뒤 구간의 읽기와 나눌 수 없음: 첫 읽기가 구간 밖이면 센 적이 없는 것으로 봄).
            string rowPath = io.Files[row.FileNumber].Path;
            foreach ((LoadPhaseRecord phase, long phaseStartUs, long phaseWindowUs, _) in phases)
            {
                if (phase.Order == 1 && row.FirstSessionUs >= phaseStartUs && row.FirstSessionUs < phaseStartUs + phaseWindowUs
                    && phase.IdleBlocks.TryGetValue(rowPath, out Dictionary<long, long>? idleBlocks) && idleBlocks.TryGetValue(row.BlockNumber, out long latencyUs))
                {
                    idleBlocks[row.BlockNumber] = latencyUs + row.LatencySumUs;
                }
            }

            if (fileIds[row.FileNumber] is not { } file)
            {
                continue;
            }

            long key = LoadPhaseSet.KeyOf(file, row.BlockNumber);
            foreach ((LoadPhaseRecord phase, long startUs, _, _) in phases)
            {
                // 그 블록의 첫 디스크 읽기가 첫 논리 읽기 앞뒤 일정 시간 안에 있으면 게임이 디스크를 기다린 것입니다 (그보다 앞선 읽기는 이미 메모리에 있던 것, 뒤의 읽기는 다시 읽기)
                if (phase.Need.TryGetValue(key, out float first) && (row.FirstSessionUs - startUs) / 1e6 is { } d && d >= first - LoadPhaseRules.MatchLeadSeconds && d <= first + LoadPhaseRules.MatchLagSeconds)
                {
                    waited[phase].Add(key);
                }
            }
        }

        var result = new List<LoadPhaseRecord>();
        foreach ((LoadPhaseRecord phase, long startUs, long windowUs, bool covered) in phases)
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

        CheckCancelled(cancelled);
        (Dictionary<long, float> matchNeed, bool matchCovered, string? matchReason, string? matchPlayId) = ReadMatchWindow(trace.Rows, io, series, table, cancelled);
        HashSet<string> everNoCache = new((io.ReadModes ?? []).Where(m => m.NoCacheRequests > 0).Select(m => m.Path), StringComparer.OrdinalIgnoreCase);
        HashSet<string>? written = io.WriteFiles is { Count: > 0 } writes ? new(writes.Select(w => w.Path), StringComparer.OrdinalIgnoreCase) : null;
        return new LoadPhasePlayRecord(run, io.SessionId, io.ObservedAtUtc, result, everNoCache, written)
        {
            MatchNeed = matchNeed,
            MatchWindowCovered = matchCovered,
            MatchSkipReason = matchReason,
            MatchPlayId = matchPlayId,
            TraceFiles = io.Files.Where(file => file.FileReference != 0 || file.Size >= 0 || file.MTimeTicks >= 0 || file.ChangeTimeTicks >= 0).GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase),
        };
    }

    private const long MatchWindowUs = 300_000_000;

    /// 경기 창 시작 시각을 첫 긴 loading 구간의 다음 상태 행으로 정합니다.
    internal static double? FirstLongLoadingEnd(IReadOnlyList<double> times, IReadOnlyList<bool> loading)
    {
        if (times.Count != loading.Count)
        {
            return null;
        }

        int start = -1;
        for (int i = 0; i < times.Count; i++)
        {
            if (loading[i])
            {
                if (start < 0)
                {
                    start = i;
                }

                continue;
            }

            if (start >= 0)
            {
                double first = times[start];
                double end = times[i];
                if (double.IsFinite(first) && double.IsFinite(end) && end >= first && end - first >= 60)
                {
                    return end;
                }

                start = -1;
            }
        }

        return null; // 끝 행이 loading 이면 다음 상태 시각이 없어 종료를 정할 수 없음
    }

    private static (Dictionary<long, float> Need, bool Covered, string? Reason, string? PlayId) ReadMatchWindow(
        IReadOnlyList<TraceEvent> trace,
        IoSummary io,
        IReadOnlyList<Series> series,
        LoadPhasePaths table,
        Func<bool>? cancelled)
    {
        var need = new Dictionary<long, float>();
        if (io.RawTraceZeroUs is not { } zeroUs)
        {
            return (need, false, "raw trace clock origin is missing", null);
        }

        long anchorUs = io.TargetStartsUs is { Count: > 0 } starts ? starts.Min() : 0;
        DateTimeOffset anchor;
        try
        {
            anchor = io.ObservedAtUtc.AddTicks(checked(anchorUs * TimeSpan.TicksPerMicrosecond));
        }
        catch (ArgumentOutOfRangeException)
        {
            return (need, false, "the matching play timestamp is out of range", null);
        }
        catch (OverflowException)
        {
            return (need, false, "the matching play timestamp is out of range", null);
        }

        Series? matched = series.LastOrDefault(s => s.StartUtc <= anchor && s.T.Count > 0
            && (anchor - s.StartUtc).TotalSeconds <= s.T[^1] + 5);
        if (matched is null)
        {
            return (need, false, "no matching play_series CSV", null);
        }

        double? loadEndS = FirstLongLoadingEnd(matched.T, matched.Loading);
        if (loadEndS is not { } endSeconds)
        {
            return (need, false, "no completed loading segment lasting at least 60 seconds", null);
        }

        DateTimeOffset windowStartUtc;
        long windowStartUs;
        long windowEndUs;
        try
        {
            windowStartUtc = matched.StartUtc.AddSeconds(endSeconds);
            windowStartUs = (windowStartUtc.UtcTicks - io.ObservedAtUtc.UtcTicks) / TimeSpan.TicksPerMicrosecond;
            windowEndUs = checked(windowStartUs + MatchWindowUs);
        }
        catch (ArgumentOutOfRangeException)
        {
            return (need, false, "the match window timestamp is out of range", null);
        }
        catch (OverflowException)
        {
            return (need, false, "the match window timestamp is out of range", null);
        }

        if (!CoversRawWindow(io.RawWindows, windowStartUs, windowEndUs))
        {
            return (need, false, "the logical trace does not cover the 300-second match window", null);
        }

        var modes = new Dictionary<string, IoSummaryReadMode>(StringComparer.OrdinalIgnoreCase);
        foreach (IoSummaryReadMode mode in io.ReadModes ?? [])
        {
            modes[mode.Path] = mode;
        }

        var changedPaths = new HashSet<string>(io.Files.Where(file => file.ChangedDuringSession).Select(file => file.Path), StringComparer.OrdinalIgnoreCase);
        if (io.WriteFiles is { Count: > 0 } writes)
        {
            changedPaths.UnionWith(writes.Select(write => write.Path));
        }

        int checkedReads = 0;
        foreach (TraceEvent e in trace)
        {
            if (++checkedReads % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            if (e.TMs is not { } tMs || e.Length <= 0 || changedPaths.Contains(e.Path)
                || !modes.TryGetValue(e.Path, out IoSummaryReadMode? mode)
                || !CacheableMatchRead(e, mode))
            {
                continue;
            }

            long atUs;
            try
            {
                atUs = checked((tMs * 1000) + zeroUs);
            }
            catch (OverflowException)
            {
                continue;
            }

            if (atUs < windowStartUs || atUs >= windowEndUs)
            {
                continue;
            }

            double relativeSeconds = (atUs - windowStartUs) / 1_000_000d;
            for (long block = e.Offset / Block; block <= (e.Offset + e.Length - 1) / Block; block++)
            {
                if (((block - (e.Offset / Block)) & 4095) == 0)
                {
                    CheckCancelled(cancelled);
                }

                long key = LoadPhaseSet.KeyOf(table.Id(e.Path), block);
                if (!need.TryGetValue(key, out float previous) || previous > relativeSeconds)
                {
                    need[key] = (float)relativeSeconds;
                }
            }
        }

        return (need, true, need.Count == 0 ? "no cacheable reads in the covered match window" : null, Path.GetFullPath(matched.Path));
    }

    private static bool CacheableMatchRead(TraceEvent e, IoSummaryReadMode mode)
    {
        if (mode.NoCacheRequests == 0)
        {
            return true;
        }

        if (mode.CacheRequests + mode.PagingRequests == 0)
        {
            return false; // 캐시 없는 읽기만 있는 파일
        }

        return e.Offset % 512 != 0 || e.Length % 512 != 0; // 섞인 파일은 비정렬 요청만 캐시 경유로 확정
    }

    private static bool CoversRawWindow(IReadOnlyList<IoSummaryWindow> windows, long startUs, long endUs)
    {
        long coveredUntil = startUs;
        foreach (IoSummaryWindow window in windows.OrderBy(window => window.StartedUs))
        {
            if (window.EndedUs < coveredUntil)
            {
                continue;
            }

            if (window.StartedUs > coveredUntil)
            {
                return false;
            }

            coveredUntil = Math.Max(coveredUntil, window.EndedUs);
            if (coveredUntil >= endUs)
            {
                return true;
            }
        }

        return false;
    }

    /// 캐시 없는 읽기 바이트가 그 파일 읽기의 절반 이상인 파일 (캐시로 미리 읽어도 게임이 쓰지 못함). 이 플레이 자신의 집계만 씁니다.
    private static IEnumerable<string> NoCacheFiles(IoSummary io) =>
        io.ReadModes?.Where(m => m.NoCacheBytes * 2 >= m.CacheBytes + m.NoCacheBytes + m.PagingBytes && m.NoCacheBytes > 0).Select(m => m.Path) ?? [];

    private const int CancelCheckRows = 4096;

    private static List<Series> ReadSeries(string directory, string game, IReadOnlyCollection<string>? knownGameNames, Func<bool>? cancelled)
    {
        CheckCancelled(cancelled);
        var all = new List<Series>();
        if (!Directory.Exists(directory))
        {
            return all;
        }

        // 새 키 파일과 옛 키 파일을 함께 찾고, 같은 시작 시각이 두 키로 다 있으면 먼저 오는 새 키 파일만 씀
        var byStamp = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in PlaySeriesKeys.KeysFor(game, knownGameNames))
        {
            CheckCancelled(cancelled);
            var pattern = new Regex($@"^{Regex.Escape(key)}_(\d{{8}}-\d{{6}})\.csv$", RegexOptions.CultureInvariant);
            foreach (string file in Directory.EnumerateFiles(directory, key + "_*.csv"))
            {
                CheckCancelled(cancelled);
                Match m = pattern.Match(Path.GetFileName(file));
                if (m.Success)
                {
                    _ = byStamp.TryAdd(m.Groups[1].Value, file);
                }
            }
        }

        foreach ((string stamp, string path) in byStamp)
        {
            CheckCancelled(cancelled);
            DateTime local = DateTime.ParseExact(stamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string[] lines;
            try
            {
                lines = File.ReadAllLines(path);
                CheckCancelled(cancelled);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue; // 쓰는 중인 파일은 건너뜀
            }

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
            int row = 0;
            foreach (string line in lines.Skip(1))
            {
                if (++row % CancelCheckRows == 0)
                {
                    CheckCancelled(cancelled);
                }

                string[] f = line.Split(',');
                if (t >= f.Length || f.Length <= phase || !double.TryParse(f[t], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds))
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

        CheckCancelled(cancelled);
        List<Series> ordered = [.. all.OrderBy(s => s.StartUtc)];
        CheckCancelled(cancelled);
        return ordered;
    }

    private static void CheckCancelled(Func<bool>? cancelled)
    {
        if (cancelled?.Invoke() == true)
        {
            throw new OperationCanceledException();
        }
    }

    private static double Cell(string[] f, int index, double blank = 0) =>
        index >= 0 && index < f.Length && double.TryParse(f[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : blank;
}
