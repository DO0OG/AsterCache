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

/// 한 파일 안에서 물리 위치가 이어진 읽기 조각 (물리 바이트).
public readonly record struct LoadPhaseSegment(long Start, long Length)
{
    public long End => Start + Length;
}

/// 한 번에 예열하는 읽기 단위. Segments 는 실제로 낼 읽기 범위이고 (한 파일 안, 빈 곳 포함, 조각난 블록은 조각마다 따로) 읽는 시간·예열되는 양·쓰이지 않은 읽기·메모리는 모두 이 범위에서 셉니다.
/// Keys 는 이 범위가 메모리에 예열하는 모든 블록 (고른 블록과 사이에 낀 빈 곳의 블록), TauMinS 는 고른 블록 가운데 가장 이른 첫 읽기 시각입니다.
public sealed record LoadPhaseChunk(IReadOnlyList<LoadPhaseSegment> Segments, double TauMinS, long[] Keys)
{
    public long Start => Segments[0].Start;

    public long End => Segments[^1].End;

    public long Length => Segments.Sum(s => s.Length);
}

/// 범위 목록을 덩어리로 묶고 틈 안에 읽을 앞부분을 정하는 순수 계산.
public static class LoadPhasePlanner
{
    /// 블록을 파일마다 놓고, 블록 번호 사이 빈 곳이 ChunkMergeBytes 이하이고 그 빈 곳이 물리적으로도 이어져 있으면 (조각 경계가 없으면) 한 덩어리로 묶습니다.
    /// 파일이 다르면 물리 주소가 이어져 있어도 묶지 않고, 조각난 블록 (segmentsOf 가 둘 이상) 은 첫 클러스터부터 이어진 것으로 보지 않고 조각마다 읽는 따로 덩어리로 둡니다. 결과는 물리 순입니다.
    public static List<LoadPhaseChunk> Chunks(IEnumerable<LoadPhaseSetBlock> blocks, Func<long, IReadOnlyList<LoadPhaseSegment>> segmentsOf)
    {
        var chunks = new List<LoadPhaseChunk>();
        foreach (IGrouping<long, LoadPhaseSetBlock> file in blocks.GroupBy(b => b.Key >> 32))
        {
            long previous = -1;
            var segment = default(LoadPhaseSegment);
            double tau = 0;
            var keys = new List<long>();
            void Flush()
            {
                if (keys.Count > 0)
                {
                    chunks.Add(new LoadPhaseChunk([segment], tau, [.. keys]));
                    keys.Clear();
                }
            }

            foreach (LoadPhaseSetBlock b in file.OrderBy(b => b.Key))
            {
                long number = b.Key & 0xFFFFFFFFL;
                IReadOnlyList<LoadPhaseSegment> pieces = segmentsOf(b.Key);
                if (pieces.Count != 1)
                {
                    Flush();
                    previous = -1;
                    chunks.Add(new LoadPhaseChunk(pieces, b.TauS, [b.Key]));
                    continue;
                }

                long skipped = number - previous - 1;
                if (keys.Count > 0 && skipped * LoadBoundaries.Block <= LoadPhaseRules.ChunkMergeBytes && pieces[0].Start - segment.End == skipped * LoadBoundaries.Block)
                {
                    for (long filler = previous + 1; filler < number; filler++)
                    {
                        keys.Add((b.Key & ~0xFFFFFFFFL) | filler);
                    }

                    segment = new LoadPhaseSegment(segment.Start, pieces[0].End - segment.Start);
                    tau = Math.Min(tau, b.TauS);
                }
                else
                {
                    Flush();
                    (segment, tau) = (pieces[0], b.TauS);
                }

                keys.Add(b.Key);
                previous = number;
            }

            Flush();
        }

        chunks.Sort((a, b) => a.Start.CompareTo(b.Start));
        return chunks;
    }

    /// 물리 순으로 놓인 덩어리를 차례로 읽을 때 덩어리마다 다 읽는 시각 (startS 에서 시작, 첫 조각은 먼 시크). 조각마다 시크와 전송이 듭니다.
    public static double[] DoneTimes(IReadOnlyList<LoadPhaseChunk> inPhysicalOrder, LoadPhaseDisk disk, double startS)
    {
        var done = new double[inPhysicalOrder.Count];
        double t = startS;
        long? previousEnd = null;
        for (int i = 0; i < done.Length; i++)
        {
            foreach (LoadPhaseSegment s in inPhysicalOrder[i].Segments)
            {
                t += disk.SeekSeconds(previousEnd is { } end ? Math.Abs(s.Start - end) : long.MaxValue) + disk.TransferSeconds(s.Length);
                previousEnd = s.End;
            }

            done[i] = t;
        }

        return done;
    }

    /// 덩어리 목록 (물리 순) 을 모두 읽는 모형 시간.
    public static double ModelSeconds(IReadOnlyList<LoadPhaseChunk> inPhysicalOrder, LoadPhaseDisk disk) =>
        inPhysicalOrder.Count == 0 ? 0 : DoneTimes(inPhysicalOrder, disk, 0)[^1];

    /// 틈 앞부분: 덩어리를 가장 이른 첫 읽기 시각 순으로 하나씩 더하며 읽는 시간 합이 budgetS 를 넘기 직전까지 고른 것 (물리 순으로 돌려줌).
    /// 합은 조각마다 먼 시크 한 번을 세는 값이라 기본 모형 (시크가 거리와 무관) 에서는 물리 순 시간과 같습니다.
    public static List<LoadPhaseChunk> GapPrefix(IReadOnlyList<LoadPhaseChunk> chunks, double budgetS, LoadPhaseDisk disk)
    {
        var picked = new List<LoadPhaseChunk>();
        double used = 0;
        foreach (LoadPhaseChunk c in chunks.OrderBy(c => c.TauMinS).ThenBy(c => c.Start))
        {
            used += c.Segments.Sum(piece => disk.ChunkSeconds(piece.Length));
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

/// 구간 읽기의 메모리 예산: 이 구간에 예열한 누계 L 은 min(상한, 가용 − 게임이 더 가져갈 양 − 여유) 를 넘지 못합니다.
/// 대기 목록으로 예열하는 읽기는 가용을 줄이지 않으므로 (가용 = 대기 + 빈 + 0 목록) 남은 범위 목록이 아니라 예열한 누계에 겁니다.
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

    /// 예열한 누계가 넘지 말아야 할 한도 (MiB).
    public static double LimitMib(double availMib, double growthMib, double capMib) =>
        Math.Max(0, Math.Min(capMib, availMib - growthMib - LoadPhaseRules.ReserveMib));

    /// 다음 묶음까지 예열해도 한도 안인가.
    public static bool CanRead(double loadedMib, double nextMib, double limitMib) => loadedMib + nextMib <= limitMib;
}
