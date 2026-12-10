using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using AsterCache.Core;
using AsterCache.Core.Apply;
using AsterCache.Core.Discovery;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Plan;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Windows;
using Microsoft.Win32.SafeHandles;

namespace AsterCache.Service;

/// C# 서비스가 상주 서비스에 넘길 계획 파일을 만듭니다.
public sealed class ResidentPlanExporter(string dataDir, string configPath, Func<AsterSettings> settings, ILog log,
    Func<(IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)>? processes = null, Func<GameSettings, AutoTraceVerdict>? verdictOf = null)
{
    public static readonly TimeSpan StampEvery = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private readonly string _path = Path.Combine(dataDir, "resident_plan.json");
    private readonly string _samplesPath = Path.Combine(dataDir, "play_samples.json");
    private readonly Func<AsterSettings> _settings = settings;
    private readonly ILog _log = log;
    private readonly Func<(IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)> _processes = processes ?? TakeProcesses;
    private readonly ResidentFileQueries _queries = new();
    private readonly Func<GameSettings, AutoTraceVerdict>? _verdictOf = verdictOf; // 서비스는 자기 판정 캐시를 새로 맞추는 탐지를 넘김
    private JObject? _document;

    /// 형식 문서 2절: 상주 서비스는 이보다 큰 파일을 읽지 않습니다.
    public const long MaxPlanBytes = 64L << 20;

    private volatile bool _pending; // 전체 새로 만들기를 요청받았지만 아직 게시하지 못함 (게임 실행 중·설정 불일치·공유 위반 등)

    /// 게시하지 못한 전체 새로 만들기가 남아 있는지.
    public bool Pending => _pending;

    /// 서비스 시작·학습 완료·설정 다시 읽기 때 부릅니다. 게시에 성공할 때까지 요청을 기억하고, 못 하는 동안은 기존 내용을 찍기만 합니다.
    public void Rebuild()
    {
        lock (_gate)
        {
            _pending = true;
            AttemptLocked();
        }
    }

    /// 보류된 새로 만들기가 있으면 다시 시도합니다 (등록 게임이 모두 끝난 첫 주기).
    public void RetryPending()
    {
        if (_pending)
        {
            Rebuild();
        }
    }

    /// 10분 표본은 파일 메타데이터·배치·게임 파일 내용을 조회하지 않습니다. 보류된 새로 만들기가 있으면 이 차례에 다시 시도합니다.
    public void Stamp()
    {
        lock (_gate)
        {
            if (_pending)
            {
                AttemptLocked();
                return;
            }

            StampSafeLocked();
        }
    }

    // 못 게시해도 찍기는 이어 갑니다: 설정이 바뀐 뒤라면 상주 서비스가 config_stamp 불일치로 막습니다.
    private void AttemptLocked()
    {
        if (!TryPublishLocked())
        {
            StampSafeLocked();
        }
    }

    private void StampSafeLocked()
    {
        try
        {
            _document ??= ReadCurrent();
            StampLocked();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Warn($"resident plan stamp failed: {e.GetType().Name}");
        }
    }

    // 설정은 디스크에서 다시 읽고, 읽기 전후의 설정 파일 표지가 같고 그 사이 등록 게임이 뜨지 않았을 때만 게시합니다.
    private bool TryPublishLocked()
    {
        try
        {
            _document ??= ReadCurrent();
            ResidentPlanConfigStamp before = ConfigMark(configPath);
            AsterSettings current = _settings();
            if (AnyGameRunning(current.Games))
            {
                return false;
            }

            if (!current.Memory.HoldFloorInRange)
            {
                _log.Warn($"config memory.hold_floor_mib {current.Memory.HoldFloorMib} is outside {MemorySettings.MinHoldFloorMib}..{MemorySettings.MaxHoldFloorMib}, using {MemorySettings.DefaultHoldFloorMib}");
            }

            long generation = ReadGeneration(_document) + 1;
            JObject next = BuildDocument(current, configPath, _samplesPath, generation, DateTimeOffset.UtcNow, _queries, before, () => AnyGameRunning(current.Games), _verdictOf, _log.Info);
            if (ConfigMark(configPath) != before)
            {
                _log.Info("resident plan not published: config changed while building");
                return false;
            }

            if (AnyGameRunning(current.Games))
            {
                return false;
            }

            if (!WriteAtomic(_path, next))
            {
                _log.Warn("resident plan not updated: sharing violation");
                return false;
            }

            _document = next;
            _pending = false;
            return true;
        }
        catch (PlanAbortedException)
        {
            _log.Info("resident plan build dropped: a registered game started");
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or SettingsException)
        {
            _log.Warn($"resident plan not updated: {e.GetType().Name}");
            return false;
        }
    }

    /// 설정 파일의 길이와 수정 시각 (파일이 없으면 0, 0).
    public static ResidentPlanConfigStamp ConfigMark(string configPath)
    {
        var fileInfo = new FileInfo(configPath);
        return fileInfo.Exists ? new ResidentPlanConfigStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc.ToFileTimeUtc()) : new ResidentPlanConfigStamp(0, 0);
    }

    /// CLI는 호출자가 지정한 출력 파일에만 씁니다.
    public static JObject BuildDocument(AsterSettings settings, string configPath, string samplesPath, long generation, DateTimeOffset now, ResidentFileQueries? queries = null,
        ResidentPlanConfigStamp? configStamp = null, Func<bool>? gameStarted = null, Func<GameSettings, AutoTraceVerdict>? verdictOf = null, Action<string>? info = null)
    {
        ResidentFileQueries source = queries ?? new ResidentFileQueries();
        Func<bool> abort = gameStarted ?? (() => AnyGameRunning(settings.Games, TakeProcesses()));
        source.Abort = abort; // CLI도 서비스와 같은 실행 판정을 씁니다.
        try
        {
            return BuildDocumentCore(settings, samplesPath, generation, now, source, configStamp ?? ConfigMark(configPath), abort, verdictOf ?? (g => AutoEnv.DetectAutoTraceVerdict(g)), info);
        }
        finally
        {
            source.Abort = null;
        }
    }

    private static JObject BuildDocumentCore(AsterSettings settings, string samplesPath, long generation, DateTimeOffset now,
        ResidentFileQueries source, ResidentPlanConfigStamp stamp, Func<bool> gameStarted, Func<GameSettings, AutoTraceVerdict> verdictOf, Action<string>? info)
    {
        ResidentFileQueries.Batch queries = source.BeginBatch();
        var games = new List<ResidentPlanGameInput>(settings.Games.Count);
        var cachedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameSettings game in settings.Games)
        {
            if (gameStarted())
            {
                throw new PlanAbortedException();
            }

            string? detected = verdictOf(game).Blocked; // 허용하지 않는 종류 (없으면 null): 등록값과 폴더·Riot 탐지값을 모두 반영
            bool traceAllowed = Capabilities.Decide(CapabilityFeature.AutoTrace, game.AntiCheat).Outcome == CapabilityOutcome.Allow
                && Capabilities.Decide(CapabilityFeature.AutoTrace, detected).Outcome == CapabilityOutcome.Allow;
            // 범위 목록을 쓸 수 없는 게임(게임별 예열이 꺼짐, 게임이 실행 중이 아닐 때의 읽기가 막힘)은 범위 목록이 필요 없으므로 파일 목록·메타데이터를 조회하지 않습니다.
            string? noSetReason = !GamePolicy.AllowsPrewarm(game) ? "game settings disable prewarm"
                : new[] { Capabilities.Decide(CapabilityFeature.BaselineRead, game.AntiCheat), Capabilities.Decide(CapabilityFeature.BaselineRead, detected) }
                    .FirstOrDefault(decision => decision.Outcome != CapabilityOutcome.Allow)?.Reason;
            // 첫 로딩 키도 플레이 전체 기록으로 고른 블록도 없는 범위 목록 (경기 블록만 있는 것) 은 쓰지 않고 기존 예열 범위 (prior_ranges) 를 그대로 둡니다.
            LoadPhaseSetFile? setFile = noSetReason is null && traceAllowed && LoadPhasePlans.Load(game) is { HasPlanCandidates: true } phaseSet ? phaseSet : null;
            (List<TraceEvent>? priorRows, long? priorBuiltAt, string? priorProblem) = noSetReason is not null ? (null, null, noSetReason)
                : setFile is null || setFile.Keys.Count == 0 ? LoadPriorRanges(game, queries, gameStarted) // 첫 로딩 키가 없는 범위 목록은 대기 시간 순위의 후보가 모두 검사에서 빠질 때 기존 예열 범위로 내려갈 수 있어야 함
                : (null, null, null);
            var exclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var waitExclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase); // 대기 시간 순위 후보에 쓰는 제외 사유: 낡은 변경 표시만 있는 파일을 예열 전용으로 둠
            var liftOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var staleMarked = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 낡은 변경 표시만 있어 대기 시간 순위 후보로 남긴 경로
            string[] rangePaths = setFile is null ? [] : [.. setFile.Candidates().Select(candidate => candidate.Path)
                .Concat(setFile.Candidates(preferWaitRanked: false).Select(candidate => candidate.Path)) // 대기 시간 순위의 후보가 모두 빠지면 이전 방식의 후보를 쓰므로 그 파일도 함께 판정
                .Concat(setFile.MatchBlocks?.Select(block => block.Path) ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase)];
            if (rangePaths.Length > 0)
            {
                HoldFileRules? rules = PrewarmEnv.HoldRules(game, false, static (_, _, _) => null);
                IReadOnlyDictionary<string, string> marked = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(game));
                foreach (string path in rangePaths)
                {
                    cachedPaths.Add(path);
                    if (gameStarted())
                    {
                        throw new PlanAbortedException();
                    }

                    try
                    {
                        // 가변 파일은 어느 경우에도 뺍니다. 매핑 유지 판정을 만들 수 없는 (원시 추적이 없는) 게임의 파일과 매핑을 유지하면 손해인 (캐시 없는 읽기가 느려지는) 파일은 빼지 않고 예열 전용으로 둡니다.
                        // 대기 시간 순위 후보만 예외입니다: 낡은 변경 표시 (VolatileFiles.LegacyChangedReason) 만으로는 후보를 제외하지 않고 예열 전용으로 둡니다.
                        string? reason = rules?.Reason(path);
                        string? waitReason = reason;
                        if (VolatileFiles.Reason(path, marked) is { } volatileWhy)
                        {
                            reason = volatileWhy;
                            waitReason = VolatileFiles.WaitRankedReason(path, marked);
                            if (waitReason is null)
                            {
                                liftOnly.Add(path); // 낡은 변경 표시만 있음: 매핑은 유지하지 않고 예열만 함. 파일 세대는 범위 목록을 만들 때와 계획을 만들 때 (ResidentPlanBuilder 가 ID·ChangeTime 을 새로 조회해) 대조함
                                staleMarked.Add(path);
                            }
                        }
                        else if (rules is null || reason == Prewarmer.HoldNoCacheRead)
                        {
                            liftOnly.Add(path);
                            reason = null;
                            waitReason = null;
                        }

                        exclusions[path] = reason;
                        waitExclusions[path] = waitReason;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        exclusions[path] = waitExclusions[path] = "hold rules unavailable";
                    }
                }
            }

            if (priorRows is not null)
            {
                // 옛 예열 범위로 만든 범위 목록은 게임이 시작된 뒤 매핑하지 않으므로 매핑 유지 판정(원시 추적 필요, 순위 뒤 수정, 캐시 없는 읽기)은 쓰지 않고 가변 파일 표시와 이름 규칙만 봅니다.
                IReadOnlyDictionary<string, string> marked = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(game));
                foreach (string path in priorRows.Select(row => row.Path).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cachedPaths.Add(path);
                    exclusions[path] = VolatileFiles.Reason(path, marked);
                }
            }

            // 게임이 실행 중이 아닐 때만 예열하는 범위 (게임이 쓰는 파일을 게임이 실행 중이 아닐 때만 예열함): 설정이 켜진 때만 내보내고, 이름·가변 표시·캐시 없는 읽기 목록으로 넣을 수 없는 파일을 가려 둠.
            Dictionary<string, string?>? idleLiftExclusions = null;
            if (settings.Memory.IdleLiftWrittenFiles && setFile?.IdleBlocks is { Count: > 0 } idleBlocks)
            {
                IReadOnlyDictionary<string, string> idleMarks = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(game));
                HashSet<string> idleUnbuffered = UnbufferedFiles.Excluded(game);
                idleLiftExclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in idleBlocks.Select(block => block.Path).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cachedPaths.Add(path);
                    idleLiftExclusions[path] = idleUnbuffered.Contains(path) ? "no cache reads" : VolatileFiles.IdleLiftExclusion(path, idleMarks);
                }
            }

            // 이전 플레이에서 캐시를 거쳐 되풀이해 읽힌 범위 (게임 중 캐시 유지가 가장 먼저 지킴): 게임이 고쳐 쓰는 가변 파일은 뺍니다.
            RepeatCachedList? repeatReads = noSetReason is null && traceAllowed ? RepeatCachedStore.Read(RepeatCachedStore.PathFor(AutoTracer.RawTracePath(game))) : null;
            Dictionary<string, string?>? repeatExclusions = null;
            if (repeatReads is { Blocks.Count: > 0 })
            {
                IReadOnlyDictionary<string, string> repeatMarks = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(game));
                repeatExclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in repeatReads.Files.Keys)
                {
                    cachedPaths.Add(path);
                    repeatExclusions[path] = VolatileFiles.Reason(path, repeatMarks);
                }
            }

            IReadOnlySet<uint>? disks;
            try
            {
                disks = VolumeDisks.DiskNumbers(game.OriginRoot);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                disks = null;
            }

            IReadOnlyList<SessionSpan> plays = PlaySessionList.Read(samplesPath, game.Name);
            long? lastPlayEnd = plays.Count == 0 ? null : plays[^1].EndUtc.ToFileTimeUtc();
            games.Add(new ResidentPlanGameInput(
                game.Name,
                game.ExeNames,
                game.Prewarm.TriggerExes,
                LauncherExes.All,
                game.OriginRoot,
                game.AllowedRoots,
                Path.GetPathRoot(game.OriginRoot)?.TrimEnd('\\', '/') ?? string.Empty,
                disks is null ? [] : [.. disks.Order()],
                lastPlayEnd,
                game.AntiCheat,
                detected,
                GamePolicy.AllowsPrewarm(game),
                setFile,
                exclusions,
                LoadPhaseRules.CapBlocks(SystemMemory.TotalBytes() / 1048576d) * LoadBoundaries.Block,
                LoadPhaseRules.TotalCapBlocks(SystemMemory.TotalBytes() / 1048576d) * LoadBoundaries.Block,
                priorRows,
                priorBuiltAt,
                priorProblem,
                liftOnly,
                idleLiftExclusions,
                final => info?.Invoke($"{game.Name}: {WaitFinalLine(final)}"),
                waitExclusions,
                staleMarked,
                repeatReads,
                repeatExclusions));
        }

        source.Retain(cachedPaths);
        long fileTime = now.UtcDateTime.ToFileTimeUtc();
        var input = new ResidentPlanInput(generation, typeof(Worker).Assembly.GetName().Version?.ToString() ?? "unknown", fileTime, fileTime,
            stamp, games, ViewHold.MinFileBytes, settings.Memory.EffectiveHoldFloorMib);
        try
        {
            return ResidentPlanBuilder.Build(input, queries.Info, queries.Head, queries.Layout, IsFileAllowed, gameStarted);
        }
        catch (OperationCanceledException)
        {
            throw new PlanAbortedException(); // 긴 목록을 처리하는 도중 등록 게임이 시작됨
        }
    }

    /// 계획 파일을 만들 때 검사를 거치고 범위를 합치거나 뺀 뒤의 최종 범위를 기준으로 센 대기 시간 순위 결과 한 줄.
    internal static string WaitFinalLine(LoadPhaseWaitFinal final) => final.FellBack
        ? string.Create(CultureInfo.InvariantCulture, $"wait-ranked plan: none of the {final.StoredBlocks} stored blocks passed the final checks, the earlier ranges are used")
        : string.Create(CultureInfo.InvariantCulture,
            $"wait-ranked plan: {final.Blocks} of the {final.StoredBlocks} stored blocks remain in the final ranges ({final.Bytes / (double)(1 << 20):0.0} MiB), "
            + $"{(final.TotalScoreUs > 0 ? final.ScoreUs / final.TotalScoreUs * 100 : 0):0.0}% of the total wait score{(final.FilledGapBytes > 0 ? $", {final.FilledGapBytes / (double)(1 << 20):0.0} MiB of the range bytes are filled gaps" : string.Empty)}");

    private static (List<TraceEvent>? Rows, long? BuiltAtFileTime, string? Problem) LoadPriorRanges(GameSettings game, ResidentFileQueries.Batch queries, Func<bool> gameStarted)
    {
        string[] paths = [game.Trace, PlanOutput.WarmOnlyPath(game.Trace)];
        var rows = new List<TraceEvent>();
        var sizes = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        var resolvedPaths = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        long? builtAt = null;
        string volume;
        try
        {
            volume = PlanGuards.Drive(game.OriginRoot, RealPaths.Real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null, "prior range root unavailable");
        }

        string? Resolve(string path)
        {
            if (resolvedPaths.TryGetValue(path, out string? cached))
            {
                return cached;
            }

            if (gameStarted())
            {
                throw new PlanAbortedException();
            }

            try
            {
                string? resolved = RealPaths.Resolve(path);
                resolved = resolved is not null
                    && PlanGuards.Drive(resolved, RealPaths.Real).Equals(volume, StringComparison.OrdinalIgnoreCase)
                    && PlanGuards.Inside(resolved, game.AllowedRoots, RealPaths.Real)
                        ? resolved : null;
                resolvedPaths[path] = resolved;
                return resolved;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
            {
                resolvedPaths[path] = null;
                return null;
            }
        }

        long? Size(string path)
        {
            if (!sizes.TryGetValue(path, out long? size))
            {
                size = queries.Info(path)?.Length;
                sizes[path] = size;
            }

            return size;
        }

        bool found = false;
        foreach (string path in paths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            if (gameStarted())
            {
                throw new PlanAbortedException();
            }

            found = true;
            try
            {
                builtAt ??= File.GetLastWriteTimeUtc(path).ToFileTimeUtc();
                rows.AddRange(TraceLoader.LoadRanges(path, game.OriginRoot, Resolve, Size));
            }
            catch (PlanAbortedException)
            {
                throw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or PyValueException or ArgumentException or NotSupportedException)
            {
                return (null, null, "prior range list unavailable");
            }
        }

        return found
            ? (rows, builtAt, rows.Count == 0 ? "no eligible ranges" : null)
            : (null, null, "prior range lists missing");
    }

    private static bool IsFileAllowed(ResidentPlanGameInput game, string path)
    {
        try
        {
            return PlanGuards.Drive(path, RealPaths.Real).Equals(game.Volume, StringComparison.OrdinalIgnoreCase)
                && PlanGuards.Inside(path, game.AllowedRoots, RealPaths.Real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool WriteAtomic(string path, JObject document, long maxBytes = MaxPlanBytes)
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            _ = Directory.CreateDirectory(directory);
        }

        string temp = fullPath + ".tmp";
        DurableFile.WriteAllBytes(temp, FitToLimit(document, maxBytes));
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.Move(temp, fullPath, true);
                return true;
            }
            catch (IOException e) when (ShareViolation(e))
            {
                if (attempt == 3)
                {
                    return false;
                }

                Thread.Sleep(100);
            }
        }

        return false;
    }

    /// 상주 서비스가 게임이 시작된 순간과 플레이 중에 계획 파일이 같은 내용인지 다시 읽어 확인하는 크기 상한 (rust/resident/src/constants.rs PLAN_START_REREAD_MAX_BYTES).
    public const long StartRereadBytes = 4L << 20;

    /// 들여쓰기 없는 UTF-8 JSON 으로 직렬화하고, maxBytes 를 넘으면 먼저 게임이 실행 중이 아닐 때만 예열하는 항목 (set.idle_only) 을 마지막 플레이가 가장 오래된 게임부터 버리고, 그래도 넘으면 마지막 플레이가 가장 오래된 게임부터 set 을 비워 범위 목록에 의존하는 허락만 끄고 한도 안에 들 때까지 줄입니다. 게임 목록과 trace 허락은 그대로 둡니다.
    /// 게임이 실행 중이 아닐 때만 예열하는 항목 때문에 startRereadBytes 를 새로 넘게 되면 (항목을 뺀 크기는 안에 드는 경우) 그 항목의 뒤쪽 범위를 덜어 내 경계 안에 둡니다: 기존 범위 목록의 시작 접근·다시 읽기가 계획 파일을 확인하지 못해 멈추지 않게.
    internal static byte[] FitToLimit(JObject document, long maxBytes, long startRereadBytes = StartRereadBytes)
    {
        byte[] bytes = Serialize(document);
        if (!document.TryGetValue("games", out object? list) || list is not List<object?> games)
        {
            return bytes;
        }

        bytes = FitRepeatOnly(document, bytes, startRereadBytes, games);
        JObject[] withIdle = [.. games.OfType<JObject>().Where(g => g.TryGetValue("set", out object? set) && set is JObject s && s.ContainsKey("idle_only"))
            .OrderBy(g => g.TryGetValue("last_play_end_filetime", out object? end) && end is long at ? at : long.MinValue)];
        if (withIdle.Length > 0)
        {
            bytes = FitIdleOnly(document, bytes, maxBytes, startRereadBytes, withIdle);
        }

        if (bytes.Length <= maxBytes)
        {
            return bytes;
        }

        JObject[] orderedGames = [.. games.OfType<JObject>().Where(g => g.TryGetValue("set", out object? set) && set is JObject)
            .OrderBy(g => g.TryGetValue("last_play_end_filetime", out object? end) && end is long at ? at : long.MinValue)];
        foreach (JObject game in orderedGames)
        {
            if (game["set"] is not JObject set || !set.TryGetValue("match_ranges", out object? rawMatch) || rawMatch is not List<object?> matchRanges)
            {
                continue;
            }

            while (bytes.Length > maxBytes && matchRanges.Count > 0)
            {
                long excess = bytes.Length - maxBytes;
                int removeCount = (int)Math.Min(matchRanges.Count, Math.Max(1, (excess + 31) / 32));
                if (!TrimMatchRanges(set, removeCount))
                {
                    break;
                }

                bytes = Serialize(document);
            }

            if (bytes.Length <= maxBytes)
            {
                return bytes;
            }
        }

        foreach (JObject game in orderedGames)
        {
            game["set"] = null;
            game["set_problem"] = "plan size limit";
            foreach ((string key, bool reasons) in new[] { ("allow", false), ("allow_reasons", true) })
            {
                if (game.TryGetValue(key, out object? value) && value is JObject map)
                {
                    foreach (string name in new[] { "idle_warm", "start_touch", "hold" })
                    {
                        if (map.ContainsKey(name))
                        {
                            map[name] = reasons ? "plan size limit" : false;
                        }
                    }
                }
            }

            bytes = Serialize(document);
            if (bytes.Length <= maxBytes)
            {
                break;
            }
        }

        return bytes;
    }

    /// 계획 파일이 경계 (startRereadBytes) 를 넘으면 되풀이 읽기 항목 (set.repeat_only) 을 마지막 플레이가 가장 오래된 게임부터 버립니다 (부가 항목이라 가장 먼저 줄임).
    private static byte[] FitRepeatOnly(JObject document, byte[] bytes, long startRereadBytes, List<object?> games)
    {
        JObject[] withRepeat = [.. games.OfType<JObject>().Where(g => g.TryGetValue("set", out object? set) && set is JObject s && s.ContainsKey("repeat_only"))
            .OrderBy(g => g.TryGetValue("last_play_end_filetime", out object? end) && end is long at ? at : long.MinValue)];
        foreach (JObject game in withRepeat)
        {
            if (bytes.Length <= startRereadBytes)
            {
                break;
            }

            _ = ((JObject)game["set"]!).Remove("repeat_only");
            bytes = Serialize(document);
        }

        return bytes;
    }

    /// 유휴 전용 항목만 줄입니다: 한도 (maxBytes) 를 넘으면 오래된 게임부터 항목을 버리고, 항목 때문에 경계 (startRereadBytes) 를 새로 넘으면 뒤쪽 범위를 덜어 냅니다.
    private static byte[] FitIdleOnly(JObject document, byte[] bytes, long maxBytes, long startRereadBytes, JObject[] withIdle)
    {
        foreach (JObject game in withIdle)
        {
            if (bytes.Length <= maxBytes)
            {
                break;
            }

            _ = ((JObject)game["set"]!).Remove("idle_only");
            bytes = Serialize(document);
        }

        if (bytes.Length <= startRereadBytes)
        {
            return bytes;
        }

        // 항목을 뺀 크기가 경계 안일 때만 (이미 경계를 넘은 계획 파일은 항목 탓이 아님) 항목의 뒤쪽 범위를 덜어 냄
        JObject[] remaining = [.. withIdle.Where(game => game["set"] is JObject set && set.ContainsKey("idle_only"))];
        var removed = remaining.Select(game => (Set: (JObject)game["set"]!, Idle: ((JObject)game["set"]!)["idle_only"])).ToArray();
        foreach (var item in removed)
        {
            _ = item.Set.Remove("idle_only");
        }

        bool withoutFits = Serialize(document).Length <= startRereadBytes;
        foreach (var item in removed)
        {
            item.Set["idle_only"] = item.Idle;
        }

        if (!withoutFits)
        {
            return bytes;
        }

        foreach (JObject game in remaining)
        {
            JObject set = (JObject)game["set"]!;
            while (bytes.Length > startRereadBytes && set.TryGetValue("idle_only", out object? idleValue) && idleValue is JObject idle && idle["ranges"] is List<object?> { Count: > 0 } ranges)
            {
                long excess = bytes.Length - startRereadBytes;
                int removeCount = (int)Math.Min(ranges.Count, Math.Max(1, (excess + 15) / 16));
                ranges.RemoveRange(ranges.Count - removeCount, removeCount);
                if (ranges.Count == 0)
                {
                    _ = set.Remove("idle_only");
                }
                else
                {
                    PruneIdleFiles(idle);
                }

                bytes = Serialize(document);
            }
        }

        return bytes;
    }

    /// 범위가 쓰지 않는 유휴 전용 파일을 지우고 범위의 파일 번호를 다시 매깁니다.
    private static void PruneIdleFiles(JObject idle)
    {
        if (idle["files"] is not List<object?> files || idle["ranges"] is not List<object?> ranges)
        {
            return;
        }

        int[] used = [.. ranges.OfType<List<object?>>().Select(row => (int)(long)row[0]!).Distinct().Order()];
        var remap = used.Select((index, position) => (index, position)).ToDictionary(item => item.index, item => (long)item.position);
        foreach (List<object?> row in ranges.OfType<List<object?>>())
        {
            row[0] = remap[(int)(long)row[0]!];
        }

        idle["files"] = used.Select(index => files[index]).ToList();
    }

    private static bool TrimMatchRanges(JObject set, int removeCount)
    {
        if (!set.TryGetValue("match_ranges", out object? rawMatch) || rawMatch is not List<object?> matches || matches.Count == 0)
        {
            return false;
        }

        int[] removed = [.. matches.Select((row, index) => (Row: row, Index: index))
            .OrderBy(item => item.Row is List<object?> { Count: 4 } cells && cells[3] is long grade ? grade : 0)
            .ThenByDescending(item => item.Index)
            .Take(removeCount)
            .Select(item => item.Index)];
        foreach (int index in removed.OrderByDescending(index => index))
        {
            matches.RemoveAt(index);
        }

        if (matches.Count == 0)
        {
            _ = set.Remove("match_ranges");
        }

        PruneUnusedSetFiles(set);
        return removed.Length > 0;
    }

    private static void PruneUnusedSetFiles(JObject set)
    {
        if (set["files"] is not List<object?> files)
        {
            return;
        }

        var used = new HashSet<int>();
        AddUsed(set["ranges"]);
        object? matchRows = set.TryGetValue("match_ranges", out object? rawMatch) ? rawMatch : null;
        AddUsed(matchRows);
        var remap = new int[files.Count];
        var kept = new List<object?>();
        for (int i = 0; i < files.Count; i++)
        {
            if (used.Contains(i))
            {
                remap[i] = kept.Count;
                kept.Add(files[i]);
            }
            else
            {
                remap[i] = -1;
            }
        }

        Remap(set["ranges"]);
        Remap(matchRows);
        set["files"] = kept;

        void AddUsed(object? value)
        {
            if (value is List<object?> rows)
            {
                foreach (List<object?> row in rows.OfType<List<object?>>())
                {
                    if (row.Count > 0 && row[0] is long index && index >= 0 && index < files.Count)
                    {
                        used.Add((int)index);
                    }
                }
            }
        }

        void Remap(object? value)
        {
            if (value is List<object?> rows)
            {
                foreach (List<object?> row in rows.OfType<List<object?>>())
                {
                    if (row.Count > 0 && row[0] is long index && index >= 0 && index < remap.Length && remap[(int)index] >= 0)
                    {
                        row[0] = (long)remap[(int)index];
                    }
                }
            }
        }
    }

    private static byte[] Serialize(JObject document) => PyJson.Utf8.GetBytes(PyJson.Dumps(document, ensureAscii: false, compact: true));

    private void StampLocked()
    {
        _document ??= ReadCurrent();
        if (_document is null)
        {
            return;
        }

        JObject next = ResidentPlanBuilder.Stamp(_document, DateTime.UtcNow.ToFileTimeUtc());
        if (WriteAtomic(_path, next))
        {
            _document = next;
        }
        else
        {
            _log.Warn("resident plan stamp failed: sharing violation");
        }
    }

    private JObject? ReadCurrent()
    {
        try
        {
            return File.Exists(_path) && JsonRead.ReadFile(_path) is JObject document
                && document.TryGetValue("format", out object? format) && format is "astercache-resident-plan"
                && document.TryGetValue("version", out object? version) && version is 3L
                ? document
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    private static long ReadGeneration(JObject? document) => document is not null
        && document.TryGetValue("generation", out object? value) && value is long generation && generation > 0 ? generation : 0;

    private static (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) TakeProcesses()
    {
        IReadOnlyList<(int Pid, string Exe)> list = ProcessSnapshot.TakeChecked(out bool complete);
        return (list, complete);
    }

    private bool AnyGameRunning(IReadOnlyList<GameSettings> games)
    {
        if (games.Count == 0)
        {
            return false;
        }

        try
        {
            return AnyGameRunning(games, _processes());
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return true;
        }
    }

    /// 열거가 불완전하면 실행 중인 게임을 놓칠 수 있어 실행 중으로 봅니다(게임 중 전체 새로 만들기를 막기 위해).
    internal static bool AnyGameRunning(IReadOnlyList<GameSettings> games, (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) snapshot)
    {
        if (!snapshot.Complete)
        {
            return true;
        }

        HashSet<string> names = new(snapshot.Processes.Select(p => p.Exe), StringComparer.OrdinalIgnoreCase);
        return games.Any(game => game.ExeNames.Any(names.Contains));
    }

    private static bool ShareViolation(IOException error) => (Marshal.GetHRForException(error) & 0xFFFF) == 32;
}

/// 전체 생성 도중 등록 게임이 떠서 그 생성을 버립니다.
internal sealed class PlanAbortedException : Exception;

/// 한 계획 안에서 같은 파일의 정보·머리·배치를 한 번만 조회합니다. 정보(길이·파일 ID·수정 시각·속성)는 가볍고, 머리와 배치는 그 값이 필요할 때만 따로 읽습니다.
public sealed class ResidentFileQueries
{
    /// 게임 파일 조회를 시작하기 전마다 부릅니다: 참이면 조회하지 않고 PlanAbortedException.
    internal Func<bool>? Abort { get; set; }

    // 정보를 읽을 때 같은 핸들에서 확인한 신원(볼륨·파일 ID·실제 경로)을 함께 들고 있다가, 머리를 여는 핸들의 신원과 대조합니다.
    private sealed class Snapshot(ResidentPlanFileInfo info, FileIdentity identity, string finalPath)
    {
        public ResidentPlanFileInfo Info { get; } = info;

        public FileIdentity Identity { get; } = identity;

        public string FinalPath { get; } = finalPath;

        public byte[]? Head { get; set; }

        public FileLayoutInfo? Layout { get; set; }
    }

    private readonly Dictionary<string, Snapshot> _cache = new(StringComparer.OrdinalIgnoreCase);

    public Batch BeginBatch() => new(this);

    public ResidentPlanFileInfo? Info(string path)
    {
        CheckAbort();
        return Light(path)?.Info;
    }

    public byte[]? Head(string path)
    {
        CheckAbort(); // 파일 내용을 읽기 직전
        return Light(path) is { } snapshot ? snapshot.Head ?? ReadHead(path, snapshot) : null;
    }

    public FileLayoutInfo? Layout(string path)
    {
        CheckAbort();
        return Light(path) is { } snapshot ? snapshot.Layout ?? ReadLayout(path, snapshot) : null;
    }

    internal void Retain(IReadOnlySet<string> paths)
    {
        foreach (string path in _cache.Keys.Where(path => !paths.Contains(path)).ToArray())
        {
            _cache.Remove(path);
        }
    }

    // 길이·수정 시각·파일 ID·속성만 읽습니다. 같은 파일이면 앞서 읽은 머리·배치를 그대로 씁니다.
    private Snapshot? Light(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                _cache.Remove(path);
                return null;
            }

            long length = file.Length;
            long ticks = file.LastWriteTimeUtc.Ticks;
            using SafeFileHandle? handle = UsnJournal.OpenAttributesOnly(path);
            FileIdentity? identity = handle is null ? null : UsnJournal.Identity(handle);
            string? finalPath = handle is null ? null : RealPaths.Resolve(handle);
            if (identity is not { } id || finalPath is null)
            {
                _cache.Remove(path);
                return null;
            }

            long? changeTime = handle is null ? null : ChangeTimeOf(handle); // 같은 크기·수정 시각으로 덮어써도 바뀌므로 캐시한 값과 매번 대조함
            if (_cache.TryGetValue(path, out Snapshot? cached)
                && cached.Info.Length == length && cached.Info.MTimeTicks == ticks && cached.Identity == id && cached.Info.ChangeTimeFileTime == changeTime
                && string.Equals(cached.FinalPath, finalPath, StringComparison.OrdinalIgnoreCase))
            {
                return cached;
            }

            var info = new ResidentPlanFileInfo(id.FileReference, length, ticks, file.LastWriteTimeUtc.ToFileTimeUtc(), FileGuards.FileAttributes(path), changeTime);
            return _cache[path] = new Snapshot(info, id, finalPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            _cache.Remove(path);
            return null;
        }
    }

    // 속성 전용 핸들에서 ChangeTime 을 읽습니다 (읽지 못하면 null: 상주 서비스는 그 값 없이 ID·길이·수정 시각만 대조).
    private static long? ChangeTimeOf(SafeFileHandle handle)
    {
        try
        {
            return FileTimes.ChangeTime(handle);
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static byte[]? ReadHead(string path, Snapshot snapshot)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 2, FileOptions.RandomAccess);
            // 경로를 검사한 뒤 열기 전에 정션 대상이 바뀌었을 수 있으므로, 연 핸들이 정보를 읽은 파일(볼륨·파일 ID·실제 경로)과 같을 때만 읽습니다.
            if (UsnJournal.Identity(stream.SafeFileHandle) != snapshot.Identity
                || !string.Equals(RealPaths.Resolve(stream.SafeFileHandle), snapshot.FinalPath, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            byte[] bytes = new byte[2];
            if (stream.Read(bytes, 0, bytes.Length) != bytes.Length)
            {
                return null;
            }

            snapshot.Head = bytes;
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static FileLayoutInfo? ReadLayout(string path, Snapshot snapshot)
    {
        try
        {
            FileLayoutInfo? layout = FileLayout.Get(path);
            if (layout is { ClusterBytes: > 0, Extents.Count: > 0 })
            {
                snapshot.Layout = layout;
            }

            return layout;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private void CheckAbort()
    {
        if (Abort?.Invoke() == true)
        {
            throw new PlanAbortedException();
        }
    }

    /// 한 전체 생성 안에서는 파일별 조회 결과를 한 번만 읽고 공유합니다.
    public sealed class Batch(ResidentFileQueries owner)
    {
        private readonly Dictionary<string, ResidentPlanFileInfo?> _infos = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]?> _heads = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileLayoutInfo?> _layouts = new(StringComparer.OrdinalIgnoreCase);

        public ResidentPlanFileInfo? Info(string path) => Memo(_infos, path, owner.Info);

        public byte[]? Head(string path) => Memo(_heads, path, owner.Head);

        public FileLayoutInfo? Layout(string path) => Memo(_layouts, path, owner.Layout);

        private static T? Memo<T>(Dictionary<string, T?> memo, string path, Func<string, T?> query)
        {
            if (!memo.TryGetValue(path, out T? value))
            {
                memo[path] = value = query(path);
            }

            return value;
        }
    }
}
