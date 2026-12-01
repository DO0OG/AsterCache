using AsterCache.Windows;

namespace AsterCache.Service;

/// 프로세스별 CPU 시간·읽기/쓰기 전송 바이트 누계 표본의 짧은 기록: 최근 구간에 일을 한 ("쓰고 있는") 프로세스를 가립니다.
/// 표본은 프로세스를 열지 않는 조회 (ProcessFaults.Snapshot) 한 번의 결과이고 약 4 ms 입니다. 게임이 없을 때도 30초 틱마다 하나씩 쌓아 두므로 처음 비우기 전에도 판정할 수 있습니다
/// (세션 시작 때 몇 초 간격으로 두 번 재는 방식은 시작을 그만큼 늦추고 짧은 구간이라 간헐적으로 일하는 프로그램을 놓치기 쉬워 쓰지 않음).
/// 문턱 값의 근거 (2026-11-21, 이 PC 의 사용자 세션 프로세스 295개를 30초 간격으로 잰 값): 방송·오버레이·메신저·브라우저처럼 계속 일하는 프로세스는 CPU 가 한 코어의 약 1~20%, 쉬는 프로세스 (대기 중인 터미널·셸·도구 서버) 는 0.5% 아래였습니다.
/// CPU 0.5% 이상은 43개, 1% 이상은 31개였고, 전송 16 KiB/s 이상은 19개, 64 KiB/s 이상은 16개였습니다. 그 사이의 값을 문턱으로 잡았습니다.
internal sealed class UsageWindow
{
    /// 판정에 쓰는 구간: 이보다 오래된 표본 가운데 가장 새것을 기준으로 삼습니다.
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    /// 기준 표본과 최근 표본의 간격이 이보다 짧으면 판정하지 않습니다 (쓰는 것으로 봄).
    public static readonly TimeSpan MinSpan = TimeSpan.FromSeconds(10);

    /// 이 이상 쓰면 쓰고 있는 프로세스: CPU 는 초당 100 ns 단위로 한 코어의 0.5%, 전송은 초당 32 KiB (읽기 + 쓰기, 디스크·파이프를 가리지 않음).
    /// 표본 사이 간격이 이보다 길면 (절전에서 깨어남, 설정을 껐다 켬, 시계가 뜀) 그 차이로는 판정하지 않습니다: 옛 표본을 버리고 새로 쌓으며, 그동안은 쓰는 것으로 봅니다.
    public static readonly TimeSpan MaxGap = 2 * Window;

    public const long CpuTicksPerSecond = 50_000;

    public const long IoBytesPerSecond = 32L << 10;

    private readonly List<(TimeSpan At, Dictionary<int, (long Cpu, long Io, long Created)> Rows)> _samples = []; // Created: 프로세스 생성 시각 (번호를 이어받은 다른 프로세스를 같은 프로세스로 셈하지 않으려고)

    /// at 은 단조 시계 값 (벽시계가 아님: 시계가 뛰거나 되돌아가도 간격이 맞음).
    public void Add(TimeSpan at, IReadOnlyList<ProcessUsage> usage)
    {
        if (_samples.Count > 0 && (at - _samples[^1].At > MaxGap || at < _samples[^1].At))
        {
            _samples.Clear();
        }

        var rows = new Dictionary<int, (long Cpu, long Io, long Created)>(usage.Count);
        foreach (ProcessUsage u in usage)
        {
            rows[u.Pid] = (u.CpuTicks, u.ReadBytes + u.WriteBytes, u.CreateTime);
        }

        _samples.Add((at, rows));
        while (_samples.Count >= 2 && at - _samples[1].At >= Window)
        {
            _samples.RemoveAt(0); // 기준은 구간보다 오래된 것 가운데 가장 새 표본
        }
    }

    /// 판정할 수 없으면 (표본이 모자라거나 간격이 짧음 (표본이 오래 끊겼다 다시 쌓이는 중 포함), 가장 최근 표본에 이 프로세스가 없음, 묻는 대상과 최근 표본의 생성 시각이 다르거나 한쪽이 0) true: 확실히 쉬는 프로세스만 양보시킵니다.
    /// created 는 묻는 대상의 생성 시각입니다: 표본을 뜬 뒤 번호를 이어받은 다른 프로세스를 같은 프로세스로 셈하지 않으려고 최근 표본의 생성 시각과 대조하며, 한쪽이라도 0 (조회되지 않음) 이면 같은 프로세스인지 모르므로 쓰고 있는 것으로 봅니다 (작업 집합을 비우지 않는 안전한 쪽).
    /// 기준 표본에 없던 프로세스는 구간 안에 뜬 것이라 누계 전체를 구간의 사용량으로 봅니다. 번호를 이어받은 새 프로세스도 같습니다: 번호가 같아도 생성 시각이 다르면 기준 표본에 없던 것으로 셉니다 (누계가 우연히 더 커도 옛 프로세스의 누계를 빼지 않음).
    public bool IsInUse(int pid, long created)
    {
        if (_samples.Count < 2)
        {
            return true;
        }

        (TimeSpan from, Dictionary<int, (long Cpu, long Io, long Created)> old) = _samples[0];
        (TimeSpan to, Dictionary<int, (long Cpu, long Io, long Created)> latest) = _samples[^1];
        double seconds = (to - from).TotalSeconds;
        if (seconds < MinSpan.TotalSeconds || !latest.TryGetValue(pid, out (long Cpu, long Io, long Created) now) || created == 0 || now.Created == 0 || created != now.Created)
        {
            return true;
        }

        (long cpu0, long io0) = old.TryGetValue(pid, out (long Cpu, long Io, long Created) before) && before.Created == now.Created && before.Cpu <= now.Cpu && before.Io <= now.Io ? (before.Cpu, before.Io) : (0, 0);
        return (now.Cpu - cpu0) / seconds >= CpuTicksPerSecond || (now.Io - io0) / seconds >= IoBytesPerSecond;
    }
}
