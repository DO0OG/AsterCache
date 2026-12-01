namespace AsterCache.Core.Trace;

/// 평가에 쓰는 플레이 하나의 구간 기록. 시각은 모두 구간 시작을 0 으로 한 초입니다.
/// Need: 구간 안에서 게임이 처음 읽은 캐시 가능 블록 (키 → 첫 논리 읽기 초). DiskRead: 그 가운데 디스크 읽기가 관찰된 블록 (집계가 없으면 null).
/// Seconds: 구간을 덮는 초 단위 기록 (없으면 null, 그러면 메모리 예산·밀려남을 모형에 넣지 않음). ServiceReadMib: 그 구간에 서비스가 읽은 양 (참고 값).
public sealed record LoadPhasePlay(string Id, double WindowS, double? GapS, IReadOnlyDictionary<long, float> Need, IReadOnlySet<long>? DiskRead,
    IReadOnlyList<PlaySecond>? Seconds, double? ServiceReadMib = null);

public enum LoadPhaseGapMode
{
    /// 앞선 틈 기록의 25% 지점 (기록이 3개 미만이면 최솟값).
    Q25,

    /// 앞선 틈 기록의 최솟값.
    Min,
}

public sealed record LoadPhaseEvalOptions(
    LoadPhaseSetRule Rule,
    int MinHistory,
    LoadPhaseDisk Disk,
    Func<long, long> Physical,
    double RamMib,
    LoadPhaseGapMode GapMode = LoadPhaseGapMode.Q25,
    double? FixedGapS = null,
    IReadOnlyList<double>? ResidentShares = null);

/// 한 방식의 한 플레이 결과. 비율은 구간의 필요 블록 수 (또는 올린 블록 수) 에 대한 몫입니다.
/// TimelyShare: 게임이 처음 읽을 때 메모리에 있던 필요 블록 몫. StartShare: 큰 읽기 시작 시점에 메모리에 있던 몫. WasteShare: 올린 블록 가운데 구간에 쓰이지 않은 몫.
/// ReadSeconds: 틈에서 읽은 모형 시간 (상주 표본 제외). PreReadSeconds: 미리 올려 두는 읽기 전체의 모형 시간. LoadedMib: 틈에서 읽은 양 (지금 방식은 서비스가 읽은 양).
/// PeakMib: 올려 두고 아직 안 쓴 양의 최댓값. EvictedMib: 모형이 메모리 부족으로 밀려난 것으로 본 양.
public sealed record LoadPhaseMethodResult(
    string Name,
    double? TimelyShare,
    double? StartShare,
    double? WasteShare,
    double? ReadSeconds,
    double? PreReadSeconds,
    double? LoadedMib,
    double PeakMib,
    double EvictedMib,
    string? Note);

public sealed record LoadPhaseEvalPlay(string Id, int HistoryPlays, double NeedMib, double WindowS, double? GapS, double? GapBudgetS, double SetMib,
    IReadOnlyList<LoadPhaseMethodResult> Methods);

/// 방식 하나의 평가 플레이 전체 요약. NotBelowCurrent: 지금 방식과 견줄 수 있는 플레이 가운데 제때 비율이 지금 방식 이상인 수.
public sealed record LoadPhaseMethodSummary(string Name, int Plays, double? MedianTimely, double? MedianStart, double? MedianWaste, double? MedianReadSeconds,
    int NotBelowCurrent, int Comparable, double? MedianStartMinusCurrent, double? MinStartMinusCurrent);

/// 앞선 플레이들로 배우고 다음 플레이에 적용했을 때의 구간별 효과를 방식 셋 (지금 방식의 잰 값, 틈 읽기만, 미리 올려 두고 틈에서 빠진 것만 채움) 에 대해 셉니다.
/// 평가 플레이 i 의 집합은 i 보다 앞선 플레이로만 만들어 배우는 플레이와 평가 플레이가 섞이지 않습니다.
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
            List<LoadPhaseSetBlock> set = LoadPhaseSet.Select([.. history.Select(h => h.Need)], cap, o.Rule);
            List<LoadPhaseChunk> chunks = LoadPhasePlanner.Chunks(set, o.Physical);
            double? budget = GapBudget(history, o);
            var methods = new List<LoadPhaseMethodResult> { Current(p) };
            methods.Add(GapOnly(p, history, set, chunks, budget, o));
            foreach (double share in o.ResidentShares ?? [0, 0.5, 1])
            {
                methods.Add(Preloaded(p, history, set, chunks, budget, share, o));
            }

            results.Add(new LoadPhaseEvalPlay(p.Id, history.Length, p.Need.Count * 64d / 1024, p.WindowS, p.GapS, budget, set.Count * 64d / 1024, methods));
        }

        return results;
    }

    /// 지금 방식의 잰 값: 구간 필요 블록 가운데 같은 창에서 디스크 읽기가 없던 (메모리에서 채워진) 몫. 시작 시점 비율은 서비스가 읽은 시각이 기록에 없어 셀 수 없습니다.
    private static LoadPhaseMethodResult Current(LoadPhasePlay p)
    {
        double? timely = p.DiskRead is null || p.Need.Count == 0 ? null : p.Need.Keys.Count(k => !p.DiskRead.Contains(k)) / (double)p.Need.Count;
        return new LoadPhaseMethodResult(CurrentName, timely, null, null, null, null, p.ServiceReadMib, 0, 0, p.DiskRead is null ? "no I/O summary" : null);
    }

    /// 틈 예산: 앞선 틈 기록의 25% 지점 (3개 미만이면 최솟값, 없으면 null: 이 경로를 돌리지 않음).
    private static double? GapBudget(LoadPhasePlay[] history, LoadPhaseEvalOptions o)
    {
        if (o.FixedGapS is { } fixedGap)
        {
            return fixedGap;
        }

        double[] gaps = [.. history.Where(h => h.GapS.HasValue).Select(h => h.GapS!.Value).Order()];
        return gaps.Length == 0 ? null : o.GapMode == LoadPhaseGapMode.Min || gaps.Length < 3 ? gaps[0] : gaps[gaps.Length / 4];
    }

    private static LoadPhaseMethodResult GapOnly(LoadPhasePlay p, LoadPhasePlay[] history, List<LoadPhaseSetBlock> set, List<LoadPhaseChunk> chunks, double? budget, LoadPhaseEvalOptions o)
    {
        if (budget is null)
        {
            return Empty(GapOnlyName, "no gap record: the path would not run");
        }

        List<(long Key, double LoadS)> loaded = ReadGap(p, history, chunks, budget.Value, o, out double readSeconds, out double loadedMib);
        return Score(GapOnlyName, p, loaded, readSeconds, null, loadedMib, null);
    }

    /// 정밀 집합 전체를 미리 올려 두었다고 보고 share 만큼이 실행 파일이 뜬 순간까지 남아 있다고 가정합니다 (남는 블록은 키로 정해 고름).
    /// 상주 표본으로 빠진 것을 알아내 그 블록만 틈에서 읽습니다.
    private static LoadPhaseMethodResult Preloaded(LoadPhasePlay p, LoadPhasePlay[] history, List<LoadPhaseSetBlock> set, List<LoadPhaseChunk> chunks, double? budget, double share, LoadPhaseEvalOptions o)
    {
        List<(long Key, double LoadS)> resident = [.. set.Where(b => Unit(b.Key) < share).Select(b => (b.Key, -1d))];
        List<LoadPhaseChunk> missing = LoadPhasePlanner.Chunks(set.Where(b => Unit(b.Key) >= share), o.Physical);
        double pre = LoadPhasePlanner.ModelSeconds(chunks, o.Disk);
        double readSeconds = 0;
        double loadedMib = 0;
        List<(long Key, double LoadS)> gap = [];
        string? note = null;
        if (budget is null)
        {
            note = missing.Count > 0 ? "no gap record: only the resident part counts" : null;
        }
        else
        {
            gap = ReadGap(p, history, missing, budget.Value, o, out readSeconds, out loadedMib);
        }

        return Score(PreloadedName(share), p, [.. resident, .. gap], readSeconds, pre, loadedMib, note);
    }

    /// 틈에서 덩어리를 읽은 결과: 앞부분을 정해 물리 순으로 읽고, 큰 읽기 시작 (모르면 예산) 전에 다 읽은 덩어리까지만 올라간 것으로 셉니다.
    /// 덩어리마다 메모리 예산 (올린 누계 ≤ 한도) 을 그 시각의 가용·작업 집합 (기록이 있을 때) 으로 확인하고, 넘으면 거기서 멈춥니다.
    private static List<(long Key, double LoadS)> ReadGap(LoadPhasePlay p, LoadPhasePlay[] history, List<LoadPhaseChunk> chunks, double budget, LoadPhaseEvalOptions o,
        out double readSeconds, out double loadedMib)
    {
        double start = LoadPhaseRules.DetectDelaySeconds + (LoadPhaseRules.ProbeSamples * o.Disk.SeekSeconds(long.MaxValue));
        List<LoadPhaseChunk> prefix = LoadPhasePlanner.GapPrefix(chunks, budget - start, o.Disk);
        double[] done = LoadPhasePlanner.DoneTimes(prefix, o.Disk, start);
        double cut = p.GapS ?? budget;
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

    /// 올린 블록 목록으로 제때·시작 시점·헛읽기 비율을 셉니다. 올린 뒤 가용이 모자라 밀려난 블록 (아직 안 쓴 것 가운데 먼저 올린 순) 은 메모리에 없던 것으로 봅니다.
    private static LoadPhaseMethodResult Score(string name, LoadPhasePlay p, List<(long Key, double LoadS)> loaded, double? readSeconds, double? preReadSeconds, double loadedMib, string? note)
    {
        loaded.Sort((a, b) => a.LoadS.CompareTo(b.LoadS));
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

    private static LoadPhaseMethodResult Empty(string name, string note) => new(name, null, null, null, null, null, null, 0, 0, note);

    /// 메모리 모형: 초마다 올려 두고 아직 안 쓴 양이 (가용 − 게임이 더 가져갈 양: 이 플레이 작업 집합 최댓값 − 지금 값) 을 넘으면 먼저 올린 블록부터 밀려납니다.
    /// 기록이 없으면 밀려남이 없습니다. peakMib 는 올려 두고 아직 안 쓴 양의 최댓값 (기록이 없으면 올린 전체).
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

    /// 키로 정해지는 0~1 값 (splitmix64): 같은 키는 언제나 같은 값이라 "남아 있는 블록" 고르기가 다시 돌려도 같습니다.
    private static double Unit(long key)
    {
        ulong z = (ulong)key + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) * (1.0 / (1UL << 53));
    }

    /// 방식별 중앙값과 지금 방식과의 비교.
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
