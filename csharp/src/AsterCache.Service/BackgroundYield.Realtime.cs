using AsterCache.Core.Logging;
using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 의 CPU 등급 낮추기에서 실시간으로 일하는 프로세스 빼기.
/// 현재 우선순위 16 이상 스레드가 있는 프로세스 (오디오·캡처·재생처럼 Windows 의 멀티미디어 일정 서비스가 스레드를 올린 방송 송출·음성 대화 프로그램) 는 CPU 가 몰릴 때 밀리면 바로 티가 나므로 CPU 등급을 낮추지 않습니다. 메모리·I/O 쪽은 그대로입니다.
/// 판정은 틱마다 이미 뜨는 프로세스 표본 (ProcessFaults.Snapshot, 조회를 늘리지 않음) 에서 얻고, 세션 동안 한 번이라도 참이면 세션 끝까지 유지합니다 (그 서비스가 스레드를 잠깐 낮은 범위로 내리는 순간이 있어 표본 한 번으로 뒤집지 않음).
/// 이미 낮춘 프로세스가 나중에 실시간 작업 중이 되면 다음 유지에서 CPU 등급만 원래대로 되돌립니다 (설정을 세션 중 껐을 때와 같은 경로).
/// shortcut: 표본을 읽지 못하면 (Usage 실패) 판정할 근거가 없어 낮춥니다. 필요하면 읽지 못한 동안은 낮추지 않도록 올림.
public sealed partial class BackgroundYield
{
    private readonly Dictionary<int, long> _realtime = []; // 이 세션에서 실시간 스레드가 보인 프로세스 번호와 그때의 생성 시각 (번호를 이어받은 다른 프로세스를 거르려고)

    // 세션 중인 표본만 모읍니다. 번호를 이어받은 프로세스 (생성 시각이 다름) 의 옛 표시는 지웁니다.
    private void NoteRealtime(List<ProcessUsage> usage)
    {
        if (!_active)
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
    }

    private bool IsRealtime(int pid) => _realtime.ContainsKey(pid);

    // 로그 한 줄의 CPU 항목 뒤에 붙일 말 (뺀 프로세스가 없으면 빈 문자열: 기능이 꺼져 있거나 해당이 없을 때는 지금까지와 같은 줄).
    private static string KeptText(int kept) => kept > 0 ? $", {kept} kept for real-time threads" : string.Empty;

    // 유지에서: 이미 CPU 등급을 낮춘 프로세스 가운데 실시간 스레드가 보인 것의 CPU 등급만 원래대로 되돌리고 기록에서 뺍니다. CPU 설정이 꺼져 있으면 ReleaseCpu 가 전부 되돌렸으므로 하지 않습니다.
    private void ReleaseRealtimeCpu(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        if (!CpuEnabled || !_lowered.Values.Any(l => l.Cpu != NotLowered && IsRealtime(l.Pid)))
        {
            return;
        }

        int cpuRestored = RestoreCpuOnly(processes, l => IsRealtime(l.Pid));
        log.Info($"background yield: CPU priority restored for {cpuRestored} processes (real-time threads found)");
    }
}
