using System.Diagnostics;
using System.Text.Json.Nodes;
using AsterCache.Core.Logging;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 가짜 세계: 프로세스 표와 호출 기록, 상태 파일. 조회·되돌리기 호출이 어느 pid 로 갔는지 남깁니다.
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
    }

    public Dictionary<int, Proc> Procs { get; } = [];

    public List<int> Described { get; } = [];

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

    /// 세션 id 를 읽지 못하는 pid (일시 실패를 흉내).
    public HashSet<int> SessionUnknown { get; } = [];

    /// 쓰기가 접근 거부로 실패하는 pid (같은 프로세스인데 권한이 없음을 흉내).
    public HashSet<int> DeniedPids { get; } = [];

    public DateTimeOffset Boot { get; set; } = DateTimeOffset.UnixEpoch;

    public int ProcessListCalls;

    public int StateWrites;

    public string? State { get; set; }

    /// 우선순위 쓰기가 실패하는 pid (같은 프로세스인데 쓰기 실패를 흉내).
    public HashSet<int> SetFails { get; } = [];

    public bool WriteFails { get; set; }

    /// 상태 파일을 읽지 못함 (다른 프로세스가 잠근 경우를 흉내).
    public bool ReadStateFails { get; set; }

    /// 프로세스 열거가 예외를 던짐.
    public bool ListThrows { get; set; }

    /// 시스템 프로세스 조회 (부모 번호·생성 시각) 가 실패함.
    public bool UsageFails { get; set; }

    /// 시스템 조회를 읽기 직전에 부릅니다 (읽는 차례 번호, 1부터): 두 조회 사이에 세계가 바뀌는 경우를 흉내.
    public Action<int>? BeforeUsageRead { get; set; }

    /// 시스템 조회를 부른 횟수.
    public int UsageReads { get; private set; }

    private bool ReadUsage(List<ProcessUsage> list)
    {
        UsageReads++;
        BeforeUsageRead?.Invoke(UsageReads);
        list.Clear();
        if (UsageFails)
        {
            return false;
        }

        list.AddRange(Procs.Select(p => new ProcessUsage(p.Key, p.Value.Exe, 0, 0, 0, 0, p.Value.Created, false, p.Value.Parent)));
        return true;
    }

    public IReadOnlyList<string> KnownFolders { get; set; } = [];

    public int SelfPid { get; set; } = -1;

    public DateTimeOffset Start { get; } = DateTimeOffset.UnixEpoch.AddDays(1);

    /// 쓰기가 그 밖의 실패 (Failed) 일 때 함께 돌려주는 Win32 오류 번호 (되돌리기 로그가 번호를 남기는지 보려고).
    public ProcessWriteError FailureError { get; set; }

    /// 상태 파일 항목 하나: 낮춘 시각은 가짜 세계의 시작, extra 는 항목 끝에 덧붙일 키 (예: ", \"io_priority\": 2").
    public string Entry(int pid, string exe, int priority = 5, long created = 1000, string extra = "") =>
        $"{{\"pid\": {pid}, \"exe\": \"{exe}\", \"created\": {created}, \"lowered_at\": {Start.ToFileTime()}, \"priority\": {priority}{extra}}}";

    public void Seed(params string[] entries) => State = "{\"lowered\": [" + string.Join(", ", entries) + "]}";

    public Proc Add(int pid, string exe, uint session = 1, string? path = null, long wsMib = 10, int priority = 5) =>
        Procs[pid] = new Proc { Exe = exe, Session = session, Path = path ?? @"C:\Users\u\AppData\Local\Programs\app\" + exe, Ws = wsMib * Mib, Priority = priority };

    /// 조회·쓰기·우선순위 읽기가 닿은 모든 pid (제외 대상은 여기에 한 번도 없어야 함).
    public IEnumerable<int> Touched => Described.Concat(Sets.Select(s => s.Pid)).Concat(PriorityReads).Concat(IoSets.Select(s => s.Pid)).Concat(IoReads).Concat(CpuSets.Select(s => s.Pid)).Concat(CpuReads).Distinct();

    public IReadOnlyList<(int Pid, string Exe)> Snapshot() => [.. Procs.Select(p => (p.Key, p.Value.Exe))];

    public BackgroundYield Yielder(Func<AsterSettings> settings, ILog log) => new(settings, Env(), log);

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

    private WriteResult RestoreMemory(int pid, long created, int original) => RestoreWrite(pid, created, original, p => p.Priority, ProcessMemory.IsServiceMemoryPriority, SetFails, Sets, (p, v) => p.Priority = v);

    private WriteResult RestoreIo(int pid, long created, int original) => RestoreWrite(pid, created, original, p => p.Io, v => v == ProcessMemory.IoPriorityLow, IoSetFails, IoSets, (p, v) => p.Io = v);

    private WriteResult RestoreCpu(int pid, long created, int original) => RestoreWrite(pid, created, original, p => p.Cpu, v => v == ProcessMemory.CpuClassBelowNormal, CpuSetFails, CpuSets, (p, v) => p.Cpu = v);

    private ProcessWriteOutcome WithError(WriteResult result) => new(result, result == WriteResult.Failed ? FailureError : default);

    public BackgroundYieldEnv Env() => new()
    {
        ProcessesChecked = () => ListThrows ? throw new InvalidOperationException("enumeration failed") : ([.. Snapshot().Where(p => !HiddenFromEnumeration.Contains(p.Pid))], HiddenFromEnumeration.Count == 0),
        RestoreMemoryPriority = RestoreMemory,
        RestoreMemoryPriorityDetailed = (pid, created, original) => WithError(RestoreMemory(pid, created, original)),
        RestoreIoPriority = RestoreIo,
        RestoreIoPriorityDetailed = (pid, created, original) => WithError(RestoreIo(pid, created, original)),
        RestoreCpuClass = RestoreCpu,
        RestoreCpuClassDetailed = (pid, created, original) => WithError(RestoreCpu(pid, created, original)),
        Processes = () =>
        {
            ProcessListCalls++;
            return Snapshot();
        },
        SessionId = pid => !SessionUnknown.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Session : null,
        Describe = pid =>
        {
            Described.Add(pid);
            return !DescribeFails.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? new ProcessInfo(p.Path, p.Ws, DescribedCreated.TryGetValue(pid, out long created) ? created : p.Created, p.Parent) : null;
        },
        MemoryPriority = pid =>
        {
            PriorityReads.Add(pid);
            return !ReadsFail.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Priority : null;
        },
        IoPriority = pid =>
        {
            IoReads.Add(pid);
            return !ReadsFail.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Io : null;
        },
        CpuClass = pid =>
        {
            CpuReads.Add(pid);
            return !ReadsFail.Contains(pid) && Procs.TryGetValue(pid, out Proc? p) ? p.Cpu : null;
        },
        Usage = ReadUsage,
        BootTime = () => Boot,
        ReadState = () => ReadStateFails ? throw new IOException("locked") : State,
        WriteState = text =>
        {
            StateWrites++;
            State = WriteFails ? throw new IOException("disk full") : text;
        },
        DeleteState = () => State = null,
        KnownGameFolders = () => KnownFolders,
        WindowsDir = @"C:\Windows",
        SelfPid = SelfPid,
    };
}

/// 이전 판이 낮춰 두고 비정상 종료한 우선순위의 되돌리기 (서비스 시작 때 한 번), 상태 파일, 물려받은 자식 찾기.
public sealed class BackgroundYieldTests
{
    private readonly ListLog _log = new();
    private readonly YieldWorld _w = new();
    private readonly AsterSettings _settings = new(1000, [Cod()]);

    private static GameSettings Cod() => Games.Make("cod", "cod.exe") with { Prewarm = PrewarmSettings.Default with { TriggerExes = ["codlauncher.exe"] } };

    private BackgroundYield Make() => _w.Yielder(() => _settings, _log);

    private bool Logged(string text) => _log.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));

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

    // 직전 실행이 big.exe (50, 원래 메모리 5·I/O 2·CPU 보통) 를 낮추고 비정상 종료한 상태: 프로세스는 낮은 값으로 떠 있고 상태 파일에 원래 값이 남아 있음.
    private void RunningYield()
    {
        YieldWorld.Proc big = _w.Add(50, "big.exe", wsMib: 500, priority: 1);
        (big.Io, big.Cpu) = (1, 0x4000);
        _ = _w.Add(10, "cod.exe");
        _w.Seed(_w.Entry(50, "big.exe", extra: ", \"io_priority\": 2, \"cpu_priority\": 32"));
    }

    [Fact]
    public void ARestartedServiceAlsoRestoresChildrenStartedAfterTheLastRecordButNotOnesCreatedBeforeTheParentWasLowered()
    {
        RunningYield();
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

    // 낮춘 부모 (pid 50) 가 끝나고 같은 pid 를 대상이 아닌 프로세스가 다시 씀. 그 프로세스가 띄운 낮은 값의 자식은 Windows 폴더 하나, 일반 폴더 하나.
    private void ReusedParentPid(string exe, uint session)
    {
        RunningYield();
        _ = _w.Procs.Remove(50);
        _w.Add(50, exe, session: session).Created = _w.Start.ToFileTime() + (60 * Second);
        _ = Spawn(60, "cmd.exe", 50, 200).Path = @"C:\Windows\System32\cmd.exe";
        _ = Spawn(61, "tool.exe", 50, 200);
    }

    [Theory]
    [InlineData("svchost.exe", 0u)]
    [InlineData("cod.exe", 1u)]
    public void ChildrenOfAProcessThatReusedTheEndedParentsPidAreNotTakenAsInheritedByRecover(string exe, uint session)
    {
        ReusedParentPid(exe, session);

        Make().Recover();

        Assert.Equal([1, 1, 1, 1], new[] { 60, 61 }.SelectMany(pid => new[] { _w.Procs[pid].Priority, _w.Procs[pid].Io }));
        Assert.DoesNotContain(_w.Sets.Concat(_w.IoSets), s => s.Pid is 60 or 61);
    }

    [Fact]
    public void RecoverAfterARebootDoesNotUseTheFilesPidsAsParents()
    {
        RunningYield();
        _ = Spawn(60, "kid.exe", 50, 200);
        _w.Boot = _w.Start + TimeSpan.FromDays(1); // 파일은 재부팅 앞에 적힘

        Make().Recover();

        Assert.Equal([1, 1], new[] { _w.Procs[60].Priority, _w.Procs[60].Io });
        Assert.Equal(5, _w.Procs[50].Priority); // 같은 프로세스 (만든 시각 같음) 면 그 항목 자체는 되돌림
    }

    [Fact]
    public void ARestartedServiceRestoresTheIoPriorityOfTheLoweredAndInheritedProcessesFromTheStateFile()
    {
        RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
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
    public void ARestartedServiceRestoresTheCpuClassOfTheLoweredAndInheritedProcessesFromTheStateFile()
    {
        RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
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
    public void ARestartedServiceRestoresTheInheritedEntriesFromTheStateFileToo()
    {
        RunningYield();
        _ = Spawn(60, "kid.exe", 50, 20);
        Assert.Equal(1, _w.Procs[60].Priority);

        Make().Recover(); // 서비스가 비정상 종료한 뒤의 새 인스턴스

        Assert.Equal([5, 5], new[] { 50, 60 }.Select(pid => _w.Procs[pid].Priority));
        Assert.Null(_w.State);
        Assert.True(Logged("restored memory priority for 2 processes left by the previous run"));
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
        File.WriteAllText(editor.ConfigPath, text.Insert(text.IndexOf('{') + 1, "\"memory\":{\"standby_ladder\":false},"));

        editor.SetAuto(AutoSettings.Default);
        editor.UpdateAuto(a => a with { Relocate = false });
        editor.SetUpdateMode(UpdateMode.Notify);

        Assert.False(editor.Load()!.Memory.StandbyLadder);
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
