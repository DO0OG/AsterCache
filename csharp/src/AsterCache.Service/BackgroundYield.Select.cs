using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 대상 선택과 우선순위 낮추기.
public sealed partial class BackgroundYield
{
    // 순서가 중요: 이름·세션 단계는 프로세스를 열지 않고, 조회 권한 (0x1000) 으로 경로까지 확인한 것만 대상입니다. 제외 대상은 쓰기 권한으로 열지 않음.
    // 목록의 이름은 번호를 이어받은 다른 프로세스의 것일 수 있으므로, 연 핸들에서 읽은 경로의 파일 이름이 목록의 이름과 같을 때만 대상입니다 (이름 제외 규칙은 목록의 이름으로 먼저 걸렀으므로, 같아야 같은 규칙을 통과한 프로세스). 세션은 번호로만 물을 수 있어 열기 전에 확인하는 틈이 남습니다.
    // 세션이나 설명을 읽지 못해 가리지 못한 번호는 unreadable 에 담습니다 (되돌리기 재시도가 자식을 다시 찾는 데 씀).
    private List<YieldTarget> Select(IReadOnlyList<(int Pid, string Exe)> processes, Func<int, bool> skip, HashSet<int>? unreadable = null)
    {
        IReadOnlyList<GameSettings> games = settings().Games;
        HashSet<string> gameExes = BackgroundProcessRules.GameExes(games);
        IReadOnlyList<string> knownFolders = env.KnownGameFolders();
        var found = new List<YieldTarget>();
        foreach ((int pid, string exe) in processes)
        {
            if (BackgroundProcessRules.ExcludedByName(exe, pid, env.SelfPid, gameExes) || skip(pid))
            {
                continue;
            }

            uint? session = env.SessionId(pid);
            if (session is null or 0)
            {
                if (session is null)
                {
                    _ = unreadable?.Add(pid);
                }

                continue;
            }

            if (env.Describe(pid) is not { } info)
            {
                _ = _skipped.Add(pid);
                _ = unreadable?.Add(pid);
                continue;
            }

            if (!string.Equals(Path.GetFileName(info.Path), exe, StringComparison.OrdinalIgnoreCase))
            {
                continue; // 목록을 뜬 뒤 번호를 다른 프로세스가 이어받음: 낡은 이름으로 통과한 규칙을 이 프로세스에는 쓸 수 없음
            }

            // Windows 폴더 규칙에만 걸리는 프로세스 (다른 제외 사유를 가를 수 없으면 아래 else 로 열지 않음) 는 낮춘 부모의 자식일 때 물려받은 값을 되돌리려고만 후보로 둡니다.
            bool windowsOnly = false;
            if (BackgroundProcessRules.ExcludedByPath(info.Path, env.WindowsDir, games, knownFolders))
            {
                if (BackgroundProcessRules.ExcludedByPath(info.Path, string.Empty, games, knownFolders))
                {
                    _ = _skipped.Add(pid);
                    continue;
                }

                windowsOnly = true;
            }

            found.Add(new YieldTarget(pid, exe, info.Path, info.Created, info.WorkingSetBytes, info.Parent, windowsOnly));
        }

        return found;
    }

    // 원래 값이 보통인 대상만 낮춥니다: 메모리 우선순위는 쉬는 프로세스는 1 보다 크면 매우 낮음 (1) 으로, 쓰고 있는 프로세스는 4 보다 크면 보통보다 낮음 (4) 으로 (아래 MemoryGoal), I/O 우선순위는 보통 (2) 이면 낮음 (1) 으로, CPU 등급은 보통이면 보통보다 낮음으로 (I/O·CPU 설정이 꺼져 있으면 읽지도 않음). 매우 낮음·낮음이던 것과 높은 값은 건드리지 않습니다 (CPU 는 보통보다 높음·높음·실시간·보통보다 낮음·유휴를 모두 그대로 둠).
    // 비정상 종료에도 되돌릴 수 있게 값을 바꾸기 전에 원래 값을 상태 파일에 먼저 적고, 적지 못하면 이번에는 낮추지 않습니다. 새로 낮춘 수를 (메모리, I/O, CPU) 로 돌려줍니다. 어느 쪽을 못 낮췄으면 그쪽 기록만 지웁니다.
    // 이미 낮은 대상은 낮춘 조상에게 물려받은 것이면 (Inherit) 조상의 원래 값으로 함께 기록합니다 (낮춘 수에는 세지 않음). inheritOnly 는 세션 끝에서 물려받은 것만 찾을 때입니다 (새로 낮추지 않음).
    // 쓰고 있는 프로세스의 메모리 우선순위는 설정이 켜져 있으면 보통보다 낮음 (4) 으로만 낮춥니다 (작업 집합은 비우지 않음, 반환값의 메모리 수에는 세지 않고 tally.InUse 로 셈). tally 를 주면 적용·실패 수를 거기에 더합니다. durable 이 거짓이면 상태 파일을 디스크 쓰기 캐시를 비우지 않고 씁니다 (빠른 경로).
    private (int Memory, int Io, int Cpu) Lower(IEnumerable<YieldTarget> targets, IReadOnlyList<(int Pid, string Exe)> processes, bool inheritOnly = false, YieldTally? tally = null, bool durable = true)
    {
        tally ??= new YieldTally();
        long at = env.Now().ToFileTime();
        bool ioOn = IoEnabled;
        bool cpuOn = CpuEnabled && GameRunning(processes);
        var plan = new List<LoweredProcess>();
        var candidates = new List<YieldTarget>();
        foreach (YieldTarget t in targets)
        {
            if (_lowered.TryGetValue(t.Pid, out LoweredProcess known) && known.Created == t.Created)
            {
                continue;
            }

            candidates.Add(t); // 값은 부모가 기록에 있는 것만 읽음
            if (inheritOnly || t.InheritOnly)
            {
                continue;
            }

            int goal = MemoryGoal(t.Pid, t.Created); // 쓰고 있는 프로세스는 매우 낮음 (1) 으로 낮추지 않음 (I/O 는 낮춤: 게임 디스크 경합에서 실측된 효과)
            int memory = goal != NotLowered && env.MemoryPriority(t.Pid) is { } m && m > goal ? m : NotLowered;
            int io = ioOn && env.IoPriority(t.Pid) is { } d && d == ProcessMemory.IoPriorityNormal ? d : NotLowered;
            bool cpuLowerable = cpuOn && env.CpuClass(t.Pid) is ProcessMemory.CpuClassNormal;
            bool realtime = cpuLowerable && IsRealtime(t.Pid, t.Created); // 실시간 스레드가 보인 프로세스는 CPU 등급을 낮추지 않음 (메모리·I/O 는 그대로)
            tally.CpuKept += realtime ? 1 : 0;
            int cpu = cpuLowerable && !realtime ? ProcessMemory.CpuClassNormal : NotLowered;
            if (memory != NotLowered || io != NotLowered || cpu != NotLowered)
            {
                plan.Add(new LoweredProcess(t.Pid, t.Exe, t.Path, t.Created, memory, at, Io: io, Cpu: cpu, Applied: memory == NotLowered ? ProcessMemory.PriorityVeryLow : goal));
            }
        }

        foreach (LoweredProcess p in plan)
        {
            _lowered[p.Pid] = p;
        }

        List<LoweredProcess> inherited = Inherit(candidates, NamesOf(processes));
        if (plan.Count == 0 && inherited.Count == 0)
        {
            return (0, 0, 0);
        }

        return ApplyPlan(plan, tally, durable);
    }

    // 원래 값을 기록한 계획 (plan 은 이미 _lowered 에 들어 있음) 을 적용합니다: 기록을 먼저 쓰고, 쓰지 못하면 이번에는 낮추지 않습니다 (복구 근거를 남기지 못함, 물려받은 항목은 이미 낮으므로 기록에 남겨 되돌림).
    // 처음 적용·늦은 CPU 적용·보류된 메모리 적용이 같이 쓰는 경로입니다. 쓰기는 같은 핸들에서 생성 시각을 대조해 그 사이 번호를 이어받은 다른 프로세스에는 쓰지 않고, 못 낮춘 쪽은 사유별로 tally 에 세고 기록에서 지웁니다 (되돌릴 것도 없음).
    private (int Memory, int Io, int Cpu) ApplyPlan(List<LoweredProcess> plan, YieldTally tally, bool durable)
    {
        if (!SaveState(durable))
        {
            foreach (LoweredProcess p in plan)
            {
                DropParts(p.Pid, p.Priority != NotLowered, p.Io != NotLowered, p.Cpu != NotLowered);
            }

            tally.Other += plan.Count;
            return (0, 0, 0);
        }

        int lowered = 0;
        int ioLowered = 0;
        int cpuLowered = 0;
        bool failed = false;
        foreach (LoweredProcess p in plan)
        {
            ProcessWriteOutcome memoryOutcome = p.Priority == NotLowered ? new ProcessWriteOutcome(WriteResult.Done) : SetMemory(p.Pid, p.Created, p.Applied);
            ProcessWriteOutcome ioOutcome = p.Io == NotLowered ? new ProcessWriteOutcome(WriteResult.Done) : SetIo(p.Pid, p.Created, ProcessMemory.IoPriorityLow);
            ProcessWriteOutcome cpuOutcome = p.Cpu == NotLowered ? new ProcessWriteOutcome(WriteResult.Done) : SetCpu(p.Pid, p.Created, ProcessMemory.CpuClassBelowNormal);
            WriteResult memory = memoryOutcome.Result;
            WriteResult io = ioOutcome.Result;
            WriteResult cpu = cpuOutcome.Result;
            bool memoryDone = p.Priority != NotLowered && memory == WriteResult.Done;
            lowered += memoryDone && p.Applied == ProcessMemory.PriorityVeryLow ? 1 : 0;
            tally.InUse += memoryDone && p.Applied != ProcessMemory.PriorityVeryLow ? 1 : 0;
            ioLowered += p.Io != NotLowered && io == WriteResult.Done ? 1 : 0;
            cpuLowered += p.Cpu != NotLowered && cpu == WriteResult.Done ? 1 : 0;
            tally.Count(memoryOutcome);
            tally.Count(ioOutcome);
            tally.Count(cpuOutcome);
            if (memoryDone || (p.Io != NotLowered && io == WriteResult.Done) || (p.Cpu != NotLowered && cpu == WriteResult.Done))
            {
                _ = Interlocked.Increment(ref _appliedTotal); // 초 단위 기록의 "그 초에 새로 적용한 수"
            }

            if (memory != WriteResult.Done || io != WriteResult.Done || cpu != WriteResult.Done)
            {
                failed = true;
                DropParts(p.Pid, memory != WriteResult.Done, io != WriteResult.Done, cpu != WriteResult.Done); // 못 낮췄으면 되돌릴 것도 없음
            }
        }

        tally.Memory += lowered;
        tally.Io += ioLowered;
        tally.Cpu += cpuLowered;
        if (failed)
        {
            _ = SaveState(durable);
        }

        return (lowered, ioLowered, cpuLowered);
    }

    // 부모는 낮춘 기록에서 찾고, 세션 끝 때 자식을 가리지 못해 되돌린 뒤에도 재시도가 찾을 수 있게 남겨 둔 기록에서도 찾습니다.
    private bool TryParent(int pid, out LoweredProcess parent) => _lowered.TryGetValue(pid, out parent) || _pendingParents.TryGetValue(pid, out parent) || _releasedParents.TryGetValue(pid, out parent);

    // 부모 기록 (낮춘 기록, 되돌린 뒤 재시도가 쓰려고 남긴 기록 모두) 을 근거로 쓰려면 그 번호의 프로세스가 같은 시스템 조회 결과에서 살아 있고 생성 시각이 기록과 같다고 확인돼야 합니다. 프로세스를 열지 않는 조회 (ScanByPid) 의 결과만 씁니다: 목록을 읽은 뒤 여는 사이에 그 번호를 게임·안티치트가 이어받을 수 있어서입니다.
    // 부모가 목록에 없다는 이유만으로 옛 기록을 받아들이면 번호를 이어받은 무관한 프로세스의 자식에게 쓰일 수 있으므로 아님 (false) 입니다. 부모가 살아 있을 때 자식과 함께 보인 관계는 그때 이미 기록되므로 (빠른 경로, ChildrenOfRecorded) 부모가 끝난 뒤에 처음 판정되는 자식은 확인할 수 없어 건드리지 않습니다.
    // 조회가 실패했거나 생성 시각이 0 (조회되지 않음) 이면 모름 (null): 아님으로 확정하지 않습니다.
    private bool? ParentConfirmed(int pid, LoweredProcess recorded)
    {
        Dictionary<int, ProcessUsage>? scan = ScanByPid();
        if (scan is null || recorded.Created == 0)
        {
            return null;
        }

        if (!scan.TryGetValue(pid, out ProcessUsage parent))
        {
            return false;
        }

        return parent.CreateTime == 0 ? null : parent.CreateTime == recorded.Created;
    }

    // 확인하지 못한 자식을 다음 판정 때 다시 보도록 기억합니다 (개수 상한 안에서만: 넘으면 기억하지 못해 확인 못 한 부모 줄에 세어질 뿐).
    private void Defer(YieldTarget t)
    {
        if (_undecided.Count < MaxUndecided || _undecided.ContainsKey(t.Pid))
        {
            _undecided[t.Pid] = t;
        }
    }

    private bool IsAnotherProcess(int pid, LoweredProcess recorded, Dictionary<int, string> names)
    {
        bool alive = names.TryGetValue(pid, out string? liveName);
        return _targets.TryGetValue(pid, out YieldTarget known)
            ? known.Created != recorded.Created || (alive && !string.Equals(known.Exe, liveName, StringComparison.OrdinalIgnoreCase))
            : alive;
    }

    // 기록에서 메모리·I/O·CPU 쪽을 지우고, 모두 없어지면 항목을 지웁니다 (물려받은 쪽은 그대로 남음).
    private void DropParts(int pid, bool memory, bool io, bool cpu)
    {
        if (!_lowered.TryGetValue(pid, out LoweredProcess e))
        {
            return;
        }

        e = e with { Priority = memory ? NotLowered : e.Priority, Io = io ? NotLowered : e.Io, Cpu = cpu ? NotLowered : e.Cpu };
        if (e.Priority == NotLowered && e.Io == NotLowered && e.Cpu == NotLowered)
        {
            _ = _lowered.Remove(pid);
        }
        else
        {
            _lowered[pid] = e;
        }
    }

    // 부모가 기록에 있고 (부모가 이미 끝났어도) 부모가 낮춰진 뒤에 만들어진 프로세스는 낮은 값을 물려받은 것입니다. 부모가 기록한 쪽 (메모리·I/O) 마다 값이 정말 낮은지 읽어 보고, 조상의 원래 값으로 기록하고, 그 자식도 같은 규칙으로 이어지게 더 늘지 않을 때까지 되풀이합니다.
    // Windows 폴더 규칙에만 걸린 프로세스 (InheritOnly) 도 후보이므로 낮춘 부모가 띄운 cmd·powershell 같은 자식과 그 아래 손자까지 이어서 되돌립니다.
    // 부모 pid 가 지금 다른 프로세스 (만든 시각이 다름) 가 쓰는 것이면 부모가 아닙니다. 원래부터 낮았던 프로세스는 건드리지 않습니다. 같은 프로세스를 이번에 직접 낮춘 기록이 있으면 (한쪽만 낮은 경우) 물려받은 쪽만 채웁니다.
    private List<LoweredProcess> Inherit(List<YieldTarget> candidates, Dictionary<int, string> names)
    {
        var found = new List<LoweredProcess>();
        for (bool grew = candidates.Count > 0; grew;)
        {
            grew = false;
            foreach (YieldTarget t in candidates.ToList())
            {
                // 부모 pid 가 지금 살아 있으면 대상 목록에 같은 생성 시각·같은 이름으로 있어야 부모입니다 (대상이 아닌 프로세스나 이름이 다른 프로세스가 끝난 부모의 pid 를 다시 쓴 경우를 가름, 열지 않고 이미 가진 목록만 봄).
                if (!TryParent(t.Parent, out LoweredProcess parent) || t.Created <= parent.LoweredAt || IsAnotherProcess(t.Parent, parent, names))
                {
                    continue;
                }

                bool? confirmed = ParentConfirmed(t.Parent, parent);
                if (confirmed is null)
                {
                    Defer(t); // 시스템 조회가 실패했거나 생성 시각을 몰라 부모를 확인하지 못함: 물려받지 않음으로 확정하지 않고 다음 판정 (유지, 세션 끝, 재시도) 에서 다시 봄
                    continue;
                }

                _ = _undecided.Remove(t.Pid);
                if (confirmed is false)
                {
                    continue;
                }

                _ = candidates.Remove(t);
                int? childIo = parent.Io != NotLowered ? env.IoPriority(t.Pid) : null;
                bool background = childIo == 0; // 스스로 배경 모드에 들어간 자식 (I/O 매우 낮음, 메모리도 1) 은 물려받은 것이 아님
                int memory = parent.Priority != NotLowered && !background && env.MemoryPriority(t.Pid) is { } childMemory && ProcessMemory.IsServiceMemoryPriority(childMemory) ? parent.Priority : NotLowered; // 물려받은 값은 서비스가 쓰는 값 (1 또는 4): 부모가 쉬는 쪽과 쓰는 쪽을 오갈 수 있어 기록한 적용값 하나와는 비교하지 않음
                int io = childIo == ProcessMemory.IoPriorityLow ? parent.Io : NotLowered;
                int parentCpu = parent.Cpu != NotLowered ? parent.Cpu : ReleasedCpu(t, parent.Created); // 되돌린 부모라도 그 부모가 낮아져 있던 동안 생긴 자식은 낮은 등급을 물려받았음
                int cpu = parentCpu != NotLowered && env.CpuClass(t.Pid) is ProcessMemory.CpuClassBelowNormal ? parentCpu : NotLowered; // 보통보다 낮음은 Windows 가 부모에게서 물려줌
                if (memory == NotLowered && io == NotLowered && cpu == NotLowered)
                {
                    continue;
                }

                LoweredProcess entry = _lowered.TryGetValue(t.Pid, out LoweredProcess own) && own.Created == t.Created
                    ? own with { Priority = own.Priority == NotLowered ? memory : own.Priority, Io = own.Io == NotLowered ? io : own.Io, Cpu = own.Cpu == NotLowered ? cpu : own.Cpu, LoweredAt = Math.Min(own.LoweredAt, t.Created), Applied = own.Priority == NotLowered ? parent.Applied : own.Applied } // 물려받은 쪽은 만든 시각부터 낮았음
                    : new LoweredProcess(t.Pid, t.Exe, t.Path, t.Created, memory, t.Created, true, io, cpu, parent.Applied);
                _lowered[t.Pid] = entry;
                found.Add(entry);
                grew = true;
            }
        }

        return found;
    }
}
