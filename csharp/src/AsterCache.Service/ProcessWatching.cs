using System.Diagnostics;
using System.Runtime.InteropServices;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 감시 대상 프로세스가 새로 시작됐다는 알림. Timestamp 는 감지 시각 (Stopwatch.GetTimestamp).
public sealed record ProcessStart(int Pid, string ExeName, long Timestamp, string? Route = null)
{
    public DateTimeOffset DetectedAt { get; init; } = DateTimeOffset.UtcNow;

    public long QueueTimestamp { get; init; }

    /// 디스패처 대기열에 넣을 때 대기 수를 늘린 게임 이름 (꺼낼 때 같은 이름을 내림).
    public string? QueuedGame { get; init; }
}

/// 프로세스 시작 감지. RunAsync 는 취소될 때까지 onStart 를 부르고, 취소되면 정상 반환합니다.
public interface IProcessWatcher
{
    Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken);
}

/// 프로세스 시작 폴링 (기본 감시기). 기본 경로는 PID 목록만 (K32EnumProcesses, 한 번에 약 0.05 ms) 받아 새 PID 의 이미지 이름만 조회합니다.
/// 전체 이름 스냅샷 (Toolhelp) 은 한 번에 약 10 ms 라 50 ms 간격이면 한 코어의 25% 였습니다. snapshot 을 주면 (테스트용) 그 스냅샷으로 비교합니다.
/// 처음 목록은 기준선이라 이미 실행 중이던 프로세스는 알리지 않습니다. 스냅샷 경로는 같은 PID 의 이름이 바뀌면 새 프로세스로 봅니다.
/// PID 경로의 한계: 두 주기 사이에 시작됐다가 끝난 프로세스와, 주기 사이에 재사용된 PID 는 보지 못합니다 (게임 시작 감지에는 영향 없음).
public sealed class PollingProcessWatcher : IProcessWatcher
{
    private readonly HashSet<string> _names;
    private readonly TimeSpan _interval;
    private readonly Func<IReadOnlyList<(int Pid, string Exe)>>? _snapshot;

    public PollingProcessWatcher(IEnumerable<string> exeNames, TimeSpan interval, Func<IReadOnlyList<(int Pid, string Exe)>>? snapshot = null)
    {
        _names = new HashSet<string>(exeNames, StringComparer.OrdinalIgnoreCase);
        _interval = interval;
        _snapshot = snapshot;
    }

    public async Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken)
    {
        if (_snapshot is null)
        {
            await RunPidsAsync(onStart, cancellationToken);
            return;
        }

        var known = new Dictionary<int, string>();
        bool first = true;
        using var timer = new PeriodicTimer(_interval);
        try
        {
            do
            {
                Dictionary<int, string> now = Diff(_snapshot(), known, first ? null : onStart);
                known = now;
                first = false;
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // 취소는 정상 종료
        }
    }

    private async Task RunPidsAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken)
    {
        var scanner = new PidScanner();
        scanner.Scan(null);
        Action<int> notify = pid => // 주기마다 새 대리자를 만들지 않게 루프 밖에서 한 번만 만듦
        {
            if (ProcessSnapshot.ImageName(pid) is { } exe && _names.Contains(exe))
            {
                onStart(new ProcessStart(pid, exe, Stopwatch.GetTimestamp(), "poll"));
            }
        };
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                scanner.Scan(notify);
            }
        }
        catch (OperationCanceledException)
        {
            // 취소는 정상 종료
        }
    }

    private Dictionary<int, string> Diff(IReadOnlyList<(int Pid, string Exe)> procs, Dictionary<int, string> known, Action<ProcessStart>? onStart)
    {
        var now = new Dictionary<int, string>(procs.Count);
        foreach ((int pid, string exe) in procs)
        {
            now[pid] = exe;
            if (onStart is not null && _names.Contains(exe) && !(known.TryGetValue(pid, out string? old) && string.Equals(old, exe, StringComparison.OrdinalIgnoreCase)))
            {
                onStart(new ProcessStart(pid, exe, Stopwatch.GetTimestamp(), "poll"));
            }
        }

        return now;
    }
}

/// PID 목록 폴링 한 주기의 상태: 버퍼와 두 집합을 주기마다 새로 만들지 않고 재사용합니다 (50 ms 주기마다의 할당과 GC 를 없애려고).
internal delegate int PidReader(ref uint[] ids);

internal sealed class PidScanner(PidReader? read = null)
{
    private readonly PidReader _read = read ?? ProcessSnapshot.PidsInto; // 테스트는 고정된 PID 목록을 주입
    private uint[] _ids = new uint[2048];
    private HashSet<int> _known = [];
    private HashSet<int> _now = [];

    /// 지금 PID 목록을 읽어 직전 목록에 없던 PID 마다 onNew 를 부릅니다. onNew 가 null 이면 기준선만 갱신합니다 (처음 목록은 알리지 않음).
    public void Scan(Action<int>? onNew)
    {
        int count = _read(ref _ids);
        _now.Clear();
        for (int i = 0; i < count; i++)
        {
            int pid = (int)_ids[i];
            _ = _now.Add(pid);
            if (onNew is not null && !_known.Contains(pid))
            {
                onNew(pid);
            }
        }

        (_known, _now) = (_now, _known);
    }
}

/// 실행 중인 프로세스 (PID, 이미지 이름). Toolhelp32 스냅샷.
public static unsafe partial class ProcessSnapshot
{
    private const uint SnapProcess = 2;

    private const int ErrorNoMoreFiles = 18;

    public static IReadOnlyList<(int Pid, string Exe)> Take() => TakeChecked(out _);

    /// Take 와 같되, 열거가 정상 끝 (더 없음) 이 아니라 중간에 실패했으면 complete 가 거짓입니다: 그때 목록에 없는 프로세스를 끝난 것으로 보면 안 됩니다.
    public static IReadOnlyList<(int Pid, string Exe)> TakeChecked(out bool complete)
    {
        nint snap = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snap == -1)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }

        var list = new List<(int, string)>(512);
        try
        {
            ProcessEntry e = default;
            e.Size = (uint)sizeof(ProcessEntry);
            for (bool ok = Process32FirstW(snap, &e); ok; ok = Process32NextW(snap, &e))
            {
                list.Add(((int)e.ProcessId, new string(e.ExeFile)));
            }

            complete = Marshal.GetLastPInvokeError() == ErrorNoMoreFiles;
        }
        finally
        {
            CloseHandle(snap);
        }

        return list;
    }

    private static readonly SharedProcessSnapshot Shared = new(Pids, Take, () => Environment.TickCount64);

    /// 한 번의 점검 안의 판정들이 나눠 쓰는 스냅샷: PID 목록이 그대로이고 1 초가 안 지났으면 직전 것을 돌려줍니다 (SharedProcessSnapshot).
    /// 게임 시작·종료를 알아채는 경로는 쓰지 말고 Take 로 항상 새로 찍습니다.
    public static IReadOnlyList<(int Pid, string Exe)> TakeShared() => Shared.Get();

    /// 실행 중인 PID 목록만 (이름 없음). 전체 스냅샷보다 200배 가볍습니다.
    public static IReadOnlyList<int> Pids()
    {
        uint[] ids = new uint[2048];
        int count = PidsInto(ref ids);
        return ids.Take(count).Select(x => (int)x).ToList();
    }

    /// Pids 와 같은 조회를 호출자가 준 버퍼에 받아 개수를 돌려줍니다 (꽉 차면 버퍼를 두 배로 키워 ids 에 되돌려 줌). 폴링 감시기가 주기마다 버퍼를 새로 만들지 않게 합니다.
    internal static int PidsInto(ref uint[] ids)
    {
        while (true)
        {
            uint needed;
            fixed (uint* p = ids)
            {
                if (!EnumProcesses(p, (uint)(ids.Length * sizeof(uint)), out needed))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                }
            }

            if (needed < ids.Length * sizeof(uint))
            {
                return (int)(needed / sizeof(uint));
            }

            ids = new uint[ids.Length * 2]; // 꽉 찼으면 더 있을 수 있음
        }
    }

    /// 프로세스 이미지의 파일 이름 (예: cmd.exe). 열 수 없거나 이미 끝났으면 null.
    public static string? ImageName(int pid) => ImagePath(pid) is { } full ? full[(full.LastIndexOf('\\') + 1)..] : null;

    /// 프로세스 이미지의 전체 경로. 열 수 없거나 이미 끝났으면 null.
    public static string? ImagePath(int pid)
    {
        nint h = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (h == 0)
        {
            return null;
        }

        try
        {
            char* buf = stackalloc char[1024];
            uint size = 1024;
            return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, (int)size) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// 프로세스가 시작 뒤 읽은 누적 바이트 (IO_COUNTERS.ReadTransferCount, 캐시 적중 포함). 열 수 없거나 끝났으면 null.
    public static long? ReadBytes(int pid)
    {
        nint h = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (h == 0)
        {
            return null;
        }

        try
        {
            return GetProcessIoCounters(h, out IoCounters c) ? (long)Math.Min(c.ReadTransferCount, long.MaxValue) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// 이름이 맞는 실행 중인 프로세스의 (PID, 읽은 누적 바이트). 읽지 못한 프로세스는 건너뜁니다.
    public static IReadOnlyList<(int Pid, long ReadBytes)> ReadCounters(IEnumerable<string> exeNames)
    {
        var names = new HashSet<string>(exeNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<(int, long)>();
        foreach ((int pid, string exe) in Take())
        {
            if (names.Contains(exe) && ReadBytes(pid) is { } bytes)
            {
                result.Add((pid, bytes));
            }
        }

        return result;
    }

    /// 프로세스별 시스템 I/O 표본에서 이름이 맞는 읽기 누계를 고릅니다. 실패하면 null이며 PID 를 열지 않습니다.
    public static IReadOnlyList<(int Pid, long ReadBytes)>? ReadCountersWithoutOpeningProcesses(IEnumerable<string> exeNames) =>
        UsageWithoutOpeningProcesses() is { } processes ? SelectReadCountersWithoutOpeningProcesses(processes, exeNames) : null;

    /// 프로세스별 시스템 I/O 표본 한 번 (이름·읽기 누계 포함). 실패하면 null이며 PID 를 열지 않습니다.
    public static IReadOnlyList<ProcessUsage>? UsageWithoutOpeningProcesses()
    {
        var processes = new List<ProcessUsage>();
        return ProcessFaults.Snapshot(processes) ? processes : null;
    }

    internal static IReadOnlyList<(int Pid, long ReadBytes)>? SelectReadCountersWithoutOpeningProcesses(
        IReadOnlyList<ProcessUsage> processes,
        IEnumerable<string> exeNames)
    {
        var names = new HashSet<string>(exeNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<(int, long)>();
        foreach (ProcessUsage process in processes)
        {
            if (names.Contains(process.Name))
            {
                if (process.ReadBytes < 0)
                {
                    return null;
                }

                result.Add((process.Pid, process.ReadBytes));
            }
        }

        return result;
    }

    /// 이름이 맞는 실행 중인 프로세스의 (PID, exe 이름, 읽은 누적 바이트).
    public static IReadOnlyList<(int Pid, string ExeName, long ReadBytes)> ReadCountersWithExeNames(IEnumerable<string> exeNames) =>
        SelectReadCountersWithExeNames(Take(), exeNames, ReadBytes);

    internal static IReadOnlyList<(int Pid, string ExeName, long ReadBytes)> SelectReadCountersWithExeNames(
        IReadOnlyList<(int Pid, string Exe)> processes, IEnumerable<string> exeNames, Func<int, long?> readBytes)
    {
        var names = new HashSet<string>(exeNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<(int, string, long)>();
        foreach ((int pid, string exe) in processes)
        {
            if (names.Contains(exe) && readBytes(pid) is { } bytes)
            {
                result.Add((pid, exe, bytes));
            }
        }

        return result;
    }

    public static bool IsRunning(IEnumerable<string> exeNames)
    {
        var names = new HashSet<string>(exeNames, StringComparer.OrdinalIgnoreCase);
        return TakeShared().Any(p => names.Contains(p.Exe));
    }

    /// 실행 중인 프로세스 이름 전체를 새 스냅샷 한 번으로 찍고, 목록이 끝까지 열거됐는지 함께 돌려줍니다 (열거가 중간에 실패했으면 목록에 없는 것을 없다고 볼 수 없음).
    public static (IReadOnlySet<string> Names, bool Complete) NamesChecked()
    {
        IReadOnlyList<(int Pid, string Exe)> list = TakeChecked(out bool complete);
        return (new HashSet<string>(list.Select(p => p.Exe), StringComparer.OrdinalIgnoreCase), complete);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        public fixed char ExeFile[260];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(nint snapshot, ProcessEntry* entry);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(nint snapshot, ProcessEntry* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(nint process, out IoCounters counters);

    [LibraryImport("kernel32.dll", EntryPoint = "K32EnumProcesses", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumProcesses(uint* processIds, uint cb, out uint bytesReturned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(nint process, uint flags, char* exeName, ref uint size);
}

/// 한 주기의 판정들이 나눠 쓰는 프로세스 표본 한 번 (ProcessSnapshot.UsageWithoutOpeningProcesses, 프로세스를 열지 않음): 이름 집합과 이름이 맞는 읽기 누계를 같은 표본에서 고릅니다.
internal sealed class ProcessSample(IReadOnlyList<ProcessUsage> processes)
{
    private IReadOnlySet<string>? _names;

    /// 표본에 든 프로세스 이미지 이름 (대소문자 무시). 표본은 끝까지 읽은 것이라 목록에 없으면 실행 중이 아닙니다.
    public IReadOnlySet<string> Names => _names ??= new HashSet<string>(processes.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

    public bool AnyRunning(IEnumerable<string> exeNames) => exeNames.Any(Names.Contains);

    public IReadOnlyList<(int Pid, long ReadBytes)>? ReadCounters(IEnumerable<string> exeNames) =>
        ProcessSnapshot.SelectReadCountersWithoutOpeningProcesses(processes, exeNames);
}
