using AsterCache.Core.Logging;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 세션 시작과 비우기 판정·실행. 판정 논리는 YieldPressure 의 순수 함수입니다.
public sealed partial class BackgroundYield
{
    // 쓰고 있는 프로세스를 뺀 낮추기는 항상, 비우기는 (가용 - 게임이 가져갈 양) 이 하한보다 모자랄 때만 그 모자라는 만큼 (조회가 안 되는 것은 대기 목록 통계뿐이고 가용 메모리는 항상 읽음).
    private YieldStart StartSession(DateTimeOffset now)
    {
        _lastBegin = now;
        (_active, _lastActivity, _lastMaintain, _lastTrim) = (true, now, now, now);
        long before = env.AvailableMib();
        _startAvailableMib = before;
        SampleUsage(env.Monotonic());
        _skipped.Clear();
        IReadOnlyList<(int Pid, string Exe)> processes = env.Processes();
        Revalidate(processes);
        List<YieldTarget> found = Select(processes, _ => false);
        _targets.Clear();
        foreach (YieldTarget t in found)
        {
            _targets[t.Pid] = t;
        }

        if (_lowered.Count == 0)
        {
            _cpuApplied = CpuEnabled && GameRunning(processes); // 이미 낮춘 대상이 있는 채 다시 시작하면 그 대상의 CPU 등급은 틱의 LowerCpuLate 가 이어서 낮춤 (여기서 적용된 것으로 쳐 버리지 않음)
        }

        StartFast(processes);
        var begun = new YieldTally();
        (int lowered, int ioLowered, int cpuLowered) = Lower(found, processes, tally: begun);
        int spared = found.Count(t => !t.InheritOnly && _usage.IsInUse(t.Pid));
        _lastRepurposed = QueryLists()?.CacheRepurposedBytes;
        (long need, long expectedMib, long floorMib) = Shortfall(processes, before);
        _beginTrimmed = need > 0;
        if (!_beginTrimmed)
        {
            return new YieldStart(before, 0, 0, lowered, ioLowered, cpuLowered, false, spared, 0, expectedMib, floorMib, begun.InUse, FailureSuffix(begun));
        }

        TrimRound trimmed = TrimAll(found, now, need, begun);
        return new YieldStart(before, trimmed.Count, trimmed.Reclaimed, lowered, ioLowered, cpuLowered, true, spared, need >> 20, expectedMib, floorMib, begun.InUse, FailureSuffix(begun), trimmed.Before);
    }

    // 조회 실패는 세션당 한 번만 알립니다.
    private MemoryLists? QueryLists()
    {
        MemoryLists? lists = env.Lists();
        if (lists is null && !_listsWarned)
        {
            _listsWarned = true;
            log.Warn("background yield: memory lists unavailable, trimming once per session");
        }

        return lists;
    }

    // 쓰고 있지 않은 대상 가운데 작업 집합이 TrimMinBytes 이상인 것을 큰 것부터, 실제로 회수한 양이 needBytes 가 될 때까지만 비웁니다.
    // 대상마다 비우기 전·직후의 작업 집합을 기록해 (TrimMemo) 회수량으로 삼습니다. 비운 대상을 건너뛰는 경우 (후보에서 빼는 사유별로 센 값을 돌려줌):
    // 이전 회차에서 되찬 것으로 판정된 대상 (Regained), 이 세션에서 TrimMaxPerTarget 번 비운 대상 (AtLimit), 비운 뒤 뚜렷이 늘지 않은 대상 (NotGrown).
    private TrimRound TrimAll(IEnumerable<YieldTarget> targets, DateTimeOffset now, long needBytes, YieldTally tally)
    {
        using var activity = ServiceActivity.Begin(ServiceOp.Trim); // 초 단위 기록의 동작 표시
        TrimRound round = default;
        foreach (YieldTarget t in targets.Where(t => !t.InheritOnly && t.WorkingSetBytes >= TrimMinBytes && !_usage.IsInUse(t.Pid)).OrderByDescending(t => t.WorkingSetBytes))
        {
            if (round.Reclaimed >= needBytes)
            {
                break;
            }

            bool known = _trimMemo.TryGetValue(t.Pid, out TrimMemo memo) && memo.Created == t.Created;
            if (known && memo.Busy)
            {
                round.Regained++;
            }
            else if (known && memo.Count >= TrimMaxPerTarget)
            {
                round.AtLimit++;
            }
            else if (known && !YieldPressure.GrewMarkedly(t.WorkingSetBytes, memo.After))
            {
                round.NotGrown++; // 비운 뒤 뚜렷이 늘지 않은 프로세스는 다시 비우지 않음
            }
            else
            {
                round.Attempted++;
                WriteResult result = env.Trim(t.Pid, t.Created);
                tally.Count(result);
                if (result == WriteResult.Done)
                {
                    long after = env.Describe(t.Pid)?.WorkingSetBytes ?? t.WorkingSetBytes; // 직후에 다시 읽은 값: 못 읽으면 회수량 0 으로 봄
                    long reclaimed = Math.Max(0, t.WorkingSetBytes - after);
                    (round.Count, round.Reclaimed, round.Before) = (round.Count + 1, round.Reclaimed + reclaimed, round.Before + t.WorkingSetBytes);
                    _trimMemo[t.Pid] = new TrimMemo(t.Created, t.WorkingSetBytes, false, after, (known ? memo.Count : 0) + 1);
                }
            }
        }

        _lastTrim = now; // 비우기에 걸린 시간을 빼지 않음 (다음 유지 주기의 간격 판정이 한 주기를 건너뛰지 않게)
        return round;
    }

    // 비운 대상마다 (되참으로 표시되지 않은 것만) 지금 작업 집합을 다시 읽어, 비운 직후보다 그 대상 회수량의 절반 이상 늘었으면 되찬 (실제로 쓰는) 프로그램으로 표시해 이 세션에서 다시 비우지 않습니다.
    // 프로세스를 다시 열어 읽는 것은 비운 대상뿐이고 (조회 권한), 읽은 생성 시각이 기록과 다르면 (번호를 다른 프로세스가 이어받음) 기록을 버립니다. 일시적으로 읽지 못하면 기록을 그대로 두고 다음 유지에 다시 봅니다.
    // 새로 되찬 것으로 표시된 대상의 수와 되찬 양의 합을 돌려주고, 마지막 비우기의 첫 판정이 이번이었으면 (그 결과를 로그에 한 번 실으려고) 그 사실도 함께 돌려줍니다.
    private (int Count, long Bytes, bool First) JudgeRegained()
    {
        int count = 0;
        long bytes = 0;
        bool first = false;
        foreach ((int pid, TrimMemo memo) in _trimMemo.Where(e => !e.Value.Busy).ToList())
        {
            if (env.Describe(pid) is not { } info)
            {
                continue;
            }

            if (info.Created != memo.Created)
            {
                _ = _trimMemo.Remove(pid);
                continue;
            }

            first |= !memo.Judged;
            long regained = Math.Max(0, info.WorkingSetBytes - memo.After);
            bool busy = YieldPressure.RegainedHalf(regained, memo.Reclaimed);
            _trimMemo[pid] = memo with { Busy = busy, Judged = true };
            if (busy)
            {
                (count, bytes) = (count + 1, bytes + regained);
            }
        }

        return (count, bytes, first);
    }

    // 비운 회차 줄의 앞부분 (세션 시작과 유지가 같은 모양): 비운 대상 수, 실제 회수량, 비우기 전 작업 집합.
    private static string TrimText(TrimRound round) =>
        $"{round.Count} processes ({round.Reclaimed >> 20} MiB reclaimed of {round.Before >> 20} MiB working set)";

    // 유지 (2분마다, 등록 게임이 실행 중일 때): 새로 뜬 대상에 우선순위를 낮추고, 마지막 비우기 뒤 RetrimEvery 가 지났고 직전 유지 이후 캐시가 RetrimCacheBytes 이상 재사용됐고 가용 메모리가 시작 때와 같은 조건으로 모자랄 때만 그 모자라는 만큼 다시 비웁니다.
    // 대상마다 직전 회차의 되참을 먼저 판정하고 (JudgeRegained), 후보가 남지 않으면 그 회차는 건너뜁니다. 전역 중단은 없습니다: 한 번 효과가 작았다고 이 플레이의 비우기를 끝내지 않고 대상별 판정과 횟수 상한만 씁니다.
    // 대기 목록은 매 유지마다 한 번 읽어 기준점을 갱신합니다 (틱마다가 아님).
    private void Maintain(IReadOnlyList<(int Pid, string Exe)> processes, DateTimeOffset now)
    {
        TimeSpan span = now - _lastMaintain;
        _lastMaintain = now;
        Revalidate(processes);
        HashSet<int> alive = [.. processes.Select(p => p.Pid)];
        Dictionary<int, string> names = NamesOf(processes);
        foreach (int pid in _targets.Values.Where(t => !names.TryGetValue(t.Pid, out string? now) || !string.Equals(now, t.Exe, StringComparison.OrdinalIgnoreCase)).Select(t => t.Pid).ToList())
        {
            _ = _targets.Remove(pid); // 끝났거나 같은 pid 를 다른 이름의 프로세스가 이어받음 (그러면 아래 Select 가 새 프로세스로 다시 고름)
        }

        _skipped.RemoveWhere(pid => !alive.Contains(pid));
        foreach (int pid in _trimMemo.Keys.Where(pid => !alive.Contains(pid)).ToList())
        {
            _ = _trimMemo.Remove(pid);
        }

        List<YieldTarget> fresh = Select(processes, pid => _targets.ContainsKey(pid) || _skipped.Contains(pid));
        foreach (YieldTarget t in fresh)
        {
            _targets[t.Pid] = t;
        }

        var round = new YieldTally();
        _ = Lower(fresh, processes, tally: round);
        LowerDeferredMemory(processes, round);
        ReclassifyInUse(processes, round);
        PruneEnded(names);
        LogTally(round, span);
        long? repurposed = QueryLists()?.CacheRepurposedBytes;
        long? delta = repurposed - _lastRepurposed;
        _lastRepurposed = repurposed;
        long availableMib = env.AvailableMib();
        (int regainedCount, long regainedBytes, bool judged) = JudgeRegained();
        string judgedText = judged ? $", last round: {regainedCount} processes regained half or more of what was reclaimed ({regainedBytes >> 20} MiB regained)" : string.Empty;
        if (!YieldPressure.ShouldRetrim(now - _lastTrim, delta))
        {
            (string kind, string why) = delta is null ? ("lists", "memory lists unreadable")
                : now - _lastTrim < RetrimEvery ? ("interval", $"{(int)(now - _lastTrim).TotalSeconds} s since the last trim, less than {(int)RetrimEvery.TotalSeconds} s")
                : ("cache", $"cache repurposed {delta.Value >> 20} MiB since the last check, less than {RetrimCacheBytes >> 20} MiB");
            LogTrimSkip("condition " + kind, $"background yield: not trimmed, condition not met ({why}){judgedText}", judged);
            return;
        }

        (long need, long expectedMib, long floorMib) = Shortfall(processes, availableMib);
        string facts = $"available {availableMib} MiB, expected game use {expectedMib} MiB, floor {floorMib} MiB";
        if (need <= 0)
        {
            LogTrimSkip("sufficient", $"background yield: not trimmed, memory is sufficient ({facts}), cache repurposed {delta!.Value >> 20} MiB in {(int)span.TotalSeconds} s{judgedText}", judged);
            return;
        }

        List<YieldTarget> measured = Measure(processes);
        int spared = measured.Count(t => !t.InheritOnly && _usage.IsInUse(t.Pid));
        var trimTally = new YieldTally();
        TrimRound trimmed = TrimAll(measured, now, need, trimTally);
        if (trimmed.Attempted == 0)
        {
            LogTrimSkip("candidates", $"background yield: not trimmed, no candidates ({trimmed.Regained} regained processes, {trimmed.AtLimit} at the limit of {TrimMaxPerTarget} trims, {trimmed.NotGrown} not grown since the last trim, {spared} in-use processes spared; shortfall {need >> 20} MiB, {facts}){judgedText}", judged);
            return;
        }

        _lastTrimSkip = null;
        log.Info($"background yield: trimmed again {TrimText(trimmed)}, shortfall {need >> 20} MiB, cache repurposed {delta!.Value >> 20} MiB in {(int)span.TotalSeconds} s, {trimmed.Regained} regained and {trimmed.AtLimit} at the limit of {TrimMaxPerTarget} trims and {trimmed.NotGrown} not grown skipped, {spared} in-use processes spared, {facts}{judgedText}{FailureSuffix(trimTally)}");
    }

    // 건너뛴 사유의 줄은 사유 종류가 바뀔 때 (또는 직전 회차의 되참 판정 결과를 실을 때) 만 남깁니다: 2분마다 같은 줄이 쌓이지 않게.
    private void LogTrimSkip(string kind, string line, bool force)
    {
        if (force || kind != _lastTrimSkip)
        {
            _lastTrimSkip = kind;
            log.Info(line);
        }
    }
}

/// 한 회차의 비우기 결과: 비운 대상 수와 그 대상들의 실제 회수량 (비우기 전 − 직후), 비우기 전 작업 집합의 합, 비우기를 시도한 수, 후보에서 뺀 대상의 사유별 수.
internal struct TrimRound
{
    public int Count;
    public int Attempted;
    public long Reclaimed;
    public long Before;
    public int Regained;
    public int AtLimit;
    public int NotGrown;
}
