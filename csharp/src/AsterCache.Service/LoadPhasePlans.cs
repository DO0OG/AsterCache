using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AsterCache.Core.Plan;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 구간별 범위 목록 파일 (원시 추적 기록 옆) 을 게임이 끝난 뒤의 기록 처리 때 다시 만들고, 예열이 읽을 때 목록으로 바꿉니다 (순수 계산은 Core 의 LoadPhaseReader·LoadPhaseSetBuilder).
internal static class LoadPhasePlans
{
    private sealed record Cached(string Mark, LoadPhaseSetFile? File);

    private sealed class CachedRows(string mark)
    {
        public string Mark { get; } = mark;

        public object Gate { get; } = new();

        public Dictionary<string, RowProbe> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RowProbe
    {
        public bool StatRead { get; set; }

        public LoadRefillFileStat? Stat { get; set; }

        public bool ReferenceRead { get; set; }

        public ulong? Reference { get; set; }
    }

    private static readonly ConcurrentDictionary<string, Cached> Loaded = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, CachedRows> RowValidation = new(StringComparer.OrdinalIgnoreCase);

    private static Func<GameSettings, bool> _rowCacheRunning = _ => false;

    public static string PathOf(GameSettings g) => LoadPhaseSetStore.PathFor(AutoTracer.RawTracePath(g));

    /// 읽기 기록에서 대기 시간 순위의 후보가 나오지 않았던 입력 (읽기 기록 파일 목록의 지문) 을 적어 두는 파일: 서비스를 시작할 때마다 같은 기록을 다시 읽지 않게 합니다.
    private static string WaitMarkPath(GameSettings g) => PathOf(g) + ".waitrank";

    /// 후보가 나오지 않았다고 적는 값: 입력의 지문에 선택 규칙의 버전을 붙여, 규칙이 바뀌면 같은 입력도 다시 시도하게 합니다.
    private static string WaitMarkValue(string fingerprint) => $"{fingerprint}|rule{LoadPhaseWaitRank.RuleVersion}";

    /// 후보가 나오지 않은 입력의 지문을 적습니다. 빈 문자열이면 (후보가 있거나 읽기 기록이 없음) 파일을 지웁니다. 쓰지 못해도 범위 목록 저장은 막지 않습니다.
    private static void SetWaitMark(GameSettings g, string fingerprint)
    {
        try
        {
            if (fingerprint.Length == 0)
            {
                File.Delete(WaitMarkPath(g));
            }
            else
            {
                File.WriteAllText(WaitMarkPath(g), WaitMarkValue(fingerprint));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 표시는 시작 때 다시 읽는 비용을 줄이는 용도라 없어도 동작은 같음
        }
    }

    /// 서비스를 시작할 때 범위 목록을 다시 만들어야 하는가: 쓸 수 있는 읽기 기록이 있는데 범위 목록 파일에 대기 시간 순위 (wait_ranked) 가 없고, 같은 기록 목록으로 이미 후보가 없다고 확인하지 않았을 때.
    internal static bool WaitRankNeeded(GameSettings g, LoadPhaseSetFile? file, string seriesDirectory, IReadOnlyCollection<string>? knownGameNames)
    {
        if (file?.WaitRanked is { Count: > 0 } && file.WaitRuleVersion >= LoadPhaseWaitRank.RuleVersion)
        {
            return false; // 지금 규칙으로 고른 순위 목록이 이미 있음 (낮은 버전의 목록은 다시 만듦)
        }

        string fingerprint = LoadPhaseReader.DiskLogFingerprint(seriesDirectory, g.Name, knownGameNames);
        if (fingerprint.Length == 0)
        {
            return false;
        }

        try
        {
            return !File.Exists(WaitMarkPath(g)) || File.ReadAllText(WaitMarkPath(g)) != WaitMarkValue(fingerprint);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static void SetRowCacheRunningProbe(Func<GameSettings, bool> isRunning) => _rowCacheRunning = isRunning;

    /// 파일의 (길이, 수정 시각) 이 같으면 읽은 내용을 다시 쓰고, 없거나 읽을 수 없으면 null.
    public static LoadPhaseSetFile? Load(GameSettings g)
    {
        string path = PathOf(g);
        string mark;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _ = Loaded.TryRemove(g.Name, out _);
                _ = RowValidation.TryRemove(g.Name, out _);
                return null;
            }

            mark = $"{path}|{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _ = RowValidation.TryRemove(g.Name, out _);
            return null;
        }

        if (Loaded.TryGetValue(g.Name, out Cached? hit) && hit.Mark == mark)
        {
            return hit.File;
        }

        LoadPhaseSetFile? file = LoadPhaseSetStore.Read(path);
        Loaded[g.Name] = new Cached(mark, file);
        return file;
    }

    /// 읽기 목록에 쓸 행: 범위 목록 파일을 지금 파일 상태 (크기·수정 시각, 범위 목록이 파일 ID 를 적었으면 ID) 로 걸러 구간 순서대로 이은 것. 게임이 실행 중이면 같은 범위 목록 파일의 파일 상태 조회를 다시 쓰고, 실행 전·후에는 새로 조회합니다. 범위 목록이 없거나 행이 모두 제외됐으면 null (그러면 기존 목록이 그대로).
    public static List<TraceEvent>? Rows(GameSettings g, Func<bool>? abort = null)
        => Rows(g, LoadRefillPlans.StatOf(g), UsnJournal.FileReference, abort);

    internal static List<TraceEvent>? Rows(GameSettings g, Func<string, LoadRefillFileStat?> current,
        Func<string, ulong?> currentFileReference, Func<bool>? abort = null)
    {
        if (Load(g) is not { Keys.Count: > 0 } file)
        {
            return null;
        }

        return ValidatedRows(g, file, null, current, currentFileReference, abort);
    }

    private static List<TraceEvent>? ValidatedRows(GameSettings g, LoadPhaseSetFile file, LoadPhaseKeySet? only,
        Func<string, LoadRefillFileStat?> current, Func<string, ulong?> currentFileReference, Func<bool>? abort)
    {
        if ((only is null && file.Keys.Count == 0) || (only is not null && !file.Keys.Contains(only)))
        {
            return null;
        }

        bool cacheWhileRunning;
        try
        {
            cacheWhileRunning = _rowCacheRunning(g);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            cacheWhileRunning = false;
        }

        CachedRows? rowCache = null;
        if (cacheWhileRunning)
        {
            string mark = Mark(g);
            rowCache = RowValidation.AddOrUpdate(g.Name, _ => new CachedRows(mark), (_, previous) => previous.Mark == mark ? previous : new CachedRows(mark));
        }
        else
        {
            _ = RowValidation.TryRemove(g.Name, out _);
        }

        LoadRefillFileStat? Current(string path)
        {
            if (rowCache is null)
            {
                return current(path);
            }

            lock (rowCache.Gate)
            {
                if (!rowCache.Files.TryGetValue(path, out RowProbe? probe))
                {
                    rowCache.Files[path] = probe = new RowProbe();
                }

                if (!probe.StatRead)
                {
                    probe.Stat = current(path);
                    probe.StatRead = true;
                }

                return probe.Stat;
            }
        }

        ulong? CurrentReference(string path)
        {
            if (rowCache is null)
            {
                return currentFileReference(path);
            }

            lock (rowCache.Gate)
            {
                if (!rowCache.Files.TryGetValue(path, out RowProbe? probe))
                {
                    rowCache.Files[path] = probe = new RowProbe();
                }

                if (!probe.ReferenceRead)
                {
                    probe.Reference = currentFileReference(path);
                    probe.ReferenceRead = true;
                }

                return probe.Reference;
            }
        }
        void CheckAbort()
        {
            if (abort?.Invoke() == true)
            {
                throw new PlanAbortedException();
            }
        }

        List<TraceEvent> rows = file.Rows(path =>
        {
            CheckAbort();
            return Current(path);
        }, only, path =>
        {
            CheckAbort();
            return CurrentReference(path); // 크기·수정 시각이 같은 교체 파일은 ID 로만 가려짐
        });
        return rows.Count == 0 ? null : rows;
    }

    /// 켜짐 설정과 추적 게이트를 통과한 게임의 범위 목록 파일 (꺼져 있거나 추적이 금지된 게임은 파일을 조회하지 않고 null: 예전에 만든 범위 목록이 남아 있어도 쓰지 않음).
    public static LoadPhaseSetFile? SetsOf(GameSettings g, Func<bool> enabled, Func<GameSettings, bool> traceBlocked) =>
        enabled() && !traceBlocked(g) ? Load(g) : null;

    /// 예열 목록과 그 예산 기준·서명이 같은 게이트를 지나 구간별 범위 목록을 보게 연결합니다 (서비스가 시작할 때 한 번).
    public static void Connect(Func<bool> enabled, Func<GameSettings, bool> traceBlocked)
    {
        PrefetchStreamer.PhaseMark = g => enabled() && !traceBlocked(g) ? ActiveMark(g) : null;
        PrefetchStreamer.PhaseRows = g => enabled() && !traceBlocked(g) ? Rows(g) : null;
    }

    /// 읽는 목록의 캐시 서명: 범위 목록 파일의 표시와 실제로 고른 목록 (행 수와 바이트 합). 범위 목록이 목록이 되지 않으면 null.
    public static string? ActiveMark(GameSettings g)
    {
        if (Rows(g) is not { } rows)
        {
            return null;
        }

        string matchFingerprint = MatchFingerprint(Load(g)?.MatchBlocks ?? []);
        return $"{Mark(g)}|{rows.Count}:{rows.Sum(r => r.Length)}|match:{matchFingerprint}";
    }

    internal static string MatchFingerprint(IReadOnlyList<LoadPhaseMatchBlock> blocks)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (LoadPhaseMatchBlock block in blocks)
        {
            string row = string.Create(CultureInfo.InvariantCulture,
                $"{block.Path.ToUpperInvariant()}\0{block.Block}\0{block.Appearances}\0{block.LastSeenUtcTicks}\n");
            hash.AppendData(Encoding.UTF8.GetBytes(row));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// 한 키 (구간) 가 읽을 목록: 지금 파일 상태로 거른 행을 디스크 위치 순으로 (캐시 없이만 읽히는 파일과 스파스 파일은 지금 예열 목록에서와 같이 제외함). 쓸 블록이 없으면 null.
    public static List<ReadOp>? Ops(GameSettings g, LoadPhaseSetFile file, LoadPhaseKeySet key, Func<string, FileLayoutInfo?>? layout, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        List<TraceEvent>? validated = ValidatedRows(g, file, key, LoadRefillPlans.StatOf(g), UsnJournal.FileReference, null);
        stop.ThrowIfCancellationRequested();
        if (validated is not { Count: > 0 } rows)
        {
            return null;
        }

        List<ReadOp> ops = Scheduler.Schedule(rows.Select(r => new ReadRange(r.Path, r.Offset, r.Length)), "physical", null, 0, layout, null, fullFileRatio: 2, cancellationToken: stop).Ops;
        ops = [.. SparseWarmExclusion.Without(g, UnbufferedFiles.Without(g, ops))];
        return ops.Count == 0 ? null : ops;
    }

    /// 범위 목록 파일의 입력 서명: 파일이 없으면 "-".
    public static string Mark(GameSettings g)
    {
        try
        {
            var info = new FileInfo(PathOf(g));
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }

    public static void Forget(GameSettings g)
    {
        _ = Loaded.TryRemove(g.Name, out _);
        ForgetRows(g);
    }

    internal static void ForgetRows(GameSettings g) => _ = RowValidation.TryRemove(g.Name, out _);

    /// 가변 파일을 표시 파일에 더합니다 (새로 표시한 것이 없으면 null, 있으면 로그 한 줄).
    /// (가) 플레이 기록에서 게임이 쓴 경로가 읽은 파일의 전체 경로에 짧은 접미사가 붙은 꼴이면 (임시 파일에 써서 바꿔 넣음) 그 읽은 파일.
    /// (나) 지난 범위 목록을 만든 뒤 파일 ID·ChangeTime 이 달라졌거나 크기·수정 시각이 바뀐 범위 목록 파일.
    /// 업데이트인지는 같은 때에 몇 개가 바뀌었는지로만 봅니다 (VolatileFiles.BulkChangedFiles 개 이상이 BulkChangedWindow 안): 적은 수만 바뀐 작은 패치는 게임이 쓴 것으로 잘못 볼 수 있습니다.
    /// writesOnly 이면 (경기 범위만 다시 만드는 경우) (나) 는 보지 않고 (가) 만 표시합니다: 이전 범위 목록과 파일 세대를 비교해 한 파일의 변경을 가변 파일로 굳히지 않으면서, 플레이에서 관측한 쓰기는 낡은 표시에 가리지 않게 합니다.
    private static string? MarkVolatile(GameSettings g, IReadOnlyList<LoadPhasePlayRecord> plays, IReadOnlyCollection<string> rawPaths, Action checkCancelled, bool writesOnly = false)
    {
        checkCancelled();
        IReadOnlyDictionary<string, string> existing = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(g));
        var changes = new List<VolatileFiles.FileChange>();
        if (!writesOnly && LoadPhaseSetStore.Read(PathOf(g)) is { } previous)
        {
            foreach ((string path, LoadRefillFileStat saved) in previous.Files)
            {
                checkCancelled();
                try
                {
                    var info = new FileInfo(path);
                    checkCancelled();
                    if (info.Exists)
                    {
                        ulong? savedReference = previous.SavedFileReference(path);
                        long? savedChangeTime = previous.SavedChangeTime(path);
                        ulong? currentReference = null;
                        long? currentChangeTime = null;
                        if (savedReference is not null || savedChangeTime is not null)
                        {
                            checkCancelled();
                            using Microsoft.Win32.SafeHandles.SafeFileHandle? metadataHandle = UsnJournal.OpenAttributesOnly(path);
                            checkCancelled();
                            if (metadataHandle is not null)
                            {
                                if (savedReference is not null)
                                {
                                    currentReference = UsnJournal.Identity(metadataHandle)?.FileReference;
                                }

                                if (savedChangeTime is not null)
                                {
                                    currentChangeTime = FileTimes.ChangeTimeTicks(metadataHandle);
                                }
                            }

                            checkCancelled();
                        }

                        bool idChanged = savedReference is { } savedId
                            && currentReference is { } reference && savedId != reference;
                        bool changeTimeChanged = savedChangeTime is { } savedTime
                            && (currentChangeTime is not { } changeTime || savedTime != changeTime);
                        bool modified = info.Length != saved.Size || info.LastWriteTimeUtc.Ticks != saved.MTimeTicks;
                        if (modified || idChanged || changeTimeChanged)
                        {
                            changes.Add(new VolatileFiles.FileChange(path, info.LastWriteTimeUtc.Ticks, modified, idChanged, changeTimeChanged));
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // 읽을 수 없는 파일은 바뀐 것으로 세지 않음
                }
            }

        }

        checkCancelled();
        Dictionary<string, string> marks = VolatileFiles.ClassifyChanges(
            plays.SelectMany(play => (IEnumerable<string>?)play.WrittenPaths ?? []), rawPaths,
            path =>
            {
                checkCancelled();
                bool exists = File.Exists(path);
                checkCancelled();
                return exists;
            }, changes);
        checkCancelled();

        foreach (string path in marks.Keys.Where(path => existing.TryGetValue(path, out string? old) && old != VolatileFiles.LegacyChangedReason).ToArray())
        {
            _ = marks.Remove(path); // 이미 표시한 파일. 낡은 변경 표시만 새로 관측한 사유가 대신함 (낡은 표시가 새 쓰기·교체 관측을 가리지 않게)
        }

        if (marks.Count == 0)
        {
            return null;
        }

        try
        {
            checkCancelled();
            return $"{marks.Count} volatile file(s) marked from the plays ({AutoTracer.MergeVolatile(g, marks, () => { checkCancelled(); return false; })} in total): {string.Join(", ", marks.Take(8).Select(m => $"{Path.GetFileName(m.Key)} ({m.Value})"))}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"volatile file marks not saved ({e.GetType().Name})";
        }
    }

    /// 대기 시간 순위에서 점수를 뺀 읽기를 사유별로, 전체 대기 점수 (점수 대상 읽기 전부) 에서 차지한 비율로 적은 한 줄 (뺀 읽기가 없으면 null).
    internal static string? WaitLeftOutLine(LoadPhaseWaitSummary summary) => summary.LeftOut is { Count: > 0 } leftOut && summary.TotalScoreUs > 0
        ? "wait-ranked ranges: left out of the total wait score: " + string.Join(", ", leftOut.Select(item => string.Create(CultureInfo.InvariantCulture, $"{item.ScoreUs / summary.TotalScoreUs * 100:0.0}% {item.Reason}")))
        : null;

    /// 읽기 기록에서 학습한 플레이별 되풀이 읽기 블록을 합쳐 게임별 파일로 저장합니다 (쓸 수 있는 읽기 기록이 하나도 없으면 기존 파일을 그대로 두고 null, 쓸 블록이 없으면 파일을 지움). 로그 한 줄을 돌려줍니다.
    /// 스파스 파일은 캐시에 있어도 디스크에서 다시 읽히므로 유지 효과가 없어 뺍니다. 지금 파일의 크기·수정 시각이 읽을 때와 다른 파일도 뺍니다.
    internal static string? RebuildRepeatCached(GameSettings g, IReadOnlyList<RepeatCachedPlay> plays, Func<string, bool> isSparse, Func<string, LoadRefillFileStat?> stat, DateTimeOffset now)
    {
        string path = RepeatCachedStore.PathFor(AutoTracer.RawTracePath(g));
        if (plays.Count == 0)
        {
            return null; // 쓸 수 있는 읽기 기록이 없으면 기존 파일을 그대로 둠
        }

        RepeatCachedList list = RepeatCachedMerger.Merge(plays, (file, generation) => !isSparse(file) && stat(file) is { } now1 && now1.Size == generation.Size && now1.MTimeTicks == generation.MTimeTicks);
        if (list.Blocks.Count == 0)
        {
            File.Delete(path);
        }
        else
        {
            RepeatCachedStore.Write(path, list, now);
        }

        return string.Create(CultureInfo.InvariantCulture, $"repeated cached reads built from {list.Plays} plays: {list.Blocks.Count} blocks/{list.Bytes / (double)(1 << 20):0.0} MiB in {list.Files.Count} files");
    }

    /// 플레이 기록으로 범위 목록 파일을 다시 만들어 저장하고 (구간을 가진 키가 없으면 낡은 파일을 지움) 로그 줄들을 돌려줍니다.
    /// sessionId 가 있으면 그 세션 (방금 끝난 플레이) 의 구간마다 처음 읽을 때 메모리에 있던 비율 (prewarm-eval 과 같은 계산, 같은 입력 필터) 한 줄도 냅니다.
    /// keepIfEmpty 가 참이면 (이전 버전의 범위 목록을 읽어 온 직후 다시 만드는 경우) 구간을 하나도 만들지 못해도 기존 파일을 지우지 않습니다.
    /// cancelled 가 참이 되면 (다른 등록 게임이 시작됨) 읽기·계산을 멈추고 진행 중인 범위 목록 저장 없이 OperationCanceledException 으로 물러납니다.
    /// knownGameNames: 설정의 게임 이름 전체 (옛 키의 초 단위 기록이 다른 게임의 것인지 가림). 없으면 새 키 기록만 읽습니다.
    public static List<string> Rebuild(GameSettings g, string seriesDirectory, DateTimeOffset now, string? sessionId = null, Func<bool>? cancelled = null, bool keepIfEmpty = false, IReadOnlyCollection<string>? knownGameNames = null) =>
        Rebuild(g, seriesDirectory, now, out _, sessionId, cancelled, keepIfEmpty, knownGameNames, matchOnly: false);

    internal static List<string> Rebuild(GameSettings g, string seriesDirectory, DateTimeOffset now, out bool saved, string? sessionId = null, Func<bool>? cancelled = null,
        bool keepIfEmpty = false, IReadOnlyCollection<string>? knownGameNames = null, bool matchOnly = false, bool idleLift = false)
    {
        saved = false;
        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }

        CheckCancelled();
        string raw = AutoTracer.RawTracePath(g);
        LoadPhaseSetFile? matchBase = matchOnly ? LoadPhaseSetStore.Read(PathOf(g)) : null;
        matchOnly = matchBase is { Keys.Count: > 0 };
        CheckCancelled();
        var table = new LoadPhasePaths();
        var skipped = new List<(string Id, string Reason)>();
        // idleLift (설정 memory.idle_lift_written_files) 가 꺼져 있으면 유휴 전용 후보를 모으지 않고 파일 ID 도 조회하지 않으며 학습 파일에도 적지 않음: 이 기능이 없을 때와 같은 비용과 크기
        List<LoadPhasePlayRecord> plays = LoadPhaseReader.Read(Path.GetDirectoryName(raw) ?? string.Empty, seriesDirectory, g.Name, LoadPhaseRules.ReadPlays, table, skipped, cancelled, knownGameNames, idleLift);
        CheckCancelled();
        string[] rawPaths = [.. table.Paths];
        var diskLogSkipped = new List<(string Id, string Reason)>();
        string diskLogMark = LoadPhaseReader.DiskLogFingerprint(seriesDirectory, g.Name, knownGameNames);
        var wait = new LoadPhaseWaitLogs(); // 같은 읽기 기록에서 플레이 전체의 디스크 대기 시간으로 계획 파일의 범위 후보를 고르는 입력도 함께 만듦
        List<LoadPhasePlayRecord> diskLogPlays = LoadPhaseReader.ReadDiskLogs(seriesDirectory, g.Name, table, diskLogSkipped, cancelled, knownGameNames, wait); // 경기 범위에만 쓰는 입력: 첫 로딩·가변 표시·읽기 방식에는 들어가지 않음
        List<LoadPhasePlayRecord> waitPlays = wait.Plays;
        var waitSkipped = wait.Skipped;
        CheckCancelled();
        string? volatileLine = MarkVolatile(g, plays, rawPaths, CheckCancelled, writesOnly: matchOnly); // 범위 목록을 만들기 전에 표시해야 표시한 파일이 이번 범위 목록에서 제외됨
        CheckCancelled();
        HashSet<string> unbuffered = UnbufferedFiles.Excluded(g);
        CheckCancelled();
        var sparse = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool IsSparse(string path)
        {
            CheckCancelled();
            if (!sparse.TryGetValue(path, out bool isSparse))
            {
                sparse[path] = isSparse = FileGuards.IsSparse(path);
            }

            CheckCancelled();
            return isSparse;
        }

        Func<string, LoadRefillFileStat?> currentStat = LoadRefillPlans.StatOf(g);
        LoadRefillFileStat? Stat(string path)
        {
            CheckCancelled();
            LoadRefillFileStat? current = currentStat(path);
            CheckCancelled();
            return current;
        }

        // 플레이 전체 기록의 대기 시간 순위만 낡은 변경 표시를 가변 파일로 보지 않고, 파일 세대 대조로 바뀐 파일을 거릅니다.
        Func<string, LoadRefillFileStat?> currentWaitStat = LoadRefillPlans.StatOf(g, waitRanked: true);
        LoadRefillFileStat? WaitStat(string path)
        {
            CheckCancelled();
            LoadRefillFileStat? current = currentWaitStat(path);
            CheckCancelled();
            return current;
        }

        var generations = new Dictionary<string, (ulong? FileReference, long? ChangeTime)>(StringComparer.OrdinalIgnoreCase);
        (ulong? FileReference, long? ChangeTime) Generation(string path)
        {
            CheckCancelled();
            if (generations.TryGetValue(path, out (ulong? FileReference, long? ChangeTime) generation))
            {
                return generation;
            }

            (ulong? reference, long? changeTime) = FileTimes.GenerationOf(path, CheckCancelled) ?? (null, null);
            CheckCancelled();
            generations[path] = generation = (reference, changeTime);
            return generation;
        }

        ulong? FileReference(string path) => Generation(path).FileReference;

        long? ChangeTime(string path) => Generation(path).ChangeTime;

        // 읽기 목록의 블록 (Blocks) 은 지금 규칙 (Default, 스파스 파일 뺌) 그대로이고, 계획 파일 전용 블록 (ResidentBlocks) 은 빈도 순 규칙 (FillByFrequency, 한 번만 나온 블록·스파스 파일 포함) 으로 따로 고릅니다.
        CheckCancelled();
        double ramMib = SystemMemory.TotalBytes() / 1048576d;
        CheckCancelled();
        IReadOnlyDictionary<string, string> marksNow = idleLift ? AutoTracer.ReadVolatile(AutoTracer.VolatilePath(g)) : new Dictionary<string, string>(); // 이번에 새로 표시한 가변 파일까지 반영
        LoadPhaseSetFile file = LoadPhaseSetBuilder.Build(plays, table, Stat, p => unbuffered.Contains(p) || IsSparse(p), LoadPhaseRules.CapBlocks(ramMib), LoadPhaseSetRule.Default, now,
            LoadPhaseSetRule.FillByFrequency, LoadPhaseRules.TotalCapBlocks(ramMib), unbuffered.Contains, FileReference, diskLogPlays, matchBase, ChangeTime, cancelled,
            idleLift ? path => !unbuffered.Contains(path) && VolatileFiles.IdleLiftExclusion(path, marksNow) is null : null, waitPlays, LoadPhaseRules.TotalCapBlocks(ramMib) * LoadPhaseWaitRank.StoreFactor, WaitStat, LoadRefillPlans.WaitNoteOf(g));
        if (matchOnly && matchBase is { } firstLoad)
        {
            file = firstLoad.WithMatchRangesFrom(file, cancelled);
        }

        CheckCancelled();

        var lines = new List<string>();
        string path = PathOf(g);
        bool hasSet = file.HasPlanCandidates || file.MatchBlocks is { Count: > 0 };
        bool keepExisting = !hasSet && keepIfEmpty;
        if (!hasSet && keepIfEmpty)
        {
            lines.Add($"load phase sets: none built from {plays.Count} plays ({skipped.Count} left out), the existing file is kept");
        }
        else if (!hasSet)
        {
            lines.Add($"load phase sets: none built from {plays.Count} plays ({skipped.Count} left out; a key needs {LoadPhaseSetBuilder.MinPhases} phases covered by the logical trace)");
        }
        else
        {
            string summary = file.Keys.Count == 0 ? "no load phase ranges" : string.Join(", ", file.Keys.Select(k =>
                string.Create(CultureInfo.InvariantCulture, $"{k.Key} {k.Blocks.Count} blocks/{k.Blocks.Count * 64 / 1024} MiB from {k.Phases} phases, {k.Gaps.Count} gap observations{(k.ResidentBlocks is { } resident ? $", {resident.Count} resident blocks/{resident.Count * 64 / 1024} MiB" : string.Empty)}")));
            lines.Add($"load phase sets built from {plays.Count} plays ({skipped.Count} left out): {summary}");
        }

        CheckCancelled();
        int coveredMatchPlays = LoadPhaseSet.MatchSessions([.. plays, .. diskLogPlays]).Count;
        CheckCancelled();
        IReadOnlyList<LoadPhaseMatchBlock> matchBlocks = file.MatchBlocks ?? [];
        long matchBytes = 0;
        foreach (LoadPhaseMatchBlock block in matchBlocks)
        {
            matchBytes += Math.Min(LoadBoundaries.Block, file.Files[block.Path].Size - (block.Block * LoadBoundaries.Block));
        }
        string matchNote = matchBlocks.Count > 0 ? string.Empty
            : coveredMatchPlays < 2 ? $" (empty: needs two distinct covered plays; found {coveredMatchPlays})"
            : " (empty: no repeated eligible cacheable blocks)";
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"match ranges: {matchBytes / (double)(1 << 20):0.0} MiB/{matchBlocks.Count} blocks from {file.MatchPlays} plays{matchNote}"));

        if (diskLogPlays.Count > 0 || diskLogSkipped.Count > 0)
        {
            lines.Add($"disk read logs for match ranges: {diskLogPlays.Count} used, {diskLogSkipped.Count} left out{string.Concat(diskLogSkipped.Take(3).Select(left => $" [{left.Id}: {left.Reason}]"))}");
        }

        if (waitPlays.Count > 0 || waitSkipped.Count > 0)
        {
            LoadPhaseWaitSummary summary = file.WaitSummary ?? default;
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"wait-ranked ranges: {waitPlays.Count} disk read logs used, {waitSkipped.Count} left out{string.Concat(waitSkipped.Take(3).Select(left => $" [{left.Id}: {left.Reason}]"))}, {summary.CandidateBlocks} candidate blocks, "
                + $"{summary.SelectedBlocks} blocks/{summary.SelectedBlocks * LoadBoundaries.Block / (double)(1 << 20):0.0} MiB stored for the plan (checked again when the plan is built), {(summary.TotalScoreUs > 0 ? summary.SelectedScoreUs / summary.TotalScoreUs * 100 : 0):0.0}% of the total wait score"));
            if (WaitLeftOutLine(summary) is { } leftOutLine)
            {
                lines.Add(leftOutLine);
            }
        }

        if (volatileLine is not null)
        {
            lines.Add(volatileLine);
        }

        if (RebuildRepeatCached(g, wait.Repeat, IsSparse, Stat, now) is { } repeatLine)
        {
            lines.Add(repeatLine);
        }

        if (sessionId is null)
        {
            saved = SaveOutput();
            return lines;
        }

        var verdict = new Dictionary<string, LoadRefillFileStat?>(StringComparer.OrdinalIgnoreCase);
        bool Unusable(long key)
        {
            CheckCancelled();
            string name = table.Paths[(int)(key >> 32)];
            if (!verdict.TryGetValue(name, out LoadRefillFileStat? v))
            {
                verdict[name] = v = IsSparse(name) ? null : Stat(name);
            }

            CheckCancelled();
            return v is not { } s || (key & 0xFFFFFFFFL) * LoadBoundaries.Block >= s.Size;
        }

        foreach (LoadPhaseRecord phase in plays.Where(p => p.SessionId == sessionId).SelectMany(p => p.Phases))
        {
            CheckCancelled();
            _ = phase.Without(Unusable);
            double? timely = LoadPhaseEval.TimelyShare(phase.Need, phase.DiskWaited);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"load phase result {phase.Id}: need {phase.Need.Count * 64 / 1024} MiB, first reads in memory {(timely is { } t ? (t * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%" : "n/a (" + (phase.DiskNote ?? "no disk summary") + ")")}, window {phase.WindowS:0} s, gap {(phase.GapS is { } gap ? gap.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "n/a")}"));
        }

        saved = SaveOutput();
        return lines;

        bool SaveOutput()
        {
            CheckCancelled();
            if (keepExisting)
            {
                return false;
            }

            if (!hasSet)
            {
                File.Delete(path);
                Forget(g);
                SetWaitMark(g, diskLogMark);
                return true;
            }

            LoadPhaseSetStore.Write(path, file, cancelled);
            Forget(g);
            SetWaitMark(g, file.WaitRanked is null ? diskLogMark : string.Empty);
            return true;
        }
    }
}
