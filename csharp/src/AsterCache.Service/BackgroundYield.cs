using System.Diagnostics;
using AsterCache.Core;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 배경 메모리 양보가 바깥 세계에 닿는 곳 전부. 시험은 가짜로 바꿉니다.
public sealed class BackgroundYieldEnv
{
    public required Func<IReadOnlyList<(int Pid, string Exe)>> Processes { get; init; }

    /// 프로세스 목록과 그 열거가 끝까지 갔는지 (끝까지 못 갔으면 목록에 없는 프로세스를 끝난 것으로 볼 수 없음). 되돌리기 경로만 씁니다. 기본값은 Processes 를 완전한 것으로 봄.
    public Func<(IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)>? ProcessesChecked { get; init; }

    /// 실행 중인 프로세스 번호만 (프로세스를 열지 않는 가벼운 열거) 을 받은 집합을 비우고 채웁니다: 점검마다 배열·목록을 새로 만들지 않게. 빠른 경로가 새 프로세스를 알아채는 데만 씁니다. 기본값은 비워 둠이라 빠른 경로는 아무것도 하지 않습니다.
    public Action<HashSet<int>> ProcessIds { get; init; } = _ => { };

    /// 프로세스를 열지 않고 세션 id 를 묻습니다 (모르면 null).
    public required Func<int, uint?> SessionId { get; init; }

    /// 조회 권한만으로 경로·작업 집합·생성 시각을 읽습니다 (못 읽으면 null).
    public required Func<int, ProcessInfo?> Describe { get; init; }

    /// 쓰는 함수는 모두 고른 때 읽어 둔 생성 시각을 받아 (같은 프로세스일 때만 쓰고) 결과를 돌려줍니다.
    public required Func<int, long, TrimOutcome> Trim { get; init; }

    public required Func<int, int?> MemoryPriority { get; init; }

    public required Func<int, long, int, WriteResult> SetMemoryPriority { get; init; }

    public Func<int, long, int, ProcessWriteOutcome>? SetMemoryPriorityDetailed { get; init; }

    /// 프로세스 I/O 우선순위 (읽지 못하면 null). 기본값은 읽을 수 없음이라 I/O 쪽은 아무것도 하지 않습니다.
    public Func<int, int?> IoPriority { get; init; } = _ => null;

    public Func<int, long, int, WriteResult> SetIoPriority { get; init; } = (_, _, _) => WriteResult.Failed;

    public Func<int, long, int, ProcessWriteOutcome>? SetIoPriorityDetailed { get; init; }

    /// 프로세스 CPU 우선순위 등급 (GetPriorityClass 값, 읽지 못하면 null). 기본값은 읽을 수 없음이라 CPU 쪽은 아무것도 하지 않습니다.
    public Func<int, int?> CpuClass { get; init; } = _ => null;

    public Func<int, long, int, WriteResult> SetCpuClass { get; init; } = (_, _, _) => WriteResult.Failed;

    public Func<int, long, int, ProcessWriteOutcome>? SetCpuClassDetailed { get; init; }

    /// 되돌리기: 쓰는 핸들에서 현재 값을 다시 읽어 서비스가 설정한 값일 때만 원래 값을 씁니다 (그 밖에는 Changed·Unreadable 로 쓰지 않음).
    public required Func<int, long, int, WriteResult> RestoreMemoryPriority { get; init; }

    public Func<int, long, int, ProcessWriteOutcome>? RestoreMemoryPriorityDetailed { get; init; }

    public Func<int, long, int, WriteResult> RestoreIoPriority { get; init; } = (_, _, _) => WriteResult.Failed;

    public Func<int, long, int, ProcessWriteOutcome>? RestoreIoPriorityDetailed { get; init; }

    public Func<int, long, int, WriteResult> RestoreCpuClass { get; init; } = (_, _, _) => WriteResult.Failed;

    public Func<int, long, int, ProcessWriteOutcome>? RestoreCpuClassDetailed { get; init; }

    public required Func<long> AvailableMib { get; init; }

    /// 대기 목록 조회 (프로세스를 열지 않는 시스템 전체 통계, 못 읽으면 null). 기본값은 조회 불가.
    public Func<MemoryLists?> Lists { get; init; } = () => null;

    /// 물리 RAM (바이트, 모르면 0). 비우고 난 뒤 남길 가용 메모리 하한을 계산합니다.
    public Func<long> PhysicalBytes { get; init; } = () => 0;

    /// 모든 프로세스의 CPU 시간·읽기/쓰기 바이트 누계 (프로세스를 열지 않는 조회, 못 읽으면 false). 기본값은 조회 불가라 쓰고 있는 프로세스를 가릴 수 없어 아무것도 비우거나 메모리 우선순위를 낮추지 않습니다.
    public Func<List<ProcessUsage>, bool> Usage { get; init; } = _ => false;

    /// 위와 같고 스레드 목록도 훑어 실시간 스레드가 있는 프로세스를 표시한 표본 (CPU 설정이 켜진 틱에서만 부름). 기본값은 없음: 그러면 Usage 를 쓰고 실시간 판정은 하지 않습니다.
    public Func<List<ProcessUsage>, bool>? UsageRealtime { get; init; }

    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// 시스템이 부팅한 시각. 복구가 재부팅 앞에 적힌 항목의 프로세스 번호를 부모로 쓰지 않게 합니다 (기본값은 아주 옛날: 재부팅하지 않은 것으로 봄).
    /// 단조 시계 (재부팅·시계 조정에 영향받지 않음, 벽시계 아님): 쓰고 있는 프로세스 표본의 간격을 잴 때만 씁니다.
    public Func<TimeSpan> Monotonic { get; init; } = () => Stopwatch.GetElapsedTime(0);

    public Func<DateTimeOffset> BootTime { get; init; } = () => DateTimeOffset.UnixEpoch;

    /// 가용 메모리가 가라앉기를 기다리는 대기 (취소되면 일찍 돌아옴).
    public Action<TimeSpan, CancellationToken> Delay { get; init; } = (t, ct) => ct.WaitHandle.WaitOne(t);

    /// 상태 파일 본문 (없으면 null)과 쓰기·지우기. 쓰기 실패는 IOException 등으로 알립니다.
    public Func<string?> ReadState { get; init; } = () => null;

    public Action<string> WriteState { get; init; } = _ => { };

    /// 디스크 쓰기 캐시를 비우지 않는 쓰기 (없으면 WriteState 를 씀): 빠른 경로가 일으키는 잦은 쓰기에만 씁니다.
    /// 서비스가 죽어도 운영체제가 살아 있으면 캐시의 내용은 디스크에 내려가고, 전원이 끊기면 재부팅되어 낮춘 우선순위 자체가 사라져 복구할 것이 없으므로 복구에는 지장이 없습니다.
    public Action<string>? WriteStateCached { get; init; }

    public Action DeleteState { get; init; } = () => { };

    /// 런처 탐색이 이미 메모리에 갖고 있는 게임 설치 폴더 (디스크를 새로 훑지 않음, 자동 모드가 꺼져 있으면 빈 목록).
    public Func<IReadOnlyList<string>> KnownGameFolders { get; init; } = () => [];

    public string WindowsDir { get; init; } = string.Empty;

    public int SelfPid { get; init; } = -1;

    // 번호 읽기 버퍼를 호출 사이에 재사용 (빠른 경로는 락 안에서 한 스레드가 부름)
    private static Action<HashSet<int>> ProcessIdReader()
    {
        uint[] buffer = new uint[2048];
        return ids =>
        {
            int count = ProcessSnapshot.PidsInto(ref buffer);
            ids.Clear();
            for (int i = 0; i < count; i++)
            {
                _ = ids.Add((int)buffer[i]);
            }
        };
    }

    public static BackgroundYieldEnv Create(string stateFile, Func<IReadOnlyList<string>>? knownGameFolders = null) => new()
    {
        Processes = ProcessSnapshot.Take,
        ProcessesChecked = () => (ProcessSnapshot.TakeChecked(out bool complete), complete),
        ProcessIds = ProcessIdReader(),
        SessionId = ProcessMemory.SessionId,
        Describe = ProcessMemory.Describe,
        Trim = ProcessMemory.Trim,
        MemoryPriority = ProcessMemory.MemoryPriority,
        SetMemoryPriority = ProcessMemory.SetMemoryPriority,
        SetMemoryPriorityDetailed = (pid, created, priority) =>
        {
            WriteResult result = ProcessMemory.SetMemoryPriority(pid, created, priority, out ProcessWriteError error);
            return new ProcessWriteOutcome(result, error);
        },
        IoPriority = ProcessMemory.IoPriority,
        SetIoPriority = ProcessMemory.SetIoPriority,
        SetIoPriorityDetailed = (pid, created, priority) =>
        {
            WriteResult result = ProcessMemory.SetIoPriority(pid, created, priority, out ProcessWriteError error);
            return new ProcessWriteOutcome(result, error);
        },
        CpuClass = ProcessMemory.CpuPriorityClass,
        SetCpuClass = ProcessMemory.SetCpuPriorityClass,
        SetCpuClassDetailed = (pid, created, priority) =>
        {
            WriteResult result = ProcessMemory.SetCpuPriorityClass(pid, created, priority, out ProcessWriteError error);
            return new ProcessWriteOutcome(result, error);
        },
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
        AvailableMib = SystemMemory.AvailableMib,
        Lists = MemoryListInfo.Query,
        PhysicalBytes = SystemMemory.TotalBytes,
        Usage = ProcessFaults.Snapshot,
        UsageRealtime = list => ProcessFaults.Snapshot(list, realtimeThreads: true),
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
        WriteStateCached = text =>
        {
            string tmp = stateFile + ".tmp";
            DurableFile.WriteAllBytesCached(tmp, PyJson.Utf8.GetBytes(text));
            File.Move(tmp, stateFile, true);
        },
        DeleteState = () => File.Delete(stateFile),
    };
}

/// 등록 게임의 실행 파일이 실제로 떠 있는 동안 (런처·트리거 프로그램만 떠 있을 때는 아님) 게임과 무관한 배경 프로세스가 메모리를 양보하게 합니다 (설정 memory.background_yield).
/// 쓰고 있는 프로세스 (최근 구간에 CPU 나 I/O 를 쓴 프로세스, UsageWindow) 는 비우지도 메모리 우선순위를 낮추지도 않습니다. 쉬는 것으로 확인된 프로세스만 아래 일을 합니다.
/// 비우기: 가용 메모리에서 게임이 앞으로 가져갈 것으로 보이는 양을 뺀 값이 하한보다 모자랄 때만, 모자라는 만큼만 (큰 프로세스부터) 작업 집합을 비워 그 메모리가 예열 캐시보다 먼저 재사용되게 합니다. 세션 중 다시 비우기도 같은 조건과 캐시가 실제로 재사용될 때만 합니다. 우선순위 낮추기: 세션 동안 메모리 우선순위를 매우 낮음으로 내려 그들의 읽기가 캐시를 밀어내지 못하게 하고, 세션이 끝나면 되돌립니다.
/// I/O 우선순위 낮추기 (설정 memory.background_io_priority): 같은 대상의 디스크 I/O 우선순위를 보통에서 낮음으로 내려 게임의 읽기가 밀리지 않게 하고, 같은 기록·같은 경로로 되돌립니다 (쓰고 있는 프로세스도 낮춤: 게임 디스크 경합에서 실측된 효과).
/// CPU 우선순위 낮추기 (설정 memory.background_cpu_priority, 기본 꺼짐): 같은 대상 가운데 CPU 우선순위 등급이 보통인 것만 보통보다 낮음으로 내려 게임 스레드와 같은 우선순위로 경합하지 않게 하고, 같은 기록·같은 경로로 되돌립니다 (되돌릴 때 등급이 보통보다 낮음이 아니면 그 사이 누가 바꾼 것이라 건드리지 않음).
/// 다른 프로세스에 하는 일은 이 네 가지뿐이며, 게임·런처·안티치트·세션 0 프로세스는 이름·세션 단계에서 걸러 어떤 권한으로도 열지 않습니다 (BackgroundProcessRules).
public sealed partial class BackgroundYield(Func<AsterSettings> settings, BackgroundYieldEnv env, ILog log)
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan IdleEnd = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaintainEvery = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RetrimEvery = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan EarlyRetrimWindow = TimeSpan.FromMinutes(5); // 세션 시작 (Begin) 뒤 이 동안은 다시 비우기를 2분 유지 말고 30초 틱마다도 판단함 (Begin 이 다시 돌면 이 구간도 그때부터 다시 셈)
    public static readonly TimeSpan EarlyRetrimEvery = TimeSpan.FromSeconds(28); // 그 구간의 마지막 비우기 뒤 최소 간격: 30초 틱이 몇 ms 일찍 와도 한 틱을 건너뛰지 않게 2초 여유
    public static readonly TimeSpan SettleStep = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan SettleMax = TimeSpan.FromSeconds(3);
    public const long TrimMinBytes = 32L << 20;
    public const long HeadroomFloorBytes = 4096L << 20; // 게임이 가져간 뒤에도 가용 메모리가 이만큼 (물리 RAM/4 와 큰 쪽) 남으면 비우지 않음
    public const long DefaultGameMib = 8192; // 플레이 기록이 없는 게임이 가져갈 양의 추정 (기록이 쌓이면 그 몫을 씀): 하한과 같은 크기로 둔 값이며 실측 근거는 없음
    public const long RetrimCacheBytes = 512L << 20; // 유지 주기 사이에 캐시 (우선순위 5~7) 가 이만큼 재사용돼야 다시 비움
    public const long SettleCalmMib = 64;
    public const int RetrimGrowthFactor = 2; // 같은 프로세스를 다시 비우려면 작업 집합이 직전에 비운 뒤 값의 이 배수 이상이고
    public const long RetrimGrowthMinBytes = 256L << 20; // 이만큼 이상 늘어야 함 (그보다 덜 늘었으면 비워도 얻을 것이 적고 그 프로그램만 계속 작업 집합을 빼앗김)
    public static readonly TimeSpan RestoreRetryEvery = TimeSpan.FromSeconds(30); // 세션이 끝난 뒤 못 되돌린 항목의 재시도 간격 (30초 틱마다 한 번)
    public static readonly TimeSpan RestoreRetryMax = TimeSpan.FromMinutes(10); // 재시도 기간 상한
    public const int RestoreRetryTries = 10; // 재시도 횟수 상한 (둘 중 먼저 닿는 쪽에서 멈추고, 남은 항목은 상태 파일에 두어 다음 시작의 복구가 다시 시도)
    public const long TrimSessionLimitDivisor = 2; // 한 세션에서 비운 대상의 비우기 전 작업 집합 합계가 물리 메모리의 이 몫 (1/2) 에 닿으면 그 세션에서는 더 비우지 않음 (설정 아님)
    public const int TrimMaxPerTarget = 3; // 한 대상은 한 세션 (플레이) 에 이만큼까지만 비움 (되풀이 페이지 폴트와 페이지 파일 쓰기의 상한)
    internal const int NotLowered = -1; // 그쪽 우선순위는 낮추지 않았음 (되돌릴 것 없음)

    private ProcessWriteOutcome SetMemory(int pid, long created, int value) => env.SetMemoryPriorityDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.SetMemoryPriority(pid, created, value));

    private ProcessWriteOutcome SetIo(int pid, long created, int value) => env.SetIoPriorityDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.SetIoPriority(pid, created, value));

    private ProcessWriteOutcome SetCpu(int pid, long created, int value) => env.SetCpuClassDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.SetCpuClass(pid, created, value));

    private ProcessWriteOutcome RestoreMemory(int pid, long created, int value) => env.RestoreMemoryPriorityDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.RestoreMemoryPriority(pid, created, value));

    private ProcessWriteOutcome RestoreIo(int pid, long created, int value) => env.RestoreIoPriorityDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.RestoreIoPriority(pid, created, value));

    private ProcessWriteOutcome RestoreCpu(int pid, long created, int value) => env.RestoreCpuClassDetailed?.Invoke(pid, created, value) ?? new ProcessWriteOutcome(env.RestoreCpuClass(pid, created, value));

    private readonly object _lock = new(); // 상태는 모두 이 락 아래 (Begin 의 가용 메모리 대기만 락 밖)
    private readonly Dictionary<int, YieldTarget> _targets = []; // 이번 세션의 대상 (경로 검사까지 통과한 프로세스)
    private readonly Dictionary<int, LoweredProcess> _lowered = []; // 메모리·I/O 우선순위를 낮춘 프로세스와 원래 값 (되돌리기에 실패한 것도 남아 다음에 다시 시도)
    private readonly HashSet<int> _skipped = []; // 경로 검사에서 빠졌거나 못 연 pid: 유지 때 다시 열지 않음
    private bool _active;
    private bool _shutdown;
    private (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)? _tickList; // 이번 점검 (틱) 에서 한 번 확인한 프로세스 목록과 그 열거가 끝까지 갔는지: 되돌리기·정리가 같은 결과를 함께 씀, 점검이 시작될 때 비움
    private HashSet<(int Pid, long Created)> _carried = []; // 세션이 열릴 때 이미 낮춘 기록에 남아 있던 항목 (이전 세션이 못 되돌려 재시도 중이던 것): 세션 중 정리·추가 적용에서 빼고 되돌리기 경로만 다룸, 세션이 끝나면 비움
    private bool _recoverFailed; // 서비스 시작의 복구가 예외로 끝나 직전 실행의 기록을 확보하지 못했음 (서비스 재시작 경로는 이때 시작하지 않음)
    private DateTimeOffset? _lastBegin;
    private DateTimeOffset _sessionOpenedAt; // 활성 세션이 처음 열린 시각 (세션 중 다시 시작해도 유지): 세션 중에 생긴 프로세스를 가리는 기준
    private DateTimeOffset _lastActivity;
    private DateTimeOffset _lastMaintain;
    private DateTimeOffset _lastTrim; // 마지막 비우기 (비우지 않았다면 세션 시작)
    private long? _lastRepurposed; // 직전 조회의 캐시 재사용 누계 (조회가 안 됐으면 null)
    private DateTimeOffset _lastEarlyTrim; // 30초 점검이 마지막으로 비우기를 시도한 시각 (_lastTrim 은 시작과 2분 유지만 갱신: 2분 유지의 간격 판정이 30초 점검 때문에 달라지지 않게)
    private long? _earlyRepurposed; // 30초 점검의 캐시 재사용 기준점 (시작, 30초 점검·2분 유지가 비우기를 시도한 때만 새로 잡음: 메모리가 충분해 비우지 않은 점검은 재사용량을 소진하지 않음)
    private DateTimeOffset _earlyAt; // 위 기준점을 잡은 시각 (30초 점검의 로그가 비교 구간을 적는 데만 씀)
    private bool _beginTrimmed; // 마지막 세션 시작이 비웠는지
    private bool _listsWarned;
    private bool _ioReleaseDone; // 세션 중 I/O 설정만 끈 뒤 되돌리기를 이미 한 번 시도함 (실패한 것은 세션 끝에 맡기고 틱마다 되풀이하지 않음)
    private bool _cpuReleaseDone; // 위와 같음 (CPU 쪽)
    private bool _cpuApplied; // 게임이 실행 중인 채로 대상의 CPU 등급을 이미 낮췄음 (트리거로 시작한 세션은 게임이 뜬 뒤에 한 번 낮춤)
    private readonly Dictionary<int, TrimMemo> _trimMemo = []; // 비운 대상의 비우기 전·직후 작업 집합과 비운 횟수 (대상별 되참 판정과 횟수 상한), 세션이 끝나면 지움
    private readonly UsageWindow _usage = new(); // 최근 구간의 프로세스별 CPU·I/O 표본: 게임이 없을 때도 틱마다 쌓음 (세션과 무관)
    private readonly List<ProcessUsage> _usageBuffer = [];
    private long _startAvailableMib; // 마지막 세션 시작 때의 가용 메모리 (그 뒤 줄어든 만큼은 게임이 이미 가져간 것으로 봄)
    private long _trimmedTotal; // 이 세션에서 비운 대상의 비우기 전 작업 집합 합계 (세션 누적 상한), 세션이 끝나면 지움
    private string? _lastTrimSkip; // 마지막으로 로그에 남긴 "비우지 않음" 사유의 종류: 같은 사유의 줄은 되풀이하지 않음
    private int _restoreTries; // 세션이 끝난 뒤 남은 항목을 다시 되돌려 본 횟수
    private TimeSpan _restoreFirst; // 그 재시도를 시작한 (세션이 끝난) 단조 시각: 기한은 벽시계 조정에 흔들리지 않게 단조 시계로 잼
    private TimeSpan _restoreNext; // 다음 재시도의 단조 시각
    private HashSet<int> _childRetry = []; // 세션이 끝날 때 (또는 시작 복구에서) 세션·설명을 읽지 못해 낮춘 부모의 자식인지 가리지 못한 프로세스 번호: 재시도가 자식을 다시 찾음
    private readonly Dictionary<int, LoweredProcess> _pendingParents = []; // 그 재시도가 부모로 쓸, 되돌리기 전의 낮춘 프로세스 기록 (메모리에만 두고 상태 파일에는 쓰지 않음)

    /// 게임이 실행 뒤 잡는 메모리 (플레이 기록의 최근 중앙값, 기록이 없거나 연결되지 않았으면 null).
    public Func<string, (long Mib, int Plays)?>? Footprint { get; set; }

    private bool Enabled => settings().Memory.BackgroundYield;

    private bool IoEnabled => Enabled && settings().Memory.BackgroundIoPriority;

    private bool CpuEnabled => Enabled && settings().Memory.BackgroundCpuPriority;

    // 등록 게임의 실행 파일이 지금 떠 있는지 (CPU 등급은 이때만 낮춤: 낮춘 프로세스가 띄운 게임은 낮은 등급을 물려받는데 게임 프로세스는 고칠 수 없기 때문).
    private bool GameRunning(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        var names = new HashSet<string>(processes.Select(p => p.Exe), StringComparer.OrdinalIgnoreCase);
        return settings().Games.Any(g => g.ExeNames.Any(names.Contains));
    }

    // 떠 있는 등록 게임이 앞으로 가져갈 것으로 보이는 메모리 (MiB): 게임마다 플레이 기록의 몫, 기록이 없으면 기본 추정. 여러 게임이 떠 있으면 가장 큰 쪽.
    // 같은 게임의 실행 파일들이 지금 쓰는 작업 집합 (MiB, 프로세스를 열지 않는 틱 표본 _usageBuffer 에서 읽음, 못 읽었으면 0) 도 함께 돌려줍니다: 이미 가져간 만큼은 앞으로 필요한 양이 아님.
    private (long Expected, long InUse) GameMib(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        (long Expected, long InUse) best = (-1, 0);
        foreach (GameSettings g in settings().Games)
        {
            HashSet<int> pids = [.. processes.Where(p => g.ExeNames.Contains(p.Exe, StringComparer.OrdinalIgnoreCase)).Select(p => p.Pid)];
            if (pids.Count == 0)
            {
                continue;
            }

            long expected = Footprint?.Invoke(g.Name)?.Mib ?? DefaultGameMib;
            if (expected > best.Expected)
            {
                best = (expected, _usageBuffer.Where(u => pids.Contains(u.Pid)).Sum(u => u.WorkingSetBytes) >> 20);
            }
        }

        return best.Expected < 0 ? (DefaultGameMib, 0) : best;
    }

    // 지금 비워서 만들어야 하는 양 (바이트)과 로그용 값: 가용 메모리에서 게임이 앞으로 가져갈 양 (예상 - 이미 가져간 양) 을 뺀 값이 하한보다 모자란 만큼. 이미 가져간 양은 세션 시작 뒤 줄어든 가용과 게임 프로세스의 지금 작업 집합 가운데 큰 쪽 (게임이 뜬 뒤 세션이 시작되면 앞의 값은 0).
    private (long Need, long ExpectedMib, long FloorMib) Shortfall(IReadOnlyList<(int Pid, string Exe)> processes, long availableMib)
    {
        (long expectedMib, long inUseMib) = GameMib(processes);
        long floor = YieldPressure.TargetHeadroomBytes(env.PhysicalBytes());
        long left = Math.Max(0, (expectedMib - Math.Max(Math.Max(0, _startAvailableMib - availableMib), inUseMib)) << 20);
        return (YieldPressure.ShortfallBytes(availableMib << 20, left, floor), expectedMib, floor >> 20);
    }

    /// 프로세스별 CPU·I/O 누계 표본을 하나 더합니다 (틱마다와 세션 시작 때). 못 읽으면 기록이 늘지 않아 쓰고 있는 프로세스를 가릴 수 없고, 그러면 아무것도 비우거나 메모리 우선순위를 낮추지 않습니다.
    internal void SampleUsage(TimeSpan at)
    {
        Func<List<ProcessUsage>, bool> read = CpuEnabled && env.UsageRealtime is { } withThreads ? withThreads : env.Usage; // 스레드 목록은 CPU 설정이 켜졌을 때만 훑음
        if (read(_usageBuffer))
        {
            _usage.Add(at, _usageBuffer);
            NoteRealtime(_usageBuffer);
        }
    }

    /// 세션을 시작합니다: 대상 선택 → 우선순위 낮추기 → (모자랄 때만) 비우기. 등록 게임의 실행 파일이 뜬 뒤에만 부릅니다 (Worker). 설정이 꺼져 있거나 서비스 종료 뒤이거나 60초 안에 다시 불리면 아무것도 안 함. settle 이면 비운 페이지가 가용으로 넘어와 가라앉을 때까지 최대 3초 기다립니다 (지금 운영 경로는 기다리지 않음).
    public void Begin(string reason, bool settle, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }

        try
        {
            BeginCore(reason, settle, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Error("background yield failed", e);
        }
    }

    /// 서비스가 등록 게임이 이미 떠 있는 채로 시작했을 때 한 번 부릅니다 (Worker, Recover 가 끝난 뒤): 게임이 떠 있고 아래 조건이 모두 맞으면 시작 이벤트와 같은 Begin 을 부르고, 없으면 아무것도 안 함.
    /// 시작하지 않는 경우: 시작 이벤트가 이미 세션을 열었음 (조용히), 복구가 직전 실행의 기록을 끝까지 읽지 못했음 (새 적용이 상태 파일을 덮어 원래 값을 잃을 수 있음), 되돌리기 대기 항목이 남았음 (유지가 그 항목을 지우거나 늦은 CPU 낮추기가 더 낮출 수 있음), beforeStart 가 사유를 돌려줌 (사유는 로그 한 줄).
    /// 게임 확인과 Begin 을 한 락 안에서 해서, 그 사이 게임 종료의 End 가 끼어들어 끝난 세션이 다시 열리지 않게 합니다 (End 는 락을 기다렸다가 이어서 돎). beforeStart 는 그 락 안에서 같은 프로세스 목록으로 불립니다.
    public void BeginIfGameRunning(string reason, Func<IReadOnlyList<(int Pid, string Exe)>, string?>? beforeStart = null, CancellationToken ct = default)
    {
        try
        {
            lock (_lock)
            {
                if (_shutdown || _active || !Enabled || ct.IsCancellationRequested)
                {
                    return;
                }

                IReadOnlyList<(int Pid, string Exe)> processes = ListProcesses().Processes;
                if (!GameRunning(processes))
                {
                    return;
                }

                string? skip = _recoverFailed ? "the state file of the previous run could not be read"
                    : _lowered.Count + _childRetry.Count > 0 ? $"{_lowered.Count + _childRetry.Count} entries of the previous run are still waiting to be restored"
                    : beforeStart?.Invoke(processes);
                if (skip is not null)
                {
                    log.Info($"background yield ({reason}): not started, {skip}");
                    return;
                }

                Begin(reason, settle: false, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Error("background yield failed", e);
        }
    }

    private void BeginCore(string reason, bool settle, CancellationToken ct)
    {
        YieldStart? started = null;
        bool justStarted = false;
        lock (_lock)
        {
            if (_shutdown || !Enabled)
            {
                return;
            }

            DateTimeOffset now = env.Now();
            if (_lastBegin is { } last && now - last < MinInterval)
            {
                justStarted = _beginTrimmed && now - last < SettleMax;
            }
            else
            {
                started = StartSession(now);
            }
        }

        if (started is null)
        {
            if (settle && justStarted)
            {
                _ = WaitForSettle(ct); // 같은 순간 다른 경로 (게임 시작) 가 먼저 비웠으면 그 결과가 가라앉기를 같이 기다림
            }

            return;
        }

        string lowered = $"memory priority lowered for {started.Lowered}, I/O priority lowered for {started.IoLowered}, CPU priority lowered for {started.CpuLowered}{KeptText(started.CpuKept)}, {started.Spared} in-use processes spared ({SparedDetail(started.Spared, started.SparedBytes, started.SparedUnread)}"
            + (started.InUseLowered > 0 ? $", memory priority set below normal for {started.InUseLowered} of them" : string.Empty)
            + ")" + started.Failures;
        if (!started.DidTrim)
        {
            log.Info($"background yield ({reason}): {lowered}, no trim needed (available {started.Before} MiB, expected game use {started.ExpectedMib} MiB, floor {started.FloorMib} MiB)");
            return;
        }

        string available = settle ? $"{started.Before} -> {WaitForSettle(ct)}" : started.Before.ToString();
        string trimText = started.Trimmed == 0 && started.TrimAttempted > 0 ? $"trimming failed for {started.TrimAttempted} processes" : $"trimmed {started.Trimmed} processes ({started.TrimmedBytes >> 20} MiB reclaimed of {started.TrimmedBefore >> 20} MiB working set, shortfall {started.NeedMib} MiB)";
        log.Info($"background yield ({reason}): {trimText}, {lowered}, available {available} MiB, expected game use {started.ExpectedMib} MiB, floor {started.FloorMib} MiB");
    }

    /// 30초 틱에서: 세션이 활성일 때만 일합니다. 이미 뜬 프로세스 스냅샷을 받아 쓰며 틱마다 프로세스를 열지 않습니다 (유지 주기에만).
    /// 등록 게임이 실행 중이면 마지막 활동을 갱신하고, 없고 10분이 지났거나 설정이 꺼졌으면 끝냅니다.
    public void Tick(IReadOnlyList<(int Pid, string Exe)> processes)
    {
        if (!Monitor.TryEnter(_lock))
        {
            return; // Begin 이 비우는 중: 다음 틱에
        }

        try
        {
            _tickList = null;
            _scanRead = false;
            if (Enabled)
            {
                SampleUsage(env.Monotonic()); // 게임이 없을 때도 쌓음: 처음 비우기 전에 쓰고 있는 프로세스를 가리려고
            }

            if (!_active)
            {
                RetryRestore(); // 세션이 끝난 뒤에도 못 되돌린 항목은 설정과 상관없이 상한 안에서 다시 시도
                return;
            }

            if (!Enabled)
            {
                EndLocked();
                return;
            }

            DateTimeOffset now = env.Now();
            bool running = _gameRunning = GameRunning(processes);
            if (running)
            {
                _lastActivity = now;
            }
            else if (now - _lastActivity >= IdleEnd)
            {
                EndLocked();
                return;
            }

            ReleaseIo(processes); // I/O 설정만 꺼졌으면 I/O 우선순위만 먼저 되돌림
            ReleaseCpu(processes); // CPU 설정만 꺼졌으면 CPU 등급만 먼저 되돌림
            if (running && !_cpuApplied && CpuEnabled)
            {
                LowerCpuLate(); // 트리거로 시작한 세션에서 게임이 뜸: 낮춘 부모가 게임을 띄워 게임이 낮은 등급을 물려받지 않도록 이제야 낮춤
            }

            if (running && now - _lastMaintain >= MaintainEvery)
            {
                Maintain(processes, now);
            }
            else if (running && InEarlyRetrimWindow(now))
            {
                EarlyRetrim(processes, now); // 낮추기·대상 고르기는 2분 유지에 맡기고 다시 비우기 판단만 앞당김
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Error("background yield failed", e);
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    /// 세션을 끝내고 낮춘 우선순위를 되돌립니다 (게임 종료). 활성이 아니고 남은 것도 없으면 아무것도 안 함.
    public void End()
    {
        lock (_lock)
        {
            try
            {
                EndLocked();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Error("background yield failed", e);
            }
        }
    }

    /// 서비스 종료: 종료 표시를 세우고 (이후 도착한 Begin 은 무시) 세션을 끝냅니다.
    public void Shutdown()
    {
        lock (_lock)
        {
            _shutdown = true;
        }

        End();
    }

    private void EndLocked()
    {
        if (!_active && _lowered.Count == 0)
        {
            return;
        }

        EndFast();
        _scanRead = false;
        (IReadOnlyList<(int Pid, string Exe)> processes, bool complete) = ListProcesses();
        if (_active)
        {
            CatchInheritedKeepingParents(processes);
        }

        var kept = new List<LoweredProcess>();
        var tally = new YieldTally();
        HashSet<(int Pid, long Created)> handled = [.. _lowered.Values.Select(l => (l.Pid, l.Created))];
        bool wasActive = _active;
        (int restored, int inherited, int ioRestored, int cpuRestored) = Restore([.. _lowered.Values], processes, kept, tally, complete: complete);
        string? unconfirmed = wasActive ? UnconfirmedLowSummary(handled) : null; // _targets 를 비우기 전에
        (_active, _lastBegin) = (false, null); // 끝난 세션은 60초 제한에 걸리지 않음
        _lowered.Clear();
        foreach (LoweredProcess k in kept)
        {
            _lowered[k.Pid] = k;
        }

        _carried = [];
        _targets.Clear();
        _skipped.Clear();
        _trimMemo.Clear();
        (_lastRepurposed, _listsWarned, _ioReleaseDone) = (null, false, false);
        (_cpuReleaseDone, _cpuApplied) = (false, false);
        _realtime.Clear();
        if (_childRetry.Count == 0)
        {
            _releasedParents.Clear(); // 되돌린 부모의 기록은 세션이 끝나면 지움
        }

        (_lastTrimSkip, _trimmedTotal) = (null, 0);
        (_lastEarlyTrim, _earlyRepurposed) = (default, null);
        string? sparedLine = SparedSummary(_sparedPeak, _sparedOverflow);
        _sparedPeak.Clear();
        _sparedOverflow = false;
        _undecided.Clear();
        _ = SaveState();
        ScheduleRestoreRetry();
        log.Info($"background yield ended: memory priority restored for {restored} processes ({inherited} inherited), I/O priority restored for {ioRestored} processes, CPU priority restored for {cpuRestored} processes{tally.RestoreText}");
        if (sparedLine is not null)
        {
            log.Info(sparedLine);
        }

        if (unconfirmed is not null)
        {
            log.Info(unconfirmed);
        }
    }

    // 비운 페이지는 변경 목록을 거쳐 대기 목록으로 가는 중이라 (2초 +2.1 GiB, 5초 +3.0, 10초 +3.7) 가용 메모리가 가라앉을 때까지 500ms 간격으로 잽니다:
    // 연속 두 번 증가분이 64 MiB 미만이거나 3초가 지나면 끝. 마지막으로 읽은 가용 메모리를 돌려줍니다.
    private long WaitForSettle(CancellationToken ct)
    {
        DateTimeOffset start = env.Now();
        long previous = env.AvailableMib();
        int calm = 0;
        while (env.Now() - start < SettleMax && !ct.IsCancellationRequested)
        {
            env.Delay(SettleStep, ct);
            long current = env.AvailableMib();
            calm = current - previous < SettleCalmMib ? calm + 1 : 0;
            previous = current;
            if (calm >= 2)
            {
                break;
            }
        }

        return previous;
    }

    // 로그 한 줄 끝에 붙일 쓰기 실패 사유 (없으면 빈 문자열): 세션 시작의 적용과 비우기, 유지의 다시 비우기가 같은 모양으로 남김.
    private static string FailureSuffix(YieldTally tally) => tally.Failed > 0 ? $", {tally.FailureText}" : string.Empty;

    private sealed record YieldStart(long Before, int Trimmed, long TrimmedBytes, int Lowered, int IoLowered, int CpuLowered, bool DidTrim, int Spared, long NeedMib, long ExpectedMib, long FloorMib, int InUseLowered = 0, string Failures = "", long TrimmedBefore = 0, int TrimAttempted = 0, int CpuKept = 0, long SparedBytes = 0, int SparedUnread = 0);
}

/// 비운 대상이 비우기 직전에 쓰던 작업 집합 (After 는 비운 직후 값, Count 는 이 세션에서 비운 횟수). Busy 는 다음 유지에서 비운 직후보다 회수량의 절반 이상 되찾은 것으로 판정돼 이 세션에서 다시 비우지 않는 대상, Judged 는 마지막 비우기의 되참을 이미 판정함, TrimmedAt 은 마지막으로 비운 시각 (pid 재사용은 생성 시각으로 거름).
internal readonly record struct TrimMemo(long Created, long Before, bool Busy, long After = 0, int Count = 1, bool Judged = false, DateTimeOffset TrimmedAt = default)
{
    /// 실제 회수량: 비우기 전 − 직후 (직후 값을 못 읽었으면 0).
    public long Reclaimed => Math.Max(0, Before - After);
}

/// 세션 대상 프로세스: pid 는 재사용되므로 생성 시각 (FILETIME) 과 함께 같은 프로세스인지 봅니다. 이름과 경로는 규칙을 다시 돌릴 때 프로세스를 다시 열지 않으려고 기억합니다.
/// InheritOnly 는 경로가 Windows 폴더 규칙에만 걸린 프로세스입니다 (다른 제외 사유는 없음): 새로 낮추지도 비우지도 않고, 낮춘 부모에게 물려받은 값만 되돌릴 수 있게 후보로 둡니다.
internal readonly record struct YieldTarget(int Pid, string Exe, string Path, long Created, long WorkingSetBytes, int Parent = 0, bool InheritOnly = false);

/// 메모리·I/O·CPU 우선순위를 낮춘 프로세스와 원래 값 (Priority 는 메모리, Io 는 I/O, Cpu 는 CPU 등급이고 그쪽을 낮추지 않았으면 NotLowered. Cpu 는 보통 등급에서만 낮추므로 NotLowered 가 아니면 항상 보통). 상태 파일에서 읽은 옛 항목은 이름이 없을 수 있고 Io 도 없으며, 경로는 파일에 적지 않습니다.
/// LoweredAt (FILETIME) 은 낮춘 시각이고 이보다 늦게 만들어진 자식은 낮은 값을 물려받습니다. 물려받은 항목 (Inherited) 은 만든 시각이 곧 낮춰진 시각입니다.
/// Applied 는 메모리 우선순위로 지금 설정해 둔 값 (매우 낮음 1 또는 쓰고 있는 프로세스의 보통보다 낮음 4) 입니다: 상태 파일에는 1 이 아닐 때만 적고 (되돌릴 값은 Priority 뿐), 적지 않은 옛 항목은 1 로 봅니다. 되돌릴 때와 물려받은 자식을 찾을 때는 이 값 하나가 아니라 서비스가 쓰는 두 값 (1, 4) 중 하나인지로 판정합니다 (전환 도중 기록이 어긋나도 놓치지 않게).
/// 둘 다 상태 파일에 (lowered_at, inherited) 적고 읽지만, 옛 형식 파일이거나 재부팅 앞에 적힌 항목은 낮춘 시각을 알 수 없음 (MaxValue) 이고, 그 항목의 자식은 물려받은 것으로 보지 않습니다.
internal readonly record struct LoweredProcess(int Pid, string? Exe, string? Path, long Created, int Priority, long LoweredAt = long.MaxValue, bool Inherited = false, int Io = BackgroundYield.NotLowered, int Cpu = BackgroundYield.NotLowered, int Applied = ProcessMemory.PriorityVeryLow, long RestoredAt = long.MaxValue);
