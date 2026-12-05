namespace AsterCache.Service;

using AsterCache.Core.Logging;
using AsterCache.Core.Settings;

/// C# 서비스는 R1에서 기록 전용으로 동작합니다. 설정 파일이나 설정 다시 읽기로 바꾸지 않습니다.
internal static class LegacyServiceMode
{
    public const bool RecordOnly = true;

    public static Worker CreateWorker(AsterSettings settings, ILog log, IProcessWatcher primary, IProcessWatcher? fallback, IGameStreamer streamer, ReapplyChecker checker,
        Prewarmer? prewarm, AutoMode? auto, SettingsReloader reload, DispatchEnv dispatchEnv, DiskReadCoordinator coordinator, PlayRecorder playRecorder,
        BackgroundYield? backgroundYield, QuickExitGuard? quickExit, ResidentPlanExporter? residentPlan, Action<CancellationToken>? cleanTraceArchives = null) =>
        new(settings, log, primary, fallback, streamer, checker, prewarm: prewarm, auto: auto, reload: reload, dispatchEnv: dispatchEnv, coordinator: coordinator,
            playRecorder: playRecorder, backgroundYield: backgroundYield, quickExit: quickExit, residentPlan: residentPlan, recordOnly: RecordOnly, cleanTraceArchives: cleanTraceArchives);
}
