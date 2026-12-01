using AsterCache.Core.Logging;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 세션 시작과 비우기 판정·실행. 판정 논리는 YieldPressure 의 순수 함수입니다.
public sealed partial class BackgroundYield
{
    // 쓰고 있는 프로세스를 뺀 낮추기는 항상, 비우기는 (가용 - 게임이 가져갈 양) 이 하한보다 모자랄 때만 그 모자라는 만큼 (조회가 안 되는 것은 대기 목록 통계뿐이고 가용 메모리는 항상 읽음).
    private YieldStart StartSession(DateTimeOffset now)
    {
        _sessionOpenedAt = _active ? _sessionOpenedAt : now;
        _carried = _active ? _carried : [.. _lowered.Values.Select(l => (l.Pid, l.Created))];
        _tickList = null;
        _scanRead = false;
        if (!_active)
        {
            _lastState = null; // 세션 시작 뒤 첫 쓰기는 항상 씀
            _undecided.Clear();
        }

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
        (int spared, long sparedBytes, int sparedUnread) = Spared(found);
        long? repurposedAtStart = QueryLists()?.CacheRepurposedBytes;
        (_lastRepurposed, _earlyRepurposed, _earlyAt) = (repurposedAtStart, repurposedAtStart, now);
        (long need, long expectedMib, long floorMib) = Shortfall(processes, before);
        _beginTrimmed = need > 0;
        if (!_beginTrimmed)
        {
            return new YieldStart(before, 0, 0, lowered, ioLowered, cpuLowered, false, spared, 0, expectedMib, floorMib, begun.InUse, FailureSuffix(begun), CpuKept: begun.CpuKept, SparedBytes: sparedBytes, SparedUnread: sparedUnread);
        }

        if (_trimMemo.Count > 0)
        {
            _ = JudgeTargets(found); // 활성 세션에서 추가 실행 파일이 떠 이 경로가 다시 도는 경우: 이미 비운 대상은 방금 읽은 표본으로 되참 판정을 먼저 함 (횟수 상한과 세션 누적 상한은 TrimAll 이 적용)
        }

        TrimRound trimmed = TrimAll(found, now, need, begun);
        return new YieldStart(before, trimmed.Count, trimmed.Reclaimed, lowered, ioLowered, cpuLowered, true, spared, need >> 20, expectedMib, floorMib, begun.InUse, FailureSuffix(begun), trimmed.Before, trimmed.Attempted, CpuKept: begun.CpuKept, SparedBytes: sparedBytes, SparedUnread: sparedUnread);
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

    // 쓰고 있지 않은 대상 가운데 작업 집합이 TrimMinBytes 이상인 것을 큰 것부터, 비우기 전 작업 집합 (표본) 의 합이 needBytes 가 될 때까지만 비웁니다 (부족분을 채웠는지는 예전과 같은 기준이라 같은 압박에서 비우는 대상 수가 늘지 않음).
    // 실제 회수량은 비우는 핸들에서 읽은 직전·직후 작업 집합의 차이로 재서 TrimMemo 와 로그·되참 판정에만 씁니다. 세션 누적 상한 (TrimSessionLimitDivisor): 이 세션에서 비운 대상의 비우기 전 작업 집합 합이 물리 메모리의 절반에 닿으면 더 비우지 않습니다.
    // 비운 대상을 건너뛰는 경우 (후보에서 빼는 사유별로 센 값을 돌려줌): 되찬 것으로 판정된 대상 (Regained), 이 세션에서 TrimMaxPerTarget 번 비운 대상 (AtLimit), 마지막으로 비운 지 retrimAfter 가 안 된 대상 (TooSoon), 비운 뒤 뚜렷이 늘지 않은 대상 (NotGrown).
    // retrimAfter: 같은 대상을 다시 비우기까지의 최소 간격 (30초 점검이 2분 유지보다 짧은 간격으로 돌아도 되참 판정에 2분을 주려고 RetrimEvery 를 줌, 기본 0 = 제한 없음).
    // early: 30초 점검이 부름 (마지막 비우기 시도 시각을 _lastTrim 이 아니라 _lastEarlyTrim 에 적어, 2분 유지의 간격 판정이 30초 점검 때문에 달라지지 않게).
    private TrimRound TrimAll(IEnumerable<YieldTarget> targets, DateTimeOffset now, long needBytes, YieldTally tally, TimeSpan retrimAfter = default, bool early = false)
    {
        using var activity = ServiceActivity.Begin(ServiceOp.Trim); // 초 단위 기록의 동작 표시
        TrimRound round = default;
        long cap = env.PhysicalBytes() / TrimSessionLimitDivisor; // 물리 메모리를 모르면 (0) 상한을 걸지 않음
        foreach (YieldTarget t in targets.Where(t => !t.InheritOnly && t.WorkingSetBytes >= TrimMinBytes && !_usage.IsInUse(t.Pid, t.Created)).OrderByDescending(t => t.WorkingSetBytes))
        {
            if (round.Before >= needBytes)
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
            else if (known && now - memo.TrimmedAt < retrimAfter)
            {
                round.TooSoon++;
            }
            else if (known && !YieldPressure.GrewMarkedly(t.WorkingSetBytes, memo.After))
            {
                round.NotGrown++; // 비운 뒤 뚜렷이 늘지 않은 프로세스는 다시 비우지 않음
            }
            else if (cap > 0 && _trimmedTotal >= cap)
            {
                round.BudgetHit = true;
                break;
            }
            else
            {
                round.Attempted++;
                TrimOutcome outcome = env.Trim(t.Pid, t.Created);
                tally.Count(outcome.Result);
                if (outcome.Result == WriteResult.Done)
                {
                    long beforeWs = outcome.Before ?? t.WorkingSetBytes; // 읽지 못했으면 회수량 0 으로 봄
                    long afterWs = outcome.After ?? beforeWs;
                    (round.Count, round.Reclaimed, round.Before) = (round.Count + 1, round.Reclaimed + Math.Max(0, beforeWs - afterWs), round.Before + t.WorkingSetBytes);
                    _trimmedTotal += t.WorkingSetBytes;
                    _trimMemo[t.Pid] = new TrimMemo(t.Created, beforeWs, false, afterWs, (known ? memo.Count : 0) + 1, TrimmedAt: now);
                }
            }
        }

        if (early)
        {
            _lastEarlyTrim = now;
        }
        else
        {
            _lastTrim = now; // 비우기에 걸린 시간을 빼지 않음 (다음 유지 주기의 간격 판정이 한 주기를 건너뛰지 않게)
        }

        return round;
    }

    // 비운 대상마다 (되참으로 표시되지 않은 것만) 읽은 새 표본으로, 비운 직후보다 그 대상 회수량의 절반 이상 늘었으면 되찬 (실제로 쓰는) 프로그램으로 표시해 이 세션에서 다시 비우지 않습니다.
    // 표본은 대상을 고를 때와 같은 순서로 얻은 것만 씁니다 (세션 시작은 Select, 유지는 MeasureOne: 프로세스 목록의 이름·세션을 먼저 확인하고 통과한 것만 조회 권한으로 열어 생성 시각이 같을 때만 값을 씀).
    // 기록과 생성 시각이 다른 대상 (번호를 다른 프로세스가 이어받음) 의 기록은 버립니다. 목록에 없다는 이유로는 지우지 않습니다 (열거가 끝까지 가지 못했을 수 있음): 끝난 프로세스의 기록은 세션이 끝날 때까지 남고, 상한은 대상별 횟수와 세션 누적 상한이 지킵니다.
    // 새로 되찬 것으로 표시된 대상의 수와 되찬 양의 합, 이번에 처음 판정된 대상 수를 돌려줍니다.
    private (int Busy, long Bytes, int First) JudgeTargets(IEnumerable<YieldTarget> samples)
    {
        int busyCount = 0;
        long bytes = 0;
        int first = 0;
        foreach (YieldTarget t in samples)
        {
            if (!_trimMemo.TryGetValue(t.Pid, out TrimMemo memo) || memo.Busy)
            {
                continue;
            }

            if (memo.Created != t.Created)
            {
                _ = _trimMemo.Remove(t.Pid);
                continue;
            }

            first += memo.Judged ? 0 : 1;
            long regained = Math.Max(0, t.WorkingSetBytes - memo.After);
            bool busy = YieldPressure.RegainedHalf(regained, memo.Reclaimed);
            _trimMemo[t.Pid] = memo with { Busy = busy, Judged = true };
            if (busy)
            {
                (busyCount, bytes) = (busyCount + 1, bytes + regained);
            }
        }

        return (busyCount, bytes, first);
    }

    // 유지: 되참으로 표시되지 않은 기록마다 현재 대상의 새 표본을 얻어 판정합니다. 대상의 생성 시각이 기록과 다르면 기록을 버리고, 대상이 아니거나 읽지 못하면 그대로 둡니다.
    // skip: 읽지 않을 번호 (30초 점검이 새로 제외된 대상을 열지 않으려고 줌).
    private (int Busy, long Bytes, int First) JudgeMemos(Dictionary<int, string> names, HashSet<int>? skip = null)
    {
        var samples = new List<YieldTarget>();
        foreach ((int pid, TrimMemo memo) in _trimMemo.Where(e => !e.Value.Busy).ToList())
        {
            if (!_targets.TryGetValue(pid, out YieldTarget t) || skip?.Contains(pid) == true)
            {
                continue;
            }

            if (t.Created != memo.Created)
            {
                _ = _trimMemo.Remove(pid);
            }
            else if (MeasureOne(t, names) is { } sample)
            {
                samples.Add(sample);
            }
        }

        return JudgeTargets(samples);
    }

    // 비운 회차 줄의 앞부분 (세션 시작과 유지가 같은 모양): 비운 대상 수, 실제 회수량, 비우기 전 작업 집합.
    private static string TrimText(TrimRound round) =>
        $"{round.Count} processes ({round.Reclaimed >> 20} MiB reclaimed of {round.Before >> 20} MiB working set)";

    // 세션 시작 뒤 처음 EarlyRetrimWindow 안인지 (이 동안은 30초 틱마다 다시 비우기를 판단).
    private bool InEarlyRetrimWindow(DateTimeOffset now) => _lastBegin is { } begin && now - begin < EarlyRetrimWindow;

    // 시작 뒤 처음 5분의 30초 점검 (2분 유지가 도는 틱을 뺀 틱마다): 아래 유지의 다시 비우기 판단만 앞당겨 같은 조건으로 합니다. 우선순위 낮추기·되돌리기·새 대상 고르기·낮춘 기록 정리·상태 파일 쓰기는 하지 않습니다 (2분 유지의 일).
    // 추가되는 조회는 대기 목록 통계 한 번과, 비운 대상의 되참 판정에 쓰는 대상별 조회 권한 읽기뿐입니다 (프로세스 표본은 틱마다 이미 뜸). 판단이 비우기까지 가면 대상 전체를 다시 읽는 것은 2분 유지와 같습니다.
    private void EarlyRetrim(IReadOnlyList<(int Pid, string Exe)> processes, DateTimeOffset now) =>
        RetrimCheck(now, now - _earlyAt, NamesOf(processes), processes, early: true);

    // 30초 점검용: 세션 중 등록된 게임이나 바뀐 설정으로 지금은 제외 대상이 된 대상의 번호. Revalidate 와 같은 판정이지만 우선순위·기록·상태 파일을 건드리지 않고 프로세스도 열지 않습니다 (그 대상은 이번 비우기에서만 건너뛰고, 되돌리기와 기록 정리는 다음 2분 유지가 함).
    private HashSet<int> ExcludedTargets()
    {
        var games = settings().Games;
        HashSet<string> gameExes = BackgroundProcessRules.GameExes(games);
        var knownFolders = env.KnownGameFolders();
        return [.. _targets.Values.Where(t => ExcludedNow(t.Pid, t.Exe, t.Path, games, gameExes, knownFolders, t.InheritOnly)).Select(t => t.Pid)];
    }

    // 유지 (2분마다, 등록 게임이 실행 중일 때): 새로 뜬 대상에 우선순위를 낮추고, 마지막 비우기 뒤 RetrimEvery 가 지났고 직전 유지 이후 캐시가 RetrimCacheBytes 이상 재사용됐고 가용 메모리가 시작 때와 같은 조건으로 모자랄 때만 그 모자라는 만큼 다시 비웁니다.
    // 비운 대상마다 되참을 먼저 판정하고 (JudgeMemos), 후보가 남지 않으면 그 회차는 건너뜁니다. 전역 중단은 없습니다: 한 번 효과가 작았다고 이 플레이의 비우기를 끝내지 않고 대상별 판정과 횟수 상한, 세션 누적 상한만 씁니다.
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
        List<YieldTarget> fresh = Select(processes, pid => _targets.ContainsKey(pid) || _skipped.Contains(pid));
        foreach (YieldTarget t in fresh)
        {
            _targets[t.Pid] = t;
        }

        var round = new YieldTally();
        _ = Lower(fresh, processes, tally: round);
        RejudgeUndecided(processes, names);
        LowerDeferredMemory(processes, round);
        ReclassifyInUse(processes, round);
        ReleaseRealtimeCpu(processes); // 낮춘 뒤 실시간 스레드가 보인 프로세스는 CPU 등급만 되돌림
        PruneEnded(names);
        LogTally(round, span);
        RetrimCheck(now, span, names, processes, early: false);
    }

    // 다시 비우기 판단과 실행 (2분 유지와 처음 5분의 30초 점검이 같이 씀): 같은 조건·같은 대상 고르기·같은 상한이고, 2분 유지의 동작은 30초 점검이 없을 때와 같습니다.
    // 2분 유지: 간격은 _lastTrim (시작과 2분 유지만 갱신) 뒤 RetrimEvery, 캐시 재사용 기준점은 _lastRepurposed (2분 유지가 읽을 때마다 새로 잡음).
    // 30초 점검: 간격은 어느 경로든 마지막 비우기 시도 (_lastTrim, _lastEarlyTrim 중 늦은 쪽) 뒤 EarlyRetrimEvery, 캐시 재사용 기준점은 _earlyRepurposed (시작, 그리고 30초 점검이나 2분 유지가 비우기를 시도한 때만 새로 잡음: 메모리가 충분해 비우지 않은 점검은 쌓인 재사용을 소진하지 않음).
    // 30초 점검은 새로 제외된 대상을 열지도 비우지도 않습니다 (ExcludedTargets). 같은 대상은 어느 경로에서든 RetrimEvery 안에 다시 비우지 않습니다.
    private void RetrimCheck(DateTimeOffset now, TimeSpan span, Dictionary<int, string> names, IReadOnlyList<(int Pid, string Exe)> processes, bool early)
    {
        HashSet<int>? excluded = early ? ExcludedTargets() : null;
        long? repurposed = QueryLists()?.CacheRepurposedBytes;
        long? previous = early ? _earlyRepurposed : _lastRepurposed;
        long? delta = repurposed - previous;
        if (!early)
        {
            _lastRepurposed = repurposed;
        }
        else if (previous is null && repurposed is not null)
        {
            (_earlyRepurposed, _earlyAt) = (repurposed, now); // 기준점이 없던 30초 점검은 읽은 값만 기준으로 삼음 (조회가 실패한 회차는 있던 기준점을 지우지 않음)
        }

        long availableMib = env.AvailableMib();
        (int regainedCount, long regainedBytes, int checkedFirst) = JudgeMemos(names, excluded);
        bool judged = regainedCount > 0 || checkedFirst > 0;
        string judgedText = judged ? $", regain check: {checkedFirst} processes checked for the first time, {regainedCount} newly marked as regained half or more of what was reclaimed ({regainedBytes >> 20} MiB regained)" : string.Empty;
        TimeSpan since = now - (early && _lastEarlyTrim > _lastTrim ? _lastEarlyTrim : _lastTrim);
        TimeSpan every = early ? EarlyRetrimEvery : RetrimEvery;
        if (!YieldPressure.ShouldRetrim(since, delta, every))
        {
            (string kind, string why) = repurposed is null ? ("lists", "memory lists unreadable")
                : previous is null ? ("baseline", "no earlier reading of the memory lists to compare with, the reading is kept for the next check")
                : since < every ? ("interval", $"{(int)since.TotalSeconds} s since the last trim, less than {(int)every.TotalSeconds} s")
                : ("cache", $"cache repurposed {delta!.Value >> 20} MiB since the last check, less than {RetrimCacheBytes >> 20} MiB");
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

        List<YieldTarget> measured = Measure(processes, excluded);
        (int spared, long sparedBytes, int sparedUnread) = Spared(measured);
        string sparedText = SparedText(spared, sparedBytes, sparedUnread);
        var trimTally = new YieldTally();
        TrimRound trimmed = TrimAll(measured, now, need, trimTally, RetrimEvery, early);
        if (trimmed.Attempted > 0)
        {
            (_earlyRepurposed, _earlyAt) = (repurposed, now); // 비우기를 시도한 회차 뒤의 재사용만 30초 점검의 다음 판단에 셈
        }

        if (trimmed.Attempted == 0)
        {
            string reason = trimmed.BudgetHit
                ? $"session limit reached ({_trimmedTotal >> 20} MiB of working sets emptied in this session, limit {env.PhysicalBytes() / TrimSessionLimitDivisor >> 20} MiB)"
                : $"no candidates ({trimmed.Regained} regained processes, {trimmed.AtLimit} at the limit of {TrimMaxPerTarget} trims, {trimmed.NotGrown} not grown since the last trim{TooSoonText(trimmed)}, {sparedText})";
            string kind = trimmed.BudgetHit ? "budget" : $"candidates {trimmed.Regained}/{trimmed.AtLimit}/{trimmed.NotGrown}/{trimmed.TooSoon}/{spared}"; // 사유별 수가 바뀌면 다시 남김
            LogTrimSkip(kind, $"background yield: not trimmed, {reason}; shortfall {need >> 20} MiB, {facts}{judgedText}", judged);
            return;
        }

        _lastTrimSkip = null;
        if (trimmed.Count == 0)
        {
            log.Info($"background yield: trimming failed for {trimmed.Attempted} processes ({trimTally.FailureText}), shortfall {need >> 20} MiB, {facts}{judgedText}");
            return;
        }

        log.Info($"background yield: trimmed again {TrimText(trimmed)}, shortfall {need >> 20} MiB, cache repurposed {delta!.Value >> 20} MiB in {(int)span.TotalSeconds} s, {trimmed.Regained} regained and {trimmed.AtLimit} at the limit of {TrimMaxPerTarget} trims and {trimmed.NotGrown} not grown skipped{TooSoonText(trimmed)}, {sparedText}, {facts}{judgedText}{FailureSuffix(trimTally)}");
    }

    // 같은 대상을 RetrimEvery 안에 다시 비우지 않아 뺀 수 (없으면 빈 문자열: 2분 유지만 도는 때는 지금까지와 같은 줄).
    private static string TooSoonText(TrimRound round) => round.TooSoon > 0 ? $", {round.TooSoon} trimmed less than {(int)RetrimEvery.TotalSeconds} s ago" : string.Empty;

    // 건너뛴 사유의 줄은 사유 종류가 바뀔 때 (또는 되참 판정 결과를 실을 때) 만 남깁니다: 2분마다 같은 줄이 쌓이지 않게.
    private void LogTrimSkip(string kind, string line, bool force)
    {
        if (force || kind != _lastTrimSkip)
        {
            _lastTrimSkip = kind;
            log.Info(line);
        }
    }
}

/// 한 회차의 비우기 결과: 비운 대상 수와 그 대상들의 실제 회수량 (비우는 핸들에서 읽은 직전 − 직후), 비우기 전 작업 집합 (표본) 의 합, 비우기를 시도한 수, 세션 누적 상한에 닿았는지, 후보에서 뺀 대상의 사유별 수.
internal struct TrimRound
{
    public int Count;
    public int Attempted;
    public long Reclaimed;
    public long Before;
    public bool BudgetHit;
    public int Regained;
    public int AtLimit;
    public int NotGrown;
    public int TooSoon;
}
