using System.Text.RegularExpressions;

namespace AsterCache.Core.Trace;

/// 플레이마다 남는 디스크 읽기 기록 (.reads.bin) 에서 경기 중 로딩 구간 학습 전용 기록을 읽는 쪽입니다.
public static partial class LoadPhaseReader
{
    /// 페이징 읽기 표시 (IRP_PAGING_IO): 캐시 관리자와 매핑이 내려보낸 읽기에만 있고, 캐시 없는 직접 읽기에는 없습니다.
    private const uint IrpPagingIo = 0x02;

    /// 캐시 없음 표시 (IRP_NOCACHE): 캐시 없는 직접 읽기와 캐시 관리자의 페이징 읽기에 켜지고, 캐시를 거치는 일반 읽기에는 꺼져 있습니다.
    private const uint IrpNoCache = 0x01;

    private sealed record DiskLogFile(string Stem, string FilePath);

    /// 디스크 읽기 기록에서 경기 중 로딩 구간 학습 전용 플레이 기록을 만듭니다 (최근 ReadPlays 개). 플레이 단위로 쓰는 것은 학습용 메타데이터 (버전 2) 가 있고, 유실·누락·잘림이 없으며,
    /// 같은 이름의 플레이 기록 (csv) 의 경기 창 전체를 포함하는 기록뿐이고, 그 밖의 파일은 이유를 skipped 에 적고 뺍니다. 행 단위로는 파일에 붙은 행 가운데 경기 창 안, 게임 프로세스 귀속,
    /// 서비스 자신의 읽기와 겹치지 않음, 캐시를 거치는 (페이징) 읽기, 파일 세대를 아는 파일의 범위 안인 행만 씁니다.
    /// 이 기록은 경기 블록에만 쓰고 구간 (첫 로딩)·읽기 방식에는 넣지 않습니다 (Phases 가 비어 있음). 같은 플레이에 원시 추적 기록이 있으면 선택 단계에서 제외됩니다 (LoadPhaseSet.MatchSessions).
    public static List<LoadPhasePlayRecord> ReadDiskLogs(string seriesDirectory, string game, LoadPhasePaths table, List<(string Id, string Reason)> skipped, Func<bool>? cancelled = null, IReadOnlyCollection<string>? knownGameNames = null)
    {
        CheckCancelled(cancelled);
        var plays = new List<LoadPhasePlayRecord>();
        DiskLogFile[] logs = FindDiskLogs(seriesDirectory, game, knownGameNames, cancelled);
        if (logs.Length == 0)
        {
            return plays;
        }

        List<Series> series = ReadSeries(seriesDirectory, game, knownGameNames, cancelled);
        foreach (DiskLogFile log in logs)
        {
            CheckCancelled(cancelled);

            Series? matched = series.FirstOrDefault(s => string.Equals(Path.GetFileNameWithoutExtension(s.Path), log.Stem, StringComparison.Ordinal));
            LoadPhasePlayRecord? play = ReadDiskLog(log.FilePath, matched, table, cancelled, out string? reason);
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

    /// 같은 게임의 읽기 기록 파일을 시작 시각이 새로운 순서로 최근 ReadPlays 개까지 찾습니다 (디렉터리가 없거나 파일이 없으면 빈 배열).
    private static DiskLogFile[] FindDiskLogs(string seriesDirectory, string game, IReadOnlyCollection<string>? knownGameNames, Func<bool>? cancelled)
    {
        if (!Directory.Exists(seriesDirectory))
        {
            return [];
        }

        // 새 키 파일과 옛 키 파일을 함께 찾고, 같은 시작 시각이 두 키로 다 있으면 먼저 오는 새 키 파일만 씀
        var byStamp = new Dictionary<string, DiskLogFile>(StringComparer.Ordinal);
        foreach (string key in PlaySeriesKeys.KeysFor(game, knownGameNames))
        {
            CheckCancelled(cancelled);
            var pattern = new Regex($@"^({Regex.Escape(key)}_(\d{{8}}-\d{{6}}))\.reads\.bin$", RegexOptions.CultureInvariant);
            foreach (string path in Directory.EnumerateFiles(seriesDirectory, key + "_*.reads.bin"))
            {
                CheckCancelled(cancelled);
                Match m = pattern.Match(Path.GetFileName(path));
                if (m.Success)
                {
                    _ = byStamp.TryAdd(m.Groups[2].Value, new DiskLogFile(m.Groups[1].Value, path));
                }
            }
        }

        return [.. byStamp.Values
            .OrderByDescending(item => item.Stem, StringComparer.Ordinal)
            .Take(LoadPhaseRules.ReadPlays)];
    }

    /// 읽기 기록을 열어 학습에 쓸 수 있는지 봅니다: 손상, 학습용 메타데이터 없음 (옛 형식), 이벤트·읽기·행 유실이 있으면 null 과 사유를 돌려줍니다.
    private static (PerReadDiskReadLog Log, PerReadLearningMeta Learning)? OpenLearningLog(string logPath, Func<bool>? cancelled, out string? reason)
    {
        reason = null;
        PerReadDiskReadLog log;
        CheckCancelled(cancelled);
        try
        {
            log = PerReadDiskReadLogStore.Read(logPath, PerReadDiskReadLogStore.LearningMaxRecords); // 플레이 전체를 담은 큰 기록은 메모리에 읽어 들이지 않고 학습에서 뺌
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException)
        {
            reason = $"damaged disk read log ({e.GetType().Name}): left out";
            return null;
        }
        CheckCancelled(cancelled);

        if (log.Learning is not { } learning || learning.Files.Count != log.Files.Count)
        {
            reason = "the disk read log has no learning metadata (old format): diagnostics only";
            return null;
        }

        if (log.MissingReads > 0 || log.TruncatedRecords > 0 || learning.EventsLost > 0)
        {
            reason = $"the disk read log lost data ({learning.EventsLost} events, {log.MissingReads} reads, {log.TruncatedRecords} rows)";
            return null;
        }

        return (log, learning);
    }

    /// 읽을 때의 파일 세대 (ID·크기·수정 시각·ChangeTime) 를 경로별로 모읍니다. 세대를 모르는 파일은 지금 파일과 대조할 수 없어 뺍니다.
    private static Dictionary<string, IoSummaryFile> GenerationsOf(PerReadDiskReadLog log, PerReadLearningMeta learning)
    {
        var traceFiles = new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < log.Files.Count; i++)
        {
            PerReadFileGeneration generation = learning.Files[i];
            if (generation.Size >= 0 && generation.MTimeTicks >= 0)
            {
                _ = traceFiles.TryAdd(log.Files[i], new IoSummaryFile(log.Files[i], false, generation.FileReference, generation.Size, generation.MTimeTicks,
                    generation.ChangeTimeTicks));
            }
        }

        return traceFiles;
    }

    /// 파일에 연결되고 서비스 자신의 읽기와 겹치지 않으며 범위가 올바른 행인가 (프로세스·읽기 방식은 보지 않음).
    private static bool IsFileRead(in PerReadDiskReadRow row, int fileCount) =>
        row.FileNumber != 0 && row.FileNumber <= fileCount
        && (row.Flags & PerReadDiskReadLogStore.ServiceReadFlag) == 0
        && row.Length != 0 && row.Offset >= 0 && row.Offset <= long.MaxValue - row.Length;

    /// 경기 구간 학습에 쓰는 읽기 행인가: 파일에 연결된 게임 프로세스 트리의 캐시를 거치는 (페이징) 읽기.
    private static bool IsGameCachedRead(in PerReadDiskReadRow row, int fileCount) =>
        IsFileRead(row, fileCount)
        && PerReadDiskReadLogStore.ProcessOf(row.Flags) == ReadProcessAttribution.GameTree
        && (PerReadDiskReadLogStore.IrpFlagsOf(row.Flags) & IrpPagingIo) != 0;

    /// 대기 시간 점수에 쓰는 읽기 행인가: 파일에 연결되고 프로세스를 아는 행 가운데 파일 캐시를 거치는 읽기.
    /// 게임이 캐시에 없는 데이터를 읽으면 그 디스크 읽기는 캐시 관리자의 페이징 읽기로 내려가고, 기록에서는 게임이 아닌 프로세스의 행인 경우가 많으므로 (2026-12-07 Call of Duty 기록에서 캐시를 거친 지연 합의 대부분)
    /// 프로세스로는 가르지 않습니다. 파일 표에는 허용 루트 안의 파일만 있어 게임 폴더 밖 읽기는 들어오지 않습니다.
    private static bool IsWaitScoredRead(in PerReadDiskReadRow row, int fileCount)
    {
        if (!IsFileRead(row, fileCount) || PerReadDiskReadLogStore.ProcessOf(row.Flags) == ReadProcessAttribution.Unknown)
        {
            return false;
        }

        uint irp = PerReadDiskReadLogStore.IrpFlagsOf(row.Flags);
        return (irp & IrpNoCache) == 0 || (irp & IrpPagingIo) != 0; // 캐시 없는 직접 읽기 (캐시 없음만 켜짐) 는 파일 캐시로 줄일 수 없음
    }

    private static LoadPhasePlayRecord? ReadDiskLog(string logPath, Series? series, LoadPhasePaths table, Func<bool>? cancelled, out string? reason)
    {
        if (OpenLearningLog(logPath, cancelled, out reason) is not { } opened)
        {
            return null;
        }

        (PerReadDiskReadLog log, PerReadLearningMeta learning) = opened;

        if (series is null)
        {
            reason = "no matching play_series CSV";
            return null;
        }

        if (FirstLongLoadingEnd(series.T, series.Loading) is not { } loadEndS)
        {
            reason = "no completed loading segment lasting at least 60 seconds";
            return null;
        }

        long windowStartUs;
        long windowEndUs;
        DateTimeOffset observedAt;
        try
        {
            windowStartUs = checked((long)Math.Round(loadEndS * 1e6));
            windowEndUs = checked(windowStartUs + MatchWindowUs);
            observedAt = log.PlayStartedAtUtc.AddTicks(checked(log.ObservationStartedUs * TimeSpan.TicksPerMicrosecond));
        }
        catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException)
        {
            reason = "the match window timestamp is out of range";
            return null;
        }

        if (log.ObservationStartedUs > windowStartUs || log.ObservationEndedUs < windowEndUs)
        {
            reason = "the disk read log does not cover the 300-second match window";
            return null;
        }

        // 파일 세대 (크기·수정 시각) 를 모르는 파일은 지금 파일과 대조할 수 없어 그 파일의 행을 쓰지 않습니다.
        Dictionary<string, IoSummaryFile> traceFiles = GenerationsOf(log, learning);

        var need = new Dictionary<long, float>();
        int[] fileIds = [.. log.Files.Select(_ => -1)];
        int seen = 0;
        foreach (PerReadDiskReadRow row in log.Records)
        {
            if (++seen % CancelCheckRows == 0)
            {
                CheckCancelled(cancelled);
            }

            if (!IsGameCachedRead(row, log.Files.Count) || row.CompletionUs < windowStartUs || row.CompletionUs >= windowEndUs)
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

            long end = row.Offset + row.Length;
            float seconds = (float)((row.CompletionUs - windowStartUs) / 1e6);
            for (long block = row.Offset / Block; block <= (end - 1) / Block; block++)
            {
                if (((block - (row.Offset / Block)) & 4095) == 0)
                {
                    CheckCancelled(cancelled);
                }

                long blockKey = LoadPhaseSet.KeyOf(fileIds[index], block);
                if (!need.TryGetValue(blockKey, out float previous) || previous > seconds)
                {
                    need[blockKey] = seconds;
                }
            }
        }

        return new LoadPhasePlayRecord(0, log.SessionId, observedAt, [], new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        {
            MatchNeed = need,
            MatchWindowCovered = true,
            MatchSkipReason = need.Count == 0 ? "no cacheable reads in the covered match window" : null,
            MatchPlayId = Path.GetFullPath(series.Path), // 원시 추적 기록과 같은 플레이 식별자 (플레이 기록 csv 경로)
            TraceFiles = traceFiles,
            FromDiskLog = true,
        };
    }
}
