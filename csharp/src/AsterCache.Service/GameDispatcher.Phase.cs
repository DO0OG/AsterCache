using System.Globalization;
using AsterCache.Core;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;

namespace AsterCache.Service;

/// 로딩 구간별 집합 경로: auto.load_phase_prewarm_enabled 가 켜진 게임의 실행 파일이 뜨면 (구간 순서, 실행 파일) 열쇠의 집합을 읽기 목록으로 삼아
/// 한 번의 스트림으로 다시 참조하고 (메모리에 남은 블록은 읽기 없이 참조만, 빠진 블록은 읽음) 그 구간의 큰 읽기가 시작되거나 틈 예산이 다하면 멈춥니다. 대상이 아닌 게임·구간은 지금 경로가 그대로 맡습니다.
/// 디스패처가 직렬이라 모두 Handle 스레드에서 돕니다. 지키는 방법은 서비스 작업 집합에 아무것도 쥐지 않는 다시 참조뿐입니다.
public sealed partial class GameDispatcher
{
    /// 구간 하나를 열어 두는 시간: 이 안에 같은 게임의 다른 실행 파일이 뜨면 새 구간을 열지 않고 흡수함 (구간 창 PhaseSeconds 와 같음).
    private static readonly TimeSpan PhaseOpen = TimeSpan.FromSeconds(LoadPhaseRules.PhaseSeconds);

    /// 틈 예산 관측이 모자랄 때 (다시 참조만) 읽기를 허용하는 최대 시간 (초)과, 그때 집합이 남아 있어야 하는 최소 몫.
    private const int UnknownBudgetCapSeconds = 10;
    private const double UnknownBudgetMinResident = 0.9;

    private readonly Dictionary<string, (int Order, DateTimeOffset OpenUntil)> _phase = new(StringComparer.OrdinalIgnoreCase);

    /// 게임의 구간별 집합 파일 (대상 게임이 아니거나 꺼졌으면 null). 서비스가 켜짐 설정과 함께 연결합니다.
    internal Func<GameSettings, LoadPhaseSetFile?>? PhaseSets { get; set; }

    // 이 시작을 구간별 집합 경로가 맡았으면 Handle 이 돌려줄 값, 맡지 않았으면 null (지금 경로로).
    private bool? HandlePhase(GameSettings g, ProcessStart start, CancellationToken stop)
    {
        if (!_env.LoadPhasePrewarmEnabled() || LauncherExes.Is(start.ExeName) || PhaseSets?.Invoke(g) is not { Keys.Count: > 0 } sets)
        {
            return null;
        }

        DateTimeOffset now = _now();
        bool othersRunning = _env.OtherRunning(g, start) || RunningOther(g, start) is not null;
        (int order, DateTimeOffset openUntil) = _phase.TryGetValue(g.Name, out (int Order, DateTimeOffset OpenUntil) state) ? state : (0, DateTimeOffset.MinValue);
        if (othersRunning && now < openUntil)
        {
            _log.Info($"{g.Name}: load phase prewarm key {order}:{start.ExeName}: {start.ExeName} start absorbed into the open phase");
            ReportStream(start, "skipped", "load phase open", null, null, null);
            return false;
        }

        order = othersRunning ? order + 1 : 1; // 다른 등록 프로세스가 없었으면 새 플레이의 첫 구간
        _phase[g.Name] = (order, now + PhaseOpen);
        if (sets.ForKey(order, start.ExeName) is not { } key)
        {
            return null;
        }

        try
        {
            return RunPhase(g, start, sets, key, order, now, stop);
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

    private bool? RunPhase(GameSettings g, ProcessStart start, LoadPhaseSetFile sets, LoadPhaseKeySet key, int order, DateTimeOffset now, CancellationToken stop)
    {
        string label = $"key {order}:{start.ExeName}";
        void Skip(string why)
        {
            _log.Info($"{g.Name}: load phase prewarm {label} skipped ({why})");
            ReportStream(start, "skipped", why, null, null, null);
        }

        if (_last.TryGetValue(g.Name, out DateTimeOffset prev) && now - prev < Cooldown)
        {
            Skip("cooldown");
            return false;
        }

        IReadOnlyList<ReadOp>? ops = _streamer.PlanLoadPhase(g, sets, key, stop);
        if (ops is not { Count: > 0 })
        {
            return null; // 쓸 블록이 없으면 (파일이 바뀜) 지금 경로
        }

        using DiskReadCoordinator.Lease? lease = _coordinator?.TryBegin(g.OriginRoot, "load phase prewarm", stop, g.OriginRoot, allowWhileYielded: true, preserveGameKey: g.Name);
        if (_coordinator is not null && lease is null)
        {
            Skip("disk yielded");
            return false;
        }

        _last[g.Name] = now;
        long target = ops.Sum(o => o.Length);
        double? resident = _env.ResidentShare(g, ops, lease?.Token ?? stop);
        double[] gaps = [.. key.Gaps.TakeLast(LoadPhaseRules.GapObservations).Order()];
        double? budget = gaps.Length >= LoadPhaseRules.MinGapObservations ? gaps[gaps.Length / 4] : null;
        double age = Math.Max(0, _env.Age(start).TotalSeconds);
        int cap;
        if (budget is { } b)
        {
            cap = (int)Math.Max(1, Math.Floor(b - age));
        }
        else if (resident is >= UnknownBudgetMinResident)
        {
            cap = UnknownBudgetCapSeconds; // 틈 관측이 모자라면 읽지 않고 다시 참조만: 거의 다 남아 있을 때만 짧게 한 번 훑음
        }
        else
        {
            Skip($"gap budget withheld ({gaps.Length} observations, need {LoadPhaseRules.MinGapObservations}) and {(resident is { } r0 ? $"only {r0 * 100:0}% of the set is in memory" : "residency unknown")}");
            return false;
        }

        StreamOutcome o = RunStream(g, lease, stop, new StreamSpec(ops, null, false, true, null, true, true, ServiceReadPath.PhasePrewarm, true, true, cap));
        LoadPhases?.ServiceReads.Add(g.OriginRoot, o.Stats.Bytes, g.Name, ServiceReadPath.PhasePrewarm); // 로딩 판정이 이 읽기를 게임의 로딩으로 보지 않게 함 (켜졌을 때만)
        string reason = o.BulkStopped ? "bulk read started" : o.CapStopped ? "gap budget" : o.OtherStop ?? (o.Cancelled ? "cancelled" : "done");
        double read = resident is { } share ? o.Stats.Bytes * (1 - share) : double.NaN;
        _log.Info(string.Create(CultureInfo.InvariantCulture,
            $"{g.Name}: load phase prewarm {label}: target {target >> 20} MiB in {ops.Count} ranges, in memory at start {(resident is { } s ? (s * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "unknown")}, "
            + $"accepted {o.Stats.Bytes >> 20} MiB in {o.Seconds:F1} s (estimated read {(double.IsNaN(read) ? "unknown" : ((long)read >> 20).ToString(CultureInfo.InvariantCulture))} MiB, the rest re-referenced), "
            + $"gap budget {(budget is { } bb ? bb.ToString("F1", CultureInfo.InvariantCulture) + " s" : "withheld")} ({gaps.Length} observations), actual gap {(o.BulkStopped ? o.BulkAtSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s" : "not seen")}, stopped: {reason}, method re-reference only"));
        ReportStream(start, reason is "done" or "bulk read started" or "gap budget" ? "completed" : reason == "cancelled" ? "cancelled" : "stopped", reason is "done" ? null : reason, o.Stats.Bytes, o.Seconds, o.MbPerSecond);
        return reason is "done" or "bulk read started" or "gap budget";
    }
}
