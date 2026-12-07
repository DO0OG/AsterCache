using AsterCache.Core.Prefetch;

namespace AsterCache.Core.Trace;

/// 대기 시간 순위로 고른 블록을 읽을 범위로 묶고, 범위 수가 상한을 넘을 때 같은 파일 안에서 이웃한 두 범위 사이의 틈이 작은 것부터 메워 하나로 합치는 순수 계산입니다 (입출력 없음).
/// 이 게임의 읽기는 가까운 위치에 몰려 있어 틈의 블록도 읽힐 가능성이 높으므로, 점수가 낮은 범위를 통째로 버리기 전에 틈을 메워 범위 수를 줄입니다.
public static class WaitRankedRangeFit
{
    /// 메울 수 있는 틈의 최대 크기 (바이트): 이보다 큰 틈은 메우지 않습니다. 2026-12-07 Call of Duty 기록으로 64 KiB·256 KiB·1 MiB·4 MiB 를 비교했을 때 범위 수 상한에 닿게 하는 데는 64 KiB 틈 (빠진 블록 하나) 만으로 충분했고 네 값의 결과가 같았습니다. 틈을 메우지 않을 때보다 대기 재현율이 0.3 ~ 1.2%p 높았습니다.
    public const long MaxGapBytes = 64L << 10;

    private sealed record Run(string Path, long Offset, long Length, double ScoreSum);

    // 긴 반복 안에서 등록 게임이 시작됐는지 확인하는 간격
    private const int CancelCheckItems = 4096;

    private static void ThrowIfCancelled(Func<bool>? cancelled)
    {
        if (cancelled?.Invoke() == true)
        {
            throw new OperationCanceledException();
        }
    }

    /// 파일 안에서 이어진 블록을 한 범위로 묶은 뒤, 개수가 maxRanges 를 넘으면 틈이 maxGapBytes 이하인 이웃 쌍을 틈이 작은 순 (같으면 앞에 있는 것) 으로 (개수 - maxRanges) 쌍까지 합칩니다.
    /// 범위의 점수는 포함한 블록의 점수 합을 길이 (틈 포함) 로 나눈 값이라 틈이 클수록 낮아집니다. 등급은 아직 매기지 않으며 (0), Regrade 가 매깁니다.
    /// 결과는 파일별로 모여 있고 (처음 나온 순서) 파일 안에서 오프셋 순입니다.
    public static List<(ReadRange Range, int Grade, double Score)> Merge(IReadOnlyList<(string Path, long Block, long Length, double Score)> selected, int maxRanges, long maxGapBytes, Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ThrowIfCancelled(cancelled);
        int seen = 0;
        var runs = new List<Run>();
        foreach (IGrouping<string, int> file in Enumerable.Range(0, selected.Count).GroupBy(i => selected[i].Path, StringComparer.OrdinalIgnoreCase))
        {
            Run? open = null;
            long lastBlock = -2;
            foreach (int i in file.OrderBy(i => selected[i].Block))
            {
                if (++seen % CancelCheckItems == 0)
                {
                    ThrowIfCancelled(cancelled);
                }

                if (open is not null && selected[i].Block == lastBlock + 1)
                {
                    open = open with { Length = open.Length + selected[i].Length, ScoreSum = open.ScoreSum + selected[i].Score };
                }
                else
                {
                    if (open is not null)
                    {
                        runs.Add(open);
                    }

                    open = new Run(file.Key, selected[i].Block * LoadBoundaries.Block, selected[i].Length, selected[i].Score);
                }

                lastBlock = selected[i].Block;
            }

            if (open is not null)
            {
                runs.Add(open);
            }
        }

        ThrowIfCancelled(cancelled);
        var gaps = new List<(long Gap, int Index)>(); // Index 번째와 그다음 범위 사이의 틈
        for (int i = 0; i + 1 < runs.Count; i++)
        {
            if (i % CancelCheckItems == 0)
            {
                ThrowIfCancelled(cancelled);
            }

            long gap = runs[i + 1].Offset - (runs[i].Offset + runs[i].Length);
            if (runs[i].Path == runs[i + 1].Path && gap >= 0 && gap <= maxGapBytes)
            {
                gaps.Add((gap, i));
            }
        }

        ThrowIfCancelled(cancelled);
        var joined = new bool[runs.Count]; // joined[i] 이면 i 번째와 i + 1 번째를 합침
        if (runs.Count > maxRanges)
        {
            foreach ((long _, int index) in gaps.OrderBy(item => item.Gap).ThenBy(item => item.Index).Take(runs.Count - Math.Max(0, maxRanges)))
            {
                joined[index] = true;
            }
        }

        var result = new List<(ReadRange Range, int Grade, double Score)>(runs.Count);
        ThrowIfCancelled(cancelled);
        for (int i = 0; i < runs.Count; i++)
        {
            if (i % CancelCheckItems == 0)
            {
                ThrowIfCancelled(cancelled);
            }

            Run run = runs[i];
            while (joined[i])
            {
                i++;
                run = run with { Length = runs[i].Offset + runs[i].Length - run.Offset, ScoreSum = run.ScoreSum + runs[i].ScoreSum };
            }

            result.Add((new ReadRange(run.Path, run.Offset, run.Length), 0, run.ScoreSum / run.Length));
        }

        return result;
    }

    /// 점수가 높은 범위부터 길이를 누적해 등급을 매깁니다 (LoadPhaseWaitRank.GradeOf: 누적 512 MiB 까지 7, 2 GiB 까지 4, 그 뒤 1). 점수가 같으면 앞에 있는 범위가 먼저입니다. 입력 순서는 그대로 둡니다.
    /// 합친 범위의 등급을 이웃 범위의 등급에서 정하지 않고 합친 뒤의 점수 순서로 다시 매겨, 높은 등급의 바이트 합이 합치기 전과 같은 기준 (누적 크기) 을 지키게 합니다.
    /// 합친 범위 하나는 전체가 한 등급을 받으므로, 등급 경계 (512 MiB, 2 GiB) 를 가로지르는 긴 범위가 있으면 그 등급의 바이트 합이 경계를 범위 하나만큼 넘을 수 있습니다.
    public static List<(ReadRange Range, int Grade, double Score)> Regrade(IReadOnlyList<(ReadRange Range, int Grade, double Score)> ranges, Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        ThrowIfCancelled(cancelled);
        var result = new (ReadRange Range, int Grade, double Score)[ranges.Count];
        long before = 0;
        int seen = 0;
        foreach (int index in Enumerable.Range(0, ranges.Count).OrderByDescending(i => ranges[i].Score).ThenBy(i => i))
        {
            if (++seen % CancelCheckItems == 0)
            {
                ThrowIfCancelled(cancelled);
            }

            result[index] = ranges[index] with { Grade = LoadPhaseWaitRank.GradeOf(before) };
            before += ranges[index].Range.Length;
        }

        ThrowIfCancelled(cancelled);
        return [.. result];
    }

    /// 고른 블록 가운데 최종 범위 안에 든 것의 수 (Blocks), 그 블록의 바이트 (BlockBytes) 와 점수 합 (Score), 범위의 바이트 합에서 블록의 바이트를 뺀 메운 틈의 바이트 (GapBytes) 를 셉니다.
    /// 범위를 합치거나 빼고 난 뒤의 실제 목록을 기준으로 로그 숫자를 내는 데 씁니다.
    public static (long Blocks, long BlockBytes, double Score, long GapBytes) Covered(IReadOnlyList<(string Path, long Block, long Length, double Score)> selected,
        IReadOnlyList<(ReadRange Range, int Grade, double Score)> ranges, Func<bool>? cancelled = null)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(ranges);
        ThrowIfCancelled(cancelled);
        Dictionary<string, ReadRange[]> byPath = ranges.GroupBy(item => item.Range.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Range).OrderBy(range => range.Offset).ToArray(), StringComparer.OrdinalIgnoreCase);
        long blocks = 0;
        long blockBytes = 0;
        double score = 0;
        int seen = 0;
        foreach ((string path, long block, long length, double blockScore) in selected)
        {
            if (++seen % CancelCheckItems == 0)
            {
                ThrowIfCancelled(cancelled);
            }

            if (!byPath.TryGetValue(path, out ReadRange[]? list))
            {
                continue;
            }

            long offset = block * LoadBoundaries.Block;
            int low = 0;
            int high = list.Length - 1;
            while (low < high)
            {
                int mid = (low + high + 1) / 2; // 오프셋이 블록 시작 이하인 마지막 범위
                if (list[mid].Offset <= offset)
                {
                    low = mid;
                }
                else
                {
                    high = mid - 1;
                }
            }

            if (list.Length > 0 && list[low].Offset <= offset && offset < list[low].Offset + list[low].Length)
            {
                blocks++;
                blockBytes += length;
                score += blockScore;
            }
        }

        return (blocks, blockBytes, score, ranges.Sum(item => item.Range.Length) - blockBytes);
    }
}
