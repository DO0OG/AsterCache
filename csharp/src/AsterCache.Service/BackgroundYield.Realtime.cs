using AsterCache.Core.Logging;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 CPU 등급 낮추기에서 실시간으로 일하는 프로세스 빼기.
/// 현재 우선순위 16 이상 스레드가 있는 프로세스 (오디오·캡처·재생처럼 Windows 의 멀티미디어 일정 서비스가 스레드를 올린 방송 송출·음성 대화 프로그램) 는 CPU 가 몰릴 때 밀리면 바로 티가 나므로 CPU 등급을 낮추지 않습니다. 메모리·I/O 쪽은 그대로입니다.
/// 판정은 틱마다 이미 뜨는 프로세스 표본 (ProcessFaults.Snapshot, 조회를 늘리지 않음) 에서 얻습니다. CPU 설정이 꺼져 있으면 표본에서 스레드 목록을 훑지 않습니다 (UsageRealtime 은 CPU 설정이 켜진 틱에서만 부름).
/// 표시는 프로세스 번호와 생성 시각의 쌍이고 세션 동안 한 번이라도 참이면 세션 끝까지 유지합니다 (그 서비스가 스레드를 잠깐 낮은 범위로 내리는 순간이 있어 표본 한 번으로 뒤집지 않음). 표본을 성공적으로 읽을 때마다 그 표본에 없거나 생성 시각이 다른 프로세스의 표시는 지웁니다.
/// 이미 낮춘 프로세스가 나중에 실시간 작업 중이 되면 다음 유지에서 CPU 등급만 원래대로 되돌립니다 (설정을 세션 중 껐을 때와 같은 경로). 되돌린 부모의 CPU 쪽 기록은 세션이 끝날 때까지 메모리에 남겨 (_releasedParents),
/// 부모가 낮아져 있던 동안 (낮춘 시각과 되돌린 시각 사이) 생긴 자식이 낮은 등급을 물려받았으면 같은 규칙으로 찾아 바로 되돌립니다 (실시간으로 일하는 프로그램의 자식이라 세션 끝까지 기다리지 않음).
/// 판정할 수 없는 경우는 낮춥니다: 표본을 읽지 못했거나 (Usage 실패), 마지막 표본 뒤에 새로 뜬 프로세스 (빠른 경로가 약 3초 안에 고르는 것) 는 아직 표시가 없습니다. 다음 표본에서 스레드가 보이면 다음 유지에서 위 규칙으로 CPU 등급만 되돌립니다.
public sealed partial class BackgroundYield
{
    private readonly Dictionary<int, long> _realtime = []; // 이 세션에서 실시간 스레드가 보인 프로세스 번호와 그때의 생성 시각
    private readonly Dictionary<int, LoweredProcess> _releasedParents = []; // CPU 등급을 되돌린 (실시간 스레드가 보인) 프로세스의 CPU 쪽 기록과 되돌린 시각: 물려받은 자식을 찾는 부모로 쓰며 세션이 끝나면 지움 (못 가린 자식의 되돌리기 재시도가 끝날 때까지는 남김)

    // 세션 중인 표본만 모읍니다. 번호를 이어받은 프로세스 (생성 시각이 다름) 와 표본에서 사라진 프로세스의 옛 표시는 지웁니다 (표본을 읽지 못한 틱에는 이 함수가 불리지 않아 지우지 않음).
    private void NoteRealtime(List<ProcessUsage> usage)
    {
        if (!_active || !CpuEnabled)
        {
            return;
        }

        foreach (ProcessUsage u in usage)
        {
            if (u.RealtimeThreads)
            {
                _realtime[u.Pid] = u.CreateTime;
            }
            else if (_realtime.Count > 0 && _realtime.TryGetValue(u.Pid, out long created) && created != u.CreateTime)
            {
                _ = _realtime.Remove(u.Pid);
            }
        }

        if (_realtime.Count > 0)
        {
            HashSet<int> alive = [.. usage.Select(u => u.Pid)];
            foreach (int pid in _realtime.Keys.Where(pid => !alive.Contains(pid)).ToList())
            {
                _ = _realtime.Remove(pid);
            }
        }
    }

    // 번호와 생성 시각이 모두 같은 프로세스만 실시간으로 봅니다 (생성 시각을 모르면 옛 표시를 적용하지 않음).
    private bool IsRealtime(int pid, long created) => created != 0 && _realtime.TryGetValue(pid, out long marked) && marked == created;

    // 낮은 CPU 등급을 물려받은 자식인지: 부모 쪽 사슬 (최대 8 단계) 에서 CPU 등급이 낮은 채 지금 실시간으로 표시된 프로세스가 자식보다 먼저 낮춰졌거나, CPU 등급을 되돌린 부모로서 자식이 그 낮아져 있던 동안에 생겼으면 참입니다.
    private bool DescendsFromRealtime(int pid)
    {
        if (!_targets.TryGetValue(pid, out YieldTarget child))
        {
            return false;
        }

        for (int depth = 0; depth < 8; depth++)
        {
            if (ReleasedCpu(child) != NotLowered)
            {
                return true;
            }

            if (!_targets.TryGetValue(child.Parent, out YieldTarget parent) || parent.Created >= child.Created)
            {
                return false;
            }

            if (IsRealtime(parent.Pid, parent.Created) && _lowered.TryGetValue(parent.Pid, out LoweredProcess lowered) && lowered.Cpu != NotLowered && child.Created > lowered.LoweredAt)
            {
                return true; // 부모가 지금 CPU 등급이 낮은 채 실시간으로 표시됐고 자식이 그 뒤에 생김: 낮은 등급을 물려받았음
            }

            child = parent;
        }

        return false;
    }

    // 되돌린 부모가 낮아져 있던 동안 (낮춘 시각 뒤, 되돌린 시각까지) 생긴 자식이면 그 부모의 원래 CPU 등급, 아니면 NotLowered. parentCreated 를 주면 그 생성 시각의 부모일 때만 (번호 재사용을 거름).
    private int ReleasedCpu(YieldTarget child, long? parentCreated = null) =>
        _releasedParents.TryGetValue(child.Parent, out LoweredProcess released) && (parentCreated is null || parentCreated == released.Created)
            && released.Created < child.Created && child.Created > released.LoweredAt && child.Created <= released.RestoredAt
            ? released.Cpu
            : NotLowered;

    // 로그 한 줄의 CPU 항목 뒤에 붙일 말 (뺀 프로세스가 없으면 빈 문자열: 기능이 꺼져 있거나 해당이 없을 때는 지금까지와 같은 줄).
    private static string KeptText(int kept) => kept > 0 ? $", {kept} kept for real-time threads" : string.Empty;

    // 유지에서: 이미 CPU 등급을 낮춘 프로세스 가운데 실시간 스레드가 보인 것과 그 물려받은 자식의 CPU 등급만 원래대로 되돌리고 기록에서 뺍니다. CPU 설정이 꺼져 있으면 ReleaseCpu 가 전부 되돌렸으므로 하지 않습니다.
    private void ReleaseRealtimeCpu(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        bool Pick(LoweredProcess l) => l.Cpu != NotLowered && (IsRealtime(l.Pid, l.Created) || DescendsFromRealtime(l.Pid));
        if (!CpuEnabled || !_lowered.Values.Any(Pick))
        {
            return;
        }

        var released = new List<LoweredProcess>();
        int cpuRestored = RestoreCpuOnly(processes, Pick, released);
        long at = env.Now().ToFileTime();
        foreach (LoweredProcess p in released)
        {
            _releasedParents[p.Pid] = p with { Priority = NotLowered, Io = NotLowered, RestoredAt = at };
        }

        log.Info($"background yield: CPU priority restored for {cpuRestored} processes (real-time threads found)");
    }
}
