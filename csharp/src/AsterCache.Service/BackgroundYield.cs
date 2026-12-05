using AsterCache.Core;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 이전 판이 낮춰 둔 프로세스 우선순위를 되돌릴 때 바깥 세계에 닿는 곳 전부. 시험은 가짜로 바꿉니다.
public sealed class BackgroundYieldEnv
{
    public required Func<IReadOnlyList<(int Pid, string Exe)>> Processes { get; init; }

    /// 프로세스 목록과 그 열거가 끝까지 갔는지 (끝까지 못 갔으면 목록에 없는 프로세스를 끝난 것으로 볼 수 없음). 기본값은 Processes 를 완전한 것으로 봄.
    public Func<(IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)>? ProcessesChecked { get; init; }

    /// 프로세스를 열지 않고 세션 id 를 묻습니다 (모르면 null).
    public required Func<int, uint?> SessionId { get; init; }

    /// 조회 권한만으로 경로·작업 집합·생성 시각을 읽습니다 (못 읽으면 null).
    public required Func<int, ProcessInfo?> Describe { get; init; }

    /// 메모리 우선순위 (읽지 못하면 null). 물려받은 자식을 찾을 때 현재 값을 읽는 데만 씁니다.
    public required Func<int, int?> MemoryPriority { get; init; }

    /// 프로세스 I/O 우선순위 (읽지 못하면 null). 기본값은 읽을 수 없음이라 I/O 쪽 자식은 찾지 않습니다.
    public Func<int, int?> IoPriority { get; init; } = _ => null;

    /// 프로세스 CPU 우선순위 등급 (GetPriorityClass 값, 읽지 못하면 null). 기본값은 읽을 수 없음이라 CPU 쪽 자식은 찾지 않습니다.
    public Func<int, int?> CpuClass { get; init; } = _ => null;

    /// 되돌리기: 쓰는 핸들에서 현재 값을 다시 읽어 서비스가 설정한 값일 때만 원래 값을 씁니다 (그 밖에는 Changed·Unreadable 로 쓰지 않음). 생성 시각은 낮춘 때 기록해 둔 값으로, 같은 프로세스일 때만 씁니다.
    public required Func<int, long, int, WriteResult> RestoreMemoryPriority { get; init; }

    public Func<int, long, int, ProcessWriteOutcome>? RestoreMemoryPriorityDetailed { get; init; }

    public Func<int, long, int, WriteResult> RestoreIoPriority { get; init; } = (_, _, _) => WriteResult.Failed;

    public Func<int, long, int, ProcessWriteOutcome>? RestoreIoPriorityDetailed { get; init; }

    public Func<int, long, int, WriteResult> RestoreCpuClass { get; init; } = (_, _, _) => WriteResult.Failed;

    public Func<int, long, int, ProcessWriteOutcome>? RestoreCpuClassDetailed { get; init; }

    /// 모든 프로세스의 부모 번호·생성 시각 표본 (프로세스를 열지 않는 조회, 못 읽으면 false). 기본값은 조회 불가라 낮춘 부모를 확인하지 못해 물려받은 자식을 찾지 않습니다.
    public Func<List<ProcessUsage>, bool> Usage { get; init; } = _ => false;

    /// 시스템이 부팅한 시각. 복구가 재부팅 앞에 적힌 항목의 프로세스 번호를 부모로 쓰지 않게 합니다 (기본값은 아주 옛날: 재부팅하지 않은 것으로 봄).
    public Func<DateTimeOffset> BootTime { get; init; } = () => DateTimeOffset.UnixEpoch;

    /// 상태 파일 본문 (없으면 null)과 쓰기·지우기. 쓰기 실패는 IOException 등으로 알립니다.
    public Func<string?> ReadState { get; init; } = () => null;

    public Action<string> WriteState { get; init; } = _ => { };

    public Action DeleteState { get; init; } = () => { };

    /// 런처 탐색이 이미 메모리에 갖고 있는 게임 설치 폴더 (디스크를 새로 훑지 않음, 자동 모드가 꺼져 있으면 빈 목록).
    public Func<IReadOnlyList<string>> KnownGameFolders { get; init; } = () => [];

    public string WindowsDir { get; init; } = string.Empty;

    public int SelfPid { get; init; } = -1;

    public static BackgroundYieldEnv Create(string stateFile, Func<IReadOnlyList<string>>? knownGameFolders = null) => new()
    {
        Processes = ProcessSnapshot.Take,
        ProcessesChecked = () => (ProcessSnapshot.TakeChecked(out bool complete), complete),
        SessionId = ProcessMemory.SessionId,
        Describe = ProcessMemory.Describe,
        MemoryPriority = ProcessMemory.MemoryPriority,
        IoPriority = ProcessMemory.IoPriority,
        CpuClass = ProcessMemory.CpuPriorityClass,
        RestoreMemoryPriority = ProcessMemory.RestoreMemoryPriority,
        RestoreMemoryPriorityDetailed = (pid, created, original) =>
        {
            WriteResult result = ProcessMemory.RestoreMemoryPriority(pid, created, original, out ProcessWriteError error);
            return new ProcessWriteOutcome(result, error);
        },
        RestoreIoPriority = ProcessMemory.RestoreIoPriority,
        RestoreIoPriorityDetailed = (pid, created, original) =>
        {
            WriteResult result = ProcessMemory.RestoreIoPriority(pid, created, original, out ProcessWriteError error);
            return new ProcessWriteOutcome(result, error);
        },
        RestoreCpuClass = ProcessMemory.RestoreCpuPriorityClass,
        RestoreCpuClassDetailed = (pid, created, original) =>
        {
            WriteResult result = ProcessMemory.RestoreCpuPriorityClass(pid, created, original, out ProcessWriteError error);
            return new ProcessWriteOutcome(result, error);
        },
        Usage = ProcessFaults.Snapshot,
        KnownGameFolders = knownGameFolders ?? (() => []),
        WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        SelfPid = Environment.ProcessId,
        BootTime = () => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64),
        ReadState = () => File.Exists(stateFile) ? File.ReadAllText(stateFile) : null,
        WriteState = text =>
        {
            string tmp = stateFile + ".tmp";
            DurableFile.WriteAllBytes(tmp, PyJson.Utf8.GetBytes(text));
            File.Move(tmp, stateFile, true);
        },
        DeleteState = () => File.Delete(stateFile),
    };
}

/// 이전 판 서비스가 낮춰 두고 비정상 종료한 프로세스 우선순위 (메모리·I/O·CPU) 를 서비스 시작 때 한 번 되돌립니다 (Recover). 새로 낮추지는 않습니다.
/// 되돌릴 기록은 상태 파일 (background_yield.json) 에 있고, 같은 프로세스 (pid 와 생성 시각이 같음) 이며 현재 값이 서비스가 설정한 값일 때만 원래 값을 씁니다. 되돌리지 못한 항목은 파일에 남겨 다음 시작이 다시 시도합니다.
/// 낮춘 프로세스가 띄운 자식은 낮은 값을 물려받으므로 부모의 기록을 근거로 함께 찾아 되돌립니다.
/// 게임·런처·안티치트·세션 0 프로세스는 이름·세션 단계에서 걸러 어떤 권한으로도 열지 않습니다 (BackgroundProcessRules).
public sealed partial class BackgroundYield(Func<AsterSettings> settings, BackgroundYieldEnv env, ILog log)
{
    internal const int NotLowered = -1; // 그쪽 우선순위는 낮추지 않았음 (되돌릴 것 없음)

    private ProcessWriteOutcome RestoreMemory(int pid, long created, int value) => env.RestoreMemoryPriorityDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.RestoreMemoryPriority(pid, created, value));

    private ProcessWriteOutcome RestoreIo(int pid, long created, int value) => env.RestoreIoPriorityDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.RestoreIoPriority(pid, created, value));

    private ProcessWriteOutcome RestoreCpu(int pid, long created, int value) => env.RestoreCpuClassDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.RestoreCpuClass(pid, created, value));

    private readonly object _lock = new(); // 상태는 모두 이 락 아래
    private readonly Dictionary<int, YieldTarget> _targets = []; // 자식을 찾을 때 고른 프로세스 (경로 검사까지 통과한 것)
    private readonly Dictionary<int, LoweredProcess> _lowered = []; // 낮춘 프로세스와 원래 값 (되돌리기에 실패한 것도 남아 다음 시작이 다시 시도)
}

/// 세션 대상 프로세스: pid 는 재사용되므로 생성 시각 (FILETIME) 과 함께 같은 프로세스인지 봅니다. 이름과 경로는 규칙을 다시 돌릴 때 프로세스를 다시 열지 않으려고 기억합니다.
/// InheritOnly 는 경로가 Windows 폴더 규칙에만 걸린 프로세스입니다 (다른 제외 사유는 없음): 새로 낮추지 않고, 낮춘 부모에게 물려받은 값만 되돌릴 수 있게 후보로 둡니다.
internal readonly record struct YieldTarget(int Pid, string Exe, string Path, long Created, long WorkingSetBytes, int Parent = 0, bool InheritOnly = false);

/// 메모리·I/O·CPU 우선순위를 낮춘 프로세스와 원래 값 (Priority 는 메모리, Io 는 I/O, Cpu 는 CPU 등급이고 그쪽을 낮추지 않았으면 NotLowered. Cpu 는 보통 등급에서만 낮추므로 NotLowered 가 아니면 항상 보통). 상태 파일에서 읽은 옛 항목은 이름이 없을 수 있고 Io 도 없으며, 경로는 파일에 적지 않습니다.
/// LoweredAt (FILETIME) 은 낮춘 시각이고 이보다 늦게 만들어진 자식은 낮은 값을 물려받습니다. 물려받은 항목 (Inherited) 은 만든 시각이 곧 낮춰진 시각입니다.
/// Applied 는 메모리 우선순위로 지금 설정해 둔 값 (매우 낮음 1 또는 쓰고 있는 프로세스의 보통보다 낮음 4) 입니다: 상태 파일에는 1 이 아닐 때만 적고 (되돌릴 값은 Priority 뿐), 적지 않은 옛 항목은 1 로 봅니다. 되돌릴 때와 물려받은 자식을 찾을 때는 이 값 하나가 아니라 서비스가 쓰는 두 값 (1, 4) 중 하나인지로 판정합니다 (전환 도중 기록이 어긋나도 놓치지 않게).
/// 둘 다 상태 파일에 (lowered_at, inherited) 적고 읽지만, 옛 형식 파일이거나 재부팅 앞에 적힌 항목은 낮춘 시각을 알 수 없음 (MaxValue) 이고, 그 항목의 자식은 물려받은 것으로 보지 않습니다.
internal readonly record struct LoweredProcess(int Pid, string? Exe, string? Path, long Created, int Priority, long LoweredAt = long.MaxValue, bool Inherited = false, int Io = BackgroundYield.NotLowered, int Cpu = BackgroundYield.NotLowered, int Applied = ProcessMemory.PriorityVeryLow);
