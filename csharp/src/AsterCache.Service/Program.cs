using AsterCache.Core.Discovery;
using AsterCache.Core.Logging;
using AsterCache.Core.Metrics;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// 사용법: AsterCache.Service [--console [--watch-test <초> | --frame-test <초> [pid]]] [--data-dir <폴더>]   (기본 폴더 %ProgramData%\AsterCache: config.json, plans\, journals\, logs\)
// 종료 코드: 0 정상, 2 설정 오류.
bool console = args.Contains("--console");
int at = Array.IndexOf(args, "--data-dir");
string dataDir = at >= 0 && at + 1 < args.Length ? Path.GetFullPath(args[at + 1]) : SettingsStore.DefaultDataDir;
string plansDir = Path.Combine(dataDir, "plans");
string configPath = Path.Combine(dataDir, "config.json");

ILog log;
AsterSettings settings;
(long Length, long Ticks)? configStamp = SettingsReloader.StampOf(configPath); // 읽기 직전에 재서 그 사이의 변경도 다시 읽게 함
try
{
    ILog file = new FileLog(Path.Combine(dataDir, "logs", "service.log"));
    log = console ? new TeeLog(file) : file;
    settings = AntiCheat.WithRiotRule(SettingsStore.Load(configPath, plansDir), LauncherScan.IsVanguardInstalled);
}
catch (Exception e) when (e is SettingsException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("AsterCache.Service: cannot start: " + FileLog.Scrub(e.Message));
    return 2;
}

int watchAt = Array.IndexOf(args, "--watch-test");
if (console && watchAt >= 0)
{
    // 진단: 서비스를 띄우지 않고 감시기만 돌려 본다 (ETW 가 시작 이벤트를 못 받는 원인을 가르는 용도)
    int seconds = watchAt + 1 < args.Length && int.TryParse(args[watchAt + 1], out int n) && n is > 0 and <= 3600 ? n : 30;
    return await WatchTest.RunAsync(settings.Games.SelectMany(g => g.ExeNames).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), seconds, Console.Out);
}

int frameAt = Array.IndexOf(args, "--frame-test");
if (console && frameAt >= 0)
{
    // 진단: 서비스를 띄우지 않고 프레임 세션만 열어 Present 이벤트 수와 시계를 잰다 (관리자 필요)
    int seconds = frameAt + 1 < args.Length && int.TryParse(args[frameAt + 1], out int n) && n is > 0 and <= 3600 ? n : 60;
    int? framePid = frameAt + 2 < args.Length && int.TryParse(args[frameAt + 2], out int p) ? p : null;
    return await FrameTest.RunAsync(seconds, framePid, Console.Out);
}

bool admin = Elevation.IsAdmin();
bool canApply = Worker.CanApply(admin, [dataDir, plansDir], log, [configPath]);
settings = Worker.ForApply(settings, canApply, log, canApply ? new ConfigEditor(dataDir) : null);
(IProcessWatcher primary, IProcessWatcher? fallback) = Worker.ChooseWatchers(settings, admin);
string journalDir = Path.Combine(dataDir, "journals");
DriveOptimization.Current = DriveOptimization.Real(log); // 예약 드라이브 최적화 (defrag.exe) 실행 감지: 도는 동안 재배치를 미룸
ReapplyEnv reapplyEnv = ReapplyEnv.Create(canApply, journalDir, log, () => settings.Auto.RelocateOrder, g => ReapplyEnv.ParallelFor(settings.Auto, g));
var checker = new ReapplyChecker(reapplyEnv, log);

HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
if (!console)
{
    builder.Services.AddWindowsService(o => o.ServiceName = "AsterCache");
}

var streamer = new PrefetchStreamer();
DiskActivity.Start(); // 디스크 처리량 수집을 미리 켬 (첫 호출이 표본 없이 null 을 받는 구간을 줄임)
PrewarmEnv baseEnv = PrewarmEnv.Create();
AutoStatus? orbitStatus = canApply ? new AutoStatus(Path.Combine(dataDir, "auto_status.json"), log) : null;
var coordinator = new DiskReadCoordinator(VolumeDisks.Shared, log); // 서비스와 같은 대여 장부: 장치 표본이 게임 실행·종료 유예를 같은 등록으로 판단함
// 설정을 다시 읽어도 최신 등록 목록으로 판정 (등록된 같은 디스크 게임이 돌거나 종료 유예 중이면 참)
Func<GameSettings, bool> gameActiveOnDisk = g => PrewarmEnv.GameActiveOnDisk(settings.Games, baseEnv.SameDisk, other => baseEnv.GameRunning(other) || coordinator.IsRegistered(other.Name))(g);
OrbitCalibration? orbitCalibration = canApply && !LegacyServiceMode.RecordOnly
    ? new OrbitCalibration(dataDir, log, OrbitCalibration.UnbufferedRead, () => DateTimeOffset.UtcNow, DiskActivity.IsBusy, gameActiveOnDisk, Random.Shared, diskKey: OrbitCalibration.PhysicalDiskKey)
    : null;
OrbitRuntime orbitRuntime = new(dataDir, orbitCalibration, orbitStatus, log, enabled: canApply && !LegacyServiceMode.RecordOnly);
streamer.Reorder = canApply && !LegacyServiceMode.RecordOnly ? orbitRuntime.Reorder : null; // 스트림 중지 신호를 받는 오버로드
// 배경 메모리 양보: 상태 파일을 쓰므로 canApply 일 때만 (설정은 매번 최신값으로 읽음). 기록 전용에서는 Worker 가 새 양보를 막고 시작 때 이전 판의 복구만 돌림
Func<IReadOnlyList<string>> knownGameFolders = () => []; // 자동 모드를 만든 뒤 런처 탐색의 최근 결과로 바꿈
BackgroundYield? backgroundYield = canApply ? new BackgroundYield(() => settings, BackgroundYieldEnv.Create(Path.Combine(dataDir, "background_yield.json"), () => knownGameFolders()), log) : null;
PrewarmEnv? prewarmEnv = canApply && !LegacyServiceMode.RecordOnly ? PrewarmEnv.Create(orbitCalibration, orbitRuntime, () => settings.Memory.StandbyLadder, () => settings.Memory.KeepHold, () => settings.Memory.KeepHoldWrittenFiles, game => PlaySessionList.Read(Path.Combine(dataDir, "play_samples.json"), game), () => settings.Memory.KeepSparse) : null;
Prewarmer? prewarm = prewarmEnv is null ? null : new Prewarmer(settings.Games, streamer, prewarmEnv, log, Path.Combine(dataDir, "prewarm_status.json"));
// 프레임 간격 측정 (play.frame_times): 자동 트레이스를 막는 안티치트 판정과 게임별 추적 정책을 그대로 재사용해, 막히면 ETW 세션을 열지 않음
var diskRequests = new DiskRequestRegistry(); // 트레이스 세션이 받는 게임 디스크 요청을 긴 프레임 기록 (플레이 기록) 이 찾아 씀
AutoEnv? autoEnv = canApply ? AutoEnv.Create(journalDir, log, diskRequests) : null;
if (canApply)
{
    FrameTimeSession.StopStale(); // 서비스가 비정상 종료한 뒤 남은 세션을 치움
}

var playRecorder = new PlayRecorder(canApply ? Path.Combine(dataDir, "play_samples.json") : null, log,
    availableRamMib: () => SystemMemory.AvailableMib() + (prewarm?.KeepHeldMib ?? 0), // 붙든 양을 더해 기록: 붙들어서 줄어 보인 가용 메모리가 게임의 몫 (시작 가용 - 최소 가용) 에 섞여 다음 예열 예산이 줄지 않게
    openFrames: canApply ? FrameTimeSession.Open : null, frameEnabled: () => settings.Play.FrameTimes,
    frameBlocker: g => !GamePolicy.AllowsTracking(g) ? "policy" : autoEnv?.TraceBlocker(g) ?? (autoEnv is null ? "unknown" : null),
    openSystem: PlayRecorder.WindowsPlaySystemProbe.Open,
    openSeries: canApply ? graphics => WindowsPlaySeriesProbe.Open(() => backgroundYield?.AppliedTotal ?? 0, log, graphics) : null, seriesDirectory: canApply ? Path.Combine(dataDir, "play_series") : null, seriesEnabled: () => settings.Play.Series, diskRequests: diskRequests,
    isTraceBlocked: g => autoEnv?.TraceBlocker(g) is not null,
    blockedGameRunning: () => settings.Games.Any(g => autoEnv?.TraceBlocker(g) is not null && DispatchEnv.IsGameRunning(g))); // 막는 게임과 같이 실행 중이면 세션을 열지 않음 (게임이 이미 떠 있는 서비스 시작 때도)
if (autoEnv is not null)
{
    autoEnv.PlayOriginOf = playRecorder.SessionOrigin; // 읽기별 기록의 시각 원점을 플레이 기록 세션 시작에 맞춤
    autoEnv.PlayIdentityOf = game => playRecorder.SessionIdentity(game);
}

LoadBoundaryWatch.OrbitApplied = canApply && !LegacyServiceMode.RecordOnly ? streamer.WasPrewarmReordered : _ => false;
LoadBoundaryWatch.Recorder = canApply && !LegacyServiceMode.RecordOnly ? new BenchmarkRecorder(Path.Combine(dataDir, MetricsJson.SamplesFile), log) : null; // 로딩 표본 기록 (상태 파일과 같은 이유로 canApply 일 때만)
if (LoadBoundaryWatch.Recorder is { } recorder)
{
    // ProbeReadyMs 는 대리 지표이므로 고정 시드 bootstrap 신뢰구간에서 유의한 악화가 확인될 때만 모드 변경 이후 표본으로 강등
    recorder.GateSince = () => orbitRuntime.ModeChangedAt;
    recorder.GateEvaluated = (gameName, result) =>
    {
        if (result.Verdict == ResultGate.Reject)
        {
            _ = orbitRuntime.Demote("result_gate_reject");
        }
    };
}
// 자동 모드는 기록·추적·학습에 필요하고, 재배치 호출은 기록 전용 모드에서 막습니다.
AutoMode? auto = canApply ? new AutoMode(new ConfigEditor(dataDir), autoEnv!, orbitStatus!, log, settings, prewarm, recordOnly: LegacyServiceMode.RecordOnly) : null;
ResidentPlanExporter? residentPlan = canApply ? new ResidentPlanExporter(dataDir, configPath, ReadChecked, log, verdictOf: autoEnv!.DetectAutoTraceVerdictFresh) : null;
if (auto is not null && residentPlan is { } exporter)
{
    auto.SettingsChanged = exporter.Rebuild;
    autoEnv!.AutoTraceVerdictChanged = () => _ = Task.Run(exporter.Rebuild); // 안티치트 탐지 결과가 바뀌면 지시 파일을 곧바로 새로 만듦 (탐지 스레드를 막지 않게)
    auto.Tracer.LoadPhaseRebuilt = _ => exporter.Rebuild();
    knownGameFolders = () => [.. auto.Registry.LastScan.Select(g => g.InstallDir)];
    reapplyEnv.Gate = auto.ReapplyBlock; // 정기 재적용도 자동 재배치와 같은 게이트를 지남
    reapplyEnv.ZoneBlocked = auto.ReapplyZoneBlocked; // 존 점유로 거절된 재적용은 자동 재배치의 잔여 재계획으로
    reapplyEnv.Started = auto.ReapplyStarted;
    reapplyEnv.Spent = auto.ReapplySpent;
    reapplyEnv.Reapplied = auto.ReapplyMoved;
    reapplyEnv.LayoutHealthy = auto.ReapplyHealthy;
    reapplyEnv.Options = auto.ReapplyOptions;
    reapplyEnv.WarnDegraded = auto.ReapplyWarnAllowed;
}

if (auto is not null)
{
    auto.BoundaryLease = LoadBoundaryWatch.LeaseFrom(coordinator);
}

// 실행 직후 종료 감지: 상태 파일을 쓰므로 canApply 일 때만, 알림은 자동 모드의 상태 파일 (auto_status.json) 로
QuickExitGuard? quickExit = canApply ? new QuickExitGuard(QuickExitEnv.Create(Path.Combine(dataDir, "quick_exit.json"), () => settings.Auto.QuickExitSeconds, auto?.Status), log) : null;
var reloader = new SettingsReloader(() => SettingsReloader.StampOf(configPath), LoadChecked, s => Worker.ChooseWatchers(s, admin), log, configStamp);
builder.Services.AddHostedService(_ => LegacyServiceMode.CreateWorker(settings, log, primary, fallback, streamer, checker, prewarm, auto, reloader, DispatchEnv.Create(), coordinator, playRecorder, backgroundYield, quickExit, residentPlan));
await builder.Build().RunAsync();
DiskActivity.StopSampling();
return 0;

// 다시 읽을 때도 시작 때와 같은 권한 검사를 합니다 (그 사이 데이터 폴더·설정 파일을 일반 사용자가 쓸 수 있게 바뀌었으면 옛 설정 유지).
AsterSettings ReadChecked()
{
    if (canApply && (AclCheck.UntrustedFileWriters(configPath).Count > 0 || AclCheck.UntrustedWriters(dataDir).Count > 0 || AclCheck.UntrustedWriters(plansDir).Count > 0))
    {
        throw new SettingsException("config: data folder or file is writable by non-admin principals");
    }

    return AntiCheat.WithRiotRule(SettingsStore.Load(configPath, plansDir), LauncherScan.IsVanguardInstalled);
}

AsterSettings LoadChecked()
{
    AsterSettings loaded = ReadChecked();
    if (canApply && loaded.Auto.Migrated)
    {
        Worker.RewriteMigrated(new ConfigEditor(dataDir), log);
    }

    settings = canApply || !loaded.Auto.Enabled ? loaded : loaded with { Auto = loaded.Auto with { Enabled = false } }; // 시작 때와 같이 자동 모드 끔. 재적용 옵션 공급자가 최신 설정을 보도록 지역 변수도 갱신
    return settings;
}

/// 콘솔 모드: 파일 로그와 같은 줄을 화면에도 냅니다.
internal sealed class TeeLog(ILog inner) : ILog
{
    public void Write(LogLevel level, string message, Exception? exception = null)
    {
        inner.Write(level, message, exception);
        Console.WriteLine($"[{level.ToString().ToUpperInvariant()}] {FileLog.Scrub(message)}" + (exception is null ? string.Empty : $" ({exception.GetType().Name})"));
    }
}
