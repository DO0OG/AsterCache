using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 대상 선택과 물려받은 자식 찾기, 그리고 시스템 프로세스 조회 (부모 번호와 생성 시각을 프로세스를 열지 않고 읽어, 물려받은 자식의 부모가 낮춘 기록의 같은 프로세스인지 확인하는 데 씀).
public sealed partial class BackgroundYield
{
    // 순서가 중요: 이름·세션 단계는 프로세스를 열지 않고, 조회 권한 (0x1000) 으로 경로까지 확인한 것만 대상입니다. 제외 대상은 쓰기 권한으로 열지 않음.
    // 목록의 이름은 번호를 이어받은 다른 프로세스의 것일 수 있으므로, 연 핸들에서 읽은 경로의 파일 이름이 목록의 이름과 같을 때만 대상입니다 (이름 제외 규칙은 목록의 이름으로 먼저 걸렀으므로, 같아야 같은 규칙을 통과한 프로세스). 세션은 번호로만 물을 수 있어 열기 전에 확인하는 틈이 남습니다.
    private List<YieldTarget> Select(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        IReadOnlyList<GameSettings> games = settings().Games;
        HashSet<string> gameExes = BackgroundProcessRules.GameExes(games);
        IReadOnlyList<string> knownFolders = env.KnownGameFolders();
        var found = new List<YieldTarget>();
        foreach ((int pid, string exe) in processes)
        {
            if (BackgroundProcessRules.ExcludedByName(exe, pid, env.SelfPid, gameExes))
            {
                continue;
            }

            if (env.SessionId(pid) is null or 0 || env.Describe(pid) is not { } info)
            {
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
                    continue;
                }

                windowsOnly = true;
            }

            found.Add(new YieldTarget(pid, exe, info.Path, info.Created, info.WorkingSetBytes, info.Parent, windowsOnly));
        }

        return found;
    }

    // 부모의 낮춘 기록을 근거로 쓰려면 그 번호의 프로세스가 같은 시스템 조회 결과에서 살아 있고 생성 시각이 기록과 같다고 확인돼야 합니다. 프로세스를 열지 않는 조회 (ScanByPid) 의 결과만 씁니다: 목록을 읽은 뒤 여는 사이에 그 번호를 게임·안티치트가 이어받을 수 있어서입니다.
    // 부모가 목록에 없다는 이유만으로 옛 기록을 받아들이면 번호를 이어받은 무관한 프로세스의 자식에게 쓰일 수 있으므로 아님 (false) 입니다. 부모가 끝난 뒤에 처음 판정되는 자식은 확인할 수 없어 건드리지 않습니다.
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

    private bool IsAnotherProcess(int pid, LoweredProcess recorded, Dictionary<int, string> names)
    {
        bool alive = names.TryGetValue(pid, out string? liveName);
        return _targets.TryGetValue(pid, out YieldTarget known)
            ? known.Created != recorded.Created || (alive && !string.Equals(known.Exe, liveName, StringComparison.OrdinalIgnoreCase))
            : alive;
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
                if (!_lowered.TryGetValue(t.Parent, out LoweredProcess parent) || t.Created <= parent.LoweredAt || IsAnotherProcess(t.Parent, parent, names))
                {
                    continue;
                }

                if (ParentConfirmed(t.Parent, parent) is not true)
                {
                    continue; // 아님이거나, 시스템 조회가 실패했거나 생성 시각을 몰라 부모를 확인하지 못함 (이때는 물려받지 않음으로 보고 건드리지 않음)
                }

                _ = candidates.Remove(t);
                int? childIo = parent.Io != NotLowered ? env.IoPriority(t.Pid) : null;
                bool background = childIo == 0; // 스스로 배경 모드에 들어간 자식 (I/O 매우 낮음, 메모리도 1) 은 물려받은 것이 아님
                int memory = parent.Priority != NotLowered && !background && env.MemoryPriority(t.Pid) is { } childMemory && ProcessMemory.IsServiceMemoryPriority(childMemory) ? parent.Priority : NotLowered; // 물려받은 값은 서비스가 쓰는 값 (1 또는 4): 부모가 쉬는 쪽과 쓰는 쪽을 오갈 수 있어 기록한 적용값 하나와는 비교하지 않음
                int io = childIo == ProcessMemory.IoPriorityLow ? parent.Io : NotLowered;
                int cpu = parent.Cpu != NotLowered && env.CpuClass(t.Pid) is ProcessMemory.CpuClassBelowNormal ? parent.Cpu : NotLowered; // 보통보다 낮음은 Windows 가 부모에게서 물려줌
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

    private readonly List<ProcessUsage> _scan = []; // 한 번 읽은 시스템 조회 결과 (부모 번호와 생성 시각 포함, 프로세스를 열지 않음)
    private Dictionary<int, ProcessUsage>? _scanByPid;
    private bool _scanRead;
    private bool _scanOk; // 읽은 조회가 성공했는가

    private bool ReadScan()
    {
        if (!_scanRead)
        {
            _scanRead = true;
            _scanByPid = null;
            _scanOk = env.Usage(_scan);
        }

        return _scanOk;
    }

    // 번호별 색인은 필요할 때만 만듭니다: 조회를 읽은 뒤 대상을 열기까지의 간격에 색인 만들기가 들어가지 않게.
    private Dictionary<int, ProcessUsage>? ScanByPid()
    {
        if (!ReadScan())
        {
            return null;
        }

        if (_scanByPid is null)
        {
            Dictionary<int, ProcessUsage> byPid = [];
            foreach (ProcessUsage u in _scan)
            {
                _ = byPid.TryAdd(u.Pid, u);
            }

            _scanByPid = byPid;
        }

        return _scanByPid;
    }
}
