using System.Globalization;
using AsterCache.Core;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;

namespace AsterCache.Service;

/// 로딩 구간별 집합 경로: auto.load_phase_prewarm_enabled 가 켜진 게임의 실행 파일이 뜨면 (구간 순서, 실행 파일) 열쇠의 집합을 읽기 목록으로 삼아
/// 메모리에 없는 블록만 틈 예산 안에서 채웁니다. 다시 참조 (대기 목록 순서 갱신) 는 이 경로가 하지 않고, 같은 목록으로 돌아가는 시작 만지기 (Prewarmer.TouchAtGameStart, 매핑 뷰 만지기) 가 그 기능의 상한과 게이트 안에서 합니다.
/// 게임 프로세스는 열지 않습니다: 읽기량과 작업 집합은 프로세스를 열지 않는 시스템 조회 (DispatchEnv.PhaseUsage) 로만 얻고, 조회할 수 없으면 이 경로를 쓰지 않습니다.
/// 대상이 아닌 게임·구간 (집합 없음, 추적이 막힌 게임, 열쇠 없음) 은 지금 경로가 그대로 맡습니다. 디스패처가 직렬이라 모두 Handle 스레드에서 돕니다.
public sealed partial class GameDispatcher
{
    private readonly Dictionary<string, (int Order, DateTimeOffset OpenUntil)> _phase = new(StringComparer.OrdinalIgnoreCase); // 구간 순서와 열어 두는 시각 (집합이 있는 게임, 맡지 않은 구간 포함)
    private readonly Dictionary<string, DateTimeOffset> _phaseHandled = new(StringComparer.OrdinalIgnoreCase); // 이 경로가 실제로 맡은 구간이 닫히는 시각: 그 안에 뜬 다른 실행 파일만 단계 스트림 없이 흡수

    /// 게임의 구간별 집합 파일 (대상 게임이 아니거나 꺼졌으면 null). 서비스가 켜짐 설정과 함께 연결합니다.
    internal Func<GameSettings, LoadPhaseSetFile?>? PhaseSets { get; set; }

    // 이 시작을 구간별 집합 경로가 맡았으면 Handle 이 돌려줄 값, 맡지 않았으면 null (지금 경로로).
    private bool? HandlePhase(GameSettings g, ProcessStart start, CancellationToken stop)
    {
        if (!_env.LoadPhasePrewarmEnabled() || LauncherExes.Is(start.ExeName) || _env.TraceBlocked(g) || PhaseSets?.Invoke(g) is not { Keys.Count: > 0 } sets)
        {
            return null;
        }

        DateTimeOffset now = _now();
        double nowS = (now - DateTimeOffset.UnixEpoch).TotalSeconds;
        bool newPlay = !(_env.OtherRunning(g, start) || RunningOther(g, start) is not null); // 다른 등록 프로세스가 없었으면 새 플레이의 첫 구간
        (int previous, DateTimeOffset openUntil) = _phase.TryGetValue(g.Name, out (int Order, DateTimeOffset OpenUntil) state) ? state : (0, DateTimeOffset.MinValue);
        if (!newPlay && LoadPhaseKeys.Absorbed((openUntil - DateTimeOffset.UnixEpoch).TotalSeconds, nowS))
        {
            if (_phaseHandled.TryGetValue(g.Name, out DateTimeOffset handledUntil) && now < handledUntil)
            {
                _log.Info($"{g.Name}: load phase prewarm key {previous}:{start.ExeName}: {start.ExeName} start absorbed into the open phase");
                ReportStream(start, "skipped", "load phase open", null, null, null);
                return false;
            }

            return null; // 이 경로가 맡지 않은 구간 안: 지금 경로 (단계 스트림) 가 그대로
        }

        int order = LoadPhaseKeys.OrderOf(previous, newPlay);
        LoadPhaseKeySet? key = sets.ForKey(order, start.ExeName);
        TimeSpan window = TimeSpan.FromSeconds(key?.WindowS ?? LoadPhaseRules.PhaseSeconds);
        _phase[g.Name] = (order, now + window); // 순서는 맡았든 아니든 이어 셈 (학습과 같은 규칙)
        if (key is null)
        {
            return null;
        }

        try
        {
            bool? result = RunPhase(g, start, sets, key, order, now, window, stop);
            if (result is not null)
            {
                _phaseHandled[g.Name] = now + window; // 실제로 맡은 구간만 등록
            }

            return result;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            _log.Info($"{g.Name}: load phase prewarm cancelled (planning)");
            ReportStream(start, "cancelled", "planning cancelled", null, null, null);
            return false;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ReportStream(start, "cancelled", "service stopping", null, null, null);
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlanRejectedException or PyValueException or System.ComponentModel.Win32Exception)
        {
            _log.Error($"{g.Name}: load phase prewarm failed", e);
            ReportStream(start, "failed", e.GetType().Name, null, null, null);
            return false;
        }
    }

    private bool? RunPhase(GameSettings g, ProcessStart start, LoadPhaseSetFile sets, LoadPhaseKeySet key, int order, DateTimeOffset now, TimeSpan window, CancellationToken stop)
    {
        string label = $"key {order}:{start.ExeName}";
        bool Skip(string why)
        {
            _log.Info($"{g.Name}: load phase prewarm {label} skipped ({why})");
            ReportStream(start, "skipped", why, null, null, null);
            return false;
        }

        // 읽기량·작업 집합은 프로세스를 열지 않는 조회로만 얻음: 조회할 수 없으면 이 경로를 쓰지 않고 지금 경로로 (프로세스를 여는 방법으로 돌아가지 않음)
        if (_env.PhaseUsage(g.ExeNames) is not { } baseline)
        {
            return null;
        }

        double[] gaps = [.. key.Gaps.TakeLast(LoadPhaseRules.GapObservations).Order()];
        double? budget = gaps.Length >= LoadPhaseRules.MinGapObservations ? gaps[gaps.Length / 4] : null;
        if (_last.TryGetValue(g.Name, out DateTimeOffset prev) && now - prev < Cooldown)
        {
            return Skip("cooldown");
        }

        if (budget is null)
        {
            return Skip($"gap budget withheld ({gaps.Length} observations, need {LoadPhaseRules.MinGapObservations}): nothing is read here, the start touch re-references the same list");
        }

        // 틈 예산은 실행 파일을 알아챈 때부터의 절대 마감: 계획과 상주 조회에 든 시간도 그 안에 들어감
        double Remaining() => budget.Value - Math.Max(0, _env.Age(start).TotalSeconds);
        if (Remaining() < 1)
        {
            return Skip($"the gap budget of {budget.Value:F1} s has already passed");
        }

        IReadOnlyList<ReadOp>? ops = _streamer.PlanLoadPhase(g, sets, key, stop);
        if (ops is not { Count: > 0 })
        {
            return null; // 쓸 블록이 없으면 (파일이 바뀜) 지금 경로
        }

        using DiskReadCoordinator.Lease? lease = _coordinator?.TryBegin(g.OriginRoot, "load phase prewarm", stop, g.OriginRoot, allowWhileYielded: true, preserveGameKey: g.Name);
        if (_coordinator is not null && lease is null)
        {
            return Skip("disk yielded");
        }

        _last[g.Name] = now;
        long target = ops.Sum(o => o.Length);
        bool Alive() => !(lease?.Token ?? stop).IsCancellationRequested && Remaining() >= 1 && _env.PhaseUsage(g.ExeNames) is { Count: > 0 };
        (int Samples, int Slow)? probe = _env.ResidentProbe(g, ops, Alive);
        if (probe is not { Samples: > 0 })
        {
            return Skip(Remaining() < 1 ? "the gap budget ran out while sampling" : "residency unknown");
        }

        if (probe.Value.Slow > 0)
        {
            LoadPhases?.ServiceReads.Add(g.OriginRoot, probe.Value.Slow * (64L << 10), g.Name, ServiceReadPath.PhasePrewarm); // 느린 표본은 디스크에서 읽힌 것으로 계상 (표본마다 캐시 단위 64 KiB 로 어림)
        }

        double resident = 1 - ((double)probe.Value.Slow / probe.Value.Samples);
        if (Remaining() < 1)
        {
            return Skip("the gap budget ran out while sampling");
        }

        StreamOutcome o = RunStream(g, lease, stop, new StreamSpec(ops, null, false, true, null, true, true, ServiceReadPath.PhasePrewarm, true, true, (int)Math.Floor(Remaining()),
            baseline, resident, key.MaxWsMib, () => LoadPhases?.StateOf(g.Name) == LoadState.NotLoading && _env.Age(start) >= window));
        string reason = o.BulkStopped ? "bulk read started" : o.CapStopped ? "gap budget" : o.OtherStop ?? (o.Cancelled ? "cancelled" : "done");
        double read = o.Stats.Bytes * (1 - resident);
        _log.Info(string.Create(CultureInfo.InvariantCulture,
            $"{g.Name}: load phase prewarm {label}: target {target >> 20} MiB in {ops.Count} ranges, in memory at start {resident * 100:0}% ({probe.Value.Samples} samples, {probe.Value.Slow} read from disk), "
            + $"accepted {o.Stats.Bytes >> 20} MiB in {o.Seconds:F1} s of which estimated disk read {(long)read >> 20} MiB (the rest was already in memory; re-reference is left to the start touch), "
            + $"gap budget {budget.Value:F1} s ({gaps.Length} observations), actual gap {(o.BulkStopped ? o.BulkAtSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s" : "not seen")}, stopped: {reason}, method re-reference by start touch only"));
        bool completed = reason is "done" or "bulk read started" or "gap budget";
        ReportStream(start, completed ? "completed" : reason == "cancelled" ? "cancelled" : "stopped", reason is "done" ? null : reason, o.Stats.Bytes, o.Seconds, o.MbPerSecond);
        return completed;
    }
}
