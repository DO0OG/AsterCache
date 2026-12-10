namespace AsterCache.Core.Trace;

/// 플레이마다 남는 디스크 읽기 기록 (.reads.bin) 에서, 캐시를 거친 읽기로 같은 페이지가 디스크에서 다시 읽힌 범위를 찾는 쪽입니다.
public static partial class LoadPhaseReader
{
    /// 열어 둔 읽기 기록에서 한 플레이의 되풀이 읽기 블록을 모읍니다.
    /// 행은 대기 점수와 같은 입력 (IsWaitScoredRead: 서비스 읽기와 겹치지 않고 프로세스를 아는, 파일 캐시를 거치는 행) 이고 파일 세대·크기를 아는 파일의 범위 안인 것만 씁니다.
    /// 같은 4 KiB 페이지가 두 번째 이후로 나온 읽기를 되풀이로 세고, 그 읽기의 지연을 페이지 수로 나눠 블록 (64 KiB) 의 대기 점수에 더합니다.
    /// 되풀이 페이지가 RepeatCachedRules.MinRepeatedPagesPerBlock 이상인 블록만 남깁니다. 스파스 파일은 여기서 가리지 않고 합칠 때 (RepeatCachedMerger.Merge 의 usable) 뺍니다.
    internal static RepeatCachedPlay RepeatRecordOf(PerReadDiskReadLog log, PerReadLearningMeta learning, Func<bool>? cancelled)
    {
        int fileCount = log.Files.Count;
        var once = new ulong[fileCount][];
        var again = new ulong[fileCount][];
        var blocks = new Dictionary<(int File, long Block), (int Pages, double Wait)>();
        const long pagesPerBlock = Block / RepeatCachedRules.Page;
        int seen = 0;
        foreach (PerReadDiskReadRow row in log.Records)
        {
            if (++seen % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            if (!IsWaitScoredRead(row, fileCount))
            {
                continue;
            }

            int index = (int)row.FileNumber - 1;
            PerReadFileGeneration traced = learning.Files[index];
            if (traced.Size <= 0 || traced.MTimeTicks < 0 || row.Offset > traced.Size - row.Length)
            {
                continue;
            }

            int words = (int)(((traced.Size + RepeatCachedRules.Page - 1) / RepeatCachedRules.Page + 63) / 64);
            ulong[] first = once[index] ??= new ulong[words];
            ulong[] repeat = again[index] ??= new ulong[words];
            long firstPage = row.Offset / RepeatCachedRules.Page;
            long lastPage = (row.Offset + row.Length - 1) / RepeatCachedRules.Page;
            double share = row.LatencyUs / (double)(lastPage - firstPage + 1);
            for (long page = firstPage; page <= lastPage; page++)
            {
                ulong mask = 1UL << (int)(page & 63);
                int word = (int)(page >> 6);
                if ((first[word] & mask) == 0)
                {
                    first[word] |= mask;
                    continue;
                }

                bool newlyRepeated = (repeat[word] & mask) == 0;
                repeat[word] |= mask;
                (int pages, double wait) = blocks.GetValueOrDefault((index, page / pagesPerBlock));
                blocks[(index, page / pagesPerBlock)] = (pages + (newlyRepeated ? 1 : 0), wait + share);
            }
        }

        var files = new Dictionary<string, RepeatCachedFile>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<RepeatCachedBlock>();
        foreach (((int index, long block), (int pages, double wait)) in blocks.OrderBy(item => item.Key.File).ThenBy(item => item.Key.Block))
        {
            if (pages < RepeatCachedRules.MinRepeatedPagesPerBlock)
            {
                continue;
            }

            PerReadFileGeneration traced = learning.Files[index];
            files[log.Files[index]] = new RepeatCachedFile(traced.FileReference, traced.Size, traced.MTimeTicks, traced.ChangeTimeTicks);
            kept.Add(new RepeatCachedBlock(log.Files[index], block, pages, wait));
        }

        DateTimeOffset observedAt;
        try
        {
            observedAt = log.PlayStartedAtUtc.AddTicks(checked(log.ObservationStartedUs * TimeSpan.TicksPerMicrosecond));
        }
        catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException)
        {
            observedAt = log.PlayStartedAtUtc;
        }

        return new RepeatCachedPlay(log.SessionId, observedAt, files, kept);
    }
}
