using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Plan;
using AsterCache.Core.Profiles;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Prefetch;
using AsterCache.Tracer;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 처음 보는 게임의 자동 추적 기록. 등록 게임 exe 가 실행됐는데 원시 추적 기록 (plans\<이름>.trace.json) 가 없으면 ETW 세션을 열어 읽기를 모으고,
/// 게임이 끝나거나 시간·읽기량 상한에 닿으면 멈춰 수동 수집 (aster trace --live) 과 같은 파일을 씁니다. 한 번에 하나만 돕니다.
public sealed class AutoTracer
{
    private readonly AutoEnv _env;
    private readonly AutoStatus _status;
    private readonly ILog _log;
    private readonly Func<AsterSettings> _settings;
    private readonly LearnEnv _learn;
    private readonly OrbitShadow _shadow;
    private readonly bool _recordOnly; // 기록 전용 서비스는 구간별 범위 목록을 설정 키와 무관하게 만듦 (상주 서비스의 계획 파일 입력)
    private readonly object _lock = new();
    private volatile bool _shutdown;
    private CancellationTokenSource _shutdownSource = new(); // 서비스 종료에서 끝난 뒤 변환 (파일 배치 조회) 을 멈춤, _lock 으로 보호
    private CancellationTokenSource? _ioScanSource; // 실행 중인 변환의 취소 (게임 시작·시간 예산·서비스 종료), _lock 으로 보호
    private bool _ioScanGameStarted; // _ioScanSource 가 게임 시작으로 취소됐는가, _lock 으로 보호
    private bool _stopCleanupFailed;
    private OrbitModel _orbitModel = new();
    private Run? _run;
    private readonly List<Run> _stopped = []; // 상한에 닿아 세션을 멈췄지만 게임이 끝나길 기다리는 기록 (저장 전)
    private readonly HashSet<Run> _diagnosticRuns = [];
    private readonly HashSet<string> _residentRebuildTried = new(StringComparer.OrdinalIgnoreCase); // 서비스 시작 때 계획 파일 전용 블록을 위해 구간별 범위 목록을 다시 만들어 본 게임, _lock 으로 보호
    private readonly object _perReadWritersLock = new(); // _lock 과 따로: 쓰기 스레드 목록만 보호
    private readonly List<Thread> _perReadWriters = []; // 읽기별 기록 쓰기 스레드, _perReadWritersLock 으로 보호
    private readonly List<Run> _ioDeferred = []; // 끝난 플레이 중 같은 디스크의 다른 게임이 실행 중이어서 I/O 집계를 미룬 것 (그 게임이 끝나면 만듦), _lock 으로 보호. 서비스가 다시 시작되면 사라짐 (원시 읽기 요청은 메모리에만 있음)
    private readonly List<Run> _perReadDeferred = [];
    private readonly List<Run> _derivedDeferred = []; // 원시 기록 저장은 끝났으나 등록 게임 때문에 파생 단계를 미룬 것, _lock 으로 보호
    private readonly List<WrittenSizeWork> _writtenSizesDeferred = [];
    private readonly List<JournalWork> _journalDeferred = [];
    private const int ShadowFlushTicks = 30; // 계산만 하는 계획을 예약한 뒤 끝난 결과를 옮기려고 주기마다 부를 횟수 (계산 시간 상한 2 초보다 훨씬 김)
    private int _shadowFlushTicks;
    private readonly Dictionary<string, string> _wantedStartReasons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pendingStartPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _writtenSizeWorkerActive;
    private readonly HashSet<string> _cheatLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _startedSinceOpen = new(StringComparer.OrdinalIgnoreCase); // 세션을 열려고 확인한 뒤 감시기가 알린 프로세스 시작 (_lock 으로 보호). 점검 사이에 실행됐다가 종료된 금지 게임도 놓치지 않음
    private const int MaxSampleFailures = 5; // 읽기량 표본이 이만큼 연속으로 실패하면 읽기 상한에 닿은 것으로 처리
    private static readonly TimeSpan MaxSampleFailureSpan = TimeSpan.FromSeconds(10); // 또는 첫 실패 뒤 이 시간이 지나도 계속 실패하면
    private readonly HashSet<string> _policyLogged = new(StringComparer.OrdinalIgnoreCase); // 게임 정책으로 추적을 시작하지 않은 것을 이미 로그한 게임 (다시 허용되면 지움), _lock 으로 보호
    private readonly Dictionary<string, int> _ioSummaryAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ioSummaryPersistenceFailed = new(StringComparer.OrdinalIgnoreCase);
    private string? _rawStartReservation;

    /// 두 번째 이후 플레이가 이보다 적게 읽었거나 (바이트) 첫 플레이의 1 % 보다 이벤트가 적으면 (메뉴만 켠 플레이 등) 저장하지 않고 회차로 세지 않습니다.
    public const long MinExtraRunBytes = 64L << 20;

    public long MinRunBytes { get; init; } = MinExtraRunBytes;

    public Action<GameSettings>? LoadPhaseRebuilt { get; set; }

    public AutoTracer(AutoEnv env, AutoStatus status, ILog log, Func<AsterSettings> settings, LearnEnv? learn = null, OrbitShadow? shadow = null, bool recordOnly = false)
    {
        _env = env;
        _recordOnly = recordOnly;
        _status = status;
        _log = log;
        _settings = settings;
        _learn = learn ?? LearnEnv.Real;
        _shadow = shadow ?? new OrbitShadow(status, log, env.Now);
        LoadPhasePlans.SetRowCacheRunningProbe(game => _env.AnyRunning(game.ExeNames));
    }

    public bool Active
    {
        get
        {
            lock (_lock)
            {
                return _run is not null;
            }
        }
    }

    /// 재실행 분리에서 현재 실행의 추적이 끝날 때까지 기다립니다.
    public Task EndGameSessionAsync(GameSettings game, DateTimeOffset exitedAt)
    {
        Run? run;
        lock (_lock)
        {
            run = _run;
            if (run is null || !string.Equals(run.Game.Name, game.Name, StringComparison.OrdinalIgnoreCase) || exitedAt < run.StartedAt)
            {
                return Task.CompletedTask;
            }

            run.RequestEnd();
        }

        return run.Finished.Task;
    }

    /// 플레이 기록이 닫힌 진단 회차를 끝냅니다. 같은 게임의 빠른 재시작도 다음 플레이의 별도 파일로 남기게 합니다.
    public void EndDiskReadLogForPlay(GameSettings game, PlayIdentity? identity, DateTimeOffset? exitedAt, bool finalized = true)
    {
        if (exitedAt is not { } endedAt)
        {
            return;
        }

        lock (_lock)
        {
            Run? run = identity is not null
                ? _run is { DiskReadLogOnly: true } active && string.Equals(active.PlaySession, identity.SessionId, StringComparison.Ordinal)
                    ? active
                    : _stopped.LastOrDefault(stopped => stopped.DiskReadLogOnly
                        && string.Equals(stopped.PlaySession, identity.SessionId, StringComparison.Ordinal))
                : _run is { DiskReadLogOnly: true } activeGame
                    && string.Equals(activeGame.Game.Name, game.Name, StringComparison.OrdinalIgnoreCase) ? activeGame
                    : _stopped.LastOrDefault(stopped => stopped.DiskReadLogOnly
                        && string.Equals(stopped.Game.Name, game.Name, StringComparison.OrdinalIgnoreCase)
                        && endedAt >= stopped.StartedAt);
            if (run is null || endedAt < run.StartedAt)
            {
                return;
            }

            run.DiskPlayExitRequested = true;
            run.PlayIdentityFinalized |= finalized;
            run.PlayFileStem = identity?.FileStem ?? run.PlayFileStem;
            long endedTick = identity?.EndedAtTick
                ?? System.Diagnostics.Stopwatch.GetTimestamp() - Math.Max(0, (long)((_env.Now() - endedAt).TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
            run.PlayEndTick = endedTick;
            string stopReason = run.DiskHandoffRequested ? "raw trace handoff" : "game exit";
            run.Session?.StopObservationAt(endedAt.ToUniversalTime(), endedTick, stopReason);
            run.Ring?.Close(endedTick, stopReason);
            if (ReferenceEquals(_run, run))
            {
                run.RawWhy = GameExited;
                run.RequestEnd();
            }
            else
            {
                run.Why = GameExited;
            }
        }
    }

    public void EndDiskReadLogForPlay(GameSettings game, DateTimeOffset? exitedAt) => EndDiskReadLogForPlay(game, null, exitedAt);

    public void ReleaseRawStartReservation(string gameName)
    {
        lock (_lock)
        {
            if (string.Equals(_rawStartReservation, gameName, StringComparison.OrdinalIgnoreCase))
            {
                _rawStartReservation = null;
            }
        }
    }

    public static string RawTracePath(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + ".trace.json");

    /// 추적 기록에서 알게 된 가변 파일 (경로 → 사유) 표시 파일: 계획에서 뺄 파일. 낡은 추적 기록을 치울 때 같이 치웁니다.
    public static string VolatilePath(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + ".trace.volatile.json");

    /// 표시 파일을 읽음. 없거나 읽을 수 없으면 빈 목록 (표시는 힌트일 뿐).
    public static IReadOnlyDictionary<string, string> ReadVolatile(string path)
    {
        var marks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(path) && JsonRead.ReadFile(path) is JObject o)
            {
                foreach ((string file, object? why) in o)
                {
                    marks[file] = why as string ?? string.Empty;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            marks.Clear();
        }

        return marks;
    }

    /// 병합 정책 표지 (계획 메타 merge_policy): 최신 유효 회차의 블록이 앞, 옛 회차는 뒤. 바뀌면 계획을 한 번 다시 봅니다.
    public const string MergePolicy = "newest-first-v1";

    /// run 파일 번호의 상한 (run1..run32).
    public const int MaxRunFiles = 32;

    // 병합 증가가 작아도 플레이 5회 또는 7일마다 새 콘텐츠를 다시 배울 기회를 줍니다.
    private const int RelearnAfterPlays = 5;
    private const int RelearnAfterDays = 7;

    /// 병합 직후 남기는 작은 메타 (이번 병합이 더한 새 고유 블록): plans\<이름>.trace.merge.json. run 번호가 마지막 run 파일과 같을 때만 믿습니다.
    public static string MergeMetaPath(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + ".trace.merge.json");

    /// run 파일 한도 때문에 가장 오래된 회차를 지운 적이 있다는 표지: plans\<이름>.trace.rotated. 있으면 병합이 기존 병합본의 블록도 합집합에 넣어 지운 회차의 블록을 지킵니다.
    public static string RotatedMarkPath(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + ".trace.rotated");

    /// 옛 형식에서 옮긴 run1 이 크기와 무관하게 유효하다는 표지: plans\<이름>.trace.legacy-run1.
    public static string LegacyRun1Path(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + ".trace.legacy-run1");

    /// 업데이트로 바뀐 파일의 범위만 추적 기록에서 뺐다는 표지: plans\<이름>.trace.updated. 이 표지보다 새 유효 플레이가 생길 때까지 다음 플레이를 다시 학습합니다 (RelearnDue).
    public static string UpdatedMarkPath(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + ".trace.updated");

    /// 추적 기록 파일에 나오는 경로 (중복 없이). 읽을 수 없으면 예외.
    public static IReadOnlyCollection<string> TracePaths(string path) =>
        JsonRead.ReadFile(path) is List<object?> rows ? [.. rows.Select(r => TraceEvents.FromJson(r).Path).Distinct(StringComparer.OrdinalIgnoreCase)] : throw new PyValueException("bad trace file");

    /// 추적 기록 파일의 원본 행 (TracePaths 와 같은 읽기, 걸러내기·잘라내기 없음). 읽을 수 없으면 예외.
    public static IReadOnlyList<TraceEvent> TraceRows(string path) =>
        JsonRead.ReadFile(path) is List<object?> rows ? [.. rows.Select(TraceEvents.FromJson)] : throw new PyValueException("bad trace file");

    // 이 계획을 만든 시각 (stats.planned_at). 계획이 없거나 읽을 수 없거나 표지가 없으면 null.
    private static DateTime? PlannedAtUtc(GameSettings g)
    {
        try
        {
            return PlanFile.Load(g.Plan).Stats.TryGetValue(AutoRelocator.PlannedAtKey, out object? v) && v is long unix ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    /// 업데이트로 바뀐 파일의 행만 추적 기록 병합본·run 파일·예열 목록 (선읽기 파일과 예열 전용 옆 파일) 에서 빼고 표지를 남깁니다. 호출하는 쪽이 계획 잠금 안에 있어야 합니다.
    /// 먼저 모든 파일을 읽어 뺄 행을 정하고 (읽을 수 없는 파일이 있으면 아무것도 바꾸기 전에 예외), 무언가 빠지는 파일만 원본을 .stale 로 복사해 두고 다시 씁니다 (이미 뺀 파일은 건드리지 않아 중간에 멈췄다 다시 불려도 .stale 은 원본 그대로).
    /// 다시 쓴 run 이 MinRunBytes 아래로 줄어도 다음 병합이 정리된 병합본을 기준으로 유지하도록 rotated 표지를 남깁니다. 다시 학습 표지는 파일을 실제로 다시 썼거나 표지가 없을 때만 (반복 호출이 재학습을 다시 켜지 않게), 마지막에: 다시 쓴 파일보다 새로워야 함.
    public static void DropChanged(GameSettings g, IReadOnlySet<string> paths, Action<string>? warn = null)
    {
        AsterCache.Core.Apply.DataLock.RequireHeld(g.Plan);
        string raw = RawTracePath(g);
        var files = new List<string> { raw, g.Trace, PlanOutput.WarmOnlyPath(g.Trace) };
        for (int run = 1; run <= MaxRunFiles; run++)
        {
            files.Add(TraceWriter.RunPath(raw, run));
        }
        var rewrites = new List<(string File, List<TraceEvent> Kept)>();
        foreach (string file in files.Where(File.Exists))
        {
            List<TraceEvent> rows = JsonRead.ReadFile(file) is List<object?> list ? [.. list.Select(TraceEvents.FromJson)] : throw new PyValueException("bad trace file");
            List<TraceEvent> kept = [.. rows.Where(e => !paths.Contains(e.Path))];
            if (kept.Count != rows.Count)
            {
                rewrites.Add((file, kept));
            }
        }

        // 집계 곁 파일은 원시 회차와 따로 따짐: 짝 (지문) 이 안 맞으면 무효, 바뀐 파일이 파일 표에 있으면 낡은 집계 (치움), 원시 회차만 다시 쓰이면 지문만 새 원시 파일에 맞춰 갱신
        var rewrittenPaths = rewrites.Select(rewrite => rewrite.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changedPaths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var invalidatedIoSidecars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staleIoSidecars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ioSidecarPairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rebindIoSidecars = new List<(string Sidecar, string PairedTrace, IoSummary Summary)>();
        var rawAsideSuffixes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        void CheckPairedSummary(string sidecar, string pairedTrace, bool standalone)
        {
            if (!File.Exists(sidecar))
            {
                return;
            }

            IoSummary? summary = standalone ? IoSummaryStore.ReadStandaloneForRaw(sidecar, pairedTrace) : IoSummaryStore.ReadForRun(pairedTrace);
            if (summary is null)
            {
                invalidatedIoSidecars.Add(sidecar);
            }
            else if (summary.Files.Any(file => changedPaths.Contains(file.Path))
                || (summary.ReadModes ?? []).Any(mode => changedPaths.Contains(mode.Path)))
            {
                staleIoSidecars.Add(sidecar);
                ioSidecarPairs[sidecar] = pairedTrace;
            }
            else if (rewrittenPaths.Contains(pairedTrace))
            {
                rebindIoSidecars.Add((sidecar, pairedTrace, summary));
            }
        }

        try
        {
            CheckPairedSummary(IoSummaryStore.RunPath(raw), raw, standalone: false);
            for (int run = 1; run <= MaxRunFiles; run++)
            {
                string runPath = TraceWriter.RunPath(raw, run);
                CheckPairedSummary(IoSummaryStore.RunPath(runPath), runPath, standalone: false);
            }

            foreach (string standalone in IoSummaryStore.StandalonePaths(raw))
            {
                CheckPairedSummary(standalone, raw, standalone: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke($"{g.Name}: I/O summary files could not be checked for the game update ({e.GetType().Name}); stale summaries stay invalid by their raw fingerprint");
        }

        bool anyInvalidated = invalidatedIoSidecars.Count > 0 || staleIoSidecars.Count > 0;
        DateTime? planned = rewrites.Count > 0 || anyInvalidated ? PlannedAtUtc(g) : null; // 이 계획을 만든 뒤에 보관한 사본만 이번 업데이트의 것
        bool ThisUpdate(string copy) => planned is { } at && File.GetLastWriteTimeUtc(copy) >= at.AddSeconds(1); // planned_at 은 초 단위로 잘리므로 같은 초에 보관된 이전 사본은 이번 것으로 치지 않음
        string? Aside(string path)
        {
            string stalePath = path + AutoRelocator.StaleSuffix;
            string updatePath = path + AutoRelocator.UpdateSuffix;
            return !File.Exists(stalePath) ? stalePath : ThisUpdate(stalePath) ? null : !ThisUpdate(updatePath) ? updatePath : null;
        }

        if (rewrites.Count > 0 && File.Exists(TraceStageIndex.IndexPath(raw)))
        {
            File.Delete(TraceStageIndex.IndexPath(raw)); // 원시 범위가 바뀌면 이전 색인을 쓰지 않음
        }

        foreach ((string file, List<TraceEvent> kept) in rewrites)
        {
            // 있는 .stale 이 이번 업데이트의 것이면 (중간에 멈췄다 다시 불림) 그대로 두고, 이전 업데이트의 것이면 덮지 않고 이번 원본을 .stale.update 로 따로 보관 (옛 저널·원본 보관 불변 조건). 계획 시각을 모르면 이번 업데이트의 사본으로 확인할 수 없으므로 .stale.update 를 덮어 이번 원본을 보관 (맨 처음 .stale 은 유지).
            string? target = Aside(file);
            if (target is not null)
            {
                File.Copy(file, target, true);
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow); // 복사는 원본의 수정 시각을 따라가므로 보관한 때로 맞춤
            }

            rawAsideSuffixes[file] = target is not null
                ? target[file.Length..]
                : new[] { AutoRelocator.StaleSuffix, AutoRelocator.UpdateSuffix }
                    .FirstOrDefault(suffix => File.Exists(file + suffix) && ThisUpdate(file + suffix));

            string temp = file + ".tmp";
            string text = PyJson.Dumps(kept.Select(e => e.ToJson()).ToList(), ensureAscii: false) + "\n";
            AsterCache.Core.DurableFile.WriteAllBytes(temp, PyJson.Utf8.GetBytes(PyJson.ToCrlf(text)));
            File.Move(temp, file, true);
        }

        try
        {
            foreach (string sidecar in staleIoSidecars)
            {
                string? suffix = ioSidecarPairs.TryGetValue(sidecar, out string? pairedRaw)
                    ? rawAsideSuffixes.GetValueOrDefault(pairedRaw)
                    : null;
                string? target = suffix is not null ? sidecar + suffix : Aside(sidecar);
                try
                {
                    if (target is not null)
                    {
                        File.Copy(sidecar, target, true);
                        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
                    }

                    File.Delete(sidecar);
                    File.Delete(IoSummaryStore.InvalidPath(sidecar));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    MarkInvalid(sidecar, g, warn, e);
                }
            }

            foreach (string sidecar in invalidatedIoSidecars)
            {
                try
                {
                    File.Delete(sidecar);
                    File.Delete(IoSummaryStore.InvalidPath(sidecar));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    MarkInvalid(sidecar, g, warn, e);
                }
            }

            foreach ((string sidecar, string pairedTrace, IoSummary summary) in rebindIoSidecars)
            {
                IoSummaryStore.Write(sidecar, summary with { RawFingerprint = IoSummaryStore.RawFingerprint(pairedTrace) });
            }

            if (anyInvalidated)
            {
                File.Delete(IoSummaryStore.TriedPath(raw)); // 업데이트로 무효화된 집계는 새 추적으로 다시 채울 수 있음
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke($"{g.Name}: I/O summary files could not be cleaned for the game update ({e.GetType().Name}); stale summaries stay invalid by their raw fingerprint"); // 집계는 무효로 끝나고 원시 추적 정리는 계속
        }

        if (rewrites.Count > 0)
        {
            File.WriteAllText(RotatedMarkPath(g), "1");
            TracePhases.Recount(g); // 다시 쓴 run 을 반영한 common 구분을 미리 남김
        }

        if (rewrites.Count > 0 || !File.Exists(UpdatedMarkPath(g)))
        {
            File.WriteAllText(UpdatedMarkPath(g), "1");
        }
    }

    // 낡은 집계를 지우지 못했을 때 (잠김): 원시 추적이 그대로라 지문이 다시 맞을 수 있으므로 곁에 무효 표지를 남겨 읽기가 거부하게 함 (다음 정리가 집계와 표지를 함께 지움)
    private static void MarkInvalid(string sidecar, GameSettings g, Action<string>? warn, Exception cause)
    {
        try
        {
            IoSummaryStore.MarkInvalid(sidecar);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke($"{g.Name}: stale I/O summary not removed ({cause.GetType().Name}) and its invalid mark not written ({e.GetType().Name})");
        }
    }

    /// 지금까지 모은 유효 플레이 수: 원시 추적 기록이 없으면 0, run 파일 없는 원시 추적 기록 하나 (옛 형식) 는 1 로 셈하고 (호환),
    /// 이어서 있는 run1, run2 ... 는 읽기량이 minBytes 이상인 것만 셈 (읽기량을 못 얻으면 셈). readBytes 가 없으면 이어서 있는 run 파일을 모두 셈. 따로 저장하는 상태 없음.
    public static int RunCount(GameSettings g, Func<string, bool> exists, Func<string, long?>? readBytes = null, long minBytes = MinExtraRunBytes)
    {
        string raw = RawTracePath(g);
        if (!exists(raw))
        {
            return 0;
        }

        if (!exists(TraceWriter.RunPath(raw, 1)))
        {
            return 1;
        }

        int valid = 0;
        for (int n = 1; n <= MaxRunFiles && exists(TraceWriter.RunPath(raw, n)); n++)
        {
            if (n == 1 && exists(LegacyRun1Path(g)) || readBytes?.Invoke(TraceWriter.RunPath(raw, n)) is not { } bytes || bytes >= minBytes)
            {
                valid++;
            }
        }

        return valid;
    }

    /// 있는 run 파일 중 가장 큰 번호 (끊겨 있어도 가장 큰 것), run 파일 없이 원시 추적 기록만 있으면 1, 원시 추적 기록이 없으면 0. 다음 저장 번호는 이 값 + 1 (유효 회차 수가 아님: 덮어쓰기 금지).
    public static int LastRunNumber(GameSettings g, Func<string, bool> exists)
    {
        string raw = RawTracePath(g);
        if (!exists(raw))
        {
            return 0;
        }

        for (int n = MaxRunFiles; n >= 1; n--)
        {
            if (exists(TraceWriter.RunPath(raw, n)))
            {
                return n;
            }
        }

        return 1;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, long Ticks, long? Bytes)> RunBytesCache = new(StringComparer.OrdinalIgnoreCase);

    /// run 파일 하나가 읽은 양 (행 길이 합). 파일 크기·수정 시각이 같으면 캐시 값을 써서 큰 JSON 을 매번 읽지 않습니다. 없거나 읽을 수 없으면 null.
    public static long? RunReadBytes(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            long ticks = info.LastWriteTimeUtc.Ticks;
            if (RunBytesCache.TryGetValue(path, out var hit) && hit.Length == info.Length && hit.Ticks == ticks)
            {
                return hit.Bytes;
            }

            long? bytes = JsonRead.ReadFile(path) is List<object?> rows ? rows.Sum(r => TraceEvents.FromJson(r).Length) : null;
            RunBytesCache[path] = (info.Length, ticks, bytes);
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    /// 다음 플레이를 추적할지의 공통 판정 (게임 시작 두 곳이 같이 씀). Valid = 유효 회차 수, Limit = 지금 단계의 회차 상한.
    public readonly record struct TraceNext(int Valid, int Limit, bool Wanted, int? Coverage);

    /// 유효 회차가 trace_runs 에 못 미치면 기존 정책대로 한 번 더. 채운 뒤에는 병합 증가가 충분하거나 주기·업데이트 재학습이 필요할 때 한 번 더.
    /// 커버리지 (핫셋 ÷ 프로세스 누적 읽기량) 는 세션이 짧으면 100% 로 쏠려 판단 근거가 못 되므로 표시에만 씁니다. 안티치트 판정은 호출한 쪽 (Start) 이 먼저 합니다.
    public static TraceNext NextTrace(GameSettings g, AutoSettings a, AutoEnv env, AutoStatus status, long minBytes = MinExtraRunBytes)
    {
        int valid = RunCount(g, env.FileExists, env.RunReadBytes, minBytes);
        int last = LastRunNumber(g, env.FileExists);
        bool room = last < MaxRunFiles;
        bool relearn = RelearnDue(g, env, status, minBytes);
        if (valid < a.TraceRuns)
        {
            return new TraceNext(valid, a.TraceRuns, room || relearn, null);
        }

        int limit = Math.Max(Math.Max(a.TraceRuns, a.TraceRunsMax), relearn ? valid + 1 : 0);
        int? coverage = status.Get(g.Name)?.CoveragePercent;
        bool more = relearn || room && valid < limit && ReadMergeGainMib(g, last) is { } gain && gain >= a.TraceMergeMinMib; // 커버리지는 표시용: 짧은 재실행이 100% 로 덮어써도 멈추지 않게 병합 증가량만 봄
        return new TraceNext(valid, limit, more, coverage);
    }

    private static bool RelearnDue(GameSettings g, AutoEnv env, AutoStatus status, long minBytes)
    {
        AutoGameEntry? entry = status.Get(g.Name);
        DateTimeOffset? lastTrace = LastValidRunTime(g, env, minBytes);
        if (entry?.Detail?.StartsWith(AutoRelocator.ReplanDetail, StringComparison.Ordinal) == true && (lastTrace is null || lastTrace.Value <= entry.At))
        {
            return true;
        }

        if (env.FileWriteTime(UpdatedMarkPath(g)) is { } updated && (lastTrace is null || lastTrace.Value <= updated))
        {
            return true; // 업데이트로 바뀐 파일의 범위를 뺐고 그 뒤 새 플레이가 아직 없음: 다음 플레이로 바뀐 파일을 다시 학습
        }

        if (lastTrace is not { } last)
        {
            return false;
        }

        return env.Now() - last >= TimeSpan.FromDays(RelearnAfterDays)
            || PlaysAfter(status, g.Name, last) >= RelearnAfterPlays;
    }

    private static int PlaysAfter(AutoStatus status, string game, DateTimeOffset last) =>
        status.Plays().TryGetValue(game, out IReadOnlyList<DateTimeOffset>? plays) ? plays.Count(at => at > last) : 0;

    private static DateTimeOffset? LastValidRunTime(GameSettings g, AutoEnv env, long minBytes)
    {
        string raw = RawTracePath(g);
        if (!env.FileExists(raw))
        {
            return null;
        }

        int last = LastRunNumber(g, env.FileExists);
        if (!env.FileExists(TraceWriter.RunPath(raw, 1)))
        {
            return env.FileWriteTime(raw); // 옛 형식은 원시 추적 기록 자체가 첫 유효 회차
        }

        for (int number = last; number >= 1; number--)
        {
            string path = TraceWriter.RunPath(raw, number);
            if (!env.FileExists(path))
            {
                continue;
            }

            if (number == 1 && env.FileExists(LegacyRun1Path(g)) || env.RunReadBytes(path) is not { } bytes || bytes >= minBytes)
            {
                return env.FileWriteTime(path);
            }
        }

        return null;
    }

    /// 병합 결과의 지문: 행 순서대로 (경로, 오프셋, 길이) 의 SHA-256 (소문자 hex). 블록 집합이나 순서가 바뀌면 달라지고 t_ms·cost 는 보지 않습니다. 읽을 수 없으면 null.
    public static string? TraceFingerprint(string path)
    {
        try
        {
            if (JsonRead.ReadFile(path) is not List<object?> rows)
            {
                return null;
            }

            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            foreach (object? row in rows)
            {
                TraceEvent e = TraceEvents.FromJson(row);
                sha.AppendData(System.Text.Encoding.UTF8.GetBytes($"{e.Path}\n{e.Offset}\n{e.Length}\n"));
            }

            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    /// 단계 색인이 없는 게임에 그것을 얻으려고 한 번 더 추적하는 최대 횟수 (저장되지 않은 run 도 시도로 셈).
    public const int MaxStageIndexTries = 2;

    /// 단계 색인을 얻으려는 추가 추적의 차례 (1..MaxStageIndexTries), 해당 없으면 0. 학습 진행 표시 (NextTrace) 에는 들어가지 않습니다. 추적이 꺼졌거나 금지된 게임, run 파일 여유가 없는 게임은 0.
    public static int StageTraceAttempt(GameSettings g, AutoSettings a, AutoEnv env)
    {
        string raw = RawTracePath(g);
        if (!a.Trace || LastRunNumber(g, env.FileExists) >= MaxRunFiles || !env.FileExists(raw) || env.FileExists(TraceStageIndex.IndexPath(raw)) || env.AutoTraceBlocker(g) is not null)
        {
            return 0;
        }

        int tried = env.StageIndexTries(raw);
        return tried < MaxStageIndexTries ? tried + 1 : 0;
    }

    public const int MaxIoSummaryTries = IoSummaryStore.MaxTried;

    /// 읽기 방식 집계가 있는 서로 다른 플레이 두 번을 모으기 위한 추가 추적 차례 (1..MaxIoSummaryTries), 해당 없으면 0.
    public static int IoSummaryAttempt(GameSettings g, AutoSettings a, AutoEnv env)
    {
        string raw = RawTracePath(g);
        if (!a.Trace || !a.IoSummaryEnabled || !env.FileExists(raw) || env.AutoTraceBlocker(g) is not null)
        {
            return 0;
        }

        if (ReadModeSessionCount(g, env) >= 2)
        {
            return 0;
        }

        int tried = env.IoSummaryTries(raw) ?? 0;
        return tried < MaxIoSummaryTries ? tried + 1 : 0;
    }

    /// 읽기 방식이 담긴 I/O 집계가 있는 서로 다른 플레이 수 (같은 세션의 재저장은 한 번).
    internal static int ReadModeSessionCount(GameSettings g, AutoEnv env)
    {
        string raw = RawTracePath(g);
        var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddReadModeSession(string sidecar, string pairedTrace, bool standalone)
        {
            IoSummary? summary = env.ReadIoSummary(sidecar, pairedTrace, standalone);
            if (summary is { HasReadModes: true, SessionId.Length: > 0 })
            {
                sessions.Add(summary.SessionId);
            }
        }

        string directSidecar = IoSummaryStore.RunPath(raw);
        if (env.FileExists(directSidecar))
        {
            AddReadModeSession(directSidecar, raw, standalone: false);
        }

        foreach (string standalone in IoSummaryStore.StandalonePaths(raw))
        {
            if (env.FileExists(standalone))
            {
                AddReadModeSession(standalone, raw, standalone: true);
            }
        }

        for (int number = 1; number <= MaxRunFiles; number++)
        {
            string run = TraceWriter.RunPath(raw, number);
            string sidecar = IoSummaryStore.RunPath(run);
            if (env.FileExists(run) && env.FileExists(sidecar))
            {
                AddReadModeSession(sidecar, run, standalone: false);
            }
        }

        return sessions.Count;
    }

    /// 로드 구간 목록이 이만큼의 시작 시각 있는 플레이로 만들어져야 로드 하나의 블록이 두 번 이상 겹쳐 점수가 매겨집니다 (한 플레이만으로는 점수가 전부 같음).
    public const int MinTimedPlays = 2;

    /// 목록 보강 추가 추적의 최대 횟수: 부족한 플레이는 MinTimedPlays 개이고, 한 번은 시작 시각이 기록되지 못한 플레이를 위한 여유입니다.
    public const int MaxLoadListTries = MinTimedPlays + 1;

    /// 로드 구간 목록이 만들어진 시작 시각 있는 플레이 수 (저장된 목록 파일의 값, 목록이 없으면 0). 게임 시작 경로라 큰 .io.json 을 다시 읽지 않습니다.
    private static int TimedPlays(GameSettings g, AutoEnv env) => env.LoadListTimedPlays(RawTracePath(g));

    /// 시작 시각이 있는 플레이가 MinTimedPlays 번 미만이라 로드 구간 목록이 빈약할 때 한 번 더 추적하는 차례 (1..MaxLoadListTries), 해당 없으면 0. I/O 집계를 남기지 않는 설정이면 집계가 안 생기므로 0.
    public static int LoadListAttempt(GameSettings g, AutoSettings a, AutoEnv env)
    {
        string raw = RawTracePath(g);
        if (!a.Trace || !a.IoSummaryEnabled || !env.FileExists(raw) || env.AutoTraceBlocker(g) is not null || TimedPlays(g, env) >= MinTimedPlays)
        {
            return 0;
        }

        int tried = env.LoadListTries(raw);
        return tried < MaxLoadListTries ? tried + 1 : 0;
    }

    /// 게임 시작 때 추적하지 않기로 한 이유를 한 줄로 (판정에 쓴 값들).
    public string NotNeededLine(GameSettings g)
    {
        AutoSettings auto = _settings().Auto;
        TraceNext next = NextTrace(g, auto, _env, _status, MinRunBytes);
        DateTimeOffset? last = LastValidRunTime(g, _env, MinRunBytes);
        int plays = last is { } at ? PlaysAfter(_status, g.Name, at) : 0;
        string raw = RawTracePath(g);
        string relearn = RelearnDue(g, _env, _status, MinRunBytes) ? "yes" : "no";
        string stage = _env.FileExists(TraceStageIndex.IndexPath(raw)) ? "yes" : "no";
        return $"auto trace not needed (valid {next.Valid}/limit {next.Limit}, relearn {relearn} (plays {plays}/{RelearnAfterPlays}), "
            + $"stage index {stage}, io summaries {ReadModeSessionCount(g, _env)}, load list from {TimedPlays(g, _env)} timed plays)";
    }

    private int IoSummaryAttemptForService(GameSettings g, AutoSettings a)
    {
        string raw = RawTracePath(g);
        lock (_lock)
        {
            if (_ioSummaryPersistenceFailed.Contains(raw))
            {
                return 0; // 시도 횟수를 디스크에 못 남긴 게임은 서비스가 실행 중인 동안 더 추적하지 않음
            }

            // 업데이트·회전이 디스크의 시도 횟수 파일을 지웠으면 (새 세대) 메모리 횟수도 같이 초기화
            int attempted = _ioSummaryAttempts.GetValueOrDefault(raw);
            if (_env.IoSummaryTries(raw) is { } onDisk)
            {
                attempted = Math.Min(attempted, onDisk); // 읽기에 실패했을 때 (null) 는 메모리 횟수를 낮추지 않음
            }

            _ioSummaryAttempts[raw] = attempted;
            if (attempted >= MaxIoSummaryTries)
            {
                return 0;
            }

            int next = IoSummaryAttempt(g, a, _env);
            return next == 0 ? 0 : Math.Max(next, attempted + 1);
        }
    }

    /// 끝난 뒤 변환 (게임 폴더 파일 배치 조회) 의 시간 예산: 넘으면 집계만 버리고 원시 기록 저장은 계속합니다.
    public TimeSpan IoScanBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// 이 게임의 다음 플레이를 추적할지 (게임 시작 판정과 Start 가 같은 NextTrace 를 씀).
    public bool WantsRun(GameSettings g)
    {
        AutoSettings auto = _settings().Auto;
        TraceNext next = NextTrace(g, auto, _env, _status, MinRunBytes);
        int stageAttempt = next.Wanted ? 0 : StageTraceAttempt(g, auto, _env);
        int ioSummaryAttempt = next.Wanted ? 0 : IoSummaryAttemptForService(g, auto);
        int loadListAttempt = next.Wanted ? 0 : LoadListAttempt(g, auto, _env);
        bool wanted = next.Wanted || stageAttempt > 0 || ioSummaryAttempt > 0 || loadListAttempt > 0;
        if (wanted)
        {
            lock (_lock)
            {
                _wantedStartReasons[g.Name] = TraceStartReason(g, auto, next, stageAttempt, ioSummaryAttempt, loadListAttempt);
            }
        }

        return wanted;
    }

    private string TraceStartReason(GameSettings game, AutoSettings auto, TraceNext next, int stageAttempt, int ioSummaryAttempt, int loadListAttempt)
    {
        if (next.Wanted)
        {
            if (RelearnDue(game, _env, _status, MinRunBytes))
            {
                return "relearn";
            }

            return next.Valid < auto.TraceRuns ? "configured trace run" : "new blocks after merge";
        }

        if (stageAttempt > 0)
        {
            return "stage index";
        }

        if (ioSummaryAttempt > 0)
        {
            return "I/O summary";
        }

        return loadListAttempt > 0 ? "load list" : "game start request";
    }

    // 직전 병합 (run lastRun) 이 더한 새 고유 블록 (MiB). 메타가 없거나 다른 병합의 것이거나 읽을 수 없으면 null.
    private static long? ReadMergeGainMib(GameSettings g, int lastRun)
    {
        try
        {
            string path = MergeMetaPath(g);
            return File.Exists(path) && JsonRead.ReadFile(path) is JObject o && o.TryGetValue("run", out object? r) && r is long run && run == lastRun
                && o.TryGetValue("new_mib", out object? n) && n is long mib ? mib : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    /// 가져온 프로필·합성 추적 기록 (plans\<이름>.boot.trace.json). 원시 추적 기록이 없을 때만 계획·예열의 입력이 되고, 첫 실행 기록은 막지 않습니다.
    public static string BootTracePath(GameSettings g) => Path.Combine(Path.GetDirectoryName(g.Plan) ?? string.Empty, g.Name + GameProfile.BootTraceSuffix);

    /// 계획·예열이 읽을 추적 기록: 원시가 있으면 원시, 없으면 boot, 둘 다 없으면 null.
    public static string? PlanTracePath(GameSettings g, Func<string, bool> exists) =>
        exists(RawTracePath(g)) ? RawTracePath(g) : exists(BootTracePath(g)) ? BootTracePath(g) : null;

    /// 옛 경로 (배치 계획·재계획·예열) 가 쓰는 추적 기록 경로: Easy Anti-Cheat·BattlEye 증거가 있는 게임은 자동 추적이 만든 원시 추적 기록을 쓰지 않고 가져온 boot 추적 기록만 봅니다.
    public static string? PlanTracePath(GameSettings g, AutoEnv env) =>
        env.IsAutoTraceScopedKind(g) ? env.FileExists(BootTracePath(g)) ? BootTracePath(g) : null : PlanTracePath(g, env.FileExists);

    /// boot 추적 기록 파일의 "source" 표시 (프리페치 기록으로 만든 것이면 "prefetch", 가져온 프로필 등 표시가 없으면 null). 읽을 수 없으면 null.
    public static string? TraceSourceOf(string path)
    {
        try
        {
            return JsonRead.ReadFile(path) is JObject o && o.TryGetValue("source", out object? v) ? v as string : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    /// 부트스트랩 S2: 기록 없는 게임의 boot 추적 기록을 Windows 프리페치 기록 (.pf) 으로 만듭니다. 만든 범위 수, 못 만들면 0.
    /// 프리페처가 꺼져 있거나 맞는 기록이 없거나, 원시·boot 추적 기록이 이미 있으면 (공유 프로필 S1 이 먼저) 0. 쓸 때도 이미 있으면 덮지 않습니다.
    public static int BootFromPrefetch(GameSettings g, Func<bool>? prefetcherOn = null, string? prefetchDir = null, IReadOnlyDictionary<uint, string>? letters = null)
    {
        string boot = BootTracePath(g);
        if (File.Exists(RawTracePath(g)) || File.Exists(boot) || !(prefetcherOn ?? SystemProbes.PrefetcherOn)()
            || PrefetchFiles.BootTrace(g.ExeNames, g.OriginRoot, prefetchDir, letters) is not { Count: > 0 } events)
        {
            return 0;
        }

        string temp = $"{boot}.{Guid.NewGuid():N}.tmp"; // 고유 이름: 동시에 만드는 쪽끼리 임시 파일을 공유하지 않음
        try
        {
            File.WriteAllBytes(temp, PrefetchFiles.BootTraceBytes(events));
            File.Move(temp, boot, false); // 그 사이 다른 쪽이 boot 를 만들었으면 IOException
            return events.Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException)
            {
                // 정리도 못 하면 남겨 둠
            }

            return 0;
        }
    }

    // 자동 디스크 추적은 전용 기능 판정을 씁니다. 다른 기능의 공통 추적 기록 판정은 바꾸지 않습니다.
    private string? TraceBlocker(GameSettings g) => _env.AutoTraceBlocker(g);

    // ETW 는 시스템 전체 세션이므로, 허용되지 않은 등록 게임이 하나라도 실행 중이면 열지 않습니다. 프로세스 목록이 끝까지 열거되지 않아 없다고 확인하지 못해도 실행 중으로 봅니다.
    // includeStartNotices: 세션을 연 뒤에는 감시기가 알린 시작도 함께 봐서, 점검 사이에 실행됐다가 종료된 게임도 놓치지 않음.
    // tick: 같은 주기에 이미 찍은 프로세스 표본 (끝까지 읽은 목록이라 완전함). 없으면 새로 조회함: 세션을 열 때와 게시 직전의 판정은 항상 새로 봄.
    private string? BlockingConcurrentGame(bool includeStartNotices = false, ProcessSample? tick = null)
    {
        try
        {
            HashSet<string> noticed;
            lock (_lock)
            {
                noticed = includeStartNotices ? new HashSet<string>(_startedSinceOpen, StringComparer.OrdinalIgnoreCase) : [];
            }

            (IReadOnlySet<string> Names, bool Complete)? snapshot = tick is null ? _env.ProcessNamesChecked?.Invoke() : (tick.Names, true);
            foreach (GameSettings game in _settings().Games)
            {
                bool? running = snapshot is { } taken
                    ? game.ExeNames.Any(taken.Names.Contains) ? true : taken.Complete ? false : null
                    : _env.AnyRunning(game.ExeNames);
                bool started = game.ExeNames.Any(noticed.Contains);
                if (running == false && !started)
                {
                    continue;
                }

                if (TraceBlocker(game) is { } kind)
                {
                    return running is null && !started ? $"{game.Name} ({kind}, process list incomplete)" : $"{game.Name} ({kind})";
                }
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            return $"unknown (process check failed: {e.GetType().Name})";
        }

        return null;
    }

    /// 디스크 진단 세션의 시작·수집·게시 때 쓰는 기존 자동 추적 관문.
    private string? DiskReadLogRefusal(GameSettings game, bool includeStartNotices = false, bool collecting = true, ProcessSample? tick = null)
    {
        AsterSettings all = _settings();
        GameSettings? registered = all.Games.FirstOrDefault(x => string.Equals(x.Name, game.Name, StringComparison.OrdinalIgnoreCase));
        if (registered is null)
        {
            return "game is no longer registered";
        }

        GameSettings latest = registered;
        if (!all.Auto.Enabled || !all.Auto.Trace || !all.Auto.IoSummaryEnabled)
        {
            return "automatic disk tracing is disabled";
        }

        if (!GamePolicy.AllowsTracking(latest))
        {
            return latest.Paused ? "game is paused" : $"game policy: {GamePolicy.ModeName(latest.Mode)}";
        }

        if (TraceBlocker(latest) is { } cheat)
        {
            return $"anti-cheat: {cheat}";
        }

        if (collecting && BlockingConcurrentGame(includeStartNotices, tick) is { } blockedGame) // 수집이 멈춘 뒤에 실행된 게임은 이미 끝난 기록을 버릴 사유가 아님
        {
            return $"a blocked game is running: {blockedGame}";
        }

        return _env.Capabilities(latest.OriginRoot).PrewarmRefusal;
    }

    private string? CurrentDiagnosticBlocker(Run run, ProcessSample? tick = null)
    {
        if (run.StickyDiscardReason is not null)
        {
            return run.StickyDiscardReason;
        }

        string? refusal = DiskReadLogRefusal(run.Game, collecting: CollectionActive(run), tick: tick);
        if (refusal is not null)
        {
            run.StickyDiscardReason ??= refusal;
            return run.StickyDiscardReason;
        }

        return run.StickyDiscardReason;
    }

    private bool AnyRegisteredGameRunning(ProcessSample? tick = null)
    {
        string[] exes = [.. _settings().Games.SelectMany(game => game.ExeNames).Distinct(StringComparer.OrdinalIgnoreCase)];
        return AnyRunning(exes, tick);
    }

    // 같은 주기의 프로세스 표본이 있으면 그것으로, 없으면 새로 조회해 실행 중인지 봅니다.
    private bool AnyRunning(IReadOnlyCollection<string> exes, ProcessSample? tick) => tick?.AnyRunning(exes) ?? _env.AnyRunning(exes);

    // 한 주기의 프로세스 표본 (프로세스를 열지 않는 시스템 조회 한 번). 못 읽으면 null 이고 각 판정이 개별 조회로 대신함.
    private ProcessSample? TakeProcessSample()
    {
        try
        {
            return _env.SampleProcesses?.Invoke() is { } processes ? new ProcessSample(processes) : null;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            return null;
        }
    }

    private void CancelIoScanForGameStart()
    {
        lock (_lock)
        {
            if (_ioScanSource is { } scan)
            {
                _ioScanGameStarted = true;
                scan.Cancel();
            }
        }
    }

    private bool GameRunningOnDisk(GameSettings game) =>
        _env.GameRunningOnDisk?.Invoke(PlanFile.SplitDrive(game.OriginRoot).ToUpperInvariant()) == true;

    // 수집이 아직 끝나지 않았는가: 세션이 열려 있고 게임 종료 시각이 정해지지 않았음.
    // 수집이 끝난 뒤 (게임 종료 시각 이후) 에 실행된 금지 게임은 이미 끝난 기록을 버릴 사유가 아닙니다. 종료 시각 뒤의 이벤트는 수집 결과에서 이미 잘렸고 (StopObservationAt),
    // 그 사이에 열려 있던 세션도 그 게임의 이벤트를 저장하지 않습니다.
    private static bool CollectionActive(Run run) => run.Session is not null && run.PlayEndTick is null;

    /// 감시기가 알린 프로세스 시작 (게임 실행 파일이든 아니든 모두). 열려 있는 세션이 있으면 다음 점검에서 금지 게임의 시작인지 봅니다.
    public void NoteProcessStart(string exe)
    {
        lock (_lock)
        {
            if (_startedSinceOpen.Count < 256)
            {
                _ = _startedSinceOpen.Add(exe);
            }

            foreach (Run run in _diagnosticRuns)
            {
                if (!CollectionActive(run))
                {
                    continue; // 수집이 끝난 뒤 시작한 게임은 보류 기록을 버릴 사유가 아님
                }

                GameSettings? blocked = _settings().Games.FirstOrDefault(game => game.ExeNames.Contains(exe, StringComparer.OrdinalIgnoreCase)
                    && TraceBlocker(game) is not null);
                if (blocked is not null)
                {
                    run.StickyDiscardReason ??= $"a blocked game started: {blocked.Name}";
                }
            }

            if (_ioScanSource is { } scan && _settings().Games.Any(game => game.ExeNames.Contains(exe, StringComparer.OrdinalIgnoreCase)))
            {
                _ioScanGameStarted = true;
                scan.Cancel();
            }
        }
    }

    // 저장 직전의 최신 판정: 설정을 다시 읽은 게임 항목으로 봅니다 (없으면 세션을 연 때의 항목).
    private string? PublishBlocker(Run run) =>
        TraceBlocker(_settings().Games.FirstOrDefault(x => string.Equals(x.Name, run.Game.Name, StringComparison.OrdinalIgnoreCase)) ?? run.Game);

    private int ExistingRunFiles(GameSettings g)
    {
        string raw = RawTracePath(g);
        return Enumerable.Range(1, MaxRunFiles).Count(number => _env.FileExists(TraceWriter.RunPath(raw, number)));
    }

    private void CloseAndDiscard(Run run, string? diskReadLogReason = null)
    {
        bool stopped = run.Session is null;
        try
        {
            if (run.DiskReadLogOnly)
            {
                run.Ring?.MarkDiscarded();
                DiscardPerReadLog(run);
            }

            if (!stopped && run.Session is not null)
            {
                _ = StopSession(run);
                stopped = run.Session is null;
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"{run.Game.Name}: ETW session stop was not confirmed while discarding ({e.GetType().Name})");
            lock (_lock)
            {
                _stopCleanupFailed = true;
            }
        }

        if (!stopped)
        {
            return;
        }

        run.Learn?.Dispose();
        DiscardDiskReadArtifacts(run);
        lock (_lock)
        {
            if (ReferenceEquals(_run, run))
            {
                _run = null;
            }
            _diagnosticRuns.Remove(run);
        }

        LoadPhasePlans.ForgetRows(run.Game);

        run.SlotReleased.TrySetResult(true);
        run.Finished.TrySetResult(true);
        if (run.DiskReadLogOnly && diskReadLogReason is not null)
        {
            LogDiskReadLogResult(run, $"discarded ({diskReadLogReason})");
        }
    }

    private void DiscardDiskReadArtifacts(Run run)
    {
        LongFrameLog.DiscardPending(run.PlaySession);
        if (!run.DiskReadLogOnly || _env.SeriesDirectory is not { } directory)
        {
            return;
        }

        foreach (string path in new[]
        {
            PerReadDiskReadLogStore.StagePath(directory, run.PlaySession),
            PlayDiskIoFile.StagePath(directory, run.PlaySession),
            LongFrameLog.StagePath(directory, run.PlaySession),
            FileEventLogStore.StagePath(directory, run.PlaySession),
        })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"{run.Game.Name}: discarded disk read log file not removed ({e.GetType().Name})");
            }
        }
    }

    // 게임별 정책이 추적 (ETW 세션·학습) 을 막는가: 끄거나 일시 중지한 게임. 설정을 다시 읽은 최신 항목으로 봅니다.
    private bool PolicyBlocksTracking(GameSettings g, out GameSettings latest)
    {
        latest = _settings().Games.FirstOrDefault(x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase)) ?? g;
        return !GamePolicy.AllowsTracking(latest);
    }

    public void Start(GameSettings g) => _ = Start(g, out _);

    /// 원시 추적 기록이 필요 없는 허용 플레이에 디스크 완료만 수집합니다. 이 세션은 원시 추적 기록과 같은 커널 슬롯을 씁니다.
    public bool StartDiskReadLog(GameSettings g, out Task? previousFinish)
    {
        previousFinish = null;
        LoadPhasePlans.ForgetRows(g);
        string? refusal = DiskReadLogRefusal(g);
        if (refusal is not null)
        {
            _log.Info($"{g.Name}: disk read log skipped ({refusal})");
            return false;
        }

        CancelIoScanForGameStart();
        lock (_lock)
        {
            if (_shutdown)
            {
                _log.Info($"{g.Name}: disk read log skipped (service is shutting down)");
                return false;
            }

            if (_stopCleanupFailed)
            {
                _log.Warn($"{g.Name}: disk read log skipped (a previous ETW session could not be confirmed stopped)");
                return false;
            }

            if (_run is { } running)
            {
                if (running.DiskReadLogOnly && running.EndRequested)
                {
                    previousFinish = running.SlotReleased.Task;
                }
                else
                {
                    _log.Info($"{g.Name}: disk read log skipped (ETW slot is in use by {running.Game.Name})");
                }

                return false;
            }

            if (_rawStartReservation is not null)
            {
                _log.Info($"{g.Name}: disk read log skipped (a raw trace start is reserved for {_rawStartReservation})");
                return false;
            }

            if (_stopped.Any(r => !r.DiskReadLogOnly && string.Equals(r.Game.Name, g.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _log.Info($"{g.Name}: disk read log skipped (raw trace save is still using the ETW slot)");
                return false;
            }

            _startedSinceOpen.Clear();
            refusal = DiskReadLogRefusal(g, includeStartNotices: true);
            if (refusal is not null)
            {
                _log.Info($"{g.Name}: disk read log skipped ({refusal})");
                return false;
            }

            PlayIdentity? identity = _env.PlayIdentityOf?.Invoke(g.Name);
            if (_env.GameDiskNumbers?.Invoke(g.AllowedRoots) is not { Count: > 0 })
            {
                _log.Info($"{g.Name}: disk read log skipped (physical game disk is unknown)");
                return false;
            }

            DateTimeOffset sessionStartedAt = _env.Now();
            PlayOrigin origin = identity?.Origin ?? _env.PlayOriginOf?.Invoke(g.Name)
                ?? new PlayOrigin(sessionStartedAt.ToUniversalTime(), System.Diagnostics.Stopwatch.GetTimestamp());
            identity ??= new PlayIdentity(Guid.NewGuid().ToString("N"), origin, PlaySeriesFile.StemFor(g.Name, origin.StartedAtUtc));
            DiskRequestRing? ring = _env.DiskRequests?.Open(identity.SessionId, diskReadLogOnly: true);
            try
            {
                var exits = new GameExitTracker(_env.Now);
                exits.ObserveStarted(g);
                var run = new Run(g, _env.StartTrace(g.ExeNames, null, g.AllowedRoots, ring, true), sessionStartedAt,
                    exits, origin with { StartedAtUtc = origin.StartedAtUtc.ToUniversalTime() }, identity)
                {
                    Ring = ring,
                    Ticks = _env.Ticks,
                    ReleaseRing = r => _env.DiskRequests?.Release(identity.SessionId, r),
                    IoSummaryEnabled = true,
                    DiskReadLogOnly = true,
                    RawEnded = true,
                    InitialWindowEnded = true,
                };
                _run = run;
                _diagnosticRuns.Add(run);

                refusal = DiskReadLogRefusal(g, includeStartNotices: true);
                if (refusal is not null)
                {
                    CloseAndDiscard(run, $"start gate: {refusal}");
                    return false;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (ring is not null)
                {
                    _env.DiskRequests?.Release(identity.SessionId, ring);
                }

                _log.Error($"{g.Name}: disk read log could not start", e);
                return false;
            }
        }

        _log.Info($"{g.Name}: disk read log session started (no raw trace this play)");
        return true;
    }

    // 저장 마무리 중인 실행만 완료 신호를 돌려줘 시작 작업이 한 번 재시도하게 함.
    // wantedAtGameStart: 게임 시작 때 이미 "추적할 차례"로 판정했고 직전 저장을 기다린 재시도이면 true (그 사이 저장으로 NextTrace 가 바뀌어도 다시 거르지 않음).
    public bool Start(GameSettings g, out Task? previousFinish, bool wantedAtGameStart = false)
    {
        previousFinish = null;
        LoadPhasePlans.ForgetRows(g);
        CancelIoScanForGameStart();
        if (PolicyBlocksTracking(g, out GameSettings latest))
        {
            bool first;
            lock (_lock)
            {
                first = _policyLogged.Add(g.Name);
            }

            if (first)
            {
                _log.Info($"{g.Name}: trace skipped (game policy: {(latest.Paused ? "paused" : GamePolicy.ModeName(latest.Mode))})");
            }

            return false;
        }

        lock (_lock)
        {
            _ = _policyLogged.Remove(g.Name);
        }

        _env.RefreshAutoTraceVerdict(g); // 게임이 뜰 때마다 안티치트 탐지를 새로 함: 같은 경로에 나중에 설치된 것도 세션을 열기 전에 반영 (탐지가 끝나기 전에는 열지 않음)
        if (TraceBlocker(g) is { } cheat)
        {
            bool first;
            lock (_lock)
            {
                first = _cheatLogged.Add(g.Name);
            }

            if (first)
            {
                _log.Info($"{g.Name}: trace skipped (anti-cheat: {cheat})");
            }

            return false;
        }

        lock (_lock)
        {
            if (_shutdown)
            {
                _log.Info($"{g.Name}: trace start skipped (service is shutting down)");
                return false;
            }
        }

        if (BlockingConcurrentGame() is { } blockedGame)
        {
            _log.Info($"{g.Name}: trace skipped (a blocked game is running: {blockedGame})");
            return false;
        }

        string? refused;
        ReadAhead? learn = null;
        DiskRequestRing? ring = null;
        string? ringKey = null;
        int done; // 이미 모은 유효 플레이 수
        bool firstRun; // 원시 추적 기록이 아직 없는 첫 기록 (아니면 병합용 추가 기록: 상태·선행 읽기를 건드리지 않음). 유효 회차가 0 이어도 run1 이 있으면 추가 기록
        TraceNext next;
        int stageAttempt; // 단계 색인만을 위한 추가 추적의 차례 (아니면 0)
        int ioSummaryAttempt; // 물리 읽기 집계를 위한 추가 추적의 차례 (아니면 0)
        int loadListAttempt; // 로드 구간 목록 보강을 위한 추가 추적의 차례 (아니면 0)
        int runNumber = 0;
        string startReason = "game start request";
        string startPath = "game start";
        lock (_lock)
        {
            if (_shutdown)
            {
                _log.Info($"{g.Name}: trace start skipped (service is shutting down)");
                return false;
            }

            if (_stopCleanupFailed)
            {
                _log.Warn($"{g.Name}: trace start skipped (a previous ETW session could not be confirmed stopped)");
                return false;
            }

            AutoSettings auto = _settings().Auto;
            next = NextTrace(g, auto, _env, _status, MinRunBytes);
            done = next.Valid;
            stageAttempt = next.Wanted ? 0 : StageTraceAttempt(g, auto, _env);
            ioSummaryAttempt = next.Wanted ? 0 : IoSummaryAttemptForService(g, auto);
            loadListAttempt = next.Wanted ? 0 : LoadListAttempt(g, auto, _env);
            firstRun = !_env.FileExists(RawTracePath(g));
            startReason = _wantedStartReasons.GetValueOrDefault(g.Name)
                ?? TraceStartReason(g, auto, next, stageAttempt, ioSummaryAttempt, loadListAttempt);
            startPath = _pendingStartPaths.GetValueOrDefault(g.Name)
                ?? (wantedAtGameStart ? "retry after previous session" : "game start");
            if (_run is { } running)
            {
                if (running.DiskReadLogOnly && !running.Finishing)
                {
                    if (!string.Equals(running.Game.Name, g.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        _log.Info($"{g.Name}: raw trace skipped for this play (disk diagnostic is active for {running.Game.Name})");
                        return false;
                    }

                    if (GamePolicy.IsInterventionFree(g, auto))
                    {
                        _log.Info($"{g.Name}: raw trace skipped for this play (the game has no service intervention, the disk read log continues to the end of the play)");
                        return false;
                    }

                    _rawStartReservation = g.Name;
                    _pendingStartPaths[g.Name] = "disk read log handoff";
                    running.DiskHandoffRequested = true;
                    running.RawWhy = "raw trace requested";
                    long cutoffTick = System.Diagnostics.Stopwatch.GetTimestamp();
                    running.Ring?.Close(cutoffTick, "raw trace handoff");
                    running.Session?.StopObservationAt(_env.Now().ToUniversalTime(), cutoffTick, "raw trace handoff");
                    running.RequestEnd();
                    previousFinish = running.SlotReleased.Task;
                    _log.Info($"{running.Game.Name}: disk read log handed off to a raw trace");
                }
                else if (running.Finishing || running.EndRequested)
                {
                    _pendingStartPaths[g.Name] = "wait for previous trace save";
                    previousFinish = running.Finished.Task;
                }

                return false;
            }

            if (_rawStartReservation is { } reserved && !string.Equals(reserved, g.Name, StringComparison.OrdinalIgnoreCase))
            {
                _log.Info($"{g.Name}: trace start skipped (raw trace start is reserved for {reserved})");
                return false;
            }

            if (_stopCleanupFailed || !wantedAtGameStart && !next.Wanted && stageAttempt == 0 && ioSummaryAttempt == 0 && loadListAttempt == 0)
            {
                return false;
            }

            Run? stopped = _stopped.FirstOrDefault(r => !r.DiskReadLogOnly && string.Equals(r.Game.Name, g.Name, StringComparison.OrdinalIgnoreCase));
            if (stopped is not null)
            {
                if (stopped.Saving)
                {
                    previousFinish = stopped.SaveFinished.Task;
                }

                return false;
            }

            _startedSinceOpen.Clear(); // 이 확인부터 감시기가 알린 시작을 모음
            string? blockedAtOpen = BlockingConcurrentGame();
            refused = blockedAtOpen is null
                ? _env.Capabilities(g.OriginRoot).PrewarmRefusal
                : $"a blocked game is running: {blockedAtOpen}";
            if (refused is null)
            {
                try
                {
                    bool compactAtPublish = LastRunNumber(g, _env.FileExists) >= MaxRunFiles;
                    if (compactAtPublish)
                    {
                        // 가장 오래된 회차는 새 회차를 게시할 때 지움: 열기 전에 지우면 금지 게임이 실행되는 등으로 새 회차를 버릴 때 기록만 잃음
                        done = Math.Max(0, RunCount(g, _env.FileExists, _env.RunReadBytes, MinRunBytes) - 1);
                        AutoSettings current = _settings().Auto;
                        int configuredLimit = Math.Max(current.TraceRuns, current.TraceRunsMax);
                        next = next with { Valid = done, Limit = Math.Max(configuredLimit, done + 1) };
                    }

                    LearnSettings ls = _settings().Auto.Learn;
                    learn = !_recordOnly && _env.TraceBlocker(g) is null && ls.Enabled && firstRun && GamePolicy.AllowsPrewarm(latest)
                        ? AutoLearn.Create(g, ls, _env.PhysicalRamBytes(), _learn)
                        : null; // 별도 허용 경로에서는 기록만 하고 게임 중 선행 읽기는 시작하지 않음
                    var exits = new GameExitTracker(_env.Now);
                    exits.ObserveStarted(g);
                    DateTimeOffset traceStartedAt = _env.Now();
                    PlayIdentity? identity = _env.PlayIdentityOf?.Invoke(g.Name);
                    PlayOrigin playOrigin = identity?.Origin ?? _env.PlayOriginOf?.Invoke(g.Name)
                        ?? new PlayOrigin(traceStartedAt.ToUniversalTime(), System.Diagnostics.Stopwatch.GetTimestamp());
                    identity ??= new PlayIdentity(Guid.NewGuid().ToString("N"), playOrigin, PlaySeriesFile.StemFor(g.Name, playOrigin.StartedAtUtc));
                    ringKey = identity.SessionId;
                    ring = auto.IoSummaryEnabled ? _env.DiskRequests?.Open(ringKey) : null;
                    Run opened = new(g, _env.StartTrace(g.ExeNames, learn is null ? null : AutoLearn.Listener(learn), auto.IoSummaryEnabled ? g.AllowedRoots : null, ring, false),
                        traceStartedAt, exits, playOrigin, identity)
                    {
                        Ring = ring,
                        Ticks = _env.Ticks,
                        ReleaseRing = r => _env.DiskRequests?.Release(ringKey, r),
                        Learn = learn,
                        Number = compactAtPublish ? ExistingRunFiles(g) : LastRunNumber(g, _env.FileExists) + 1, // 게시할 때 가장 오래된 회차가 빠지면 남는 회차 수가 곧 이 회차의 번호
                        CompactBeforePublish = compactAtPublish,
                        RawWrittenAtStart = _env.FileWriteTime(RawTracePath(g)),
                        IoSummaryEnabled = auto.IoSummaryEnabled,
                    }; // 번호는 유효 회차 수가 아니라 있는 run 파일 기준 (덮어쓰기 금지)
                    _run = opened;
                    _rawStartReservation = null;
                    _ = _wantedStartReasons.Remove(g.Name);
                    _ = _pendingStartPaths.Remove(g.Name);
                    if (BlockingConcurrentGame(includeStartNotices: true) is { } blockedDuringOpen)
                    {
                        CloseAndDiscard(opened);
                        _log.Info($"{g.Name}: trace session closed (a blocked game started: {blockedDuringOpen})");
                        return false;
                    }

                    runNumber = opened.Number;
                    opened.Session?.NoteTriggerStart(); // Start 는 등록 실행 파일의 시작을 감지한 직후에만 불림 (게임 시작·재실행 대기 뒤 재시도)
                    learn?.Start();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    learn?.Dispose();
                    if (ring is not null)
                    {
                        _env.DiskRequests?.Release(ringKey ?? g.Name, ring); // 시작이 실패했으면 열어 둔 요청 링 버퍼도 해제함
                    }

                    _log.Error($"{g.Name}: auto trace could not start", e);
                    if (firstRun)
                    {
                        _status.Set(g.Name, g.Source, null, AutoStage.Failed, "trace session failed to start");
                    }

                    return false;
                }
            }
        }

        if (refused is not null)
        {
            if (firstRun && _status.Set(g.Name, g.Source, null, AutoStage.Skipped, refused))
            {
                _log.Info($"{g.Name}: auto trace and relocation skipped ({refused})"); // 같은 이유면 매번 남기지 않음
            }

            return false;
        }

        if (stageAttempt > 0 || ioSummaryAttempt > 0 || loadListAttempt > 0)
        {
            if (stageAttempt > 0)
            {
                try
                {
                    TraceStageIndex.WriteTried(RawTracePath(g), stageAttempt); // 저장되지 않는 run 도 시도로 셈 (서비스를 다시 시작해도 유지)
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"{g.Name}: stage index attempt not recorded ({e.GetType().Name})");
                }
            }

            if (ioSummaryAttempt > 0)
            {
                try
                {
                    _env.WriteIoSummaryTries(RawTracePath(g), ioSummaryAttempt);
                    lock (_lock)
                    {
                        string raw = RawTracePath(g);
                        _ioSummaryAttempts[raw] = Math.Max(_ioSummaryAttempts.GetValueOrDefault(raw), ioSummaryAttempt);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    lock (_lock)
                    {
                        string raw = RawTracePath(g);
                        _ioSummaryAttempts[raw] = Math.Max(_ioSummaryAttempts.GetValueOrDefault(raw), ioSummaryAttempt);
                        _ioSummaryPersistenceFailed.Add(raw);
                    }

                    _log.Warn($"{g.Name}: I/O summary attempt not recorded ({e.GetType().Name})");
                }
            }

            if (loadListAttempt > 0)
            {
                try
                {
                    LoadRefillStore.WriteTried(RawTracePath(g), loadListAttempt); // 저장되지 않는 run 도 시도로 셈 (서비스를 다시 시작해도 유지)
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"{g.Name}: load list attempt not recorded ({e.GetType().Name})");
                }
            }

            var purposes = new List<string>();
            if (stageAttempt > 0)
            {
                purposes.Add($"stage index, attempt {stageAttempt}/{MaxStageIndexTries}");
            }

            if (ioSummaryAttempt > 0)
            {
                purposes.Add($"I/O summary, attempt {ioSummaryAttempt}/{MaxIoSummaryTries}");
            }

            if (loadListAttempt > 0)
            {
                purposes.Add($"load list, attempt {loadListAttempt}/{MaxLoadListTries}");
            }

            string purpose = string.Join(" and ", purposes);
            _log.Info($"{g.Name}: auto trace started (run {runNumber} for {purpose}) (path: {startPath}; reason: {startReason})");
            return true;
        }

        if (!firstRun)
        {
            _log.Info($"{g.Name}: auto trace started (run {done + 1}/{next.Limit}" + (next.Coverage is { } cov && done >= _settings().Auto.TraceRuns ? $", coverage {cov}%" : string.Empty) + $") (path: {startPath}; reason: {startReason})");
            return true;
        }

        _status.Set(g.Name, g.Source, null, learn is null ? AutoStage.Tracing : AutoStage.Learning, learn is null ? null : AutoLearn.Detail(learn.Stats));
        _log.Info($"{g.Name}: auto trace started" + (learn is null ? string.Empty : " (learning: read ahead while the game runs)") + $" (path: {startPath}; reason: {startReason})");
        return true;
    }

    /// 1 초마다 부릅니다. 끝내야 하면 세션을 멈추고 추적 기록을 씁니다.
    public void Step()
    {
        DiscardBlockedDiskReadLogs();
        FinishStopped(false);
        BuildDeferredIoSummaries();
        Run? run;
        bool deferredWork;
        lock (_lock)
        {
            run = _run;
            deferredWork = _derivedDeferred.Count + _perReadDeferred.Count + _writtenSizesDeferred.Count + _journalDeferred.Count > 0 || Volatile.Read(ref _shadowFlushTicks) > 0;
        }

        ProcessSample? tick = run is null && !deferredWork ? null : TakeProcessSample(); // 열린 기록이나 미룬 작업이 있는 주기는 금지 게임 확인·읽기 누계·종료 여부·미룬 작업 판정이 표본 하나를 나눠 씀
        BuildDeferredDerived(tick);
        BuildDeferredPerReadLogs(tick);
        TryStartWrittenSizeWorker(tick);
        BuildDeferredJournalFills(tick);
        if (Volatile.Read(ref _shadowFlushTicks) > 0 && !AnyRegisteredGameRunning(tick)) // 계산만 하는 계획을 예약한 뒤에만 (끝난 결과를 상태 파일로 옮기는 일이라 게임 중에는 미룸)
        {
            _shadow.Flush();
            _ = Interlocked.Decrement(ref _shadowFlushTicks);
        }

        if (run is null)
        {
            return;
        }

        if (BlockingConcurrentGame(includeStartNotices: true, tick) is { } blockedGame && !(run.DiskReadLogOnly && run.PlayEndTick is not null)) // 게임 종료 시각이 정해진 진단 기록은 수집이 끝났으므로 버리지 않고 아래에서 저장 단계로 넘김
        {
            if (run.DiskReadLogOnly)
            {
                CloseAndDiscard(run, $"a blocked game is running: {blockedGame}");
                return;
            }

            if (run.RawEnded && run.IoSummaryEnabled && run.Session is not null)
            {
                // 겹치기 전에 이미 확정된 원시 기록은 지키고, 겹친 구간을 본 디스크 요약·쓰기 기록만 버림
                run.IoObservationDiscarded = true;
                _log.Info($"{run.Game.Name}: disk observation discarded (a blocked game is running: {blockedGame}); the raw trace recorded before it is kept");
                Finish(run, run.RawWhy ?? "blocked game started", defer: true);
                return;
            }

            CloseAndDiscard(run);
            _log.Info($"{run.Game.Name}: trace stopped and discarded (a blocked game is running: {blockedGame})");
            return;
        }

        if (run.EndRequested)
        {
            bool deferDiagnostic = run.DiskReadLogOnly
                && (!run.PlayIdentityFinalized || StillRunning(run.Game) || AnyRegisteredGameRunning() || SameDriveGameRunning(run));
            Finish(run, run.RawWhy ?? GameExited, defer: deferDiagnostic);
            return;
        }

        if (_settings().Games.FirstOrDefault(x => string.Equals(x.Name, run.Game.Name, StringComparison.OrdinalIgnoreCase)) is { } latest && TraceBlocker(latest) is { } cheat)
        {
            CloseAndDiscard(run, run.DiskReadLogOnly ? $"anti-cheat: {cheat}" : null); // 설정이 바뀌어 지금은 금지된 게임: 기록은 버리고 세션을 닫음
            DiscardPerReadLog(run);
            if (!run.DiskReadLogOnly)
            {
                _log.Info($"{run.Game.Name}: trace stopped (anti-cheat: {cheat})");
            }
            return;
        }

        if (PolicyBlocksTracking(run.Game, out GameSettings paused))
        {
            if (run.DiskReadLogOnly)
            {
                CloseAndDiscard(run, $"game policy: {(paused.Paused ? "paused" : GamePolicy.ModeName(paused.Mode))}");
                return;
            }

            _log.Info($"{run.Game.Name}: trace stopped (game policy: {(paused.Paused ? "paused" : GamePolicy.ModeName(paused.Mode))})");
            Finish(run, "game policy", defer: true); // 읽은 만큼은 게임이 끝난 뒤 저장 (기존 시간·읽기량 상한과 같은 안전한 중단 지점)
            return;
        }

        if (run.DiskReadLogOnly)
        {
            if (CurrentDiagnosticBlocker(run, tick) is { } refusal)
            {
                CloseAndDiscard(run, refusal);
                return;
            }

            if (ExitGraceElapsed(run, AnyRunning(run.Game.ExeNames, tick)))
            {
                Finish(run, GameExited, defer: !run.PlayIdentityFinalized);
            }

            return;
        }

        AsterSettings all = _settings();
        AutoSettings a = all.Auto;
        if (!run.RawEnded)
        {
            IReadOnlyList<(int Pid, long ReadBytes)>? procs;
            try
            {
                procs = tick is null ? _env.GameProcesses(run.Game.ExeNames) : tick.ReadCounters(run.Game.ExeNames);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                procs = null;
            }

            if (procs is null)
            {
                // 표본 한 번의 실패로 기록을 끝내지 않음: 마지막 유효 누계를 그대로 쓰고, 연속 실패가 횟수나 시간을 넘으면 그때 읽기 상한에 닿은 것으로 취급. 프로세스를 여는 대체 경로는 없음
                DateTimeOffset failedAt = _env.Now();
                run.SampleFailures++;
                run.FirstSampleFailureAt ??= failedAt;
                if (run.SampleFailures == 1)
                {
                    _log.Warn($"{run.Game.Name}: process I/O snapshot unavailable; keeping the last totals and retrying (no process is opened)");
                }

                if (run.SampleFailures >= MaxSampleFailures || failedAt - run.FirstSampleFailureAt.Value >= MaxSampleFailureSpan)
                {
                    run.Read = (long)ReadCapMib(run, _settings()) << 20;
                    _log.Warn($"{run.Game.Name}: process I/O snapshot kept failing ({run.SampleFailures} samples); applying the read cap without opening a process");
                    EndRawCapture(run, "read cap (process I/O snapshot unavailable)");
                    return;
                }
            }
            else
            {
                run.SampleFailures = 0;
                run.FirstSampleFailureAt = null;
                foreach ((int pid, long bytes) in procs)
                {
                    // 첫 표본의 프로세스는 지금 값이 기준, 그 뒤에 나타난 프로세스는 세션이 열린 뒤에 시작했으므로 0 이 기준
                    long before = run.Last.TryGetValue(pid, out long last) ? last : run.Primed ? 0 : bytes;
                    if (run.Collecting)
                    {
                        run.Read += Math.Max(0, bytes - before); // 표본 사이에 조회가 실패했으면 다음 누계가 지난 읽기량까지 함께 포함
                    }

                    run.Last[pid] = bytes;
                }

                run.Primed = true;
            }
        }
        if (run.Learn is { } learn && !run.LearningEnded && _env.Now() - run.LastStatusAt >= AutoLearn.StatusEvery)
        {
            run.LastStatusAt = _env.Now();
            _status.Set(run.Game.Name, run.Game.Source, null, AutoStage.Learning, AutoLearn.Detail(learn.Stats));
        }

        DateTimeOffset now = _env.Now();
        bool named = AnyRunning(run.Game.ExeNames, tick);
        bool exited = ExitGraceElapsed(run, named);
        TimeSpan elapsed = now - run.StartedAt;
        if (exited)
        {
            Finish(run, run.RawWhy ?? GameExited); // 게임 디스크에 불필요한 I/O 를 하지 않도록 정상 종료 때만 바로 저장
            return;
        }

        if (run.RawEnded)
        {
            return;
        }

        if (run.Read >= (long)ReadCapMib(run, all) << 20)
        {
            EndRawCapture(run, "read cap");
            return;
        }

        if (!run.InitialWindowEnded && elapsed >= TimeSpan.FromSeconds(a.TraceCapSeconds))
        {
            run.InitialWindowEnded = true;
            if (!EndWindow(run, endLearning: true))
            {
                return;
            }

            run.NextLateWindowAt = run.StartedAt + TimeSpan.FromSeconds(a.TraceCapSeconds); // 첫 추가 창은 첫 창 바로 뒤에 엽니다 (간격은 추가 창 사이에만)
            _log.Info($"{run.Game.Name}: initial trace window ended at time cap; late window 1/{a.TraceLateWindows} follows");
            if (a.TraceLateWindows <= 0)
            {
                EndRawCapture(run, "time cap");
            }

            return;
        }

        if (run.InitialWindowEnded)
        {
            StepLateWindows(run, a, now);
        }
    }

    // 후반 창: 세션은 첫 창부터 게임 끝까지 두고 창 안에서만 읽기를 모읍니다 (창마다 새 세션이면 창 전에 열린 파일의 이름을 못 풀어 읽기가 버려짐).
    // 등록 실행 파일이 새로 시작했으면 (NoteTargetStart) 남은 창 하나를 다음 예약 시각을 기다리지 않고 그 시각에 엽니다. 창이 이미 열려 있으면 아무것도 하지 않습니다.
    private void StepLateWindows(Run run, AutoSettings a, DateTimeOffset now)
    {
        string? startedExe = run.TakeTargetStart();
        if (run.LateWindowStartedAt is { } started)
        {
            if (now - started < TimeSpan.FromSeconds(a.TraceLateWindowSeconds))
            {
                return;
            }

            run.LateWindowStartedAt = null;
            if (!EndWindow(run))
            {
                return;
            }

            run.NextLateWindowAt = now + TimeSpan.FromMinutes(a.TraceLateIntervalMin);
        }

        if (run.LateWindowsStarted >= a.TraceLateWindows)
        {
            EndRawCapture(run, "time cap");
            return;
        }

        if (now >= run.NextLateWindowAt || startedExe is not null)
        {
            StartLateWindow(run, a, now, startedExe);
        }
    }

    /// 추적 기록 세션이 후반 창 단계에 있는 같은 게임의 등록 실행 파일이 새로 시작했음을 알립니다 (감시기 시작 처리에서 부름). 창은 추적 기록 루프가 다음 주기에 엽니다.
    public void NoteTargetStart(string game, string exe)
    {
        lock (_lock)
        {
            if (_run is { InitialWindowEnded: true, RawEnded: false, Finishing: false } run && string.Equals(run.Game.Name, game, StringComparison.OrdinalIgnoreCase))
            {
                run.NoteTargetStart(exe);
            }
        }
    }

    private void StartLateWindow(Run run, AutoSettings a, DateTimeOffset now, string? targetStartExe = null)
    {
        try
        {
            run.Session?.ResumeWindow();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Warn($"{run.Game.Name}: trace session ended early, no more late windows ({e.GetType().Name})");
            Finish(run, "trace session ended early", defer: true); // 남은 창은 열지 않고 지금까지 모은 것을 저장
            return;
        }

        run.LateWindowsStarted++;
        run.LateWindowStartedAt = now;
        string detail = $"late window {run.LateWindowsStarted}/{a.TraceLateWindows}";
        if (run.Number == 1)
        {
            _status.Set(run.Game.Name, run.Game.Source, null, AutoStage.Tracing, detail); // 추가 기록(2회차 이후)은 상태를 건드리지 않음: 단계를 덮으면 At 이 바뀌어 재학습 판정이 흔들림
        }

        _log.Info($"{run.Game.Name}: {detail} started" + (targetStartExe is null ? string.Empty : $" at a target start ({targetStartExe})"));
    }

    // 수집 구간을 닫고 그 구간의 읽기 집계를 남깁니다. 닫지 못하면 (세션이 이미 죽음 등) 지금까지 모은 기록을 저장하도록 끝내고 false.
    private bool EndWindow(Run run, bool endLearning = false)
    {
        try
        {
            if (run.Session?.PauseWindow() is { } w)
            {
                LogWindow(run, w);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error($"{run.Game.Name}: trace window could not end; stopping the trace", e);
            Finish(run, "trace window failed", defer: true); // 학습도 Finish 가 끝냄
            return false;
        }

        if (endLearning)
        {
            EndLearn(run);
        }

        return true;
    }

    private void LogWindow(Run run, WindowStats w) =>
        _log.Info($"{run.Game.Name}: trace window ended, {w.Reads} reads, {w.Targets} target processes, {w.EventsLost} events lost so far");

    // 열린 채 끝나는 후반 창의 집계를 로그만 남기고 (Finish 가 곧 세션을 멈추므로 실패해도 무시)
    private void LogOpenWindow(Run run)
    {
        try
        {
            if (run.Session?.PauseWindow() is { } w)
            {
                LogWindow(run, w);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Warn($"{run.Game.Name}: last trace window summary unavailable ({e.GetType().Name})");
        }
    }

    private void EndRawCapture(Run run, string why)
    {
        if (run.RawEnded)
        {
            return;
        }

        if (run.Collecting && !EndWindow(run, endLearning: true))
        {
            return;
        }

        EndLearn(run);
        run.InitialWindowEnded = true;
        run.LateWindowStartedAt = null;
        run.RawEnded = true;
        run.RawWhy = why;
        if (run.IoSummaryEnabled)
        {
            try
            {
                run.Session?.FreezeRawRecords();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.Warn($"{run.Game.Name}: raw trace could not be frozen ({e.GetType().Name}); stopping observation");
                Finish(run, $"{why}, raw freeze failed", defer: true); // 이웃 실패 경로와 같이 게임이 실행 중인 동안 저장·변환하지 않음
                return;
            }

            _log.Info($"{run.Game.Name}: trace recording stopped ({why}); I/O observation continues until the game exits");
        }
        else
        {
            Finish(run, why, defer: true);
        }
    }

    private const string GameExited = "game exited";

    // 멈춘 기록을 다시 저장할 때의 잠금 대기: 0 이면 바쁠 때 다음 Step 으로 미뤄 Step 스레드를 막지 않음
    private static readonly TimeSpan RetryLockWait = TimeSpan.Zero;

    // 멈춰 둔 기록 중 게임 (같은 물리 디스크의 등록 게임 포함) 이 끝난 것을 저장합니다. force 는 서비스 종료: 기다리지 않고 바로 저장해 잃지 않게.
    private void FinishStopped(bool force)
    {
        Run[] held;
        lock (_lock)
        {
            held = [.. _stopped];
        }

        foreach (Run r in held.Where(r => force || (r.DiskReadLogOnly
            ? r.DiskPlayExitRequested && r.PlayIdentityFinalized && !AnyRegisteredGameRunning() && !StillRunning(r.Game)
            : ExitGraceElapsed(r) && !StillRunning(r.Game))))
        {
            bool mine;
            lock (_lock)
            {
                mine = !r.Saving && _stopped.Contains(r);
                if (mine)
                {
                    r.Saving = true; // 선점한 호출만 표시 (이미 저장 중이면 다시 쓰지 않음). 저장이 끝날 때까지 _stopped 에 남겨 같은 게임의 Start 가 같은 회차 번호를 받지 못하게 함
                }
            }

            if (!mine)
            {
                continue;
            }

            bool again = false;
            try
            {
                again = Finish(r, r.Why, lockWait: force ? null : RetryLockWait); // 멈춘 기록을 다시 저장할 때는 잠금을 기다리지 않음
                if (again && force)
                {
                    _log.Warn($"{r.Game.Name}: auto trace not saved at shutdown (zone lock busy)");
                }
            }
            finally
            {
                bool saved = false;
                lock (_lock)
                {
                    r.Saving = false;
                    if (!again)
                    {
                        saved = _stopped.Remove(r);
                    }
                }

                if (saved)
                {
                    r.SaveFinished.TrySetResult(true); // 보류 목록에서 뺀 뒤에만 저장 완료를 알림
                }
            }
        }
    }

    /// 원시 인수인계 뒤 저장을 기다리는 진단 기록도 새 금지 판정이 생기면 버립니다.
    private void DiscardBlockedDiskReadLogs()
    {
        Run[] pending;
        lock (_lock)
        {
            pending = [.. _stopped.Where(r => r.DiskReadLogOnly)];
        }

        foreach (Run run in pending)
        {
            if (CurrentDiagnosticBlocker(run) is not { } refusal)
            {
                continue;
            }

            lock (_lock)
            {
                _ = _stopped.Remove(run);
                _diagnosticRuns.Remove(run);
            }

            DiscardPerReadLog(run);
            run.Ring?.MarkDiscarded();
            DiscardDiskReadArtifacts(run);
            _log.Info($"{run.Game.Name}: disk read log discarded before saving ({refusal})");
            LogDiskReadLogResult(run, $"discarded before saving ({refusal})");
            run.SlotReleased.TrySetResult(true);
            run.SaveFinished.TrySetResult(true);
            run.Finished.TrySetResult(true);
        }
    }

    private bool StillRunning(GameSettings g) =>
        _env.AnyRunning(g.ExeNames) || _env.GameRunningOnDisk?.Invoke(PlanFile.SplitDrive(g.OriginRoot).ToUpperInvariant()) == true;

    private bool ExitGraceElapsed(Run run)
    {
        bool named = _env.AnyRunning(run.Game.ExeNames);
        return ExitGraceElapsed(run, named);
    }

    private static bool ExitGraceElapsed(Run run, bool named)
    {
        if (named)
        {
            run.Exited = false;
        }
        else if (run.Exited)
        {
            return true;
        }

        IReadOnlySet<string> names = named ? new HashSet<string>(run.Game.ExeNames, StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        run.Exited |= run.Exits.Poll([run.Game], names).Count > 0;
        return run.Exited;
    }

    // 읽기 캡 (MiB): 명시한 trace_cap_mib 는 그대로, 기본값이면 max(6144, 유효 재배치 영역 상한 x 2) 를 플레이당 한 번만 계산함 (매초 디스크 종류를 묻지 않게).
    private int ReadCapMib(Run run, AsterSettings all) =>
        all.Auto.TraceCapMib != AutoSettings.DefaultTraceCapMib ? all.Auto.TraceCapMib : run.AutoCapMib ??= all.Auto.EffectiveTraceCapMib(AutoRelocator.EffectiveZoneMib(all, run.Game, _env));

    /// 그 게임이 시작되면 실행 중인 계산만 하는 계획과 끝난 뒤 변환 (게임 폴더 메타데이터 조회) 을 취소합니다 (감시기 스레드에서 부름). 변환은 어느 게임이 시작되든 취소: 같은 디스크를 경쟁함.
    public void CancelShadow(string game)
    {
        _shadow.CancelGame(game);
        lock (_lock)
        {
            if (_ioScanSource is { } scan)
            {
                _ioScanGameStarted = true;
                scan.Cancel();
            }
        }
    }

    public void SettingsReloaded(IReadOnlyCollection<GameSettings> removed)
    {
        lock (_lock)
        {
            foreach (GameSettings game in removed)
            {
                _cheatLogged.Remove(game.Name);
                _policyLogged.Remove(game.Name);
            }

            foreach (Run run in _diagnosticRuns)
            {
                AsterSettings current = _settings();
                GameSettings? latest = current.Games.FirstOrDefault(game => string.Equals(game.Name, run.Game.Name, StringComparison.OrdinalIgnoreCase));
                if (latest is null)
                {
                    run.StickyDiscardReason ??= "game is no longer registered";
                }
                else if (!current.Auto.Enabled || !current.Auto.Trace || !current.Auto.IoSummaryEnabled
                    || !GamePolicy.AllowsTracking(latest) || latest.Paused != run.Game.Paused || latest.Mode != run.Game.Mode
                    || latest.AntiCheat != run.Game.AntiCheat
                    || !latest.ExeNames.SequenceEqual(run.Game.ExeNames, StringComparer.OrdinalIgnoreCase)
                    || !latest.AllowedRoots.SequenceEqual(run.Game.AllowedRoots, StringComparer.OrdinalIgnoreCase))
                {
                    run.StickyDiscardReason ??= "game policy or diagnostic scope changed";
                }
            }
        }

        OrbitModel.ForgetSnapshots(removed);
    }

    /// 서비스 종료: 실행 중인 세션만 정리합니다 (기록은 버림).
    public void Shutdown()
    {
        Run? run;
        OrbitModel orbitModel;
        bool finishing;
        lock (_lock)
        {
            _shutdown = true;
            _shutdownSource.Cancel();
            orbitModel = _orbitModel;
            run = _run;
            finishing = run?.Finishing == true;
        }

        _shadow.Shutdown();
        orbitModel.Dispose();
        bool stopConfirmed = run is null || run.Session is null;
        if (!finishing && run is { Session: not null })
        {
            if (run.DiskReadLogOnly)
            {
                run.Ring?.MarkDiscarded();
            }

            try
            {
                run.Held = StopSession(run);
                stopConfirmed = run.Session is null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                lock (_lock)
                {
                    _stopCleanupFailed = true;
                }

                _log.Warn($"{run.Game.Name}: ETW stop was not confirmed during service shutdown; the session remains reserved ({e.GetType().Name})");
            }

            if (stopConfirmed)
            {
                if (!run.DiskReadLogOnly && run.RawEnded && run.IoSummaryEnabled)
                {
                    HoldForSave(run, run.Held ?? run.Records, run.RawWhy ?? "service shutdown");
                    _log.Info($"{run.Game.Name}: auto trace stopped (service shutdown after {run.RawWhy}), saving the raw trace");
                }
                else if (run.DiskReadLogOnly)
                {
                    DiscardPerReadLog(run);
                    DiscardDiskReadArtifacts(run);
                    run.Why = "service shutdown";
                    LogDiskReadLogResult(run, "discarded at service shutdown");
                }

                lock (_lock)
                {
                    if (ReferenceEquals(_run, run))
                    {
                        _run = null;
                    }

                    _diagnosticRuns.Remove(run);
                }

                run.Learn?.Dispose();
                run.SlotReleased.TrySetResult(true);
                run.Finished.TrySetResult(true);
            }
        }

        FinishStopped(true);
        Run[] leftovers;
        Run[] perReadLeft;
        lock (_lock)
        {
            perReadLeft = [.. _perReadDeferred];
            leftovers = [.. _stopped, .. _ioDeferred, .. perReadLeft];
            LogDroppedAtShutdown("deferred per-read disk logs", _perReadDeferred.Count);
            LogDroppedAtShutdown("deferred post-save steps", _derivedDeferred.Count);
            LogDroppedAtShutdown("deferred written file size records", _writtenSizesDeferred.Count);
            LogDroppedAtShutdown("deferred change journal reads", _journalDeferred.Count);
            _perReadDeferred.Clear();
            _derivedDeferred.Clear();
            _writtenSizesDeferred.Clear();
            _journalDeferred.Clear();
        }

        foreach (Run left in leftovers)
        {
            DiscardPerReadLog(left);
            if (left.DiskReadLogOnly)
            {
                left.Ring?.MarkDiscarded();
                DiscardDiskReadArtifacts(left);
            }
        }

        foreach (Run left in perReadLeft.Where(r => r.DiskReadLogOnly))
        {
            DropDeferredPerReadLog(left, "service shutdown"); // 결과 줄과 완료 신호를 내고 버림 (기다리는 쪽이 멈추지 않게)
        }
    }

    private void LogDroppedAtShutdown(string what, int count)
    {
        if (count > 0)
        {
            _log.Info($"{what} dropped at service shutdown ({count})");
        }
    }

    private bool Finish(Run run, string why, bool defer = false, TimeSpan? lockWait = null)
    {
        if (run.DiskReadLogOnly)
        {
            return FinishDiskReadLog(run, why, defer, lockWait);
        }

        GameSettings g = run.Game;
        bool stoppedBefore = run.Held is not null; // 이미 멈춰 둔 기록의 저장: 세션은 멈출 때 정리했음
        bool pending = false; // 저장을 멈춘 채 남겼으면 true: 읽기별 기록의 버퍼도 그 저장이 끝날 때까지 유지
        try
        {
            if (!stoppedBefore)
            {
                lock (_lock)
                {
                    run.Finishing = true; // 저장 경로 진입을 알려 시작 재시도가 완료 신호를 기다리게 함
                }
            }

            if (!stoppedBefore && run.Collecting)
            {
                LogOpenWindow(run); // 후반 창이 열린 채 끝나면 그 창의 집계도 남김
            }

            IReadOnlyList<TraceRecord> records = run.Held ?? StopSession(run);
            if (!stoppedBefore)
            {
                EndLearn(run);
            }

            if (PublishBlocker(run) is { } blockedKind)
            {
                // 종료 요청·보류 저장 모두 저장 직전에 최신 판정을 다시 봄: 막힌 게임의 회차는 원시 기록·색인·I/O 요약·구간별 범위 목록 어느 것도 게시하지 않음
                _log.Info($"{g.Name}: auto trace ({why}) discarded, nothing is published (anti-cheat: {blockedKind})");
                return false;
            }

            if (defer)
            {
                run.Held = records;
                run.Why = why;
                lock (_lock)
                {
                    _stopped.Add(run);
                }

                _log.Info($"{g.Name}: auto trace stopped ({why}), saving after the game exits");
                pending = true;
                return false;
            }

            SaveDiskIoSeries(run); // 파일 배치 변환보다 앞에서, 그 성패와 무관하게 한 번
            ResolveIoSummary(run);
            (List<TraceEvent> events, _) = TraceBuilder.Build(records, g.ExeNames, g.OriginRoot);
            List<TraceEvent> canonical = _env.Canonicalize(events);
            IReadOnlyList<StageMark> stageMarks = TraceStageMarks.FromRecords(records, g.ExeNames);
            if (canonical.Count == 0)
            {
                if (!SaveIoSummaryOnly(run, lockWait, out bool summaryChanged))
                {
                    HoldForSave(run, records, why);
                    pending = true;
                    return true;
                }

                if (!summaryChanged)
                {
                    LogIoSummary(run);
                    FinishDerived(run, lockWait);
                }

                _log.Warn($"{g.Name}: auto trace ended ({why}) with no reads captured");
                if (run.Number == 1)
                {
                    _status.Set(g.Name, g.Source, null, AutoStage.Failed, "no reads captured");
                }

                return false;
            }

            if (run.Number > 1 && TooSmall(g, canonical) is { } small)
            {
                if (!SaveIoSummaryOnly(run, lockWait, out bool summaryChanged))
                {
                    HoldForSave(run, records, why);
                    pending = true;
                    return true;
                }

                if (!summaryChanged)
                {
                    LogIoSummary(run);
                    FinishDerived(run, lockWait);
                }

                _log.Info($"{g.Name}: auto trace ended ({why}), run {run.Number} too small ({small}), not saved and not counted");
                return false;
            }

            if (run.Number == 1 && !ClearLegacyRun1Mark(g)) // 업데이트로 옛 추적 기록을 치운 뒤의 새 첫 기록: 남은 옛 표지가 새 run1 을 유효로 만들면 안 되므로 표지를 먼저 지우고, 못 지우면 저장하지 않음
            {
                _status.Set(g.Name, g.Source, null, AutoStage.Failed, "trace failed: legacy mark");
                return false;
            }

            Dictionary<string, string> marks = VolatileOfRun(run, records, canonical); // 이전 플레이 파일을 덮기 전에 (그 수정 시각이 기준)
            // 기록·병합은 게임과 디스크를 경쟁하지 않게 낮은 우선순위 스레드에서 돌림 (끝날 때까지 기다림)
            bool locked = false;
            bool changed = false;
            string? replanGeneration = null;
            RunBelowNormal(() =>
            {
                // 업데이트 정리 (DropChanged) 가 같은 파일을 읽고-고쳐-쓰므로 같은 폴더 잠금 안에서 씀 (이 스레드가 새로 잡음, 잠금 순서: 이 안에서 AutoStatus 잠금을 잡으며 (ReplanGeneration) 방향은 폴더 잠금 → AutoStatus 한쪽뿐이라 안전). 못 잡으면 버리지 않고 멈춘 채 남김
                using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(g.Plan, lockWait);
                if (gate is null)
                {
                    return;
                }

                locked = true;
                // 잠금을 기다리는 사이 정리가 원시 추적 기록을 고쳤거나 치웠으면 이 기록은 쓰지 않음: 기록의 오프셋이 옛 파일 기준일 수 있고, 병합하면 정리가 뺀 행이 되살아남. 파일 시각으로 비교 (원본을 옮기면 시각이 그대로라 존재 여부도 봄)
                if (_env.FileWriteTime(RawTracePath(g)) != run.RawWrittenAtStart)
                {
                    changed = true;
                    return;
                }

                if (run.CompactBeforePublish)
                {
                    CompactRunsForRelearn(g); // 새 회차를 게시하는 이 순간에만 가장 오래된 회차를 지움
                    run.CompactBeforePublish = false;
                }

                if (run.Number == 1)
                {
                    string rawPath = RawTracePath(g);
                    TraceStageIndex.ClearSidecars(rawPath);
                    TraceWriter.Write([canonical], rawPath);
                    SaveStageMarks(g, run.Number, stageMarks);
                    SaveStageIndex(g, [(canonical, stageMarks)]);
                }
                else
                {
                    Merge(g, canonical, run.Number, stageMarks);
                }

                WriteIoSummaryLocked(run);
                run.TraceSaved = true; // 읽기별 기록은 이 저장이 끝난 뒤 따로 씀 (SettlePerReadLog)

                replanGeneration = _status.ReplanGeneration(g.Name); // 잠금 안에서 병합한 이벤트와 같은 재계획 세대를 넘김
            });

            if (!locked)
            {
                // 잠금이 사용 중 (정리·병합 중): 처음 한 번만 알리고 멈춘 채 남김. 다음 Step 에서 게임이 끝났으면 다시 저장
                pending = true;
                run.Held = records;
                run.Why = why;
                if (!stoppedBefore)
                {
                    lock (_lock)
                    {
                        _stopped.Add(run);
                    }
                }

                if (!run.LockWaitLogged)
                {
                    run.LockWaitLogged = true;
                    _log.Info($"{g.Name}: auto trace ({why}) waits for the zone lock, saved once it is free");
                }

                return true;
            }

            if (changed)
            {
                _log.Info($"{g.Name}: auto trace ({why}) not saved, the trace changed while it waited for the zone lock (game update cleanup)");
            }
            else
            {
                LogIoSummary(run);
                SaveVolatile(g, marks);
                run.RawWrittenAtStart = _env.FileWriteTime(RawTracePath(g)); // 이 저장이 바꾼 원시 추적 기록 시각: 미룬 집계가 그 사이 정리가 바꾸지 않았는지 보는 기준
                run.Canonical = canonical;
                run.ReplanGeneration = replanGeneration;
                FinishDerived(run, lockWait); // 저장 뒤 단계: 등록 게임이 실행 중이면 멈추고 끝난 뒤 이어서 함
                _log.Info($"{g.Name}: auto trace ended ({why}), {canonical.Count} read events saved" + (run.Number == 1 ? string.Empty : $" (run {run.Number}, merged)"));
            }

            if (run.Number == 1)
            {
                _status.Set(g.Name, g.Source, null, AutoStage.WaitingIdle, null);
            }

            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error($"{g.Name}: auto trace failed", e);
            if (run.Session is not null)
            {
                lock (_lock)
                {
                    _stopCleanupFailed = true; // 세션이 멈췄는지 확인되지 않음: 새 세션을 막음
                }

                _log.Error($"{g.Name}: trace cleanup could not be confirmed; new trace sessions are blocked");
            }

            if (run.Number == 1)
            {
                _status.Set(g.Name, g.Source, null, AutoStage.Failed, "trace failed: " + e.GetType().Name); // 추가 기록이 실패해도 이미 있는 추적 기록과 상태는 그대로
            }
        }
        finally
        {
            bool stopConfirmed = run.Session is null;
            if (!stoppedBefore && stopConfirmed)
            {
                run.Learn?.Dispose();
            }

            if (stopConfirmed)
            {
                lock (_lock)
                {
                    _run = _run == run ? null : _run;
                }

                LoadPhasePlans.ForgetRows(run.Game);

                run.Finished.TrySetResult(true);
                if (!pending)
                {
                    SettlePerReadLog(run);
                }
            }
            else
            {
                lock (_lock)
                {
                    run.Finishing = false;
                }
            }
        }

        return false;
    }

    /// 원시 추적 기록과 학습은 만들지 않고 디스크 진단만 저장합니다. 파일 배치 조회는 기존 30초 취소 상한을 쓰며 실패해도 물리 오프셋 기록은 남깁니다.
    private bool FinishDiskReadLog(Run run, string why, bool defer, TimeSpan? lockWait)
    {
        _ = lockWait;
        run.Why = why;
        lock (_lock)
        {
            if (run.Finishing)
            {
                return false;
            }

            run.Finishing = true;
        }

        try
        {
            if (run.Held is null)
            {
                _ = CurrentDiagnosticBlocker(run); // 수집이 끝나는 순간의 금지 판정을 먼저 굳힘 (멈춘 뒤에 실행된 게임은 보지 않음)
                long endTick = run.PlayEndTick ?? System.Diagnostics.Stopwatch.GetTimestamp();
                string stopReason = run.DiskHandoffRequested ? "raw trace handoff" : run.Ring?.StopReason ?? why;
                run.Ring?.Close(endTick, stopReason);
                run.Session?.StopObservationAt(_env.Now().ToUniversalTime(), endTick, stopReason);
                run.Held = StopSession(run);
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            lock (_lock)
            {
                _stopCleanupFailed = true;
                run.Finishing = false;
            }

            _log.Error($"{run.Game.Name}: ETW stop was not confirmed; the session slot remains reserved", e);
            return false;
        }

        lock (_lock)
        {
            if (ReferenceEquals(_run, run))
            {
                _run = null;
            }

            run.Finishing = false;
        }

        LoadPhasePlans.ForgetRows(run.Game);

        run.SlotReleased.TrySetResult(true);

        if (CurrentDiagnosticBlocker(run) is { } refusal)
        {
            run.Ring?.MarkDiscarded();
            DiscardPerReadLog(run);
            DiscardDiskReadArtifacts(run);
            LogDiskReadLogResult(run, $"discarded ({refusal})");
            run.Finished.TrySetResult(true);
            lock (_lock)
            {
                _diagnosticRuns.Remove(run);
            }
            return false;
        }

        if (defer)
        {
            lock (_lock)
            {
                if (!_stopped.Contains(run))
                {
                    _stopped.Add(run);
                }
            }

            _log.Info($"{run.Game.Name}: disk read log stopped ({why}), saving after the game exits");
            return false;
        }

        QueueDiagnosticPublish(run);
        return false;
    }

    private void QueueDiagnosticPublish(Run run)
    {
        var writer = new Thread(() => PublishDiagnosticArtifacts(run))
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "disk-read-log" };
        lock (_perReadWritersLock)
        {
            _perReadWriters.Add(writer);
            writer.Start();
        }
    }

    private void PublishDiagnosticArtifacts(Run run)
    {
        PerReadDiskReadSnapshot? reads = null;
        CancellationTokenSource? processing = null;
        string result = "saved";
        bool holdAgain = false; // 수집이 끝난 뒤 게임이 실행돼서 멈춘 경우: 버리지 않고 그 게임이 끝난 뒤 다시 게시
        string? directory = _env.SeriesDirectory;
        string[] staged = [];
        bool MustStop(string stage)
        {
            string? refusal = CurrentDiagnosticBlocker(run);
            if (refusal is not null)
            {
                run.Ring?.MarkDiscarded();
                result = $"discarded{stage} ({refusal})";
                return true;
            }

            holdAgain = AnyRegisteredGameRunning() || SameDriveGameRunning(run);
            return holdAgain;
        }

        // 변환·저장 단계. withLayout 이 거짓이면 파일 배치 조회 없이 디스크 오프셋만으로 저장합니다 (조회가 제한 시간에 걸려도 수집 원본을 버리지 않기 위한 대체 경로).
        void StageAndPublish(CancellationToken cancellationToken, bool withLayout)
        {
            PerReadDiskReadSnapshot snapshot = reads!;
            string dir = directory!;
            if (MustStop(string.Empty))
            {
                return;
            }

            if (withLayout)
            {
                run.IoRequests = BuildDiagnosticIoRequestSnapshot(run, snapshot, cancellationToken);
                ResolveIoSummary(run, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (MustStop(" before staging"))
            {
                return;
            }

            string basePath = Path.Combine(dir, run.PlayFileStem);
            if (!PerReadLogFolderAllowed(run.Game, basePath))
            {
                run.Ring?.MarkDiscarded();
                result = "discarded (the data folder is on the game's disk)";
                return;
            }

            string readsStage = PerReadDiskReadLogStore.StagePath(dir, run.PlaySession);
            string diskIoStage = PlayDiskIoFile.StagePath(dir, run.PlaySession);
            string framesStage = LongFrameLog.StagePath(dir, run.PlaySession);
            FileEventSnapshot? fileEvents = run.FileEvents;
            string fileEventStage = FileEventLogStore.StagePath(dir, run.PlaySession);
            staged = fileEvents is null ? [readsStage, diskIoStage, framesStage] : [readsStage, diskIoStage, framesStage, fileEventStage];
            GameSettings latest = _settings().Games.FirstOrDefault(game => string.Equals(game.Name, run.Game.Name, StringComparison.OrdinalIgnoreCase)) ?? run.Game;
            long? eventsLost = run.IoRequests is { SelfReadDroppedOps: 0 } ? run.EventsLost : null;
            Func<string, long, long, long, bool>? isServiceRead = run.IoRequests?.SelfReads is { } selfReads ? selfReads.IsSelf : null;
            if (!_env.StagePerReadDiskLog(readsStage, snapshot, run.PlaySession, run.PlayOrigin,
                latest.AllowedRoots, withLayout ? run.IoReadLayout : null, eventsLost, isServiceRead, cancellationToken))
            {
                result = "not saved (per-read snapshot could not be staged)";
                return;
            }

            DiskIoSeriesSnapshot diskIo = run.IoRequests?.DiskIo
                ?? new DiskIoSeriesSnapshot(run.PlayOrigin.StartedAtUtc, false, false, run.EventsLost, [], run.Ring?.StopReason);
            _ = PlayDiskIoFile.Stage(dir, run.PlaySession, diskIo, cancellationToken);
            _ = LongFrameLog.StagePending(dir, run.PlaySession, run.Ring, cancellationToken, run.Ring?.StopReason ?? run.Why);
            if (fileEvents is not null)
            {
                FileEventLogStore.Write(fileEventStage, new FileEventLogData(run.PlaySession, run.PlayOrigin, snapshot.ObservedAtUtc, snapshot.EndedAtUtc, fileEvents.Records, fileEvents.Names,
                    fileEvents.DroppedRecords, fileEvents.LimitReachedTick, run.EventsLost, fileEvents.ObservationEndTick, fileEvents.CompletionUnknownReads), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (MustStop(" before publishing"))
            {
                return;
            }

            string[] finals = fileEvents is null
                ? [basePath + ".reads.bin", basePath + PlayDiskIoFile.Suffix, basePath + LongFrameLog.Suffix]
                : [basePath + ".reads.bin", basePath + PlayDiskIoFile.Suffix, basePath + LongFrameLog.Suffix, basePath + FileEventLogStore.Suffix];
            PublishStagedFiles(staged, finals, run, cancellationToken);
            if (fileEvents is not null)
            {
                _log.Info($"{run.Game.Name}: file events saved: {fileEvents.Records.Count} records, {fileEvents.Names.Count} names, {fileEvents.ReadsWithoutCompletion} reads without a completion event, {fileEvents.CompletionUnknownReads} reads with unknown completion, "
                    + $"{fileEvents.DroppedRecords} records dropped{(fileEvents.LimitReachedTick is null ? string.Empty : " (disk limit reached)")}");
            }

            run.DiagnosticMatchRefreshPending = true;
            FinishDerived(run, RetryLockWait, " (diagnostic log published)", cancellationToken);
        }

        try
        {
            reads = Interlocked.Exchange(ref run.PerReadDiskReads, null);
            if (reads is null || directory is null)
            {
                result = reads is null ? "not saved (per-read snapshot unavailable)" : "not saved (play_series directory unavailable)";
                return;
            }

            lock (_lock)
            {
                if (_shutdown)
                {
                    result = "discarded (service shutdown)";
                    return;
                }

                processing = CancellationTokenSource.CreateLinkedTokenSource(_shutdownSource.Token);
                _ioScanSource = processing;
                _ioScanGameStarted = false;
            }

            processing.CancelAfter(IoScanBudget);
            StageAndPublish(processing.Token, withLayout: true);
        }
        catch (OperationCanceledException)
        {
            bool gameStarted;
            lock (_lock)
            {
                gameStarted = _ioScanGameStarted && !_shutdownSource.IsCancellationRequested;
            }

            if ((gameStarted || AnyRegisteredGameRunning() || SameDriveGameRunning(run)) && CurrentDiagnosticBlocker(run) is null)
            {
                holdAgain = true; // 30 초 상한이 아니라 등록 게임이 실행돼서 멈춤
            }
            else if (reads is not null && !_shutdownSource.IsCancellationRequested)
            {
                // 파일 배치 조회·변환이 제한 시간 (IoScanBudget) 에 걸림: 수집 원본은 버리지 않고 디스크 오프셋만으로 다시 저장함
                _log.Warn($"{run.Game.Name}: file layout lookup exceeded {IoScanBudget.TotalSeconds:0} s, saving the disk read log with disk offsets only");
                try
                {
                    StageAndPublish(_shutdownSource.Token, withLayout: false);
                    result = "saved (file layout lookup exceeded the budget, disk offsets only)";
                }
                catch (OperationCanceledException)
                {
                    bool running = AnyRegisteredGameRunning() || SameDriveGameRunning(run);
                    holdAgain = running && CurrentDiagnosticBlocker(run) is null;
                    if (!holdAgain)
                    {
                        run.Ring?.MarkDiscarded();
                        result = "discarded (processing cancelled)";
                    }
                }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                {
                    _log.Warn($"{run.Game.Name}: disk read log not saved ({e.GetType().Name})");
                    run.Ring?.MarkDiscarded();
                    result = $"not saved ({e.GetType().Name})";
                }
            }
            else
            {
                run.Ring?.MarkDiscarded();
                result = "discarded (processing cancelled or service shutdown)";
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"{run.Game.Name}: disk read log not saved ({e.GetType().Name})");
            run.Ring?.MarkDiscarded();
            result = $"not saved ({e.GetType().Name})";
        }
        finally
        {
            if (directory is not null)
            {
                foreach (string path in staged)
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        _log.Warn($"{run.Game.Name}: staged disk read file not removed ({e.GetType().Name})");
                    }
                }
            }

            if (holdAgain && reads is not null && TryDeferPerReadLog(run, reads))
            {
                reads = null;
                _log.Info($"{run.Game.Name}: disk read log publishing paused (a registered game is running), saving after it exits");
            }
            else if (holdAgain)
            {
                holdAgain = false; // 서비스 종료 중: 보관하지 않음
                result = "discarded (service shutdown)";
            }

            reads?.Release();
            if (!holdAgain)
            {
                LongFrameLog.DiscardPending(run.PlaySession); // 보관하는 기록의 긴 프레임 표는 다시 게시할 때 쓰므로 남김
                Interlocked.Exchange(ref run.FileEvents, null)?.Dispose();
            }

            if (processing is not null)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_ioScanSource, processing))
                    {
                        _ioScanSource = null;
                    }
                }

                processing.Dispose();
            }

            if (!holdAgain)
            {
                lock (_lock)
                {
                    _diagnosticRuns.Remove(run);
                }

                LogDiskReadLogResult(run, result);
                run.Finished.TrySetResult(true);
            }

            lock (_perReadWritersLock)
            {
                _ = _perReadWriters.Remove(Thread.CurrentThread);
            }
        }
    }

    private bool SameDriveGameRunning(Run run)
    {
        string drive = PlanFile.SplitDrive(run.Game.OriginRoot).ToUpperInvariant();
        return _env.GameRunningOnDisk?.Invoke(drive) == true;
    }

    private static IoRequestSnapshot? BuildDiagnosticIoRequestSnapshot(Run run, PerReadDiskReadSnapshot reads, CancellationToken cancellationToken)
    {
        if (run.IoRequests is not { } snapshot)
        {
            return null;
        }

        var requests = new Dictionary<(uint Disk, long Offset, uint Length), (long Count, long Latency, long MaxLatency, long FirstUs)>();
        long maxRequests = IoSummaryCollector.MaxRequests;
        foreach (PerReadDiskRead read in reads.Reads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (read.DiskNumber == uint.MaxValue || read.Length == 0)
            {
                continue;
            }

            var key = (read.DiskNumber, read.DiskOffset, read.Length);
            long relativeUs = Math.Max(0, (long)((read.CompletionTimestamp - run.PlayOrigin.StartedTick) * 1_000_000d / System.Diagnostics.Stopwatch.Frequency));
            if (requests.TryGetValue(key, out var totals))
            {
                requests[key] = (totals.Count + 1, totals.Latency + read.LatencyUs, Math.Max(totals.MaxLatency, read.LatencyUs), Math.Min(totals.FirstUs, relativeUs));
            }
            else if (requests.Count < maxRequests)
            {
                requests.Add(key, (1, read.LatencyUs, read.LatencyUs, relativeUs));
            }
        }

        SelfReadFilter? selfReads = snapshot.SelfReadDroppedOps == 0
            ? new SelfReadFilter(run.PlayOrigin.StartedAtUtc, snapshot.SelfReadBatches ?? [],
                run.Records.Where(record => record.Kind == RecordKind.Read)
                    .Select(record => new GameRead(record.Path, new DateTimeOffset(record.Time), record.Offset, record.Length)), cancellationToken)
            : null;
        var values = requests.Select(item => new IoRequest(item.Key.Disk, item.Key.Offset, item.Key.Length, item.Value.Count,
            item.Value.Latency, item.Value.MaxLatency, item.Value.FirstUs, 0)).ToArray();
        return snapshot with { Requests = values, SelfReads = selfReads };
    }

    private void PublishStagedFiles(IReadOnlyList<string> staged, IReadOnlyList<string> finals, Run run, CancellationToken cancellationToken)
    {
        if (staged.Count != finals.Count)
        {
            throw new InvalidOperationException("A diagnostic play must publish every staged artifact.");
        }

        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_shutdown || run.StickyDiscardReason is not null || CurrentDiagnosticBlocker(run) is not null
                || AnyRegisteredGameRunning() || SameDriveGameRunning(run))
            {
                throw new OperationCanceledException(cancellationToken);
            }

            string? directory = _env.SeriesDirectory;
            if (directory is null || !PerReadLogFolderAllowed(run.Game, Path.Combine(directory, run.PlayFileStem)))
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var backups = new List<(string Final, string Backup)>();
            var published = new List<string>();
            bool success = false;
            try
            {
                for (int i = 0; i < staged.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(finals[i]))
                    {
                        string backup = finals[i] + $".{run.PlaySession}.backup";
                        File.Move(finals[i], backup);
                        backups.Add((finals[i], backup));
                    }

                    File.Move(staged[i], finals[i]);
                    published.Add(finals[i]);
                }

                IEnumerable<string> gameNames = _settings().Games.Select(game => game.Name);
                PlaySeriesFile.PruneDiagnosticFiles(directory, run.Game.Name, gameNames);
                PlaySeriesFile.PruneSeriesFiles(directory, run.Game.Name, gameNames); // 옛 키 플레이 기록 csv 도 같은 시점에 정리
                success = true;
            }
            finally
            {
                if (success)
                {
                    foreach (var backup in backups)
                    {
                        try
                        {
                            File.Delete(backup.Backup);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            _log.Warn($"{run.Game.Name}: previous disk read artifact backup not removed ({e.GetType().Name})");
                        }
                    }
                }
                else
                {
                    foreach (string path in published)
                    {
                        try
                        {
                            File.Delete(path);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            _log.Warn($"{run.Game.Name}: incomplete disk read artifact not removed ({e.GetType().Name})");
                        }
                    }

                    foreach ((string final, string backup) in backups)
                    {
                        if (File.Exists(backup))
                        {
                            try
                            {
                                File.Move(backup, final, overwrite: true);
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                            {
                                _log.Error($"{run.Game.Name}: previous disk read artifact could not be restored ({Path.GetFileName(final)})", e);
                            }
                        }
                    }
                }
            }
        }
    }

    private void LogDiskReadLogResult(Run run, string result)
    {
        string stem = run.PlayFileStem;
        string? directory = _env.SeriesDirectory;
        string Size(string suffix)
        {
            if (directory is null)
            {
                return "unavailable";
            }

            try
            {
                string path = Path.Combine(directory, stem + suffix);
                return File.Exists(path) ? $"{new FileInfo(path).Length} bytes" : "0 bytes";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return "unknown";
            }
        }

        string why = run.Why is { Length: > 0 } reason ? $" ({reason})" : string.Empty;
        string handoff = run.DiskHandoffRequested ? "; partial, handed off to raw trace" : string.Empty;
        string readsSize = Size(".reads.bin");
        string diskIoSize = Size(PlayDiskIoFile.Suffix);
        string longFramesSize = Size(LongFrameLog.Suffix);
        _log.Info($"{run.Game.Name}: disk read log {result}{why}{handoff}; {run.PerReadReadCount} reads, {run.EventsLost} ETW events lost, "
            + $"{run.PerReadDroppedReads} reads dropped by the buffer; files {stem}.reads.bin={readsSize}, "
            + $"{stem}{PlayDiskIoFile.Suffix}={diskIoSize}, {stem}{LongFrameLog.Suffix}={longFramesSize}");
    }

    // 게임이 끝난 뒤 디스크 읽기 요청을 게임 폴더 파일 배치 (속성 조회) 로 (파일, 블록) 에 이읍니다. 낮은 우선순위 스레드에서 돌리고 서비스 종료에서 멈춥니다.
    // 순서 보장: 재배치·재계획·확장·SSD 보조 저장은 모두 게임 종료 뒤 rewarm_after_exit_min 이 지나야 시작하므로 (GameExitTracker.HeavyWorkAllowed) 변환은 보통 그 전에 끝납니다.
    // 그래도 재배치가 끼어들면 역변환이 틀리므로 변환 앞뒤의 계획·저널 상태가 다르면 집계를 버립니다.
    private void ResolveIoSummary(Run run, CancellationToken processingToken = default)
    {
        if (run.IoSummaryResolved || run.IoRequests is not { } requests)
        {
            return;
        }

        run.IoSummaryResolved = true;
        GameSettings game = run.Game;
        CancellationTokenSource? ownedScan = null;
        CancellationTokenSource? budgetScan = null;
        CancellationToken cancellationToken = processingToken;
        lock (_lock)
        {
            if (_shutdownSource.IsCancellationRequested)
            {
                _log.Info($"{game.Name}: I/O summary not built (service shutdown)");
                return;
            }

            if (processingToken.CanBeCanceled && AnyRegisteredGameRunning())
            {
                _ioScanGameStarted = true; // 진단 기록 쪽: 등록 게임이 실행되면 취소로 알려 게시를 미룸
                _ioScanSource?.Cancel();
                run.IoSummaryResolved = false;
                throw new OperationCanceledException(processingToken);
            }

            if (GameRunningOnDisk(game))
            {
                if (!run.DiskReadLogOnly && DeferIoSummary(run))
                {
                    _log.Info($"{game.Name}: I/O summary deferred (a game is running on the disk), built after it exits");
                }
                else if (run.DiskReadLogOnly)
                {
                    _log.Info($"{game.Name}: disk read file layout not resolved (a game is running on the disk); physical offsets retained");
                }

                return;
            }

            if (!cancellationToken.CanBeCanceled)
            {
                ownedScan = _ioScanSource = CancellationTokenSource.CreateLinkedTokenSource(_shutdownSource.Token);
                _ioScanGameStarted = false;
                cancellationToken = ownedScan.Token;
            }
            else
            {
                budgetScan = CancellationTokenSource.CreateLinkedTokenSource(processingToken);
                cancellationToken = budgetScan.Token;
            }
        }

        ownedScan?.CancelAfter(IoScanBudget);
        budgetScan?.CancelAfter(IoScanBudget);
        if (requests.SelfReadDroppedOps > 0)
        {
            _log.Info($"{game.Name}: I/O summary self-read observations were limited; physical offsets stay in the I/O summary");
        }

        IoSummary? summary = null;
        IoReadLayout? readLayout = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string before = LayoutStamp(game);
            IoRequestSnapshot filtered = requests with { SelfReads = requests.SelfReads ?? OwnReadFilter(requests, run.Records, cancellationToken) };
            if (_env.BuildIoSummaryWithLayout is { } buildDetailed)
            {
                IoLayoutScan.DetailedResult? detailed = null;
                RunBelowNormal(() => detailed = buildDetailed(filtered, game.AllowedRoots, cancellationToken));
                summary = detailed?.Summary;
                readLayout = detailed?.Layout;
            }
            else
            {
                RunBelowNormal(() => summary = _env.BuildIoSummary(filtered, game.AllowedRoots, cancellationToken));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (summary is not null && before != LayoutStamp(game))
            {
                _log.Warn($"{game.Name}: I/O summary dropped, the plan or journal changed while file layouts were read");
                return;
            }

            run.IoReadLayout = readLayout;
            run.IoSummary = summary;
        }
        catch (OperationCanceledException)
        {
            bool outerCancelled = processingToken.CanBeCanceled && processingToken.IsCancellationRequested;
            string reason;
            lock (_lock)
            {
                reason = _shutdownSource.IsCancellationRequested ? "service shutdown" : _ioScanGameStarted ? "a game started" : "time budget";
                if (outerCancelled)
                {
                    run.IoSummaryResolved = false;
                }
                else if (reason == "a game started" && !run.DiskReadLogOnly)
                {
                    _ = DeferIoSummary(run);
                }
            }

            _log.Info($"{game.Name}: I/O summary not built ({reason})"
                + (reason == "a game started" && !run.DiskReadLogOnly ? ", deferred until it exits" : string.Empty));
            if (outerCancelled)
            {
                throw;
            }
        }
        catch (Exception e)
        {
            _log.Warn($"{game.Name}: I/O summary not built ({e.GetType().Name})");
        }
        finally
        {
            if (ownedScan is not null)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_ioScanSource, ownedScan))
                    {
                        _ioScanSource = null;
                    }
                }

                ownedScan.Dispose();
            }

            budgetScan?.Dispose();
        }
    }

    // 서비스가 스스로 읽은 구간 (시작 스트림·예열) 을 디스크 읽기 집계에서 빼기 위한 표: 게임이 같은 시간대에 같은 구간을 읽었으면 남깁니다.
    private static SelfReadFilter OwnReadFilter(IoRequestSnapshot requests, IEnumerable<TraceRecord> records, CancellationToken ct) =>
        new(requests.ObservedAtUtc, requests.SelfReadBatches ?? [],
            records.Where(r => r.Kind == RecordKind.Read).Select(r => new GameRead(r.Path, new DateTimeOffset(r.Time), r.Offset, r.Length)), ct);

    private string LayoutStamp(GameSettings g) =>
        $"{_env.FileWriteTime(g.Plan):O}|{_env.JournalRows(g)}|{_env.JournalPlanSha(g)}|{_status.Get(g.Name)?.RelocatedAt:O}|{_status.ReplanGeneration(g.Name)}";

    private bool SaveIoSummaryOnly(Run run, TimeSpan? lockWait, out bool traceChanged)
    {
        traceChanged = false;
        if (run.IoSummary is null)
        {
            return true;
        }

        bool locked = false;
        bool changedDuringSave = false;
        RunBelowNormal(() =>
        {
            using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(run.Game.Plan, lockWait);
            if (gate is null)
            {
                return;
            }

            if (_env.FileWriteTime(RawTracePath(run.Game)) != run.RawWrittenAtStart)
            {
                changedDuringSave = true;
                return;
            }

            locked = true;
            WriteIoSummaryLocked(run, standalone: true);
        });

        if (changedDuringSave)
        {
            traceChanged = true;
            _log.Info($"{run.Game.Name}: I/O summary not saved, the trace changed while it waited for the zone lock (game update cleanup)");
            return true;
        }

        return locked;
    }

    private void WriteIoSummaryLocked(Run run, bool standalone = false)
    {
        if (run.IoSummary is not { } summary)
        {
            return;
        }

        try
        {
            string raw = RawTracePath(run.Game);
            if (standalone)
            {
                IoSummaryStore.WriteStandalone(raw, summary);
            }
            else
            {
                string runPath = TraceWriter.RunPath(raw, run.Number);
                IoSummaryStore.WriteForRun(runPath, summary);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            run.IoSummaryWriteFailed = true;
            _log.Warn($"{run.Game.Name}: I/O summary not saved ({e.GetType().Name})");
        }
    }

    // 집계가 저장된 뒤의 목록 (로드 재채움·캐시 없이 읽는 파일·순위·구간별 범위 목록) 갱신. 폴더 잠금 안에서 단계마다 새 게임이 실행됐는지 보고, 끝낸 단계는 표시해 이어서 하면 끊기지 않은 결과와 같음.
    // 모두 끝났으면 true, 새 게임이 실행됐거나 잠금이 사용 중이라 멈췄으면 false.
    private bool RebuildIoSummaryArtifacts(Run run, TimeSpan? lockWait, string logSuffix = "")
    {
        GameSettings game = run.Game;
        if (run.IoSummaryWriteFailed || run.IoSummary is not { } summary || run.LoadPhasesRebuilt)
        {
            return true;
        }

        bool complete = false;
        RunBelowNormal(() =>
        {
            using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(game.Plan, lockWait);
            if (gate is null)
            {
                return;
            }

            if (!run.LoadRefillRebuilt)
            {
                if (AnyRegisteredGameRunning())
                {
                    return;
                }

                RebuildLoadRefill(game, logSuffix);
                run.LoadRefillRebuilt = true;
            }

            if (!run.UnbufferedRebuilt)
            {
                if (AnyRegisteredGameRunning())
                {
                    return;
                }

                RebuildUnbufferedFiles(game, logSuffix);
                run.UnbufferedRebuilt = true;
            }

            if (!run.RankedRebuilt)
            {
                if (AnyRegisteredGameRunning())
                {
                    return;
                }

                RebuildRanked(game, logSuffix);
                run.RankedRebuilt = true;
            }

            if (AnyRegisteredGameRunning())
            {
                if (LoadPhasesApplicable(game))
                {
                    LogLoadPhasesNotRebuilt(game, logSuffix);
                }

                return;
            }

            LoadPhaseOutcome phaseOutcome = RebuildLoadPhases(game, logSuffix, sessionId: summary.SessionId);
            if (phaseOutcome is not (LoadPhaseOutcome.Cancelled or LoadPhaseOutcome.Failed))
            {
                run.LoadPhasesRebuilt = true;
                complete = true;
            }
        });

        return complete;
    }

    // 요청별 읽기 기록은 부가 파일입니다: 회차 저장 (원시 추적 기록·집계) 이 끝난 뒤에만, 낮은 우선순위 별도 스레드에서 씁니다.
    // 회차로 저장되지 않은 플레이 (읽기가 너무 적거나 저장하지 못함) 의 기록은 버립니다. 파일 배치 조회를 미룬 플레이는 배치 조회가 끝날 때까지 게시를 미루고 (그동안 버퍼 유지) 풀리면 그때 씁니다.
    private void SettlePerReadLog(Run run)
    {
        if (run.PerReadDiskReads is null)
        {
            return;
        }

        if (!run.TraceSaved)
        {
            DiscardPerReadLog(run);
            return;
        }

        bool waitsForLayout;
        lock (_lock)
        {
            waitsForLayout = _ioDeferred.Contains(run);
        }

        if (!waitsForLayout)
        {
            QueuePerReadLog(run);
        }
    }

    private static void DiscardPerReadLog(Run run)
    {
        PerReadDiskReadSnapshot? reads = Interlocked.Exchange(ref run.PerReadDiskReads, null);
        reads?.Release();
        Interlocked.Exchange(ref run.FileEvents, null)?.Dispose();
    }

    private void QueuePerReadLog(Run run)
    {
        bool shutdown;
        lock (_lock)
        {
            if (run.PerReadDiskLogQueued)
            {
                return;
            }

            run.PerReadDiskLogQueued = true;
            shutdown = _shutdown;
        }

        if (shutdown)
        {
            DiscardPerReadLog(run);
            return;
        }

        var writer = new Thread(() =>
        {
            try
            {
                PublishPerReadLog(run);
            }
            finally
            {
                lock (_perReadWritersLock)
                {
                    _ = _perReadWriters.Remove(Thread.CurrentThread); // 쓰기·보관 정리·버퍼 반환을 마친 뒤에 목록에서 뺌
                }
            }
        })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "per-read-log" };
        lock (_perReadWritersLock)
        {
            _perReadWriters.Add(writer); // 등록과 시작을 한 잠금 안에서: 그 사이에 대기가 불려 진행 중인 쓰기를 놓치지 않음
            writer.Start();
        }
    }

    /// 지금까지 맡긴 읽기별 기록의 쓰기와 보관 정리가 모두 끝나기를 기다립니다 (끝났으면 true). 테스트가 완료 신호로 씀: 쓰기는 회차 저장이 끝난 뒤 따로 돕니다.
    /// 쓰기 예약이 끝난 뒤 (회차 저장 호출이 돌아온 뒤) 에 불러야 합니다: 아직 맡기지 않은 쓰기는 기다리지 않습니다.
    internal bool WaitForPerReadLogWrites(TimeSpan timeout)
    {
        Thread[] writers;
        lock (_perReadWritersLock)
        {
            writers = [.. _perReadWriters];
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        return writers.All(t => t.Join(timeout - System.Diagnostics.Stopwatch.GetElapsedTime(start) is { Ticks: > 0 } left ? left : TimeSpan.Zero));
    }

    // 버퍼 예산 (동시 둘) 중 하나는 다음 플레이의 수집이 쓰도록 비워 두므로 보관은 이만큼까지.
    private const int MaxDeferredPerReadLogs = PerReadBufferBudget.DefaultMaxBuffers - 1;

    // 수집이 이미 끝난 읽기별 기록을 버리지 않고 보관합니다 (게시는 등록 게임이 모두 끝난 뒤 BuildDeferredPerReadLogs). 서비스가 끝나는 중이면 false.
    // 보관이 상한을 넘으면 가장 오래된 기록을 버리고 이유를 남깁니다.
    private bool TryDeferPerReadLog(Run run, PerReadDiskReadSnapshot reads)
    {
        List<Run> dropped = [];
        lock (_lock)
        {
            if (_shutdown)
            {
                return false;
            }

            run.PerReadDiskReads = reads;
            run.PerReadDiskLogQueued = false;
            while (_perReadDeferred.Count >= MaxDeferredPerReadLogs)
            {
                Run oldest = _perReadDeferred.OrderBy(r => r.StartedAt).First();
                _ = _perReadDeferred.Remove(oldest);
                dropped.Add(oldest);
            }

            _perReadDeferred.Add(run);
        }

        foreach (Run old in dropped)
        {
            DropDeferredPerReadLog(old, "the buffer budget is kept for the next play");
        }

        return true;
    }

    private void DropDeferredPerReadLog(Run run, string reason)
    {
        DiscardPerReadLog(run);
        if (!run.DiskReadLogOnly)
        {
            _log.Info($"{run.Game.Name}: deferred per-read disk log discarded ({reason})");
            return;
        }

        run.Ring?.MarkDiscarded();
        DiscardDiskReadArtifacts(run);
        lock (_lock)
        {
            _diagnosticRuns.Remove(run);
        }

        LogDiskReadLogResult(run, $"discarded ({reason})");
        run.SaveFinished.TrySetResult(true);
        run.SlotReleased.TrySetResult(true);
        run.Finished.TrySetResult(true);
    }

    private void BuildDeferredPerReadLogs(ProcessSample? tick)
    {
        lock (_lock)
        {
            if (_perReadDeferred.Count == 0)
            {
                return;
            }
        }

        if (AnyRegisteredGameRunning(tick))
        {
            return;
        }

        Run[] ready;
        lock (_lock)
        {
            ready = [.. _perReadDeferred];
            _perReadDeferred.Clear();
        }

        foreach (Run run in ready)
        {
            if (run.DiskReadLogOnly)
            {
                QueueDiagnosticPublish(run);
            }
            else
            {
                QueuePerReadLog(run);
            }
        }
    }

    private void PublishPerReadLog(Run run)
    {
        GameSettings g = run.Game;
        PerReadDiskReadSnapshot? reads = Interlocked.Exchange(ref run.PerReadDiskReads, null);
        if (reads is null)
        {
            return;
        }

        try
        {
            string raw = RawTracePath(g);
            string runPath = TraceWriter.RunPath(raw, run.Number);
            if (AnyRegisteredGameRunning())
            {
                string? blocker = PublishBlocker(run);
                if (blocker is null && TryDeferPerReadLog(run, reads)) // 수집은 이미 끝났으니 게임이 끝난 뒤 게시
                {
                    reads = null;
                    _log.Info($"{g.Name}: per-read disk log deferred (a registered game is running), written after it exits");
                    return;
                }

                // 버리는 사유를 구분해 남김: 이 게임의 안티치트 판정이 막는 경우와 서비스 종료 중인 경우뿐입니다 (보관 자리가 차면 앞의 기록을 버리고 이 기록을 보관함)
                _log.Info($"{g.Name}: per-read disk log dropped ({(blocker is not null ? $"anti-cheat: {blocker}" : "service shutdown")}; a registered game is running)");
                return;
            }

            if (!PerReadLogFolderAllowed(g, runPath))
            {
                _log.Info($"{g.Name}: per-read disk log not written (the data folder is on the game's disk)");
                return;
            }

            using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(g.Plan, PerReadLockWait);
            if (gate is null)
            {
                _log.Info($"{g.Name}: per-read disk log dropped (zone lock busy)");
                return;
            }

            if (PolicyBlocksTracking(g, out GameSettings latest) || PublishBlocker(run) is not null)
            {
                _log.Info($"{g.Name}: per-read disk log discarded, tracing is no longer allowed");
                return;
            }

            if (_env.FileWriteTime(raw) != run.RawWrittenAtStart)
            {
                _log.Info($"{g.Name}: per-read disk log dropped, the trace changed after this run was saved");
                return;
            }

            bool published = _env.WritePerReadDiskLog(runPath, reads, run.PlaySession, run.PlayOrigin, latest.AllowedRoots, run.IoReadLayout,
                () => !_shutdown && !PolicyBlocksTracking(g, out _) && PublishBlocker(run) is null); // 바꿔 끼우기 직전에 한 번 더
            if (!published)
            {
                _log.Info($"{g.Name}: per-read disk log discarded, tracing is no longer allowed");
                return;
            }

            try
            {
                PerReadDiskReadLogStore.KeepRecentForGame(raw);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                _log.Warn($"{g.Name}: old per-read disk logs not removed ({e.GetType().Name})");
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"{g.Name}: per-read disk log not saved ({e.GetType().Name})");
        }
        finally
        {
            reads?.Release();
        }
    }

    // 사용자 지정 데이터 폴더가 게임과 같은 물리 디스크이면 쓰지 않음 (기본 위치의 동작은 그대로).
    private bool PerReadLogFolderAllowed(GameSettings g, string runPath)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(runPath))!;
        string defaultFolder = Path.GetFullPath(SettingsStore.DefaultDataDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return (folder + Path.DirectorySeparatorChar).StartsWith(defaultFolder, StringComparison.OrdinalIgnoreCase) || !_env.SameDisk(g.OriginRoot, folder);
    }

    // 읽기별 기록은 전용 스레드가 기다리므로 넉넉히 (그동안 기존 저장은 이미 끝났음).
    private static readonly TimeSpan PerReadLockWait = TimeSpan.FromSeconds(30);

    /// 미룬 I/O 집계의 상한: 게임당 가장 최근 플레이 하나. 다른 게임이 오래 실행 중인 동안 플레이마다 원시 읽기 기록이 메모리에 쌓이지 않게 하고, 더 새 플레이가 있으면 오래된 것을 버립니다 (그 크기 기록은 이미 남음).
    /// 이 run 을 미룬 목록에 새로 넣었으면 true. 호출하는 쪽이 _lock 을 잡은 채 부릅니다.
    private bool DeferIoSummary(Run run)
    {
        run.IoSummaryResolved = false; // 나중에 다시 만들 수 있게
        Run? other = _ioDeferred.FirstOrDefault(r => r != run && string.Equals(r.Game.Name, run.Game.Name, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            Run older = other.StartedAt <= run.StartedAt ? other : run;
            _ = _ioDeferred.Remove(older);
            _log.Info($"{run.Game.Name}: an older deferred I/O summary was dropped, a newer play of the game ended");
            if (older.Finished.Task.IsCompleted)
            {
                SettlePerReadLog(older); // 배치 조회가 끝내 끝나지 않으니 디스크 오프셋만으로 씀
            }
            if (older == run)
            {
                return false;
            }
        }

        if (_ioDeferred.Contains(run))
        {
            return false;
        }

        _ioDeferred.Add(run);
        return true;
    }

    /// 플레이가 끝날 때 한 번 게임이 쓰는 파일의 크기를 남깁니다: 추적 기록을 수집하지 않은 플레이 (학습이 끝난 게임은 몇 플레이에 한 번만 수집함) 도 이력이 쌓여야 매핑 유지가 동작합니다.
    /// 대상 파일은 이전 추적 기록이 남긴 가변 표시 (volatile.json) 에서 얻고, 하는 일은 파일 속성 조회와 작은 이력 파일 읽기·쓰기뿐이라 같은 디스크의 다른 게임이 실행 중이어도 합니다.
    /// 게임 종료 처리를 지연시키지 않게 낮은 우선순위 스레드에서 폴더 잠금 안에 돌고, 크기 기록은 이 한 곳에서만 남깁니다 (추적 기록 저장 쪽은 남기지 않음): 저장은 플레이 기록이 끝 시각을 쓰기 전에 돌 수 있어 그 플레이의 식별자를 모르므로, 두 곳이 남기면 한 플레이가 두 번 세집니다.
    /// 추적 기록을 수집한 플레이의 새 가변 표시는 다음 플레이 끝부터 반영됩니다. 플레이 기록에 방금 (PlayEndWindow 안에) 끝난 플레이가 없으면 (보이지 않은 짧은 실행 등) 남기지 않습니다: 직전 플레이의 키를 덮어쓰지 않게.
    // 방금 끝난 플레이로 보는 기준: 플레이 기록의 끝 시각이 이 안에 있어야 함 (종료 감시 주기는 30 초 간격).
    private static readonly TimeSpan PlayEndWindow = TimeSpan.FromMinutes(10);

    internal void RecordWrittenSizesAtPlayEnd(GameSettings g)
    {
        DateTime recent = _env.Now().UtcDateTime - PlayEndWindow;
        if (TraceBlocker(g) is not null || !_env.FileExists(VolatilePath(g)) || _env.PlaySessions(g.Name).Where(s => s.EndUtc >= recent).Select(s => s.Session).LastOrDefault() is not { Length: > 0 } session)
        {
            return; // 추적 기록을 막는 게임·가변 표시를 만든 적이 없는 게임·방금 끝난 플레이 기록이 없음
        }

        bool traced;
        lock (_lock)
        {
            traced = _run is { } run && string.Equals(run.Game.Name, g.Name, StringComparison.OrdinalIgnoreCase);
        }

        var thread = new Thread(() =>
        {
            if (!TryRecordWrittenSizes(g, session, traced, WrittenSizesLockWait))
            {
                _log.Info($"{g.Name}: written file sizes not recorded at the end of the play (zone lock busy), retried later");
                DeferWrittenSizes(new WrittenSizeWork(g, session, traced));
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "written-sizes",
        };
        thread.Start();
    }

    // 폴더 잠금 안에서 크기를 남깁니다. 잠금이 바빠 못 남기면 false (호출 쪽이 나중에 다시 함).
    private bool TryRecordWrittenSizes(GameSettings g, string session, bool traced, TimeSpan lockWait)
    {
        try
        {
            using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(g.Plan, lockWait);
            if (gate is null)
            {
                return false;
            }

            int files = RecordWrittenSizes(g, session);
            _log.Info($"{g.Name}: written file sizes recorded at the end of the play ({files} files, {(traced ? "raw trace of this play pending" : "no raw trace in this play")})");
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"{g.Name}: written file sizes not recorded ({e.GetType().Name})");
        }

        return true;
    }

    /// 플레이가 끝날 때 크기 기록이 폴더 잠금을 기다리는 시간: 넘으면 버리지 않고 다음 Step 들에서 다시 시도합니다.
    public TimeSpan WrittenSizesLockWait { get; init; } = TimeSpan.FromSeconds(10);

    private const int MaxDeferredWrittenSizes = 8; // 잠금이 오래 바쁜 채 플레이가 쌓여도 보관은 이만큼까지 (가장 오래된 것부터 버림)

    private void DeferWrittenSizes(WrittenSizeWork work)
    {
        lock (_lock)
        {
            if (_shutdown)
            {
                return;
            }

            if (_writtenSizesDeferred.Count >= MaxDeferredWrittenSizes)
            {
                _log.Info($"{_writtenSizesDeferred[0].Game.Name}: an older deferred written file size record was dropped (too many waiting)");
                _writtenSizesDeferred.RemoveAt(0);
            }

            _writtenSizesDeferred.Add(work);
        }
    }

    // 미룬 크기 기록을 낮은 우선순위 스레드에서 한 번 더 시도합니다 (잠금을 기다리지 않음: 사용 중이면 다음 Step).
    private void TryStartWrittenSizeWorker(ProcessSample? tick)
    {
        lock (_lock)
        {
            if (_writtenSizeWorkerActive || _writtenSizesDeferred.Count == 0 || _shutdown)
            {
                return;
            }
        }

        if (AnyRegisteredGameRunning(tick)) // 게임이 실행 중인 동안은 건너뜀: 다음 플레이가 파일을 바꾸면 크기가 앞 플레이의 것이 아니게 됨
        {
            return;
        }

        lock (_lock)
        {
            if (_writtenSizeWorkerActive)
            {
                return;
            }

            _writtenSizeWorkerActive = true;
        }

        var thread = new Thread(() =>
        {
            try
            {
                WrittenSizeWork[] work;
                lock (_lock)
                {
                    work = [.. _writtenSizesDeferred];
                }

                foreach (WrittenSizeWork item in work)
                {
                    if (_env.PlaySessions(item.Game.Name).Select(x => x.Session).LastOrDefault() is { } newest && !string.Equals(newest, item.Session, StringComparison.Ordinal))
                    {
                        _log.Info($"{item.Game.Name}: deferred written file size record dropped (a newer play of the game exists)");
                        lock (_lock)
                        {
                            _ = _writtenSizesDeferred.Remove(item);
                        }

                        continue;
                    }

                    if (AnyRegisteredGameRunning())
                    {
                        break; // 재시도 도중 게임이 시작됨: 남은 것은 다음 기회에
                    }

                    if (!TryRecordWrittenSizes(item.Game, item.Session, item.Traced, TimeSpan.Zero))
                    {
                        continue;
                    }

                    lock (_lock)
                    {
                        _ = _writtenSizesDeferred.Remove(item);
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    _writtenSizeWorkerActive = false;
                }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "written-sizes-retry",
        };
        thread.Start();
    }

    // 미룬 I/O 집계를 만듭니다: 같은 디스크의 게임이 더는 실행 중이 아닐 때만 (조회가 그 게임과 디스크를 경쟁하지 않게). 만든 집계는 단독 집계로 저장해 목록 (로드 재채움·캐시 없이 읽는 파일·순위) 을 갱신합니다.
    private void BuildDeferredIoSummaries()
    {
        Run[] pending;
        lock (_lock)
        {
            if (_ioDeferred.Count == 0 || _shutdownSource.IsCancellationRequested)
            {
                return;
            }

            pending = [.. _ioDeferred];
        }

        foreach (Run run in pending)
        {
            GameSettings g = run.Game;
            if (GameRunningOnDisk(g))
            {
                continue;
            }

            lock (_lock)
            {
                _ = _ioDeferred.Remove(run);
            }

            if (PublishBlocker(run) is { } blockedKind)
            {
                _log.Info($"{g.Name}: deferred I/O summary discarded (anti-cheat: {blockedKind})");
                DiscardPerReadLog(run);
                continue;
            }

            if (run.IoSummaryResolved)
            {
                continue; // 그 사이 다른 경로 (잠금 대기로 보류했다가 다시 저장) 가 이미 집계를 만들어 저장했음: 같은 플레이를 두 번 세지 않음
            }

            ResolveIoSummary(run);
            bool deferredAgain;
            lock (_lock)
            {
                deferredAgain = _ioDeferred.Contains(run);
            }

            if (!deferredAgain && run.Finished.Task.IsCompleted)
            {
                SettlePerReadLog(run); // 배치 조회가 끝났거나 끝내 끝나지 않음: 이제 게시 (못 구했으면 디스크 오프셋만)
            }

            if (run.IoSummary is null)
            {
                continue; // 다시 막혔거나 (다시 미룸) 만들지 못함 (로그는 ResolveIoSummary 가 남김)
            }

            run.IoSummary = run.IoSummary with { SessionId = run.PlaySession }; // 미룬 집계의 식별자 (같은 플레이의 다른 집계와 구분)
            if (!SaveIoSummaryOnly(run, RetryLockWait, out bool traceChanged))
            {
                lock (_lock)
                {
                    _ = DeferIoSummary(run); // 폴더 잠금이 사용 중: 다음 Step 에서 다시
                }

                continue;
            }

            if (!traceChanged)
            {
                LogIoSummary(run);
                _log.Info($"{g.Name}: deferred I/O summary built and saved (the game on the disk exited)");
                FinishDerived(run, RetryLockWait);
            }
        }
    }

    // 원시 기록·집계 저장 뒤의 파생 단계 (목록·순위·구간 범위 목록, ORBIT 예약, 계산만 하는 계획). 등록 게임이 실행 중이거나 잠금이 사용 중이면 단계 앞에서 멈추고 미룬 목록에 넣어, 끝난 뒤 이어서 함 (끝낸 단계는 표시돼 결과는 끊기지 않은 경우와 같음).
    private void FinishDerived(Run run, TimeSpan? lockWait, string logSuffix = "", CancellationToken cancellationToken = default)
    {
        GameSettings g = run.Game;
        bool done = run.DiagnosticMatchRefreshPending
            ? RebuildPublishedMatchRanges(run, lockWait, logSuffix, cancellationToken)
            : RebuildIoSummaryArtifacts(run, lockWait, logSuffix);
        if (done && run.TraceSaved && run.Number > 1 && !run.OrbitScheduled)
        {
            if (AnyRegisteredGameRunning())
            {
                done = false;
            }
            else
            {
                if (_env.TraceBlocker(g) is null)
                {
                    lock (_lock)
                    {
                        if (!_shutdown)
                        {
                            _orbitModel.Schedule(g, _log, MinRunBytes); // 새 회차 병합 뒤 에피소드를 낮은 우선순위로 갱신
                        }
                    }
                }

                run.OrbitScheduled = true;
            }
        }

        if (done && run.ReplanGeneration is { } generation && !run.ShadowScheduled)
        {
            if (AnyRegisteredGameRunning())
            {
                done = false;
            }
            else
            {
                _shadow.Schedule(g.Name, run.Canonical ?? [], _env.TraceBlocker(g), generation); // 병합 뒤 메모리의 이번 회차 읽기로 계산만 하는 계획 (계산은 낮은 우선순위 별도 스레드)
                Volatile.Write(ref _shadowFlushTicks, ShadowFlushTicks);
                run.ShadowScheduled = true;
            }
        }

        if (done)
        {
            run.Canonical = null;
            return;
        }

        run.Canonical = null; // 미룬 동안 읽기 목록을 참조하고 있으면 게임이 끝날 때까지 메모리가 남으므로 참조를 해제하고, 진단용인 이 회차의 계산만 하는 계획은 건너뜀
        if (run.ReplanGeneration is not null && !run.ShadowScheduled)
        {
            run.ShadowScheduled = true;
            _log.Info($"{g.Name}: shadow plan skipped for this run (post-save steps were deferred, the read list is not kept)");
        }

        lock (_lock)
        {
            ReleaseDerivedDeferredBuffers(run);
            if (!_derivedDeferred.Contains(run))
            {
                _derivedDeferred.Add(run);
            }
        }

        if (!run.PostGamePauseLogged)
        {
            _log.Info($"{g.Name}: post-save lists and schedules paused (a game is running or the zone lock is busy), finishing after it exits");
            run.PostGamePauseLogged = true;
        }
    }

    // 구간 범위 목록을 만드는 게임인가 (기능이 꺼졌거나 자동 추적 기록을 막는 게임은 아님)
    private bool LoadPhasesApplicable(GameSettings g) => (_recordOnly || _settings().Auto.LoadPhasePrewarmEnabled) && _env.AutoTraceBlocker(g) is null;

    private void LogLoadPhasesNotRebuilt(GameSettings g, string logSuffix) =>
        _log.Info($"{g.Name}: load phase sets not rebuilt (a game is running or service is stopping){logSuffix}");

    private bool RebuildPublishedMatchRanges(Run run, TimeSpan? lockWait, string logSuffix, CancellationToken cancellationToken)
    {
        if (run.LoadPhasesRebuilt)
        {
            return true;
        }

        if (!LoadPhasesApplicable(run.Game)) // 구간 범위 목록을 만들지 않는 게임은 취소 확인 없이 끝난 것으로 봄 (RebuildLoadPhases 의 Skipped 와 같음)
        {
            run.LoadPhasesRebuilt = true;
            return true;
        }

        bool Cancelled() => cancellationToken.IsCancellationRequested || _shutdownSource.IsCancellationRequested || AnyRegisteredGameRunning();
        bool CancelledLogged()
        {
            if (!Cancelled())
            {
                return false;
            }

            LogLoadPhasesNotRebuilt(run.Game, logSuffix);
            return true;
        }

        if (CancelledLogged())
        {
            return false;
        }

        bool complete = false;
        RunBelowNormal(() =>
        {
            if (CancelledLogged())
            {
                return;
            }

            using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(run.Game.Plan, lockWait);
            if (gate is null)
            {
                return;
            }

            if (CancelledLogged())
            {
                return;
            }

            bool phaseStale = PhaseSetIsStale(run.Game);
            if (CancelledLogged())
            {
                return;
            }

            bool matchOnly;
            try
            {
                matchOnly = !phaseStale && LoadPhasePlans.Load(run.Game) is { Keys.Count: > 0 } current && current.HasFirstLoadChangeTimes(Cancelled);
            }
            catch (OperationCanceledException)
            {
                LogLoadPhasesNotRebuilt(run.Game, logSuffix); // 사전 검사 중 게임이 실행돼서 취소되면 끝내지 않고 다시 미룸
                return;
            }

            LoadPhaseOutcome outcome = RebuildLoadPhases(run.Game, logSuffix, matchOnly: matchOnly, cancellationToken: cancellationToken);
            if (outcome is not (LoadPhaseOutcome.Cancelled or LoadPhaseOutcome.Failed))
            {
                run.LoadPhasesRebuilt = true;
                complete = true;
            }
        });

        return complete;
    }

    // 미룬 파생 단계에는 게임·식별자·단계 표시만 필요합니다: 저장이 끝난 기록과 집계 목록, 다른 보관 (_ioDeferred·읽기별 기록) 이 쓰지 않는 요청 표는 해제해 게임이 끝날 때까지 메모리를 차지하지 않게 함. _lock 안에서 부름.
    private void ReleaseDerivedDeferredBuffers(Run run)
    {
        run.Records.Clear();
        run.Records.TrimExcess();
        run.Held = null;
        if (run.IoSummary is { } summary)
        {
            run.IoSummary = summary with { RawWindows = [], Files = [], Rows = [], ReadModes = null, TargetStartsUs = null, WriteFiles = null };
        }

        if (!_ioDeferred.Contains(run) && run.PerReadDiskReads is null && !run.PerReadDiskLogQueued)
        {
            run.IoRequests = null;
            run.IoReadLayout = null;
        }
    }

    private void BuildDeferredDerived(ProcessSample? tick)
    {
        Run[] ready;
        lock (_lock)
        {
            if (_derivedDeferred.Count == 0 || _shutdown || _run is not null)
            {
                return; // 열린 기록 (종료 유예 포함) 이 있으면 이 주기의 금지 게임 확인이 끝나기 전에 무거운 단계를 돌리지 않음
            }
        }

        if (AnyRegisteredGameRunning(tick))
        {
            return;
        }

        lock (_lock)
        {
            ready = [.. _derivedDeferred];
            _derivedDeferred.Clear();
        }

        foreach (Run run in ready)
        {
            FinishDerived(run, RetryLockWait, " (resumed after a game)");
        }
    }

    private readonly object _journalGate = new(); // 변경 저널 읽기는 한 번에 하나

    // 변경 저널 (NTFS USN) 로 플레이마다 게임이 쓰는 파일이 잘라내어지거나 교체됐는지 판정해 크기 기록에 더합니다: 세션 끝의 크기만 보면 줄였다 다시 늘린 것을 놓칩니다.
    // 읽기는 게임 영역 잠금 밖의 낮은 우선순위 스레드에서 돌고 (최대 30 초), 결과를 이력에 반영할 때만 잠급니다. 등록된 게임 중 어느 것이든 실행 중이면 읽지 않고 다음 플레이 끝으로 미룹니다.
    // 구간은 플레이 기록 (play_samples.json) 에 남은 끝난 플레이 전부 (과거 플레이 포함, 추적 기록을 켜지 않은 플레이도) 이고, 이미 판정한 플레이는 건너뜁니다. 저널을 못 읽으면 (권한·저널 없음·상한 초과·일부만 읽음) 그 플레이는 저널로 판정되지 않습니다.
    private void QueueJournalFill(GameSettings g, IReadOnlyList<string> paths) => QueueJournalFills([new JournalWork(g, paths)]);

    // 여러 게임의 미룬 읽기는 한 스레드에서 차례로 합니다: 동시에 실행하면 _journalGate 를 못 잡은 쪽이 밀려남.
    private void QueueJournalFills(JournalWork[] work)
    {
        var thread = new Thread(() =>
        {
            foreach (JournalWork item in work)
            {
                try
                {
                    FillFromJournal(item.Game, item.Paths);
                }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                {
                    _log.Warn($"{item.Game.Name}: change journal judgment failed ({e.GetType().Name})"); // 부가 기능: 실패해도 아무것도 건드리지 않음
                }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "journal-fill",
        };
        thread.Start();
    }

    // 게임이 실행 중이어서 저널을 못 읽거나 반영하지 못했으면 버리지 않고 같은 게임의 대상 파일을 합쳐 두었다가 등록 게임이 모두 끝난 뒤 다시 읽습니다.
    private void DeferJournalFill(GameSettings g, IReadOnlyList<string> paths)
    {
        lock (_lock)
        {
            if (_shutdown)
            {
                return;
            }

            JournalWork? same = _journalDeferred.FirstOrDefault(w => string.Equals(w.Game.Name, g.Name, StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                _ = _journalDeferred.Remove(same);
                paths = [.. same.Paths.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase)];
            }

            _journalDeferred.Add(new JournalWork(g, paths));
        }
    }

    private void BuildDeferredJournalFills(ProcessSample? tick)
    {
        lock (_lock)
        {
            if (_journalDeferred.Count == 0)
            {
                return;
            }
        }

        if (AnyRegisteredGameRunning(tick))
        {
            return;
        }

        JournalWork[] work;
        lock (_lock)
        {
            work = [.. _journalDeferred];
            _journalDeferred.Clear();
        }

        QueueJournalFills(work);
    }

    internal void FillFromJournal(GameSettings g, IReadOnlyList<string> paths)
    {
        if (!Monitor.TryEnter(_journalGate))
        {
            DeferJournalFill(g, paths); // 다른 읽기가 진행 중: 버리지 않고 다음 Step 에서 다시
            return;
        }

        try
        {
            bool GameRunning() => _settings().Games.Any(x => _env.AnyRunning(x.ExeNames));
            if (GameRunning())
            {
                _log.Info($"{g.Name}: change journal not read, a game is running (next time)");
                DeferJournalFill(g, paths);
                return;
            }

            using var cancel = new CancellationTokenSource();
            using var watch = new Timer(_ =>
            {
                if (GameRunning())
                {
                    cancel.Cancel(); // 읽는 도중 게임이 시작됨: 읽기를 멈춤
                }
            }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

            string file = WrittenFileHistory.PathFor(RawTracePath(g));
            var tracked = WrittenFileHistory.Read(file).Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var reads = new List<(string Volume, (string Path, ulong? Frn)[] Files, UsnRead? Read)>();
            foreach (IGrouping<string, string> volume in paths.Where(tracked.Contains).Distinct(StringComparer.OrdinalIgnoreCase).GroupBy(p => (Path.GetPathRoot(p) ?? string.Empty).TrimEnd('\\'), StringComparer.OrdinalIgnoreCase))
            {
                (string Path, ulong? Frn)[] files = [.. volume.Select(p => (p, _env.FileReference(p)))];
                HashSet<ulong> frns = [.. files.Where(f => f.Frn is not null).Select(f => f.Frn!.Value)];
                if (frns.Count > 0)
                {
                    reads.Add((volume.Key, files, _env.ReadUsn(volume.Key, frns, cancel.Token)));
                }
            }

            if (reads.Count == 0)
            {
                return;
            }

            if (cancel.IsCancellationRequested || GameRunning())
            {
                _log.Info($"{g.Name}: change journal result dropped, a game started while it was read (next time)"); // 플레이 중에는 이력도 순위 목록도 바꾸지 않음 ("순위 목록을 만든 뒤 바뀐 파일" 기준 시각이 밀리지 않게)
                DeferJournalFill(g, paths);
                return;
            }

            using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(g.Plan, TimeSpan.FromSeconds(10));
            if (gate is null)
            {
                _log.Info($"{g.Name}: change journal result not saved (zone lock busy), retried later");
                DeferJournalFill(g, paths);
                return;
            }

            if (GameRunning())
            {
                DeferJournalFill(g, paths); // 잠금을 기다리는 사이 게임이 시작됨
                return;
            }

            IReadOnlyList<SessionSpan> sessions = _env.PlaySessions(g.Name);
            WrittenFileHistory history = WrittenFileHistory.Read(file); // 잠금을 잡은 뒤 다시 읽음: 읽는 동안 플레이 끝의 기록이 바뀌었을 수 있음
            int added = 0;
            foreach ((string volume, (string Path, ulong? Frn)[] files, UsnRead? read) in reads)
            {
                int n = history.RecordJournal(read, files, sessions);
                added += n;
                _log.Info($"{g.Name}: change journal of {volume}: " + (read is null
                    ? "not readable, those plays are not judged by it"
                    : $"{files.Length} written files, {read.Events.Count} records since {read.OldestUtc:u}, {n} play judgments added, {history.Files.Count(f => f.Shrank)} files shrank in all"));
            }

            if (added > 0)
            {
                history.Write(file);
                RebuildRanked(g, " (after the change journal)"); // 덧붙이기로 보는 파일이 달라졌을 수 있음
            }
        }
        finally
        {
            Monitor.Exit(_journalGate);
        }
    }

    // 플레이가 끝났을 때 게임이 쓰는 파일 (추적 기록이 가변으로 표시한 것) 의 크기를 남깁니다: 매핑 유지가 크기가 줄어든 적이 없는 파일만 고르는 근거 (WrittenFileHistory). 부가 정보라 실패해도 기록 저장은 계속.
    private int RecordWrittenSizes(GameSettings g, string session)
    {
        try
        {
            IReadOnlyDictionary<string, string> marked = ReadVolatile(VolatilePath(g));
            var seen = new List<(string Path, long Size, long MTimeTicks)>();
            foreach (string path in marked.Keys.Where(p => VolatileFiles.IsGameWritten(p, marked)))
            {
                try
                {
                    Fingerprint now = _env.Stat(path);
                    seen.Add((path, now.Size, Fingerprint.UnixEpochTicks + (now.MtimeNs / 100)));
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    seen.Add((path, 0, 0)); // 없어짐: 기록한 적이 있는 파일이면 줄어든 것으로 셈
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // 읽을 수 없는 파일은 이번 플레이에 기록하지 않음
                }
            }

            string file = WrittenFileHistory.PathFor(RawTracePath(g));
            WrittenFileHistory history = WrittenFileHistory.Read(file);
            history.Record(session, seen, ViewHold.MinFileBytes);
            if (_env.GameRunningOnDisk?.Invoke(PlanFile.SplitDrive(g.OriginRoot).ToUpperInvariant()) != true)
            {
                history.GameState = PrewarmEnv.GameStateMark(g); // 이 플레이가 끝났을 때의 게임 상태: 다음 플레이가 업데이트 직후인지 가리는 기준. 계획의 모든 파일 속성을 조회하므로 같은 디스크의 다른 게임이 실행 중인 동안은 하지 않음 (기존 표지 유지: 게임이 바뀌었으면 다음 판정이 업데이트로 보아 매핑을 유지하지 않는 쪽)
            }
            history.Write(file);
            QueueJournalFill(g, [.. seen.Select(x => x.Path)]);
            return seen.Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: written file size history not saved ({e.GetType().Name})");
            return 0;
        }
    }

    /// 서비스 시작 때: 로드 구간 목록·캐시 없이만 읽히는 파일 목록·블록 순위 목록 (각각) 이 없거나 그 게임의 가장 새 집계보다 오래된 게임의 목록을 저장된 집계로 만듭니다 (실행 중인 게임은 건너뜀, 폴더 잠금 안, 낮은 우선순위).
    /// 부팅 뒤 대기·디스크 유휴는 부르는 쪽이 기다린 뒤 백그라운드로 부릅니다.
    public void RebuildStaleLoadRefills(CancellationToken ct)
    {
        foreach (GameSettings g in _settings().Games)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            bool refillStale = LoadRefillPlans.IsStale(g, _env.FileWriteTime);
            bool unbufferedStale = UnbufferedFiles.IsStale(g, _env.FileWriteTime);
            bool rankedStale = LoadRefillPlans.RankedIsStale(g, _env.FileWriteTime);
            bool phaseStale = PhaseSetIsStale(g);
            bool running = _env.AnyRunning(g.ExeNames); // 실행 중이면 범위 목록 파일도 안티치트 판정도 보지 않음
            bool phaseUpgrade = !running && PhaseSetsNeedStartupRebuild(g);
            if (running || !(refillStale || unbufferedStale || rankedStale || phaseStale || phaseUpgrade))
            {
                continue;
            }

            RunBelowNormal(() =>
            {
                using AsterCache.Core.Apply.DataLock? gate = AsterCache.Core.Apply.DataLock.TryAcquire(g.Plan);
                if (gate is null)
                {
                    _log.Info($"{g.Name}: load refill list not built at service start (zone lock busy)");
                }
                else if (!_env.AnyRunning(g.ExeNames)) // 잠금을 기다리는 사이 게임이 실행됐으면 만들지 않음
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    if (refillStale)
                    {
                        RebuildLoadRefill(g, " (service start)");
                    }

                    if (unbufferedStale)
                    {
                        RebuildUnbufferedFiles(g, " (service start)");
                    }

                    if (rankedStale)
                    {
                        RebuildRanked(g, " (service start)");
                    }

                    bool phaseStaleNow = PhaseSetIsStale(g);
                    bool phaseUpgradeNow = PhaseSetsNeedStartupRebuild(g);
                    if (phaseStaleNow)
                    {
                        _ = RebuildLoadPhases(g, " (service start)", cancellationToken: ct);
                    }
                    else if (phaseUpgradeNow)
                    {
                        LoadPhaseSetFile? current = LoadPhasePlans.Load(g);
                        bool matchOnly = !phaseStaleNow && current is { Keys.Count: > 0 }
                            && current.Keys.All(key => key.ResidentBlocks is not null) && current.HasFirstLoadChangeTimes(); // 첫 로딩 쪽이 다 갖춰졌으면 경기 범위와 대기 시간 순위만 다시 만듦
                        if (RebuildLoadPhases(g, " (service start)", upgrade: true, matchOnly: matchOnly, cancellationToken: ct) == LoadPhaseOutcome.Built)
                        {
                            lock (_lock)
                            {
                                _residentRebuildTried.Add(g.Name); // 실제로 시도한 뒤에만: 이 서비스 실행에서 그 게임은 한 번 (다시 만든 뒤에도 없으면 반복하지 않음)
                            }
                        }
                    }
                }
            });
        }
    }

    // 이전 버전이 만든 구간별 범위 목록 파일: 첫 로딩 키가 있는데 계획 파일 전용 블록이나 경기 블록이 없거나, 쓸 수 있는 읽기 기록이 있는데 대기 시간 순위가 없으면 서비스 시작 때 다시 만듦.
    private bool PhaseSetsNeedStartupRebuild(GameSettings g)
    {
        GameSettings latest = _settings().Games.FirstOrDefault(x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase)) ?? g;
        if (!(_recordOnly || _settings().Auto.LoadPhasePrewarmEnabled) || !GamePolicy.AllowsTracking(latest) || _env.AutoTraceBlocker(g) is not null) // 추적을 끄거나 멈춘 게임은 들어가지 않음
        {
            return false;
        }

        lock (_lock)
        {
            if (_residentRebuildTried.Contains(g.Name))
            {
                return false;
            }
        }

        LoadPhaseSetFile? file = LoadPhasePlans.Load(g);
        return (file is { Keys.Count: > 0 } && (file.MatchBlocks is null || file.Keys.All(k => k.ResidentBlocks is null)))
            || LoadPhasePlans.WaitRankNeeded(g, file, _env.SeriesDirectory ?? string.Empty, [.. _settings().Games.Select(x => x.Name)]);
    }

    private bool PhaseSetIsStale(GameSettings g) =>
        (_recordOnly || _settings().Auto.LoadPhasePrewarmEnabled)
        && LoadRefillPlans.IsStale(g, _env.FileWriteTime, LoadPhasePlans.PathOf(g));

    // 집계가 바뀔 때마다 다음 로드에 다시 채울 블록 목록을 새로 만듦 (게임이 끝난 뒤 낮은 우선순위 스레드, 폴더 잠금 안). 부가 정보라 실패해도 기록 저장은 계속.
    private void RebuildLoadRefill(GameSettings g, string logSuffix = "")
    {
        try
        {
            _log.Info($"{g.Name}: {LoadRefillPlans.Rebuild(g, _env.Now())}{logSuffix}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: load refill list not saved ({e.GetType().Name})");
        }
    }

    // 구간별 범위 목록 파일 (기록 전용 서비스는 늘, 일반 경로는 auto.load_phase_prewarm_enabled 가 켜졌을 때만): 같은 때 새로 만들고, 마지막 구간마다 그 플레이의 제때 비율 한 줄을 남김. 실패해도 기록 저장은 계속.
    // upgrade: 이전 버전의 범위 목록을 서비스 시작 때 다시 만드는 경우. 그 게임 자신이 실행돼도 물러나고, 만들 구간이 하나도 없으면 기존 파일을 지우지 않음.
    // 반환: 저장했으면 Built, 설정·안티치트 또는 저장할 결과가 없어 건너뛰었으면 Skipped, 게임이 시작돼 물러났으면 Cancelled, 저장 실패는 Failed.
    private LoadPhaseOutcome RebuildLoadPhases(GameSettings g, string logSuffix = "", string? sessionId = null, bool upgrade = false, bool matchOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (!LoadPhasesApplicable(g)) // 자동 추적 기록을 막는 게임은 범위 목록을 만들지 않음 (쓰는 쪽도 같은 게이트)
        {
            return LoadPhaseOutcome.Skipped;
        }

        // 등록 게임이 시작되거나 서비스가 끝나면 재계산은 물러납니다.
        bool Cancelled() => cancellationToken.IsCancellationRequested || _shutdownSource.IsCancellationRequested || AnyRegisteredGameRunning();
        try
        {
            if (Cancelled())
            {
                LogLoadPhasesNotRebuilt(g, logSuffix);
                return LoadPhaseOutcome.Cancelled;
            }

            List<string> lines = LoadPhasePlans.Rebuild(g, _env.SeriesDirectory ?? string.Empty, _env.Now(), out bool saved,
                sessionId, Cancelled, keepIfEmpty: upgrade, knownGameNames: [.. _settings().Games.Select(x => x.Name)], matchOnly: matchOnly, idleLift: _settings().Memory.IdleLiftWrittenFiles);
            foreach (string line in lines)
            {
                _log.Info($"{g.Name}: {line}{logSuffix}");
            }

            if (!saved)
            {
                return LoadPhaseOutcome.Skipped;
            }

            LoadPhaseRebuilt?.Invoke(g);
        }
        catch (OperationCanceledException)
        {
            _log.Info($"{g.Name}: load phase sets not rebuilt (a game started or service is stopping){logSuffix}");
            return LoadPhaseOutcome.Cancelled;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: load phase sets not saved ({e.GetType().Name})");
            return LoadPhaseOutcome.Failed;
        }

        return LoadPhaseOutcome.Built;
    }

    // 집계가 바뀔 때마다 캐시 없이만 읽히는 파일 목록도 새로 만듦 (부가 정보라 실패해도 기록 저장은 계속).
    private void RebuildUnbufferedFiles(GameSettings g, string logSuffix = "")
    {
        try
        {
            _log.Info($"{g.Name}: {UnbufferedFiles.Rebuild(g, _env.Now())}{logSuffix}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: unbuffered file list not saved ({e.GetType().Name})");
        }
    }

    // 집계가 바뀔 때마다 플레이 전체 기록의 블록 순위 목록도 새로 만듦 (부가 정보라 실패해도 기록 저장은 계속). 목록 구성은 매핑 유지 키 (keep_hold·keep_sparse) 와 무관하고, 매핑을 유지할 대상 고르기만 그 키를 따름.
    private void RebuildRanked(GameSettings g, string logSuffix = "")
    {
        try
        {
            (bool includeWritten, bool includeSparse) = LoadRefillPlans.RankedInclusion(_settings().Memory);
            _log.Info($"{g.Name}: {LoadRefillPlans.RebuildRanked(g, _env.Now(), includeWritten, [.. _env.PlaySessions(g.Name).Select(x => x.Session)], includeSparse)}{logSuffix}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: ranked block list not saved ({e.GetType().Name})");
        }
    }

    // 게임 디스크의 초별 쓰기 요약을 플레이 기록 폴더에 남깁니다: 게임이 끝난 뒤 (보류한 기록의 저장 때도) 한 번만 판정하고, 쓰지 못해도 저장을 막지 않음.
    // 저장하는 모든 경로 (보류·재실행 종료 요청 포함) 가 여기를 지나므로 저장 직전에 최신 안티치트 판정을 다시 적용해, 금지된 게임의 집계는 버립니다.
    // 서비스 종료 중 게임이 실행 중이면 (게임 디스크에 쓰지 않으려고) 새 파일을 쓰지 않고 버립니다. 플레이 기록 설정이 꺼졌으면 남기지 않음.
    private void SaveDiskIoSeries(Run run)
    {
        if (run.DiskIoSaved || run.IoRequests?.DiskIo is not { } series)
        {
            return;
        }

        run.DiskIoSaved = true;
        GameSettings latest = _settings().Games.FirstOrDefault(x => string.Equals(x.Name, run.Game.Name, StringComparison.OrdinalIgnoreCase)) ?? run.Game;
        if (TraceBlocker(latest) is { } cheat)
        {
            _log.Info($"{run.Game.Name}: disk write series discarded (anti-cheat: {cheat})");
            return;
        }

        if (_env.SeriesDirectory is not { } directory || !run.DiskReadLogOnly && !_settings().Play.Series)
        {
            return;
        }

        if (run.DiskReadLogOnly && DiskReadLogRefusal(run.Game) is { } refusal)
        {
            _log.Info($"{run.Game.Name}: disk write series discarded ({refusal})");
            return;
        }

        bool shutdown;
        lock (_lock)
        {
            shutdown = _shutdown;
        }

        if (shutdown && StillRunning(run.Game))
        {
            _log.Info($"{run.Game.Name}: disk write series not written (service shutdown while the game is running)");
            return;
        }

        try
        {
            PlayDiskIoFile.SaveForStem(directory, run.Game.Name, run.PlayFileStem, series, _log); // 플레이 기록과 같은 줄기
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{run.Game.Name}: disk write series not written ({e.GetType().Name})");
        }
    }

    private void LogIoSummary(Run run)
    {
        if (run.IoSummary is not { } summary || run.IoSummaryLogged)
        {
            return;
        }

        _log.Info($"{run.Game.Name}: {summary.FormatLogLine()}");
        if (summary.HasReadModes)
        {
            _log.Info($"{run.Game.Name}: {summary.FormatReadModesLogLine()}");
        }

        run.IoSummaryLogged = true;
    }

    private void HoldForSave(Run run, IReadOnlyList<TraceRecord> records, string why)
    {
        run.Held = records;
        run.Why = why;
        lock (_lock)
        {
            if (!_stopped.Contains(run))
            {
                _stopped.Add(run);
            }
        }
    }

    // 첫 플레이보다 훨씬 작은 (이벤트 수가 1 % 미만) 또는 읽은 양이 MinRunBytes 미만인 플레이의 사유, 아니면 null. 첫 플레이 크기를 못 읽으면 바이트 기준만 봄.
    private string? TooSmall(GameSettings g, List<TraceEvent> canonical)
    {
        long bytes = canonical.Sum(e => e.Length);
        if (bytes < MinRunBytes)
        {
            return $"{canonical.Count} events, {bytes >> 20} MiB read";
        }

        string raw = RawTracePath(g);
        string first = _env.FileExists(TraceWriter.RunPath(raw, 1)) ? TraceWriter.RunPath(raw, 1) : raw;
        try
        {
            return JsonRead.ReadFile(first) is List<object?> rows && canonical.Count * 100L < rows.Count ? $"{canonical.Count} events against {rows.Count} in run 1" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    // 이 플레이에서 가변 파일로 볼 것: 쓰기로 열린 파일, 임시 이름으로 써서 바꿔 넣은 파일, 그리고 (두 번째 이후) 이전 플레이를 저장한 뒤 수정된 파일. 읽을 수 없는 파일은 건너뜀.
    private Dictionary<string, string> VolatileOfRun(Run run, IReadOnlyList<TraceRecord> records, List<TraceEvent> canonical)
    {
        GameSettings g = run.Game;
        HashSet<string> written = TraceBuilder.WrittenPaths(records, g.ExeNames, g.OriginRoot);
        string raw = RawTracePath(g);
        DateTimeOffset? since = run.Number > 1 ? _env.FileWriteTime(TraceWriter.RunPath(raw, run.Number - 1)) ?? _env.FileWriteTime(raw) : null;
        IoSummary? previousSummary = run.Number > 1 ? IoSummaryStore.ReadForRun(TraceWriter.RunPath(raw, run.Number - 1)) : null;
        var previousFiles = previousSummary?.Files.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase);
        var currentFiles = run.IoSummary?.Files.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, IoSummaryFile>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<VolatileFiles.FileChange>();
        foreach (string path in canonical.Select(eventRow => eventRow.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            bool modified = false;
            bool idChanged = false;
            long mtimeTicks = 0;
            previousFiles.TryGetValue(path, out IoSummaryFile? before);
            currentFiles.TryGetValue(path, out IoSummaryFile? after);
            bool comparedMetadata = false;
            if (before is not null && after is not null)
            {
                idChanged = before.FileReference != 0 && after.FileReference != 0 && before.FileReference != after.FileReference;
                if (before.Size >= 0 && after.Size >= 0 && before.MTimeTicks >= 0 && after.MTimeTicks >= 0)
                {
                    modified = before.Size != after.Size || before.MTimeTicks != after.MTimeTicks;
                    mtimeTicks = after.MTimeTicks;
                    comparedMetadata = true;
                }
            }

            if (!comparedMetadata && since is { } at && CurrentMTimeTicks(path) is { } currentWriteTicks)
            {
                modified = currentWriteTicks > at.UtcDateTime.Ticks;
                mtimeTicks = currentWriteTicks;
            }

            ulong? currentReference = after is { FileReference: > 0 }
                ? after.FileReference
                : before is { FileReference: > 0 } ? _env.FileReference(path) : null;
            idChanged |= before is { FileReference: > 0 } && currentReference is { } reference && before.FileReference != reference;
            if (modified || idChanged)
            {
                changes.Add(new VolatileFiles.FileChange(path, mtimeTicks, modified, idChanged));
            }
        }

        bool? NeighborExists(string path)
        {
            try
            {
                return _env.FileExists(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        return VolatileFiles.ClassifyChanges(written, canonical.Select(eventRow => eventRow.Path), NeighborExists, changes);
    }

    private long? CurrentMTimeTicks(string path)
    {
        try
        {
            if (_env.FileWriteTime(path) is { } writeTime)
            {
                return writeTime.UtcDateTime.Ticks;
            }

            return Fingerprint.UnixEpochTicks + _env.Stat(path).MtimeNs / 100;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // 표시 파일에 합칩니다 (임시 파일을 거쳐 한 번에 바꿔 씀). 실패해도 이미 저장한 추적 기록은 그대로: 표시는 힌트일 뿐.
    private void SaveVolatile(GameSettings g, Dictionary<string, string> marks)
    {
        if (marks.Count == 0)
        {
            return;
        }

        try
        {
            _log.Info($"{g.Name}: {marks.Count} volatile file(s) marked from the trace ({MergeVolatile(g, marks)} in total)");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: volatile file marks not saved ({e.GetType().Name})");
        }
    }

    /// 표시를 표시 파일에 합쳐 쓰고 (임시 파일을 거쳐 한 번에 바꿔 씀) 합친 뒤의 표시 수를 돌려줍니다.
    internal static int MergeVolatile(GameSettings g, IReadOnlyDictionary<string, string> marks, Func<bool>? cancelled = null)
    {
        void CheckCancelled()
        {
            if (cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException();
            }
        }

        CheckCancelled();
        string path = VolatilePath(g);
        var all = new Dictionary<string, string>(ReadVolatile(path), StringComparer.OrdinalIgnoreCase);
        foreach ((string file, string why) in marks)
        {
            CheckCancelled();
            all[file] = why;
        }

        var o = new JObject();
        foreach ((string file, string why) in all.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            o.Add(file, why);
        }

        string temp = path + ".tmp";
        byte[] bytes = PyJson.Utf8.GetBytes(PyJson.Dumps(o, indent: 1));
        CheckCancelled();
        File.WriteAllBytes(temp, bytes);
        try
        {
            CheckCancelled();
        }
        catch (OperationCanceledException)
        {
            File.Delete(temp);
            throw;
        }

        File.Move(temp, path, true);
        return all.Count;
    }

    // 작업을 BelowNormal 스레드에서 돌리고 끝날 때까지 기다립니다. 예외는 호출한 쪽으로 다시 던집니다.
    private static void RunBelowNormal(Action work)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                error = e;
            }
        })
        { Priority = ThreadPriority.BelowNormal, IsBackground = true };
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }
    }

    // 두 번째 이후 플레이: runN.json 으로 저장하고, 유효한 run 과 기존 원시 병합본의 블록 합집합 (최신 회차가 앞) 을 임시 파일로 바꿔 씁니다.
    // 읽기량이 MinRunBytes 미만인 옛 run (옛 형식에서 옮긴 run1 제외) 은 합집합에 넣지 않습니다. 이번 병합이 더한 새 고유 블록은 작은 메타로 남김.
    private void Merge(GameSettings g, List<TraceEvent> canonical, int number, IReadOnlyList<StageMark> stageMarks)
    {
        string raw = RawTracePath(g);
        var standaloneSummaries = new List<(string Path, IoSummary Summary)>();
        foreach (string standalone in IoSummaryStore.StandalonePaths(raw))
        {
            if (!File.Exists(standalone))
            {
                continue;
            }

            if (IoSummaryStore.ReadStandaloneForRaw(standalone, raw) is { } summary)
            {
                standaloneSummaries.Add((standalone, summary));
            }
            else
            {
                DeleteIoSidecar(standalone);
            }
        }

        InvalidateStageIndex(g);
        DeleteIoSidecar(IoSummaryStore.RunPath(raw));
        string first = TraceWriter.RunPath(raw, 1);
        bool legacy = number == 2 && !_env.FileExists(first); // run 파일 없이 원시 추적 기록만 있던 게임: 그 추적 기록이 run1 (호환: 크기와 무관하게 유효)
        if (legacy)
        {
            File.Copy(raw, first, true);
            SaveLegacyRun1Mark(g);
        }

        bool run1Valid = legacy || _env.FileExists(LegacyRun1Path(g));

        string currentRun = TraceWriter.RunPath(raw, number);
        DeleteIoSidecar(IoSummaryStore.RunPath(currentRun));
        DeletePerReadDiskLog(currentRun);
        TraceWriter.WriteFile(currentRun, canonical);
        SaveStageMarks(g, number, stageMarks);
        var previous = new List<IReadOnlyList<TraceEvent>>();
        var stageRuns = new List<(IReadOnlyList<TraceEvent> Events, IReadOnlyList<StageMark> Marks)> { (canonical, stageMarks) };
        for (int i = number - 1; i >= 1; i--)
        {
            string file = TraceWriter.RunPath(raw, i);
            if (!_env.FileExists(file))
            {
                continue; // 끊긴 번호
            }

            List<TraceEvent> events = JsonRead.ReadFile(file) is List<object?> rows ? [.. rows.Select(TraceEvents.FromJson)] : throw new PyValueException("bad trace file");
            if (run1Valid && i == 1 || events.Sum(e => e.Length) >= MinRunBytes)
            {
                previous.Add(events);
                if (TraceStageIndex.ReadMarks(file) is { } marks)
                {
                    stageRuns.Add((events, marks));
                }
            }
        }

        if (_env.FileExists(raw) && _env.FileExists(RotatedMarkPath(g))) // 지운 회차가 있을 때만 병합본을 기준으로 유지 (아니면 옛 버전의 블록·짧은 무효 회차가 병합본에서 빠질 수 있게 run 들로만 만듦)
        {
            List<TraceEvent> merged = JsonRead.ReadFile(raw) is List<object?> rows ? [.. rows.Select(TraceEvents.FromJson)] : throw new PyValueException("bad trace file");
            previous.Add(merged);
        }

        List<TraceEvent> union = TraceWriter.Union([canonical, .. previous]);
        string temp = raw + ".tmp";
        TraceWriter.WriteFile(temp, union);
        File.Move(temp, raw, true);
        RebindStandaloneSummaries(raw, standaloneSummaries);
        SaveStageIndex(g, stageRuns);
        SaveMergeMeta(g, number, (union.Count - TraceWriter.Union(previous).Count) * TraceWriter.Block >> 20);
        TracePhases.Recount(g, MinRunBytes); // 새 회차를 반영한 common 구분을 미리 남김 (예열 때 큰 run 파일을 읽지 않게)
    }

    // 단독 집계의 지문을 새 병합본에 맞춰 다시 씁니다. 부가 파일이라 다시 쓰지 못해도 (다른 프로그램이 열어 둔 경우 등) 경고만 남기고 병합의 뒤 단계를 계속합니다.
    // 다시 쓰지 못한 집계는 옛 지문으로 남아 유효한 집계로 읽히지 않습니다.
    private void RebindStandaloneSummaries(string raw, List<(string Path, IoSummary Summary)> summaries)
    {
        if (summaries.Count == 0)
        {
            return;
        }

        string rawFingerprint;
        try
        {
            rawFingerprint = IoSummaryStore.RawFingerprint(raw);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"I/O summary files not rewritten ({e.GetType().Name}): the merged trace could not be read");
            return;
        }

        foreach ((string path, IoSummary summary) in summaries)
        {
            try
            {
                IoSummaryStore.Write(path, summary with { RawFingerprint = rawFingerprint });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"I/O summary file not rewritten ({e.GetType().Name}): {Path.GetFileName(path)}");
            }
        }
    }

    // run 파일 한도에 닿으면 병합본에 이미 든 가장 오래된 회차를 지우고 나머지 번호를 당깁니다.
    private void CompactRunsForRelearn(GameSettings g)
    {
        string raw = RawTracePath(g);
        if (TraceFingerprint(raw) is null)
        {
            throw new PyValueException("bad merged trace file");
        }

        if (!ClearLegacyRun1Mark(g))
        {
            throw new IOException("could not clear legacy trace marker before run rotation");
        }

        int oldest = Enumerable.Range(1, MaxRunFiles).FirstOrDefault(number => _env.FileExists(TraceWriter.RunPath(raw, number)));
        if (oldest == 0)
        {
            throw new IOException("no run file to replace");
        }

        File.WriteAllText(RotatedMarkPath(g), "1"); // 지우기 전에 표지부터: 못 쓰면 예외로 지우지 않음
        string oldestRun = TraceWriter.RunPath(raw, oldest);
        File.Delete(oldestRun); // 기존 원시 병합본이 이 회차의 블록을 보존
        DeleteIfExists(TraceStageIndex.RunMarksPath(oldestRun));
        DeleteIoSidecar(IoSummaryStore.RunPath(oldestRun));
        DeletePerReadDiskLog(oldestRun);
        DeleteIoSidecar(IoSummaryStore.TriedPath(raw)); // 지운 회차의 집계가 마지막 것이었으면 다시 추가 추적할 수 있음
        int target = 1;
        for (int number = 1; number <= MaxRunFiles; number++)
        {
            string source = TraceWriter.RunPath(raw, number);
            if (!_env.FileExists(source))
            {
                continue;
            }

            string destination = TraceWriter.RunPath(raw, target++);
            if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(source, destination, true);
                string sourceMarks = TraceStageIndex.RunMarksPath(source);
                string destinationMarks = TraceStageIndex.RunMarksPath(destination);
                if (File.Exists(sourceMarks))
                {
                    File.Move(sourceMarks, destinationMarks, true);
                }
                else
                {
                    DeleteIfExists(destinationMarks);
                }

                MoveIoSidecar(IoSummaryStore.RunPath(source), IoSummaryStore.RunPath(destination));
                MovePerReadDiskLog(source, destination);
            }
        }

        _log.Info($"{g.Name}: rotated trace run files to keep the merged base and allow relearning");
    }

    private void InvalidateStageIndex(GameSettings g)
    {
        try
        {
            DeleteIfExists(TraceStageIndex.IndexPath(RawTracePath(g)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: old stage index not removed ({e.GetType().Name})"); // 부가 파일 때문에 본 기록을 잃지 않음: 낡은 색인은 원시 추적이 바뀌면 읽을 때 무시됨
        }
    }

    private void SaveStageMarks(GameSettings g, int number, IReadOnlyList<StageMark> marks)
    {
        try
        {
            TraceStageIndex.WriteMarks(TraceWriter.RunPath(RawTracePath(g), number), marks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: stage marks not saved ({e.GetType().Name})");
        }
    }

    private void SaveStageIndex(GameSettings g, IReadOnlyList<(IReadOnlyList<TraceEvent> Events, IReadOnlyList<StageMark> Marks)> runsNewestFirst)
    {
        try
        {
            if (TraceStageIndex.Build(runsNewestFirst) is { } index)
            {
                TraceStageIndex.Write(TraceStageIndex.IndexPath(RawTracePath(g)), index);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: stage index not saved ({e.GetType().Name})");
        }
    }

    // 집계 곁 파일은 부가 파일입니다: 지우거나 옮기지 못해도 경고만 남기고 원시 추적의 저장·병합·회전은 계속합니다 (낡은 곁 파일은 원시 지문이 달라 읽을 때 무효).
    private void DeleteIoSidecar(string path)
    {
        try
        {
            DeleteIfExists(path);
            DeleteIfExists(IoSummaryStore.InvalidPath(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"I/O summary file not removed ({e.GetType().Name}): {Path.GetFileName(path)}");
        }
    }

    private void MoveIoSidecar(string source, string destination)
    {
        try
        {
            if (File.Exists(source))
            {
                IoSummaryStore.MoveSummary(source, destination, (moved, to) => File.Move(moved, to, true));
            }
            else
            {
                DeleteIfExists(destination);
                DeleteIfExists(IoSummaryStore.InvalidPath(destination));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"I/O summary file not moved ({e.GetType().Name}): {Path.GetFileName(source)}");
        }
    }

    private void DeletePerReadDiskLog(string runPath)
    {
        try
        {
            DeleteIfExists(PerReadDiskReadLogStore.RunPath(runPath));
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"per-read disk log not removed ({e.GetType().Name}): {Path.GetFileName(runPath)}");
        }
    }

    private void MovePerReadDiskLog(string sourceRunPath, string destinationRunPath)
    {
        string source = PerReadDiskReadLogStore.RunPath(sourceRunPath);
        string destination = PerReadDiskReadLogStore.RunPath(destinationRunPath);
        try
        {
            if (File.Exists(source))
            {
                File.Move(source, destination, true);
            }
            else
            {
                DeleteIfExists(destination);
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"per-read disk log not moved ({e.GetType().Name}): {Path.GetFileName(sourceRunPath)}");
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private bool ClearLegacyRun1Mark(GameSettings g)
    {
        try
        {
            foreach (string path in new[] { LegacyRun1Path(g), RotatedMarkPath(g) }) // 새 첫 기록은 회차 교체 표지도 함께 지움 (교체 쪽은 지운 뒤 다시 씀)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: legacy run1 mark not removed ({e.GetType().Name}), first trace not saved");
            return false;
        }
    }

    // 못 쓰면 이번 병합만 run1 을 유효로 보고, 이후에는 기존 동작 (64 MiB 미만이면 무효) 으로 돌아감.
    private void SaveLegacyRun1Mark(GameSettings g)
    {
        try
        {
            string path = LegacyRun1Path(g);
            string temp = path + ".tmp";
            File.WriteAllText(temp, "1");
            File.Move(temp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: legacy run1 mark not saved ({e.GetType().Name})");
        }
    }

    // 힌트일 뿐: 못 써도 병합은 그대로 (메타가 없으면 추가 수집은 기존 정책으로 돌아감).
    private void SaveMergeMeta(GameSettings g, int number, long newMib)
    {
        try
        {
            var o = new JObject { { "run", (long)number }, { "new_mib", newMib } };
            string path = MergeMetaPath(g);
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, PyJson.Utf8.GetBytes(PyJson.Dumps(o, indent: 1)));
            File.Move(temp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"{g.Name}: merge note not saved ({e.GetType().Name})");
        }
    }

    // 세션이 멈춘 뒤 선행 읽기를 끝내고 결과를 남깁니다 (Dispose 는 작업자 스레드를 기다림).
    private static IReadOnlyList<TraceRecord> StopSession(Run run)
    {
        if (run.Session is not { } session)
        {
            return run.Records;
        }

        IReadOnlyList<TraceRecord> records = session.Stop();
        run.EventsLost = session.EventsLost;
        run.IoRequests = run.IoObservationDiscarded ? null : session.IoRequests;
        if (run.IoRequests is { DiskIo: { } diskIo } ioRequests && run.Ring?.StopReason is { } stopReason)
        {
            run.IoRequests = ioRequests with { DiskIo = diskIo with { StopReason = stopReason } };
        }

        if (run.IoRequests is { DiskIo: { } lostDiskIo } lostRequests && session.LostSeconds.Count > 0)
        {
            run.IoRequests = lostRequests with { DiskIo = lostDiskIo with { LostBySecond = session.LostSeconds } }; // 유실이 생긴 초를 초별 디스크 파일의 열로 남김
        }

        run.FileEvents = run.IoObservationDiscarded ? null : session.FileEvents;
        if (run.IoObservationDiscarded)
        {
            session.FileEvents?.Dispose();
        }

        run.PerReadDiskReads = run.IoObservationDiscarded ? null : session.PerReadDiskReads;
        run.PerReadReadCount = run.PerReadDiskReads?.Reads.Count ?? 0;
        run.PerReadDroppedReads = run.PerReadDiskReads?.DroppedReads ?? 0;
        if (run.IoObservationDiscarded)
        {
            session.PerReadDiskReads?.Release();
        }

        try
        {
            session.Dispose();
        }
        catch
        {
            // Stop already confirmed that ETW released the session.
        }

        run.Session = null;
        run.Records.AddRange(records);
        return run.Records;
    }

    private void EndLearn(Run run)
    {
        if (run.LearningEnded)
        {
            return;
        }

        run.LearningEnded = true;
        if (run.Learn is not { } learn)
        {
            return;
        }

        learn.Dispose();
        _log.Info($"{run.Game.Name}: learn ended, {AutoLearn.Summary(learn.Stats)}");
    }

    private enum LoadPhaseOutcome { Skipped, Cancelled, Failed, Built }

    private sealed record WrittenSizeWork(GameSettings Game, string Session, bool Traced);

    private sealed record JournalWork(GameSettings Game, IReadOnlyList<string> Paths);

    private sealed class Run(GameSettings game, IAutoTrace session, DateTimeOffset startedAt, GameExitTracker exits, PlayOrigin playOrigin,
        PlayIdentity? playIdentity = null)
    {
        private int _endRequested;
        private string? _targetStart;

        public GameSettings Game { get; } = game;

        private IAutoTrace? _session = session;
        private bool _ringReleased;

        /// 세션 (없으면 null). 세션을 버리는 모든 경로 (정상 종료, 시작 실패 뒤 정리, 실행 중 안티치트 차단, 서비스 종료) 가 null 로 두므로, 그때 요청 링 버퍼를 닫고 보관소에서 제거합니다 (남은 링 버퍼로 다음 플레이에 기록이 생기지 않게).
        public IAutoTrace? Session
        {
            get => _session;
            set
            {
                _session = value;
                if (value is null)
                {
                    SessionStoppedTick ??= Ticks();
                }

                if (value is null && !_ringReleased && Ring is { } ring)
                {
                    _ringReleased = true;
                    ReleaseRing?.Invoke(ring);
                }
            }
        }

        /// 이 실행의 디스크 요청 링 버퍼 (입출력 요약을 켠 실행만) 와 그것을 닫고 제거하는 동작.
        public DiskRequestRing? Ring { get; init; }

        public Action<DiskRequestRing>? ReleaseRing { get; init; }

        /// 틱 시계와, 세션을 버려 수집이 멈춘 시각 (멈춘 직후의 금지 게임 시작 알림을 겹친 것으로 보는 기준).
        public Func<long> Ticks { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp;

        public long? SessionStoppedTick { get; private set; }

        public List<TraceRecord> Records { get; } = [];

        public DateTimeOffset StartedAt { get; } = startedAt;

        public PlayOrigin PlayOrigin { get; } = playOrigin;

        public GameExitTracker Exits { get; } = exits;

        public Dictionary<int, long> Last { get; } = [];

        public bool Primed { get; set; }

        public long Read { get; set; }

        /// 기본 읽기 캡의 계산값 (MiB), 아직 안 구했으면 null.
        public int? AutoCapMib { get; set; }

        /// 첫 실행 선행 읽기 (auto.learn 이 켜졌을 때).
        public ReadAhead? Learn { get; init; }

        public bool LearningEnded { get; set; }

        public bool InitialWindowEnded { get; set; }

        public bool IoSummaryEnabled { get; init; }

        /// 읽기량 표본이 연속으로 실패한 횟수와 첫 실패 시각 (성공하면 지움).
        public int SampleFailures { get; set; }

        public DateTimeOffset? FirstSampleFailureAt { get; set; }

        /// 가장 오래된 회차를 새 회차를 게시할 때 지워야 하는지 (회차 수 상한에서 다시 학습할 때).
        public bool CompactBeforePublish { get; set; }

        /// 금지 게임과 겹쳐 디스크 요약·쓰기 기록을 버리는 중 (이미 확정된 원시 기록은 지킴).
        public bool IoObservationDiscarded { get; set; }

        public bool RawEnded { get; set; }

        public string? RawWhy { get; set; }

        /// 세션을 멈춘 뒤의 디스크 읽기 요청 표, 그리고 끝난 뒤 파일 배치로 바꾼 집계 (바꾸기를 이미 해 봤는지도).
        public IoRequestSnapshot? IoRequests { get; set; }

        public long EventsLost { get; set; }

        public int PerReadReadCount { get; set; }

        public long PerReadDroppedReads { get; set; }

        /// 읽기별 기록의 버퍼를 보유한 스냅샷: 쓰기 스레드나 버리는 쪽이 Interlocked 로 한 번만 가져가 예산을 돌려줌 (그래서 필드).
        public PerReadDiskReadSnapshot? PerReadDiskReads;

        /// 이 플레이의 파일 수준 이벤트 (진단 플레이만, 저장하거나 버리면 null).
        public FileEventSnapshot? FileEvents;

        public IoReadLayout? IoReadLayout { get; set; }

        /// 이 플레이가 회차 (원시 추적 기록·병합) 로 저장됐는가: 읽기별 기록은 저장된 회차에만 붙음.
        public bool TraceSaved { get; set; }

        /// 읽기별 기록 쓰기를 이미 맡겼는지 (_lock 으로 보호).
        public bool PerReadDiskLogQueued { get; set; }

        public IoSummary? IoSummary { get; set; }

        public bool IoSummaryResolved { get; set; }

        /// 디스크 쓰기 초별 요약을 이미 저장했는지.
        public bool DiskIoSaved { get; set; }

        public bool IoSummaryWriteFailed { get; set; }

        public bool PostGamePauseLogged { get; set; }

        public bool LoadRefillRebuilt { get; set; }

        public bool UnbufferedRebuilt { get; set; }

        public bool RankedRebuilt { get; set; }

        public bool LoadPhasesRebuilt { get; set; }

        public bool DiagnosticMatchRefreshPending { get; set; }

        public bool OrbitScheduled { get; set; }

        public bool ShadowScheduled { get; set; }

        public List<TraceEvent>? Canonical { get; set; }

        public string? ReplanGeneration { get; set; }

        /// Finish 가 세션을 멈추기 시작했음 (_lock 으로 보호).
        public bool Finishing { get; set; }

        public bool IoSummaryLogged { get; set; }

        /// 이 플레이의 식별자 (미룬 I/O 집계를 만들 때 집계의 식별자로 씀).
        public string PlaySession { get; } = playIdentity?.SessionId ?? Guid.NewGuid().ToString("N");

        public string PlayFileStem { get; set; } = playIdentity?.FileStem ?? PlaySeriesFile.StemFor(game.Name, playOrigin.StartedAtUtc);

        public long? PlayEndTick { get; set; } = playIdentity?.EndedAtTick;

        public int LateWindowsStarted { get; set; }

        public DateTimeOffset NextLateWindowAt { get; set; }

        public DateTimeOffset? LateWindowStartedAt { get; set; }

        /// 읽기를 모으는 구간 안인가: 첫 창, 또는 열려 있는 후반 창.
        public bool Collecting => !InitialWindowEnded || LateWindowStartedAt is not null;

        /// 이 플레이가 몇 번째 기록인가 (1 = 첫 기록).
        public int Number { get; init; } = 1;

        /// 시작할 때 원시 추적 기록의 수정 시각 (없으면 null). 저장할 때 달라졌으면 그 사이 정리가 파일을 고친 것이라 이 회차 기록은 쓰지 않습니다.
        public DateTimeOffset? RawWrittenAtStart { get; set; }

        /// 잠금이 바빠 저장을 미룬 적이 있는지 (알림은 처음 한 번만).
        public bool LockWaitLogged { get; set; }

        public DateTimeOffset LastStatusAt { get; set; } = startedAt;

        /// 상한에 닿아 세션을 멈춘 뒤 아직 저장하지 않은 기록과 멈춘 사유 (게임이 끝난 뒤 저장).
        public IReadOnlyList<TraceRecord>? Held { get; set; }

        public string Why { get; set; } = string.Empty;

        /// 저장 중이면 true (다른 스레드가 같은 기록을 두 번 저장하지 않게).
        public bool Saving { get; set; }

        /// 보류 기록의 실제 저장이 끝나 목록에서 빠질 때 알림.
        public TaskCompletionSource<bool> SaveFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Exited { get; set; }

        public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// 세션을 멈추고 단일 커널 슬롯을 놓았을 때 알립니다 (디스크 진단을 원시 추적이 선점할 때).
        public TaskCompletionSource<bool> SlotReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// 원시 추적 기록 파일을 만들지 않는 디스크 진단 세션인가.
        public bool DiskReadLogOnly { get; init; }

        /// 허용된 원시 추적이 이 세션의 슬롯을 선점하려고 합니다.
        public bool DiskHandoffRequested { get; set; }

        /// 이 진단 세션에 해당하는 플레이 기록이 종료됐습니다.
        public bool DiskPlayExitRequested { get; set; }

        public bool PlayIdentityFinalized { get; set; }

        public string? StickyDiscardReason { get; set; }

        public bool EndRequested => Volatile.Read(ref _endRequested) != 0;

        public void RequestEnd() => Interlocked.Exchange(ref _endRequested, 1);

        /// 등록 실행 파일이 새로 시작함 (추적 기록 루프가 TakeTargetStart 로 가져가 후반 창을 엽니다).
        public void NoteTargetStart(string exe) => Volatile.Write(ref _targetStart, exe);

        public string? TakeTargetStart() => Interlocked.Exchange(ref _targetStart, null);
    }
}
