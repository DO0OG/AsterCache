using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 되돌리기·다시 거르기·측정: 이미 기억한 대상과 낮춘 프로세스를 다룹니다.
public sealed partial class BackgroundYield
{
    // 같은 프로세스 (pid 와 생성 시각이 같음) 일 때만 원래 값으로 되돌립니다. 열기 전에 현재 프로세스 목록에서 pid 의 이름을 확인해
    // 없거나 (끝남), 기록한 이름과 다르거나, 기록이 없는 옛 항목이 이름 제외 규칙에 걸리거나, 세션 0 이면 열지 않고 버립니다 (pid 재사용).
    // 열거가 끝까지 가지 못한 목록 (complete 거짓) 에서 이름이 없는 것은 끝난 것인지 알 수 없어 버리지 않고 남깁니다. 세션이나 프로세스 설명을 읽지 못해도 (일시 실패일 수 있음) 같은 프로세스인지 알 수 없어 쓰지 않고 기록을 남겨 다시 시도하게 합니다 (버리면 원래 값을 잃음).
    // 메모리·I/O·CPU 는 각각 되돌리고, 쓰는 핸들에서 현재 값을 다시 읽어 서비스가 설정한 값일 때만 원래 값을 씁니다 (RestorePart). 남길 쪽만 kept 에 담아 (성공하거나 버릴 쪽은 NotLowered 로 지움) 다음에 다시 시도하게 합니다. ioOnly 면 I/O 만, cpuOnly 면 CPU 등급만 되돌립니다.
    // 되돌린 수와 그 가운데 물려받은 항목의 수 (메모리 기준), I/O·CPU 를 되돌린 수를 돌려주고, 쓰기 실패 사유·남긴 수·건드리지 않은 수는 tally 에 더합니다.
    private (int Restored, int Inherited, int IoRestored, int CpuRestored) Restore(IEnumerable<LoweredProcess> entries, IReadOnlyList<(int Pid, string Exe)> processes, List<LoweredProcess> kept, YieldTally tally, bool ioOnly = false, bool cpuOnly = false, bool complete = true)
    {
        Dictionary<int, string> names = NamesOf(processes);
        HashSet<string> gameExes = BackgroundProcessRules.GameExes(settings().Games);
        int restored = 0;
        int inherited = 0;
        int ioRestored = 0;
        int cpuRestored = 0;
        foreach (LoweredProcess p in entries)
        {
            bool memory = !ioOnly && !cpuOnly && p.Priority != NotLowered;
            bool io = !cpuOnly && p.Io != NotLowered;
            bool cpu = !ioOnly && p.Cpu != NotLowered;
            LoweredProcess held = p with { Priority = memory ? p.Priority : NotLowered, Io = io ? p.Io : NotLowered, Cpu = cpu ? p.Cpu : NotLowered };
            if (!names.TryGetValue(p.Pid, out string? current))
            {
                if (!complete)
                {
                    kept.Add(held); // 목록이 끝까지 가지 못함: 없다고 끝난 것이 아님
                    tally.Pending++;
                }

                continue;
            }

            if (p.Exe is null ? BackgroundProcessRules.ExcludedByName(current, p.Pid, env.SelfPid, gameExes) : !string.Equals(current, p.Exe, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            uint? session = env.SessionId(p.Pid);
            if (session is 0)
            {
                continue;
            }

            if (session is null || env.Describe(p.Pid) is not { } info)
            {
                kept.Add(held);
                tally.Pending++;
                continue;
            }

            if (info.Created != p.Created)
            {
                continue;
            }

            bool memoryKeep = false;
            bool ioKeep = false;
            bool cpuKeep = false;
            bool memoryDone = memory && RestorePart(RestoreMemory(p.Pid, p.Created, p.Priority), tally, out memoryKeep);
            bool ioDone = io && RestorePart(RestoreIo(p.Pid, p.Created, p.Io), tally, out ioKeep);
            bool cpuDone = cpu && RestorePart(RestoreCpu(p.Pid, p.Created, p.Cpu), tally, out cpuKeep);
            restored += memoryDone ? 1 : 0;
            inherited += memoryDone && p.Inherited ? 1 : 0;
            ioRestored += ioDone ? 1 : 0;
            cpuRestored += cpuDone ? 1 : 0;
            if (memoryKeep || ioKeep || cpuKeep)
            {
                kept.Add(p with { Priority = memoryKeep ? p.Priority : NotLowered, Io = ioKeep ? p.Io : NotLowered, Cpu = cpuKeep ? p.Cpu : NotLowered });
                tally.Pending++;
            }
        }

        return (restored, inherited, ioRestored, cpuRestored);
    }

    // 한 쪽 (메모리·I/O·CPU) 의 되돌리기 결과를 셉니다. 값 확인과 쓰기는 같은 핸들에서 한 번에 이뤄집니다 (env.RestoreXxx): 현재 값이 서비스가 설정한 값이 아니면 그 사이 프로그램이나 사용자가 바꾼 것이라 덮지 않고 기록만 지웁니다 (Changed).
    // 그 사이 끝났거나 번호를 이어받았으면 (Ended) 기록을 지우고, 현재 값을 읽지 못했거나 접근 거부·그 밖의 실패면 남겨 다시 시도합니다. 되돌렸으면 true, keep 이 참이면 기록에 남깁니다.
    private static bool RestorePart(ProcessWriteOutcome outcome, YieldTally tally, out bool keep)
    {
        WriteResult result = outcome.Result;
        tally.Count(outcome);
        keep = result is WriteResult.Denied or WriteResult.Failed or WriteResult.Unreadable;
        return result == WriteResult.Done;
    }

    // 점검 한 번 안에서 되돌리기·정리가 함께 쓰는 프로세스 목록: 처음 부를 때 한 번만 열거를 확인하고 (치울 항목이 있을 때만 부름), 열거가 예외를 던지면 받은 목록을 끝까지 읽지 못한 것으로 둡니다 (빠진 번호는 끝난 것이 아니라 모름: 기록을 지키고 그 회차의 나머지 유지는 계속).
    private (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) CheckedList(IReadOnlyList<(int Pid, string Exe)> fallback)
    {
        if (_tickList is { } cached)
        {
            return cached;
        }

        try
        {
            _tickList = ListProcesses();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Warn("background yield: the process list could not be read, records are kept (" + e.GetType().Name + ")");
            _tickList = (fallback, false);
        }

        return _tickList.Value;
    }

    // 프로세스 목록과 열거가 끝까지 갔는지 (되돌리기 경로가 목록에 없는 프로세스를 끝난 것으로 볼 수 있는지).
    private (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) ListProcesses() =>
        env.ProcessesChecked is { } checkedList ? checkedList() : (env.Processes(), true);

    // 세션이 끝난 뒤 (또는 서비스 시작 때) 되돌리지 못하고 남은 항목을 상한 안에서 30초 틱마다 다시 시도합니다: 횟수 RestoreRetryTries·기간 RestoreRetryMax 중 먼저 닿는 쪽에서 멈추고, 그 뒤 남은 항목은 상태 파일에 두어 다음 시작의 복구가 다시 시도합니다.
    // 기한은 조회·쓰기를 시작하기 전에 단조 시계로 확인합니다. 종료 때 가리지 못한 자식 후보가 있으면 되돌리기 전에 자식을 다시 찾습니다. 상태 파일은 항목이 바뀐 때만 씁니다.
    private void RetryRestore()
    {
        bool searching = _childRetry.Count > 0;
        if ((_lowered.Count == 0 && !searching) || _restoreTries >= RestoreRetryTries)
        {
            return;
        }

        TimeSpan now = env.Monotonic();
        if (now < _restoreNext)
        {
            return;
        }

        if (now - _restoreFirst >= RestoreRetryMax)
        {
            GiveUpRestore();
            return;
        }

        _restoreTries++;
        _restoreNext = now + RestoreRetryEvery;
        (IReadOnlyList<(int Pid, string Exe)> processes, bool complete) = ListProcesses();
        if (searching)
        {
            SearchChildren(processes);
        }

        List<LoweredProcess> before = [.. _lowered.Values];
        var kept = new List<LoweredProcess>();
        var tally = new YieldTally();
        (int restored, _, int ioRestored, int cpuRestored) = Restore(before, processes, kept, tally, complete: complete);
        _lowered.Clear();
        foreach (LoweredProcess k in kept)
        {
            _lowered[k.Pid] = k;
        }

        if (!kept.ToHashSet().SetEquals(before))
        {
            _ = SaveState();
        }

        bool left = kept.Count > 0 || _childRetry.Count > 0;
        if (restored + ioRestored + cpuRestored > 0 || tally.RestoreText.Length > 0 || !left)
        {
            log.Info($"background yield: retried restoring after the session ended ({_restoreTries}/{RestoreRetryTries}): memory priority restored for {restored} processes, I/O priority for {ioRestored}, CPU priority for {cpuRestored}{tally.RestoreText}");
        }

        if (!left)
        {
            _pendingParents.Clear();
            _releasedParents.Clear();
        }
        else if (_restoreTries >= RestoreRetryTries)
        {
            GiveUpRestore();
        }
    }

    // 재시도를 멈춥니다: 남은 항목은 상태 파일에 그대로 두어 다음 시작의 복구가 다시 시도합니다.
    private void GiveUpRestore()
    {
        _restoreTries = RestoreRetryTries;
        log.Info($"background yield: giving up restoring after the session ended, {_lowered.Count} left in the state file for the next start" + (_childRetry.Count > 0 ? $", {_childRetry.Count} processes could not be checked for inheriting a lowered value" : string.Empty));
        _childRetry = [];
        _pendingParents.Clear();
        _releasedParents.Clear();
    }

    // 되돌리고 남은 항목이 있으면 세션이 끝난 뒤 재시도를 처음부터 셉니다 (EndLocked·Recover 가 부름).
    private void ScheduleRestoreRetry()
    {
        TimeSpan now = env.Monotonic();
        (_restoreTries, _restoreFirst, _restoreNext) = (0, now, now + RestoreRetryEvery);
    }

    // 마지막 점검 뒤에 생긴 자식도 되돌리도록, 되돌리기 전에 물려받은 것만 한 번 더 찾습니다 (새로 낮추지는 않음). 세션이나 설명을 읽지 못해 가리지 못한 후보의 번호는 unreadable 에 담습니다.
    private void CatchInherited(IReadOnlyList<(int Pid, string Exe)> processes, HashSet<int>? unreadable = null)
    {
        List<YieldTarget> fresh = Select(processes, pid => _targets.ContainsKey(pid) || _skipped.Contains(pid), unreadable);
        foreach (YieldTarget t in fresh)
        {
            _targets[t.Pid] = t;
        }

        List<YieldTarget> judge = [.. fresh, .. _undecided.Values.Where(u => !fresh.Any(f => f.Pid == u.Pid))]; // 앞서 부모를 확인하지 못해 미룬 대상도 함께
        _ = Lower(judge, processes, inheritOnly: true);
        foreach (int pid in _undecided.Keys)
        {
            _ = unreadable?.Add(pid); // 이번에도 확인하지 못했으면 세션 끝의 재시도가 이어서 다시 판정
        }
    }

    // 세션 끝·시작 복구에서: 자식을 찾고, 가리지 못한 후보가 있으면 그 부모의 되돌리기 전 기록을 메모리에 두어 재시도가 자식을 다시 찾게 합니다.
    private void CatchInheritedKeepingParents(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        var unreadable = new HashSet<int>();
        List<LoweredProcess> parents = [.. _lowered.Values.Where(l => l.LoweredAt != long.MaxValue)];
        CatchInherited(processes, unreadable);
        _childRetry = unreadable;
        _pendingParents.Clear();
        if (unreadable.Count == 0)
        {
            _releasedParents.Clear(); // 못 가린 자식이 없으면 되돌린 부모의 기록도 더는 필요 없음 (있으면 재시도가 끝날 때까지 남김)
        }

        if (unreadable.Count > 0)
        {
            foreach (LoweredProcess p in parents)
            {
                _pendingParents[p.Pid] = p;
            }
        }
    }

    // 재시도에서: 모든 프로세스를 다시 훑어 (세션이 없으므로 대상 기억은 끝나고 지움) 아직 읽지 못한 후보만 다음 재시도로 넘깁니다.
    private void SearchChildren(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        var unreadable = new HashSet<int>();
        CatchInherited(processes, unreadable);
        _childRetry = unreadable;
        if (unreadable.Count == 0)
        {
            _pendingParents.Clear();
            _releasedParents.Clear();
        }

        _targets.Clear();
        _skipped.Clear();
    }

    public const int UnconfirmedReadMax = 200; // 되돌리지 않은 프로세스의 현재 값을 읽는 수의 상한 (읽기만 하고, 이미 기억한 대상만)
    public const int UnconfirmedNamesShown = 5;

    // 세션이 끝나 되돌린 뒤: 세션 중에 생겼고 (기존 제외 규칙을 통과해 대상으로 기억한 프로세스 가운데) 낮춘 기록에 없어 되돌리지 않았는데 현재 메모리 또는 I/O 우선순위가 서비스가 쓰는 낮은 값인 것의 수와 이름을 한 줄로 만듭니다 (없으면 null).
    // 부모 관계를 확인하지 못해 물려받은 값을 되돌리지 못한 프로세스가 얼마나 남는지 재려는 것이며, 스스로 낮은 값으로 시작한 프로그램도 함께 셉니다 (구별할 수 없음). 값은 읽기만 합니다.
    private string? UnconfirmedLowSummary(HashSet<(int Pid, long Created)> handled)
    {
        long opened = _sessionOpenedAt.ToFileTime();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        int reads = 0;
        foreach (YieldTarget t in _targets.Values)
        {
            if (t.Created <= opened || handled.Contains((t.Pid, t.Created)))
            {
                continue;
            }

            if (reads++ >= UnconfirmedReadMax)
            {
                break;
            }

            if (env.MemoryPriority(t.Pid) is ProcessMemory.PriorityVeryLow || env.IoPriority(t.Pid) is ProcessMemory.IoPriorityLow)
            {
                count++;
                byName[t.Exe] = byName.GetValueOrDefault(t.Exe) + 1;
            }
        }

        if (count == 0)
        {
            return null;
        }

        var shown = byName.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Take(UnconfirmedNamesShown).ToList();
        int others = byName.Count - shown.Count;
        return $"background yield: {count} processes started during this session still have a low memory or I/O priority and were not restored (no confirmed parent): {string.Join(", ", shown.Select(p => $"{p.Key} x{p.Value}"))}" + (others > 0 ? $", {others} other names" : string.Empty);
    }

    // 세션 중 I/O 설정만 꺼졌으면 (배경 양보는 켜져 있음) I/O 우선순위만 되돌리고 메모리 쪽 기록은 그대로 둡니다. 되돌리기에 실패한 것은 기록에 남겨 다음에 다시 시도합니다.
    private void ReleaseIo(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        if (IoEnabled)
        {
            _ioReleaseDone = false;
            return;
        }

        if (_ioReleaseDone || !_lowered.Values.Any(l => l.Io != NotLowered))
        {
            return;
        }

        _ioReleaseDone = true; // 한 번만: 못 되돌린 것은 세션 끝의 되돌리기가 다시 시도

        CatchInherited(processes);
        List<LoweredProcess> held = [.. _lowered.Values.Where(l => l.Io != NotLowered)];
        var kept = new List<LoweredProcess>();
        (IReadOnlyList<(int Pid, string Exe)> listed, bool complete) = CheckedList(processes);
        (_, _, int ioRestored, _) = Restore(held, listed, kept, _fastTally, ioOnly: true, complete: complete);
        foreach (LoweredProcess h in held)
        {
            LoweredProcess left = h with { Io = kept.Any(k => k.Pid == h.Pid) ? h.Io : NotLowered };
            if (left.Priority == NotLowered && left.Io == NotLowered && left.Cpu == NotLowered)
            {
                _ = _lowered.Remove(h.Pid);
            }
            else
            {
                _lowered[h.Pid] = left;
            }
        }

        _ = SaveState();
        log.Info($"background yield: I/O priority restored for {ioRestored} processes (setting turned off)");
    }

    // 세션 중 CPU 설정만 꺼졌으면 CPU 등급만 되돌리고 메모리·I/O 쪽 기록은 그대로 둡니다 (ReleaseIo 와 같은 방식). 다시 켜지면 다음 틱에 낮춥니다.
    private void ReleaseCpu(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        if (CpuEnabled)
        {
            _cpuReleaseDone = false;
            return;
        }

        if (_cpuReleaseDone || !_lowered.Values.Any(l => l.Cpu != NotLowered))
        {
            return;
        }

        (_cpuReleaseDone, _cpuApplied) = (true, false); // 한 번만: 못 되돌린 것은 세션 끝의 되돌리기가 다시 시도

        int cpuRestored = RestoreCpuOnly(processes, _ => true);
        log.Info($"background yield: CPU priority restored for {cpuRestored} processes (setting turned off)");
    }

    // 낮춘 프로세스 가운데 pick 에 맞는 것의 CPU 등급만 되돌리고 메모리·I/O 쪽 기록은 그대로 둡니다 (되돌리기에 실패한 것은 기록에 남겨 다음에 다시 시도). 되돌린 수를 돌려줍니다.
    private int RestoreCpuOnly(IReadOnlyList<(int Pid, string Exe)> processes, Func<LoweredProcess, bool> pick, List<LoweredProcess>? released = null)
    {
        CatchInherited(processes);
        List<LoweredProcess> held = [.. _lowered.Values.Where(l => l.Cpu != NotLowered && pick(l))];
        var kept = new List<LoweredProcess>();
        (IReadOnlyList<(int Pid, string Exe)> listed, bool complete) = CheckedList(processes);
        (_, _, _, int cpuRestored) = Restore(held, listed, kept, _fastTally, cpuOnly: true, complete: complete);
        foreach (LoweredProcess h in held)
        {
            bool stays = kept.Any(k => k.Pid == h.Pid);
            LoweredProcess left = h with { Cpu = stays ? h.Cpu : NotLowered };
            if (!stays)
            {
                released?.Add(h); // 되돌렸거나 버린 항목: 호출한 쪽이 부모 기록으로 남길 수 있게 알림
            }

            if (left.Priority == NotLowered && left.Io == NotLowered && left.Cpu == NotLowered)
            {
                _ = _lowered.Remove(h.Pid);
            }
            else
            {
                _lowered[h.Pid] = left;
            }
        }

        _ = SaveState();
        return cpuRestored;
    }

    // 트리거로 시작한 세션에서 게임이 뜬 뒤 한 번: 이미 고른 대상 가운데 CPU 등급이 보통인 것을 낮춥니다 (메모리·I/O 기록이 이미 있으면 거기에 CPU 값만 더함). 기록을 먼저 쓰고, 쓰지 못하면 낮추지 않습니다 (ApplyPlan: 처음 적용과 같은 경로).
    private void LowerCpuLate()
    {
        _cpuApplied = true;
        long at = env.Now().ToFileTime();
        var plan = new List<LoweredProcess>();
        int kept = 0;
        foreach (YieldTarget t in _targets.Values.Where(t => !t.InheritOnly))
        {
            if (_lowered.TryGetValue(t.Pid, out LoweredProcess carried) && carried.Created == t.Created && IsCarried(carried))
            {
                continue; // 이전 세션에서 넘어온 되돌리기 대기 항목에는 새로 낮추지 않음
            }

            if (env.CpuClass(t.Pid) is not ProcessMemory.CpuClassNormal)
            {
                continue;
            }

            if (IsRealtime(t.Pid, t.Created))
            {
                kept++; // 실시간 스레드가 보인 프로세스는 CPU 등급을 낮추지 않음
                continue;
            }

            if (!_lowered.TryGetValue(t.Pid, out LoweredProcess known) || known.Created != t.Created)
            {
                LoweredProcess fresh = new(t.Pid, t.Exe, t.Path, t.Created, NotLowered, at, Cpu: ProcessMemory.CpuClassNormal);
                _lowered[t.Pid] = fresh;
                plan.Add(fresh);
            }
            else if (known.Cpu == NotLowered)
            {
                _lowered[t.Pid] = known with { Cpu = ProcessMemory.CpuClassNormal };
                plan.Add(known with { Priority = NotLowered, Io = NotLowered, Cpu = ProcessMemory.CpuClassNormal }); // 계획에는 CPU 쪽만 담음 (이미 낮춘 메모리·I/O 는 다시 쓰지 않음)
            }
        }

        if (plan.Count == 0 && kept == 0)
        {
            return;
        }

        var late = new YieldTally { CpuKept = kept };
        if (plan.Count > 0)
        {
            _ = ApplyPlan(plan, late, durable: true);
        }

        log.Info($"background yield: CPU priority lowered for {late.Cpu} processes (game started)" + KeptText(late.CpuKept) + (late.Failed > 0 ? $", {late.FailureText}" : string.Empty));
    }

    private static Dictionary<int, string> NamesOf(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        var names = new Dictionary<int, string>(processes.Count);
        foreach ((int pid, string exe) in processes)
        {
            names[pid] = exe;
        }

        return names;
    }

    // 이미 기억한 대상과 낮춘 프로세스를 현재 설정으로 다시 거릅니다 (세션 중 게임이 등록되거나 설정이 바뀔 수 있음).
    // 걸리는 것은 대상에서 빼고, 낮춘 상태면 그 자리에서 원래 값으로 되돌린 뒤 기억에서 지웁니다 (되돌리기에 실패한 것만 남김).
    private void Revalidate(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        IReadOnlyList<GameSettings> games = settings().Games;
        HashSet<string> gameExes = BackgroundProcessRules.GameExes(games);
        IReadOnlyList<string> knownFolders = env.KnownGameFolders(); // 항목마다 만들지 않고 한 번만
        foreach (YieldTarget t in _targets.Values.Where(t => ExcludedNow(t.Pid, t.Exe, t.Path, games, gameExes, knownFolders, t.InheritOnly)).ToList())
        {
            _ = _targets.Remove(t.Pid);
        }

        List<LoweredProcess> released = [.. _lowered.Values.Where(l => l.Exe is not null && ExcludedNow(l.Pid, l.Exe, l.Path, games, gameExes, knownFolders, l.Inherited))];
        if (released.Count == 0)
        {
            return;
        }

        var kept = new List<LoweredProcess>();
        (IReadOnlyList<(int Pid, string Exe)> listed, bool complete) = CheckedList(processes);
        _ = Restore(released, listed, kept, _fastTally, complete: complete);
        foreach (LoweredProcess r in released)
        {
            _ = _lowered.Remove(r.Pid);
        }

        foreach (LoweredProcess k in kept)
        {
            _lowered[k.Pid] = k;
        }

        _ = SaveState();
    }

    // windowsAllowed: 물려받아 기록한 항목과 InheritOnly 대상은 Windows 폴더 규칙으로는 빼지 않습니다 (그래야 세션 끝까지 기록에 남아 그 아래 자손이 이어짐).
    private bool ExcludedNow(int pid, string exe, string? path, IReadOnlyList<GameSettings> games, IReadOnlySet<string> gameExes, IReadOnlyList<string> knownFolders, bool windowsAllowed) =>
        BackgroundProcessRules.ExcludedByName(exe, pid, env.SelfPid, gameExes)
        || (path is not null && BackgroundProcessRules.ExcludedByPath(path, windowsAllowed ? string.Empty : env.WindowsDir, games, knownFolders));

    // 대상들의 작업 집합을 다시 읽어 갱신합니다. 열기 전에 현재 목록의 이름·세션을 확인해, 끝났거나 이름이 다르거나 세션 0 인 pid 와 생성 시각이 달라진 것은 대상에서 뺍니다.
    // skip: 읽지도 대상에서 빼지도 않을 번호 (30초 점검이 새로 제외된 대상을 건너뛰는 데 씀, 정리는 2분 유지의 Revalidate 가 함).
    private List<YieldTarget> Measure(IReadOnlyList<(int Pid, string Exe)> processes, HashSet<int>? skip = null)
    {
        Dictionary<int, string> names = NamesOf(processes);
        var result = new List<YieldTarget>();
        foreach (YieldTarget t in _targets.Values.ToList())
        {
            if (skip?.Contains(t.Pid) == true)
            {
                continue;
            }

            if (MeasureOne(t, names) is { } updated)
            {
                result.Add(updated);
            }
            else
            {
                _ = _targets.Remove(t.Pid);
            }
        }

        return result;
    }

    // 대상 하나를 다시 읽습니다 (Measure 와 비우기의 되참 판정이 같은 순서로 씀): 프로세스 목록의 이름·세션을 먼저 확인하고 통과한 것만 조회 권한으로 열어, 생성 시각이 같을 때만 새 작업 집합을 돌려줍니다 (아니면 null).
    private YieldTarget? MeasureOne(YieldTarget t, Dictionary<int, string> names)
    {
        if (t.InheritOnly && names.TryGetValue(t.Pid, out string? same) && string.Equals(same, t.Exe, StringComparison.OrdinalIgnoreCase))
        {
            return t; // 비우지 않는 대상이라 다시 열지 않음
        }

        if (names.TryGetValue(t.Pid, out string? current) && string.Equals(current, t.Exe, StringComparison.OrdinalIgnoreCase) && env.SessionId(t.Pid) is not (null or 0)
            && env.Describe(t.Pid) is { } info && info.Created == t.Created)
        {
            YieldTarget updated = t with { WorkingSetBytes = info.WorkingSetBytes };
            _targets[t.Pid] = updated;
            return updated;
        }

        return null;
    }
}
