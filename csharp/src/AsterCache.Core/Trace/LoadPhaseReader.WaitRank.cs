namespace AsterCache.Core.Trace;

/// 플레이마다 남는 디스크 읽기 기록 (.reads.bin) 에서 플레이 전체의 블록별 디스크 대기 점수를 읽는 쪽입니다.
public static partial class LoadPhaseReader
{
    /// 디스크 읽기 기록에서 플레이 전체의 블록별 대기 점수를 담은 플레이 기록을 만듭니다 (최근 ReadPlays 개, 오래된 순).
    /// 기록을 건너뛰는 조건은 경기 구간 학습과 같습니다 (손상·옛 형식·유실, 같은 세션 중복). 다만 플레이 기록 csv 와 경기 창 조건은 보지 않고 플레이 전체를 씁니다.
    /// 행은 서비스 읽기와 겹치지 않는, 파일 캐시를 거치는 읽기 (IsWaitScoredRead) 이고 파일 세대와 크기를 아는 파일의 범위 안인 것만 씁니다.
    public static List<LoadPhasePlayRecord> ReadWaitLogs(string seriesDirectory, string game, LoadPhasePaths table, List<(string Id, string Reason)> skipped, Func<bool>? cancelled = null,
        IReadOnlyCollection<string>? knownGameNames = null)
    {
        CheckCancelled(cancelled);
        var plays = new List<LoadPhasePlayRecord>();
        foreach (DiskLogFile log in FindDiskLogs(seriesDirectory, game, knownGameNames, cancelled))
        {
            CheckCancelled(cancelled);
            LoadPhasePlayRecord? play = ReadWaitLog(log.FilePath, table, cancelled, out string? reason);
            if (play is null)
            {
                skipped.Add((log.Stem, reason!));
            }
            else if (plays.Any(other => other.SessionId == play.SessionId))
            {
                skipped.Add((log.Stem, "duplicate session id: not counted twice"));
            }
            else
            {
                plays.Add(play);
            }
        }

        return [.. plays.OrderBy(play => play.ObservedAtUtc)];
    }

    private static LoadPhasePlayRecord? ReadWaitLog(string logPath, LoadPhasePaths table, Func<bool>? cancelled, out string? reason)
    {
        if (OpenLearningLog(logPath, cancelled, out reason) is not { } opened)
        {
            return null;
        }

        (PerReadDiskReadLog log, PerReadLearningMeta learning) = opened;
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
        var waitUs = new Dictionary<long, float>();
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
