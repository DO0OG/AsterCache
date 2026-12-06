namespace AsterCache.Core.Trace;

/// 평가에 쓰는 구간 기록 하나 (플레이 하나가 연 구간 하나). 시각은 모두 구간을 연 실행 파일이 실행된 때를 0 으로 한 초입니다.
/// Need: 구간 안에서 게임이 처음 읽은 캐시 가능 블록 (키 → 첫 논리 읽기 초).
/// DiskWaited: 그 가운데 첫 논리 읽기에 대응하는 디스크 읽기가 있던 (게임이 디스크에서 기다린) 블록. 집계를 쓸 수 없으면 null 이고 이유는 DiskNote 에 적습니다 (그 구간은 "견줄 수 없음").
/// Seconds: 구간을 포함하는 초 단위 기록 (없으면 null, 그러면 메모리 예산·밀려남을 모형에 넣지 않음). ServiceReadMib: 그 구간에 서비스가 읽은 양 (참고 값, 기록에 없으면 null).
public sealed record LoadPhasePlay(string Id, double WindowS, double? GapS, IReadOnlyDictionary<long, float> Need, IReadOnlySet<long>? DiskWaited,
    IReadOnlyList<PlaySecond>? Seconds, double? ServiceReadMib = null, string? DiskNote = null);

public enum LoadPhaseGapMode
{
    /// 앞선 틈 관측의 아래 사분위 (25% 지점).
    Q25,

    /// 앞선 틈 관측의 최솟값.
    Min,
}

/// Segments: 블록 하나가 놓인 물리 조각 (파일 안 위치 순). Hash: 블록 키 → 0~1 값, 미리 예열한 범위 목록 가운데 남아 있는 블록을 고르는 데 쓰며 플레이를 더해도 같은 블록이 같은 쪽에 남도록 파일 경로와 오프셋으로 정해야 합니다.
public sealed record LoadPhaseEvalOptions(
    LoadPhaseSetRule Rule,
    int MinHistory,
    LoadPhaseDisk Disk,
    Func<long, IReadOnlyList<LoadPhaseSegment>> Segments,
    double RamMib,
    LoadPhaseGapMode GapMode = LoadPhaseGapMode.Q25,
    double? FixedGapS = null,
    IReadOnlyList<double>? ResidentShares = null,
    Func<long, double>? Hash = null);

/// 한 방식의 한 구간 결과. 비율은 구간의 필요 블록 수 (또는 예열한 블록 수) 에 대한 비율이고 null 은 잴 수 없음 (n/a) 입니다.
/// TimelyShare: 게임이 처음 읽을 때 메모리에 있던 필요 블록 비율. StartShare: 큰 읽기 시작 시점에 메모리에 있던 비율. WasteShare: 예열한 블록 (사이에 낀 빈 곳 포함) 가운데 구간에 쓰이지 않은 비율.
/// ReadSeconds: 틈에서 읽은 모형 시간 (상주 표본 제외). PreReadSeconds: 미리 예열하는 읽기 전체의 모형 시간. LoadedMib: 틈에서 읽은 양 (지금 방식은 서비스가 읽은 양).
/// PeakMib: 예열해 두고 아직 안 쓴 양의 최댓값. EvictedMib: 모형이 메모리 부족으로 밀려난 것으로 본 양. 세 값 모두 읽는 범위 (빈 곳 포함) 의 같은 블록 목록에서 셉니다.
public sealed record LoadPhaseMethodResult(
    string Name,
    double? TimelyShare,
    double? StartShare,
    double? WasteShare,
    double? ReadSeconds,
    double? PreReadSeconds,
    double? LoadedMib,
    double? PeakMib,
    double? EvictedMib,
    string? Note);

/// GapObservations: 이 구간의 앞선 틈 관측 수 (최근 GapObservations 개 안), GapBudgetS 가 null 이면 판정 보류입니다.
public sealed record LoadPhaseEvalPlay(string Id, int HistoryPlays, double NeedMib, double WindowS, double? GapS, int GapObservations, double? GapBudgetS, double SetMib,
    IReadOnlyList<LoadPhaseMethodResult> Methods);

/// 방식 하나의 평가 구간 전체 요약. NotBelowCurrent: 지금 방식과 견줄 수 있는 구간 가운데 제때 비율이 지금 방식 이상인 수.
public sealed record LoadPhaseMethodSummary(string Name, int Plays, double? MedianTimely, double? MedianStart, double? MedianWaste, double? MedianReadSeconds,
    int NotBelowCurrent, int Comparable, double? MedianStartMinusCurrent, double? MinStartMinusCurrent);

/// 앞선 플레이들로 배우고 다음 플레이에 적용했을 때의 구간별 효과를 방식 셋 (지금 방식의 잰 값, 틈 읽기만, 미리 예열하고 틈에서 캐시에 없는 것만 채움) 에 대해 셉니다.
/// 평가 구간 i 의 범위 목록과 틈 예산은 i 보다 앞선 구간으로만 만들어 배우는 플레이와 평가 플레이가 섞이지 않습니다 (입력은 시간 순으로 놓여 있어야 함).
public static class LoadPhaseEval
{
    public const string CurrentName = "current";
    public const string GapOnlyName = "gap-only";

    public static string PreloadedName(double share) => $"preloaded-{share * 100:0}%";

    public static List<LoadPhaseEvalPlay> Evaluate(IReadOnlyList<LoadPhasePlay> playsOldestFirst, LoadPhaseEvalOptions o)
    {
        var results = new List<LoadPhaseEvalPlay>();
        long cap = LoadPhaseRules.CapBlocks(o.RamMib);
        for (int i = Math.Max(1, o.MinHistory); i < playsOldestFirst.Count; i++)
        {
            LoadPhasePlay p = playsOldestFirst[i];
            LoadPhasePlay[] history = [.. playsOldestFirst.Skip(Math.Max(0, i - LoadPhaseRules.HistoryPlays)).Take(Math.Min(i, LoadPhaseRules.HistoryPlays))];
            List<LoadPhaseSetBlock> set = LoadPhaseSetBuilder.SelectKey([.. history.Select(h => h.Need)], cap, o.Rule);
            List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks(set, o.Segments);
            (double? budget, int observations) = GapBudget([.. playsOldestFirst.Take(i)], o);
            var methods = new List<LoadPhaseMethodResult> { Current(p) };
            methods.Add(GapOnly(p, history, chunks, budget, observations, o));
            foreach (double share in o.ResidentShares ?? [0, 0.5, 1])
            {
                methods.Add(Preloaded(p, history, set, chunks, budget, observations, share, o));
            }

            results.Add(new LoadPhaseEvalPlay(p.Id, history.Length, p.Need.Count * 64d / 1024, p.WindowS, p.GapS, observations, budget, set.Count * 64d / 1024, methods));
        }

        return results;
    }

    /// 지금 방식의 잰 값: 구간 필요 블록 가운데 첫 논리 읽기에 대응하는 디스크 읽기가 없던 (메모리에서 채워진) 비율. 시작 시점 비율은 서비스가 읽은 시각이 기록에 없어 셀 수 없습니다.
    private static LoadPhaseMethodResult Current(LoadPhasePlay p)
    {
        double? timely = TimelyShare(p.Need, p.DiskWaited);
        return new LoadPhaseMethodResult(CurrentName, timely, null, null, null, null, p.ServiceReadMib, null, null, p.DiskWaited is null ? $"not comparable: {p.DiskNote ?? "no I/O summary"}" : null);
    }

    /// 구간 필요 블록 가운데 게임이 디스크에서 기다리지 않은 (처음 읽을 때 메모리에 있던) 비율. 집계를 쓸 수 없으면 (waited 가 null) 잴 수 없음입니다.
    public static double? TimelyShare(IReadOnlyDictionary<long, float> need, IReadOnlySet<long>? waited) =>
        waited is null || need.Count == 0 ? null : (need.Count - waited.Count) / (double)need.Count;

    /// 틈 예산: 같은 열쇠의 앞선 구간들의 틈 관측 (최근 GapObservations 개) 의 아래 사분위, 관측이 MinGapObservations 개 미만이면 null (판정 보류: 이 경로를 돌리지 않음). 사용자가 준 값은 그대로 씁니다.
    private static (double? Budget, int Observations) GapBudget(LoadPhasePlay[] earlier, LoadPhaseEvalOptions o)
    {
        double[] gaps = [.. earlier.Where(h => h.GapS.HasValue).TakeLast(LoadPhaseRules.GapObservations).Select(h => h.GapS!.Value).Order()];
        if (o.FixedGapS is { } fixedGap)
        {
            return (fixedGap, gaps.Length);
        }

        return (gaps.Length < LoadPhaseRules.MinGapObservations ? null : o.GapMode == LoadPhaseGapMode.Min ? gaps[0] : gaps[gaps.Length / 4], gaps.Length);
    }

    private static string Withheld(int observations) => $"gap budget withheld: {observations} earlier gap observations (need {LoadPhaseRules.MinGapObservations})";

    private static LoadPhaseMethodResult GapOnly(LoadPhasePlay p, LoadPhasePlay[] history, List<LoadPhaseChunk> chunks, double? budget, int observations, LoadPhaseEvalOptions o)
    {
        if (budget is null)
        {
            return Empty(GapOnlyName, Withheld(observations));
        }

        List<(long Key, double LoadS)> loaded = ReadGap(p, history, chunks, budget.Value, o, out double readSeconds, out double loadedMib);
        return Score(GapOnlyName, p, loaded, readSeconds, null, loadedMib, p.GapS is null ? "no observed gap in this play: start share n/a" : null);
    }

    /// 정밀 범위 목록 전체를 미리 예열했다고 보고 share 만큼이 실행 파일이 실행될 때까지 남아 있다고 가정합니다 (남는 블록은 경로와 오프셋의 해시로 정함).
    /// 상주 표본으로 캐시에 없는 것을 알아내 그 블록만 틈에서 읽습니다.
    private static LoadPhaseMethodResult Preloaded(LoadPhasePlay p, LoadPhasePlay[] history, List<LoadPhaseSetBlock> set, List<LoadPhaseChunk> chunks, double? budget, int observations, double share, LoadPhaseEvalOptions o)
    {
        Func<long, double> hash = o.Hash ?? Unit;
        List<(long Key, double LoadS)> resident = [.. set.Where(b => hash(b.Key) < share).Select(b => (b.Key, -1d))];
        HashSet<long> residentKeys = [.. resident.Select(r => r.Key)];
        List<LoadPhaseChunk> missing = LoadPhasePlanner.Chunks(set.Where(b => !residentKeys.Contains(b.Key)), o.Segments);
        double pre = LoadPhasePlanner.ModelSeconds(chunks, o.Disk);
        double readSeconds = 0;
        double loadedMib = 0;
        List<(long Key, double LoadS)> gap = [];
        string? note;
        if (budget is null)
        {
            note = missing.Count > 0 ? $"{Withheld(observations)}: only the resident part counts" : null;
        }
        else
        {
            gap = ReadGap(p, history, missing, budget.Value, o, out readSeconds, out loadedMib);
            note = p.GapS is null ? "no observed gap in this play: start share n/a" : null;
        }

        return Score(PreloadedName(share), p, [.. resident, .. gap.Where(g => !residentKeys.Contains(g.Key))], readSeconds, pre, loadedMib, note);
    }

    /// 틈에서 덩어리를 읽은 결과: 앞부분을 정해 물리 순으로 읽고, 큰 읽기 시작 (관측이 없으면 예산 안의 앞부분 전체) 전에 다 읽은 덩어리까지만 예열된 것으로 셉니다.
    /// 덩어리마다 메모리 예산 (예열한 누계 ≤ 한도) 을 그 시각의 가용·작업 집합 (기록이 있을 때) 으로 확인하고, 넘으면 거기서 멈춥니다. 예열되는 블록은 읽는 범위가 포함하는 모든 블록입니다.
    private static List<(long Key, double LoadS)> ReadGap(LoadPhasePlay p, LoadPhasePlay[] history, List<LoadPhaseChunk> chunks, double budget, LoadPhaseEvalOptions o,
        out double readSeconds, out double loadedMib)
    {
        double start = LoadPhaseRules.DetectDelaySeconds + (LoadPhaseRules.ProbeSamples * o.Disk.SeekSeconds(long.MaxValue));
        List<LoadPhaseChunk> prefix = LoadPhasePlanner.GapPrefix(chunks, budget - start, o.Disk);
        double[] done = LoadPhasePlanner.DoneTimes(prefix, o.Disk, start);
        double cut = p.GapS ?? double.PositiveInfinity;
        double capMib = LoadPhaseRules.CapBlocks(o.RamMib) * 64d / 1024;
        double[] pastMaxWs = [.. history.Where(h => h.Seconds is { Count: > 0 }).Select(h => h.Seconds!.Max(s => s.GameWsMib))];
        var loaded = new List<(long, double)>();
        loadedMib = 0;
        readSeconds = 0;
        for (int i = 0; i < prefix.Count && done[i] <= cut; i++)
        {
            double mib = prefix[i].Length / 1048576d;
            double limit = capMib;
            if (SecondAt(p.Seconds, done[i]) is { } s)
            {
                limit = LoadPhaseBudget.LimitMib(s.AvailMib, LoadPhaseBudget.GameGrowthMib(pastMaxWs, s.GameWsMib, o.RamMib), capMib);
            }

            if (!LoadPhaseBudget.CanRead(loadedMib, mib, limit))
            {
                break;
            }

            loadedMib += mib;
            readSeconds = done[i] - start;
            loaded.AddRange(prefix[i].Keys.Select(k => (k, done[i])));
        }

        return loaded;
    }

    /// 예열한 블록 목록으로 제때·시작 시점·쓰이지 않은 읽기 비율을 셉니다. 예열한 뒤 가용이 모자라 밀려난 블록 (아직 안 쓴 것 가운데 먼저 예열한 순) 은 메모리에 없던 것으로 봅니다.
    /// 같은 블록이 둘 이상 예열되면 먼저 예열된 것만 셉니다.
    private static LoadPhaseMethodResult Score(string name, LoadPhasePlay p, List<(long Key, double LoadS)> loadedRaw, double? readSeconds, double? preReadSeconds, double loadedMib, string? note)
    {
        List<(long Key, double LoadS)> loaded = [.. loadedRaw.GroupBy(l => l.Key).Select(g => (g.Key, g.Min(l => l.LoadS))).OrderBy(l => l.Item2)];
        Dictionary<long, double> evictedAt = Evictions(loaded, p, out double peakMib);
        int timely = 0;
        int start = 0;
        int used = 0;
        foreach ((long key, double loadS) in loaded)
        {
            if (!p.Need.TryGetValue(key, out float firstUse))
            {
                continue;
            }

            used++;
            double evicted = evictedAt.GetValueOrDefault(key, double.PositiveInfinity);
            timely += loadS <= firstUse && evicted > firstUse ? 1 : 0;
            start += p.GapS is { } gap && loadS <= gap && evicted > gap ? 1 : 0;
        }

        double need = Math.Max(1, p.Need.Count);
        return new LoadPhaseMethodResult(name, timely / need, p.GapS is null ? null : start / need, loaded.Count == 0 ? null : 1 - ((double)used / loaded.Count),
            readSeconds, preReadSeconds, loadedMib, peakMib, evictedAt.Count * 64d / 1024, note);
    }

    private static LoadPhaseMethodResult Empty(string name, string note) => new(name, null, null, null, null, null, null, null, null, note);

    /// 메모리 모형: 초마다 예열해 두고 아직 안 쓴 양이 (가용 − 게임이 더 가져갈 양: 이 플레이 작업 집합 최댓값 − 지금 값) 을 넘으면 먼저 예열한 블록부터 밀려납니다.
    /// 기록이 없으면 밀려남이 없습니다. peakMib 는 예열해 두고 아직 안 쓴 양의 최댓값 (기록이 없으면 예열한 전체).
    private static Dictionary<long, double> Evictions(List<(long Key, double LoadS)> loaded, LoadPhasePlay p, out double peakMib)
    {
        var evictedAt = new Dictionary<long, double>();
        peakMib = loaded.Count * 64d / 1024;
        if (p.Seconds is not { Count: > 0 } seconds)
        {
            return evictedAt;
        }

        double maxWs = seconds.Max(s => s.GameWsMib);
        var live = new List<(long Key, double LoadS)>();
        int next = 0;
        peakMib = 0;
        foreach (PlaySecond s in seconds)
        {
            for (; next < loaded.Count && loaded[next].LoadS <= s.T; next++)
            {
                live.Add(loaded[next]);
            }

            live.RemoveAll(b => p.Need.TryGetValue(b.Key, out float firstUse) && firstUse <= s.T);
            peakMib = Math.Max(peakMib, live.Count * 64d / 1024);
            double over = (live.Count * 64d / 1024) - (s.AvailMib - Math.Max(0, maxWs - s.GameWsMib));
            if (over > 0)
            {
                int count = Math.Min(live.Count, (int)Math.Ceiling(over * 1024 / 64));
                foreach ((long key, _) in live.Take(count))
                {
                    evictedAt[key] = s.T;
                }

                live.RemoveRange(0, count);
            }
        }

        return evictedAt;
    }

    /// 시각 t 이하인 마지막 초 단위 기록 (없으면 null).
    private static PlaySecond? SecondAt(IReadOnlyList<PlaySecond>? seconds, double t)
    {
        if (seconds is not { Count: > 0 })
        {
            return null;
        }

        int lo = 0;
        int hi = seconds.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (seconds[mid].T <= t)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return seconds[lo];
    }

    /// 키로 정해지는 0~1 값 (splitmix64): 같은 키는 언제나 같은 값입니다. 파일 번호는 읽는 플레이마다 달라질 수 있으므로 명령은 경로와 오프셋의 해시를 넘깁니다 (Hash 옵션).
    public static double Unit(long key)
    {
        ulong z = (ulong)key + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) * (1.0 / (1UL << 53));
    }

    /// 방식별 중앙값과 지금 방식과의 비교. 지금 방식 값이 없는 (견줄 수 없는) 구간은 비교와 "지금 방식 이상" 횟수에서 빠집니다.
    public static List<LoadPhaseMethodSummary> Summarize(IReadOnlyList<LoadPhaseEvalPlay> plays)
    {
        var summaries = new List<LoadPhaseMethodSummary>();
        if (plays.Count == 0)
        {
            return summaries;
        }

        for (int m = 0; m < plays[0].Methods.Count; m++)
        {
            double?[] current = [.. plays.Select(p => p.Methods[0].TimelyShare)];
            LoadPhaseMethodResult[] mine = [.. plays.Select(p => p.Methods[m])];
            int comparable = 0;
            int notBelow = 0;
            var startMinus = new List<double>();
            for (int i = 0; i < mine.Length; i++)
            {
                if (m > 0 && current[i] is { } cur && mine[i].TimelyShare is { } timely)
                {
                    comparable++;
                    notBelow += timely >= cur ? 1 : 0;
                    if (mine[i].StartShare is { } start)
                    {
                        startMinus.Add(start - cur);
                    }
                }
            }

            summaries.Add(new LoadPhaseMethodSummary(mine[0].Name, mine.Count(r => r.TimelyShare is not null), MedianOf(mine.Select(r => r.TimelyShare)), MedianOf(mine.Select(r => r.StartShare)),
                MedianOf(mine.Select(r => r.WasteShare)), MedianOf(mine.Select(r => r.ReadSeconds)), notBelow, comparable,
                startMinus.Count == 0 ? null : MedianOf(startMinus.Select(v => (double?)v)), startMinus.Count == 0 ? null : startMinus.Min()));
        }

        return summaries;
    }

    private static double? MedianOf(IEnumerable<double?> values)
    {
        double[] sorted = [.. values.Where(v => v.HasValue).Select(v => v!.Value).Order()];
        return sorted.Length == 0 ? null : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }
}
