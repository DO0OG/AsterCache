using AsterCache.Windows;

namespace AsterCache.Service;

/// 되돌리기 결과의 집계 (로그 한 줄을 만드는 데만 씁니다). 쓰기에 실패한 것은 사유별로 같은 칸에 셉니다.
internal sealed class YieldTally
{
    public int Denied; // 쓰기 실패 사유: 접근 거부
    public int Ended; // 그 사이 끝났거나 번호를 다른 프로세스가 이어받아 쓰지 않은 것
    public int Other; // 그 밖의 쓰기 실패
    public int Pending; // 되돌리지 못하고 기록에 남겨 다시 시도할 항목 (조회 불명·접근 거부 등)
    public int Changed; // 되돌릴 때 현재 값이 서비스가 적용한 값이 아니라 (프로그램이 스스로 바꿈) 건드리지 않은 수

    public int Failed => Denied + Ended + Other;

    private readonly SortedSet<string> _otherCodes = []; // "그 밖" 실패의 오류 번호 (같은 번호는 한 번만)

    public string FailureText => $"{Failed} failed ({Denied} access denied, {Ended} ended, {Other} other{(_otherCodes.Count == 0 ? string.Empty : ": " + string.Join(", ", _otherCodes))})";

    /// 되돌리기 한 줄에 덧붙일 말 (할 말이 없으면 빈 문자열).
    public string RestoreText => Failed + Pending + Changed == 0 ? string.Empty : $", {Pending} left pending for a retry, {Changed} left alone because the program changed them, {FailureText}";

    public void Count(ProcessWriteOutcome outcome)
    {
        Count(outcome.Result);
        if (outcome.Result == WriteResult.Failed && outcome.Error.CodeText.Length > 0)
        {
            _ = _otherCodes.Add(outcome.Error.CodeText);
        }
    }

    public void Count(WriteResult result)
    {
        switch (result)
        {
            case WriteResult.Denied:
                Denied++;
                break;
            case WriteResult.Ended:
                Ended++;
                break;
            case WriteResult.Failed:
                Other++;
                break;
            case WriteResult.Changed:
                Changed++;
                break;
        }
    }
}

/// BackgroundYield 의 되돌리기: 상태 파일에서 읽은 낮춘 프로세스를 원래 값으로 되돌립니다.
public sealed partial class BackgroundYield
{
    // 같은 프로세스 (pid 와 생성 시각이 같음) 일 때만 원래 값으로 되돌립니다. 열기 전에 현재 프로세스 목록에서 pid 의 이름을 확인해
    // 없거나 (끝남), 기록한 이름과 다르거나, 기록이 없는 옛 항목이 이름 제외 규칙에 걸리거나, 세션 0 이면 열지 않고 버립니다 (pid 재사용).
    // 열거가 끝까지 가지 못한 목록 (complete 거짓) 에서 이름이 없는 것은 끝난 것인지 알 수 없어 버리지 않고 남깁니다. 세션이나 프로세스 설명을 읽지 못해도 (일시 실패일 수 있음) 같은 프로세스인지 알 수 없어 쓰지 않고 기록을 남겨 다시 시도하게 합니다 (버리면 원래 값을 잃음).
    // 메모리·I/O·CPU 는 각각 되돌리고, 쓰는 핸들에서 현재 값을 다시 읽어 서비스가 설정한 값일 때만 원래 값을 씁니다 (RestorePart). 남길 쪽만 kept 에 담아 (성공하거나 버릴 쪽은 NotLowered 로 지움) 다음에 다시 시도하게 합니다.
    // 되돌린 수와 그 가운데 물려받은 항목의 수 (메모리 기준), I/O·CPU 를 되돌린 수를 돌려주고, 쓰기 실패 사유·남긴 수·건드리지 않은 수는 tally 에 더합니다.
    private (int Restored, int Inherited, int IoRestored, int CpuRestored) Restore(IEnumerable<LoweredProcess> entries, IReadOnlyList<(int Pid, string Exe)> processes, List<LoweredProcess> kept, YieldTally tally, bool complete = true)
    {
        Dictionary<int, string> names = NamesOf(processes);
        HashSet<string> gameExes = BackgroundProcessRules.GameExes(settings().Games);
        int restored = 0;
        int inherited = 0;
        int ioRestored = 0;
        int cpuRestored = 0;
        foreach (LoweredProcess p in entries)
        {
            bool memory = p.Priority != NotLowered;
            bool io = p.Io != NotLowered;
            bool cpu = p.Cpu != NotLowered;
            if (!names.TryGetValue(p.Pid, out string? current))
            {
                if (!complete)
                {
                    kept.Add(p); // 목록이 끝까지 가지 못함: 없다고 끝난 것이 아님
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
                kept.Add(p);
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
            bool memoryDone = memory && RestorePart(env.RestoreMemoryPriority(p.Pid, p.Created, p.Priority), tally, out memoryKeep);
            bool ioDone = io && RestorePart(env.RestoreIoPriority(p.Pid, p.Created, p.Io), tally, out ioKeep);
            bool cpuDone = cpu && RestorePart(env.RestoreCpuClass(p.Pid, p.Created, p.Cpu), tally, out cpuKeep);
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

    // 프로세스 목록과 열거가 끝까지 갔는지 (되돌리기 경로가 목록에 없는 프로세스를 끝난 것으로 볼 수 있는지).
    private (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) ListProcesses() =>
        env.ProcessesChecked is { } checkedList ? checkedList() : (env.Processes(), true);

    // 마지막 기록 뒤에 생긴 자식도 되돌리도록, 되돌리기 전에 물려받은 것만 한 번 찾아 기록합니다 (새로 낮추지는 않음). 기록은 되돌리기 전에 먼저 상태 파일에 적어 비정상 종료에도 남게 합니다.
    private void CatchInherited(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        List<YieldTarget> fresh = Select(processes);
        foreach (YieldTarget t in fresh)
        {
            _targets[t.Pid] = t;
        }

        List<YieldTarget> candidates = [.. fresh.Where(t => !(_lowered.TryGetValue(t.Pid, out LoweredProcess known) && known.Created == t.Created))]; // 값은 부모가 기록에 있는 것만 읽음
        if (Inherit(candidates, NamesOf(processes)).Count > 0)
        {
            _ = SaveState();
        }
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
}
