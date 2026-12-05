using System.Runtime.InteropServices;
using AsterCache.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace AsterCache.Windows;

/// 다른 프로세스의 경로·작업 집합·생성 시각 (FILETIME)·부모 pid (모르면 0). 읽을 수 없으면 Describe 가 null.
public readonly record struct ProcessInfo(string Path, long WorkingSetBytes, long Created, int Parent = 0);

/// 프로세스 쓰기 호출이 실패했을 때의 Win32 오류 또는 NTSTATUS.
public readonly record struct ProcessWriteError(int? Win32Error = null, int? NtStatus = null)
{
    public string CodeText => Win32Error is { } win32 ? $"Win32 {win32}" : NtStatus is { } status ? $"NTSTATUS 0x{unchecked((uint)status):X8}" : string.Empty;
}

/// 프로세스 쓰기 결과와 실패 코드.
public readonly record struct ProcessWriteOutcome(WriteResult Result, ProcessWriteError Error = default);

/// 작업 집합 비우기의 결과와, 같은 핸들에서 읽은 비우기 직전·직후 작업 집합 (바이트, 읽지 못했거나 비우지 못했으면 null).
public readonly record struct TrimOutcome(WriteResult Result, long? Before = null, long? After = null, ProcessWriteError Error = default);

/// 다른 프로세스에 쓴 결과. Ended 는 그 번호의 프로세스가 없거나 (끝남) 생성 시각이 달라진 것 (번호를 다른 프로세스가 이어받음) 이라 쓰지 않았고, Denied 는 열 권한이 없음, Failed 는 그 밖의 실패입니다.
/// 되돌리는 함수만 돌려주는 값: Changed 는 현재 값이 서비스가 설정한 값이 아니라 (프로그램이 바꿈) 쓰지 않았고, Unreadable 은 현재 값을 읽지 못해 쓰지 않았습니다.
public enum WriteResult
{
    Done,
    Ended,
    Denied,
    Failed,
    Changed,
    Unreadable,
}

/// 배경 프로세스의 메모리 양보에 쓰는 프로세스 단위 호출. 다른 프로세스에 하는 일은 작업 집합 비우기와 메모리·I/O·CPU 우선순위 변경 네 가지뿐입니다.
/// 실패 (접근 거부, 이미 종료) 는 예외가 아니라 null 이거나 WriteResult 이며 핸들은 항상 닫습니다. 열기 권한은 호출마다 필요한 최소: 조회 0x1000, 비우기 0x1100, 우선순위 쓰기 0x0200 에 같은 핸들로 생성 시각을 읽는 조회 0x1000 을 더함.
/// 쓰는 함수는 모두 고른 때 읽어 둔 생성 시각을 받아, 열고 난 같은 핸들에서 대조한 뒤에만 씁니다 (그 사이 번호를 다른 프로세스가 이어받았으면 쓰지 않음).
public static unsafe class ProcessMemory
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const uint StatusAccessDenied = 0xC0000022;

    public const int PriorityVeryLow = 1;

    /// 쓰고 있는 배경 프로세스에 주는 메모리 우선순위: 보통 (5) 보다 한 단계 낮음. 서비스가 예열로 만진 페이지는 우선순위 5 대기 목록에 들어가므로 (서비스의 메모리 우선순위는 보통), 4 인 페이지가 그보다 먼저 재사용됩니다.
    /// 메모리가 모자랄 때는 Windows 가 4 인 프로세스의 페이지를 작업 집합에서 먼저 잘라내므로 그 프로세스가 그 페이지를 다시 쓰면 디스크에서 읽느라 느려질 수 있습니다 (메모리가 넉넉하면 달라지는 것이 없음).
    public const int PriorityBelowNormal = 4;

    /// 서비스가 메모리 우선순위로 쓰는 값은 쉬는 대상용 1 과 쓰고 있는 대상용 4 둘뿐이고 쓰고 있는지 쉬는지에 따라 오가므로, 되돌릴 때와 물려받은 자식을 찾을 때 "서비스가 설정한 값인가" 는 현재 값이 이 둘 중 하나인지로 판정합니다 (기록한 적용값 하나와 비교하면 전환 도중 기록이 어긋난 경우를 놓침).
    /// 프로그램이 스스로 이 둘 중 하나로 바꾼 드문 경우는 구별하지 못해 원래 값으로 덮게 됩니다.
    public static bool IsServiceMemoryPriority(int value) => value is PriorityVeryLow or PriorityBelowNormal;

    /// 프로세스 I/O 우선순위 (IO_PRIORITY_HINT 값 그대로): 낮음 1, 보통 2. 매우 낮음 (0) 은 다른 작업이 거의 멈춰 쓰지 않습니다.
    public const int IoPriorityLow = 1;

    public const int IoPriorityNormal = 2;

    /// CPU 우선순위 등급 (GetPriorityClass 값 그대로): 보통 0x20, 보통보다 낮음 0x4000. 낮음 쪽은 Windows 가 부모에게서 자식으로 물려줍니다.
    public const int CpuClassNormal = 0x20;

    public const int CpuClassBelowNormal = 0x4000;

    /// 프로세스를 열지 않고 세션 id 를 묻습니다. 세션 0 은 서비스·시스템 프로세스.
    public static uint? SessionId(int pid) => NativeMethods.ProcessIdToSessionId((uint)pid, out uint session) ? session : null;

    public static ProcessInfo? Describe(int pid)
    {
        using SafeProcessHandle h = Open(pid, Win32.ProcessQueryLimitedInformation);
        if (h.IsInvalid)
        {
            return null;
        }

        char* buf = stackalloc char[1024];
        uint size = 1024;
        ProcessMemoryCounters counters = default;
        long created = 0;
        long unused = 0;
        if (!NativeMethods.QueryFullProcessImageNameW(h, 0, buf, ref size)
            || !NativeMethods.GetProcessMemoryInfo(h, &counters, (uint)sizeof(ProcessMemoryCounters))
            || !NativeMethods.GetProcessTimes(h, &created, &unused, &unused, &unused))
        {
            return null;
        }

        // PROCESS_BASIC_INFORMATION 은 포인터 크기 칸 여섯 개이고 마지막이 부모 pid 입니다 (부모가 끝나도 남음). 못 읽으면 0.
        nuint* basic = stackalloc nuint[6];
        int parent = NativeMethods.NtQueryInformationProcess(h, Win32.ProcessBasicInformation, basic, (uint)(6 * sizeof(nuint)), out _) >= 0 ? (int)basic[5] : 0;
        return new ProcessInfo(new string(buf, 0, (int)size), (long)Math.Min(counters.WorkingSetSize, long.MaxValue), created, parent);
    }

    /// 작업 집합을 비웁니다 (페이지는 대기 목록으로 가고, 프로세스가 다시 만지면 소프트 폴트로 돌아옴). 생성 시각을 확인한 같은 핸들에서 비우기 직전과 직후의 작업 집합을 읽어 함께 돌려줍니다 (읽지 못하면 null).
    public static TrimOutcome Trim(int pid, long created)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetQuota, out SafeProcessHandle h, out ProcessWriteError error);
        using (h)
        {
            if (opened != WriteResult.Done)
            {
                return new TrimOutcome(opened, Error: error);
            }

            long? before = WorkingSetOf(h);
            bool succeeded = NativeMethods.EmptyWorkingSet(h, out int lastError);
            WriteResult result = ClassifyWin32Write(succeeded, lastError, out error);
            return result == WriteResult.Done && before is not null && WorkingSetOf(h) is { } after ? new TrimOutcome(result, before, after) : new TrimOutcome(result, Error: error);
        }
    }

    private static long? WorkingSetOf(SafeProcessHandle h)
    {
        ProcessMemoryCounters counters = default;
        return NativeMethods.GetProcessMemoryInfo(h, &counters, (uint)sizeof(ProcessMemoryCounters)) ? (long)Math.Min(counters.WorkingSetSize, long.MaxValue) : null;
    }

    /// 메모리 우선순위 (0~7, 보통 5).
    public static int? MemoryPriority(int pid)
    {
        using SafeProcessHandle h = Open(pid, Win32.ProcessQueryLimitedInformation);
        if (h.IsInvalid)
        {
            return null;
        }

        uint value = 0;
        return NativeMethods.GetProcessInformation(h, Win32.ProcessMemoryPriorityClass, (byte*)&value, sizeof(uint)) ? (int)value : null;
    }

    public static WriteResult SetMemoryPriority(int pid, long created, int priority) => SetMemoryPriority(pid, created, priority, out _);

    public static WriteResult SetMemoryPriority(int pid, long created, int priority, out ProcessWriteError error)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetInformation, out SafeProcessHandle h, out error);
        using (h)
        {
            uint value = (uint)priority;
            if (opened != WriteResult.Done)
            {
                return opened;
            }

            bool succeeded = NativeMethods.SetProcessInformation(h, Win32.ProcessMemoryPriorityClass, (byte*)&value, sizeof(uint), out int lastError);
            return ClassifyWin32Write(succeeded, lastError, out error);
        }
    }

    /// 프로세스 I/O 우선순위 (0~3, 보통 2).
    public static int? IoPriority(int pid)
    {
        using SafeProcessHandle h = Open(pid, Win32.ProcessQueryLimitedInformation);
        if (h.IsInvalid)
        {
            return null;
        }

        uint value = 0;
        return NativeMethods.NtQueryInformationProcess(h, Win32.ProcessIoPriorityClass, (nuint*)&value, sizeof(uint), out _) >= 0 ? (int)value : null;
    }

    public static WriteResult SetIoPriority(int pid, long created, int priority) => SetIoPriority(pid, created, priority, out _);

    public static WriteResult SetIoPriority(int pid, long created, int priority, out ProcessWriteError error)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetInformation, out SafeProcessHandle h, out error);
        using (h)
        {
            if (opened != WriteResult.Done)
            {
                return opened;
            }

            uint value = (uint)priority;
            return ClassifyNtStatusWrite(NativeMethods.NtSetInformationProcess(h, Win32.ProcessIoPriorityClass, &value, sizeof(uint)), out error);
        }
    }

    /// CPU 우선순위 등급 (GetPriorityClass 값 그대로, 못 읽으면 null).
    public static int? CpuPriorityClass(int pid)
    {
        using SafeProcessHandle h = Open(pid, Win32.ProcessQueryLimitedInformation);
        if (h.IsInvalid)
        {
            return null;
        }

        uint value = NativeMethods.GetPriorityClass(h);
        return value == 0 ? null : (int)value;
    }

    public static WriteResult SetCpuPriorityClass(int pid, long created, int priorityClass) => SetCpuPriorityClass(pid, created, priorityClass, out _);

    public static WriteResult SetCpuPriorityClass(int pid, long created, int priorityClass, out ProcessWriteError error)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetInformation, out SafeProcessHandle h, out error);
        using (h)
        {
            if (opened != WriteResult.Done)
            {
                return opened;
            }

            bool succeeded = NativeMethods.SetPriorityClass(h, (uint)priorityClass, out int lastError);
            return ClassifyWin32Write(succeeded, lastError, out error);
        }
    }

    /// 되돌리기: 쓰는 핸들에서 현재 값을 다시 읽어 서비스가 설정한 값 (메모리 우선순위는 IsServiceMemoryPriority) 일 때만 원래 값을 씁니다. 읽기와 쓰기 사이에 프로그램이 값을 바꾸는 틈은 남습니다 (같은 핸들의 두 호출 사이).
    public static WriteResult RestoreMemoryPriority(int pid, long created, int original) => RestoreMemoryPriority(pid, created, original, out _);

    public static WriteResult RestoreMemoryPriority(int pid, long created, int original, out ProcessWriteError error)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetInformation, out SafeProcessHandle h, out error);
        using (h)
        {
            if (opened != WriteResult.Done)
            {
                return opened;
            }

            uint value = 0;
            if (!NativeMethods.GetProcessInformation(h, Win32.ProcessMemoryPriorityClass, (byte*)&value, sizeof(uint)))
            {
                return WriteResult.Unreadable;
            }

            if (!IsServiceMemoryPriority((int)value))
            {
                return WriteResult.Changed;
            }

            value = (uint)original;
            bool succeeded = NativeMethods.SetProcessInformation(h, Win32.ProcessMemoryPriorityClass, (byte*)&value, sizeof(uint), out int lastError);
            return ClassifyWin32Write(succeeded, lastError, out error);
        }
    }

    /// 되돌리기 (I/O): 현재 값이 서비스가 설정한 낮음일 때만 원래 값을 씁니다.
    public static WriteResult RestoreIoPriority(int pid, long created, int original) => RestoreIoPriority(pid, created, original, out _);

    public static WriteResult RestoreIoPriority(int pid, long created, int original, out ProcessWriteError error)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetInformation, out SafeProcessHandle h, out error);
        using (h)
        {
            if (opened != WriteResult.Done)
            {
                return opened;
            }

            uint value = 0;
            if (NativeMethods.NtQueryInformationProcess(h, Win32.ProcessIoPriorityClass, (nuint*)&value, sizeof(uint), out _) < 0)
            {
                return WriteResult.Unreadable;
            }

            if (value != IoPriorityLow)
            {
                return WriteResult.Changed;
            }

            value = (uint)original;
            return ClassifyNtStatusWrite(NativeMethods.NtSetInformationProcess(h, Win32.ProcessIoPriorityClass, &value, sizeof(uint)), out error);
        }
    }

    /// 되돌리기 (CPU): 현재 등급이 서비스가 설정한 보통보다 낮음일 때만 원래 등급을 씁니다.
    public static WriteResult RestoreCpuPriorityClass(int pid, long created, int original) => RestoreCpuPriorityClass(pid, created, original, out _);

    public static WriteResult RestoreCpuPriorityClass(int pid, long created, int original, out ProcessWriteError error)
    {
        WriteResult opened = OpenSame(pid, created, Win32.ProcessSetInformation, out SafeProcessHandle h, out error);
        using (h)
        {
            if (opened != WriteResult.Done)
            {
                return opened;
            }

            uint current = NativeMethods.GetPriorityClass(h);
            if (current == 0)
            {
                return WriteResult.Unreadable;
            }

            if (current != CpuClassBelowNormal)
            {
                return WriteResult.Changed;
            }

            bool succeeded = NativeMethods.SetPriorityClass(h, (uint)original, out int lastError);
            return ClassifyWin32Write(succeeded, lastError, out error);
        }
    }

    private static SafeProcessHandle Open(int pid, uint access) => NativeMethods.OpenProcess(access, false, (uint)pid);

    internal static WriteResult ClassifyWin32Write(bool succeeded, int lastError, out ProcessWriteError error)
    {
        error = succeeded ? default : new ProcessWriteError(Win32Error: lastError);
        return succeeded ? WriteResult.Done : lastError == ErrorAccessDenied ? WriteResult.Denied : WriteResult.Failed;
    }

    internal static WriteResult ClassifyNtStatusWrite(int status, out ProcessWriteError error)
    {
        error = status >= 0 ? default : new ProcessWriteError(NtStatus: status);
        return status >= 0 ? WriteResult.Done : unchecked((uint)status) == StatusAccessDenied ? WriteResult.Denied : WriteResult.Failed;
    }

    // 쓰기용으로 열고 같은 핸들에서 생성 시각을 읽어 고른 때와 같은 프로세스인지 대조합니다. Done 이 아니면 핸들은 쓰지 않고 (호출자가 닫음): 열기 오류 5 는 접근 거부, 87 은 그 번호의 프로세스가 없음.
    private static WriteResult OpenSame(int pid, long created, uint access, out SafeProcessHandle h)
        => OpenSame(pid, created, access, out h, out _);

    private static WriteResult OpenSame(int pid, long created, uint access, out SafeProcessHandle h, out ProcessWriteError error)
    {
        error = default;
        h = Open(pid, access | Win32.ProcessQueryLimitedInformation);
        if (h.IsInvalid)
        {
            int lastError = Marshal.GetLastPInvokeError();
            error = new ProcessWriteError(Win32Error: lastError);
            return lastError switch
            {
                ErrorAccessDenied => WriteResult.Denied,
                ErrorInvalidParameter => WriteResult.Ended,
                _ => WriteResult.Failed,
            };
        }

        long now = 0;
        long unused = 0;
        if (!NativeMethods.GetProcessTimes(h, &now, &unused, &unused, &unused))
        {
            error = new ProcessWriteError(Win32Error: Marshal.GetLastPInvokeError());
            return WriteResult.Failed;
        }

        return now == created ? WriteResult.Done : WriteResult.Ended;
    }
}
