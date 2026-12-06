using System.Collections.Concurrent;
using AsterCache.Core;
using AsterCache.Core.Apply;
using AsterCache.Core.Logging;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;

namespace AsterCache.Service;

/// 서비스 자동 모드의 묶음: 발견 등록, 휴리스틱, 자동 추적, 자동 계획·재배치, 최근 게임 예열 선택. 서비스가 관리자이고 폴더 권한이 안전할 때만 만듭니다 (쓰기·이동을 하므로).
/// 각 동작은 예외를 삼켜 로그로 남깁니다 (자동 동작이 서비스를 죽이지 않게). 설정은 다시 읽을 때마다 SetSettings 로 바꿉니다.
public sealed class AutoMode
{
    public static readonly TimeSpan FirstDiscoveryDelay = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DiscoveryEvery = TimeSpan.FromHours(1);
    public static readonly TimeSpan HeuristicEvery = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan TraceEvery = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan SummaryEvery = TimeSpan.FromHours(1);
    public static readonly TimeSpan PreviousTraceFinishTimeout = TimeSpan.FromSeconds(30);

    private readonly AutoEnv _env;
    private readonly ILog _log;
    private readonly AutoRegistry _registry;
    private readonly AutoTracer _tracer;
    private readonly AutoRelocator _relocator;
    private readonly Prewarmer? _prewarm;
    private readonly bool _recordOnly;
    private readonly ProfileFeed _feed;
    private volatile AsterSettings _settings;
    private DateTimeOffset? _summaryNext; // 재적용 주기 스레드에서만 씀
    private readonly SemaphoreSlim _tickRequest = new(0, 1); // 발견이 새 게임을 등록했을 때 30 초 주기를 기다리지 않게 즉시 실행시킴 (요청은 하나로 합쳐짐)

    public AutoMode(ConfigEditor editor, AutoEnv env, AutoStatus status, ILog log, AsterSettings settings, Prewarmer? prewarm = null, IFeedHttp? feedHttp = null, bool recordOnly = false)
    {
        _env = env;
        _recordOnly = recordOnly;
        _prewarm = recordOnly ? null : prewarm;
        Status = status;
        _log = log;
        _settings = settings;
        StopStaleTraceSessions(env, log);
        env.GameRunningOnDisk ??= drive => env.AnyRunning([.. _settings.Games.Where(g => env.SameDisk(drive, g.OriginRoot)).SelectMany(g => g.ExeNames).Distinct(StringComparer.OrdinalIgnoreCase)]); // 회복 표본은 같은 물리 디스크에서 게임이 도는 동안 시작하지 않음
        _registry = new AutoRegistry(editor, env, status, log, () => _settings);
        _feed = new ProfileFeed(Path.GetDirectoryName(editor.ConfigPath) ?? string.Empty, feedHttp ?? new HttpFeedClient(), log, env.Now, env.ExeFiles);
        _tracer = new AutoTracer(env, status, log, () => _settings, recordOnly: recordOnly);
        _relocator = new AutoRelocator(env, status, log, () => _settings, _prewarm);
        if (_prewarm is not null)
        {
            _prewarm.Recovery = _relocator.Recovery; // 재배치 직후 예열을 드라이브 회복까지 고정
            if (_relocator.Recovery is DriveRecovery recovery)
            {
                recovery.Reads = _prewarm.DiskReads; // 회복 표본의 하루 횟수·바이트 상한이 예열의 읽기 집계와 같은 기록을 씀
            }

            _prewarm.LastPlayedAt = name => Status.LastPlayed().TryGetValue(name, out DateTimeOffset at) ? at : null; // 하루 읽기 예산을 가장 최근에 플레이한 게임부터 씀
            _prewarm.WarmMeasured += (g, mbps) => Guard("warm mbps note", () => _relocator.NoteWarmMbps(g, mbps));
            _prewarm.WarmMeasured += (g, _) => Guard("hit percent", () => RecordHitAfterWarm(_prewarm, g)); // 예열 직후 (게임 시작 전) 에만 잼
            _prewarm.ColdWarmed += (g, label) => Guard("cold prewarm note", () => _relocator.NoteColdWarmed(g, label)); // 서비스 시작·트리거·주기 어디서 예열하든 같은 표시
            _prewarm.Progress += (g, done, total) => Guard("prewarm progress", () => _relocator.NoteProgress(g, done, total));
            _prewarm.StreamEnded += (g, complete) => Guard("prewarm end", () => _relocator.NoteStreamEnded(g, complete));
        }
    }

    private readonly CancellationTokenSource _stop = new(); // 서비스 종료: 게임 시작 때 도는 로딩 경계 감시를 멈춤
    private readonly ConcurrentDictionary<string, BoundaryWatch> _boundaryWatch = new(StringComparer.OrdinalIgnoreCase); // 게임별 로딩 경계 감시 (게임 종료 때 취소)
    private readonly ConcurrentDictionary<string, string> _notNeededLogged = new(StringComparer.OrdinalIgnoreCase); // 게임별로 마지막에 남긴 "추적 불필요" 줄
    private sealed record BoundaryWatch(CancellationTokenSource Token, DateTimeOffset StartedAt);

    /// 테스트용 seam: 로딩 경계 감시 본체 (비우면 LoadBoundaryWatch.Run).
    public Action<GameSettings, CancellationToken>? BoundaryRunner { get; set; }

    /// 테스트용 seam: 이전 추적 완료 대기 (기본은 상한과 종료 토큰을 적용).
    public Func<Task, TimeSpan, CancellationToken, Task<bool>> TraceFinishWaiter { get; set; } = WaitForTraceFinishAsync;

    /// 로딩 경계 감시가 회차마다 얻는 중재 대여 (Program 이 넣음). 비어 있으면 대여를 얻지 못한 것으로 보고 읽지 않습니다.
    public Func<GameSettings, DiskReadCoordinator.Lease?>? BoundaryLease { get; set; }

    public Action? SettingsChanged { get; set; }

    public AsterSettings CurrentSettings => _settings;

    // 예열이 방금 끝났으면 핫 범위 목록의 표본 몇 곳의 캐시 적중률을 잼. 같은 물리 디스크에서 게임이 실행 중이면 게임 디스크를 건드리지 않으려고 건너뜀.
    private void RecordHitAfterWarm(Prewarmer prewarm, GameSettings g)
    {
        if (!_settings.Auto.Enabled || _env.GameRunningOnDisk?.Invoke(PlanFile.SplitDrive(g.OriginRoot).ToUpperInvariant()) == true)
        {
            return;
        }

        if (prewarm.HitPercent(g) is { } hit)
        {
            Status.RecordHit(g.Name, hit, _env.Now());
        }
    }

    public AutoStatus Status { get; }

    public AutoRegistry Registry => _registry;

    public ProfileFeed Feed => _feed;

    public AutoTracer Tracer => _tracer;

    private static void StopStaleTraceSessions(AutoEnv env, ILog log)
    {
        List<string> stopped = [];
        foreach (string sessionName in AutoEnv.TraceSessionNames)
        {
            try
            {
                if (env.StopStaleTraceSession(sessionName))
                {
                    stopped.Add(sessionName);
                }
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                log.Warn($"stale trace session not stopped ({sessionName}; {e.GetType().Name})");
            }
        }

        if (stopped.Count > 0)
        {
            log.Info("stale trace sessions stopped: " + string.Join(", ", stopped));
        }
    }

    public void SetSettings(AsterSettings s)
    {
        AsterSettings old = _settings;
        HashSet<string> liveGames = new(s.Games.Select(g => g.Name), StringComparer.OrdinalIgnoreCase);
        GameSettings[] removed = old.Games.Where(g => !liveGames.Contains(g.Name)).ToArray();
        _settings = s;
        SettingsChanged?.Invoke();
        _registry.SettingsReloaded(s, removed);
        _tracer.SettingsReloaded(removed);
        _relocator.SettingsReloaded(removed);
        if (s.Games.Any(g => g.Source == "auto" && old.Games.All(o => o.Name != g.Name)))
        {
            RequestTick(); // 새로 등록된 자동 게임 (설정에 들어온 뒤라야 주기 작업이 봄): 부트스트랩·콜드 예열을 다음 30 초 주기까지 미루지 않음
        }
        foreach (string gone in removed.Select(g => g.Name))
        {
            Status.Remove(gone); // 설정에서 제거된 게임의 상태는 버림 (같은 이름으로 다시 등록되면 새로 시작)
        }
    }

    /// 등록 게임 exe 가 실행됐을 때 (감시기 스레드 밖에서 부름): last_played 기록, 원시 추적 기록이 없으면 자동 추적 시작. backOff 이면 (짧은 종료 뒤 물러나는 실행) last_played 만 기록하고 추적·로딩 경계 읽기는 하지 않음.
    public async Task OnGameStart(GameSettings g, bool backOff = false, DateTimeOffset? startedAt = null, Func<bool>? isLatestRunningStart = null)
    {
        LoadPhasePlans.ForgetRows(g); // 추적 설정과 무관하게 새 플레이는 파일 검증 캐시를 비움
        Task<bool>? traceRetry = null;
        Task<bool>? diskReadLogRetry = null;
        try
        {
            DateTimeOffset sessionStartedAt = startedAt ?? _env.Now();
            AutoSettings a = _settings.Auto;
            if (!a.Enabled)
            {
                return;
            }

            bool traced = _env.FileExists(AutoTracer.RawTracePath(g));
            Status.MarkPlayed(g.Name, g.Source, traced ? AutoStage.WaitingIdle : AutoStage.Discovered, _env.Now());
            if (backOff)
            {
                _log.Info($"{g.Name}: auto trace skipped (quick exit guard: backing off)");
                return;
            }

            bool keepDiskLog = GamePolicy.IsInterventionFree(g, a); // 개입 없음 게임은 원시 추적으로 넘기지 않고 마지막 실행 파일이 끝날 때까지 디스크 기록 전용을 유지함 (원시 추적에는 파일 이벤트 기록이 없음)
            bool tracking = GamePolicy.AllowsTracking(g); // 끄거나 일시 중지한 게임은 추적·학습·게임 중 로딩 경계 읽기를 모두 하지 않음 (last_played 기록은 계속)
            if (a.Trace && tracking && !keepDiskLog && _tracer.WantsRun(g))
            {
                if (!_tracer.Start(g, out Task? previousFinish) && previousFinish is not null)
                {
                    traceRetry = WaitAndRetryTraceStartAsync(g, previousFinish, isLatestRunningStart);
                }
            }
            else if (a.Trace && tracking)
            {
                if (!keepDiskLog && _tracer.NotNeededLine(g) is var notNeeded && _notNeededLogged.GetValueOrDefault(g.Name) != notNeeded)
                {
                    _notNeededLogged[g.Name] = notNeeded; // 같은 게임에 같은 이유가 반복되면 한 번만 남김
                    _log.Info($"{g.Name}: {notNeeded}");
                }

                if (a.IoSummaryEnabled && !_tracer.StartDiskReadLog(g, out Task? previousFinish) && previousFinish is not null)
                {
                    diskReadLogRetry = WaitAndRetryDiskReadLogStartAsync(g, previousFinish, isLatestRunningStart);
                }
            }

            if (!tracking)
            {
                return;
            }

            AsterSettings currentSettings = _settings;
            GameSettings? currentGame = currentSettings.Games.FirstOrDefault(x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase));
            AutoSettings currentAuto = currentSettings.Auto;
            if (!_recordOnly && currentGame is not null && currentAuto.Enabled && currentAuto.LoadBoundary && GamePolicy.AllowsTracking(currentGame)
                && _env.TraceBlocker(currentGame) is { } cheat) // 게임 중 읽기이므로 추적과 같은 안티치트 정책표 결정: 금지 종류와 모름 (unknown) 은 읽지 않음
            {
                _log.Info($"{g.Name}: tier0 probe skipped (anti-cheat {cheat})");
            }
            else if (!_recordOnly && currentGame is not null && currentAuto.Enabled && currentAuto.LoadBoundary && GamePolicy.AllowsTracking(currentGame))
            {
                // 적중률은 여기서 재지 않음 (게임 디스크 읽기): 예열 직후 값이 auto_status 에 남아 있음. 게임이 끝나면 NoteGameExit 가 멈춤
                var watch = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                AsterSettings latestSettings = _settings;
                GameSettings? latestGame = latestSettings.Games.FirstOrDefault(x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase));
                AutoSettings latestAuto = latestSettings.Auto;
                string? latestCheat = latestGame is null ? null : _env.TraceBlocker(latestGame);
                if (latestGame is null || !latestAuto.Enabled || !latestAuto.LoadBoundary || !GamePolicy.AllowsTracking(latestGame) || latestCheat is not null)
                {
                    watch.Dispose();
                    if (latestGame is not null && latestCheat is not null)
                    {
                        _log.Info($"{g.Name}: tier0 probe skipped (anti-cheat {latestCheat})");
                    }
                }
                else
                {
                    CancellationTokenSource? previous = null;
                    var entry = new BoundaryWatch(watch, sessionStartedAt);
                    if (isLatestRunningStart?.Invoke() == false)
                    {
                        watch.Dispose();
                    }
                    else
                    {
                        _ = _boundaryWatch.AddOrUpdate(latestGame.Name, entry, (_, old) =>
                        {
                            previous = old.Token;
                            return entry;
                        });
                        Release(previous); // 같은 게임이 다시 뜬 경우 이전 감시를 멈추고 치움
                        try
                        {
                            // 등록 전에 게임이 끝났으면 NoteGameExit 가 놓치므로 등록 직후 확인 (등록 뒤의 종료는 NoteGameExit 가 취소)
                            if (!_env.AnyRunning(latestGame.ExeNames))
                            {
                                Release(watch, dispose: false);
                            }

                            if (BoundaryRunner is { } run)
                            {
                                run(latestGame, watch.Token);
                            }
                            else
                            {
                                LoadBoundaryWatch.Run(latestGame, Status, _log, watch.Token, _env.Now, lease: () => BoundaryLease?.Invoke(latestGame));
                            }
                        }
                        finally
                        {
                            if (_boundaryWatch.TryRemove(new KeyValuePair<string, BoundaryWatch>(latestGame.Name, entry)))
                            {
                                watch.Dispose(); // 맵에서 뺀 쪽이 치움 (종료 통지가 이미 뺐다면 그쪽이 치움)
                            }
                        }
                    }
                }
            }

            if (traceRetry is not null && !await traceRetry.ConfigureAwait(false))
            {
                return; // 대기 중 시작 세대나 게임 상태가 바뀌었으면 낡은 시작 작업을 끝냄
            }

            if (diskReadLogRetry is not null && !await diskReadLogRetry.ConfigureAwait(false))
            {
                return;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("auto game start failed", e);
        }
    }

    /// 런처가 뜰 때 (Worker 의 시작 감지에서 부름): 런처가 게임을 업데이트하며 안티치트를 더했을 수 있으므로 등록 게임의 안티치트 탐지를 다시 합니다.
    public void NoteLauncherStart() => RefreshAutoTraceVerdicts(_settings.Games);

    /// 이 게임의 등록값이나 탐지값에 Easy Anti-Cheat·BattlEye 의 증거가 있는가 (옛 시작·단계 스트림이 자동 추적 자료를 입력으로 받지 않게 막는 기준).
    public bool IsAutoTraceScopedKind(GameSettings g) => _env.IsAutoTraceScopedKind(g);

    // 탐지는 폴더 이름 열거라 시작·종료·감시 스레드를 막지 않게 따로 돌립니다. 결과가 바뀌면 AutoEnv 가 계획 파일 다시 만들기를 이음.
    private void RefreshAutoTraceVerdicts(IEnumerable<GameSettings> games)
    {
        GameSettings[] list = [.. games];
        _ = Task.Run(() =>
        {
            foreach (GameSettings game in list)
            {
                try
                {
                    _env.RefreshAutoTraceVerdict(game);
                }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                {
                    _log.Warn($"{game.Name}: anti-cheat re-detection failed ({e.GetType().Name})");
                }
            }
        }, CancellationToken.None);
    }

    /// 게임 종료 때 (Worker 의 종료 감지에서 부름): 그 게임의 로딩 경계 감시를 멈춥니다.
    /// 플레이 CSV 를 닫기 전에 진단 수집의 종료 경계와 파일 이름 줄기를 전달합니다.
    public void NoteDiskPlayEnding(GameSettings g, PlayIdentity? identity, DateTimeOffset? exitedAt = null) =>
        _tracer.EndDiskReadLogForPlay(g, identity, exitedAt, finalized: false);

    public void NoteGameExit(GameSettings g, DateTimeOffset? exitedAt = null, PlayIdentity? identity = null)
    {
        LoadPhasePlans.ForgetRows(g); // 다음 플레이의 검증은 새 파일 상태에서 시작
        _tracer.EndDiskReadLogForPlay(g, identity, exitedAt);
        _tracer.ReleaseRawStartReservation(g.Name);
        RefreshAutoTraceVerdicts([g]); // 게임이 끝난 뒤 안티치트 탐지를 다시 함 (같은 경로에 새로 설치됐을 수 있음)
        _tracer.RecordWrittenSizesAtPlayEnd(g); // 추적하지 않은 플레이도 크기 이력을 남김 (플레이 기록은 이 호출 앞에서 이미 저장됨)
        if (_boundaryWatch.TryGetValue(g.Name, out BoundaryWatch? watch)
            && (exitedAt is null || exitedAt.Value >= watch.StartedAt)
            && _boundaryWatch.TryRemove(new KeyValuePair<string, BoundaryWatch>(g.Name, watch)))
        {
            Release(watch.Token);
        }
    }

    /// 재실행 분리에서 종료만 요청합니다. 완료 신호는 새 시작 작업이 한 번만 기다립니다.
    public void EndRestartedGame(GameSettings g, DateTimeOffset exitedAt)
    {
        _ = _tracer.EndGameSessionAsync(g, exitedAt); // 새 시작 작업이 같은 완료 신호를 한 번만 기다리게 종료 요청만 전달
    }

    private async Task<bool> WaitAndRetryTraceStartAsync(GameSettings g, Task previousFinish, Func<bool>? isLatestRunningStart)
    {
        bool finished;
        try
        {
            finished = await TraceFinishWaiter(previousFinish, PreviousTraceFinishTimeout, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (service shutdown)");
            return false;
        }

        if (!finished)
        {
            if (_stop.IsCancellationRequested)
            {
                _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (service shutdown)");
                return false;
            }

            if (isLatestRunningStart?.Invoke() == false)
            {
                _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (game exited before retry)");
                return false;
            }

            _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (previous trace did not finish within {PreviousTraceFinishTimeout.TotalSeconds:0}s)");
            return true;
        }

        if (_stop.IsCancellationRequested)
        {
            _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (service shutdown)");
            return false;
        }

        AsterSettings latestSettings = _settings;
        GameSettings? latest = latestSettings.Games.FirstOrDefault(x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase));
        if (latest is null)
        {
            _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (game is no longer registered)");
            return false;
        }

        if (!(isLatestRunningStart?.Invoke() ?? true) || !_env.AnyRunning(latest.ExeNames))
        {
            _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (game exited before retry)");
            return false;
        }

        AutoSettings auto = latestSettings.Auto;
        if (!auto.Enabled || !auto.Trace || !GamePolicy.AllowsTracking(latest))
        {
            _log.Info($"{g.Name}: auto trace start abandoned after waiting for the previous trace (retry is no longer eligible)");
            return false;
        }

        // 게임 시작 시점의 WantsRun 판정을 유지: 대기 중 직전 실행이 저장되며 값이 바뀌어도 다시 판정하지 않음 (안티치트 게이트는 Start 안에서 그대로 확인)
        bool started = _tracer.Start(latest, out _, wantedAtGameStart: true);
        _log.Info(started
            ? $"{g.Name}: auto trace start resumed after waiting for the previous trace"
            : $"{g.Name}: auto trace start abandoned after waiting for the previous trace (retry is no longer eligible)");
        return true;
    }

    private async Task<bool> WaitAndRetryDiskReadLogStartAsync(GameSettings g, Task previousFinish, Func<bool>? isLatestRunningStart)
    {
        bool finished;
        try
        {
            finished = await TraceFinishWaiter(previousFinish, PreviousTraceFinishTimeout, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _log.Info($"{g.Name}: disk read log start abandoned after waiting for the previous session (service shutdown)");
            return false;
        }

        if (!finished)
        {
            _log.Info($"{g.Name}: disk read log start abandoned after waiting for the previous session (previous session did not finish within {PreviousTraceFinishTimeout.TotalSeconds:0}s)");
            return true;
        }

        if (_stop.IsCancellationRequested || isLatestRunningStart?.Invoke() == false)
        {
            _log.Info($"{g.Name}: disk read log start abandoned after waiting for the previous session (game exited or service stopped)");
            return false;
        }

        AsterSettings latestSettings = _settings;
        GameSettings? latest = latestSettings.Games.FirstOrDefault(x => string.Equals(x.Name, g.Name, StringComparison.OrdinalIgnoreCase));
        if (latest is null || !_env.AnyRunning(latest.ExeNames))
        {
            _log.Info($"{g.Name}: disk read log start abandoned after waiting for the previous session (game exited before retry)");
            return false;
        }

        AutoSettings auto = latestSettings.Auto;
        if (!auto.Enabled || !auto.Trace || !auto.IoSummaryEnabled || !GamePolicy.AllowsTracking(latest))
        {
            _log.Info($"{g.Name}: disk read log start abandoned after waiting for the previous session (retry is no longer eligible)");
            return true;
        }

        bool started = _tracer.StartDiskReadLog(latest, out _);
        _log.Info(started
            ? $"{g.Name}: disk read log start resumed after waiting for the previous session"
            : $"{g.Name}: disk read log start abandoned after waiting for the previous session (retry is no longer eligible)");
        return true;
    }

    private static async Task<bool> WaitForTraceFinishAsync(Task finished, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await finished.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// 정기 재적용이 지나야 하는 자동 모드와 같은 게이트 (재적용 루프 스레드에서 부름). 게이트 자체가 실패하면 보수적으로 미룸.
    public ReapplyVerdict? ReapplyBlock(GameSettings g)
    {
        try
        {
            return _relocator.ReapplyBlock(g);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("auto reapply gate failed", e);
            return ReapplyVerdict.NotIdle;
        }
    }

    /// 정기 재적용이 재배치 영역 점유로 거절됐을 때 자동 재배치의 잔여 재계획에 넘김 (재적용 루프 스레드에서 부름). 실패하면 넘기지 않음.
    public bool ReapplyZoneBlocked(GameSettings g)
    {
        try
        {
            return _relocator.HandOffZoneBlocked(g);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("auto reapply hand-off failed", e);
            return false;
        }
    }

    /// 정기 재적용이 쓸 옵션 (회당 쓰기 상한·하루 잔여 예산 반영). 실패하면 null: 재적용은 기본 옵션을 씀.
    public ApplyOptions? ReapplyOptions(GameSettings g)
    {
        try
        {
            return _relocator.ReapplyOptionsFor(g);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("auto reapply options failed", e);
            return null;
        }
    }

    /// 배치 해제 경고를 낼 만한가 (실패하면 경고하지 않음).
    public bool ReapplyWarnAllowed(GameSettings g)
    {
        try
        {
            return _relocator.LayoutWarnAllowed(g);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error("auto reapply warn check failed", e);
            return false;
        }
    }

    /// 정기 재적용이 시작됨: 예정 바이트를 일일 상한·예산에 먼저 넣음 (재적용 루프 스레드에서 부름).
    public void ReapplyStarted(GameSettings g, long plannedBytes) => Guard("reapply start note", () => _relocator.NoteReapplyStarted(g, plannedBytes));

    /// 정기 재적용이 쓴 바이트를 일일 예산·회복 추적에 알림 (재적용 루프 스레드에서 부름).
    public void ReapplySpent(GameSettings g, long movedBytes) => Guard("reapply note", () => _relocator.NoteReapplied(g, movedBytes));

    /// 실제 바이트를 옮긴 재적용 회차를 반복 제한에 알림.
    public void ReapplyMoved(GameSettings g, long movedBytes, long todoBytes, bool partial) => Guard("reapply repeat note", () => _relocator.NoteReapplyMoved(g, movedBytes, todoBytes, partial));

    /// 재적용 검사가 배치를 연속으로 봄: 나뉜 회차의 표시를 내림.
    public void ReapplyHealthy(GameSettings g) => Guard("reapply repeat note", () => _relocator.NoteReapplyHealthy(g));

    /// 재적용 주기 (30 초) 마다. 호출한 스레드에서 이동까지 돌므로 재적용과 겹치지 않습니다 (예열은 따로 돌아 주기를 늦추지 않음).
    public void RelocateTick(ReapplyGate gate, CancellationToken ct)
    {
        if (_recordOnly)
        {
            return;
        }

        Guard("relocation", () => _relocator.Tick(gate, ct));
        Guard("summary", LogSummaryIfDue);
    }

    /// 재적용 루프가 다음 주기를 지금 한 번 돌게 요청합니다. 주기 작업은 재적용 루프 한 곳에서만 돌아 (재배치기는 한 번에 한 주기) 겹쳐 실행되지 않습니다.
    public void RequestTick()
    {
        try
        {
            _tickRequest.Release();
        }
        catch (SemaphoreFullException)
        {
            // 이미 요청됨
        }
    }

    /// 다음 주기까지 기다립니다: delay 가 지나면 false, 그 전에 RequestTick 이 불리면 true.
    public Task<bool> WaitForTickAsync(TimeSpan delay, CancellationToken ct) => _tickRequest.WaitAsync(delay, ct);

    /// 게임 exe 가 실행됐을 때 (감시기 스레드에서 바로): 자동 모드의 예열 작업을 취소합니다.
    public void CancelWarm() => _relocator.CancelWarm();

    public void SetDiskReadCoordinator(DiskReadCoordinator coordinator) => _relocator.SetDiskReadCoordinator(coordinator);

    public void SetGameExitTracker(GameExitTracker tracker) => _relocator.SetGameExitTracker(tracker);

    /// 예열 유지 같은 다른 예열 작업이 함께 쓰는 취소 신호.
    public CancellationToken WarmToken => _relocator.WarmToken;

    // 서비스 시작 뒤 첫 주기와 매 1 시간: 자동 모드의 게임 수를 한 줄로 (자동 모드가 꺼져 있으면 남기지 않음).
    private void LogSummaryIfDue()
    {
        AsterSettings s = _settings;
        DateTimeOffset now = _env.Now();
        if (!s.Auto.Enabled || now < _summaryNext)
        {
            return;
        }

        _summaryNext = now + SummaryEvery;
        IReadOnlyList<GameSettings> games = s.Games;
        int Count(string stage) => games.Count(g => Status.Get(g.Name)?.Stage == stage);
        int auto = games.Count(g => g.Source == "auto");
        int prewarmed = _prewarm is null ? 0 : games.Count(g => _prewarm.LastWarmed(g.Name) is not null);
        _log.Info($"auto summary: registered {games.Count} (auto {auto}, manual {games.Count - auto}), learning {Count(AutoStage.Learning)}, waiting_idle {Count(AutoStage.WaitingIdle)}, "
            + $"relocating {Count(AutoStage.Relocating)}, done {Count(AutoStage.Done)}, prewarmed {prewarmed}, failed {Count(AutoStage.Failed)}, skipped {Count(AutoStage.Skipped)}");
    }

    /// 서비스 시작 예열 뒤 추가로 예열할 게임: 최근에 한 순서로 prewarm_recent 개, 0 이면 전부, -1 이면 없음 (on_service_start 로 이미 도는 게임은 제외). 실제로 예열하는 양은 예열 묶음의 RAM 예산이 정합니다.
    public IReadOnlyList<GameSettings> StartupRecent()
    {
        AsterSettings s = _settings;
        return s.Auto.Enabled
            ? Recent(s.Games.Where(g => !g.Prewarm.OnServiceStart), Status.LastPlayed(), s.Auto.PrewarmRecent, Status.Plays(), _env.Now().ToLocalTime())
            : [];
    }

    /// 이 게임을 플레이한 적이 있는가 (자동 모드가 꺼져 있으면 항상 참): 서비스 시작 예열과 재예열 점검은 플레이한 게임만 합니다. 미플레이 게임은 첫 실행 때 트리거 예열만.
    public bool HasPlayed(string name) => !_settings.Auto.Enabled || Status.LastPlayed().ContainsKey(name);

    /// 재예열·보충 예열의 예산 순위: 플레이한 게임을 예열 점수 (최근성 + 시간대 습관) 순, 동점이면 최근순으로 전부 돌려줍니다.
    public IEnumerable<GameSettings> WarmRank(IReadOnlyList<GameSettings> games) => Recent(games, Status.LastPlayed(), 0, Status.Plays(), _env.Now().ToLocalTime());

    /// 트리거 프로그램에 걸린 게임 중 예열할 것: 수동 게임은 전부, 자동 등록 게임은 최근 순 상위 prewarm_recent 개 (0 이면 전부, -1 이면 자동 등록 게임은 없음, 자동 모드가 꺼져 있으면 전부).
    public IEnumerable<GameSettings> NarrowTriggered(IReadOnlyList<GameSettings> hit)
    {
        AsterSettings s = _settings;
        return s.Auto.Enabled
            ? hit.Where(g => g.Source != "auto").Concat(Recent(hit.Where(g => g.Source == "auto"), Status.LastPlayed(), s.Auto.PrewarmRecent, Status.Plays(), _env.Now().ToLocalTime()))
            : hit;
    }

    /// last_played 가 있는 게임을 예열 점수 (최근성 + 시간대 습관) 순으로 n 개 (n 이 0 이면 전부, 음수면 없음), 동점이면 최근순. plays 를 안 주면 최근순입니다.
    public static IReadOnlyList<GameSettings> Recent(IEnumerable<GameSettings> games, IReadOnlyDictionary<string, DateTimeOffset> lastPlayed, int n,
        IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>>? plays = null, DateTimeOffset now = default)
    {
        double Score(GameSettings g) => plays is not null && plays.TryGetValue(g.Name, out IReadOnlyList<DateTimeOffset>? p) ? PrewarmScore.Compute(p, now) : 0;
        IEnumerable<GameSettings> ordered = games.Where(g => lastPlayed.ContainsKey(g.Name)).OrderByDescending(Score).ThenByDescending(g => lastPlayed[g.Name]).ThenBy(g => g.Name, StringComparer.Ordinal);
        return [.. n < 0 ? [] : n > 0 ? ordered.Take(n) : ordered];
    }

    /// 발견 한 번 + 공유 프로필 맞추기 (묶음은 첫 주기와 7 일마다 받음). 둘은 서로 독립이라 앞이 실패해도 뒤를 돌립니다.
    public void DiscoverAndFeed()
    {
        if (_recordOnly && _env.AnyRunning([.. _settings.Games.SelectMany(g => g.ExeNames).Distinct(StringComparer.OrdinalIgnoreCase)]))
        {
            return; // 기록 전용: 발견은 런처 매니페스트를 게임 디스크에서 읽으므로 등록 게임이 실행 중인 동안은 다음 차례 (1 시간 뒤) 로 미룸
        }

        Guard("discovery", () => _registry.DiscoverOnce());
        if (!_recordOnly)
        {
            Guard("shared profiles", () => _feed.Run(_settings, _registry.LastScan, _stop.Token));
        }
    }

    /// 발견 (처음 10 초 뒤, 이후 1 시간마다), 휴리스틱 (2 초마다), 추적 감시 (1 초마다) 를 취소될 때까지 돌립니다.
    public Task RunAsync(CancellationToken ct)
    {
        _ = ct.Register(_stop.Cancel);
        return RunLoops(ct);
    }

    private Task RunLoops(CancellationToken ct) => Task.WhenAll(
        Loop(FirstDiscoveryDelay, DiscoveryEvery, "discovery", DiscoverAndFeed, ct),
        Loop(HeuristicEvery, HeuristicEvery, "heuristic", _registry.HeuristicTick, ct),
        Loop(TraceEvery, TraceEvery, "trace", _tracer.Step, ct));

    /// 서비스 종료: 실행 중인 ETW 세션을 정리합니다.
    public void Shutdown()
    {
        _stop.Cancel();
        _tracer.Shutdown();
    }

    private async Task Loop(TimeSpan first, TimeSpan every, string what, Action work, CancellationToken ct)
    {
        try
        {
            await Task.Delay(first, ct);
            while (true)
            {
                Guard(what, work);
                await Task.Delay(every, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 종료
        }
    }

    // 감시를 멈추고 치웁니다. 감시하던 쪽은 이미 가져간 토큰만 쓰므로 치운 뒤에도 취소 상태를 볼 수 있음.
    private static void Release(CancellationTokenSource? watch, bool dispose = true)
    {
        try
        {
            watch?.Cancel();
            if (dispose)
            {
                watch?.Dispose();
            }
        }
        catch (ObjectDisposedException)
        {
            // 다른 쪽이 이미 치움
        }
    }

    private void Guard(string what, Action work)
    {
        try
        {
            work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Error($"auto {what} failed", e);
        }
    }
}
