namespace AsterCache.Core.Trace;

/// 읽기 기록 (.reads.bin) 에서 만든 플레이 전체의 블록별 대기 점수 기록 (오래된 순) 과 건너뛴 기록의 사유: LoadPhaseReader.ReadDiskLogs 가 경기 구간 학습과 같은 읽기로 함께 채웁니다.
public sealed class LoadPhaseWaitLogs
{
    public List<LoadPhasePlayRecord> Plays { get; } = [];

    public List<(string Id, string Reason)> Skipped { get; } = [];

    /// 같은 읽기 기록에서 모은 플레이별 되풀이 읽기 블록 (RepeatCachedMerger.Merge 의 입력, 같은 세션은 한 번만).
    public List<RepeatCachedPlay> Repeat { get; } = [];

    internal void AddRepeat(RepeatCachedPlay play)
    {
        if (!Repeat.Any(other => other.SessionId == play.SessionId))
        {
            Repeat.Add(play);
        }
    }

    internal void Add(string id, LoadPhasePlayRecord? play, string? reason)
    {
        if (play is null)
        {
            Skipped.Add((id, reason!));
        }
        else if (Plays.Any(other => other.SessionId == play.SessionId))
        {
            Skipped.Add((id, "duplicate session id: not counted twice"));
        }
        else
        {
            Plays.Add(play);
        }
    }

    internal void OrderByStart()
    {
        LoadPhasePlayRecord[] ordered = [.. Plays.OrderBy(play => play.ObservedAtUtc)];
        Plays.Clear();
        Plays.AddRange(ordered);
    }
}

/// 플레이마다 남는 디스크 읽기 기록 (.reads.bin) 에서 플레이 전체의 블록별 디스크 대기 점수를 읽는 쪽입니다.
public static partial class LoadPhaseReader
{
    /// 열어 둔 읽기 기록에서 플레이 전체의 블록별 대기 점수를 담은 플레이 기록을 만듭니다. 플레이 기록 csv 와 경기 창 조건은 보지 않고 플레이 전체를 씁니다.
    /// 행은 서비스 읽기와 겹치지 않는, 파일 캐시를 거치는 읽기 (IsWaitScoredRead) 이고 파일 세대와 크기를 아는 파일의 범위 안인 것만 씁니다.
    private static LoadPhasePlayRecord? WaitRecord(PerReadDiskReadLog log, PerReadLearningMeta learning, LoadPhasePaths table, Func<bool>? cancelled, out string? reason)
    {
        reason = null;
        DateTimeOffset observedAt;
        try
        {
            observedAt = log.PlayStartedAtUtc.AddTicks(checked(log.ObservationStartedUs * TimeSpan.TicksPerMicrosecond));
        }
        catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException)
        {
            reason = "the observation start timestamp is out of range";
            return null;
        }

        int[] fileIds = [.. log.Files.Select(_ => -1)];
        var waitUs = new Dictionary<long, double>();
        int seen = 0;
        foreach (PerReadDiskReadRow row in log.Records)
        {
            if (++seen % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            if (!IsWaitScoredRead(row, log.Files.Count))
            {
                continue;
            }

            int index = (int)row.FileNumber - 1;
            PerReadFileGeneration traced = learning.Files[index];
            if (traced.Size < 0 || traced.MTimeTicks < 0 || row.Offset > traced.Size - row.Length)
            {
                continue;
            }

            if (fileIds[index] < 0)
            {
                fileIds[index] = table.Id(log.Files[index]);
            }

            LoadPhaseWaitRank.Spread(waitUs, fileIds[index], row.Offset, row.Length, row.LatencyUs);
        }

        return new LoadPhasePlayRecord(0, log.SessionId, observedAt, [], new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        {
            WaitUs = waitUs,
            TraceFiles = GenerationsOf(log, learning),
        };
    }
}
