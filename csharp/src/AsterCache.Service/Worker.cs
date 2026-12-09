using System.Diagnostics;
using System.Threading.Channels;
using AsterCache.Core.Discovery;
using AsterCache.Core.Logging;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;
using Microsoft.Extensions.Hosting;

namespace AsterCache.Service;

/// 서비스 본체: 프로세스 시작 감지 → 스트림, 주기 배치 검사 → 재적용, 자동 모드 (발견·추적·첫 재배치), 설정 다시 읽기.
/// 임의 경로·명령을 받는 IPC 는 없습니다 (설정 파일과 계획 폴더만 읽음).
public sealed class Worker : BackgroundService
{
    private readonly LayoutCheckAdvance _layoutAdvance = new();

    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CheckTick = TimeSpan.FromSeconds(30);
    // 부팅 조용 구간에 계기 예열을 보류해 둔 동안만 풀림 판정을 이 주기로 돎 (서비스 시작 예열 게이트 Prewarmer.GateStep 과 같음). 그 밖에는 CheckTick 그대로.
    private static readonly TimeSpan BootGateStep = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ResumeRetry = TimeSpan.FromMinutes(5);

    private readonly ILog _log;
    private readonly GameDispatcher _dispatcher;
    private readonly ReapplyChecker _checker;
    private readonly ReapplyGate _gate;
    private readonly Prewarmer? _prewarm;
    private readonly AutoMode? _auto;
    private readonly SettingsReloader? _reload;
    private readonly KeepAwake? _keepAwake;
    private readonly RiotPhaseWatcher? _riot;
    private readonly PlayRecorder? _playRecorder;
    private readonly BackgroundYield? _yieldRecovery; // 이전 판이 남긴 우선순위 복구는 시작 때 한 번 돎 (새로 낮추지는 않음)
    private readonly QuickExitGuard? _quickExit;
    private readonly ResidentPlanExporter? _residentPlan;
    private readonly bool _recordOnly;
    private readonly Action<CancellationToken>? _cleanTraceArchives;
    private readonly DiskReadCoordinator _coordinator;
    private readonly object _watchLock = new();
    private readonly QueuedStarts _queuedStarts = new(); // 디스패처 대기열의 게임별 시작 수 (스트림이 다른 게임의 시작이 기다리는지 봄)
    private readonly object _gameStateLock = new();
    private volatile AsterSettings _settings;
    private (IProcessWatcher Primary, IProcessWatcher? Fallback) _watchers;
    private string _watchKey;
    private CancellationTokenSource? _generation;
    private bool _restart;
    private int _maintaining;
    private readonly TickProfile _tickProfile;
    private readonly GameExitTracker _exits;
    private readonly SessionReads _reads = new();
    private readonly BootQuiet _quiet;
    private readonly object _heldLock = new();
    private CancellationTokenSource _tickWake = new(); // 취소하면 지금 기다리는 주기 대기가 일찍 끝남 (보류한 트리거가 들어왔을 때), 취소할 때마다 새것으로 바꿈
    private readonly List<ProcessStart> _heldTriggers = []; // 부팅 조용 구간에 보류한 계기 (게임 exe 가 아닌 트리거), _heldLock 으로 보호
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<(string Game, int Pid), (ProcessStart Start, ChannelWriter<ProcessStart> Writer)> _dormantStarts = []; // 휴면 실행의 프로세스별 시작 이벤트: 10분 넘게 이어지면 이것으로 시작 처리를 다시 함, _gameStateLock 으로 보호
    private readonly Dictionary<string, long> _latestStart = new(StringComparer.OrdinalIgnoreCase); // 게임별 가장 최근 시작의 일련번호, _gameStateLock 으로 보호
    private long _startSeq;
    private readonly Dictionary<string, string> _reapplyHold = new(StringComparer.Ordinal); // 게임 정책·재배치 시간대로 재적용을 미룬 사유 (바뀔 때만 로그), 재적용 주기 스레드에서만 씀

    internal bool IsRecordOnly => _recordOnly;

    public Worker(AsterSettings settings, ILog log, IProcessWatcher primary, IProcessWatcher? fallback, IGameStreamer streamer, ReapplyChecker checker,
        ReapplyGate? gate = null, Prewarmer? prewarm = null, AutoMode? auto = null, SettingsReloader? reload = null, KeepAwake? keepAwake = null, DispatchEnv? dispatchEnv = null,
        RiotPhaseWatcher? riot = null, BootQuiet? quiet = null, DiskReadCoordinator? coordinator = null, PlayRecorder? playRecorder = null, Func<DateTimeOffset>? now = null, BackgroundYield? backgroundYield = null, QuickExitGuard? quickExit = null,
        ResidentPlanExporter? residentPlan = null, bool recordOnly = false, Action<CancellationToken>? cleanTraceArchives = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _tickProfile = new TickProfile(log, "reapply tick");
        _exits = new GameExitTracker(_now);
        _coordinator = coordinator ?? new DiskReadCoordinator(AsterCache.Windows.VolumeDisks.Shared, log);
        _recordOnly = recordOnly;
        _cleanTraceArchives = cleanTraceArchives;
        _prewarm = recordOnly ? null : prewarm;
        _prewarm?.SetDiskReadCoordinator(_coordinator);
        _prewarm?.SetAuto(settings.Auto);
        _prewarm?.SetGames(settings.Games); // 고정이 첫 유지 주기 전에도 같은 디스크의 다른 등록 게임을 알도록
        _auto = auto;
        _auto?.SetDiskReadCoordinator(_coordinator);
        _auto?.SetGameExitTracker(_exits);
        _prewarm?.SetGameExitTracker(_exits);
        _reload = reload;
        _playRecorder = playRecorder;
        _yieldRecovery = backgroundYield;
        _quickExit = quickExit;
        _residentPlan = residentPlan;
        _settings = settings;
        _keepAwake = keepAwake ?? (auto is null ? null : new KeepAwake(KeepAwakeEnv.Create(auto.Status.Plays), log, () => _settings, _coordinator)); // 자동 모드가 있는 진짜 서비스에서만 기본으로 켬
        _keepAwake?.SetDiskReadCoordinator(_coordinator);
        if (_prewarm is not null && auto is not null)
        {
            AutoStatus status = auto.Status;
            _prewarm.PostUpdateWait = g => AutoRelocator.PostUpdateWait(status, _settings.Auto, g.Name, DateTimeOffset.UtcNow);
            _prewarm.ReplanStart = g => AutoRelocator.Replanning(status, g.Name)?.At;
            _prewarm.ReplanKept = g => _settings.Auto.Enabled && AutoRelocator.ReplanKept(status, g.Name); // 자동 모드가 꺼지면 재계획이 돌지 않으므로 보류하지 않음 (설정을 다시 읽어도 최신 값)
            _prewarm.Relocating = name => status.Get(name)?.Stage == AutoStage.Relocating;
            _prewarm.HasPlayed = auto.HasPlayed;
            _prewarm.WarmRank = auto.WarmRank;
        }

        if (_prewarm is not null && playRecorder is not null)
        {
            _prewarm.Footprint = playRecorder.Footprint; // 게임이 실행 뒤 잡는 메모리 (플레이 기록의 최근 중앙값)
            _prewarm.LoadPhases = playRecorder.LoadPhases; // 게임 안 로딩 판정: 로딩인 동안 게임 중 디스크 읽기를 미룸
        }

        _log = log;
        _riot = recordOnly ? null : riot ?? (_prewarm is null ? null : new RiotPhaseWatcher(() => _settings, RiotWatchEnv.Create(_prewarm), log)); // 설정 riot.champ_select_prewarm 이 꺼져 있으면 아무것도 부르지 않고 기다림
        DiskActivity.Log = log;
        _watchers = (primary, fallback);
        _watchKey = WatchKey(settings);
        LogWatcherOverride(settings);
        DispatchEnv dispatch = dispatchEnv ?? new DispatchEnv();
        _dispatcher = new GameDispatcher(settings.Games, streamer, log, env: dispatch with
        {
            RestreamCooldownMin = () => _settings.Auto.RestreamCooldownMin,
            StartStreamCapSeconds = () => _settings.Auto.StartStreamCapSeconds,
            StartStreamEnabled = () => _settings.Auto.StartStreamEnabled,
            LoadPhasePrewarmEnabled = () => _settings.Auto.LoadPhasePrewarmEnabled,
            TraceBlocked = g => Detected.Of(g) is not null, // 추적이 금지된 게임 (등록값 또는 폴더 탐지): 범위 목록을 만드는 쪽·쓰는 쪽 모두 같은 게이트
            AutoTraceOnly = g => _auto?.IsAutoTraceScopedKind(g) == true, // 등록값이나 탐지값에 두 종류의 증거가 있으면 더 엄한 증거가 함께 있어도 막음
            OtherGameQueued = _queuedStarts.AnyOther,
            IsWarm = _prewarm is null ? dispatch.IsWarm : _prewarm.AlreadyWarm,
            RecentWarmProbeAt = _prewarm is null ? dispatch.RecentWarmProbeAt : _prewarm.RecentWarmProbeAt,
            RecentWarmProbeMinutes = () => _settings.Auto.RewarmMinutes,
            BackingOff = quickExit is null ? dispatch.BackingOff : quickExit.IsBackingOff,
        }, coordinator: _coordinator, streamResult: _playRecorder is null ? null : (start, result) => _playRecorder.RecordStartStream(start, result)); // 설정을 다시 읽어도 최신 값
        Func<bool> phaseEnabled = () => _settings.Auto.LoadPhasePrewarmEnabled;
        Func<GameSettings, bool> traceBlocked = g => Detected.Of(g) is not null;
        LoadPhasePlans.Connect(phaseEnabled, traceBlocked); // 예열 목록 (런처 신호 예열·재예열 점검) 을 구간별 범위 목록으로 바꿈: 꺼짐·추적 금지 게임이면 범위 목록 파일을 조회하지 않음
        _dispatcher.PhaseSets = g => LoadPhasePlans.SetsOf(g, phaseEnabled, traceBlocked);
        _dispatcher.LoadPhases = playRecorder?.LoadPhases; // 스트림의 읽기와 종료 로그를 플레이 기록이 이미 모은 디스크 값과 이음
        _checker = checker;
        _gate = gate ?? new ReapplyGate();
        _quiet = quiet ?? BootQuiet.Real(log, () => _settings.Games, () => _prewarm?.UptimeMs() ?? Environment.TickCount64); // 부팅 조용 구간 (테스트는 주입)
    }

    /// 설정이 etw 이고 관리자면 ETW (실패하면 폴링으로 내려감), 아니면 폴링 (기본).
    public static (IProcessWatcher Primary, IProcessWatcher? Fallback) ChooseWatchers(AsterSettings s, bool admin)
    {
        IEnumerable<string> names = WatchNames(s, SystemMemory.TotalBytes()).Distinct(StringComparer.OrdinalIgnoreCase);
        var polling = new PollingProcessWatcher(names, TimeSpan.FromMilliseconds(s.PollMs));
        return admin && EffectiveWatcher(s) == "etw" ? (new EtwProcessWatcher(names), polling) : (polling, null);
    }

    private static readonly TraceBlockCache Detected = new(dir => AutoEnv.DetectAntiCheat(dir)); // 폴더 탐지는 etw 일 때만, 게임당 한 번 (캐시)

    /// 등록된 게임 중 안티치트 (추적 금지) 게임이 하나라도 있으면 설정과 무관하게 poll: ETW 커널 세션을 안티치트 게임 옆에 열지 않음.
    /// 등록값이 없는 게임은 폴더 이름으로 탐지한 결과를 봄 (추적 금지 판정과 같은 규칙: 탐지 실패 "unknown" 도 금지). blocker 는 테스트가 탐지를 바꿔 끼움.
    public static string EffectiveWatcher(AsterSettings s, Func<GameSettings, string?>? blocker = null) =>
        s.Watcher == "etw" && s.Games.Any(g => AntiCheat.ForbidsTrace(g.AntiCheat) || AntiCheat.ForbidsTrace((blocker ?? Detected.Of)(g))) ? "poll" : s.Watcher;

    private void LogWatcherOverride(AsterSettings s)
    {
        if (s.Watcher != EffectiveWatcher(s))
        {
            _log.Info("process watcher: poll (anti-cheat game registered)");
        }
    }

    // 감시할 이름: 게임 exe 와 트리거, 그리고 고정을 켠 게임이 있으면 런처 전체 (런처가 시작되면 고정을 해제하기 위해).
    public static IEnumerable<string> WatchNames(AsterSettings s, long physicalRamBytes = 0) =>
        s.Games.SelectMany(g => g.ExeNames.Concat(g.Prewarm.TriggerExes)).Concat(s.Games.Any(g => PinKeeper.Wanted(g.Prewarm, physicalRamBytes)) ? LauncherExes.All : []);

    // 감시기를 다시 만들어야 하는지 가리는 키: 감시할 이름, 폴링 간격, 감시기 종류.
    private static string WatchKey(AsterSettings s) =>
        $"{EffectiveWatcher(s)}|{s.PollMs}|" + string.Join('|', WatchNames(s, SystemMemory.TotalBytes()).Select(n => n.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal));

    // 시작 때 한 번, 주 루프를 막지 않게 따로 돎. 실패해도 서비스는 계속 (취소는 조용히).
    private void StartTraceArchiveCleanup(CancellationToken stoppingToken)
    {
        if (_cleanTraceArchives is not { } clean)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                clean(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // 종료
            }
            catch (Exception e)
            {
                _log.Warn($"trace archive cleanup failed ({e.GetType().Name}: {e.Message})");
            }
        }, CancellationToken.None);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _coordinator.SetServiceToken(stoppingToken);
        _yieldRecovery?.Recover(); // 직전 실행이 비정상 종료하며 낮춰 둔 우선순위가 있으면 먼저 되돌림
        StartTraceArchiveCleanup(stoppingToken);
        if (_settings.Games.Count == 0 && _auto is null && _reload is null)
        {
            _residentPlan?.Rebuild();
            _log.Info("service started: no games registered, idle (nothing is watched or reapplied)");
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // 종료
            }

            _log.Info("service stopped");
            return;
        }

        _log.Info(_settings.Games.Count == 0
            ? "service started: no games registered yet, waiting for auto discovery or a config change"
            : $"service started: {_settings.Games.Count} game(s), watcher {_watchers.Primary.GetType().Name}");
        NoteGameExits(); // 감시기 시작 전부터 실행 중인 등록 게임도 예열보다 먼저 디스크 양보에 등록
        DiskKinds.LogAtStart(_settings.Games, _log); // 게임 드라이브별 디스크 종류 (진단용 로그)
        if (_prewarm is not null)
        {
            _ = Task.Run(() => RunPrewarm(() =>
            {
                if (_auto is not null)
                {
                    BootProbe.RunReal(_settings, _auto.Status, _log, _auto.WarmToken, _coordinator); // 서비스 시작 예열이 파일을 데우기 전의 콜드 비용 (부팅 뒤 첫 시작일 때만)
                }

                using var startup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _auto?.WarmToken ?? default); // 서비스 종료에도 시작 게이트 대기가 끝나게 (자동 모드가 없으면 WarmToken 이 취소되지 않음)
                _prewarm.RunServiceStart(_auto?.StartupRecent(), startup.Token, _auto is { } am ? g => am.HasPlayed(g.Name) : null,
                    _auto is { } am2 && _settings.Auto.Enabled ? name => am2.Status.LastPlayed().TryGetValue(name, out DateTimeOffset at) ? at : null : null);
            }), CancellationToken.None);
        }

        if (_recordOnly && _auto is not null)
        {
            _ = Task.Run(() => _auto.Tracer.RebuildStaleLoadRefills(stoppingToken), CancellationToken.None);
        }
        else if (_prewarm is not null && _auto is not null)
        {
            _ = Task.Run(() => RunPrewarm(() =>
            {
                using var gateStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _auto.WarmToken);
                if (_prewarm.WaitServiceStartGate(_settings.Games, gateStop.Token)) // 서비스 시작 예열과 같은 대기 조건, 예열과 따로 돌려 서로 막지 않음
                {
                    _auto.Tracer.RebuildStaleLoadRefills(gateStop.Token);
                }
            }), CancellationToken.None);
        }

        var channel = Channel.CreateUnbounded<ProcessStart>();
        var dispatch = Channel.CreateUnbounded<ProcessStart>();
        Task watch = WatchAsync(channel.Writer, stoppingToken);
        Task consume = Task.Run(() => ConsumeAsync(channel.Reader, dispatch.Writer, stoppingToken), CancellationToken.None);
        Task handle = Task.Run(() => DispatchAsync(dispatch.Reader, stoppingToken), CancellationToken.None);
        Task reapply = Task.Run(() => ReapplyLoopAsync(stoppingToken), CancellationToken.None);
        Task reload = Task.Run(() => ReloadLoopAsync(stoppingToken), CancellationToken.None);
        Task keep = Task.Run(() => KeepAwakeLoopAsync(stoppingToken), CancellationToken.None);
        Task residentPlan = _residentPlan is null ? Task.CompletedTask : Task.Run(() => ResidentPlanLoopAsync(stoppingToken), CancellationToken.None);
        Task auto = _auto is null ? Task.CompletedTask : Task.Run(() => _auto.RunAsync(stoppingToken), CancellationToken.None);
        Task riotWatch = _riot is null ? Task.CompletedTask : Task.Run(() => _riot.RunAsync(stoppingToken), CancellationToken.None); // 챔피언 선택 선읽기는 재배치 루프·게임 시작 처리와 따로
        try
        {
            await Task.WhenAll(watch, consume, handle, reapply, reload, auto, keep, riotWatch, residentPlan);
        }
        finally
        {
            _playRecorder?.Dispose();
            _auto?.Shutdown();
            _prewarm?.Shutdown();
            _log.Info("service stopped");
        }
    }

    // 감시기는 설정이 바뀌어 감시할 이름이 달라지면 (Apply) 새로 만들어 다시 돌립니다. 처음부터 끝까지 한 번 돌고 끝나는 경우는 예전과 같습니다.
    private async Task WatchAsync(ChannelWriter<ProcessStart> writer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var generation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                (IProcessWatcher primary, IProcessWatcher? fallback) watchers;
                bool nothingToWatch;
                lock (_watchLock)
                {
                    (_generation, _restart, watchers, nothingToWatch) = (generation, false, _watchers, _settings.Games.Count == 0);
                }

                if (nothingToWatch)
                {
                    await WaitUntilCancelled(generation.Token); // 등록된 게임이 생기면 설정을 다시 읽으면서 깨움
                }
                else
                {
                    await RunWatchers(watchers.primary, watchers.fallback, writer, generation.Token);
                }

                bool again;
                lock (_watchLock)
                {
                    (again, _generation) = (_restart, null);
                }

                if (ct.IsCancellationRequested || !again)
                {
                    break;
                }
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task RunWatchers(IProcessWatcher primary, IProcessWatcher? fallback, ChannelWriter<ProcessStart> writer, CancellationToken ct)
    {
        try
        {
            _log.Info($"process watcher: {primary.GetType().Name}");
            await primary.RunAsync(OnStart(writer), ct);
            if (!ct.IsCancellationRequested)
            {
                _log.Warn("process watcher ended unexpectedly");
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _log.Error("process watcher failed", e);
        }

        if (!ct.IsCancellationRequested && fallback is not null)
        {
            _log.Warn($"falling back to {fallback.GetType().Name}");
            _log.Info($"process watcher: {fallback.GetType().Name}");
            await fallback.RunAsync(OnStart(writer), ct);
        }
    }

    private static async Task WaitUntilCancelled(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        catch (OperationCanceledException)
        {
            // 종료 또는 설정 변경
        }
    }

    // 게임이 시작되면 실행 중인 재적용을 먼저 멈춥니다 (읽기 큐 처리보다 앞서, 감시 스레드에서 바로).
    // late: 게임이 이미 한창 실행 중일 때 하는 시작 처리 (휴면 해제): 플레이 직전용 디스크 읽기 (시작 접촉, 시작 스트림, 트리거 예열) 는 하지 않고 기록·추적·양보 등록만 함
    private Action<ProcessStart> OnStart(ChannelWriter<ProcessStart> writer, bool late = false) => s =>
    {
        _riot?.NoteProcessStart(s.ExeName); // 리그 오브 레전드 게임 exe 가 시작되면 챔피언 선택 선읽기를 바로 멈춤
        GameSettings? game;
        bool backOff = false; // 짧은 종료 뒤 물러나는 실행: 시작 스트림·자동 추적·그 게임의 트리거 예열을 하지 않음
        bool dormant = false; // 자동 등록 항목이 연속으로 금방 끝나 휴면인 실행: 플레이 처리를 하지 않고 시작·종료 시각만 봄 (10분 넘게 이어지면 NoteGameExits 가 시작 처리를 다시 함)
        bool newSession = false; // 그 게임이 실행 중이 아니었을 때의 시작 = 세션의 시작 (런처 → 본체 전환은 새 세션이 아님)
        bool finishPrevious = false;
        bool previousDormant = false; // 끝난 앞 실행이 휴면이었는가 (새 세션을 열기 전의 값)
        bool splitSession = false;
        long startSeq = 0;
        DateTimeOffset startAt = s.DetectedAt == default ? _now() : s.DetectedAt;
        DateTimeOffset previousEndAt = startAt;
        string previousReason = "game_exit";
        IReadOnlySet<string>? names = null;
        lock (_gameStateLock)
        {
            game = _settings.Games.FirstOrDefault(g => g.ExeNames.Contains(s.ExeName, StringComparer.OrdinalIgnoreCase));
        }

        if (game is not null)
        {
            names = CurrentNames();
            DateTimeOffset? firstExitAt;
            bool splitCandidate;
            lock (_gameStateLock)
            {
                game = _settings.Games.FirstOrDefault(g => string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase)
                    && g.ExeNames.Contains(s.ExeName, StringComparer.OrdinalIgnoreCase));
                firstExitAt = game is null ? null : ExitAt(game.Name);
                splitCandidate = game is not null && _quickExit?.WouldSplitSession(game.Name, s.ExeName, s.Pid, firstExitAt ?? startAt) == true;
            }

            bool otherProcess = splitCandidate && game is not null && OtherGameProcessRunning(game, s);
            lock (_gameStateLock)
            {
                game = _settings.Games.FirstOrDefault(g => game is not null && string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase)
                    && g.ExeNames.Contains(s.ExeName, StringComparer.OrdinalIgnoreCase));
                if (game is not null)
                {
                    previousEndAt = ExitAt(game.Name) ?? firstExitAt ?? startAt; // 소멸 시각은 ObserveStarted 가 지우기 전에 보관, 아직 못 봤으면 새 시작 시각이 이전 실행 종료의 상한
                    bool continued = false;
                    splitSession = _quickExit?.StartedAgain(game.Name, s.ExeName, s.Pid, previousEndAt, startAt, splitCandidate && !otherProcess, out continued) == true;
                    bool tookPendingExit = _exits.TakePendingExit(game.Name); // 확정됐지만 아직 처리되지 않은 종료만 시작 쪽이 처리 (이미 처리된 종료 뒤의 재실행은 평소 시작 경로). 같은 세션이 이어지는 경우(continued)는 가져가고도 처리하지 않는 것이 의도: 새 실행이 곧바로 같은 일을 함
                    newSession = splitSession || !continued && !_exits.RunningNames.Contains(game.Name);
                    finishPrevious = splitSession || newSession && tookPendingExit;
                    startSeq = ++_startSeq;
                    _latestStart[game.Name] = startSeq;
                    if (finishPrevious)
                    {
                        previousDormant = _quickExit?.IsDormant(game.Name) == true;
                        bool quick = _quickExit?.EndSession(game.Name, previousEndAt) == true;
                        previousReason = quick ? "quick_exit" : "game_exit";
                    }

                    if (names is not null)
                    {
                        _coordinator.MarkExiting(_exits.GoneNames(_settings.Games, names, game.Name)); // 주기 전에 이미 끝난 다른 게임은 시작 스트림 판단에서 뺌 (종료 판정은 주기에서만)
                    }

                    bool auto = game.Source == "auto";
                    dormant = _quickExit is { } dormantGuard && (newSession ? dormantGuard.WouldBeDormant(game.Name, auto) : dormantGuard.IsDormant(game.Name));
                    if (dormant)
                    {
                        _dormantStarts[(game.Name, s.Pid)] = (s, writer);
                    }
                    else
                    {
                        RemoveDormantStarts(game.Name);
                        _coordinator.Yield(game.OriginRoot, "game started", game.Name);
                    }

                    _exits.ObserveStarted(game);
                    backOff = _quickExit is { } quickExit && (newSession
                        ? quickExit.BeginSession(game.Name, s.ExeName, s.Pid, startAt, auto)
                        : quickExit.IsBackingOff(game.Name)); // 디스크 양보와 위의 취소는 물러나도 그대로
                }

            }

            if (game is not null && finishPrevious)
            {
                OnGameExit(game, previousEndAt, previousReason, restarted: true, names, previousDormant); // 새 실행이 휴면이어도 앞 실행의 종료 처리는 앞 실행의 휴면 여부로 함
            }

            if (game is not null && !dormant)
            {
                if (_playRecorder is { } recorder)
                {
                    TryPlayRecording("start", () => recorder.ObserveStart(game, s, _prewarm?.PlayStartSnapshot(game.Name, DateTimeOffset.UtcNow)));
                }

                _prewarm?.NoteGameStart(game.Name); // 그 게임을 예열하던 스트림은 아래 취소에도 끝까지 (다른 게임의 예열은 묶음 경계에서 멈춤), 기록 없는 예열의 예산은 풂
                _prewarm?.ReleasePin(game.Name, "game started"); // 고정은 스트림·재적용 취소보다 먼저 풂
                _gate.Cancel(); // 재적용은 게임 exe 시작에서만 멈춥니다 (런처 같은 트리거 전용 프로그램은 아님)
                _prewarm?.Recovery?.YieldTo(game.OriginRoot); // 같은 디스크에서 재는 중인 회복 표본도 멈춤
                _auto?.Tracer.NoteTargetStart(game.Name, s.ExeName); // 추적 중 등록 실행 파일이 새로 시작되면 후반 창을 그 시각에 엶
                _auto?.Tracer.CancelShadow(game.Name); // 실행 중인 계산만 하는 계획은 게임과 CPU 를 경쟁하지 않게 취소
                _auto?.CancelWarm(); // 자동 모드의 예열 작업도 (핫 범위 목록 스트림은 묶음 경계에서 멈추고, 그 뒤 예열은 시작하지 않음)
                if (_prewarm is { } touching && !backOff && !late && GamePolicy.AllowsPrewarm(game) && _settings.Auto.StartStreamEnabled) // 시작 스트림이 허용되는 게임만 (디스패처의 게이트와 같음)
                {
                    GameSettings started = game;
                    bool continuing = !newSession; // 세션의 첫 시작은 다른 프로세스가 보여도 디스크 읽기를 건너뛰지 않음 (같은 주기에 잡힌 두 실행 파일, 조회 실패)
                    _ = Task.Run(() => RunPrewarm(() => touching.TouchAtGameStart(started, s.ExeName, continuing && OtherGameProcessRunning(started, s))), CancellationToken.None); // 시작 스트림·감시기 스레드를 막지 않게 따로, 그 게임의 캐시를 메모리 안에서 다시 만짐
                }

                if (_auto is not null)
                {
                    if (finishPrevious)
                    {
                        _ = Task.Run(async () =>
                        {
                            _auto.EndRestartedGame(game, previousEndAt);
                            if (IsLatestRunningStart(game.Name, startSeq)) // 기다리는 사이 더 새 실행이 뜨거나 꺼졌으면 낡은 시작으로 추적·감시를 열지 않음
                            {
                                await _auto.OnGameStart(game, backOff, startAt, () => IsLatestRunningStart(game.Name, startSeq));
                            }
                        }, CancellationToken.None);
                    }
                    else
                    {
                        _ = Task.Run(() => _auto.OnGameStart(game, backOff, startAt, () => IsLatestRunningStart(game.Name, startSeq)), CancellationToken.None); // last_played 와 자동 추적 시작은 감시기 스레드를 막지 않게 따로
                    }
                }
            }
        }

        _auto?.Tracer.NoteProcessStart(s.ExeName); // 열려 있는 추적 세션과 함께 금지 게임이 시작되는 것을 다음 점검 사이에도 놓치지 않음 (게임 exe 이든 아니든 감시기가 주는 모든 시작)
        if (LauncherExes.Is(s.ExeName))
        {
            _prewarm?.ReleasePins($"launcher {s.ExeName} started"); // 런처 업데이트가 파일을 고칠 수 있게
            _auto?.NoteLauncherStart(); // 런처가 안티치트를 더했을 수 있으므로 자동 추적 판정을 다시 탐지
        }

        if (dormant || late && game is not null)
        {
            return; // 휴면 실행과 한창 실행 중인 게임의 늦은 시작 처리: 시작 스트림 디스패처와 트리거 예열에는 넘기지 않음
        }

        if (game is not null)
        {
            _queuedStarts.Add(game.Name);
        }

        writer.TryWrite(s with { QueueTimestamp = Stopwatch.GetTimestamp(), QueuedGame = game?.Name });
        if (_prewarm?.IsTrigger(s.ExeName) == true && (IsGameExe(s.ExeName) || !HoldTrigger(s)))
        {
            RunTrigger(s);
        }
    };

    private bool IsLatestRunningStart(string game, long seq)
    {
        lock (_gameStateLock)
        {
            return _latestStart.TryGetValue(game, out long latest) && latest == seq && _exits.RunningNames.Contains(game);
        }
    }

    private DateTimeOffset? ExitAt(string game) =>
        _exits.GoneSince.TryGetValue(game, out DateTimeOffset goneAt) ? goneAt : _exits.ExitedAt(game);

    // 시작 이벤트 시점의 프로세스 이름만 읽습니다 (프로세스를 열지 않음, 이름 스냅샷 한 번). 실패하면 null 이며 유예 표시는 주기에 맡깁니다.
    private IReadOnlySet<string>? CurrentNames()
    {
        if (_settings.Games.Count < 2)
        {
            return null;
        }

        try
        {
            return new HashSet<string>(ProcessSnapshot.Take().Select(p => p.Exe), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("game start process snapshot failed", e);
            return null;
        }
    }

    // 방금 시작한 프로세스 말고 그 게임의 등록 이름 프로세스가 실행 중인가 (이름 스냅샷 한 번, 프로세스를 열지 않음). 스냅샷이 실패하면 실행 중이라고 봅니다.
    private bool OtherGameProcessRunning(GameSettings game, ProcessStart start)
    {
        try
        {
            return DispatchEnv.RegisteredOthers(game, ProcessSnapshot.Take(), start.Pid).Count > 0;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("game start process snapshot failed", e);
            return true;
        }
    }

    private bool IsGameExe(string exe) => _settings.Games.Any(g => g.ExeNames.Contains(exe, StringComparer.OrdinalIgnoreCase));

    // 부팅 조용 구간에는 게임 exe 가 아닌 계기 예열 (런처 등) 을 쌓아 둡니다. 구간이 끝나거나 계기 예열 조건 (BootQuiet.PrewarmReleased) 에 이르면 RunHeldTriggers 가 돌립니다. 쌓았으면 true.
    private bool HoldTrigger(ProcessStart s)
    {
        if (!_quiet.Defers($"prewarm {s.ExeName}", prewarm: true))
        {
            return false;
        }

        lock (_heldLock)
        {
            _heldTriggers.Add(s);
        }

        WakeTick(); // 30초 대기 도중 들어온 트리거도 바로 5초 주기 판정으로 넘어가게
        return true;
    }

    private void RunHeldTriggers()
    {
        if (_recordOnly)
        {
            return;
        }

        bool early = _quiet.PrewarmReleased; // 구간은 그대로 두고 계기 예열만 일찍 풀음
        if (_quiet.Active && !early)
        {
            return;
        }

        ProcessStart[] held;
        lock (_heldLock)
        {
            held = [.. _heldTriggers];
            _heldTriggers.Clear();
        }

        if (early && held.Length > 0)
        {
            _log.Info($"held prewarm triggers released: {held.Length} (boot + idle disk)");
        }

        foreach (ProcessStart s in held)
        {
            RunTrigger(s);
        }
    }

    private void RunTrigger(ProcessStart s)
    {
        if (_prewarm is { } prewarm)
        {
            _ = Task.Run(() => RunPrewarm(() =>
            {
                Func<IReadOnlyList<GameSettings>, IEnumerable<GameSettings>>? narrow = _quickExit is null && _auto is null ? null : games =>
                {
                    IReadOnlyList<GameSettings> allowed = _quickExit is null
                        ? games
                        : games.Where(g => !_quickExit.WouldBackOff(g.Name) && !_quickExit.WouldBeDormant(g.Name, g.Source == "auto")).ToList(); // 지금 시작하면 물러날 게임은 런처 같은 트리거에서도 예열·양보를 받지 않음
                    return _auto?.NarrowTriggered(allowed) ?? allowed;
                };
                _ = prewarm.OnProcessStart(s, narrow, _auto?.WarmToken ?? default);
            }), CancellationToken.None);
        }
    }

    // 예열은 스트림 한 번이 수 초라 감시기 스레드를 막지 않게 따로 돌립니다. 알 수 없는 예외도 서비스를 죽이지 않음.
    private void RunPrewarm(Action run)
    {
        try
        {
            run();
        }
        catch (Exception e)
        {
            _log.Error("prewarm failed", e);
        }
    }

    private async Task ConsumeAsync(ChannelReader<ProcessStart> reader, ChannelWriter<ProcessStart> dispatch, CancellationToken ct)
    {
        try
        {
            await foreach (ProcessStart s in reader.ReadAllAsync(ct))
            {
                dispatch.TryWrite(s);
            }
        }
        catch (OperationCanceledException)
        {
            // 종료
        }
        finally
        {
            dispatch.TryComplete();
        }
    }

    private async Task DispatchAsync(ChannelReader<ProcessStart> reader, CancellationToken ct)
    {
        try
        {
            await foreach (ProcessStart s in reader.ReadAllAsync(ct))
            {
                if (s.QueuedGame is { } queued)
                {
                    _queuedStarts.Remove(queued); // 꺼냈으니 대기 중이 아님 (올릴 때 적어 둔 이름을 그대로 내려 설정이 바뀌어도 짝이 맞음)
                }

                if (!_recordOnly)
                {
                    _dispatcher.Handle(s, ct); // 순서와 쿨다운 의미를 유지하며 별도 루프에서 처리
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 종료
        }
    }

    private async Task ReloadLoopAsync(CancellationToken ct)
    {
        if (_reload is null)
        {
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(_reload.Interval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    if (_reload.Poll() is { } s)
                    {
                        Apply(s);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.Error("settings reload failed", e);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 종료
        }
    }

    private async Task ResidentPlanLoopAsync(CancellationToken ct)
    {
        try
        {
            _residentPlan?.Rebuild(); // 프로세스 감시기가 돈 뒤에 처음 내보냄
            using var timer = new PeriodicTimer(ResidentPlanExporter.StampEvery);
            while (await timer.WaitForNextTickAsync(ct))
            {
                _residentPlan?.Stamp();
            }
        }
        catch (OperationCanceledException)
        {
            // 서비스 종료
        }
    }

    // HDD 디스크 절전 방지 읽기: 서비스가 시작되고 FirstCheckDelay 뒤부터 주기마다 (KeepAwake 가 10 분 주기를 스스로 지킴). 스핀업을 기다릴 수 있어 재적용 루프와 따로 돌림.
    private async Task KeepAwakeLoopAsync(CancellationToken ct)
    {
        if (_keepAwake is null)
        {
            return;
        }

        try
        {
            await Task.Delay(FirstCheckDelay, ct);
            using var timer = new PeriodicTimer(CheckTick);
            do
            {
                try
                {
                    if (!_quiet.Defers("keep-awake read"))
                    {
                        _keepAwake.Tick();
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.Error("keep-awake failed", e);
                }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException)
        {
            // 종료
        }

        _keepAwake.Stop();
    }

    // 새 설정으로 감시기·디스패처·예열 대상·자동 모드를 바꿉니다. 쿨다운 같은 상태는 유지하고, 감시할 이름이 달라졌을 때만 감시기를 다시 만듭니다.
    internal void Apply(AsterSettings s)
    {
        bool relocationRevoked;
        lock (_gameStateLock)
        {
            relocationRevoked = (_settings.Auto.Relocate && !s.Auto.Relocate) // 전역 auto.relocate 를 실행 중에 끔: 진행 중인 이동도 안전 지점에서 멈춤 (뒤처리는 ReapplyTick 의 중단 이동 처리)
                || _settings.Games.Any(old => GamePolicy.AllowsRelocate(old) && s.Games.FirstOrDefault(g => string.Equals(g.Name, old.Name, StringComparison.OrdinalIgnoreCase)) is { } now && !GamePolicy.AllowsRelocate(now));
            _settings = s;
        }

        if (relocationRevoked)
        {
            _gate.Cancel(); // 돌고 있는 재배치·재적용은 기존의 안전한 중단 지점 (저널이 이어 갈 수 있는 곳) 에서 멈춤
        }

        if (_playRecorder is { } recorder)
        {
            TryPlayRecording("settings reload", () => recorder.StopGamesExcept(s.Games.Select(game => game.Name), "settings_reloaded"));
        }

        _dispatcher.SetGames(s.Games);
        _prewarm?.SetGames(s.Games);
        _prewarm?.SetAuto(s.Auto);
        _auto?.SetSettings(s);
        if (_auto is null)
        {
            _residentPlan?.Rebuild();
        }

        _log.Info($"settings reloaded: {s.Games.Count} game(s)");

        string key = WatchKey(s);
        lock (_watchLock)
        {
            if (key == _watchKey)
            {
                return;
            }

            (_watchKey, _watchers, _restart) = (key, _reload!.Watchers(s), true);
            LogWatcherOverride(s);
            _generation?.Cancel();
        }
    }

    private async Task ReapplyLoopAsync(CancellationToken ct)
    {
        DateTimeOffset start = DateTimeOffset.UtcNow;
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var resuming = new HashSet<string>(StringComparer.Ordinal); // 일시 보류·취소된 미완료 배치: 짧은 재검사 예약 상태
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ReapplyTick(start, due, resuming, ct);
                await WaitNextTickAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 종료
        }
    }

    // 다음 주기까지 기다림 (발견이 새 게임을 등록하면 일찍 끝냄). 보류한 계기 예열이 있는 동안은 주기 사이를 BootGateStep 으로 쪼개 해제만 판정함 (주기 전체를 자주 실행하지 않음).
    internal async Task WaitNextTickAsync(CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        CancellationTokenSource wake;
        while (true)
        {
            wake = _tickWake; // 보류 여부를 보기 전에 잡아 둠: 그 뒤에 들어온 트리거의 깨움을 놓치지 않음
            if (!BootGatePending() || Stopwatch.GetElapsedTime(started) >= CheckTick)
            {
                break;
            }

            if (await WaitTickAsync(BootGateStep, wake, ct))
            {
                return;
            }

            BootGateTick();
        }

        TimeSpan left = CheckTick - Stopwatch.GetElapsedTime(started);
        if (left > TimeSpan.Zero)
        {
            await WaitTickAsync(left, wake, ct);
        }
    }

    /// 테스트용 이음매: 주기 대기가 깨움 토큰에 연결된 직후 부름 (이 뒤의 WakeTick 은 그 대기를 반드시 끝냄). 제품은 설정하지 않음.
    internal Action? TickWaitRegistered { get; set; }

    /// 지금 기다리는 주기 대기를 일찍 끝냅니다 (다음 주기 판단이 곧바로 실행되게).
    internal void WakeTick() => Interlocked.Exchange(ref _tickWake, new CancellationTokenSource()).Cancel();

    // 일찍 깨어났으면 (자동 모드의 발견 신호 또는 wake 취소) true.
    private async Task<bool> WaitTickAsync(TimeSpan delay, CancellationTokenSource wake, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wake.Token);
        TickWaitRegistered?.Invoke();
        try
        {
            if (_auto is not null)
            {
                return await _auto.WaitForTickAsync(delay, linked.Token);
            }

            await Task.Delay(delay, linked.Token);
            return false;
        }
        catch (OperationCanceledException) when (wake.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return true;
        }
    }

    /// 부팅 구간 안에서 보류한 계기 예열이 있고 아직 해제되지 않았는가: 이때만 짧은 주기로 해제를 판정합니다.
    internal bool BootGatePending()
    {
        if (!_quiet.Active || _quiet.PrewarmReleased)
        {
            return false;
        }

        lock (_heldLock)
        {
            return _heldTriggers.Count > 0;
        }
    }

    /// 짧은 주기 판정 하나: 구간 상태를 갱신하고 해제됐으면 보류한 계기 예열을 돌립니다 (재적용 주기의 앞 두 줄과 같음).
    internal void BootGateTick()
    {
        _quiet.Refresh();
        RunHeldTriggers();
    }

    /// 재적용 주기 하나: 재적용 루프가 부르고, 테스트도 같은 주기를 직접 부릅니다. 부팅 조용 구간이면 배치 검사와 자동 재배치를 보류하고 기한을 그대로 둬서 구간이 끝난 다음 주기에 합니다. 보류한 계기는 구간이 끝나면 돌립니다.
    public void ReapplyTick(DateTimeOffset start, Dictionary<string, DateTimeOffset> due, HashSet<string> resuming, CancellationToken ct)
    {
        _tickProfile.Begin();
        if (_recordOnly)
        {
            NoteGameExits();
            _tickProfile.Mark("game exits");
            _tickProfile.End();
            return;
        }

        _quiet.Refresh();
        RunHeldTriggers();
        _tickProfile.Mark("held triggers");
        GameSettings[] games = [.. _settings.Games];
        HashSet<string> registered = games.Select(g => g.Name).ToHashSet(StringComparer.Ordinal);
        _checker.RetainGames(registered);
        foreach (string name in due.Keys.Where(name => !registered.Contains(name)).ToArray())
        {
            due.Remove(name);
        }

        resuming.RemoveWhere(name => !registered.Contains(name));
        foreach (string name in _reapplyHold.Keys.Where(name => !registered.Contains(name)).ToArray())
        {
            _reapplyHold.Remove(name);
        }

        _tickProfile.Mark("registered cleanup");
        DriveOptimization.Current?.Refresh(); // 최적화의 시작·끝 기록 (재배치를 하지 않을 때도 로그가 남게), 끝났으면 파일 단위 계획 게임의 검사를 앞당김
        _ = _layoutAdvance.Run(DriveOptimization.Current, due, games, g => AdvancesAfterOptimization(g), DateTimeOffset.UtcNow, _log);
        _tickProfile.Mark("drive optimization");
        foreach (GameSettings g in games)
        {
            due.TryAdd(g.Name, start + FirstCheckDelay);
            if (DateTimeOffset.UtcNow < due[g.Name] || _quiet.Defers("layout check and reapply"))
            {
                continue; // 부팅 조용 구간의 검사는 기한을 그대로 둬서 구간이 끝난 다음 주기에 함
            }

            if (!_settings.Auto.Relocate && _checker.HasInterruptedMove(g))
            {
                // auto.relocate 가 꺼져 있어도 이미 시작한 이동의 뒤처리 (미검증 항목 검증, 불일치면 되돌림, 부분 배치 표시) 는 끝냄: 새 이동과 다시 놓기만 막음
                using DiskReadCoordinator.Lease? wrapLease = _coordinator.TryBegin(g.OriginRoot, "interrupted move wrap-up", ct);
                ReapplyVerdict wrapped = wrapLease is null
                    ? ReapplyVerdict.GameRunning
                    : _gate.Run(wrapLease.Token, token => _checker.FinishInterrupted(g, token, o => SameDiskRunning(o) || !wrapLease.IsValid), () => SameDiskRunning(g) || !wrapLease.IsValid, () => ReapplyVerdict.GameRunning);
                _ = ReapplyHeld(g, false); // 새 이동을 막은 이유는 게임마다 한 번 로그
                due[g.Name] = DateTimeOffset.UtcNow + (wrapped is ReapplyVerdict.GameRunning or ReapplyVerdict.DiskBusy or ReapplyVerdict.Cancelled ? ResumeRetry : TimeSpan.FromMinutes(g.ReapplyMinutes));
                continue;
            }

            if (ReapplyHeld(g, resuming.Contains(g.Name)))
            {
                continue; // 기한을 그대로 둬서 정책이 해제되거나 시간대에 들어서는 첫 주기에 함
            }

            using DiskReadCoordinator.Lease? lease = _coordinator.TryBegin(g.OriginRoot, "reapply", ct); // 시작 이벤트를 놓쳐도 양보 중인 디스크의 해시 읽기·재적용은 하지 않음 (null 이면 양보 중)
            ReapplyVerdict v = lease is null
                ? ReapplyVerdict.GameRunning
                : _gate.Run(lease.Token, token => _checker.Check(g, token, o => SameDiskRunning(o) || !lease.IsValid), () => SameDiskRunning(g) || !lease.IsValid, () => ReapplyVerdict.GameRunning); // 진입 게이트와 파일 사이 점검이 같은 판정을 씀 (같은 물리 디스크의 등록 게임 전체 + 대여 유효), 실행 중이면 검사 자체를 부르지 않음
            bool wasResuming = resuming.Contains(g.Name);
            bool waiting = v == ReapplyVerdict.Cancelled || _checker.ShouldRetrySoon(g.Name, v, wasResuming);
            _ = waiting ? resuming.Add(g.Name) : resuming.Remove(g.Name);
            due[g.Name] = DateTimeOffset.UtcNow + (waiting ? ResumeRetry : TimeSpan.FromMinutes(g.ReapplyMinutes));
        }

        _tickProfile.Mark("games loop");
        NoteGameExits();
        _tickProfile.Mark("game exits");

        if (_auto is not null && RelocationAllowed(_quiet))
        {
            _auto.RelocateTick(_gate, ct);
        }

        _tickProfile.Mark("relocate tick");
        MaintainPrewarm();
        _tickProfile.Mark("prewarm start");
        _tickProfile.End();
    }

    /// 드라이브 최적화가 끝난 직후 이 게임의 배치 검사를 앞당길지: auto.relocate 가 꺼져 있으면 계획 파일을 열지 않고 (중단된 이동의 뒤처리가 남은 게임만 앞당김), 켜져 있으면 파일 단위 배치 계획 게임만.
    internal bool AdvancesAfterOptimization(GameSettings g, Func<GameSettings, bool>? wholePlan = null) =>
        _settings.Auto.Relocate ? (wholePlan ?? LayoutCheckAdvance.UsesWholeLayout)(g) : _checker.HasInterruptedMove(g);

    // auto.relocate 가 꺼져 있거나 게임별 정책이 재배치를 막았거나, 재배치 시간대 (auto.relocate_hours) 밖이면 true. 이미 시작한 미완료 배치 (resuming) 는 시간대와 상관없이 이어 끝냅니다 (auto.relocate 를 끈 경우는 제외).
    // 이유는 게임마다 바뀔 때만 한 줄 남김 (_reapplyHold).
    private bool ReapplyHeld(GameSettings g, bool resuming)
    {
        string? why = !_settings.Auto.Relocate ? "auto.relocate off"
            : !GamePolicy.AllowsRelocate(g) ? $"game policy: {(g.Paused ? "paused" : GamePolicy.ModeName(g.Mode))}"
            : !resuming && !GamePolicy.AllowsRelocateAt(_settings.Auto, _now().ToLocalTime().Hour) ? "outside auto.relocate_hours" : null;
        if (why is null)
        {
            _ = _reapplyHold.Remove(g.Name);
            return false;
        }

        if (!_reapplyHold.TryGetValue(g.Name, out string? last) || last != why)
        {
            _reapplyHold[g.Name] = why;
            _log.Info($"{g.Name}: layout check and reapply skipped ({why})");
        }

        return true;
    }

    // g 와 같은 물리 디스크의 등록 게임 (g 포함) 이 실행 중인가.
    private bool SameDiskRunning(GameSettings g) => AutoRelocator.SameDriveGames(_settings.Games, [g], AsterCache.Windows.VolumeDisks.SameDisk).Concat([g]).Any(DispatchEnv.IsGameRunning);

    /// 이번 주기에 자동 재배치를 불러도 되는가: 부팅 조용 구간이 아니어야 합니다 (구간이면 보류 로그를 남김).
    public static bool RelocationAllowed(BootQuiet quiet) => !quiet.Defers("auto relocation and new trace prewarm");

    // 폴링·ETW 어느 쪽이든 재적용 주기마다 (30 초) 프로세스 이름을 한 번 읽어 실행 중이던 게임이 사라졌는지 봅니다.
    internal void NoteGameExits()
    {
        try
        {
            IReadOnlyList<(int Pid, string Exe)> procs = _settings.Games.Count == 0 ? [] : ProcessSnapshot.Take();
            _tickProfile.Mark("exits: process snapshot");
            if (procs.Count > 0)
            {
                NoteReads(procs);
            }

            _tickProfile.Mark("exits: read counters");

            HashSet<string> names = new(procs.Select(p => p.Exe), StringComparer.OrdinalIgnoreCase);
            GameSettings[] exited;
            Dictionary<string, DateTimeOffset?> exitTimes;
            IReadOnlySet<string> grace;
            List<GameSettings> unseen = [];
            lock (_gameStateLock)
            {
                exited = [.. _exits.Poll(_settings.Games, names, unseen)]; // 보이지 않은 짧은 실행도 포함 (양보 해제·자동 모드 알림용)
                exitTimes = exited.ToDictionary(game => game.Name, game => _exits.ExitedAt(game.Name), StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> registered = _exits.RunningNames
                    .Where(name => _quickExit?.IsDormant(name) != true) // 휴면 실행은 배경 프로세스 처리(양보)를 하지 않음
                    .Where(name => _settings.Games.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                    .ToDictionary(name => name, name => _settings.Games.First(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)).OriginRoot, StringComparer.OrdinalIgnoreCase);
                _coordinator.ReconcileRunningGames(registered);
                grace = _exits.GraceNames;
                foreach (GameSettings game in _settings.Games.Where(g => registered.ContainsKey(g.Name) && (!grace.Contains(g.Name) || !_coordinator.IsRegistered(g.Name))))
                {
                    _coordinator.Yield(game.OriginRoot, "registered game running", game.Name); // 시작 이벤트 누락·서비스 재시작에도 실행 중에는 새 배경 I/O 를 예약하지 않음
                }

                foreach (GameSettings game in exited)
                {
                    _coordinator.Resume(game.OriginRoot, game.Name);
                }

                _coordinator.MarkExiting(grace); // 종료 유예 중 게임은 양보는 유지하되 다른 게임 시작 스트림 판단에서 뺌
            }

            PromoteLongDormantRuns(names);
            if (_playRecorder is { } recorder)
            {
                TryPlayRecording("gone", () => recorder.NoteGone(_exits.GoneSince));
            }

            _tickProfile.Mark("exits: tracker");
            _prewarm?.NoteGamesGone(grace);
            ObserveRunningGames(procs);
            foreach (GameSettings g in exited)
            {
                CompleteDetectedExit(g, unseen.Contains(g), exitTimes[g.Name]);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("game exit check failed", e);
        }
    }

    private void RemoveDormantStarts(string game)
    {
        foreach ((string Game, int Pid) key in _dormantStarts.Keys.Where(k => string.Equals(k.Game, game, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _ = _dormantStarts.Remove(key);
        }
    }

    // 휴면 실행이 10분 넘게 이어졌으면 휴면을 풀고, 아직 실행 중인 프로세스의 보관한 시작 이벤트로 시작 처리를 이 시점에 처음부터 합니다 (이미 끝난 프로세스의 이벤트는 다시 넣지 않음). 끝난 휴면 실행의 보관분은 버립니다.
    private void PromoteLongDormantRuns(IReadOnlySet<string> names)
    {
        if (_quickExit is not { } guard)
        {
            return;
        }

        KeyValuePair<(string Game, int Pid), (ProcessStart Start, ChannelWriter<ProcessStart> Writer)>[] pending;
        lock (_gameStateLock)
        {
            pending = [.. _dormantStarts];
        }

        foreach (IGrouping<string, KeyValuePair<(string Game, int Pid), (ProcessStart Start, ChannelWriter<ProcessStart> Writer)>> group in pending.GroupBy(p => p.Key.Game, StringComparer.OrdinalIgnoreCase))
        {
            if (!guard.IsDormant(group.Key))
            {
                lock (_gameStateLock)
                {
                    RemoveDormantStarts(group.Key);
                }

                continue;
            }

            var alive = group.Where(p => names.Contains(p.Value.Start.ExeName)).ToArray();
            if (alive.Length == 0 || !guard.Promote(group.Key))
            {
                continue;
            }

            lock (_gameStateLock)
            {
                RemoveDormantStarts(group.Key);
            }

            foreach (var p in alive)
            {
                OnStart(p.Value.Writer, late: true)(p.Value.Start);
            }
        }
    }

    // 게임 종료가 한 곳으로 모이는 자리: 로그와 재예열 앞당김 (종료 시 읽은 양 집계 같은 후속 작업도 여기에 붙임).
    // 재실행 분리 (restarted) 는 같은 정리를 하되 이미 판정한 종료 사유를 받고, 곧 새 실행이 이어지므로 종료 후 예열은 예약하지 않으며, 다른 게임 판단에 시작 때의 이름 스냅샷을 씁니다.
    private void OnGameExit(GameSettings game, DateTimeOffset? exitedAt = null, string? reason = null, bool restarted = false, IReadOnlySet<string>? names = null, bool? previousDormant = null)
    {
        exitedAt ??= _exits.ExitedAt(game.Name);
        bool wasDormant = previousDormant ?? _quickExit?.IsDormant(game.Name) == true; // 휴면 실행은 플레이 처리를 하지 않았으므로 종료 후속 처리도 없음
        if (!wasDormant)
        {
            _log.Info($"{game.Name}: exited");
        }

        reason ??= EndQuickExitSession(game, exitedAt);
        if (!wasDormant)
        {
            if (_playRecorder is { } recorder)
            {
                PlayIdentity? identity = recorder.SessionIdentity(game.Name, exitedAt);
                _auto?.NoteDiskPlayEnding(game, identity, exitedAt);
                TryPlayRecording("end", () => identity = recorder.EndSession(game.Name, reason, exitedAt) ?? identity);
                _auto?.NoteGameExit(game, exitedAt, identity);
            }
            else
            {
                _auto?.NoteGameExit(game, exitedAt);
            }

            if (!restarted)
            {
                _prewarm?.NoteGameExit(_exits.HeavyWorkNotBefore(game.Name, _settings.Auto.RewarmAfterExitMin));
            }

            NoteCoverage(game);
        }

        bool others = _exits.RunningNames.Any(name => !string.Equals(name, game.Name, StringComparison.OrdinalIgnoreCase));
        if (restarted)
        {
            others |= names?.Any(name => _settings.Games.Any(g => !string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase)
                && g.ExeNames.Contains(name, StringComparer.OrdinalIgnoreCase))) ?? _settings.Games.Any(g => !string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase));
        }

        if (!others)
        {
            if (_residentPlan is { Pending: true } plan)
            {
                _ = Task.Run(plan.RetryPending, CancellationToken.None); // 미룬 계획 파일 새로 만들기는 등록 게임이 모두 끝난 첫 주기에 다시 시도 (주기 스레드를 막지 않게)
            }
        }
    }

    // 실행 직후 종료 판정: 종료 시각은 확정 시각이 아니라 사라진 것을 처음 본 시각 (유예·주기 간격을 길이에 넣지 않음). 플레이 기록의 종료 사유를 돌려줍니다.
    private string EndQuickExitSession(GameSettings game, DateTimeOffset? exitedAt = null) =>
        _quickExit?.EndSession(game.Name, exitedAt ?? _exits.ExitedAt(game.Name)) == true ? "quick_exit" : "game_exit";

    internal void CompleteDetectedExit(GameSettings game, bool unseen, DateTimeOffset? exitedAt = null)
    {
        if (exitedAt is { } detectedAt && !TakeDetectedExit(game, detectedAt))
        {
            return;
        }

        exitedAt ??= _exits.ExitedAt(game.Name);
        if (!unseen)
        {
            OnGameExit(game, exitedAt);
            return;
        }

        bool wasDormant = _quickExit?.IsDormant(game.Name) == true;
        string reason = EndQuickExitSession(game, exitedAt);
        if (wasDormant)
        {
            return;
        }

        if (_playRecorder is { } recorder)
        {
            PlayIdentity? identity = recorder.SessionIdentity(game.Name, exitedAt);
            _auto?.NoteDiskPlayEnding(game, identity, exitedAt);
            TryPlayRecording("end", () => identity = recorder.EndSession(game.Name, reason, exitedAt) ?? identity);
            _auto?.NoteGameExit(game, exitedAt, identity); // 보이지 않은 짧은 실행: 나머지 종료 처리는 받지 않습니다.
        }
        else
        {
            _auto?.NoteGameExit(game, exitedAt); // 보이지 않은 짧은 실행: 나머지 종료 처리는 받지 않습니다.
        }
    }

    // 확정된 종료를 잠금 안에서 확인하며 가져갑니다: 이미 시작 쪽이나 다른 처리가 가져갔으면 false.
    private bool TakeDetectedExit(GameSettings game, DateTimeOffset exitedAt)
    {
        lock (_gameStateLock)
        {
            return _exits.TakePendingExit(game.Name, exitedAt);
        }
    }

    /// 현재 프로세스 이름 스냅샷에 이미 실행 중인 게임의 관측을 시작합니다.
    internal void ObserveRunningGames(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        if (_playRecorder is not { } recorder)
        {
            return;
        }

        foreach (GameSettings game in _settings.Games.Where(g => _quickExit?.IsDormant(g.Name) != true))
        {
            if (processes.Any(process => game.ExeNames.Contains(process.Exe, StringComparer.OrdinalIgnoreCase)))
            {
                int[] pids = [.. processes.Where(process => game.ExeNames.Contains(process.Exe, StringComparer.OrdinalIgnoreCase)).Select(process => process.Pid)];
                TryPlayRecording("observe running game", () => recorder.ObserveExisting(game, pids));
            }
        }
    }

    private void TryPlayRecording(string operation, Action record)
    {
        try
        {
            record();
        }
        catch (Exception e)
        {
            try
            {
                _log.Error($"play recorder {operation} failed", e);
            }
            catch (Exception)
            {
                // 기록기 오류와 로거 오류가 기존 시작·종료 처리를 막지 않게 합니다.
            }
        }
    }

    // 실행 중인 게임 프로세스가 읽은 누적 바이트를 pid 별로 기억합니다 (종료 뒤에는 열 수 없음). 이 주기의 스냅샷만 씁니다.
    private void NoteReads(IReadOnlyList<(int Pid, string Exe)> procs)
    {
        foreach (GameSettings g in _settings.Games.Where(g => _quickExit?.IsDormant(g.Name) != true)) // 휴면 실행의 프로세스는 열지 않음
        {
            foreach ((int pid, string exe) in procs)
            {
                if (g.ExeNames.Contains(exe, StringComparer.OrdinalIgnoreCase) && ProcessSnapshot.ReadBytes(pid) is { } bytes)
                {
                    _reads.Observe(g.Name, pid, bytes);
                }
            }
        }
    }

    // 존 커버리지 진단: 종료 뒤 계획 파일을 한 번 읽어 핫 바이트를 세션 읽기량과 맞춥니다. 읽기량을 못 열었거나 계획이 없으면 생략.
    private void NoteCoverage(GameSettings game)
    {
        long? read = _reads.Take(game.Name);
        if (read is null || !File.Exists(game.Plan))
        {
            return;
        }

        try
        {
            long hot = PlanFile.Load(game.Plan).Stats.TryGetValue("hot_bytes", out object? h) && h is long bytes ? bytes : 0;
            if (SessionCoverage.Percent(read, hot) is not { } percent)
            {
                return;
            }

            _log.Info(SessionCoverage.Line(game.Name, read.Value, hot, percent));
            _auto?.Status.RecordCoverage(game.Name, percent);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Warn($"{game.Name}: zone coverage not recorded: {e.GetType().Name}");
        }
    }

    // 고정의 RAM 확인과 예열 유지 점검: 다시 예열은 수 초 걸리므로 재적용 주기를 막지 않게 따로, 겹치지 않게 하나씩.
    private void MaintainPrewarm()
    {
        if (_prewarm is null || _quiet.Defers("prewarm maintenance") || Interlocked.CompareExchange(ref _maintaining, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                CancellationToken warmToken = _auto?.WarmToken ?? CancellationToken.None;
                RunPrewarm(() => _prewarm.Tick(_settings.Auto, warmToken));
            }
            finally
            {
                Interlocked.Exchange(ref _maintaining, 0);
            }
        }, CancellationToken.None);
    }

    /// 시작·다시 읽을 때 설정 보정: 이관 로그 한 줄, canApply 가 거짓이면 자동 모드를 꺼서 (취소 토큰 없는 전체 예열 등이 실행되지 않게) 넘김.
    public static AsterSettings ForApply(AsterSettings s, bool canApply, ILog log, ConfigEditor? editor = null)
    {
        if (s.Auto.Migrated)
        {
            RewriteMigrated(editor, log);
        }

        if (!canApply && s.Auto.Enabled)
        {
            log.Warn("auto mode disabled: administrator rights and a trusted data folder are required");
            return s with { Auto = s.Auto with { Enabled = false } };
        }

        return s;
    }

    /// beta.3 설정을 config 잠금 아래 새 키로 한 번 다시 씁니다 (다음 시작부터 이관 로그가 나오지 않음). 실패하면 경고 한 줄만 남기고 계속합니다.
    public static void RewriteMigrated(ConfigEditor? editor, ILog log)
    {
        const string From = "config: beta.3 auto settings (prewarm_recent 1, idle_minutes 3) read as the new defaults (prewarm_recent 0, idle_seconds 30)";
        if (editor is null)
        {
            log.Info(From + "; the file is kept because the data folder is not trusted");
            return;
        }

        try
        {
            editor.UpdateAuto(a => a);
            log.Info(From + "; rewrote the file with the new keys");
        }
        catch (Exception e) when (e is SettingsException or IOException or UnauthorizedAccessException)
        {
            log.Warn(From + "; the file could not be rewritten, will retry on the next start: " + e.Message);
        }
    }

    /// 시작 때 설정·계획 폴더 권한을 확인해 재적용 허용 여부를 정합니다 (관리자 + 두 폴더 모두 신뢰 밖 쓰기 권한 없음).
    public static bool CanApply(bool admin, IEnumerable<string> folders, ILog log, IEnumerable<string>? files = null)
    {
        bool ok = admin;
        foreach (string file in files ?? [])
        {
            IReadOnlyList<string> bad = File.Exists(file) ? AclCheck.UntrustedFileWriters(file) : [];
            if (bad.Count > 0)
            {
                log.Error($"file {Path.GetFileName(file)} is owned or writable by non-admin principals ({string.Join(", ", bad.Take(3))}); reapply disabled");
                ok = false;
            }
        }

        foreach (string dir in folders)
        {
            IReadOnlyList<string> bad = Directory.Exists(dir) ? AclCheck.UntrustedWriters(dir) : [];
            if (bad.Count > 0)
            {
                log.Error($"folder {Path.GetFileName(dir)} is writable by non-admin principals ({string.Join(", ", bad.Take(3))}{(bad.Count > 3 ? $" +{bad.Count - 3} more" : string.Empty)}); reapply disabled");
                ok = false;
            }
        }

        if (!admin)
        {
            log.Warn("not running as administrator: reapply disabled, process detection uses polling");
        }

        return ok;
    }
}
