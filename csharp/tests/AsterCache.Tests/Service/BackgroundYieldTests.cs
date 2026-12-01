using System.Diagnostics;
using System.Text.Json.Nodes;
using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 가짜 세계: 프로세스 표와 호출 기록, 시계, 가용 메모리, 상태 파일. 조회·쓰기 권한 호출이 어느 pid 로 갔는지 남깁니다.
internal sealed class YieldWorld
{
    public const long Mib = 1L << 20;

    public sealed class Proc
    {
        public string Exe = string.Empty;
        public uint Session = 1;
        public string Path = @"C:\Users\u\AppData\Local\Programs\app\app.exe";
        public long Ws = 10 * Mib;
        public long Created = 1000;
        public int Priority = 5;
        public int Io = 2; // I/O 우선순위 (보통)
        public int Cpu = 0x20; // CPU 우선순위 등급 (보통)
        public int Parent;
        public long CpuTicks; // CPU 시간 누계 (100 ns)
        public long IoBytes; // 읽기 + 쓰기 전송 바이트 누계
        public bool Realtime; // 현재 우선순위 16 이상 스레드가 있음 (멀티미디어 일정 서비스가 올린 오디오·캡처 스레드)
        public long UsageWs; // 프로세스별 조회가 알려 주는 작업 집합 (0 이면 모름)
    }

    public Dictionary<int, Proc> Procs { get; } = [];

    public List<int> Described { get; } = [];

    public List<int> Trimmed { get; } = [];

    public List<(int Pid, int Priority)> Sets { get; } = [];

    public List<int> PriorityReads { get; } = [];

    public List<(int Pid, int Priority)> IoSets { get; } = [];

    public List<int> IoReads { get; } = [];

    public List<(int Pid, int Class)> CpuSets { get; } = [];

    public List<int> CpuReads { get; } = [];

    /// CPU 등급 쓰기가 실패하는 pid.
    public HashSet<int> CpuSetFails { get; } = [];

    /// I/O 우선순위 쓰기가 실패하는 pid.
    public HashSet<int> IoSetFails { get; } = [];

    /// 조회 권한으로 경로를 읽지 못하는 pid.
    public HashSet<int> DescribeFails { get; } = [];

    /// 조회가 실제 생성 시각 대신 알려 주는 값 (그 사이 번호를 다른 프로세스가 이어받아 쓰기 때는 생성 시각이 달라진 경우를 흉내).
    public Dictionary<int, long> DescribedCreated { get; } = [];

    /// 우선순위·I/O·CPU 등급의 현재 값을 읽지 못하는 pid (일시 실패를 흉내).
    public HashSet<int> ReadsFail { get; } = [];

    /// 프로세스 열거에서 빠지는 pid (열거가 중간에 실패해 목록이 모자란 경우를 흉내): 하나라도 있으면 열거가 끝까지 가지 못한 것으로 알림.
    public HashSet<int> HiddenFromEnumeration { get; } = [];

    /// 비운 직후의 작업 집합을 읽지 못하는 pid (비우기는 되고 전·후 값만 모름).
    public HashSet<int> TrimReadFails { get; } = [];

    /// 세션 id 를 읽지 못하는 pid (일시 실패를 흉내).
    public HashSet<int> SessionUnknown { get; } = [];

    /// 쓰기가 접근 거부로 실패하는 pid (같은 프로세스인데 권한이 없음을 흉내).
    public HashSet<int> DeniedPids { get; } = [];

    public DateTimeOffset Boot { get; set; } = DateTimeOffset.UnixEpoch;

    public int ProcessListCalls;

    public int ProcessIdCalls;

    public int StateWrites;

    /// 그 가운데 디스크 쓰기 캐시를 비우지 않은 쓰기 (StateWrites 에도 셈).
    public int CachedStateWrites;

    public DateTimeOffset Start { get; } = DateTimeOffset.UnixEpoch.AddDays(1);

    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);

    public YieldWorld() => Avail = () => 10000 + FreedMib;

    public Func<long> Avail { get; set; }

    /// 비우기가 풀어 준 작업 집합 (MiB): 기본 가용 메모리에 더해져 비우기가 가용 메모리를 올린 것처럼 보임.
    public long FreedMib { get; set; }

    /// 대기 목록 조회 결과 (null 이면 조회 실패).
    public MemoryLists? ListsNow { get; set; }

    /// 비우기 한 번에 걸리는 시간 (가짜 시계가 그만큼 흐름).
    public TimeSpan TrimCost { get; set; }

    public long PhysicalRam { get; set; } = 32L * 1024 * Mib;

    public string? State { get; set; }

    /// 우선순위 쓰기가 실패하는 pid (같은 프로세스인데 쓰기 실패를 흉내).
    public HashSet<int> SetFails { get; } = [];

    public bool WriteFails { get; set; }

    /// 상태 파일을 읽지 못함 (다른 프로세스가 잠근 경우를 흉내).
    public bool ReadStateFails { get; set; }

    /// 프로세스 열거가 예외를 던짐 (되돌리기 경로가 쓰는 확인 조회만).
    public bool ListThrows { get; set; }

    /// 프로세스별 CPU·I/O 누계 조회가 실패함.
    public bool UsageFails { get; set; }

    /// 스레드 목록까지 훑는 조회를 부른 횟수 (CPU 설정이 꺼져 있으면 0).
    public int RealtimeReads { get; private set; }

    /// 프로세스별 CPU·I/O 누계 조회를 부른 횟수.
    public int UsageReads { get; private set; }

    /// 시스템 조회를 읽기 직전에 부릅니다 (읽는 차례 번호, 1부터): 두 조회 사이에 세계가 바뀌는 경우를 흉내.
    public Action<int>? BeforeUsageRead { get; set; }

    /// 번호 목록을 받은 집합들 (같은 인스턴스를 재사용하는지 확인).
    public HashSet<HashSet<int>> IdSets { get; } = new(ReferenceEqualityComparer.Instance);

    private bool ReadUsage(List<ProcessUsage> list, bool threads)
    {
        UsageReads++;
        BeforeUsageRead?.Invoke(UsageReads);
        list.Clear();
        if (UsageFails)
        {
            return false;
        }

        list.AddRange(Procs.Select(p => new ProcessUsage(p.Key, p.Value.Exe, p.Value.CpuTicks, 0, p.Value.IoBytes, p.Value.UsageWs, p.Value.Created, threads && p.Value.Realtime, p.Value.Parent)));
        return true;
    }

    public IReadOnlyList<string> KnownFolders { get; set; } = [];

    public int SelfPid { get; set; } = -1;

    public Proc Add(int pid, string exe, uint session = 1, string? path = null, long wsMib = 10, int priority = 5) =>
        Procs[pid] = new Proc { Exe = exe, Session = session, Path = path ?? @"C:\Users\u\AppData\Local\Programs\app\" + exe, Ws = wsMib * Mib, Priority = priority };

    /// 조회·쓰기·우선순위 읽기가 닿은 모든 pid (제외 대상은 여기에 한 번도 없어야 함).
    public IEnumerable<int> Touched => Described.Concat(Trimmed).Concat(Sets.Select(s => s.Pid)).Concat(PriorityReads).Concat(IoSets.Select(s => s.Pid)).Concat(IoReads).Concat(CpuSets.Select(s => s.Pid)).Concat(CpuReads).Distinct();

    public IReadOnlyList<(int Pid, string Exe)> Snapshot() => [.. Procs.Select(p => (p.Key, p.Value.Exe))];

    /// 서비스가 한동안 돌아 1분 전의 쉬는 상태 표본이 쌓여 있는 배경 양보 (그 뒤 CpuTicks·IoBytes 를 늘리면 쓰고 있는 프로세스).
    /// 가짜 단조 시계: 가짜 벽시계와 같이 흐릅니다.
    public TimeSpan Mono => Now - DateTimeOffset.UnixEpoch;

    public BackgroundYield Yielder(Func<AsterSettings> settings, ILog log)
    {
        var yielder = new BackgroundYield(settings, Env(), log);
        yielder.SampleUsage(Mono - TimeSpan.FromMinutes(1));
        return yielder;
    }

    // 쓰기: 번호를 다른 프로세스가 이어받았으면 (생성 시각이 다름) 쓰지 않고 기록도 남기지 않으며, 그 밖의 시도는 기록에 남깁니다.
    private WriteResult Write(int pid, long created, int value, HashSet<int> fails, List<(int, int)> attempts, Action<Proc, int> apply)
    {
        bool exists = Procs.TryGetValue(pid, out Proc? p);
        if (exists && p!.Created != created)
        {
            return WriteResult.Ended;
        }

        attempts.Add((pid, value));
        if (!exists)
        {
            return WriteResult.Ended;
        }

        if (DeniedPids.Contains(pid))
        {
            return WriteResult.Denied;
        }

        if (fails.Contains(pid))
        {
            return WriteResult.Failed;
        }

        apply(p!, value);
        return WriteResult.Done;
    }

    // 되돌리기: 쓰는 핸들에서 현재 값을 다시 읽어 서비스가 설정한 값일 때만 씁니다 (읽지 못하면 Unreadable, 다르면 Changed).
    private WriteResult RestoreWrite(int pid, long created, int original, Func<Proc, int> read, Func<int, bool> isServiceValue, HashSet<int> fails, List<(int, int)> attempts, Action<Proc, int> apply)
    {
        if (!Procs.TryGetValue(pid, out Proc? p) || p.Created != created)
        {
            return WriteResult.Ended;
        }

        if (ReadsFail.Contains(pid))
        {
            return WriteResult.Unreadable;
        }

        if (!isServiceValue(read(p)))
        {
            return WriteResult.Changed;
        }

        attempts.Add((pid, original));
        if (DeniedPids.Contains(pid))
        {
            return WriteResult.Denied;
        }

        if (fails.Contains(pid))
        {
            return WriteResult.Failed;
        }

        apply(p, original);
        return WriteResult.Done;
    }

    public BackgroundYieldEnv Env() => new()
    {
        ProcessesChecked = () => ListThrows ? throw new InvalidOperationException("enumeration failed") : ([.. Snapshot().Where(p => !HiddenFromEnumeration.Contains(p.Pid))], HiddenFromEnumeration.Count == 0),
        RestoreMemoryPriority = (pid, created, original) => RestoreWrite(pid, created, original, p => p.Priority, ProcessMemory.IsServiceMemoryPriority, SetFails, Sets, (p, v) => p.Priority = v),
        RestoreIoPriority = (pid, created, original) => RestoreWrite(pid, created, original, p => p.Io, v => v == ProcessMemory.IoPriorityLow, IoSetFails, IoSets, (p, v) => p.Io = v),
        RestoreCpuClass = (pid, created, original) => RestoreWrite(pid, created, original, p => p.Cpu, v => v == ProcessMemory.CpuClassBelowNormal, CpuSetFails, CpuSets, (p, v) => p.Cpu = v),
        Processes = () =>
        {
            ProcessListCalls++;
            return Snapshot();
        },
        ProcessIds = ids =>
        {
            ProcessIdCalls++;
            _ = IdSets.Add(ids);
            ids.Clear();
            ids.UnionWith(Procs.Keys);
        },
        SessionId = pid => !SessionUnknown.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Session : null,
        Describe = pid =>
        {
            Described.Add(pid);
            return !DescribeFails.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? new ProcessInfo(p.Path, p.Ws, DescribedCreated.TryGetValue(pid, out long created) ? created : p.Created, p.Parent) : null;
        },
        Trim = (pid, created) =>
        {
            Trimmed.Add(pid);
            if (!Procs.TryGetValue(pid, out Proc? p) || p.Created != created)
            {
                return new TrimOutcome(WriteResult.Ended);
            }

            if (DeniedPids.Contains(pid))
            {
                return new TrimOutcome(WriteResult.Denied);
            }

            long before = p.Ws;
            p.Ws = Math.Min(p.Ws, 20 * Mib); // 비우면 작업 집합이 줄어듦
            FreedMib += (before - p.Ws) / Mib;
            Now += TrimCost;
            return TrimReadFails.Contains(pid) ? new TrimOutcome(WriteResult.Done) : new TrimOutcome(WriteResult.Done, before, p.Ws);
        },
        MemoryPriority = pid =>
        {
            PriorityReads.Add(pid);
            return !ReadsFail.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Priority : null;
        },
        SetMemoryPriority = (pid, created, value) => Write(pid, created, value, SetFails, Sets, (p, v) => p.Priority = v),
        IoPriority = pid =>
        {
            IoReads.Add(pid);
            return !ReadsFail.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Io : null;
        },
        SetIoPriority = (pid, created, value) => Write(pid, created, value, IoSetFails, IoSets, (p, v) => p.Io = v),
        CpuClass = pid =>
        {
            CpuReads.Add(pid);
            return !ReadsFail.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Cpu : null;
        },
        SetCpuClass = (pid, created, value) => Write(pid, created, value, CpuSetFails, CpuSets, (p, v) => p.Cpu = v),
        AvailableMib = () => Avail(),
        Lists = () => ListsNow,
        PhysicalBytes = () => PhysicalRam,
        Usage = list => ReadUsage(list, threads: false),
        UsageRealtime = list =>
        {
            RealtimeReads++;
            return ReadUsage(list, threads: true);
        },
        Now = () => Now,
        Monotonic = () => Mono,
        BootTime = () => Boot,
        Delay = (t, _) => Now += t,
        ReadState = () => ReadStateFails ? throw new IOException("locked") : State,
        WriteState = text =>
        {
            StateWrites++;
            State = WriteFails ? throw new IOException("disk full") : text;
        },
        WriteStateCached = text =>
        {
            CachedStateWrites++;
            StateWrites++;
            State = WriteFails ? throw new IOException("disk full") : text;
        },
        DeleteState = () => State = null,
        KnownGameFolders = () => KnownFolders,
        WindowsDir = @"C:\Windows",
        SelfPid = SelfPid,
    };
}

/// 실제 Windows 쓰기 호출을 시험이 직접 만든 프로세스에 하되, 지금 읽은 생성 시각을 같이 넘겨 성공 여부만 돌려줍니다 (없는 프로세스는 생성 시각 0 이라 쓰지 않음).
internal static class LiveWrite
{
    private static long Created(int pid) => ProcessMemory.Describe(pid)?.Created ?? 0;

    public static bool MemoryPriority(int pid, int value) => ProcessMemory.SetMemoryPriority(pid, Created(pid), value) == WriteResult.Done;

    public static bool IoPriority(int pid, int value) => ProcessMemory.SetIoPriority(pid, Created(pid), value) == WriteResult.Done;

    public static bool CpuClass(int pid, int value) => ProcessMemory.SetCpuPriorityClass(pid, Created(pid), value) == WriteResult.Done;

    public static bool Trim(int pid) => ProcessMemory.Trim(pid, Created(pid)).Result == WriteResult.Done;
}

/// 배경 메모리 양보: 대상 선택, 세션 수명, 상태 파일, 설정, 서비스 연결.
public sealed class BackgroundYieldTests
{
    private const long Mib = YieldWorld.Mib;
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private AsterSettings _settings = new AsterSettings(1000, [Cod()]) with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) }; // CPU 등급 낮추기는 기본이 꺼짐이라 그쪽을 시험하는 쪽에서 켬

    private static GameSettings Cod() => Games.Make("cod", "cod.exe") with { Prewarm = PrewarmSettings.Default with { TriggerExes = ["codlauncher.exe"] } };

    private BackgroundYield Make() => _w.Yielder(() => _settings, _log);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void GameLauncherHelperAntiCheatSessionZeroAndSelfAreNeverOpened()
    {
        _w.SelfPid = 19;
        _ = _w.Add(4, "System");
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(11, "codlauncher.exe"); // 트리거 exe
        _ = _w.Add(12, "steam.exe");
        _ = _w.Add(13, "steamwebhelper.exe");
        _ = _w.Add(14, "vgtray.exe");
        _ = _w.Add(15, "EasyAntiCheat_EOS.exe");
        _ = _w.Add(16, "RiotClientUx.exe");
        _ = _w.Add(17, "AsterCache.Tray.exe");
        _ = _w.Add(18, "service.exe", session: 0);
        _ = _w.Add(19, "self.exe");
        _ = _w.Add(20, "chat.exe", wsMib: 500);

        Make().Begin("test", settle: false);

        Assert.Equal([20], _w.Touched);
        Assert.Equal([20], _w.Trimmed);
        Assert.Equal([(20, 1)], _w.Sets);
        Assert.Equal([(20, 1)], _w.IoSets);
        Assert.Equal([20], _w.IoReads);
        Assert.Equal([(20, 0x4000)], _w.CpuSets);
        Assert.Equal([20], _w.CpuReads);
    }

    [Fact]
    public void WindowsFolderGameFoldersAndLauncherLibraryFoldersAreOnlyDescribedNeverWritten()
    {
        _ = _w.Add(30, "a.exe", path: @"C:\Windows\System32\a.exe", wsMib: 300);
        _ = _w.Add(31, "b.exe", path: @"D:\Games\cod\bin\b.exe", wsMib: 300);
        _ = _w.Add(32, "c.exe", path: @"D:\Games\other\c.exe", wsMib: 300); // 허용 루트 아래
        _ = _w.Add(33, "d.exe", path: @"C:\Program Files (x86)\Steam\bin\d.exe", wsMib: 300);
        _ = _w.Add(34, "e.exe", path: @"E:\SteamLibrary\steamapps\common\x\e.exe", wsMib: 300);
        _ = _w.Add(35, "f.exe", path: @"C:\Program Files\Riot Vanguard\f.exe", wsMib: 300);
        _ = _w.Add(36, "g.exe", path: @"C:\Program Files\EasyAntiCheat\g.exe", wsMib: 300);
        _ = _w.Add(40, "ok.exe", path: @"C:\Users\u\ok.exe", wsMib: 300);

        Make().Begin("test", settle: false);

        Assert.True(Enumerable.Range(30, 7).All(_w.Described.Contains)); // 경로 확인 (조회 권한) 까지만
        Assert.Equal([40], _w.Trimmed);
        Assert.Equal([40], _w.Sets.Select(s => s.Pid));
        Assert.Equal([40], _w.PriorityReads);
    }

    [Fact]
    public void BeginLowersPriorityAndRemembersItTrimsOnlyLargeProcessesAndIgnoresARepeatWithinSixtySeconds()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(51, "small.exe", wsMib: 10);
        _ = _w.Add(52, "low.exe", wsMib: 400, priority: 1); // 이미 가장 낮음: 건드리지 않음
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.Equal([(50, 1), (51, 1)], _w.Sets);
        Assert.Equal([50, 52], _w.Trimmed); // 32 MiB 이상만
        Assert.True(Logged("background yield (trigger): trimmed 2 processes (860 MiB reclaimed of 900 MiB working set, shortfall 6384 MiB), memory priority lowered for 2, I/O priority lowered for 3, CPU priority lowered for 0, 0 in-use processes spared (0 MiB working set), available 10000 MiB, expected game use 8192 MiB, floor 8192 MiB"));

        _w.Now += TimeSpan.FromSeconds(30);
        _ = _w.Add(53, "late.exe", wsMib: 300);
        y.Begin("game started", settle: false);
        Assert.Equal(2, _w.Sets.Count); // 60초 안의 두 번째 호출은 무시
        Assert.Equal(2, _w.Trimmed.Count);

        _w.Now += TimeSpan.FromSeconds(31);
        y.Begin("game started", settle: false);
        Assert.Equal([(50, 1), (51, 1), (53, 1)], _w.Sets); // 이미 낮춘 것은 다시 안 함
    }

    [Fact]
    public void SettleWaitEndsEarlyWhenAvailableMemoryCalmsDown()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        var readings = new Queue<long>([1000, 1000, 3000, 3010, 3020]);
        long last = 0;
        _w.Avail = () => last = readings.Count > 0 ? readings.Dequeue() : last;

        Make().Begin("trigger", settle: true);

        Assert.True(Logged("available 1000 -> 3020 MiB"));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), _w.Now - _w.Start); // 연속 두 번 64 MiB 미만 증가
    }

    [Fact]
    public void SettleWaitEndsAtThreeSecondsWhenAvailableMemoryKeepsGrowing()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        long grow = 0;
        _w.Avail = () => grow += 1000;

        Make().Begin("trigger", settle: true);

        Assert.Equal(TimeSpan.FromSeconds(3), _w.Now - _w.Start);
        Assert.True(Logged("available 1000 -> 8000 MiB"));
    }

    [Fact]
    public void TickEndsTheSessionTenMinutesAfterTheLastGameActivityAndRestoresPriority()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        _w.Now += TimeSpan.FromMinutes(9);
        y.Tick([(50, "big.exe")]);
        Assert.Single(_w.Sets);

        _w.Now += TimeSpan.FromMinutes(1);
        y.Tick([(50, "big.exe")]);
        Assert.Equal([(50, 1), (50, 5)], _w.Sets);
        Assert.Null(_w.State);
        Assert.True(Logged("background yield ended: memory priority restored for 1 processes"));
    }

    [Fact]
    public void WhileAGameRunsTickKeepsTheSessionAndLowersNewProcessesEveryTwoMinutes()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.Add(10, "cod.exe");

        for (int minute = 1; minute <= 12; minute++)
        {
            _w.Now += TimeSpan.FromMinutes(1);
            if (minute == 1)
            {
                _ = _w.Add(60, "newcomer.exe");
            }

            y.Tick(_w.Snapshot());
            Assert.Equal(minute >= 2 ? 2 : 1, _w.Sets.Count); // 2분 유지 주기에 새로 뜬 프로세스만 낮춤
        }

        Assert.DoesNotContain(_w.Sets, s => s.Priority == 5); // 10분이 지나도 게임이 있어 끝나지 않음
        _ = _w.Procs.Remove(10);
        int ended = -1;
        for (int minute = 13; minute <= 24 && ended < 0; minute++)
        {
            _w.Now += TimeSpan.FromMinutes(1);
            y.Tick(_w.Snapshot());
            ended = _w.Sets.Any(s => s.Priority == 5) ? minute : -1;
        }

        Assert.Equal(22, ended); // 마지막 게임 관측 (12분) 뒤 10분
    }

    private static MemoryLists Lists(long headroomMib, long repurposedMib = 0) => new(headroomMib * Mib, repurposedMib * Mib);

    // 가용 게임 실행 중인 세션: big.exe (500 MiB) 가 시작에서 비워진 상태. 조회 결과는 _w.ListsNow.
    private BackgroundYield RunningSession(MemoryLists? lists, long bigMib = 500)
    {
        _ = _w.Add(50, "big.exe", wsMib: bigMib);
        _ = _w.Add(10, "cod.exe");
        _w.ListsNow = lists;
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        return y;
    }

    private void TickAt(BackgroundYield y, int minute, long wsMib, MemoryLists? lists)
    {
        _w.Now = _w.Start + TimeSpan.FromMinutes(minute);
        _w.Procs[50].Ws = wsMib * Mib;
        _w.ListsNow = lists;
        y.Tick(_w.Snapshot());
    }

    [Fact]
    public void StartDoesNotTrimWhenAvailableMemoryCoversTheGameAndTheFloorButStillLowersPriorityAndSkipsTheSettleWait()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _w.Avail = () => 16384; // 하한 8 GiB (물리 RAM 32 GiB 의 1/4) + 게임 예상 8 GiB

        Make().Begin("game started", settle: true);

        Assert.Empty(_w.Trimmed);
        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal(_w.Start, _w.Now); // 가라앉기 대기 없음
        Assert.True(Logged("background yield (game started): memory priority lowered for 1, I/O priority lowered for 1, CPU priority lowered for 0, 0 in-use processes spared (0 MiB working set), no trim needed (available 16384 MiB, expected game use 8192 MiB, floor 8192 MiB)"));
    }

    [Fact]
    public void StartTrimsOnlyTheShortfallAndOnlyWhenTheFloorIsMissedTheFloorIsFourGibOnSmallMachines()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _w.Avail = () => 16383;
        Make().Begin("game started", settle: false);
        Assert.Equal([50], _w.Trimmed);
        Assert.True(Logged("trimmed 1 processes (480 MiB reclaimed of 500 MiB working set, shortfall 1 MiB), memory priority lowered for 1, I/O priority lowered for 1, CPU priority lowered for 0, 0 in-use processes spared (0 MiB working set), available 16383 MiB, expected game use 8192 MiB, floor 8192 MiB"));

        _w.Trimmed.Clear();
        _w.Procs[50].Ws = 500 * Mib;
        _w.Now += TimeSpan.FromMinutes(5);
        (_w.PhysicalRam, _w.Avail) = (8L * 1024 * Mib, () => 12288); // RAM/4 = 2 GiB 라 하한 4 GiB: 4 GiB + 게임 8 GiB
        Make().Begin("game started", settle: false);
        Assert.Empty(_w.Trimmed);
        Assert.True(Logged("no trim needed (available 12288 MiB, expected game use 8192 MiB, floor 4096 MiB)"));
    }

    [Fact]
    public void StartTrimsOnlyAsMuchAsIsMissingAndTheLargestIdleProcessesFirst()
    {
        _ = _w.Add(50, "mid.exe", wsMib: 300);
        _ = _w.Add(51, "big.exe", wsMib: 500);
        _ = _w.Add(52, "small.exe", wsMib: 200);
        _w.Avail = () => 16384 - 600; // 600 MiB 모자람

        Make().Begin("game started", settle: false);

        Assert.Equal([51, 50], _w.Trimmed); // 500 + 300 >= 600 에서 멈춤: 작은 것은 비우지 않음
        Assert.True(Logged("shortfall 600 MiB"));
    }

    [Fact]
    public void ThePlayRecordFootprintReplacesTheDefaultGameEstimate()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => 16384 - 3000; // 기본 추정 (8 GiB) 이면 3000 MiB 모자라지만 기록 (3 GiB) 이면 충분
        BackgroundYield y = Make();
        y.Footprint = name => name == "cod" ? ((long Mib, int Plays)?)(3072, 3) : null;

        y.Begin("game started", settle: false);

        Assert.Empty(_w.Trimmed);
        Assert.True(Logged("no trim needed (available 13384 MiB, expected game use 3072 MiB, floor 8192 MiB)"));
    }

    [Fact]
    public void ASecondBeginRightAfterAStartWithoutATrimDoesNotWaitToSettleButOneAfterATrimDoes()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _w.Avail = () => 16384;
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _w.Now += TimeSpan.FromSeconds(1);

        y.Begin("game started", settle: true);

        Assert.Equal(_w.Start + TimeSpan.FromSeconds(1), _w.Now); // 비운 결과가 없으니 가라앉기를 기다리지 않음

        _w.Now += TimeSpan.FromMinutes(5);
        _w.Avail = () => 1000;
        y.End();
        y.Begin("trigger", settle: false);
        DateTimeOffset afterTrim = _w.Now += TimeSpan.FromSeconds(1);

        y.Begin("game started", settle: true);

        Assert.True(_w.Now > afterTrim); // 비운 직후라면 같이 기다림
    }

    [Fact]
    public void StartTrimsWhenTheMemoryListsCannotBeReadAndWarnsOnlyOncePerSession()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.Equal([50], _w.Trimmed);
        Assert.True(Logged("trimmed 1 processes (480 MiB reclaimed of 500 MiB working set, shortfall 6384 MiB), memory priority lowered for 1, I/O priority lowered for 1, CPU priority lowered for 1, 0 in-use processes spared (0 MiB working set), available 10000 MiB"));
        TickAt(y, 2, 500, null);
        TickAt(y, 4, 500, null);
        Assert.Single(_w.Trimmed); // 조회가 안 되면 다시 비우지 않음
        Assert.Single(_log.Lines, l => l.Contains("memory lists unavailable, trimming once per session", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkingSetIsTrimmedAgainOnlyWhenTheCacheWasRepurposedByAtLeast512MibSinceTheLastMaintenance()
    {
        BackgroundYield y = RunningSession(Lists(1000, 10_000), 2000); // 비운 뒤 20 MiB 에서 400 MiB 로 되찾아야 (256 MiB 이상, 2배 이상) 다시 비울 수 있음
        Assert.Single(_w.Trimmed);

        TickAt(y, 2, 400, Lists(1000, 10_000 + 511)); // 작업 집합이 어떻게 늘어도 캐시가 재사용되지 않으면 안 비움
        TickAt(y, 4, 900, Lists(1000, 10_000 + 511 + 511)); // 비운 직후 20 MiB 에서 880 MiB 늘었어도 회수량 1980 MiB 의 절반 (990) 미만
        Assert.Single(_w.Trimmed);

        TickAt(y, 6, 400, Lists(1000, 10_000 + 1022 + 512));
        Assert.Equal([50, 50], _w.Trimmed);
        Assert.True(Logged("background yield: trimmed again 1 processes (380 MiB reclaimed of 400 MiB working set), shortfall 4404 MiB, cache repurposed 512 MiB in 120 s, 0 regained and 0 at the limit of 3 trims and 0 not grown skipped, 0 in-use processes spared (0 MiB working set), available 11980 MiB, expected game use 8192 MiB, floor 8192 MiB"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void TheNextMaintenanceCanTrimAgainEvenWhenTheTrimItselfTookTime()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0), 2000);
        _w.TrimCost = TimeSpan.FromSeconds(5);

        TickAt(y, 2, 400, Lists(1000, 600));
        Assert.Equal([50, 50], _w.Trimmed);

        _ = _w.Add(51, "other.exe", wsMib: 300); // 같은 프로세스는 뚜렷이 늘지 않으면 다시 비우지 않으므로 새 프로세스로 확인
        TickAt(y, 4, 40, Lists(1000, 1200)); // 정확히 2분 뒤: 비우는 동안 흐른 시간이 간격 판정을 모자라게 하지 않음
        Assert.Equal([50, 50, 51], _w.Trimmed);
    }

    [Fact]
    public void ARecordIsKeptWhenTheProcessIsMissingFromTheProcessListForAWhile()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));
        YieldWorld.Proc gone = _w.Procs[50];
        _ = _w.Procs.Remove(50);

        _w.Now = _w.Start + TimeSpan.FromMinutes(2); // 50 이 목록에 없는 유지 주기 (열거가 끝까지 가지 못했을 수도 있음)
        y.Tick(_w.Snapshot());
        _w.Procs[50] = gone; // 같은 생성 시각으로 다시 나타남
        TickAt(y, 4, 400, Lists(1000, 600)); // 기록이 남아 있으니 회수량의 절반 (240) 이상 되찬 것으로 보고 건너뜀

        Assert.Single(_w.Trimmed);
        Assert.True(Logged("1 regained processes"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ProcessesThatStayedSmallAfterTheTrimAreNotTrimmedAgainButNewOnesAre()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));
        _ = _w.Add(51, "other.exe", wsMib: 300);

        TickAt(y, 2, 100, Lists(1000, 0)); // 51 은 이번 세션에 처음 보임 (비운 적 없음)
        TickAt(y, 4, 100, Lists(1000, 600));

        Assert.Equal([50, 51], _w.Trimmed); // 50 은 비운 뒤 20 MiB 에서 100 MiB 로 256 MiB 이상 늘지 않아 건너뜀
        Assert.True(Logged("trimmed again 1 processes (280 MiB reclaimed of 300 MiB working set)"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("0 regained and 0 at the limit of 3 trims and 1 not grown skipped"), string.Join(" | ", _log.Lines));
    }

    // 시작 뒤 처음 5분의 30초 점검: 500 MiB 짜리 프로세스를 count 개 만들고 부족분을 needMib 로 고정해 (비워도 가용이 오르지 않음) 점검마다 두 개씩 새로 비우게 함.
    private BackgroundYield EarlyWindowSession(int count, long needMib = 600)
    {
        for (int i = 0; i < count; i++)
        {
            _ = _w.Add(50 + i, $"big{i}.exe", wsMib: 500);
        }

        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => 16384 - needMib;
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        return y;
    }

    // 시작 뒤 seconds 초 시점의 30초 틱 (50 번 프로세스의 작업 집합을 정하면 그 값으로).
    private void TickSeconds(BackgroundYield y, int seconds, long repurposedMib, long? wsMib = null, IReadOnlyList<(int Pid, string Exe)>? snapshot = null)
    {
        _w.Now = _w.Start + TimeSpan.FromSeconds(seconds);
        if (wsMib is { } ws)
        {
            _w.Procs[50].Ws = ws * Mib;
        }

        _w.ListsNow = Lists(1000, repurposedMib);
        y.Tick(snapshot ?? _w.Snapshot());
    }

    [Fact]
    public void TheRetrimDecisionRunsOnEvery30SecondTickForTheFirstFiveMinutesAndOnlyEveryTwoMinutesAfterThat()
    {
        BackgroundYield y = EarlyWindowSession(40);
        Assert.Equal(2, _w.Trimmed.Count); // 시작에서 두 개

        for (int sec = 30; sec <= 270; sec += 30) // 120 초와 240 초는 2분 유지가 도는 틱 (같은 최소 간격으로 판단)
        {
            TickSeconds(y, sec, 600L * sec / 30);
            Assert.Equal(2 + (sec / 30 * 2), _w.Trimmed.Count);
        }

        int total = _w.Trimmed.Count;
        foreach (int sec in new[] { 300, 330 })
        {
            TickSeconds(y, sec, 600L * sec / 30); // 5분 뒤: 30초 점검이 없음
            Assert.Equal(total, _w.Trimmed.Count);
        }

        TickSeconds(y, 360, 600L * 360 / 30); // 2분 유지: 마지막 2분 유지 (240) 뒤 2분이라 판단이 돎 (30초 점검의 비우기 (270) 는 2분 유지의 간격에 들지 않음)
        Assert.Equal(total + 2, _w.Trimmed.Count);
        foreach (int sec in new[] { 390, 420, 450 })
        {
            TickSeconds(y, sec, 600L * sec / 30);
            Assert.Equal(total + 2, _w.Trimmed.Count);
        }

        TickSeconds(y, 480, 600L * 480 / 30);
        Assert.Equal(total + 4, _w.Trimmed.Count); // 다음 2분 유지
    }

    [Fact]
    public void AnotherBeginInTheActiveSessionStartsTheFiveMinuteWindowAgain()
    {
        BackgroundYield y = EarlyWindowSession(40);
        TickSeconds(y, 30, 600);
        Assert.Equal(4, _w.Trimmed.Count);
        TickSeconds(y, 330, 0); // 5분이 지남 (2분 유지는 캐시 재사용이 없어 건너뜀)
        Assert.Equal(4, _w.Trimmed.Count);

        _w.Now = _w.Start + TimeSpan.FromSeconds(400);
        y.Begin("another executable started", settle: false);
        Assert.Equal(6, _w.Trimmed.Count);

        TickSeconds(y, 430, 1200); // 새 시작 뒤 30초: 처음 시작에서는 430 초라 5분 밖
        Assert.Equal(8, _w.Trimmed.Count);
    }

    [Fact]
    public void AnEarlyCheckDoesNotTrimWhenTheCacheWasRepurposedByLessThan512MibAndCountsTheReuseSinceTheLastDecision()
    {
        BackgroundYield y = EarlyWindowSession(10);

        TickSeconds(y, 30, 511);
        Assert.Equal(2, _w.Trimmed.Count);
        Assert.True(Logged("cache repurposed 511 MiB since the last check, less than 512 MiB"), string.Join(" | ", _log.Lines));

        TickSeconds(y, 60, 512); // 기준점은 판단까지 간 때만 새로 잡으므로 재사용이 쌓여 같은 조건 (512 MiB 이상) 을 지남
        Assert.Equal(4, _w.Trimmed.Count);
    }

    [Fact]
    public void AnEarlyCheckAlsoWaitsAtLeastTheShortIntervalAfterTheLastTrim()
    {
        BackgroundYield y = EarlyWindowSession(10);

        _w.Now = _w.Start + TimeSpan.FromSeconds(10);
        _w.ListsNow = Lists(1000, 600);
        y.Tick(_w.Snapshot()); // 시작 비우기 뒤 10초 (틱이 앞당겨 불린 경우)

        Assert.Equal(2, _w.Trimmed.Count);
        Assert.True(Logged("not trimmed, condition not met (10 s since the last trim, less than 28 s)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ATargetTrimmedWithinTheLastTwoMinutesIsNotTrimmedAgainByTheShortChecksAndTheLimitOfThreeTrimsStillHolds()
    {
        _w.Avail = () => 10000; // 비워도 가용이 오르지 않아 회차마다 부족분이 같음
        BackgroundYield y = RunningSession(Lists(1000, 0), 6000);

        for (int sec = 30; sec <= 90; sec += 30)
        {
            TickSeconds(y, sec, 600L * sec / 30, 2000); // 비운 직후보다 1980 MiB 늘었지만 회수량 5980 의 절반 미만
            Assert.Single(_w.Trimmed);
        }

        Assert.True(Logged("1 trimmed less than 120 s ago"), string.Join(" | ", _log.Lines));
        TickSeconds(y, 120, 2400, 2000); // 2분: 두 번째
        Assert.Equal([50, 50], _w.Trimmed);

        for (int sec = 150; sec <= 210; sec += 30)
        {
            TickSeconds(y, sec, 600L * sec / 30, 1000); // 회수량 1980 의 절반 (990) 미만
            Assert.Equal(2, _w.Trimmed.Count);
        }

        TickSeconds(y, 240, 4800, 1000); // 세 번째
        Assert.Equal([50, 50, 50], _w.Trimmed);

        for (int sec = 270; sec <= 480; sec += 30)
        {
            TickSeconds(y, sec, 600L * sec / 30, 400); // 회수량 980 의 절반 (490) 미만이고 뚜렷이 늘었지만 이미 세 번
        }

        Assert.Equal([50, 50, 50], _w.Trimmed);
        Assert.True(Logged("not trimmed, no candidates (0 regained processes, 1 at the limit of 3 trims"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void TheSessionLimitOnWhatWasEmptiedAlsoHoldsInTheShortChecks()
    {
        _w.PhysicalRam = 2048 * Mib; // 세션 누적 상한 1024 MiB, 하한 4096 MiB
        _w.Avail = () => 10000;
        for (int pid = 50; pid < 56; pid++)
        {
            _ = _w.Add(pid, $"big{pid}.exe", wsMib: 600);
        }

        _ = _w.Add(10, "cod.exe");
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        Assert.Equal([50, 51], _w.Trimmed); // 600 + 600 >= 1024 라 셋째부터는 비우지 않음

        for (int sec = 30; sec <= 270; sec += 30)
        {
            TickSeconds(y, sec, 600L * sec / 30);
        }

        Assert.Equal([50, 51], _w.Trimmed);
        Assert.True(Logged("not trimmed, session limit reached (1200 MiB of working sets emptied in this session, limit 1024 MiB)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void AnIncompleteProcessListInAShortCheckDoesNotClearTheTrimRecordAndANumberTakenOverIsNotTheSameTarget()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0), 2000);
        YieldWorld.Proc big = _w.Procs[50];
        _ = _w.Procs.Remove(50);
        TickSeconds(y, 30, 600); // 열거가 모자란 틱: 기록은 목록에 없다는 이유로 지우지 않음
        _w.Procs[50] = big;
        big.Ws = 1500 * Mib; // 비운 직후 (20) 보다 1480 MiB 늘어 회수량 (1980) 의 절반 이상
        _ = _w.Add(99, "late.exe", wsMib: 600);

        TickSeconds(y, 60, 1200);
        TickSeconds(y, 90, 1800);
        Assert.Single(_w.Trimmed);
        Assert.DoesNotContain(99, _w.Touched); // 30초 점검은 새 프로세스를 고르거나 낮추거나 열지 않음 (2분 유지의 일)

        TickSeconds(y, 120, 2400); // 2분 유지: 다시 고른 50 은 남아 있던 기록으로 되찬 대상이라 건너뜀, 99 는 새로 고름
        Assert.Equal([50, 99], _w.Trimmed);
        Assert.True(Logged("1 regained and 0 at the limit"), string.Join(" | ", _log.Lines));

        _w.Procs[50].Created = 5000; // 같은 이름의 새 프로세스가 번호를 이어받음
        _w.Procs[50].Ws = 700 * Mib;
        TickSeconds(y, 150, 3000);
        Assert.Equal([50, 99], _w.Trimmed); // 30초 점검은 옛 대상과 생성 시각이 달라 같은 대상으로 보지 않고 새로 고르지도 않음
        TickSeconds(y, 240, 4200);
        Assert.Equal([50, 99, 50], _w.Trimmed); // 2분 유지가 새 프로세스로 고르면 처음 비우는 대상 (낡은 기록의 되참 표시를 물려받지 않음)
    }

    [Fact]
    public void TheShortChecksReadNothingBeyondTheListsAndTheTrimRecordsWhenNothingNeedsTrimming()
    {
        BackgroundYield y = EarlyWindowSession(10);
        _w.Described.Clear();
        _w.Avail = () => 40000; // 충분

        TickSeconds(y, 30, 600);
        TickSeconds(y, 60, 1200);

        Assert.Equal(2, _w.Trimmed.Count);
        Assert.Equal([50, 51, 50, 51], _w.Described); // 비운 두 대상의 되참 판정을 위한 조회 권한 읽기뿐
        Assert.Equal(10, _w.Sets.Count); // 우선순위를 새로 쓰지 않음 (시작에서 낮춘 열 개 그대로)
    }

    [Fact]
    public void ASecondMaintenanceAfterZeroAttemptShortChecksIsNotHeldBackByThemAndTrimsANewProgramLikeBefore()
    {
        BackgroundYield y = EarlyWindowSession(2); // 시작에서 둘 다 비움: 30초 점검은 후보가 없어 시도 0건
        for (int sec = 30; sec <= 270; sec += 30)
        {
            TickSeconds(y, sec, 600L * sec / 30);
        }

        Assert.Equal(2, _w.Trimmed.Count);
        _ = _w.Add(60, "late.exe", wsMib: 500); // 5분 뒤에 새로 뜸
        TickSeconds(y, 300, 600L * 300 / 30);
        TickSeconds(y, 330, 600L * 330 / 30);

        TickSeconds(y, 360, 600L * 360 / 30); // 마지막 2분 유지 (240) 뒤 2분: 270 초 점검이 시도 0건으로 시각을 옮기지 않았으므로 판단이 돎

        Assert.Equal([50, 51, 60], _w.Trimmed);
    }

    [Fact]
    public void AMaintenanceInTheFirstFiveMinutesStillWaitsTwoMinutesSinceTheStartEvenWhenShortChecksAlreadyTrimmed()
    {
        BackgroundYield y = EarlyWindowSession(40);
        TickSeconds(y, 30, 600); // 30초 점검이 비움 (시각은 따로 적힘)
        TickSeconds(y, 60, 1200);
        TickSeconds(y, 90, 1800);
        Assert.Equal(8, _w.Trimmed.Count);

        TickSeconds(y, 120, 2400); // 2분 유지: 시작 (0) 뒤 2분이라 판단하고, 대상별 2분 제한은 대상마다 따로 보므로 새 대상을 비움

        Assert.Equal(10, _w.Trimmed.Count);
    }

    [Fact]
    public void TheCacheReuseOfAMaintenanceIsCountedSinceTheLastMaintenanceEvenWhenShortChecksSawEnoughMemory()
    {
        BackgroundYield y = EarlyWindowSession(10);
        _w.Avail = () => 40000; // 충분
        for (int sec = 30; sec <= 120; sec += 30)
        {
            TickSeconds(y, sec, 0);
        }

        for (int sec = 150; sec <= 210; sec += 30)
        {
            TickSeconds(y, sec, 600); // 재사용 600 MiB 이지만 메모리가 충분해 비우지 않음
        }

        Assert.Equal(2, _w.Trimmed.Count);
        _w.Avail = () => 16384 - 600; // 부족해짐 (재사용은 더 늘지 않음)

        TickSeconds(y, 240, 600); // 2분 유지: 직전 2분 유지 (120) 이후 600 MiB 재사용이라 main 과 같이 비움

        Assert.Equal(4, _w.Trimmed.Count);
    }

    [Fact]
    public void AShortCheckThatFoundEnoughMemoryKeepsTheReuseItSawForTheNextShortCheck()
    {
        BackgroundYield y = EarlyWindowSession(10);
        _w.Avail = () => 40000;
        TickSeconds(y, 30, 0);
        TickSeconds(y, 60, 0);
        TickSeconds(y, 90, 0);
        TickSeconds(y, 120, 0);
        TickSeconds(y, 150, 600); // 재사용 600 MiB, 메모리 충분
        Assert.Equal(2, _w.Trimmed.Count);
        _w.Avail = () => 16384 - 600;

        TickSeconds(y, 180, 600); // 추가 재사용 없이 부족해짐: 30초 점검의 기준점은 옮겨지지 않았으므로 쌓인 600 MiB 로 판단

        Assert.Equal(4, _w.Trimmed.Count);
        Assert.True(Logged("cache repurposed 600 MiB in 180 s"), string.Join(" | ", _log.Lines)); // 로그의 구간은 실제 비교 구간 (시작부터)
    }

    [Fact]
    public void AFailedMemoryListReadKeepsTheShortChecksReferenceAndOnlyTheMaintenanceLosesIts()
    {
        BackgroundYield y = EarlyWindowSession(10);
        TickSeconds(y, 30, 0);
        TickSeconds(y, 60, 0);
        TickSeconds(y, 90, 0);
        _w.Now = _w.Start + TimeSpan.FromSeconds(120);
        _w.ListsNow = null;
        y.Tick(_w.Snapshot()); // 2분 유지가 통계를 읽지 못함: 2분 유지의 기준점은 지워지고 30초 점검의 기준점은 그대로
        Assert.Equal(2, _w.Trimmed.Count);

        TickSeconds(y, 150, 600);
        Assert.Equal(4, _w.Trimmed.Count); // 30초 점검은 시작의 기준점으로 600 MiB 를 봄

        TickSeconds(y, 180, 600);
        TickSeconds(y, 210, 600);
        TickSeconds(y, 240, 1200); // 2분 유지: 비교할 이전 값이 없어 이번 값을 기준으로만 삼음
        Assert.Equal(4, _w.Trimmed.Count);
        Assert.True(Logged("no earlier reading of the memory lists to compare with"), string.Join(" | ", _log.Lines));

        TickSeconds(y, 270, 1200 + 600); // 30초 점검: 150 초의 비우기 이후 쌓인 재사용 (600 MiB 이상)
        Assert.Equal(6, _w.Trimmed.Count);
    }

    [Fact]
    public void AShortCheckSkipsATargetThatBecameExcludedWithoutRestoringItsPriorityAndTheNextMaintenanceRestoresIt()
    {
        BackgroundYield y = EarlyWindowSession(10);
        Assert.Equal(1, _w.Procs[52].Priority); // 시작에서 낮춤
        int stateWrites = _w.StateWrites;
        _settings = _settings with { Games = [Cod(), Games.Make("late", "big2.exe")] }; // 세션 중 그 실행 파일이 게임으로 등록됨
        _w.Described.Clear();

        TickSeconds(y, 30, 600);

        Assert.DoesNotContain(52, _w.Trimmed);
        Assert.Equal(4, _w.Trimmed.Count); // 제외된 대상만 건너뛰고 다른 대상을 비움
        Assert.DoesNotContain(52, _w.Described); // 열지도 않음
        Assert.Equal(1, _w.Procs[52].Priority); // 되돌리기는 2분 유지의 일
        Assert.Equal(stateWrites, _w.StateWrites);

        TickSeconds(y, 60, 1200);
        TickSeconds(y, 90, 1800);
        Assert.DoesNotContain(52, _w.Trimmed);
        TickSeconds(y, 120, 2400); // 2분 유지

        Assert.Equal(5, _w.Procs[52].Priority);
        Assert.DoesNotContain(52, _w.Trimmed);
    }

    [Fact]
    public void AnotherBeginAfterTheSessionLimitWasReachedDoesNotResetTheLimit()
    {
        _w.PhysicalRam = 2048 * Mib;
        _w.Avail = () => 10000;
        for (int pid = 50; pid < 56; pid++)
        {
            _ = _w.Add(pid, $"big{pid}.exe", wsMib: 600);
        }

        _ = _w.Add(10, "cod.exe");
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        Assert.Equal([50, 51], _w.Trimmed);

        _w.Now = _w.Start + TimeSpan.FromSeconds(100);
        y.Begin("another executable started", settle: false); // 세션 누적량과 대상별 기록은 이 경로가 다시 돌아도 초기화되지 않음

        Assert.Equal([50, 51], _w.Trimmed);
    }

    [Fact]
    public void WhenNoWorkingSetOfTheSparedProcessesCouldBeReadTheLogSaysSoInsteadOfZeroMiB()
    {
        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => 40000;
        for (int pid = 60; pid < 63; pid++)
        {
            _ = _w.Add(pid, $"busy{pid}.exe", wsMib: 100);
        }

        BackgroundYield y = Make();
        _w.UsageFails = true; // 표본을 읽지 못하면 모두 쓰고 있는 것으로 봄 (판정할 수 없음) 이고 작업 집합도 모름

        y.Begin("game started", settle: false);
        y.End();

        Assert.True(Logged("3 in-use processes spared (working set unreadable, memory priority set below normal for 3 of them)"), string.Join(" | ", _log.Lines));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("in-use processes spared in this session", StringComparison.Ordinal)); // 기억한 이름이 없으면 끝 줄도 없음
    }

    [Fact]
    public void TheSparedProcessesWorkingSetIsLoggedAtTheStartAndInTheRetrimLinesAndTheLargestNamesOnceAtTheEnd()
    {
        for (int pid = 50; pid < 60; pid++)
        {
            _ = _w.Add(pid, $"big{pid}.exe", wsMib: 500);
        }

        _ = _w.Add(10, "cod.exe");
        (int Pid, string Exe, long Mib)[] busy = [(60, "chrome.exe", 300), (61, "chrome.exe", 200), (62, "obs.exe", 150), (63, "discord.exe", 120), (64, "n64.exe", 100), (65, "n65.exe", 90), (66, "n66.exe", 80), (67, "reused.exe", 500)];
        foreach ((int pid, string exe, long mib) in busy)
        {
            _ = _w.Add(pid, exe, wsMib: mib);
        }

        _w.DescribedCreated[67] = 777; // 표본의 생성 시각과 대상의 생성 시각이 달라 (번호를 이어받은 다른 프로세스) 같은 대상의 값으로 치지 않음
        _w.Avail = () => 16384 - 600;
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        foreach ((int pid, _, long mib) in busy)
        {
            _w.Procs[pid].CpuTicks = 60 * Second / 10; // 쓰고 있음
            _w.Procs[pid].UsageWs = mib * Mib;
        }

        y.Begin("game started", settle: false);

        Assert.True(Logged("8 in-use processes spared (1040 MiB working set, 1 without a reading"), string.Join(" | ", _log.Lines)); // 67 은 수에는 세고 합에는 더하지 않으며 읽지 못한 수로 보임
        TickSeconds(y, 30, 600);
        Assert.True(Logged("trimmed again 2 processes"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("8 in-use processes spared (1040 MiB working set, 1 without a reading), available"), string.Join(" | ", _log.Lines));

        y.End();

        Assert.True(Logged("background yield: in-use processes spared in this session, largest working set seen per name (MiB): chrome.exe 500, obs.exe 150, discord.exe 120, n64.exe 100, n65.exe 90, 1 other names 80"), string.Join(" | ", _log.Lines));
        Assert.Single(_log.Lines, l => l.Contains("in-use processes spared in this session", StringComparison.Ordinal));
    }

    [Fact]
    public void TheNamesRememberedForTheEndLineAreBoundedAndTheOverflowIsMarkedWithAPlus()
    {
        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => 40000; // 비우기 없이 시작 줄만
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        for (int i = 0; i < 300; i++)
        {
            YieldWorld.Proc p = _w.Add(1000 + i, $"p{i}.exe", wsMib: 10);
            (p.CpuTicks, p.UsageWs) = (60 * Second / 10, (i + 1) * Mib);
        }

        y.Begin("game started", settle: false);
        y.End();

        Assert.True(Logged("300 in-use processes spared"), string.Join(" | ", _log.Lines));
        Assert.True(Logged(", 251+ other names "), string.Join(" | ", _log.Lines)); // 256 개까지 기억하고 그중 다섯을 이름으로 보임
    }

    [Fact]
    public void TheEndLineForTheSparedProcessesRanksByTheLargestFirstAndNamesTheRestOnlyWhenThereAreMoreThanFive()
    {
        Assert.Null(BackgroundYield.SparedSummary(new Dictionary<string, long>(), overflow: false));
        var five = new Dictionary<string, long> { ["b.exe"] = 30L << 20, ["a.exe"] = 30L << 20, ["c.exe"] = 40L << 20, ["d.exe"] = 5L << 20, ["e.exe"] = 1L << 20 };
        Assert.Equal("background yield: in-use processes spared in this session, largest working set seen per name (MiB): c.exe 40, a.exe 30, b.exe 30, d.exe 5, e.exe 1", BackgroundYield.SparedSummary(five, overflow: false)); // 같은 값은 이름 순
        Assert.EndsWith(", 0+ other names 0", BackgroundYield.SparedSummary(five, overflow: true), StringComparison.Ordinal);
        five["f.exe"] = 2L << 20;
        Assert.EndsWith("d.exe 5, f.exe 2, 1 other names 1", BackgroundYield.SparedSummary(five, overflow: false), StringComparison.Ordinal);
    }

    [Fact]
    public void PressureDecisionsAreMadeFromValuesAlone()
    {
        Assert.Equal(4096L << 20, YieldPressure.TargetHeadroomBytes(8L << 30));
        Assert.Equal(8L << 30, YieldPressure.TargetHeadroomBytes(32L << 30));
        Assert.Equal(0, YieldPressure.ShortfallBytes(16L << 30, 8L << 30, 8L << 30)); // 가용 16 GiB - 게임 8 GiB = 하한: 모자라지 않음
        Assert.Equal(1L << 30, YieldPressure.ShortfallBytes(15L << 30, 8L << 30, 8L << 30)); // 모자라는 만큼만
        Assert.Equal(0, YieldPressure.ShortfallBytes(40L << 30, 8L << 30, 8L << 30)); // 남아도 음수가 되지 않음
        Assert.Equal(4L << 30, YieldPressure.ShortfallBytes(8L << 30, 0, 12L << 30)); // 게임이 이미 가져갔으면 하한만 봄
        Assert.False(YieldPressure.ShouldRetrim(TimeSpan.FromSeconds(119), 600L << 20));
        Assert.False(YieldPressure.ShouldRetrim(TimeSpan.FromMinutes(2), (512L << 20) - 1));
        Assert.False(YieldPressure.ShouldRetrim(TimeSpan.FromMinutes(2), null));
        Assert.True(YieldPressure.ShouldRetrim(TimeSpan.FromMinutes(2), 512L << 20));
        Assert.True(YieldPressure.ShouldRetrim(TimeSpan.FromSeconds(30), 512L << 20, BackgroundYield.EarlyRetrimEvery)); // 처음 5분의 간격
        Assert.False(YieldPressure.ShouldRetrim(TimeSpan.FromSeconds(27), 600L << 20, BackgroundYield.EarlyRetrimEvery));
        Assert.False(YieldPressure.ShouldRetrim(TimeSpan.FromSeconds(30), (512L << 20) - 1, BackgroundYield.EarlyRetrimEvery)); // 재사용 조건은 그대로
        Assert.True(YieldPressure.RegainedHalf(240, 480));
        Assert.False(YieldPressure.RegainedHalf(239, 480));
        Assert.False(YieldPressure.RegainedHalf(100, 0)); // 회수량이 0 이면 판정하지 않음
        Assert.True(YieldPressure.GrewMarkedly(276L << 20, 20L << 20));
        Assert.False(YieldPressure.GrewMarkedly(275L << 20, 20L << 20)); // 256 MiB 미만 증가
        Assert.False(YieldPressure.GrewMarkedly(600L << 20, 400L << 20)); // 2배 미만
    }

    [Fact]
    public void MemoryListSummaryAddsFreeAndLowPriorityStandbyAsHeadroomAndSumsCacheReuse()
    {
        var v = new nuint[22];
        (v[0], v[1], v[2]) = (10, 20, 7); // zero, free, modified
        for (int i = 0; i < 8; i++)
        {
            (v[5 + i], v[13 + i]) = ((nuint)(100 * (i + 1)), (nuint)(1000 * (i + 1)));
        }

        MemoryLists lists = MemoryListInfo.Summarize(v, 4096);

        Assert.Equal(7 * 4096L, lists.ModifiedBytes); // 수정된 페이지 목록
        Assert.Equal((10 + 20 + 100 + 200 + 300 + 400 + 500) * 4096L, lists.HeadroomBytes); // 우선순위 0~4 만
        Assert.Equal((6000 + 7000 + 8000) * 4096L, lists.CacheRepurposedBytes); // 우선순위 5~7 만
        Assert.Equal((600 + 700 + 800) * 4096L, lists.CacheStandbyBytes); // 우선순위 5~7 만
    }

    private const long Second = 10_000_000; // FILETIME 한 단위는 100ns

    // 첫 낮추기 (가짜 시계의 시작) 뒤 seconds 초에 parent 의 자식으로 떠서 낮은 값을 물려받은 프로세스. 낮추기 전 (seconds 가 음수) 이면 원래부터 낮은 값으로 뜬 것.
    private YieldWorld.Proc Spawn(int pid, string exe, int parent, int seconds)
    {
        YieldWorld.Proc p = _w.Add(pid, exe, priority: 1);
        (p.Io, p.Cpu) = (1, 0x4000); // 낮춘 부모에게서 물려받은 값
        (p.Parent, p.Created) = (parent, _w.Start.ToFileTime() + (seconds * Second));
        return p;
    }

    private BackgroundYield RunningYield()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        return y;
    }

    private void MaintainAt(BackgroundYield y, int minute)
    {
        _w.Now = _w.Start + TimeSpan.FromMinutes(minute);
        y.Tick(_w.Snapshot());
    }

    [Fact]
    public void WindowsFolderChildrenAndTheirDescendantsOfALoweredProcessAreRestoredAtTheEndButNeverLoweredOrTrimmed()
    {
        BackgroundYield y = RunningYield();
        YieldWorld.Proc shell = Spawn(60, "cmd.exe", 50, 20);
        (shell.Path, shell.Ws) = (@"C:\Windows\System32\cmd.exe", 500 * Mib);
        _ = Spawn(61, "git.exe", 60, 40); // Windows 폴더의 자식이 띄운 손자
        _w.Procs[62] = new YieldWorld.Proc { Exe = "conhost.exe", Path = @"C:\Windows\System32\conhost.exe", Priority = 1, Io = 1, Cpu = 0x4000, Parent = 61, Created = _w.Start.ToFileTime() + (60 * Second) };

        MaintainAt(y, 2);

        Assert.Equal([(50, 1)], _w.Sets); // Windows 폴더의 자식도 새로 낮추지는 않음
        Assert.Equal([(50, 1)], _w.IoSets);
        Assert.DoesNotContain(60, _w.Trimmed);
        Assert.Contains("\"pid\": 62", _w.State, StringComparison.Ordinal);
        _ = _w.Procs.Remove(10);

        y.End();

        Assert.Equal([5, 5, 5, 5], new[] { 50, 60, 61, 62 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Equal([2, 2, 2, 2], new[] { 50, 60, 61, 62 }.Select(pid => _w.Procs[pid].Io));
        Assert.Null(_w.State);
    }

    [Fact]
    public void AWindowsFolderProcessThatIsNotAnInheritingChildOfALoweredProcessIsNeverWritten()
    {
        BackgroundYield y = RunningYield();
        _ = _w.Add(64, "svchost.exe", path: @"C:\Windows\System32\svchost.exe", wsMib: 500); // 부모가 기록에 없음
        _ = Spawn(65, "robocopy.exe", 4000, 20).Path = @"C:\Windows\System32\robocopy.exe"; // 모르는 부모
        YieldWorld.Proc own = _w.Add(66, "tool.exe", path: @"C:\Windows\System32\tool.exe");
        (own.Parent, own.Created) = (50, _w.Start.ToFileTime() + (20 * Second)); // 낮춘 부모의 자식이지만 스스로 값이 보통 (물려받지 않음)

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.DoesNotContain(_w.Sets, s => s.Pid is 64 or 65 or 66);
        Assert.DoesNotContain(_w.IoSets, s => s.Pid is 64 or 65 or 66);
        Assert.DoesNotContain(64, _w.Trimmed);
        Assert.Equal([5, 1, 5], new[] { 64, 65, 66 }.Select(pid => _w.Procs[pid].Priority));
    }

    [Fact]
    public void GameLauncherAntiCheatSessionZeroAndGameFolderChildrenOfALoweredProcessAreNeverReadOrWritten()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(66, "cod.exe", 50, 20); // 등록 게임
        _ = Spawn(67, "steam.exe", 50, 20); // 런처
        _ = Spawn(68, "vgtray.exe", 50, 20); // 안티치트
        Spawn(69, "svc.exe", 50, 20).Session = 0; // 세션 0
        _ = Spawn(70, "x.exe", 50, 20).Path = @"D:\Games\cod\bin\x.exe"; // 게임 폴더 아래
        _ = Spawn(71, "y.exe", 50, 20).Path = @"C:\Program Files\EasyAntiCheat\y.exe"; // 안티치트 폴더 아래

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        int[] kids = [66, 67, 68, 69, 70, 71];
        Assert.DoesNotContain(_w.Touched, pid => pid is >= 66 and <= 69);
        Assert.DoesNotContain(_w.Sets.Concat(_w.IoSets), s => kids.Contains(s.Pid));
        Assert.DoesNotContain(_w.PriorityReads.Concat(_w.IoReads), pid => kids.Contains(pid));
        Assert.Equal([1, 1, 1, 1, 1, 1], kids.Select(pid => _w.Procs[pid].Priority));
    }

    [Fact]
    public void WhenTheStateFileWriteFailsAChildFoundThatMomentIsStillRestoredAtTheEnd()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
        _ = _w.Add(70, "late.exe", wsMib: 500); // 새로 낮추려던 것은 기록 없이 낮추지 않음
        _w.WriteFails = true;

        MaintainAt(y, 2);

        Assert.Equal([5, 2], new[] { _w.Procs[70].Priority, _w.Procs[70].Io });
        _w.WriteFails = false;
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([5, 2], new[] { _w.Procs[60].Priority, _w.Procs[60].Io });
        Assert.Null(_w.State);
    }

    [Fact]
    public void ARestartedServiceAlsoRestoresChildrenStartedAfterTheLastRecordButNotOnesCreatedBeforeTheParentWasLowered()
    {
        _ = RunningYield();
        Assert.Contains("lowered_at", _w.State, StringComparison.Ordinal);
        _ = Spawn(60, "kid.exe", 50, 150); // 마지막 기록 뒤 (서비스가 내려가 있던 동안 포함)
        _ = Spawn(61, "grandkid.exe", 60, 160);
        _ = Spawn(62, "old.exe", 50, -30); // 부모가 낮춰지기 전부터 낮았음

        Make().Recover();

        Assert.Equal([5, 5, 5], new[] { 50, 60, 61 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Equal([2, 2, 2], new[] { 50, 60, 61 }.Select(pid => _w.Procs[pid].Io));
        Assert.Equal([1, 1], new[] { _w.Procs[62].Priority, _w.Procs[62].Io });
        Assert.Null(_w.State);
        Assert.True(Logged("restored memory priority for 3 processes left by the previous run, I/O priority for 3"));
    }

    [Fact]
    public void AChildThatCombinesItsOwnLoweringWithAnInheritedSideKeepsTheEarlierTimeSoItsOwnChildIsFound()
    {
        BackgroundYield y = RunningYield();
        YieldWorld.Proc kid = Spawn(60, "kid.exe", 50, 20);
        kid.Priority = 5; // 메모리는 스스로 올려 직접 낮추고 I/O 는 물려받음
        _ = Spawn(61, "grandkid.exe", 60, 40).Priority = 5;

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal(2, _w.Procs[61].Io);
        Assert.Equal(2, _w.Procs[60].Io);
    }

    [Fact]
    public void WhenOnlyTheIoSettingIsOffAndTheRestoreKeepsFailingItIsTriedOnceAndTheEndRetries()
    {
        BackgroundYield y = RunningYield();
        _ = _w.IoSetFails.Add(50);
        _settings = _settings with { Memory = new MemorySettings(true, true, false, true) };

        MaintainAt(y, 1);
        MaintainAt(y, 2);
        MaintainAt(y, 3);

        Assert.Equal(1, _log.Lines.Count(l => l.Contains("(setting turned off)", StringComparison.Ordinal)));
        Assert.Equal(1, _w.IoSets.Count(s => s.Priority == 2));

        _ = _w.IoSetFails.Remove(50);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal(2, _w.Procs[50].Io);
        Assert.Null(_w.State);
    }

    // 낮춘 부모 (pid 50) 가 끝나고 같은 pid 를 대상이 아닌 프로세스가 다시 씀. 그 프로세스가 띄운 낮은 값의 자식은 Windows 폴더 하나, 일반 폴더 하나.
    private BackgroundYield ReusedParentPid(string exe, uint session)
    {
        BackgroundYield y = RunningYield();
        _ = _w.Procs.Remove(50);
        _w.Add(50, exe, session: session).Created = _w.Start.ToFileTime() + (60 * Second);
        _ = Spawn(60, "cmd.exe", 50, 200).Path = @"C:\Windows\System32\cmd.exe";
        _ = Spawn(61, "tool.exe", 50, 200);
        return y;
    }

    [Theory]
    [InlineData("svchost.exe", 0u)]
    [InlineData("cod.exe", 1u)]
    [InlineData("steam.exe", 1u)]
    public void ChildrenOfAProcessThatReusedTheEndedParentsPidAreNotTakenAsInheritedAtTheEnd(string exe, uint session)
    {
        BackgroundYield y = ReusedParentPid(exe, session);

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([1, 1, 1, 1], new[] { 60, 61 }.SelectMany(pid => new[] { _w.Procs[pid].Priority, _w.Procs[pid].Io }));
        Assert.DoesNotContain(_w.Sets.Concat(_w.IoSets), s => s.Pid is 60 or 61);
    }

    [Theory]
    [InlineData("svchost.exe", 0u)]
    [InlineData("cod.exe", 1u)]
    public void ChildrenOfAProcessThatReusedTheEndedParentsPidAreNotTakenAsInheritedByRecover(string exe, uint session)
    {
        _ = ReusedParentPid(exe, session);

        Make().Recover();

        Assert.Equal([1, 1, 1, 1], new[] { 60, 61 }.SelectMany(pid => new[] { _w.Procs[pid].Priority, _w.Procs[pid].Io }));
        Assert.DoesNotContain(_w.Sets.Concat(_w.IoSets), s => s.Pid is 60 or 61);
    }

    [Fact]
    public void RecoverAfterARebootDoesNotUseTheFilesPidsAsParents()
    {
        _ = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 200);
        _w.Boot = _w.Start + TimeSpan.FromDays(1); // 파일은 재부팅 앞에 적힘

        Make().Recover();

        Assert.Equal([1, 1], new[] { _w.Procs[60].Priority, _w.Procs[60].Io });
        Assert.Equal(5, _w.Procs[50].Priority); // 같은 프로세스 (만든 시각 같음) 면 그 항목 자체는 되돌림
    }

    [Fact]
    public void AChildThatEnteredBackgroundModeItselfIsNotTakenAsInheritedForMemoryEither()
    {
        BackgroundYield y = RunningYield();
        _w.Procs[61] = new YieldWorld.Proc { Exe = "bg.exe", Priority = 1, Io = 0, Parent = 50, Created = _w.Start.ToFileTime() + (20 * Second) };

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([1, 0], new[] { _w.Procs[61].Priority, _w.Procs[61].Io });
    }

    [Fact]
    public void AWindowsFolderChildThatAlsoHitsAnotherPathRuleOrWhosePathCannotBeReadIsNeverReadOrWritten()
    {
        _w.KnownFolders = [@"C:\Windows\Temp\MyGame"];
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "g.exe", 50, 20).Path = @"C:\Windows\Temp\MyGame\g.exe"; // Windows 폴더 아래이면서 알려진 게임 폴더
        _ = Spawn(61, "cmd.exe", 50, 20).Path = @"C:\Windows\System32\cmd.exe";
        _ = _w.DescribeFails.Add(61); // 경로를 못 읽음

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.DoesNotContain(_w.PriorityReads.Concat(_w.IoReads), pid => pid is 60 or 61);
        Assert.DoesNotContain(_w.Sets.Concat(_w.IoSets), s => s.Pid is 60 or 61);
        Assert.Equal([1, 1, 1, 1], new[] { 60, 61 }.SelectMany(pid => new[] { _w.Procs[pid].Priority, _w.Procs[pid].Io }));
    }

    [Fact]
    public void TheMaintenanceRetrimDoesNotOpenWindowsFolderProgramsAgain()
    {
        BackgroundYield y = RunningSession(Lists(1000, 10_000), 2000);
        _ = _w.Add(70, "svchost.exe", path: @"C:\Windows\System32\svchost.exe", wsMib: 500);

        TickAt(y, 2, 400, Lists(1000, 10_000));
        TickAt(y, 4, 400, Lists(1000, 10_000 + 600));
        TickAt(y, 6, 100, Lists(1000, 10_000 + 1300));

        Assert.True(_w.Trimmed.Count > 1); // 다시 비우기가 일어남
        Assert.DoesNotContain(70, _w.Trimmed);
        Assert.Equal(1, _w.Described.Count(pid => pid == 70));
    }

    [Fact]
    public void OnlyNormalIoPriorityIsLoweredToLowAndRestoredAtTheEndWhileOtherValuesAreLeftAlone()
    {
        _ = _w.Add(50, "normal.exe");
        _w.Add(51, "low.exe").Io = 1;
        _w.Add(52, "high.exe").Io = 3;
        _w.Add(53, "verylow.exe").Io = 0;
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.Equal([(50, 1)], _w.IoSets);
        Assert.Equal(1, _w.Procs[50].Io);
        Assert.Equal([1, 3, 0], new[] { 51, 52, 53 }.Select(pid => _w.Procs[pid].Io));
        Assert.Contains("\"io_priority\": 2", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("memory priority lowered for 4, I/O priority lowered for 1"));

        y.End();

        Assert.Equal([(50, 1), (50, 2)], _w.IoSets);
        Assert.Equal([2, 1, 3, 0], new[] { 50, 51, 52, 53 }.Select(pid => _w.Procs[pid].Io));
        Assert.Null(_w.State);
        Assert.True(Logged("memory priority restored for 4 processes (0 inherited), I/O priority restored for 1 processes"));
    }

    [Fact]
    public void ChildrenAndGrandchildrenOfAProcessWithLoweredIoPriorityAreRestoredWithItAndAnIoOnlyEntryIsKept()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(61, "grandkid.exe", 60, 40);
        _ = Spawn(60, "kid.exe", 50, 20);

        MaintainAt(y, 2);

        Assert.Equal([(50, 1)], _w.IoSets); // 물려받은 것은 이미 낮아서 쓰지 않음
        Assert.Equal(1, _w.Procs[61].Io);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([2, 2, 2], new[] { 50, 60, 61 }.Select(pid => _w.Procs[pid].Io));
        Assert.True(Logged("I/O priority restored for 3 processes"));
        Assert.Null(_w.State);
    }

    [Fact]
    public void AChildWhoseMemoryPriorityWasSetByItselfStillInheritsTheIoPriorityOnlyOnce()
    {
        BackgroundYield y = RunningYield();
        YieldWorld.Proc kid = Spawn(60, "kid.exe", 50, 20);
        kid.Priority = 5; // 스스로 올림: 메모리는 직접 낮추고 I/O 는 물려받음

        MaintainAt(y, 2);

        Assert.Equal([(50, 1), (60, 1)], _w.Sets);
        Assert.Equal([(50, 1)], _w.IoSets);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([5, 2], new[] { _w.Procs[60].Priority, _w.Procs[60].Io });
        Assert.Null(_w.State);
    }

    [Fact]
    public void ARestartedServiceRestoresTheIoPriorityOfTheLoweredAndInheritedProcessesFromTheStateFile()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
        MaintainAt(y, 2);
        Assert.Equal([1, 1], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Io));

        Make().Recover();

        Assert.Equal([2, 2], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Io));
        Assert.Null(_w.State);
        Assert.True(Logged("restored memory priority for 2 processes left by the previous run, I/O priority for 2"));
    }

    [Fact]
    public void AStateFileWrittenBeforeIoPriorityExistedStillRestoresMemoryAndAnIoOnlyEntryRestoresIo()
    {
        _ = _w.Add(50, "big.exe");
        _ = _w.Add(51, "other.exe");
        _w.Procs[50].Priority = 1;
        _w.Procs[51].Io = 1;
        _w.State = "{\"lowered\":[{\"pid\":50,\"exe\":\"big.exe\",\"created\":1000,\"priority\":5}," // 이전 형식: io_priority 없음
            + "{\"pid\":51,\"exe\":\"other.exe\",\"created\":1000,\"io_priority\":2}]}";

        Make().Recover();

        Assert.Equal([(50, 5)], _w.Sets);
        Assert.Equal([(51, 2)], _w.IoSets);
        Assert.Equal([5, 2], new[] { _w.Procs[50].Priority, _w.Procs[51].Io });
        Assert.Null(_w.State);
    }

    [Theory]
    [InlineData("{\"lowered\":[{\"pid\":50,\"created\":1000,\"io_priority\":0}]}")]
    [InlineData("{\"lowered\":[{\"pid\":50,\"created\":1000,\"io_priority\":\"2\"}]}")]
    [InlineData("{\"lowered\":[{\"pid\":50,\"created\":1000,\"priority\":5,\"io_priority\":9}]}")]
    public void AStateEntryWithAnInvalidIoPriorityIsDroppedAndNothingIsTouched(string text)
    {
        _ = _w.Add(50, "big.exe");
        _w.State = text;

        Make().Recover();

        Assert.Null(_w.State);
        Assert.Empty(_w.Sets);
        Assert.Empty(_w.IoSets);
    }

    [Fact]
    public void WithTheIoSettingOffOnlyMemoryPriorityIsLoweredAndNothingIoIsReadOrWritten()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _settings = _settings with { Memory = new MemorySettings(true, true, false, true) };

        Make().Begin("trigger", settle: false);

        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Empty(_w.IoReads);
        Assert.Empty(_w.IoSets);
        Assert.DoesNotContain("io_priority", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("memory priority lowered for 1, I/O priority lowered for 0"));
    }

    [Fact]
    public void TurningOnlyTheIoSettingOffDuringASessionRestoresIoAtTheNextTickAndKeepsMemoryLowered()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20); // 마지막 점검 뒤에 뜬 자식도 함께 되돌림
        _settings = _settings with { Memory = new MemorySettings(true, true, false, true) };

        MaintainAt(y, 1);

        Assert.Equal([2, 2], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Io));
        Assert.Equal(1, _w.Procs[50].Priority);
        Assert.DoesNotContain("io_priority", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("I/O priority restored for 2 processes (setting turned off)"));

        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AFailureOnOneSideLeavesTheOtherSideLoweredAndRecordedAndEachFailedRestoreIsRetried()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.IoSetFails.Add(50);
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.Equal(1, _w.Procs[50].Priority);
        Assert.Equal(2, _w.Procs[50].Io);
        Assert.DoesNotContain("io_priority", _w.State, StringComparison.Ordinal); // 못 낮춘 쪽은 기록하지 않음
        Assert.True(Logged("memory priority lowered for 1, I/O priority lowered for 0"));

        _ = _w.IoSetFails.Remove(50);
        y.End();
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);

        foreach (int minutes in new[] { 2, 2, 1 })
        {
            _w.Now += TimeSpan.FromMinutes(minutes);
            y.Tick([]); // 서비스는 세션이 없어도 30초 틱마다 표본을 쌓음 (5분 동안 표본이 끊기면 판정하지 않음)
        }

        y.Begin("trigger", settle: false); // 다음 세션: 둘 다 낮춤
        Assert.Equal([1, 1], new[] { _w.Procs[50].Priority, _w.Procs[50].Io });
        _ = _w.SetFails.Add(50);
        y.End(); // 메모리 되돌리기만 실패

        Assert.Equal(2, _w.Procs[50].Io);
        Assert.Equal(1, _w.Procs[50].Priority);
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);
        Assert.DoesNotContain("io_priority", _w.State, StringComparison.Ordinal);

        _ = _w.SetFails.Remove(50);
        Make().Recover();
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);

        _w.Now += TimeSpan.FromMinutes(5);
        BackgroundYield next = Make();
        next.Begin("trigger", settle: false);
        _ = _w.IoSetFails.Add(50);
        next.End();
        Assert.Contains("\"io_priority\": 2", _w.State, StringComparison.Ordinal); // I/O 되돌리기 실패는 파일에 남음
        _ = _w.IoSetFails.Remove(50);
        Make().Recover();
        Assert.Equal(2, _w.Procs[50].Io);
        Assert.Null(_w.State);
    }

    [Fact]
    public void WhenTheStateFileCannotBeWrittenIoPriorityIsNotLoweredEither()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        _w.WriteFails = true;

        Make().Begin("trigger", settle: false);

        Assert.Empty(_w.IoSets);
        Assert.Equal(2, _w.Procs[50].Io);
        Assert.True(Logged("I/O priority lowered for 0"));
        Assert.Empty(_w.CpuSets);
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.True(Logged("CPU priority lowered for 0"));
    }

    [Fact]
    public void OnlyNormalCpuClassIsLoweredToBelowNormalAndRestoredAtTheEndWhileOtherClassesAreLeftAlone()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "normal.exe");
        int[] others = [0x80, 0x100, 0x8000, 0x4000, 0x40]; // 높음, 실시간, 보통보다 높음, 보통보다 낮음, 유휴
        for (int i = 0; i < others.Length; i++)
        {
            _w.Add(51 + i, "other" + i + ".exe").Cpu = others[i];
        }

        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
        Assert.Equal(others, Enumerable.Range(51, others.Length).Select(pid => _w.Procs[pid].Cpu));
        Assert.Contains("\"cpu_priority\": 32", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("CPU priority lowered for 1"));

        y.End();

        Assert.Equal([(50, 0x4000), (50, 0x20)], _w.CpuSets);
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.Equal(others, Enumerable.Range(51, others.Length).Select(pid => _w.Procs[pid].Cpu));
        Assert.Null(_w.State);
        Assert.True(Logged("CPU priority restored for 1 processes"));
    }

    [Fact]
    public void AStartFromATriggerAloneLeavesTheCpuClassAndItIsLoweredOnceTheGameShowsUp()
    {
        _ = _w.Add(50, "normal.exe");
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.Empty(_w.CpuReads); // 게임이 아직 없음: 낮춘 부모가 게임을 띄워 게임이 낮은 등급을 물려받는 일을 막음
        Assert.Empty(_w.CpuSets);
        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal(0x20, _w.Procs[50].Cpu);

        _ = _w.Add(10, "cod.exe");
        y.Tick(_w.Snapshot());

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
        Assert.Equal(0x4000, _w.Procs[50].Cpu);
        Assert.Contains("\"cpu_priority\": 32", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal); // 메모리 기록은 그대로

        y.Tick(_w.Snapshot());
        Assert.Single(_w.CpuSets); // 한 번만

        y.End();

        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AProcessWithARealtimeThreadKeepsItsCpuClassWhileMemoryAndIoAreStillLoweredAndOthersAreLowered()
    {
        _ = _w.Add(10, "cod.exe");
        _w.Add(50, "voice.exe").Realtime = true;
        _ = _w.Add(51, "plain.exe");

        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        Assert.Equal([(51, 0x4000)], _w.CpuSets);
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.Contains((50, 1), _w.Sets); // 메모리·I/O 쪽은 그대로
        Assert.Contains((50, 1), _w.IoSets);
        Assert.True(Logged("CPU priority lowered for 1, 1 kept for real-time threads, "));

        y.End();

        Assert.Equal([(51, 0x4000), (51, 0x20)], _w.CpuSets);
    }

    [Fact]
    public void WithTheCpuSwitchOffARealtimeThreadChangesNothing()
    {
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: false) };
        _ = _w.Add(10, "cod.exe");
        _w.Add(50, "voice.exe").Realtime = true;

        Make().Begin("trigger", settle: false);

        Assert.Empty(_w.CpuReads);
        Assert.Empty(_w.CpuSets);
        Assert.Contains((50, 1), _w.Sets);
        Assert.False(Logged("kept for real-time threads"));
    }

    [Fact]
    public void ARealtimeThreadSeenOnceKeepsTheProcessOutOfTheCpuLoweringUntilTheSessionEndsEvenWhenItGoesAwayAndANewSessionStartsClean()
    {
        _w.Add(50, "voice.exe").Realtime = true;
        _ = _w.Add(51, "plain.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false); // 게임이 아직 없음: CPU 등급은 그때 낮춤

        _w.Procs[50].Realtime = false; // 멀티미디어 일정 서비스가 스레드를 잠깐 낮은 범위로 내린 순간
        _ = _w.Add(10, "cod.exe");
        y.Tick(_w.Snapshot());

        Assert.Equal([(51, 0x4000)], _w.CpuSets);
        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.True(Logged("CPU priority lowered for 1 processes (game started), 1 kept for real-time threads"));

        y.End();
        _w.Now += TimeSpan.FromMinutes(2);
        y.Begin("again", settle: false); // 새 세션은 앞 세션의 표시를 이어받지 않음

        Assert.Contains((50, 0x4000), _w.CpuSets);
    }

    [Fact]
    public void AProcessLoweredEarlierGetsOnlyItsCpuClassBackAtTheNextMaintenanceWhenARealtimeThreadAppears()
    {
        BackgroundYield y = RunningYield();
        Assert.Equal(0x4000, _w.Procs[50].Cpu);

        _w.Procs[50].Realtime = true;
        y.Tick(_w.Snapshot()); // 표본만 쌓는 틱: 유지가 아니라 아직 그대로
        Assert.Equal(0x4000, _w.Procs[50].Cpu);

        MaintainAt(y, 2);

        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.Equal(1, _w.Procs[50].Priority); // 메모리·I/O 는 세션 끝까지 낮은 채
        Assert.Equal(1, _w.Procs[50].Io);
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);
        Assert.DoesNotContain("cpu_priority", _w.State, StringComparison.Ordinal); // 기록에서 CPU 쪽만 정리됨
        Assert.True(Logged("CPU priority restored for 1 processes (real-time threads found)"));

        MaintainAt(y, 4);
        Assert.Equal(2, _w.CpuSets.Count); // 다시 낮추거나 되풀이하지 않음
    }

    [Fact]
    public void ARealtimeMarkOfAProcessNumberTakenOverByAnotherProcessDoesNotSpareItWhenTheFastPathPicksItBeforeTheNextSample()
    {
        _w.Add(50, "voice.exe").Realtime = true;
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        Assert.Empty(_w.CpuSets);

        _ = _w.Procs.Remove(50);
        y.FastTick(); // 끝난 번호를 잊음
        _w.Add(50, "other.exe").Created = 5000; // 같은 번호를 다른 프로세스가 이어받음 (표본은 아직 읽기 전)
        y.FastTick();
        y.FastTick();

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
    }

    [Fact]
    public void RealtimeMarksOfProcessesGoneFromASuccessfullyReadSampleAreDroppedButAFailedSampleKeepsThem()
    {
        _w.Add(50, "voice.exe").Realtime = true;
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        _w.UsageFails = true;
        _ = _w.Procs.Remove(50);
        y.FastTick(); // 끝난 번호를 잊음
        MaintainAt(y, 2); // 읽지 못한 표본: 표시를 지우지 않음 (끝난 프로세스의 낮춘 기록은 정리됨)
        _w.Add(50, "voice.exe"); // 같은 번호·같은 생성 시각으로 다시 나타남 (표시가 남아 있으면 CPU 낮추기에서 빠짐)
        y.FastTick();
        y.FastTick();
        Assert.Empty(_w.CpuSets);

        _w.UsageFails = false;
        _ = _w.Procs.Remove(50);
        y.FastTick();
        MaintainAt(y, 4); // 표본에 없는 프로세스의 표시를 지움
        _w.Add(50, "voice.exe");
        y.FastTick();
        y.FastTick();

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
    }

    [Fact]
    public void WhenTheSampleCannotBeReadTheProcessIsLoweredBecauseNothingTellsItIsRealtimeAndItIsGivenBackAtTheNextMaintenanceOnceASampleShowsIt()
    {
        _w.Add(50, "voice.exe").Realtime = true;
        _ = _w.Add(10, "cod.exe");
        _w.UsageFails = true;
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.Equal([(50, 0x4000)], _w.CpuSets); // 판정할 근거가 없음: 낮춤

        _w.UsageFails = false;
        y.Tick(_w.Snapshot()); // 표본을 읽음: 표시가 생김
        MaintainAt(y, 2);

        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.True(Logged("CPU priority restored for 1 processes (real-time threads found)"));
    }

    [Fact]
    public void ARealtimeProcessThatStartedAfterTheLastSampleIsLoweredByTheFastPathAndGivenBackAtTheNextMaintenance()
    {
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        y.FastTick();

        _w.Add(60, "stream.exe").Realtime = true; // 마지막 표본 뒤에 뜸
        y.FastTick();
        y.FastTick();
        Assert.Equal([(60, 0x4000)], _w.CpuSets);

        MaintainAt(y, 2); // 이 틱의 표본에서 스레드가 보여 같은 유지에서 CPU 등급만 되돌림

        Assert.Equal(0x20, _w.Procs[60].Cpu);
    }

    [Fact]
    public void TheThreadListIsOnlyReadWhileTheCpuSettingIsOn()
    {
        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: false) };
        _w.Add(50, "voice.exe").Realtime = true;
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        MaintainAt(y, 2);

        Assert.Equal(0, _w.RealtimeReads);

        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) };
        y.Tick(_w.Snapshot());

        Assert.True(_w.RealtimeReads > 0);
    }

    [Fact]
    public void AChildThatAReleasedParentStartedWhileItWasLoweredIsGivenItsCpuClassBackAtTheNextMaintenance()
    {
        BackgroundYield y = RunningYield();
        _w.Procs[50].Realtime = true;
        y.Tick(_w.Snapshot());
        MaintainAt(y, 2); // 부모의 CPU 등급을 되돌림
        Assert.Equal(0x20, _w.Procs[50].Cpu);

        YieldWorld.Proc child = _w.Add(60, "child.exe");
        (child.Parent, child.Cpu, child.Created) = (50, 0x4000, _w.Start.ToFileTime() + (90 * 10_000_000L)); // 부모가 낮아져 있던 동안 (되돌리기 직전) 뜸: 낮은 등급을 물려받음
        MaintainAt(y, 4);

        Assert.Equal(0x20, _w.Procs[60].Cpu);
        Assert.DoesNotContain("cpu_priority", _w.State, StringComparison.Ordinal); // 되돌렸으니 기록에 CPU 쪽이 남지 않음 (메모리 쪽 기록은 세션 끝까지)
    }

    [Fact]
    public void ASessionEndStillFindsAChildOfAReleasedParentThatWasNeverListedAndLeavesOneStartedAfterTheReleaseAlone()
    {
        BackgroundYield y = RunningYield();
        _w.Procs[50].Realtime = true;
        y.Tick(_w.Snapshot());
        MaintainAt(y, 2);
        Assert.Equal(0x20, _w.Procs[50].Cpu);

        YieldWorld.Proc inside = _w.Add(60, "inside.exe");
        (inside.Parent, inside.Cpu, inside.Created) = (50, 0x4000, _w.Start.ToFileTime() + (90 * 10_000_000L));
        YieldWorld.Proc after = _w.Add(61, "after.exe");
        (after.Parent, after.Cpu, after.Created) = (50, 0x4000, _w.Start.ToFileTime() + (130 * 10_000_000L)); // 되돌린 뒤에 뜬 자식이 스스로 정한 낮은 등급

        y.End();

        Assert.Equal(0x20, _w.Procs[60].Cpu);
        Assert.Equal(0x4000, _w.Procs[61].Cpu);
        Assert.Null(_w.State);
    }

    [Fact]
    public void AGameThatShowsUpWithinTheMinimumIntervalAfterATriggerStartStillGetsTheCpuClassOfAlreadyChosenTargetsLowered()
    {
        _ = _w.Add(50, "normal.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        Assert.Empty(_w.CpuSets);

        _ = _w.Add(10, "cod.exe");
        _w.Now += TimeSpan.FromSeconds(20);
        y.Begin("game started", settle: false); // 60초 안이라 새 세션은 시작하지 않음 (이미 고른 대상은 그대로)
        Assert.Empty(_w.CpuSets);

        y.Tick(_w.Snapshot()); // 게임이 뜬 것을 본 틱이 이미 대상이던 프로세스의 CPU 등급을 낮춤

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
    }

    [Fact]
    public void TurningOnlyTheCpuSwitchOffDuringASessionRestoresTheCpuClassAtOnceAndTurningItOnLowersItAgain()
    {
        BackgroundYield y = RunningYield();
        Assert.Equal(0x4000, _w.Procs[50].Cpu);

        _settings = _settings with { Memory = new MemorySettings(true, true, true, false) };
        y.Tick(_w.Snapshot());

        Assert.Equal(0x20, _w.Procs[50].Cpu);
        Assert.Equal(1, _w.Procs[50].Priority); // 메모리·I/O 는 그대로
        Assert.Equal(1, _w.Procs[50].Io);
        Assert.DoesNotContain("cpu_priority", _w.State, StringComparison.Ordinal);
        Assert.True(Logged("CPU priority restored for 1 processes (setting turned off)"));

        y.Tick(_w.Snapshot());
        Assert.Equal(2, _w.CpuSets.Count); // 되풀이하지 않음

        _settings = _settings with { Memory = new MemorySettings(true, true, true, true) };
        y.Tick(_w.Snapshot());

        Assert.Equal(0x4000, _w.Procs[50].Cpu);
        y.End();
        Assert.Equal([0x20, 5, 2], new[] { _w.Procs[50].Cpu, _w.Procs[50].Priority, _w.Procs[50].Io });
        Assert.Null(_w.State);
    }

    [Fact]
    public void ACpuClassChangedByTheUserOrTheProgramDuringTheSessionIsNotTouchedAtTheEnd()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "normal.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _w.Procs[50].Cpu = 0x80; // 그 사이 높음으로 올림

        y.End();

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
        Assert.Equal(0x80, _w.Procs[50].Cpu);
        Assert.Null(_w.State);
        Assert.True(Logged("CPU priority restored for 0 processes"));
    }

    [Fact]
    public void ACpuClassThatCannotBeSetIsNotRecordedAsLoweredAndTheOtherPrioritiesStillGo()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "normal.exe");
        _w.CpuSetFails.Add(50);

        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        Assert.Equal(1, _w.Procs[50].Io);
        Assert.True(Logged("CPU priority lowered for 0"));
        y.End();
        Assert.Equal([(50, 0x4000)], _w.CpuSets); // 못 낮춘 것은 되돌리기도 없음
        Assert.Null(_w.State);
    }

    [Fact]
    public void WithTheCpuSwitchOffNoCpuClassIsReadOrSetButMemoryAndIoStillAre()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "normal.exe");
        _settings = _settings with { Memory = new MemorySettings(true, true, true, false) };

        Make().Begin("trigger", settle: false);

        Assert.Empty(_w.CpuReads);
        Assert.Empty(_w.CpuSets);
        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal([(50, 1)], _w.IoSets);
    }

    [Fact]
    public void ChildrenAndGrandchildrenOfAProcessWithLoweredCpuClassAreRestoredWithIt()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(61, "grandkid.exe", 60, 40);
        _ = Spawn(60, "kid.exe", 50, 20);

        MaintainAt(y, 2);

        Assert.Equal([(50, 0x4000)], _w.CpuSets); // 물려받은 것은 이미 낮아서 쓰지 않음
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([0x20, 0x20, 0x20], new[] { 50, 60, 61 }.Select(pid => _w.Procs[pid].Cpu));
        Assert.True(Logged("CPU priority restored for 3 processes"));
        Assert.Null(_w.State);
    }

    [Fact]
    public void AChildWhoseCpuClassWasNotInheritedAsLowIsNotRecordedForCpu()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20).Cpu = 0x80; // 스스로 높음으로 올린 자식

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal(0x80, _w.Procs[60].Cpu);
        Assert.DoesNotContain(_w.CpuSets, s => s.Pid == 60);
    }

    [Fact]
    public void ARestartedServiceRestoresTheCpuClassOfTheLoweredAndInheritedProcessesFromTheStateFile()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
        MaintainAt(y, 2);
        Assert.Equal([0x4000, 0x4000], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Cpu));

        Make().Recover();

        Assert.Equal([0x20, 0x20], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Cpu));
        Assert.Null(_w.State);
        Assert.True(Logged("CPU priority for 2"));
    }

    [Fact]
    public void ACpuOnlyStateEntryRestoresTheClassAndAnInvalidCpuValueIsDropped()
    {
        _ = _w.Add(50, "big.exe").Cpu = 0x4000;
        _ = _w.Add(51, "other.exe").Cpu = 0x4000;
        _w.State = "{\"lowered\":[{\"pid\":50,\"exe\":\"big.exe\",\"created\":1000,\"cpu_priority\":32},"
            + "{\"pid\":51,\"exe\":\"other.exe\",\"created\":1000,\"cpu_priority\":64}]}"; // 64 (유휴) 는 우리가 적은 값이 아님

        Make().Recover();

        Assert.Equal([(50, 0x20)], _w.CpuSets);
        Assert.Equal([0x20, 0x4000], new[] { 50, 51 }.Select(pid => _w.Procs[pid].Cpu));
        Assert.Null(_w.State);
    }

    [Fact]
    public void ChildrenAndGrandchildrenOfALoweredProcessAreRecordedWithTheAncestorsOriginalAndRestoredAtTheEnd()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(61, "grandkid.exe", 60, 40); // 손자가 목록에서 먼저 나와도 이어짐
        _ = Spawn(60, "kid.exe", 50, 20);

        MaintainAt(y, 2);

        Assert.Equal([(50, 1)], _w.Sets); // 물려받은 것은 이미 낮아서 쓰지 않음
        Assert.Contains("\"pid\": 60", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"pid\": 61", _w.State, StringComparison.Ordinal);
        _ = _w.Procs.Remove(10);

        y.End();

        Assert.Equal([5, 5, 5], new[] { 50, 60, 61 }.Select(pid => _w.Procs[pid].Priority));
        Assert.True(Logged("memory priority restored for 3 processes (2 inherited)"));
        Assert.Null(_w.State);
    }

    [Fact]
    public void ALowProcessCreatedBeforeItsParentWasLoweredOrWithAnUnrecordedParentIsNeverTouched()
    {
        BackgroundYield y = RunningYield();
        _ = _w.Add(52, "low.exe", priority: 1); // 원래부터 낮은 프로세스 (기록 안 됨)
        _ = Spawn(61, "old.exe", 50, -30); // 부모가 낮춰지기 전에 뜸
        _ = Spawn(62, "child.exe", 52, 20); // 부모가 기록에 없음
        _ = Spawn(63, "orphan.exe", 4000, 20); // 모르는 부모

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([(50, 1), (50, 5)], _w.Sets);
        Assert.Equal([1, 1, 1, 1], new[] { 52, 61, 62, 63 }.Select(pid => _w.Procs[pid].Priority));
        Assert.True(Logged("memory priority restored for 1 processes (0 inherited)"));
    }

    [Fact]
    public void AChildStartedAfterTheLastCheckIsRestoredByTheFinalLookupAtTheEnd()
    {
        BackgroundYield y = RunningYield();
        MaintainAt(y, 2);
        _ = Spawn(60, "late.exe", 50, 150); // 마지막 유지 (2분) 뒤
        _w.Now = _w.Start + TimeSpan.FromMinutes(3);

        y.End();

        Assert.Equal(5, _w.Procs[60].Priority);
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.True(Logged("memory priority restored for 2 processes (1 inherited)"));
    }

    [Fact]
    public void AChildJudgedWhileItsParentWasAliveIsStillRecordedAndRestoredAfterTheParentEnded()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);

        MaintainAt(y, 2); // 유지가 부모가 살아 있는 동안 자식을 판정함 (부모가 먼저 끝난 뒤 처음 판정되는 자식은 BackgroundYieldPidReuseTests)
        _ = _w.Procs.Remove(50); // 그 뒤 부모가 끝남 (기록은 남음)

        Assert.Contains("\"pid\": 60", _w.State, StringComparison.Ordinal);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal(5, _w.Procs[60].Priority);
        Assert.True(Logged("memory priority restored for 1 processes (1 inherited)"));
    }

    [Fact]
    public void ARestartedServiceRestoresTheInheritedEntriesFromTheStateFileToo()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
        MaintainAt(y, 2);
        Assert.Equal(1, _w.Procs[60].Priority);

        Make().Recover(); // 서비스가 비정상 종료한 뒤의 새 인스턴스

        Assert.Equal([5, 5], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Null(_w.State);
        Assert.True(Logged("restored memory priority for 2 processes left by the previous run"));
    }

    [Fact]
    public void ALoweredEntryWhosePidWasReusedByAnotherProcessIsNotTakenAsTheParent()
    {
        BackgroundYield y = RunningYield();
        _ = _w.Procs.Remove(50);
        MaintainAt(y, 2); // 대상에서 빠짐
        YieldWorld.Proc reused = _w.Add(50, "reuse.exe", priority: 1); // 같은 pid 를 다른 프로세스가 재사용, 원래부터 낮음
        reused.Created = _w.Start.ToFileTime() + (60 * Second);
        _ = Spawn(60, "kid.exe", 50, 180);

        MaintainAt(y, 4);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal(1, _w.Procs[60].Priority);
        Assert.Equal(1, _w.Procs[50].Priority);
    }

    [Fact]
    public void AnExcludedChildOfALoweredProcessIsNeitherReadNorWritten()
    {
        BackgroundYield y = RunningYield();
        _ = Spawn(60, "vgtray.exe", 50, 20); // 안티치트 이름
        _ = Spawn(61, "service.exe", 50, 20);
        _w.Procs[61].Session = 0;

        MaintainAt(y, 2);
        _ = _w.Procs.Remove(10);
        y.End();

        Assert.DoesNotContain(60, _w.PriorityReads);
        Assert.DoesNotContain(61, _w.Touched);
        Assert.DoesNotContain(_w.Sets, s => s.Pid is 60 or 61);
        Assert.Equal([1, 1], new[] { 60, 61 }.Select(pid => _w.Procs[pid].Priority));
    }

    [Fact]
    public void EndDoesNotRestoreAProcessWhoseCreationTimeChanged()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _w.Procs[50].Created = 999; // 같은 pid 를 다른 프로세스가 재사용

        y.End();

        Assert.Equal([(50, 1)], _w.Sets);
        Assert.True(Logged("memory priority restored for 0 processes"));
    }

    [Fact]
    public void StateFileKeepsTheLoweredProcessesAndTheNextRunRestoresThemThenDeletesIt()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        Make().Begin("trigger", settle: false);
        Assert.NotNull(_w.State);
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);
        Assert.Equal(1, _w.Procs[50].Priority);

        Make().Recover(); // 서비스가 비정상 종료한 뒤의 새 인스턴스

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
        Assert.True(Logged("background yield: restored memory priority for 1 processes left by the previous run"));
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"lowered\":[{\"pid\":50}]}")]
    [InlineData("{\"lowered\":[{\"pid\":50,\"created\":1000,\"priority\":9}]}")]
    public void ACorruptStateFileIsDeletedAndNothingIsTouched(string text)
    {
        _ = _w.Add(50, "big.exe");
        _w.State = text;

        Make().Recover();

        Assert.Null(_w.State);
        Assert.Empty(_w.Sets);
    }

    [Fact]
    public void ALeftoverStateEntryForAReusedPidIsNotRestored()
    {
        _ = _w.Add(50, "other.exe");
        _w.State = "{\"lowered\":[{\"pid\":50,\"created\":424242,\"priority\":5}]}";

        Make().Recover();

        Assert.Empty(_w.Sets);
        Assert.Null(_w.State);
    }

    [Fact]
    public void SettingDefaultsAreReadAndBadShapesAndUnknownKeysAreRejected()
    {
        Assert.False(ParseMemory(null).BackgroundYield); // 기본 꺼짐: 실제 플레이에서 게임 쪽 이득이 확인되지 않음, 적어 둔 값은 그대로 따름
        Assert.False(ParseMemory(new JsonObject()).BackgroundYield);
        Assert.False(ParseMemory(new JsonObject { ["background_yield"] = false }).BackgroundYield);
        Assert.True(ParseMemory(new JsonObject { ["background_yield"] = true }).BackgroundYield);
        Assert.Throws<SettingsException>(() => ParseMemory(new JsonObject { ["background_yield"] = "yes" }));
        Assert.True(ParseMemory(null).BackgroundIoPriority);
        Assert.False(ParseMemory(new JsonObject { ["background_io_priority"] = false }).BackgroundIoPriority);
        Assert.True(ParseMemory(new JsonObject { ["background_io_priority"] = false, ["background_yield"] = true }).BackgroundYield); // 서로 독립
        Assert.Throws<SettingsException>(() => ParseMemory(new JsonObject { ["background_io_priority"] = 1 }));
        Assert.False(ParseMemory(null).BackgroundCpuPriority); // 기본 꺼짐
        Assert.True(ParseMemory(new JsonObject { ["background_cpu_priority"] = true }).BackgroundCpuPriority);
        Assert.False(ParseMemory(new JsonObject { ["background_cpu_priority"] = false }).BackgroundCpuPriority);
        Assert.True(ParseMemory(new JsonObject { ["background_cpu_priority"] = false }).BackgroundIoPriority);
        Assert.Throws<SettingsException>(() => ParseMemory(new JsonObject { ["background_cpu_priority"] = 1 }));
        Assert.Throws<SettingsException>(() => ParseMemory(new JsonObject { ["unknown"] = 1 }));
        Assert.Throws<SettingsException>(() => ParseMemory(JsonValue.Create(true)));
    }

    private static MemorySettings ParseMemory(JsonNode? memory)
    {
        var root = new JsonObject
        {
            ["games"] = new JsonArray(new JsonObject
            {
                ["name"] = "mw4",
                ["exe_names"] = new JsonArray("game.exe"),
                ["trace"] = @"C:\ProgramData\AsterCache\plans\mw4.prefetch.json",
                ["plan"] = @"C:\ProgramData\AsterCache\plans\mw4.plan.json",
                ["origin_root"] = @"D:\Games\MW4",
                ["allowed_roots"] = new JsonArray(@"D:\Games"),
                ["volume_label"] = "GAMES",
            }),
        };
        if (memory is not null)
        {
            root["memory"] = memory;
        }

        return SettingsStore.Parse(root.ToJsonString(), @"C:\ProgramData\AsterCache\plans").Memory;
    }

    [Fact]
    public void ConfigEditorKeepsTheMemorySectionWhenItSavesOtherSettings()
    {
        using var dir = new TempDir();
        var editor = new ConfigEditor(dir.Path);
        editor.Add(new GameInput("a", ["a.exe"], dir.Combine(@"plans\a.prefetch.json"), dir.Combine(@"plans\a.plan.json"), dir.Combine(@"Games\a"), [dir.Combine("Games")], "label"));
        string text = File.ReadAllText(editor.ConfigPath);
        File.WriteAllText(editor.ConfigPath, text.Insert(text.IndexOf('{') + 1, "\"memory\":{\"background_yield\":false},"));

        editor.SetAuto(AutoSettings.Default);
        editor.UpdateAuto(a => a with { Relocate = false });
        editor.SetUpdateMode(UpdateMode.Notify);

        Assert.False(editor.Load()!.Memory.BackgroundYield);
    }

    [Fact]
    public void DisabledSettingMakesBeginDoNothingAndTurningItOffDuringASessionRestoresOnTheNextTick()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _settings = _settings with { Memory = new MemorySettings(false) };
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        Assert.Equal(0, _w.ProcessListCalls);
        Assert.Empty(_w.Sets);
        Assert.Empty(_w.IoReads);
        Assert.Empty(_w.IoSets);
        Assert.Empty(_w.CpuReads);
        Assert.Empty(_w.CpuSets);

        _settings = _settings with { Memory = new MemorySettings(true) };
        y.Begin("trigger", settle: false);
        Assert.Single(_w.Sets);

        _settings = _settings with { Memory = new MemorySettings(false) };
        y.Tick([(50, "big.exe")]);
        Assert.Equal([(50, 1), (50, 5)], _w.Sets);
    }

    [Fact]
    public void WithTheDefaultOffSettingNoPathListsProcessesOrOpensAnyOneAndOnlyARecordOfAPreviousRunIsRestored()
    {
        _ = _w.Add(10, "cod.exe");
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _settings = _settings with { Memory = new MemorySettings() }; // 설정에 적지 않은 기본값 (꺼짐)
        Assert.False(_settings.Memory.BackgroundYield);
        BackgroundYield y = Make();

        y.Begin("game started", settle: false); // 세션 시작 훑기
        y.BeginIfGameRunning("service restarted"); // 서비스가 게임이 뜬 채 시작
        y.Tick(_w.Snapshot()); // 30초 점검
        y.FastTick(); // 1.5초 빠른 경로

        Assert.Equal((0, 0), (_w.ProcessListCalls, _w.ProcessIdCalls)); // 프로세스 목록 조회도 없음
        Assert.Empty(_w.Touched);
        Assert.Null(_w.State);
        Assert.Equal(0, _w.StateWrites);

        _settings = _settings with { Memory = new MemorySettings(BackgroundYield: true) };
        BackgroundYield previous = Make();
        previous.Begin("game started", settle: false); // 직전 실행이 낮춰 둔 기록이 남음
        Assert.Contains((50, 1), _w.Sets);
        _settings = _settings with { Memory = new MemorySettings() };

        Make().Recover(); // 다시 시작한 서비스는 꺼져 있어도 그 기록만 되돌림

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public async Task ALauncherStartDoesNotBeginTheYieldAndTheGameExeStartDoes()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _settings = new AsterSettings(1000, [Cod()]) with { Memory = new MemorySettings(BackgroundYield: true) };
        var watcher = new CapturingWatcher();
        var worker = new Worker(_settings, _log, watcher, null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), _log), backgroundYield: Make());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntil(() => watcher.OnStart is not null);

            watcher.OnStart!(new ProcessStart(1, "codlauncher.exe", Stopwatch.GetTimestamp())); // 트리거 프로그램 (게임 실행 파일이 아님)
            await Task.Delay(300); // 비동기로 도는 양보가 불리지 않았음을 확인할 틈
            Assert.Empty(_w.Sets);
            Assert.Empty(_w.Trimmed);
            Assert.Equal(0, _w.ProcessListCalls);
            Assert.Null(_w.State);

            watcher.OnStart!(new ProcessStart(2, "cod.exe", Stopwatch.GetTimestamp()));
            await WaitUntil(() => _w.Sets.Contains((50, 1)));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameExeStartBeginsAndTheGameExitEndsTheSession()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        GameSettings game = Cod();
        _settings = new AsterSettings(1000, [game]) with { Memory = new MemorySettings(BackgroundYield: true) };
        var watcher = new CapturingWatcher();
        var worker = new Worker(_settings, _log, watcher, null, new FakeStreamer(), new ReapplyChecker(ReapplyTests.NoIoEnv(), _log), backgroundYield: Make());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntil(() => watcher.OnStart is not null);

            watcher.OnStart!(new ProcessStart(1, "cod.exe", Stopwatch.GetTimestamp()));
            await WaitUntil(() => _w.Sets.Contains((50, 1)));

            worker.CompleteDetectedExit(game, unseen: false);
            await WaitUntil(() => _w.Sets.Contains((50, 5)));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void ProcessThatBecomesARegisteredGameDuringTheSessionIsRestoredAndNeverWrittenAgain()
    {
        _ = _w.Add(50, "newgame.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        Assert.Equal([(50, 1)], _w.Sets);

        _settings = new AsterSettings(1000, [Cod(), Games.Make("new", "newgame.exe")]) with { Memory = new MemorySettings(BackgroundYield: true) }; // 자동 등록이 세션 중에 새 게임을 등록
        _w.Procs[50].Ws = 1500 * Mib;
        _w.Now += TimeSpan.FromMinutes(2);
        y.Tick(_w.Snapshot());

        Assert.Equal([(50, 1), (50, 5)], _w.Sets); // 그 자리에서 원래 값으로
        int trimmedBefore = _w.Trimmed.Count;
        _w.Described.Clear();
        _w.Procs[50].Ws = 3000 * Mib;
        _w.Now += TimeSpan.FromMinutes(4);
        y.Tick(_w.Snapshot()); // 작업 집합이 커져도 대상이 아님
        _w.Now += TimeSpan.FromMinutes(1);
        y.Begin("game started", settle: false); // 새 세션에서도
        Assert.Equal(trimmedBefore, _w.Trimmed.Count);
        Assert.DoesNotContain(50, _w.Described);
        Assert.Equal(2, _w.Sets.Count);
    }

    [Fact]
    public void MaintenanceNeverOpensNewlyStartedGamesLaunchersAntiCheatOrSessionZeroProcesses()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _w.Described.Clear();
        _w.PriorityReads.Clear();
        _ = _w.Add(11, "codlauncher.exe");
        _ = _w.Add(12, "vgtray.exe");
        _ = _w.Add(13, "service.exe", session: 0);
        _ = _w.Add(14, "steam.exe");
        _ = _w.Add(15, "loader.exe", path: @"C:\Windows\loader.exe");
        _ = _w.Add(70, "newcomer.exe");

        _w.Now += TimeSpan.FromMinutes(2);
        y.Tick(_w.Snapshot());

        Assert.Contains(70, _w.Touched);
        Assert.Contains(15, _w.Described); // 경로만 확인
        Assert.DoesNotContain(_w.Touched, pid => pid is 11 or 12 or 13 or 14);
        Assert.DoesNotContain(_w.Sets, s => s.Pid is 11 or 12 or 13 or 14 or 15);
        Assert.Equal([(50, 1), (70, 1)], _w.Sets);
    }

    [Fact]
    public void FailedRestoreOfTheSameProcessIsKeptInMemoryAndFileUntilTheNextEndSucceeds()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);
        _ = _w.SetFails.Add(50);

        y.End();

        Assert.True(Logged("memory priority restored for 0 processes"));
        Assert.NotNull(_w.State); // 못 되돌린 항목은 파일에 남음
        Assert.Contains("\"pid\": 50", _w.State, StringComparison.Ordinal);
        Assert.Equal(1, _w.Procs[50].Priority);

        _ = _w.SetFails.Remove(50);
        y.End();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void RecoverKeepsAnEntryWhoseRestoreFailedForTheNextRun()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        Make().Begin("trigger", settle: false);
        _ = _w.SetFails.Add(50);

        Make().Recover();

        Assert.NotNull(_w.State);
        Assert.Equal(1, _w.Procs[50].Priority);
        _ = _w.SetFails.Remove(50);

        Make().Recover();

        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Null(_w.State);
    }

    [Fact]
    public void WhenTheStateFileCannotBeWrittenPriorityIsNotLoweredButTrimmingContinues()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _w.WriteFails = true;

        Make().Begin("trigger", settle: false);

        Assert.Empty(_w.Sets);
        Assert.Equal(5, _w.Procs[50].Priority);
        Assert.Equal([50], _w.Trimmed);
        Assert.True(Logged("background yield state file not written: IOException"));
        Assert.True(Logged("memory priority lowered for 0"));
    }

    [Fact]
    public void StateEntriesWhosePidIsNowSessionZeroAntiCheatRenamedOrGoneAreNeverOpened()
    {
        _ = _w.Add(51, "service.exe", session: 0);
        _ = _w.Add(52, "EasyAntiCheat.exe");
        _ = _w.Add(53, "other.exe");
        _w.State = "{\"lowered\":[{\"pid\":50,\"exe\":\"big.exe\",\"created\":1000,\"priority\":5},{\"pid\":51,\"exe\":\"service.exe\",\"created\":1000,\"priority\":5},"
            + "{\"pid\":52,\"created\":1000,\"priority\":5},{\"pid\":53,\"exe\":\"big.exe\",\"created\":1000,\"priority\":5}]}"; // 50 은 없음, 51 은 세션 0, 52 는 옛 항목이 안티치트 이름, 53 은 이름이 다름

        Make().Recover();

        Assert.Empty(_w.Touched);
        Assert.Null(_w.State);
    }

    [Fact]
    public void BeginAfterShutdownDoesNothingAndShutdownRestoresTheSession()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        y.Shutdown();
        Assert.Equal([(50, 1), (50, 5)], _w.Sets);

        _w.Now += TimeSpan.FromMinutes(5);
        int listed = _w.ProcessListCalls;
        y.Begin("game started", settle: false); // 종료 뒤 늦게 도착한 호출

        Assert.Equal(listed, _w.ProcessListCalls);
        Assert.Equal(2, _w.Sets.Count);
    }

    [Fact]
    public void GameInstallFolderKnownToTheLauncherScanIsOnlyDescribedNeverWritten()
    {
        _ = _w.Add(80, "Overwatch.exe", path: @"C:\Program Files (x86)\Overwatch\Overwatch.exe", wsMib: 500);

        Make().Begin("trigger", settle: false);
        Assert.Equal([80], _w.Trimmed); // 목록이 비어 있으면 (자동 모드 꺼짐) 지금까지와 같음

        _w.Trimmed.Clear();
        _w.Sets.Clear();
        _w.Described.Clear();
        (_w.Procs[80].Priority, _w.Procs[80].Ws) = (5, 500 * Mib); // 첫 단계가 낮추고 비운 것을 되돌려 두 번째 단계의 단언이 규칙을 실제로 확인하게
        _w.Now += TimeSpan.FromMinutes(5);
        _w.KnownFolders = [@"C:\Program Files (x86)\Overwatch"];
        BackgroundYield second = _w.Yielder(() => _settings, _log);
        second.Begin("trigger", settle: false);

        Assert.Empty(_w.Trimmed);
        Assert.Empty(_w.Sets);
        Assert.Contains(80, _w.Described);
    }

    // 쓰고 있는 프로세스 판정: CPU 와 읽기·쓰기 전송 누계를 1분 전 표본 (Make) 과 비교합니다. 만든 세 프로세스: 50 은 CPU, 51 은 I/O, 52 는 쉼.
    private BackgroundYield SessionWithBusyProcesses()
    {
        _ = _w.Add(50, "cpu.exe", wsMib: 500);
        _ = _w.Add(51, "io.exe", wsMib: 400);
        _ = _w.Add(52, "idle.exe", wsMib: 300);
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        _w.Procs[50].CpuTicks = 60 * Second / 10; // 한 코어의 10%
        _w.Procs[51].IoBytes = 60L * 64 * 1024; // 초당 64 KiB
        return y;
    }

    [Fact]
    public void ProcessesInUseAreNeitherTrimmedNorGivenTheLowestMemoryPriorityAndTheirIoPriorityIsStillLowered()
    {
        _settings = _settings with { Memory = _settings.Memory with { BackgroundInUseMemoryPriority = false } }; // 쓰고 있는 프로세스의 메모리 우선순위 낮추기를 끄면 예전 동작
        BackgroundYield y = SessionWithBusyProcesses();

        y.Begin("game started", settle: false);

        Assert.Equal([52], _w.Trimmed); // 처음 비우기 전에도 가림
        Assert.Equal([(52, 1)], _w.Sets);
        Assert.Equal([5, 5, 1], new[] { 50, 51, 52 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Equal([50, 51, 52], _w.IoSets.Select(s => s.Pid).Order()); // I/O 우선순위 낮추기는 그대로
        Assert.True(Logged("memory priority lowered for 1, I/O priority lowered for 3, CPU priority lowered for 3, 2 in-use processes spared"));
        Assert.False(Logged("set below normal"));
    }

    [Fact]
    public void ProcessesInUseGetMemoryPriorityBelowNormalWithoutBeingTrimmedAndOnesAlreadyLowerAreLeftAlone()
    {
        _ = _w.Add(53, "low-busy.exe", wsMib: 200, priority: 3); // 원래 값이 4 이하: 쓰고 있어도 건드리지 않음
        BackgroundYield y = SessionWithBusyProcesses();
        _w.Procs[53].CpuTicks = 60 * Second / 10;
        (_w.Procs[50].UsageWs, _w.Procs[51].UsageWs) = (500 * Mib, 400 * Mib); // 쓰고 있는 프로세스가 쥔 작업 집합 (조회가 모르는 53 은 합에 더하지 않음)

        y.Begin("game started", settle: false);

        Assert.Equal([52], _w.Trimmed); // 작업 집합은 쉬는 프로세스만 비움
        Assert.Equal([(50, 4), (51, 4), (52, 1)], _w.Sets);
        Assert.Equal([4, 4, 1, 3], new[] { 50, 51, 52, 53 }.Select(pid => _w.Procs[pid].Priority));
        Assert.True(Logged("3 in-use processes spared (900 MiB working set, memory priority set below normal for 2 of them)"));
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal); // 되돌릴 값은 원래 값
    }

    [Fact]
    public void TheInUseMemoryPriorityIsRestoredToTheOriginalWhenTheSessionEnds()
    {
        BackgroundYield y = SessionWithBusyProcesses();
        y.Begin("game started", settle: false);
        Assert.Equal([4, 4, 1], new[] { 50, 51, 52 }.Select(pid => _w.Procs[pid].Priority));

        y.End();

        Assert.Equal([5, 5, 5], new[] { 50, 51, 52 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Null(_w.State);
        Assert.True(Logged("memory priority restored for 3 processes"));
    }

    [Fact]
    public void ARestartedServiceRestoresTheInUseMemoryPriorityFromTheStateFile()
    {
        BackgroundYield y = SessionWithBusyProcesses();
        y.Begin("game started", settle: false);
        Assert.Equal(4, _w.Procs[50].Priority);

        Make().Recover(); // 서비스가 비정상 종료한 뒤의 시작: 상태 파일의 원래 값으로 되돌림

        Assert.Equal([5, 5, 5], new[] { 50, 51, 52 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Null(_w.State);
    }

    [Fact]
    public void AProcessThatBecomesIdleGoesToTheLowestAndOneThatBecomesBusyGoesBackToBelowNormalAtTheNextMaintenance()
    {
        BackgroundYield y = SessionWithBusyProcesses(); // 50·51 쓰는 중 (4), 52 쉼 (1)
        y.Begin("game started", settle: false);
        _ = _w.Add(10, "cod.exe");

        for (int minute = 1; minute <= 2; minute++) // 두 틱의 표본: 50 은 쉬고 52 는 쓰는 중이 됨
        {
            _w.Now = _w.Start + TimeSpan.FromMinutes(minute);
            _w.Procs[51].IoBytes += 60L * 64 * 1024;
            _w.Procs[52].CpuTicks += 60 * Second / 10;
            y.Tick(_w.Snapshot());
        }

        Assert.Equal([1, 4, 4], new[] { 50, 51, 52 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Equal([(50, 4), (51, 4), (52, 1), (50, 1), (52, 4)], _w.Sets);
        Assert.True(Logged("switched for 2"));
        Assert.Contains("\"priority\": 5", _w.State, StringComparison.Ordinal);
    }

    [Fact]
    public void ABusyProcessWhoseOriginalMemoryPriorityWasLowerIsNotRaisedAboveItWhenItGoesIdleAndBusyAgain()
    {
        _ = _w.Add(50, "idle-then-busy.exe", wsMib: 200, priority: 3);
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        Assert.Equal(1, _w.Procs[50].Priority); // 쉬는 동안 매우 낮음

        for (int minute = 1; minute <= 2; minute++)
        {
            _w.Now = _w.Start + TimeSpan.FromMinutes(minute);
            _w.Procs[50].CpuTicks += 60 * Second / 10;
            y.Tick(_w.Snapshot());
        }

        Assert.Equal(3, _w.Procs[50].Priority); // 쓰는 중이 되면 원래 값 (3) 으로: 보통보다 낮음 (4) 으로 올리지 않음
    }

    [Fact]
    public void ABusyProcessStartedAfterTheSessionIsAlsoSparedAtTheNextMaintenanceAndTheRetrimSkipsIt()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));
        _ = _w.Add(60, "late-busy.exe", wsMib: 400);
        _ = _w.Add(61, "late-idle.exe", wsMib: 300);
        _w.Now = _w.Start + TimeSpan.FromMinutes(1);
        y.Tick(_w.Snapshot()); // 표본: 둘 다 쉼
        _w.Procs[60].CpuTicks = 60 * Second / 10;

        TickAt(y, 2, 100, Lists(1000, 600));

        Assert.DoesNotContain(_w.Sets, s => s.Pid == 60 && s.Priority == 1); // 쓰는 중이라 매우 낮음으로는 낮추지 않음 (보통보다 낮음 4 까지만)
        Assert.Contains(_w.Sets, s => s.Pid == 61);
        Assert.DoesNotContain(60, _w.Trimmed);
        Assert.Contains(61, _w.Trimmed);
        Assert.True(Logged("1 in-use processes spared"));
    }

    [Fact]
    public void WithoutAUsageReadingNothingIsTrimmedOrLoweredToTheLowestMemoryPriority()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _w.UsageFails = true;

        Make().Begin("game started", settle: false);

        Assert.Empty(_w.Trimmed);
        Assert.Equal([(50, 4)], _w.Sets); // 사용량을 모르면 쓰는 중으로 봐 보통보다 낮음 (4) 까지만
        Assert.Equal([(50, 1)], _w.IoSets); // I/O 우선순위는 사용량과 무관하게 그대로
    }

    [Fact]
    public void WithoutEarlierSamplesEveryProcessCountsAsInUseUntilTicksHaveBuiltUpTheHistory()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        var y = new BackgroundYield(() => _settings, _w.Env(), _log); // 서비스가 막 시작해 표본이 없음

        y.Begin("game started", settle: false);

        Assert.Empty(_w.Trimmed);
        Assert.Equal([(50, 4)], _w.Sets);
        Assert.True(Logged("1 in-use processes spared"));
    }

    [Fact]
    public void TicksKeepSamplingWithoutASessionSoTheFirstTrimAlreadyKnowsWhoIsBusy()
    {
        _ = _w.Add(50, "busy.exe", wsMib: 500);
        _ = _w.Add(51, "idle.exe", wsMib: 400);
        var y = new BackgroundYield(() => _settings, _w.Env(), _log);
        y.Tick([]);
        _w.Now += TimeSpan.FromSeconds(30);
        _w.Procs[50].CpuTicks += 30 * Second / 10;
        y.Tick([]);
        _w.Now += TimeSpan.FromSeconds(30);
        _w.Procs[50].CpuTicks += 30 * Second / 10;

        y.Begin("game started", settle: false);

        Assert.Equal([51], _w.Trimmed);
        Assert.Equal([(50, 4), (51, 1)], _w.Sets); // 쓰는 중인 50 은 보통보다 낮음까지만
    }

    [Fact]
    public void TheRetrimIsSkippedWhileAvailableMemoryStillCoversTheGameAndTheFloor()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));
        _w.Avail = () => 16384;
        Assert.Single(_w.Trimmed);

        TickAt(y, 2, 100, Lists(1000, 600)); // 캐시는 재사용됐지만 가용 메모리가 충분

        Assert.Single(_w.Trimmed);
        Assert.True(Logged("background yield: not trimmed, memory is sufficient (available 16384 MiB, expected game use 8192 MiB, floor 8192 MiB), cache repurposed 600 MiB in 120 s"));
    }

    [Fact]
    public void TheRetrimCountsTheMemoryTheGameAlreadyTookOutOfWhatItStillNeeds()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => 16384;
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        Assert.Empty(_w.Trimmed);
        _w.Avail = () => 16384 - 8192 + 100; // 게임이 8092 MiB 를 이미 가져가 남은 예상은 100 MiB: 가용 8292 MiB 가 하한 8192 MiB + 100 MiB 를 채움

        _w.Now = _w.Start + TimeSpan.FromMinutes(2);
        _w.Procs[50].Ws = 500 * Mib;
        _w.ListsNow = Lists(1000, 600);
        y.Tick(_w.Snapshot());

        Assert.Empty(_w.Trimmed);
        Assert.True(Logged("not trimmed, memory is sufficient (available 8292 MiB"));
    }

    [Fact]
    public void TheShortfallSubtractsWhatTheGameProcessesAlreadyUseEvenWhenTheSessionStartsAfterTheGame()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe").UsageWs = 8000 * Mib; // 게임이 이미 예상 8192 MiB 중 8000 MiB 를 씀 (가용 메모리 감소는 세션 시작 전에 일어나 시작 기준으로는 0)
        _w.Avail = () => 3000;

        Make().Begin("game started", settle: false);

        Assert.True(Logged("trimmed 1 processes (480 MiB reclaimed of 500 MiB working set, shortfall 5384 MiB)")); // 하한 8192 + 남은 192 - 가용 3000
    }

    [Theory]
    [InlineData(2164, 10614, 6569, 4532, 8192)] // 11-29: 가용 변화 −4045 MiB + 게임 작업 집합 증가 4532 MiB = 487 MiB 가 기준 1082 MiB 에 못 미쳐 예전에는 이 플레이의 비우기가 멈췄음
    [InlineData(2396, 17214, 6441, 10542, 20480)] // 11-30: −10773 + 10542 = −231 MiB 가 기준 1198 MiB 에 못 미쳤음
    public void ARetrimThatTheOldGlobalStopWouldHaveBlockedIsAllowedWhenThePressureConditionsHold(long bigMib, long startAvailable, long nowAvailable, long gameWsMib, long footprintMib)
    {
        _ = _w.Add(50, "big.exe", wsMib: bigMib);
        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => startAvailable;
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        y.Footprint = name => name == "cod" ? ((long Mib, int Plays)?)(footprintMib, 5) : null;
        y.Begin("game started", settle: false);
        Assert.Single(_w.Trimmed);

        _w.Avail = () => nowAvailable; // 비운 뒤 게임이 가져가 가용이 내려감
        _w.Procs[10].UsageWs = gameWsMib * Mib;
        TickAt(y, 2, 300, Lists(1000, 600)); // 대상은 비운 직후 (20 MiB) 보다 280 MiB 늘었을 뿐 (회수량의 절반 미만)

        Assert.Equal([50, 50], _w.Trimmed);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("neither", StringComparison.Ordinal) || l.Contains("no more trimming", StringComparison.Ordinal));
        Assert.True(Logged("trimmed again 1 processes (280 MiB reclaimed of 300 MiB working set)"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("regain check: 1 processes checked for the first time, 0 newly marked as regained half or more of what was reclaimed (0 MiB regained)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void TheReclaimedAmountIsWhatTheTargetShrankByRightAfterTheTrimNotItsWholeWorkingSet()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(51, "small.exe", wsMib: 200);
        _w.Avail = () => 16384 - 600; // 600 MiB 모자람

        Make().Begin("game started", settle: false);

        // 500 → 20 (480 회수) 만으로는 600 에 모자라 200 → 20 (180 회수) 도 비움: 합계는 작업 집합 전체 (700) 가 아니라 실제 회수량 (660)
        Assert.Equal([50, 51], _w.Trimmed);
        Assert.True(Logged("trimmed 2 processes (660 MiB reclaimed of 700 MiB working set, shortfall 600 MiB)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ATargetThatRegainedHalfOfWhatWasReclaimedIsMarkedAndNeverTrimmedAgainAndTheSkipReasonSaysWhy()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));
        Assert.Single(_w.Trimmed);

        TickAt(y, 2, 260, Lists(1000, 600)); // 비운 직후 20 MiB 에서 240 MiB 늘어 회수량 480 MiB 의 절반

        Assert.Single(_w.Trimmed);
        Assert.True(Logged("not trimmed, no candidates (1 regained processes, 0 at the limit of 3 trims, 0 not grown since the last trim, 0 in-use processes spared (0 MiB working set)); shortfall 5904 MiB"), string.Join(" | ", _log.Lines));
        Assert.True(Logged("regain check: 1 processes checked for the first time, 1 newly marked as regained half or more of what was reclaimed (240 MiB regained)"), string.Join(" | ", _log.Lines));

        TickAt(y, 4, 400, Lists(1000, 1200)); // 늘어난 정도와 압박이 비우기 조건을 만족해도 되찬 대상으로 표시돼 이 세션에서는 비우지 않음
        Assert.Single(_w.Trimmed);
    }

    [Fact]
    public void ATargetIsTrimmedAtMostThreeTimesInASession()
    {
        _w.Avail = () => 10000; // 비워도 가용 메모리가 오르지 않아 회차마다 부족분이 같음
        BackgroundYield y = RunningSession(Lists(1000, 0), 6000);
        TickAt(y, 2, 2000, Lists(1000, 600)); // 두 번째 (회수량 5980 의 절반 미만을 되찾음)
        TickAt(y, 4, 1000, Lists(1000, 1200)); // 세 번째 (회수량 1980 의 절반 미만)
        Assert.Equal([50, 50, 50], _w.Trimmed);

        TickAt(y, 6, 400, Lists(1000, 1800)); // 회수량 980 의 절반 (490) 미만이고 뚜렷이 늘었지만 이미 세 번

        Assert.Equal([50, 50, 50], _w.Trimmed);
        Assert.True(Logged("not trimmed, no candidates (0 regained processes, 1 at the limit of 3 trims"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ANumberTakenOverByAnotherProcessLosesTheTrimRecordAndTheNewProcessIsTrimmedAsAFreshOne()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0), 2000);
        TickAt(y, 2, 400, Lists(1000, 0));
        _w.Procs[50].Created = 5000; // 같은 이름의 새 프로세스가 번호를 이어받음 (이전 기록의 생성 시각과 다름)
        TickAt(y, 4, 400, Lists(1000, 600)); // 낡은 기록이 남았다면 되찬 대상으로 건너뜀
        TickAt(y, 6, 400, Lists(1000, 1200));

        Assert.Equal([50, 50], _w.Trimmed);
    }

    [Fact]
    public void TheSkipReasonIsLoggedOncePerKindAndTheConditionNamesWhichConditionFailed()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));

        TickAt(y, 2, 40, Lists(1000, 100)); // 캐시 재사용 100 MiB < 512 MiB
        TickAt(y, 4, 40, Lists(1000, 200));
        TickAt(y, 6, 40, null); // 조회 불가

        Assert.Single(_log.Lines, l => l.Contains("not trimmed, condition not met (cache repurposed 100 MiB since the last check, less than 512 MiB)", StringComparison.Ordinal));
        Assert.Single(_log.Lines, l => l.Contains("not trimmed, condition not met (memory lists unreadable)", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTrimRecordsAreClearedWhenTheSessionEnds()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0));
        TickAt(y, 2, 260, Lists(1000, 600)); // 되찬 대상으로 표시됨
        Assert.Single(_w.Trimmed);

        y.End();
        _w.Procs[50].Ws = 500 * Mib;
        _w.Now += TimeSpan.FromMinutes(1);
        y.Tick(_w.Snapshot()); // 쉬는 표본을 쌓아 쓰는 프로세스로 가려지지 않게 함
        _w.Now += TimeSpan.FromMinutes(1);
        y.Tick(_w.Snapshot());
        y.Begin("game started", settle: false);

        Assert.Equal([50, 50], _w.Trimmed); // 다음 세션에서는 다시 비움
    }

    [Fact]
    public void AnAdditionalBeginInAnActiveSessionDoesNotTrimATargetThatRegainedHalfButStillTrimsOneThatDidNot()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0), 2000); // 시작에서 2000 → 20 MiB (회수량 1980 MiB)
        Assert.Single(_w.Trimmed);

        _w.Now = _w.Start + TimeSpan.FromSeconds(61); // 첫 유지 (2분) 전에 다른 등록 실행 파일이 떠 같은 경로가 다시 돎
        _w.Procs[50].Ws = 1500 * Mib; // 비운 직후보다 1480 MiB 늘어 회수량의 절반 (990) 이상
        y.Begin("another executable started", settle: false);

        Assert.Single(_w.Trimmed);

        _w.Now = _w.Start + TimeSpan.FromSeconds(125);
        _w.Procs[50].Ws = 1500 * Mib;
        y.Begin("another executable started", settle: false);
        Assert.Single(_w.Trimmed); // 되찬 대상으로 표시됐으므로 그 뒤의 표본과 상관없이 이 세션에서는 비우지 않음
    }

    [Fact]
    public void AnAdditionalBeginStillTrimsATargetThatGrewButRegainedLessThanHalfAndHonorsTheLimitOfThreeTrims()
    {
        _w.Avail = () => 10000;
        BackgroundYield y = RunningSession(Lists(1000, 0), 6000);
        TickAt(y, 2, 2000, Lists(1000, 600));
        TickAt(y, 4, 1000, Lists(1000, 1200));
        Assert.Equal([50, 50, 50], _w.Trimmed); // 세 번째까지 비움 (회수량 980 MiB)

        _w.Now = _w.Start + TimeSpan.FromMinutes(7);
        _w.Procs[50].Ws = 400 * Mib; // 뚜렷이 늘었고 회수량의 절반 (490) 미만이지만 이미 세 번
        y.Begin("another executable started", settle: false);

        Assert.Equal([50, 50, 50], _w.Trimmed);
    }

    [Fact]
    public void AnAdditionalBeginKeepsTheScopeOfMainAndTrimsATargetThatRegainedLessThanHalfWithoutTheIntervalAndCacheConditions()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0), 2000);
        _w.Now = _w.Start + TimeSpan.FromSeconds(61);
        _w.Procs[50].Ws = 400 * Mib; // 비운 직후 20 에서 380 늘어 (회수량 1980 의 절반 미만, 뚜렷이 늘었음)

        y.Begin("another executable started", settle: false);

        Assert.Equal([50, 50], _w.Trimmed); // 2분 간격과 캐시 재사용 조건은 이 경로에 걸리지 않음 (main 과 같은 범위)
    }

    [Fact]
    public void TheShortfallIsCountedByTheWorkingSetBeforeTheTrimSoTheNumberOfTrimmedProcessesDoesNotGrow()
    {
        _ = _w.Add(50, "mid.exe", wsMib: 500);
        _ = _w.Add(51, "small.exe", wsMib: 200);
        _w.Avail = () => 16384 - 490; // 490 MiB 모자람: 500 MiB 를 비우기 전 기준으로 세면 하나로 충분 (실제 회수량 480 MiB 로 세면 둘을 비움)

        Make().Begin("game started", settle: false);

        Assert.Equal([50], _w.Trimmed);
        Assert.True(Logged("trimmed 1 processes (480 MiB reclaimed of 500 MiB working set, shortfall 490 MiB)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void ASessionStopsTrimmingWhenWhatItEmptiedReachesHalfOfThePhysicalMemoryAndSaysSo()
    {
        _w.PhysicalRam = 2048 * Mib; // 세션 누적 상한 1024 MiB, 하한 4096 MiB
        _w.Avail = () => 10000;
        foreach (int pid in new[] { 50, 51, 52 })
        {
            _ = _w.Add(pid, $"big{pid}.exe", wsMib: 600);
        }

        _ = _w.Add(10, "cod.exe");
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();

        y.Begin("game started", settle: false);

        Assert.Equal([50, 51], _w.Trimmed); // 600 + 600 >= 1024 라 셋째는 비우지 않음
        _w.Avail = () => 10000;
        TickAt(y, 2, 600, Lists(1000, 600)); // 50 은 되찬 대상, 52 는 후보지만 누적 상한

        Assert.Equal([50, 51], _w.Trimmed);
        Assert.True(Logged("not trimmed, session limit reached (1200 MiB of working sets emptied in this session, limit 1024 MiB)"), string.Join(" | ", _log.Lines));
    }

    [Fact]
    public void WhenTheWorkingSetCannotBeReadRightAfterTheTrimTheReclaimedAmountIsZeroAndTheTargetIsNotMarkedAsRegained()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        _ = _w.TrimReadFails.Add(50);
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();

        y.Begin("trigger", settle: false);

        Assert.True(Logged("trimmed 1 processes (0 MiB reclaimed of 500 MiB working set"), string.Join(" | ", _log.Lines));
        TickAt(y, 2, 1200, Lists(1000, 600)); // 직후 값을 모르니 비우기 전 (500) 을 기준으로 두 배 이상, 256 MiB 이상 늘어난 것으로 봄
        Assert.Equal([50, 50], _w.Trimmed);
    }

    [Fact]
    public void ANumberTakenOverByAGameExecutableAfterTheTrimIsNeverOpenedByTheRegainCheck()
    {
        BackgroundYield y = RunningSession(Lists(1000, 0), 2000);
        int opened = _w.Described.Count(p => p == 50);
        _w.Procs[50].Exe = "cod.exe"; // 번호를 등록 게임이 이어받음
        _w.Procs[50].Created = 5000;
        _w.Procs[50].Path = @"D:\Games\cod\cod.exe";

        TickAt(y, 2, 600, Lists(1000, 600));

        Assert.Equal(opened, _w.Described.Count(p => p == 50)); // 이름 제외 규칙에서 걸러 열지 않음
        Assert.Single(_w.Trimmed);
    }

    [Fact]
    public void WhenEveryWriteOfARoundFailsTheLogSaysTrimmingFailedInsteadOfTrimmedAgainZero()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        _w.Avail = () => 16384;
        _w.ListsNow = Lists(1000, 0);
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        Assert.Empty(_w.Trimmed);
        _w.Avail = () => 1000;
        _ = _w.DeniedPids.Add(50);

        TickAt(y, 2, 500, Lists(1000, 600));

        Assert.Single(_w.Trimmed);
        Assert.True(Logged("trimming failed for 1 processes (1 failed (1 access denied, 0 ended, 0 other))"), string.Join(" | ", _log.Lines));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("trimmed again 0", StringComparison.Ordinal));
    }

    [Fact]
    public void ACheckWithNoEarlierReadingOfTheMemoryListsIsToldApartFromUnreadableStatistics()
    {
        _ = _w.Add(50, "big.exe", wsMib: 500);
        _ = _w.Add(10, "cod.exe");
        _w.ListsNow = null; // 세션 시작에서 읽지 못함
        BackgroundYield y = Make();
        y.Begin("trigger", settle: false);

        TickAt(y, 2, 40, Lists(1000, 600)); // 이번에는 읽었지만 비교할 이전 값이 없음

        Assert.True(Logged("condition not met (no earlier reading of the memory lists to compare with"), string.Join(" | ", _log.Lines));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("memory lists unreadable", StringComparison.Ordinal));
    }

    [Fact]
    public void CpuPriorityIsOffByDefaultAndNeitherReadNorWrittenThen()
    {
        _settings = _settings with { Memory = MemorySettings.Default with { BackgroundYield = true } }; // CPU 등급 기본 꺼짐만 시험하므로 배경 양보는 켬
        _ = _w.Add(50, "normal.exe");
        _ = _w.Add(10, "cod.exe");

        Make().Begin("game started", settle: false);

        Assert.Empty(_w.CpuReads);
        Assert.Empty(_w.CpuSets);
        Assert.Equal([(50, 1)], _w.Sets);
        Assert.Equal([(50, 1)], _w.IoSets);
    }

    [Fact]
    public void ARestartInsideASessionThatAlreadyLoweredProcessesStillLowersTheirCpuClassOnceTheSettingIsOnAtTheNextTick()
    {
        _settings = _settings with { Memory = new MemorySettings(true, true, true, false) };
        _ = _w.Add(50, "normal.exe");
        _ = _w.Add(10, "cod.exe");
        BackgroundYield y = Make();
        y.Begin("game started", settle: false);
        Assert.Empty(_w.CpuSets);
        _settings = _settings with { Memory = new MemorySettings(true, true, true, true) };
        _w.Now += TimeSpan.FromSeconds(61);

        y.Begin("game started", settle: false); // 같은 세션 안의 두 번째 시작: 이미 낮춘 대상은 다시 보지 않음
        y.Tick(_w.Snapshot());

        Assert.Equal([(50, 0x4000)], _w.CpuSets);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(5);
        }

        Assert.True(condition(), "condition was not met before the timeout");
    }

    private sealed class CapturingWatcher : IProcessWatcher
    {
        public volatile Action<ProcessStart>? OnStart;

        public async Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken)
        {
            OnStart = onStart;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 종료
            }
        }
    }
}

/// 쓰고 있는 프로세스 판정의 값 규칙 (프로세스·시계 없이).
public sealed class UsageWindowTests
{
    private static readonly TimeSpan T0 = TimeSpan.Zero; // 단조 시계 값

    private static ProcessUsage U(int pid, long cpuTicks, long ioBytes = 0) => new(pid, "p.exe", cpuTicks, 0, ioBytes, 0, 1); // 생성 시각 1 (조회된 값)

    private static UsageWindow Two(ProcessUsage before, ProcessUsage after, int seconds = 60)
    {
        var w = new UsageWindow();
        w.Add(T0, [before]);
        w.Add(T0 + TimeSpan.FromSeconds(seconds), [after]);
        return w;
    }

    [Fact]
    public void WithoutTwoSamplesFarEnoughApartItCannotJudgeAndCountsAsInUse()
    {
        var w = new UsageWindow();
        Assert.True(w.IsInUse(1, 1));
        w.Add(T0, [U(1, 0)]);
        Assert.True(w.IsInUse(1, 1));
        w.Add(T0 + TimeSpan.FromSeconds(9), [U(1, 0)]);
        Assert.True(w.IsInUse(1, 1)); // 간격 10초 미만
        w.Add(T0 + TimeSpan.FromSeconds(10), [U(1, 0)]);
        Assert.False(w.IsInUse(1, 1));
    }

    [Fact]
    public void AfterALongGapBetweenSamplesOldSamplesAreDroppedAndEveryProcessCountsAsInUseUntilNewOnesBuildUp()
    {
        var w = new UsageWindow();
        w.Add(T0, [U(1, 0), U(2, 0)]);
        w.Add(T0 + TimeSpan.FromSeconds(60), [U(1, 0), U(2, 0)]);
        Assert.False(w.IsInUse(1, 1)); // 정상 간격: 쉬는 프로세스는 쉬는 것으로

        TimeSpan wake = T0 + TimeSpan.FromSeconds(60) + UsageWindow.MaxGap + TimeSpan.FromSeconds(1); // 절전에서 깨어남
        w.Add(wake, [U(1, 0), U(2, 0)]);
        Assert.True(w.IsInUse(1, 1));
        Assert.True(w.IsInUse(2, 1)); // 옛 표본과 비교하지 않음
        w.Add(wake + TimeSpan.FromSeconds(30), [U(1, 0), U(2, 100_000_000)]);
        Assert.False(w.IsInUse(1, 1)); // 새로 쌓인 표본 둘로 다시 판정
        Assert.True(w.IsInUse(2, 1));
    }

    [Fact]
    public void ASampleThatIsExactlyMaxGapLaterOrCameBeforeTheLastOneIsHandledBySameRule()
    {
        var w = new UsageWindow();
        w.Add(T0, [U(1, 0)]);
        w.Add(T0 + UsageWindow.MaxGap, [U(1, 0)]); // 정확히 MaxGap: 판정에 씀
        Assert.False(w.IsInUse(1, 1));
        w.Add(T0, [U(1, 0)]); // 시계가 되돌아감: 버리고 새로 쌓음
        Assert.True(w.IsInUse(1, 1));
    }

    [Fact]
    public void CpuAtHalfAPercentOfACoreOrMoreIsInUse()
    {
        Assert.True(Two(U(1, 0), U(1, 3_000_000)).IsInUse(1, 1)); // 60초에 0.3초 = 0.5%
        Assert.False(Two(U(1, 0), U(1, 2_999_999)).IsInUse(1, 1));
    }

    [Fact]
    public void ReadPlusWriteTransferAt32KibPerSecondOrMoreIsInUse()
    {
        Assert.True(Two(U(1, 0, 0), U(1, 0, 60L * 32 * 1024)).IsInUse(1, 1));
        Assert.False(Two(U(1, 0, 0), U(1, 0, (60L * 32 * 1024) - 1)).IsInUse(1, 1));
    }

    [Fact]
    public void AProcessThatIsNotInTheBaselineIsJudgedByItsWholeTotalAndOneMissingFromTheLatestSampleIsInUse()
    {
        var w = new UsageWindow();
        w.Add(T0, [U(9, 0)]);
        w.Add(T0 + TimeSpan.FromSeconds(60), [U(1, 3_000_000), U(2, 100)]);
        Assert.True(w.IsInUse(1, 1)); // 구간 안에 떠서 누계 전체가 사용량
        Assert.False(w.IsInUse(2, 1));
        Assert.True(w.IsInUse(3, 1)); // 최근 표본에 없음: 모름
    }

    [Fact]
    public void AReusedPidWhoseTotalsAreSmallerThanTheBaselineIsJudgedByItsOwnTotals()
    {
        Assert.False(Two(U(1, 900_000_000, 900_000_000), U(1, 100, 100)).IsInUse(1, 1));
    }

    [Fact]
    public void TheBaselineIsTheNewestSampleAtLeastOneWindowOldSoAnOldBurstDropsOut()
    {
        var w = new UsageWindow();
        w.Add(T0, [U(1, 0)]);
        w.Add(T0 + TimeSpan.FromSeconds(30), [U(1, 100_000_000)]); // 10초 분량의 CPU 를 쓴 뒤
        w.Add(T0 + TimeSpan.FromSeconds(60), [U(1, 100_000_000)]);
        Assert.True(w.IsInUse(1, 1)); // 기준은 0초 표본: 구간 안에 있음
        w.Add(T0 + TimeSpan.FromSeconds(90), [U(1, 100_000_000)]);
        Assert.False(w.IsInUse(1, 1)); // 기준이 30초 표본으로 옮겨 가 그 뒤로는 쉼
    }
}

/// 실제 Windows 호출: 시험이 직접 띄운 자식 프로세스에 조회·비우기·메모리 우선순위 변경이 되는지. 관리자 권한은 필요 없습니다 (같은 사용자의 프로세스).
[Trait("Category", "Live")]
public sealed class ProcessMemoryLiveTests
{
    [Fact]
    public void WrapperDescribesTrimsAndLowersThenRestoresTheMemoryPriorityOfAChildProcess()
    {
        using Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        int pid = child.Id;
        try
        {
            ProcessInfo? info = ProcessMemory.Describe(pid);
            Assert.NotNull(info);
            Assert.EndsWith("ping.exe", info.Value.Path, StringComparison.OrdinalIgnoreCase);
            Assert.True(info.Value.WorkingSetBytes > 0);
            Assert.True(info.Value.Created > 0);
            Assert.Equal((uint)Process.GetCurrentProcess().SessionId, ProcessMemory.SessionId(pid));

            int? original = ProcessMemory.MemoryPriority(pid);
            Assert.NotNull(original);
            Assert.True(LiveWrite.MemoryPriority(pid, ProcessMemory.PriorityVeryLow));
            Assert.Equal(ProcessMemory.PriorityVeryLow, ProcessMemory.MemoryPriority(pid));
            Assert.True(LiveWrite.MemoryPriority(pid, original.Value));
            Assert.Equal(original, ProcessMemory.MemoryPriority(pid));
            Assert.True(LiveWrite.Trim(pid));
        }
        finally
        {
            child.Kill();
        }

        child.WaitForExit();
        Assert.Null(ProcessMemory.Describe(pid)); // 끝난 프로세스는 예외 없이 null
        Assert.False(LiveWrite.Trim(pid));
    }
}

/// 실제 Windows 호출: 시험이 직접 띄운 자식 프로세스에만 쓰기를 시도합니다. 생성 시각이 다르면 (번호를 다른 프로세스가 이어받은 경우) 쓰지 않고 Ended 로 돌려주는지.
[Trait("Category", "Live")]
public sealed class ProcessWriteGuardLiveTests
{
    [Fact]
    public void AWriteWithAStaleCreationTimeIsRefusedAsEndedAndLeavesTheChildUntouchedWhileTheRightOneIsWritten()
    {
        using Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            int pid = child.Id;
            long created = ProcessMemory.Describe(pid)!.Value.Created;
            int? memory = ProcessMemory.MemoryPriority(pid);
            int? io = ProcessMemory.IoPriority(pid);
            int? cpu = ProcessMemory.CpuPriorityClass(pid);

            Assert.Equal(WriteResult.Ended, ProcessMemory.SetMemoryPriority(pid, created + 1, ProcessMemory.PriorityVeryLow));
            Assert.Equal(WriteResult.Ended, ProcessMemory.SetIoPriority(pid, created + 1, ProcessMemory.IoPriorityLow));
            Assert.Equal(WriteResult.Ended, ProcessMemory.SetCpuPriorityClass(pid, created + 1, ProcessMemory.CpuClassBelowNormal));
            Assert.Equal(WriteResult.Ended, ProcessMemory.Trim(pid, created + 1).Result);
            TrimOutcome trimmed = ProcessMemory.Trim(pid, created); // 같은 핸들에서 읽은 직전·직후 작업 집합
            Assert.Equal(WriteResult.Done, trimmed.Result);
            Assert.True(trimmed.Before > 0 && trimmed.After >= 0 && trimmed.After <= trimmed.Before, $"{trimmed.Before} -> {trimmed.After}");
            Assert.Equal((memory, io, cpu), (ProcessMemory.MemoryPriority(pid), ProcessMemory.IoPriority(pid), ProcessMemory.CpuPriorityClass(pid)));

            Assert.Equal(WriteResult.Done, ProcessMemory.SetMemoryPriority(pid, created, ProcessMemory.PriorityVeryLow));
            Assert.Equal(ProcessMemory.PriorityVeryLow, ProcessMemory.MemoryPriority(pid));
            Assert.Equal(WriteResult.Done, ProcessMemory.SetMemoryPriority(pid, created, memory!.Value));
            Assert.Equal(WriteResult.Ended, ProcessMemory.SetMemoryPriority(1 << 30, created, ProcessMemory.PriorityVeryLow)); // 없는 번호

            // 되돌리기는 같은 핸들에서 현재 값을 다시 읽음: 서비스가 쓰는 값 (1) 이면 원래 값을 쓰고, 프로그램이 바꾼 값 (3) 이면 쓰지 않음
            Assert.Equal(WriteResult.Done, ProcessMemory.SetMemoryPriority(pid, created, ProcessMemory.PriorityVeryLow));
            Assert.Equal(WriteResult.Done, ProcessMemory.RestoreMemoryPriority(pid, created, memory.Value));
            Assert.Equal(memory, ProcessMemory.MemoryPriority(pid));
            Assert.Equal(WriteResult.Done, ProcessMemory.SetMemoryPriority(pid, created, 3));
            Assert.Equal(WriteResult.Changed, ProcessMemory.RestoreMemoryPriority(pid, created, memory.Value));
            Assert.Equal(3, ProcessMemory.MemoryPriority(pid));
            Assert.Equal(WriteResult.Done, ProcessMemory.SetIoPriority(pid, created, ProcessMemory.IoPriorityNormal)); // 다른 시험이 시험 프로세스를 낮췄을 수 있어 자식의 값을 명시
            Assert.Equal(WriteResult.Done, ProcessMemory.SetCpuPriorityClass(pid, created, ProcessMemory.CpuClassNormal));
            Assert.Equal(WriteResult.Changed, ProcessMemory.RestoreIoPriority(pid, created, ProcessMemory.IoPriorityNormal)); // 낮추지 않았으니 서비스가 쓴 값이 아님
            Assert.Equal(WriteResult.Changed, ProcessMemory.RestoreCpuPriorityClass(pid, created, ProcessMemory.CpuClassNormal));
            Assert.Equal(WriteResult.Done, ProcessMemory.SetIoPriority(pid, created, ProcessMemory.IoPriorityLow));
            Assert.Equal(WriteResult.Done, ProcessMemory.RestoreIoPriority(pid, created, ProcessMemory.IoPriorityNormal));
            Assert.Equal(ProcessMemory.IoPriorityNormal, ProcessMemory.IoPriority(pid));
            Assert.Equal(WriteResult.Ended, ProcessMemory.RestoreMemoryPriority(pid, created + 1, memory.Value));
        }
        finally
        {
            child.Kill();
        }
    }
}

/// 실제 Windows 호출: 시험이 직접 띄운 자식 프로세스와 시험 프로세스 자신의 CPU 우선순위 등급만 바꿉니다 (끝나면 원래 값으로). 관리자 권한은 필요 없습니다.
[Trait("Category", "Live")]
public sealed class ProcessCpuClassLiveTests
{
    [Fact]
    public void ANormalChildIsLoweredToBelowNormalAndRestoredAndALoweredParentPassesItToANewChild()
    {
        using Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        int self = Environment.ProcessId;
        int? selfOriginal = ProcessMemory.CpuPriorityClass(self);
        try
        {
            Assert.Equal(ProcessMemory.CpuClassNormal, ProcessMemory.CpuPriorityClass(child.Id));
            Assert.True(LiveWrite.CpuClass(child.Id, ProcessMemory.CpuClassBelowNormal));
            Assert.Equal(ProcessMemory.CpuClassBelowNormal, ProcessMemory.CpuPriorityClass(child.Id));
            Assert.True(LiveWrite.CpuClass(child.Id, ProcessMemory.CpuClassNormal));
            Assert.Equal(ProcessMemory.CpuClassNormal, ProcessMemory.CpuPriorityClass(child.Id));

            Assert.Equal(ProcessMemory.CpuClassNormal, selfOriginal);
            Assert.True(LiveWrite.CpuClass(self, ProcessMemory.CpuClassBelowNormal));
            using Process grandchild = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            try
            {
                Assert.Equal(ProcessMemory.CpuClassBelowNormal, ProcessMemory.CpuPriorityClass(grandchild.Id)); // 낮춘 부모가 띄운 자식은 낮은 등급으로 시작
            }
            finally
            {
                grandchild.Kill();
            }
        }
        finally
        {
            _ = LiveWrite.CpuClass(self, selfOriginal ?? ProcessMemory.CpuClassNormal);
            child.Kill();
        }

        Assert.Equal(selfOriginal, ProcessMemory.CpuPriorityClass(self));
        child.WaitForExit();
        Assert.Null(ProcessMemory.CpuPriorityClass(1 << 30)); // 없는 프로세스는 예외 없이 null/false
        Assert.False(LiveWrite.CpuClass(1 << 30, ProcessMemory.CpuClassBelowNormal));
    }

    /// 실제 호출로 배경 양보 전체 경로를 돕니다: 처리 대상 목록만 시험이 띄운 자식 프로세스로 좁히고 (다른 프로그램은 건드리지 않음), 나머지는 실제 Windows 호출입니다.
    [Fact]
    public void TheBackgroundYieldLowersOnlyNormalChildrenAndRestoresThemWhileAChildAtHighIsLeftAlone()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cpuyield_live_" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "cpuyield_probe.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        var children = new List<Process>();
        string? state = null;
        try
        {
            for (int i = 0; i < 3; i++)
            {
                children.Add(Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!);
            }

            int[] pids = [.. children.Select(c => c.Id)];
            Assert.True(LiveWrite.CpuClass(pids[2], 0x80)); // 셋째는 사용자가 높음으로 정한 프로세스
            var env = new BackgroundYieldEnv
            {
                Processes = () => [.. ProcessSnapshot.Take().Where(p => pids.Contains(p.Pid)), (1 << 29, "cod.exe")], // 게임이 떠 있는 것으로 보이게 함 (이름 단계에서 걸러져 열지 않음)
                SessionId = ProcessMemory.SessionId,
                Describe = ProcessMemory.Describe,
                Trim = ProcessMemory.Trim,
                MemoryPriority = ProcessMemory.MemoryPriority,
                SetMemoryPriority = ProcessMemory.SetMemoryPriority,
                IoPriority = ProcessMemory.IoPriority,
                SetIoPriority = ProcessMemory.SetIoPriority,
                CpuClass = ProcessMemory.CpuPriorityClass,
                SetCpuClass = ProcessMemory.SetCpuPriorityClass,
                RestoreMemoryPriority = ProcessMemory.RestoreMemoryPriority,
                RestoreIoPriority = ProcessMemory.RestoreIoPriority,
                RestoreCpuClass = ProcessMemory.RestoreCpuPriorityClass,
                AvailableMib = () => 100000,
                WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                SelfPid = Environment.ProcessId,
                ReadState = () => state,
                WriteState = text => state = text,
                DeleteState = () => state = null,
            };
            var log = new ListLog();
            var yielder = new BackgroundYield(() => new AsterSettings(1000, [Games.Make("cod", "cod.exe")]) with { Memory = new MemorySettings(BackgroundYield: true, BackgroundCpuPriority: true) }, env, log);

            yielder.Begin("test", settle: false);

            Assert.Equal([ProcessMemory.CpuClassBelowNormal, ProcessMemory.CpuClassBelowNormal, 0x80], pids.Select(p => ProcessMemory.CpuPriorityClass(p)!.Value));
            Assert.True(state!.Contains("\"cpu_priority\": 32", StringComparison.Ordinal), state + string.Join("|", log.Lines));
            Assert.Contains(log.Lines, l => l.Contains("CPU priority lowered for 2", StringComparison.Ordinal));

            yielder.End();

            Assert.Equal([ProcessMemory.CpuClassNormal, ProcessMemory.CpuClassNormal, 0x80], pids.Select(p => ProcessMemory.CpuPriorityClass(p)!.Value));
            Assert.Null(state);
            Assert.Contains(log.Lines, l => l.Contains("CPU priority restored for 2 processes", StringComparison.Ordinal));
        }
        finally
        {
            foreach (Process c in children)
            {
                c.Kill();
                c.WaitForExit();
                c.Dispose();
            }

            Directory.Delete(dir, true);
        }
    }
}

/// 실제 Windows 호출: 시험 프로세스 자신과 자신이 띄운 자식 프로세스의 I/O 우선순위만 바꿉니다 (다른 프로세스는 건드리지 않음, 끝나면 원래 값으로). 관리자 권한은 필요 없습니다.
[Trait("Category", "Live")]
public sealed class ProcessIoPriorityLiveTests
{
    [Fact]
    public void LoweringTheProcessIsInheritedByANewChildAndRestoringBringsTheOriginalBack()
    {
        int self = Environment.ProcessId;
        int? original = ProcessMemory.IoPriority(self);
        Assert.NotNull(original);
        Assert.True(LiveWrite.IoPriority(self, ProcessMemory.IoPriorityLow));
        try
        {
            Assert.Equal(ProcessMemory.IoPriorityLow, ProcessMemory.IoPriority(self));
            using Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            try
            {
                Assert.Equal(ProcessMemory.IoPriorityLow, ProcessMemory.IoPriority(child.Id)); // 낮춘 부모가 띄운 자식은 낮음으로 시작
                Assert.True(LiveWrite.IoPriority(child.Id, ProcessMemory.IoPriorityNormal));
                Assert.Equal(ProcessMemory.IoPriorityNormal, ProcessMemory.IoPriority(child.Id));
            }
            finally
            {
                child.Kill();
                child.WaitForExit();
            }

            Assert.Null(ProcessMemory.IoPriority(1 << 30)); // 없는 프로세스는 예외 없이 null/false
            Assert.False(LiveWrite.IoPriority(1 << 30, ProcessMemory.IoPriorityLow));
        }
        finally
        {
            Assert.True(LiveWrite.IoPriority(self, original.Value));
        }

        Assert.Equal(original, ProcessMemory.IoPriority(self));
    }

    [Fact]
    public void AWindowsFolderChildAndItsOwnChildStartedByTheLoweredTestProcessInheritLowAndAreRestorable()
    {
        int self = Environment.ProcessId;
        int? original = ProcessMemory.IoPriority(self);
        Assert.NotNull(original);
        Assert.True(LiveWrite.IoPriority(self, ProcessMemory.IoPriorityLow));
        try
        {
            using Process shell = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
            try
            {
                ProcessInfo? info = ProcessMemory.Describe(shell.Id);
                Assert.NotNull(info);
                Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), info.Value.Path, StringComparison.OrdinalIgnoreCase); // 경로 규칙으로 빠지는 프로세스
                Assert.Equal(self, info.Value.Parent);
                Assert.Equal(ProcessMemory.IoPriorityLow, ProcessMemory.IoPriority(shell.Id));
                int? grandchild = null;
                for (int i = 0; i < 100 && grandchild is null; i++)
                {
                    grandchild = Process.GetProcessesByName("ping").Select(p => p.Id).Cast<int?>().FirstOrDefault(id => ProcessMemory.Describe(id!.Value)?.Parent == shell.Id);
                    if (grandchild is null)
                    {
                        Thread.Sleep(50);
                    }
                }

                Assert.NotNull(grandchild);
                Assert.Equal(ProcessMemory.IoPriorityLow, ProcessMemory.IoPriority(grandchild.Value)); // 낮은 값을 물려받은 손자
                Assert.True(LiveWrite.IoPriority(shell.Id, ProcessMemory.IoPriorityNormal));
                Assert.Equal(ProcessMemory.IoPriorityNormal, ProcessMemory.IoPriority(shell.Id));
            }
            finally
            {
                foreach (Process p in Process.GetProcessesByName("ping").Where(p => ProcessMemory.Describe(p.Id)?.Parent == shell.Id))
                {
                    p.Kill();
                }

                shell.Kill();
                shell.WaitForExit();
            }
        }
        finally
        {
            Assert.True(LiveWrite.IoPriority(self, original.Value));
        }
    }
}

/// 실제 Windows 호출: 읽기만 합니다. 시험이 직접 띄운 자식 프로세스의 부모 pid 가 시험 프로세스로 나오는지.
[Trait("Category", "Live")]
public sealed class ProcessParentLiveTests
{
    [Fact]
    public void DescribeReportsTheCreatingProcessAsTheParentOfAChildProcess()
    {
        using Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            ProcessInfo? info = ProcessMemory.Describe(child.Id);
            Assert.NotNull(info);
            Assert.Equal(Environment.ProcessId, info.Value.Parent);
        }
        finally
        {
            child.Kill();
        }
    }
}

/// 실제 Windows 호출: 대기 목록 조회가 값을 돌려주고 합이 물리 RAM 을 넘지 않는지. 권한을 켤 수 있는 (관리자) 토큰이 필요합니다.
[Trait("Category", "Live")]
public sealed class MemoryListLiveTests
{
    [Fact]
    public void QueryReturnsHeadroomAndCacheReuseWithinPhysicalMemory()
    {
        MemoryLists? lists = MemoryListInfo.Query();

        Assert.NotNull(lists);
        Assert.True(lists.Value.HeadroomBytes > 0);
        Assert.True(lists.Value.HeadroomBytes <= SystemMemory.TotalBytes());
        Assert.True(lists.Value.CacheRepurposedBytes >= 0);
    }
}
