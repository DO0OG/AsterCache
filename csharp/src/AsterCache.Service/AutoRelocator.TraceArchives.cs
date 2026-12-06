using AsterCache.Core.Apply;
using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Tracer;

namespace AsterCache.Service;

/// 업데이트가 치운 추적 기록 보관본 (*.stale, *.stale.update) 의 정리. 이 보관본을 읽는 곳은 추적 기록이 금지된 게임의 RestoreStaleTraces 뿐이라,
/// 추적 기록이 허용되고 원시 추적 기록이 있는 게임의 보관본은 쓸 곳이 없어 쌓이기만 합니다. 계획·배치 계획의 .stale 은 잔여 재계획이 읽으므로 대상이 아닙니다.
public sealed partial class AutoRelocator
{
    /// 추적 기록 보관본을 지우기 전에 두는 기간.
    public static readonly TimeSpan TraceArchiveKeep = TimeSpan.FromDays(14);

    /// 게임별로 코드가 만드는 보관 파일 이름만 정확히 대조해 지웁니다 (접두사 대조 없음). 지운 파일 수를 돌려줍니다.
    /// 건너뜀: 등록 게임이 하나라도 실행 중이면 전체, 추적 기록 금지·판정 불명 게임, 원시 추적 기록이 없는 게임, 계획 잠금을 즉시 못 잡은 게임, 14 일이 안 지난 보관본.
    /// 인스턴스 상태가 필요 없어 (생성자의 회복 부작용을 피해) 서비스 시작에서 정적으로 부릅니다. delete 는 테스트가 바꿈.
    internal static int CleanTraceArchives(AutoEnv env, Func<AsterSettings> settings, ILog log, CancellationToken ct, Action<string>? delete = null)
    {
        delete ??= File.Delete;
        IReadOnlyList<GameSettings> games = settings().Games;
        if (games.Any(g => env.AnyRunning(g.ExeNames)))
        {
            log.Info("trace archives: skipped, a registered game is running");
            return 0;
        }

        int removed = 0;
        long bytes = 0;
        int kept = 0;
        foreach (GameSettings g in games)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!ArchivesMayBeCleaned(env, g))
                {
                    kept++;
                    continue;
                }

                if (!ArchiveNames(g).Any(p => ArchiveExpired(env, p)))
                {
                    continue;
                }

                using DataLock? gate = DataLock.TryAcquire(g.Plan, TimeSpan.Zero);
                if (gate is null || !ArchivesMayBeCleaned(env, g)) // 잠금 안에서 실행 중·금지·경로를 다시 확인
                {
                    kept++;
                    continue;
                }

                foreach (string path in ArchiveNames(g).Where(p => ArchiveExpired(env, p)))
                {
                    long size = File.Exists(path) ? new FileInfo(path).Length : 0;
                    delete(path);
                    removed++;
                    bytes += size;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warn($"{g.Name}: trace archives could not be removed ({e.GetType().Name})");
            }
        }

        log.Info($"trace archives: removed {removed} files ({bytes / 1048576.0:0.#} MiB) older than {TraceArchiveKeep.TotalDays:0} days; kept {kept} games (trace forbidden or unknown, no raw trace, running, or busy)");
        return removed;
    }

    private static bool ArchivesMayBeCleaned(AutoEnv env, GameSettings g) =>
        GamePolicy.AllowsTracking(g) && env.TraceBlocker(g) is null && env.FileExists(AutoTracer.RawTracePath(g)) && !env.AnyRunning(g.ExeNames);

    // 만료는 파일 수정 시각 기준입니다. 업데이트가 추적 기록을 옮길 때 (File.Move) 원본 수정 시각이 남아, 치워진 직후에도 14 일이 지난 것으로 보일 수 있습니다.
    // 그래도 대상은 원시 추적 기록이 새로 생긴 (추적 기록이 허용된) 게임뿐이라, 보관본을 읽는 금지 게임의 복구 (RestoreStaleTraces) 와 겹치지 않습니다.
    private static bool ArchiveExpired(AutoEnv env, string path) =>
        env.FileExists(path) && env.FileWriteTime(path) is { } written && env.Now() - written >= TraceArchiveKeep;

    // 복구 (RestoreStaleTraces) 가 읽는 것과 같은 이름: 원시 추적 기록, run 파일, 단계 표지, 집계 곁 파일의 두 보관 접미사.
    private static IEnumerable<string> ArchiveNames(GameSettings g)
    {
        string raw = AutoTracer.RawTracePath(g);
        List<string> live = [raw, TraceStageIndex.IndexPath(raw), AutoTracer.VolatilePath(g), .. IoSummaryStore.StandalonePaths(raw)];
        for (int run = 1; run <= 32; run++)
        {
            string runFile = TraceWriter.RunPath(raw, run);
            live.AddRange([runFile, TraceStageIndex.RunMarksPath(runFile), IoSummaryStore.RunPath(runFile)]);
        }

        return live.SelectMany(p => new[] { p + StaleSuffix, p + UpdateSuffix });
    }
}
