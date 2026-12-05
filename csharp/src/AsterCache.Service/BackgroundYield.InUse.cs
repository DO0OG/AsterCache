using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 쓰고 있는 프로세스의 메모리 우선순위 (설정 memory.background_in_use_memory_priority).
/// 쓰고 있는 프로세스는 작업 집합을 비우지도 매우 낮음 (1) 으로 낮추지도 않고, 보통보다 낮음 (4) 으로만 낮춥니다. 서비스는 그 프로세스의 작업 집합을 비우지 않습니다.
/// 다만 메모리가 모자랄 때 Windows 는 우선순위가 낮은 페이지를 작업 집합에서 먼저 잘라내므로 (MEMORY_PRIORITY_INFORMATION 문서), 그 프로세스의 페이지가 예열한 게임 캐시 (서비스가 만진 페이지, 우선순위 5) 보다 먼저 잘려 재사용될 수 있고,
/// 그 프로세스가 그 페이지를 다시 쓰면 디스크에서 다시 읽느라 느려질 수 있습니다. 메모리가 넉넉하면 달라지는 것이 없습니다.
/// 원래 값이 4 이하인 프로세스는 건드리지 않고, 되돌릴 값은 기존 상태 파일의 원래 값 그대로입니다.
public sealed partial class BackgroundYield
{
    private bool InUseMemoryEnabled => Enabled && settings().Memory.BackgroundInUseMemoryPriority;

    // 메모리 우선순위로 낮출 값: 쉬는 프로세스는 매우 낮음 (1), 쓰고 있는 프로세스는 설정이 켜져 있을 때만 보통보다 낮음 (4), 아니면 낮추지 않음.
    private int MemoryGoal(int pid, long created) =>
        !_usage.IsInUse(pid, created) ? ProcessMemory.PriorityVeryLow : InUseMemoryEnabled ? ProcessMemory.PriorityBelowNormal : NotLowered;

    // 쓰기 직전에 지금 그 번호를 쓰는 프로세스가 고른 때와 같은 프로세스인지 확인합니다 (Measure·Restore 와 같은 확인): 지금 목록의 이름, 세션 0 이 아님, 조회로 지금 읽은 생성 시각.
    // 번호를 같은 이름의 다른 프로세스가 이어받았으면 거짓이라, 고른 적 없는 프로세스 (경로로만 걸러지는 보호 대상일 수 있음) 에 쓰지 않습니다.
    // 세션이나 조회를 일시적으로 읽지 못하면 모름 (null): 쓰지 않고 기록은 지우지 않아 다음 회차에 다시 봅니다 (지우면 세션 끝의 되돌리기에서 빠져 원래 값을 잃음). 끝났거나 이름·세션·생성 시각이 다를 때만 거짓입니다.
    private bool? IsSameProcess(int pid, string exe, long created, Dictionary<int, string> names)
    {
        if (!names.TryGetValue(pid, out string? current) || !string.Equals(current, exe, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return env.SessionId(pid) switch
        {
            null => null,
            0 => false,
            _ => env.Describe(pid) is { } info ? info.Created == created : null,
        };
    }

    // 유지 회차에서: 이미 낮춘 프로세스가 쓰고 있다가 쉬게 됐거나 그 반대면 설정해 둔 값을 바꿉니다. 쓰기 전에 같은 프로세스인지 확인하고, 아니면 대상과 기록에서 뺍니다 (되돌릴 프로세스가 아님).
    // 쓰고 있는데 원래 값이 4 이하였던 프로세스는 원래 값으로 둡니다 (원래보다 높이지 않음). 설정이 세션 중 꺼졌으면 쓰고 있는 프로세스의 값은 그대로 두고 세션 끝에 되돌림.
    private void ReclassifyInUse(IReadOnlyList<(int Pid, string Exe)> processes, YieldTally tally)
    {
        Dictionary<int, string>? names = null;
        bool changed = false; // 값을 바꿨거나 기록을 버림: 상태 파일을 다시 써야 함
        foreach (LoweredProcess p in _lowered.Values.Where(p => p.Priority != NotLowered && !p.Inherited && !IsCarried(p)).ToList())
        {
            if (!_targets.TryGetValue(p.Pid, out YieldTarget t) || t.Created != p.Created)
            {
                continue;
            }

            int goal = !_usage.IsInUse(p.Pid, p.Created) ? ProcessMemory.PriorityVeryLow : InUseMemoryEnabled ? Math.Min(ProcessMemory.PriorityBelowNormal, p.Priority) : p.Applied;
            if (goal == p.Applied)
            {
                continue;
            }

            names ??= NamesOf(processes);
            bool? same = IsSameProcess(p.Pid, t.Exe, p.Created, names);
            if (same is null)
            {
                continue; // 일시적으로 읽지 못함: 기록을 남기고 다음 회차에 다시 봄
            }

            if (same is false)
            {
                _ = _targets.Remove(p.Pid);
                _ = _lowered.Remove(p.Pid);
                changed = true;
                continue;
            }

            ProcessWriteOutcome outcome = SetMemory(p.Pid, p.Created, goal);
            WriteResult result = outcome.Result;
            tally.Count(outcome);
            if (result == WriteResult.Done)
            {
                _lowered[p.Pid] = p with { Applied = goal };
                tally.Switched++;
                changed = true;
            }
            else if (result == WriteResult.Ended)
            {
                _ = _targets.Remove(p.Pid); // 쓰려는 사이 끝났거나 번호를 다른 프로세스가 이어받음: 되돌릴 프로세스가 아님
                _ = _lowered.Remove(p.Pid);
                changed = true;
            }
        }

        if (changed)
        {
            _ = SaveState(); // 설정해 둔 값 (applied) 도 파일에 맞춰 둠: 비정상 종료 뒤 복구가 바뀐 값을 물려받은 자식을 찾게
        }
    }

    // 빠른 경로가 고른 프로세스 가운데 그때 쓰고 있는 것으로 보여 (사용 기록에 없는 새 프로세스) 메모리 쪽을 건너뛴 것은, 2분 유지에서 쉬는 것으로 판정되면 그때 낮춥니다 (유지가 처음 고르는 프로세스와 같은 결과).
    // Lower 와 같은 경로 (ApplyPlan: 원래 값을 상태 파일에 먼저 적고 낮춤) 이고, 쓰기 전에 같은 프로세스인지 확인합니다. 아직 쓰고 있으면 다음 유지로 넘깁니다.
    private void LowerDeferredMemory(IReadOnlyList<(int Pid, string Exe)> processes, YieldTally tally)
    {
        if (_deferred.Count == 0)
        {
            return;
        }

        Dictionary<int, string> names = NamesOf(processes);
        long at = env.Now().ToFileTime();
        var plan = new List<LoweredProcess>();
        foreach ((int pid, long created) in _deferred.ToList())
        {
            if (!_targets.TryGetValue(pid, out YieldTarget t) || t.Created != created || t.InheritOnly || (_lowered.TryGetValue(pid, out LoweredProcess carried) && carried.Created == created && IsCarried(carried)))
            {
                _ = _deferred.Remove(pid); // 이전 세션에서 넘어온 되돌리기 대기 항목에는 새로 낮추지 않음
                continue;
            }

            int goal = MemoryGoal(pid, created);
            if (goal == NotLowered)
            {
                continue; // 아직 쓰고 있음: 다음 유지에서 다시 판정
            }

            bool? same = IsSameProcess(pid, t.Exe, created, names);
            if (same is null)
            {
                continue; // 일시적으로 읽지 못함: 다음 유지에서 다시 봄
            }

            _ = _deferred.Remove(pid);
            if (same is false)
            {
                _ = _targets.Remove(pid);
                continue;
            }

            bool known = _lowered.TryGetValue(pid, out LoweredProcess entry) && entry.Created == created;
            if ((known && entry.Priority != NotLowered) || env.MemoryPriority(pid) is not { } m || m <= goal)
            {
                continue;
            }

            LoweredProcess delta = known ? entry with { Priority = m, Applied = goal, Io = NotLowered, Cpu = NotLowered } : new LoweredProcess(pid, t.Exe, t.Path, created, m, at, Applied: goal);
            _lowered[pid] = known ? entry with { Priority = m, Applied = goal } : delta;
            plan.Add(delta); // 계획에는 이번에 낮출 메모리 쪽만 담음 (이미 낮춘 I/O·CPU 는 다시 쓰지 않음)
        }

        if (plan.Count > 0)
        {
            _ = ApplyPlan(plan, tally, durable: true);
        }
    }

    // 부모를 확인하지 못해 미룬 자식을 다시 판정합니다 (유지마다): 끝난 것은 잊고, 나머지는 물려받은 자식 판정만 다시 돌립니다 (새로 낮추지는 않음).
    private void RejudgeUndecided(IReadOnlyList<(int Pid, string Exe)> processes, Dictionary<int, string> names)
    {
        foreach (int pid in _undecided.Keys.Where(pid => !names.ContainsKey(pid)).ToList())
        {
            _ = _undecided.Remove(pid);
        }

        if (_undecided.Count > 0)
        {
            _ = Lower([.. _undecided.Values], processes, inheritOnly: true);
        }
    }

    // 끝났거나 다른 이름의 프로세스가 이어받은 번호의 기록을 치웁니다 (이름만 보고 프로세스는 열지 않음): 되돌릴 수 없는 항목이라 상태 파일이 세션 내내 커지지 않게.
    // 같은 이름으로 이어받은 번호는 쓰기 전의 확인이 거릅니다. 파일은 다음에 쓸 때 (새 항목이 있을 때) 함께 줄어들고, 치우기만으로는 쓰지 않습니다.
    // 이번 세션이 직접 기록한 항목만, 목록이 끝까지 읽혔다고 확인될 때만 치웁니다: 이전 세션에서 넘어온 되돌리기 대기 항목 (IsCarried) 은 되돌리기 경로만 다루고, 끝까지 읽지 못한 목록에 이름이 없다고 끝난 것이 아닙니다.
    private void PruneEnded(Dictionary<int, string> names)
    {
        bool Present(LoweredProcess e, Dictionary<int, string> list) => list.TryGetValue(e.Pid, out string? current) && string.Equals(current, e.Exe, StringComparison.OrdinalIgnoreCase);
        List<LoweredProcess> ended = [.. _lowered.Values.Where(e => e.Exe is not null && !Present(e, names))];
        List<LoweredProcess> carriedHere = [.. _lowered.Values.Where(e => e.Exe is not null && IsCarried(e) && Present(e, names))];
        if (ended.Count == 0 && carriedHere.Count == 0)
        {
            return;
        }

        (IReadOnlyList<(int Pid, string Exe)> checkedList, bool complete) = CheckedList([.. names.Select(n => (n.Key, n.Value))]);
        if (!complete)
        {
            return; // 다음 유지에서 다시 봄
        }

        Dictionary<int, string> confirmed = NamesOf(checkedList);
        foreach (LoweredProcess e in ended.Where(e => !Present(e, confirmed)))
        {
            _ = _lowered.Remove(e.Pid);
        }

        // 넘어온 항목은 이름이 같아도 번호를 같은 이름의 다른 프로세스가 이어받았을 수 있어 생성 시각까지 확인합니다 (읽지 못하면 남김).
        Dictionary<int, ProcessUsage>? scan = carriedHere.Count > 0 ? ScanByPid() : null; // 프로세스를 열지 않는 조회 (읽지 못하면 남김)
        foreach (LoweredProcess e in carriedHere.Where(e => scan is not null && scan.TryGetValue(e.Pid, out ProcessUsage u) && u.CreateTime != 0 && e.Created != 0 && u.CreateTime != e.Created))
        {
            _ = _lowered.Remove(e.Pid);
        }
    }

    private bool IsCarried(LoweredProcess e) => _carried.Contains((e.Pid, e.Created));
}
