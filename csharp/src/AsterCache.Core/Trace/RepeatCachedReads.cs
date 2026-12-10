namespace AsterCache.Core.Trace;

/// 되풀이해 읽힌 범위 학습의 상수.
public static class RepeatCachedRules
{
    /// 합치는 플레이 수: 읽기 기록 가운데 가장 최근 플레이 이만큼을 씁니다.
    public const int PlaysUsed = 4;

    /// 64 KiB 블록 안에서 되풀이로 읽힌 4 KiB 페이지가 이 수 이상이면 그 블록 전체를 후보로 삼습니다.
    public const int MinRepeatedPagesPerBlock = 4;

    /// 게임별 보관 크기 상한 (블록 순위 앞에서부터 채움).
    public const long CapBytes = 1L << 30;

    public const long Page = 4096;
}

/// 파일 하나의 읽을 때의 세대 (읽기 기록의 학습용 메타데이터 값 그대로).
public sealed record RepeatCachedFile(ulong FileReference, long Size, long MTimeTicks, long ChangeTimeTicks);

/// 한 플레이에서 되풀이해 읽힌 64 KiB 블록 하나: 되풀이로 읽힌 페이지 수와, 두 번째 이후 읽기의 지연 합 (마이크로초).
public sealed record RepeatCachedBlock(string Path, long Block, int RepeatedPages, double WaitUs);

/// 플레이 하나에서 학습한 결과: 캐시를 거친 읽기로 디스크에서 같은 페이지를 두 번 이상 읽은 블록들.
public sealed record RepeatCachedPlay(string SessionId, DateTimeOffset ObservedAtUtc, IReadOnlyDictionary<string, RepeatCachedFile> Files, IReadOnlyList<RepeatCachedBlock> Blocks);

/// 순위가 붙은 보관용 블록: 되풀이된 플레이 수, 대기 지연 합, 되풀이로 읽힌 페이지 수의 합.
public sealed record RepeatCachedRanked(string Path, long Block, int Plays, long WaitUs, int RepeatedPages);

/// 합친 학습 결과: 순위 순의 블록과 파일 세대, 합친 플레이 수.
public sealed record RepeatCachedList(IReadOnlyList<RepeatCachedRanked> Blocks, IReadOnlyDictionary<string, RepeatCachedFile> Files, int Plays)
{
    public long Bytes => Blocks.Sum(block => BlockBytes(block.Path, block.Block, Files));

    internal static long BlockBytes(string path, long block, IReadOnlyDictionary<string, RepeatCachedFile> files) =>
        files.TryGetValue(path, out RepeatCachedFile? file) ? Math.Max(0, Math.Min(LoadBoundaries.Block, file.Size - (block * LoadBoundaries.Block))) : 0;
}

/// 여러 플레이의 학습 결과를 합쳐 순위를 매깁니다.
public static class RepeatCachedMerger
{
    /// plays 는 오래된 순이어도 됩니다 (가장 최근 PlaysUsed 개만 씀). 가장 최근 플레이의 파일 세대를 기준으로 삼아, 세대가 다른 (그 사이 바뀐) 플레이의 그 파일 블록은 뺍니다.
    /// usable 은 지금 파일이 기준 세대와 같고 스파스가 아니며 허용되는지 판정합니다 (거짓이면 그 파일의 블록을 모두 뺌).
    /// 순위: 대기 지연 합이 큰 순, 같으면 되풀이된 플레이 수가 많은 순 (12-10 기록 모의에서 플레이 수를 앞에 두면 사이 구간 읽기 대기 절감이 37.7%, 대기 지연 합을 앞에 두면 46.4%). 앞에서부터 capBytes 까지 채웁니다.
    public static RepeatCachedList Merge(IReadOnlyList<RepeatCachedPlay> plays, Func<string, RepeatCachedFile, bool> usable, long capBytes = RepeatCachedRules.CapBytes, int maxPlays = RepeatCachedRules.PlaysUsed)
    {
        RepeatCachedPlay[] recent = [.. plays.OrderByDescending(play => play.ObservedAtUtc).Take(maxPlays)];
        if (recent.Length == 0)
        {
            return new RepeatCachedList([], new Dictionary<string, RepeatCachedFile>(), 0);
        }

        var reference = new Dictionary<string, RepeatCachedFile>(StringComparer.OrdinalIgnoreCase);
        var verdict = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (RepeatCachedPlay play in recent) // 최근 플레이부터: 먼저 본 세대가 기준
        {
            foreach ((string path, RepeatCachedFile file) in play.Files)
            {
                _ = reference.TryAdd(path, file);
            }
        }

        var score = new Dictionary<(string Path, long Block), (int Plays, double Wait, int Pages)>(new BlockKeyComparer());
        foreach (RepeatCachedPlay play in recent)
        {
            foreach (RepeatCachedBlock block in play.Blocks)
            {
                if (!play.Files.TryGetValue(block.Path, out RepeatCachedFile? generation) || !reference.TryGetValue(block.Path, out RepeatCachedFile? current) || generation != current)
                {
                    continue;
                }

                if (!verdict.TryGetValue(block.Path, out bool ok))
                {
                    verdict[block.Path] = ok = usable(block.Path, current);
                }

                if (!ok)
                {
                    continue;
                }

                (int seenPlays, double wait, int pages) = score.GetValueOrDefault((block.Path, block.Block));
                score[(block.Path, block.Block)] = (seenPlays + 1, wait + block.WaitUs, pages + block.RepeatedPages);
            }
        }

        var ranked = new List<RepeatCachedRanked>();
        long bytes = 0;
        foreach (((string path, long block), (int count, double wait, int pages)) in score
            .OrderByDescending(item => item.Value.Wait).ThenByDescending(item => item.Value.Plays)
            .ThenBy(item => item.Key.Path, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Key.Block))
        {
            long length = RepeatCachedList.BlockBytes(path, block, reference);
            if (length <= 0)
            {
                continue;
            }

            if (bytes + length > capBytes)
            {
                break;
            }

            bytes += length;
            ranked.Add(new RepeatCachedRanked(path, block, count, (long)Math.Round(wait), pages));
        }

        HashSet<string> kept = [.. ranked.Select(block => block.Path)];
        return new RepeatCachedList(ranked, reference.Where(item => kept.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase), recent.Length);
    }

    private sealed class BlockKeyComparer : IEqualityComparer<(string Path, long Block)>
    {
        public bool Equals((string Path, long Block) left, (string Path, long Block) right) =>
            left.Block == right.Block && string.Equals(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Path, long Block) value) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Path), value.Block);
    }
}
