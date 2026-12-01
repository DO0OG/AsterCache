namespace AsterCache.Core.Trace;

/// 디스크 읽기 시간 모형: 덩어리 하나를 읽는 데 시크 한 번과 전송이 듭니다. NearSeek 이면 100 MB 미만 거리의 시크를 8 ms 로 셉니다 (민감도 변형).
public sealed record LoadPhaseDisk(double SeekMs, double MBps, bool NearSeek = false)
{
    public const double NearSeekMs = 8;
    public const long NearBytes = 100_000_000;

    public double SeekSeconds(long distanceBytes) => (NearSeek && distanceBytes < NearBytes ? Math.Min(NearSeekMs, SeekMs) : SeekMs) / 1000;

    public double TransferSeconds(long bytes) => bytes / (MBps * 1e6);

    /// 앞 덩어리와 멀리 떨어진 덩어리 하나를 읽는 시간.
    public double ChunkSeconds(long bytes) => SeekSeconds(long.MaxValue) + TransferSeconds(bytes);
}

/// 디스크에서 물리 위치가 이어진 블록 묶음. Start·Length 는 물리 바이트이고 빈 곳을 포함하며, TauMinS 는 속한 블록 가운데 가장 이른 첫 읽기 시각입니다.
public sealed record LoadPhaseChunk(long Start, long Length, double TauMinS, long[] Keys)
{
    public long End => Start + Length;
}

/// 집합을 덩어리로 묶고 틈 안에 읽을 앞부분을 정하는 순수 계산.
public static class LoadPhasePlanner
{
    /// 블록을 물리 위치 순으로 놓고 사이 빈 곳이 ChunkMergeBytes 이하이면 한 덩어리로 묶습니다 (결과는 물리 순).
    public static List<LoadPhaseChunk> Chunks(IEnumerable<LoadPhaseSetBlock> blocks, Func<long, long> physicalOf)
    {
        var chunks = new List<LoadPhaseChunk>();
        long start = 0;
        long end = 0;
        double tau = 0;
        var keys = new List<long>();
        foreach ((long pos, LoadPhaseSetBlock b) in blocks.Select(b => (Pos: physicalOf(b.Key), Block: b)).OrderBy(x => x.Pos).ThenBy(x => x.Block.Key))
        {
            if (keys.Count > 0 && pos - end <= LoadPhaseRules.ChunkMergeBytes)
            {
                end = Math.Max(end, pos + LoadBoundaries.Block);
                tau = Math.Min(tau, b.TauS);
                keys.Add(b.Key);
                continue;
            }

            if (keys.Count > 0)
            {
                chunks.Add(new LoadPhaseChunk(start, end - start, tau, [.. keys]));
                keys.Clear();
            }

            (start, end, tau) = (pos, pos + LoadBoundaries.Block, b.TauS);
            keys.Add(b.Key);
        }

        if (keys.Count > 0)
        {
            chunks.Add(new LoadPhaseChunk(start, end - start, tau, [.. keys]));
        }

        return chunks;
    }

    /// 물리 순으로 놓인 덩어리를 차례로 읽을 때 덩어리마다 다 읽는 시각 (startS 에서 시작, 첫 덩어리는 먼 시크).
    public static double[] DoneTimes(IReadOnlyList<LoadPhaseChunk> inPhysicalOrder, LoadPhaseDisk disk, double startS)
    {
        var done = new double[inPhysicalOrder.Count];
        double t = startS;
        long previousEnd = 0;
        for (int i = 0; i < done.Length; i++)
        {
            LoadPhaseChunk c = inPhysicalOrder[i];
            t += disk.SeekSeconds(i == 0 ? long.MaxValue : Math.Abs(c.Start - previousEnd)) + disk.TransferSeconds(c.Length);
            done[i] = t;
            previousEnd = c.End;
        }

        return done;
    }

    /// 덩어리 목록 (물리 순) 을 모두 읽는 모형 시간.
    public static double ModelSeconds(IReadOnlyList<LoadPhaseChunk> inPhysicalOrder, LoadPhaseDisk disk) =>
        inPhysicalOrder.Count == 0 ? 0 : DoneTimes(inPhysicalOrder, disk, 0)[^1];

    /// 틈 앞부분: 덩어리를 가장 이른 첫 읽기 시각 순으로 하나씩 더하며 읽는 시간 합이 budgetS 를 넘기 직전까지 고른 것 (물리 순으로 돌려줌).
    /// 합은 덩어리마다 먼 시크 한 번을 세는 값이라 덩어리끼리 1 MiB 넘게 떨어진 기본 모형에서는 물리 순 시간과 같습니다.
    public static List<LoadPhaseChunk> GapPrefix(IReadOnlyList<LoadPhaseChunk> chunks, double budgetS, LoadPhaseDisk disk)
    {
        var picked = new List<LoadPhaseChunk>();
        double used = 0;
        foreach (LoadPhaseChunk c in chunks.OrderBy(c => c.TauMinS).ThenBy(c => c.Start))
        {
            used += disk.ChunkSeconds(c.Length);
            if (used > budgetS)
            {
                break;
            }

            picked.Add(c);
        }

        picked.Sort((a, b) => a.Start.CompareTo(b.Start));
        return picked;
    }
}

/// 구간 읽기의 메모리 예산: 이 구간에 올린 누계 L 은 min(상한, 가용 − 게임이 더 가져갈 양 − 여유) 를 넘지 못합니다.
/// 대기 목록으로 올리는 읽기는 가용을 줄이지 않으므로 (가용 = 대기 + 빈 + 0 목록) 남은 집합이 아니라 올린 누계에 겁니다.
public static class LoadPhaseBudget
{
    /// 게임이 더 가져갈 양: 이 게임의 지난 플레이들이 구간 안에서 쓴 작업 집합 최댓값의 중앙값 − 지금 작업 집합. 기록이 없으면 물리 메모리의 40%.
    public static double GameGrowthMib(IReadOnlyList<double> pastMaxWsMib, double wsNowMib, double ramMib)
    {
        if (pastMaxWsMib.Count == 0)
        {
            return ramMib * LoadPhaseRules.GameShareOfRam;
        }

        double[] sorted = [.. pastMaxWsMib.Order()];
        double median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
        return Math.Max(0, median - wsNowMib);
    }

    /// 올린 누계가 넘지 말아야 할 한도 (MiB).
    public static double LimitMib(double availMib, double growthMib, double capMib) =>
        Math.Max(0, Math.Min(capMib, availMib - growthMib - LoadPhaseRules.ReserveMib));

    /// 다음 묶음까지 올려도 한도 안인가.
    public static bool CanRead(double loadedMib, double nextMib, double limitMib) => loadedMib + nextMib <= limitMib;
}
