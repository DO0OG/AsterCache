using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AsterCache.Core.Logging;
using AsterCache.Core.Trace;
using AsterCache.Windows;
using Microsoft.Win32;

namespace AsterCache.Service;

/// 플레이의 초 단위 기록이 한 번 읽는 원시 값: 누계는 그대로 담고 (차이는 PlaySeriesBuilder 가 구함) 못 읽은 값은 null.
/// 모두 프로세스를 열지 않는 조회입니다: GetSystemTimes, NtQuerySystemInformation (SystemProcessInformation 과 메모리 목록, 시스템 성능 정보), GlobalMemoryStatusEx, 성능 카운터 (그래픽 메모리).
/// YieldApplied 는 배경 프로그램 우선순위 낮추기가 지금까지 새로 우선순위를 적용한 프로세스 수의 누계 (메모리 안의 값을 읽을 뿐 프로세스를 열지 않음).
/// Processes 는 읽는 쪽이 다음 조회 때 다시 쓰는 목록이라 받은 쪽이 바로 처리해야 합니다. GpuMib (모든 어댑터의 전용 사용량) 는 표본 루프가 이미 읽는 값 (PlaySystemSample) 을 쓰므로 실제 조회는 비워 둡니다 (같은 성능 카운터를 초마다 두 번 읽지 않게).
/// SystemWide 는 끊김의 원인을 가르는 시스템 전체 값 (아래 PlaySeriesSystemRaw), 못 읽은 쪽은 null.
internal sealed record PlaySeriesRaw(long? CpuIdleTicks, long? CpuTotalTicks, IReadOnlyList<ProcessUsage> Processes, int ServicePid, long? AvailableMib, long? RepurposedBytes,
    uint? PageReads, int? GpuMib, int? GpuGameMib, string Ops, long? YieldApplied = null, ServiceReadSecond? ServiceReads = null, PlaySeriesSystemRaw? SystemWide = null);

/// 끊김의 원인 (메모리·CPU·그래픽·시스템 드라이브) 을 가르는 시스템 전체 원시 값. 누계는 그대로 담고 (차이는 PlaySeriesBuilder 가 구함) 못 읽은 값은 null.
/// PagefileWrites 는 페이지 파일에 쓴 쪽 수의 누계, ModifiedMib 는 수정된 페이지 목록 크기, Cores 는 논리 프로세서별 시간 누계, GpuSharedMib 는 모든 어댑터의 공유 그래픽 메모리, Gpu3dPct 는 가장 바쁜 3D 엔진의 사용률,
/// SystemDisk 는 페이지 파일이 있는 드라이브의 디스크 누계 (게임 디스크와 같은 디스크일 수 있음). 모두 프로세스를 열지 않는 조회입니다.
/// CpuPerformancePct 는 CPU 성능 비율 (`% Processor Performance`, 100 이 기본 클록 기준), GpuProcesses 는 프로세스별 그래픽 값으로 2 초마다 한 번만 읽어 그 밖의 초는 null 입니다.
internal sealed record PlaySeriesSystemRaw(uint? PagefileWrites, long? ModifiedMib, ProcessorTime[]? Cores, int? GpuSharedMib, double? Gpu3dPct, IReadOnlyList<PlayDiskCounters>? SystemDisk,
    double? CpuPerformancePct = null, PlayGpuProcesses? GpuProcesses = null);

/// 프로세스별 그래픽 값: 게임 프로세스들의 3D 엔진 사용률 합 (%), 게임이 아닌 프로세스 가운데 3D 엔진 사용률과 전용 그래픽 메모리 (MiB) 가 큰 쪽의 이름 (같은 이름은 합침) 과 값.
internal sealed record PlayGpuProcesses(double? GamePct, IReadOnlyList<(string Name, double Value)> TopPct, IReadOnlyList<(string Name, double Value)> TopMib);

/// SystemWide 의 한 초 값: 쓴 쪽 수와 프로세서 사용률은 앞뒤 차이, 나머지는 지금 값. 첫 초처럼 앞의 값이 없으면 차이 값은 null.
internal sealed record PlaySeriesSystemPoint(long? PagefileWritePages, long? ModifiedMib, double? BusiestCorePct, double? DpcPct, double? InterruptPct, int? GpuSharedMib, double? Gpu3dPct, PlaySeriesDisk? SystemDisk,
    double? CpuPerformancePct = null, PlayGpuProcesses? GpuProcesses = null);

internal interface IPlaySeriesProbe : IDisposable
{
    /// gamePids: 서비스가 이미 아는 게임 프로세스 번호 (그 프로세스의 그래픽 메모리 점유량을 고르는 데만 씀).
    PlaySeriesRaw Read(IReadOnlyCollection<int> gamePids);

    /// 우선순위별 대기 목록 (30 초마다 부름). 읽지 못하면 null.
    MemoryPriorityLists? ReadLists();

    /// 시스템 전체 값 (PlaySeriesSystemRaw): 성능 카운터·디스크 조회처럼 오래 걸릴 수 있어 Read 와 따로, 그 초의 표본을 다 처리한 뒤에 부릅니다. 조회마다 실패는 그 값만 null.
    PlaySeriesSystemRaw? ReadWide() => null;

    /// 그래픽 성능 카운터를 닫고 더는 읽지 않습니다 (플레이 도중 프레임이 안티치트 게이트에 막혔을 때). 그 값들은 이후 비게 됩니다.
    void StopGraphics()
    {
    }
}

/// 게임이 설치된 디스크의 한 초 동안의 읽기·쓰기 (디스크가 여럿이면 합).
internal readonly record struct PlaySeriesDisk(ulong ReadCount, long ReadBytes, double ReadMeanMs, ulong WriteCount, long WriteBytes, double WriteMeanMs, uint Queue);

/// 한 초의 시스템 값 (원시 값의 앞뒤 차이로 구함). 첫 초처럼 앞의 값이 없으면 차이 값은 null.
/// CPU 비율은 모두 전체 CPU (모든 논리 프로세서) 에서 차지한 비율이라 게임·서비스·다른 프로세스를 더하면 시스템 전체와 맞습니다.
internal sealed record PlaySeriesPoint(double? CpuSystemPct, double? CpuGamePct, double? CpuServicePct, (string Name, double Pct)? Other1, (string Name, double Pct)? Other2,
    long? AvailableMib, double? ReusedMib, long? PageReads, int? GpuMib, int? GpuGameMib, PlaySeriesDisk? Disk, string? WriteName, long WriteBytes, string Ops,
    long? GameReadBytes = null, long? GameWorkingSetMib = null, LoadState Load = LoadState.Unknown,
    long? OtherWorkingSetMib = null, string? WsGrowName = null, long WsGrowBytes = 0, long? YieldApplied = null, ServiceReadSecond? ServiceReads = null, PlaySeriesSystemPoint? Wide = null, PlaySeriesWriters? Writers = null,
    IReadOnlyList<(string Name, double Pct)>? OtherTop = null, double? ResidentPct = null);

/// 그 초의 프로세스별 쓰기 전송 바이트 (프로세스 전체의 쓰기이며 드라이브별이 아님): Game 은 서비스가 아는 게임 프로세스의 합, Service 는 서비스 자신, System 은 `System` 프로세스 (번호 4, 캐시 지연 쓰기가 잡히는 곳),
/// OtherTotal 은 위 셋을 뺀 프로세스의 합, OtherTop 은 그 가운데 가장 많이 쓴 프로세스 하나 (쓴 프로세스가 없으면 이름이 null). 서비스·System 항목을 못 찾으면 그 값만 null.
internal readonly record struct PlaySeriesWriters(long Game, long? Service, long? System, long OtherTotal, string? OtherTopName, long OtherTopBytes);

/// 원시 값 두 개의 차이로 초 단위 값을 만듭니다 (표본 루프 스레드 하나에서만 부름).
/// 게임 프로세스의 읽기 전송 바이트 증가분과 작업 집합은 같은 프로세스 목록에서 구합니다 (앞의 값이 없던 프로세스는 증가분을 셈하지 않음).
/// 프로세스는 이름으로 묶어 셉니다 (같은 이름의 프로세스가 여럿이어도 합쳐서 가장 많이 쓴 것을 가림). 번호가 다시 쓰여 CPU 시간이 줄어든 항목은 0 으로 둡니다 (shortcut: 번호가 다시 쓰이고 앞의 값보다 크면 그 한 초가 틀림).
/// 프로세스별 쓰기 (PlaySeriesWriters) 는 번호와 생성 시각이 모두 앞 표본과 같은 프로세스만 셉니다: 이 초에 시작된 프로세스와 번호가 다시 쓰인 프로세스는 증가분을 알 수 없어 셈하지 않고, 누계가 줄었으면 0 입니다. 게임 프로세스 번호는 처음 보인 생성 시각과 같을 때만 게임으로 세고 (다른 프로그램이 그 번호를 다시 쓰면 그 밖의 프로세스로 셈), 표본 간격이 MaxWriteIntervalSeconds 를 넘은 초는 쓰기 열 전체를 비웁니다.
/// shortcut: 게임 프로세스가 죽고 같은 번호로 다시 시작된 게임 프로세스도 그 밖으로 셈 (드묾), 생성 시각을 모르는 채 이미 죽은 번호가 목록에 있던 첫 표본은 가르지 못함.
internal sealed class PlaySeriesBuilder
{
    private PlaySeriesRaw? _previous;
    private readonly Dictionary<int, ProcessUsage> _before = [];
    private readonly Dictionary<string, long> _cpuByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _playCpuByName = new(StringComparer.OrdinalIgnoreCase); // 플레이 전체에서 게임·서비스를 뺀 이름별 CPU 시간 (100 ns): 초마다 이미 구한 _cpuByName 에 더하기만 함
    private readonly Dictionary<string, long> _writeByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _growByName = new(StringComparer.OrdinalIgnoreCase);
    private const string ResidentName = "AsterCache.Resident.exe";
    private const int SystemProcessId = 4; // Windows 의 `System` 프로세스 번호

    /// 프로세스별 쓰기 열을 적는 표본 간격의 상한 (초). 표본이 이보다 늦으면 그 사이 쓰기 전량이 한 `t_s` 에 실려 그 초의 프레임 끊김과 잘못 이어지므로 6칸을 비웁니다.
    /// 1.5 초는 1 초 주기에 타이머 오차와 조회 시간을 더한 값을 넉넉히 덮고, 한 초를 건너뛴 표본은 걸러내려고 고른 값이며 실측 근거는 없습니다.
    public const double MaxWriteIntervalSeconds = 1.5;

    /// 게임 밖 CPU 상위 프로세스를 적는 수 (cpu_other_top8 열). 이미 읽은 프로세스 표본에서 고르기만 합니다.
    public const int OtherTopCount = 8;

    private readonly Func<long> _timestamp;
    private readonly Dictionary<int, long> _gameCreated = []; // 게임 프로세스 번호가 처음 보였을 때의 생성 시각: 종료된 게임 프로세스의 번호를 다른 프로그램이 다시 쓰면 게임 쓰기로 세지 않으려는 것 (Reset 과 무관하게 유지)
    private long _previousTimestamp;

    /// 이름별 합산에 담을 이름 수의 상한: 넘는 새 이름의 CPU 시간은 이름 없이 PlayCpuOverflow 에만 더합니다 (이미 담긴 이름은 계속 더함). 종료 때의 정렬이 이 수 안에 있게 하려는 값이며 실측 근거는 없습니다.
    public const int PlayCpuNameLimit = 256;

    /// 플레이가 지금까지 쌓은, 게임·서비스를 뺀 이름별 CPU 시간 (100 ns).
    public IReadOnlyDictionary<string, long> PlayCpuByName => _playCpuByName;

    /// 이름 수 상한을 넘어 이름 없이 더한 CPU 시간 (100 ns).
    public long PlayCpuOverflow { get; private set; }

    public PlaySeriesBuilder(Func<long>? timestamp = null) => _timestamp = timestamp ?? Stopwatch.GetTimestamp;

    /// 앞 값을 버립니다: 값을 읽지 못한 초 (프레임 세션이 닫혔거나 조회 실패) 뒤의 첫 초가 여러 초의 누계 차이를 한 초 값으로 적지 않게 (그 초는 차이 칸이 비고 기준값만 새로 잡힘).
    public void Reset()
    {
        _previous = null;
        _before.Clear();
    }

    public PlaySeriesPoint Next(PlaySeriesRaw raw, IReadOnlyCollection<int> gamePids, IReadOnlyList<PlayDiskCounters> previousDisk, IReadOnlyList<PlayDiskCounters> currentDisk, LoadState load = LoadState.Unknown)
    {
        PlaySeriesRaw? before = _previous;
        _previous = raw;
        long timestamp = _timestamp();
        bool timely = Stopwatch.GetElapsedTime(_previousTimestamp, timestamp).TotalSeconds <= MaxWriteIntervalSeconds;
        _previousTimestamp = timestamp;
        long totalDelta = before is { CpuTotalTicks: { } t0 } && raw.CpuTotalTicks is { } t1 ? t1 - t0 : 0;
        double? system = totalDelta > 0 && before!.CpuIdleTicks is { } i0 && raw.CpuIdleTicks is { } i1 ? Math.Clamp(100.0 * (1.0 - ((double)(i1 - i0) / totalDelta)), 0, 100) : null;
        bool hasProcesses = before is not null && _before.Count > 0 && raw.Processes.Count > 0;
        long gameTicks = 0;
        long serviceTicks = 0;
        long residentTicks = 0;
        long gameRead = 0;
        long gameWorkingSet = 0;
        long otherWorkingSet = 0;
        long writeGame = 0;
        long? writeService = null;
        long? writeSystem = null;
        long writeOthers = 0;
        string? writeTopName = null;
        long writeTopBytes = 0;
        _cpuByName.Clear();
        _writeByName.Clear();
        _growByName.Clear();
        if (hasProcesses)
        {
            foreach (ProcessUsage p in raw.Processes)
            {
                bool known = _before.TryGetValue(p.Pid, out ProcessUsage old);
                long cpu = Math.Max(0, p.CpuTicks - old.CpuTicks);
                long write = Math.Max(0, p.WriteBytes - old.WriteBytes);
                if (p.Pid == 0)
                {
                    continue; // 시스템 유휴 프로세스: CPU 시간이 유휴 시간
                }

                if (p.Name.Equals(ResidentName, StringComparison.OrdinalIgnoreCase))
                {
                    residentTicks += cpu; // 상주 프로세스: 아래 이름별 합산에도 그대로 들어감
                }

                if (gamePids.Contains(p.Pid))
                {
                    gameTicks += cpu;
                    gameWorkingSet += p.WorkingSetBytes;
                    gameRead += known ? Math.Max(0, p.ReadBytes - old.ReadBytes) : 0;
                }
                else if (p.Pid == raw.ServicePid)
                {
                    serviceTicks += cpu;
                }
                else if (cpu > 0)
                {
                    _cpuByName[p.Name] = _cpuByName.GetValueOrDefault(p.Name) + cpu;
                }

                if (write > 0)
                {
                    _writeByName[p.Name] = _writeByName.GetValueOrDefault(p.Name) + write;
                }

                if (known && old.CreateTime == p.CreateTime)
                {
                    if (gamePids.Contains(p.Pid) && (!_gameCreated.TryGetValue(p.Pid, out long created) || created == p.CreateTime))
                    {
                        writeGame += write;
                    }
                    else if (p.Pid == raw.ServicePid)
                    {
                        writeService = write;
                    }
                    else if (p.Pid == SystemProcessId)
                    {
                        writeSystem = write;
                    }
                    else
                    {
                        writeOthers += write;
                        if (write > writeTopBytes)
                        {
                            (writeTopName, writeTopBytes) = (p.Name, write);
                        }
                    }
                }

                if (!gamePids.Contains(p.Pid) && p.Pid != raw.ServicePid)
                {
                    otherWorkingSet += p.WorkingSetBytes; // 게임·서비스 밖 프로세스의 작업 집합 (앞의 값이 없던 새 프로세스는 그 값 전체가 늘어난 양)
                    long grow = p.WorkingSetBytes - (known ? old.WorkingSetBytes : 0);
                    if (grow > 0)
                    {
                        _growByName[p.Name] = _growByName.GetValueOrDefault(p.Name) + grow;
                    }
                }
            }
        }

        _before.Clear();
        foreach (ProcessUsage p in raw.Processes)
        {
            _before[p.Pid] = p;
            if (gamePids.Contains(p.Pid))
            {
                _gameCreated.TryAdd(p.Pid, p.CreateTime);
            }
        }

        foreach ((string name, long ticks) in _cpuByName)
        {
            if (_playCpuByName.Count < PlayCpuNameLimit || _playCpuByName.ContainsKey(name))
            {
                _playCpuByName[name] = _playCpuByName.GetValueOrDefault(name) + ticks;
            }
            else
            {
                PlayCpuOverflow += ticks;
            }
        }

        bool cpuKnown = hasProcesses && totalDelta > 0;
        (string Name, long Value)? write1 = null;
        foreach ((string name, long value) in _writeByName)
        {
            if (write1 is not { } best || value > best.Value)
            {
                write1 = (name, value);
            }
        }

        (string Name, long Value)? grow1 = null;
        foreach ((string name, long value) in _growByName)
        {
            if (grow1 is not { } top || value > top.Value)
            {
                grow1 = (name, value);
            }
        }

        (string, double)? Pct((string Name, long Ticks)? other) => other is { } o && cpuKnown ? (o.Name, 100.0 * o.Ticks / totalDelta) : null;
        List<(string Name, long Ticks)> others = [.. _cpuByName.OrderByDescending(c => c.Value).Take(OtherTopCount).Select(c => (c.Key, c.Value))];
        return new PlaySeriesPoint(system, cpuKnown ? 100.0 * gameTicks / totalDelta : null, cpuKnown ? 100.0 * serviceTicks / totalDelta : null,
            Pct(others.Count > 0 ? others[0] : null), Pct(others.Count > 1 ? others[1] : null),
            raw.AvailableMib, before is { RepurposedBytes: { } r0 } && raw.RepurposedBytes is { } r1 && r1 >= r0 ? (r1 - r0) / 1_048_576d : null,
            before?.PageReads is { } p0 && raw.PageReads is { } p1 ? unchecked((uint)(p1 - p0)) : null,
            raw.GpuMib, raw.GpuGameMib, Disk(previousDisk, currentDisk), hasProcesses ? write1?.Name : null, hasProcesses ? write1?.Value ?? 0 : 0, raw.Ops,
            hasProcesses ? gameRead : null, hasProcesses ? gameWorkingSet >> 20 : null, load,
            hasProcesses ? otherWorkingSet >> 20 : null, hasProcesses ? grow1?.Name : null, hasProcesses ? grow1?.Value ?? 0 : 0,
            before?.YieldApplied is { } a0 && raw.YieldApplied is { } a1 && a1 >= a0 ? a1 - a0 : null, raw.ServiceReads, Wide(before?.SystemWide, raw.SystemWide),
            hasProcesses && timely ? new PlaySeriesWriters(writeGame, writeService, writeSystem, writeOthers, writeTopName, writeTopBytes) : null,
            cpuKnown ? [.. others.Select(o => (o.Name, 100.0 * o.Ticks / totalDelta))] : null, cpuKnown ? 100.0 * residentTicks / totalDelta : null);
    }

    /// 시스템 전체 값의 한 초: 앞 값이 없거나 줄어든 누계는 차이 칸만 비움.
    private static PlaySeriesSystemPoint? Wide(PlaySeriesSystemRaw? before, PlaySeriesSystemRaw? now)
    {
        if (now is null)
        {
            return null;
        }

        ProcessorUsage? cpu = before?.Cores is { } c0 && now.Cores is { } c1 ? ProcessorTimes.Usage(c0, c1) : null;
        return new PlaySeriesSystemPoint(before?.PagefileWrites is { } w0 && now.PagefileWrites is { } w1 ? CounterDelta(w0, w1) : null, now.ModifiedMib,
            cpu?.BusiestPct, cpu?.DpcPct, cpu?.InterruptPct, now.GpuSharedMib, now.Gpu3dPct, before?.SystemDisk is { } d0 && now.SystemDisk is { } d1 ? Disk(d0, d1) : null,
            now.CpuPerformancePct, now.GpuProcesses);
    }

    /// 32비트 누계의 앞뒤 차이: 줄었으면 앞 값이 범위 끝 (3/4 위) 에서 지금 값이 범위 처음 (1/4 아래) 으로 넘어간 순환일 때만 차이로 보고, 그 밖의 감소 (초기화) 는 null.
    internal static long? CounterDelta(uint before, uint now)
    {
        if (now >= before)
        {
            return now - before;
        }

        return before > 0xC000_0000u && now < 0x4000_0000u ? unchecked((uint)(now - before)) : null;
    }

    /// 디스크별 앞뒤 차이의 합 (디스크 번호로 맞추고, 짝이 없거나 누계가 줄어든 디스크는 뺌). 읽기 횟수는 32비트 순환을 고려합니다. 평균 시간은 시간 합 / 횟수 (ms), 대기열은 지금 값의 합.
    public static PlaySeriesDisk? Disk(IReadOnlyList<PlayDiskCounters> previous, IReadOnlyList<PlayDiskCounters> current)
    {
        ulong reads = 0;
        ulong writes = 0;
        long readBytes = 0;
        long writeBytes = 0;
        long readTime = 0;
        long writeTime = 0;
        uint queue = 0;
        bool any = false;
        foreach (PlayDiskCounters now in current)
        {
            int index = -1;
            for (int i = 0; i < previous.Count && index < 0; i++)
            {
                index = previous[i].DiskNumber == now.DiskNumber ? i : -1;
            }

            if (index < 0)
            {
                continue;
            }

            PlayDiskCounters b = previous[index];
            if (now.ReadBytes < b.ReadBytes || now.WriteBytes < b.WriteBytes || now.ReadTime100ns < b.ReadTime100ns || now.WriteTime100ns < b.WriteTime100ns)
            {
                continue;
            }

            any = true;
            reads += unchecked((uint)(now.ReadCount - b.ReadCount));
            writes += unchecked((uint)(now.WriteCount - b.WriteCount));
            readBytes += now.ReadBytes - b.ReadBytes;
            writeBytes += now.WriteBytes - b.WriteBytes;
            readTime += now.ReadTime100ns - b.ReadTime100ns;
            writeTime += now.WriteTime100ns - b.WriteTime100ns;
            queue += now.QueueDepth;
        }

        return any ? new PlaySeriesDisk(reads, readBytes, reads == 0 ? 0 : readTime / 10_000d / reads, writes, writeBytes, writes == 0 ? 0 : writeTime / 10_000d / writes, queue) : null;
    }
}

/// 초 단위 기록 (CSV) 의 열과 줄 만들기. 값을 못 읽은 칸은 비웁니다. 숫자는 문화권과 무관하게 점을 씁니다.
internal static class PlaySeriesFormat
{
    /// 헤더. cpu_* 는 전체 CPU 에서 차지한 비율 (%), cpu_other* 는 게임·서비스가 아닌 프로세스 가운데 그 초에 가장 많이 쓴 이름 (같은 이름은 합침).
    /// standby57_reused_mib 는 대기 목록 우선순위 5~7 에서 그 초에 재사용된 양, page_reads_n 은 시스템 전체가 디스크에서 페이지를 읽어 온 횟수의 증가분, gpu_game_mib 는 게임 프로세스들의 그래픽 전용 메모리 점유량입니다.
    /// disk_* 는 게임이 설치된 물리 디스크의 그 초 값 (읽기·쓰기 횟수, 바이트, 평균 시간 ms, 대기열), write_anyvol_top_* 는 그 초에 쓰기 전송량이 가장 큰 프로세스 이름과 바이트로, 디스크·볼륨을 가리지 않는 값입니다 (네트워크·파이프 쓰기 포함).
    /// game_read_bytes 는 게임 프로세스들의 읽기 전송 바이트 증가분 (캐시 적중 포함, 디스크·볼륨을 가리지 않음), game_ws_mib 는 게임 프로세스들의 작업 집합 (MiB), load_phase 는 그 초의 로딩 판정 (loading, not_loading, 판정이 없으면 빈 칸) 입니다.
    /// other_ws_mib 는 게임·서비스 밖 프로세스의 작업 집합 합 (MiB), ws_grow_top_name·ws_grow_top_mib 는 그 초에 작업 집합이 가장 많이 늘어난 프로세스 이름 (같은 이름은 합침) 과 증가량 (MiB, 늘어난 프로세스가 없으면 빈 칸),
    /// yield_applied_n 은 배경 프로그램 우선순위 낮추기가 그 초에 새로 우선순위를 적용한 프로세스 수입니다. 모두 프로세스를 열지 않는 조회와 메모리 안의 값으로 구합니다.
    /// service_read_bytes 는 그 초에 서비스가 게임 드라이브에서 읽은 것으로 센 바이트 (유지·매핑 유지·캐시 점검·게임 시작 시 접근·스파스 유지), service_stream_requested_bytes·service_stream_accepted_bytes 는 시작·단계 스트림이 그 초에 낸 묶음의 요청 바이트와 받아들여진 바이트입니다.
    /// 세 열은 서비스가 읽을 때 더한 계상값이며 물리 디스크 읽기의 실측이 아닙니다 (받아들여졌다고 메모리에 상주한다는 뜻도 아님). 이 열을 모르던 예전 파일은 이 칸이 없습니다.
    /// 끝의 10개 열은 끊김의 원인을 가르는 시스템 전체 값입니다. pagefile_write_pages_n 은 그 초에 시스템이 수정된 페이지를 페이지 파일에 쓴 쪽 수, modified_mib 는 수정된 페이지 목록 크기, cpu_core_max_pct 는 가장 바쁜 논리 프로세서의 사용률,
    /// cpu_dpc_pct·cpu_interrupt_pct 는 모든 프로세서의 시간 대비 DPC·인터럽트 처리 시간 (%), gpu_shared_mib 는 모든 어댑터의 공유 그래픽 메모리, gpu_3d_pct 는 가장 바쁜 3D 엔진의 사용률,
    /// sysdisk_* 는 페이지 파일이 있는 드라이브의 디스크 대기열과 평균 읽기·쓰기 시간 (ms) 입니다 (게임 디스크와 같은 디스크면 disk_* 와 같은 값).
    /// 맨 끝의 6개 열 (proc_write_*) 은 그 초의 프로세스별 쓰기 전송 바이트입니다: 게임 프로세스의 합, 서비스, `System` 프로세스, 그 밖의 프로세스 중 가장 많이 쓴 이름과 바이트, 그 밖의 프로세스 전체의 합.
    /// write_anyvol_top_* 처럼 프로세스 전체의 쓰기이며 (디스크·볼륨·네트워크·파이프를 가리지 않음) 드라이브별이 아닙니다. 이 초에 시작된 프로세스는 셈하지 않고, 이미지 이름의 쉼표·따옴표는 CSV 규칙대로 따옴표로 감쌉니다.
    /// 그 뒤 끝의 6개 열은 네트워크와 이벤트 유실입니다. net_recv_bytes·net_send_bytes·net_recv_packets_n·net_send_packets_n 은 그 초에 게임 프로세스들이 TCP·UDP (IPv4·IPv6) 로 받고 보낸 바이트와 이벤트 수
    /// (`Microsoft-Windows-Kernel-Network` 이벤트의 크기 합, 이벤트 하나가 패킷 하나라고는 보장하지 않음) 이고, 네트워크 세션을 열지 못한 플레이는 빈 칸입니다.
    /// frame_events_lost_n·net_events_lost_n 은 프레임 세션과 네트워크 세션이 그 초에 새로 잃은 이벤트 수 (0.5 초 주기 표본이라 실제 유실이 한 초 어긋날 수 있음), 세션을 열지 못한 플레이는 빈 칸입니다.
    public const string Header = "t_s,frames,max_frame_ms,over50_n,over100_n,pauses_n,pause_max_ms,cpu_sys_pct,cpu_game_pct,cpu_service_pct,cpu_other1_name,cpu_other1_pct,cpu_other2_name,cpu_other2_pct,"
        + "avail_mib,standby57_reused_mib,page_reads_n,gpu_mib,gpu_game_mib,disk_read_n,disk_read_bytes,disk_read_mean_ms,disk_write_n,disk_write_bytes,disk_write_mean_ms,disk_queue,"
        + "write_anyvol_top_name,write_anyvol_top_bytes,service_ops,game_read_bytes,game_ws_mib,load_phase,other_ws_mib,ws_grow_top_name,ws_grow_top_mib,yield_applied_n,service_read_bytes,service_stream_requested_bytes,service_stream_accepted_bytes,"
        + "pagefile_write_pages_n,modified_mib,cpu_core_max_pct,cpu_dpc_pct,cpu_interrupt_pct,gpu_shared_mib,gpu_3d_pct,sysdisk_queue,sysdisk_read_mean_ms,sysdisk_write_mean_ms,"
        + "proc_write_game_bytes,proc_write_service_bytes,proc_write_system_bytes,proc_write_other_top_name,proc_write_other_top_bytes,proc_write_other_bytes,"
        + "net_recv_bytes,net_send_bytes,net_recv_packets_n,net_send_packets_n,frame_events_lost_n,net_events_lost_n,"
        + "cpu_other_top8,cpu_perf_pct,cpu_resident_pct,gpu_game_3d_pct,gpu_other_top_3d,gpu_other_top_mib";

    /// 우선순위별 대기 목록 파일의 헤더: 여유 + 0 으로 채운 목록 MiB, 우선순위 0~7 별 대기 MiB, 우선순위 0~7 별 재사용 누계 MiB.
    public const string ListsHeader = "t_s,free_zero_mib,standby_mib_p0,standby_mib_p1,standby_mib_p2,standby_mib_p3,standby_mib_p4,standby_mib_p5,standby_mib_p6,standby_mib_p7,"
        + "reused_mib_p0,reused_mib_p1,reused_mib_p2,reused_mib_p3,reused_mib_p4,reused_mib_p5,reused_mib_p6,reused_mib_p7";

    /// withFrames 가 거짓이면 (프레임 기록이 안티치트 게이트에 막힌 플레이) 프레임 여섯 칸을 비웁니다: 0 프레임과 구분됩니다.
    public static string Line(long second, FrameSecond frame, PlaySeriesPoint? p, bool withFrames = true, PlaySeriesExtras? extras = null)
    {
        var sb = new StringBuilder(256);
        sb.Append(second.ToString(CultureInfo.InvariantCulture));
        if (withFrames)
        {
            sb.Append(',').Append(frame.Frames.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Num(frame.MaxMs, "F1"))
                .Append(',').Append(frame.Over50Ms.ToString(CultureInfo.InvariantCulture)).Append(',').Append(frame.Over100Ms.ToString(CultureInfo.InvariantCulture))
                .Append(',').Append(frame.Pauses.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Num(frame.PauseMaxMs, "F1"));
        }
        else
        {
            sb.Append(",,,,,,");
        }

        if (p is null)
        {
            sb.Append(new string(',', Header.Count(c => c == ',') - 6)); // 시스템 값이 없는 초: 나머지 칸을 모두 비움
            return sb.ToString();
        }

        sb.Append(',').Append(Num(p.CpuSystemPct, "F1")).Append(',').Append(Num(p.CpuGamePct, "F1")).Append(',').Append(Num(p.CpuServicePct, "F1"))
            .Append(',').Append(Name(p.Other1?.Name)).Append(',').Append(Num(p.Other1?.Pct, "F1")).Append(',').Append(Name(p.Other2?.Name)).Append(',').Append(Num(p.Other2?.Pct, "F1"))
            .Append(',').Append(Num(p.AvailableMib, "F0")).Append(',').Append(Num(p.ReusedMib, "F1")).Append(',').Append(Num(p.PageReads, "F0"))
            .Append(',').Append(Num(p.GpuMib, "F0")).Append(',').Append(Num(p.GpuGameMib, "F0"));
        if (p.Disk is { } d)
        {
            sb.Append(',').Append(d.ReadCount.ToString(CultureInfo.InvariantCulture)).Append(',').Append(d.ReadBytes.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Num(d.ReadMeanMs, "F2"))
                .Append(',').Append(d.WriteCount.ToString(CultureInfo.InvariantCulture)).Append(',').Append(d.WriteBytes.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Num(d.WriteMeanMs, "F2"))
                .Append(',').Append(d.Queue.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            sb.Append(",,,,,,,");
        }

        sb.Append(',').Append(Name(p.WriteName)).Append(',').Append(p.WriteName is null ? string.Empty : p.WriteBytes.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Name(p.Ops))
            .Append(',').Append(Num(p.GameReadBytes, "F0")).Append(',').Append(Num(p.GameWorkingSetMib, "F0"))
            .Append(',').Append(p.Load switch { LoadState.Loading => "loading", LoadState.NotLoading => "not_loading", _ => string.Empty })
            .Append(',').Append(Num(p.OtherWorkingSetMib, "F0")).Append(',').Append(Name(p.WsGrowName)).Append(',').Append(p.WsGrowName is null ? string.Empty : Num(p.WsGrowBytes / 1_048_576d, "F1"))
            .Append(',').Append(Num(p.YieldApplied, "F0"))
            .Append(',').Append(Num(p.ServiceReads?.ServiceBytes, "F0")).Append(',').Append(Num(p.ServiceReads?.StreamRequestedBytes, "F0")).Append(',').Append(Num(p.ServiceReads?.StreamAcceptedBytes, "F0"));
        PlaySeriesSystemPoint? w = p.Wide;
        sb.Append(',').Append(Num(w?.PagefileWritePages, "F0")).Append(',').Append(Num(w?.ModifiedMib, "F0")).Append(',').Append(Num(w?.BusiestCorePct, "F1"))
            .Append(',').Append(Num(w?.DpcPct, "F2")).Append(',').Append(Num(w?.InterruptPct, "F2")).Append(',').Append(Num(w?.GpuSharedMib, "F0")).Append(',').Append(Num(w?.Gpu3dPct, "F1"))
            .Append(',').Append(Num(w?.SystemDisk?.Queue, "F0")).Append(',').Append(Num(w?.SystemDisk?.ReadMeanMs, "F2")).Append(',').Append(Num(w?.SystemDisk?.WriteMeanMs, "F2"));
        PlaySeriesWriters? x = p.Writers;
        sb.Append(',').Append(Num(x?.Game, "F0")).Append(',').Append(Num(x?.Service, "F0")).Append(',').Append(Num(x?.System, "F0")).Append(',').Append(Csv(x?.OtherTopName))
            .Append(',').Append(x?.OtherTopName is null ? string.Empty : Num(x.Value.OtherTopBytes, "F0")).Append(',').Append(Num(x?.OtherTotal, "F0"));
        if (extras is { } e)
        {
            NetworkSecond? n = e.Net;
            bool measured = e.NetworkMeasured;
            sb.Append(',').Append(measured ? (n?.RecvBytes ?? 0).ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',').Append(measured ? (n?.SentBytes ?? 0).ToString(CultureInfo.InvariantCulture) : string.Empty)
                .Append(',').Append(measured ? (n?.RecvPackets ?? 0).ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',').Append(measured ? (n?.SentPackets ?? 0).ToString(CultureInfo.InvariantCulture) : string.Empty)
                .Append(',').Append(withFrames ? e.FrameEventsLost.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',').Append(measured ? e.NetworkEventsLost.ToString(CultureInfo.InvariantCulture) : string.Empty);
        }
        else
        {
            sb.Append(",,,,,,");
        }

        // 끝의 6열: 게임 밖 CPU 상위 8개 (이름=%, | 로 구분), CPU 성능 비율, 상주 프로세스 CPU, 게임의 3D 엔진 사용률, 게임 밖 3D 엔진 사용률 상위·전용 그래픽 메모리 (MiB) 상위 (2 초마다 읽어 그 밖의 초는 빈 칸)
        PlayGpuProcesses? g = w?.GpuProcesses;
        sb.Append(',').Append(Top(p.OtherTop, "F1")).Append(',').Append(Num(w?.CpuPerformancePct, "F0")).Append(',').Append(Num(p.ResidentPct, "F2"))
            .Append(',').Append(Num(g?.GamePct, "F1")).Append(',').Append(Top(g?.TopPct, "F1")).Append(',').Append(Top(g?.TopMib, "F0"));
        return sb.ToString();
    }

    private static string? Top(IReadOnlyList<(string Name, double Value)>? list, string format) =>
        list is null ? null : string.Join('|', list.Select(t => $"{Name(t.Name)}={t.Value.ToString(format, CultureInfo.InvariantCulture)}"));

    public static string ListsLine(long second, MemoryPriorityLists lists)
    {
        var sb = new StringBuilder(160);
        sb.Append(second.ToString(CultureInfo.InvariantCulture)).Append(',').Append((lists.FreeBytes >> 20).ToString(CultureInfo.InvariantCulture));
        foreach (long bytes in lists.StandbyBytes.Concat(lists.RepurposedBytes))
        {
            sb.Append(',').Append((bytes >> 20).ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// 플레이가 끝날 때 남길 한 줄: 게임·서비스를 뺀 프로세스 중 CPU 시간이 가장 큰 top 개의 이름과 코어-초 (100 ns 누계 / 10^7), 나머지의 합과 이름 수 (이름 수 상한을 넘어 이름 없이 더한 overflowTicks 가 있으면 합에 넣고 이름 수 뒤에 + 를 붙임). 쓴 것이 없으면 null.
    public static string? OtherCpuSummary(IReadOnlyDictionary<string, long> ticksByName, long overflowTicks = 0, int top = 8)
    {
        if (ticksByName.Count == 0)
        {
            return null;
        }

        List<KeyValuePair<string, long>> ranked = [.. ticksByName.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)];
        string head = string.Join(", ", ranked.Take(top).Select(c => $"{c.Key} {CoreSeconds(c.Value)}"));
        List<KeyValuePair<string, long>> rest = [.. ranked.Skip(top)];
        long restTicks = rest.Sum(c => c.Value) + overflowTicks;
        return $"CPU outside the game and the service over this play (core-seconds): {head}" + (restTicks > 0 || rest.Count > 0 ? $", {rest.Count}{(overflowTicks > 0 ? "+" : string.Empty)} other names {CoreSeconds(restTicks)}" : string.Empty);
    }

    private static string CoreSeconds(long ticks) => (ticks / 10_000_000d).ToString("F1", CultureInfo.InvariantCulture);

    private static string Num(double? value, string format) => value is { } v ? v.ToString(format, CultureInfo.InvariantCulture) : string.Empty;

    private static string Num(long? value, string format) => value is { } v ? v.ToString(format, CultureInfo.InvariantCulture) : string.Empty;

    // CSV 규칙대로 감쌈: 쉼표·따옴표·줄바꿈이 있으면 따옴표로 묶고 안의 따옴표는 두 번 (줄바꿈은 줄을 깨지 않게 밑줄로)
    private static string Csv(string? name)
    {
        if (name is null)
        {
            return string.Empty;
        }

        name = name.Replace('\r', '_').Replace('\n', '_');
        return name.AsSpan().IndexOfAny(',', '"') < 0 ? name : $"\"{name.Replace("\"", "\"\"")}\"";
    }

    // 이름 칸: 쉼표·따옴표·줄바꿈이 줄을 깨지 않게, `|`·`=` 가 상위 목록 칸의 구분을 깨지 않게 밑줄로 바꿈 (프로세스 이름은 파일 이름이라 드묾)
    private static string Name(string? name) => name is null ? string.Empty : string.Concat(name.Select(c => c is ',' or '"' or '\r' or '\n' or '|' or '=' ? '_' : c));
}

/// 플레이 하나의 초 단위 기록 파일 (`play_series` 폴더, CSV 헤더 포함) 과 우선순위별 대기 목록 파일 (`.lists.csv`).
/// 줄은 메모리에 모았다가 FlushEvery 마다 덧붙이고 (분당 한 번), 닫을 때 남은 줄을 씁니다. 파일은 첫 줄을 쓸 때 만들고 그때 게임별 최근 KeepPerGame 개만 남깁니다 (더 오래된 것은 목록 파일과 함께 지움).
/// 쓰지 못하면 한 번 알리고 그 플레이의 기록을 접습니다 (디스크 기록이 다른 일을 막지 않게). 줄을 더하는 쪽과 쓰는 쪽이 다른 스레드라 잠금이 있습니다.
internal sealed class PlaySeriesFile(string directory, string gameName, DateTimeOffset startedAt, ILog log, Func<DateTimeOffset> now, TimeSpan? flushEvery = null)
{
    public const int KeepPerGame = 8;

    /// 한 게임의 진단 파일 (읽기별 기록·파일 이벤트 기록 등) 이 쓰는 디스크 합계 상한 (넘으면 오래된 회부터 지움).
    public const long MaxDiagnosticBytes = 2L * 1024 * 1024 * 1024;
    public static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly StringBuilder _rows = new();
    private readonly StringBuilder _lists = new();
    private readonly string _key = Key(gameName);
    private DateTimeOffset _lastFlush = now();
    private DateTimeOffset _stampAt = startedAt;
    private bool _created;
    private bool _failed;
    private bool _closed;

    /// 초 단위 기록 파일 이름: `<게임 키>_<시작 시각>.csv` (시작 시각은 PC 시계, 목록 파일은 `.lists.csv`).
    public string FileName => $"{_key}_{Stamp(_stampAt)}.csv";

    public string FileStem
    {
        get
        {
            lock (_gate)
            {
                return $"{_key}_{Stamp(_stampAt)}";
            }
        }
    }

    public string ListsFileName => $"{_key}_{Stamp(_stampAt)}.lists.csv";

    public void AddRow(string line) => Add(_rows, line);

    public void AddListsRow(string line) => Add(_lists, line);

    /// 마지막 쓰기 뒤 FlushEvery 가 지났으면 쌓인 줄을 씁니다.
    public void FlushIfDue()
    {
        lock (_gate)
        {
            if (!_closed && now() - _lastFlush >= (flushEvery ?? FlushEvery))
            {
                WriteLocked();
            }
        }
    }

    /// 서비스 로그에 이 플레이의 한 줄을 남깁니다 (게임 이름이 앞에 붙음).
    public void Note(string text) => log.Info($"{gameName}: {text}");

    /// 남은 줄을 쓰고 닫습니다 (이후 더하는 줄은 버림).
    public void Close()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                WriteLocked();
                _closed = true;
            }
        }
    }

    /// 게임 이름에서 충돌 없이 파일 이름에 쓸 키 (규칙은 Core 의 PlaySeriesKeys).
    public static string Key(string name) => PlaySeriesKeys.Key(name);

    public static string Stamp(DateTimeOffset at) => at.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    public static string StemFor(string gameName, DateTimeOffset startedAt) => $"{Key(gameName)}_{Stamp(startedAt)}";

    /// 플레이 진단 세 파일을 같은 게임의 실제 플레이 키와 시각으로 묶어 최근 8회만 남깁니다.
    /// knownNames: 설정의 게임 이름 전체 (옛 키 파일이 다른 게임의 것인지 가리는 데 씀). 넘길 수 없으면 null 이고 새 키 파일만 정리합니다.
    internal static void PruneDiagnosticFiles(string directory, string gameName, IEnumerable<string>? knownNames = null)
    {
        List<string> keys = PlaySeriesKeys.KeysFor(gameName, knownNames);
        if (keys.Count == 0)
        {
            return;
        }

        string keyPattern = string.Join("|", keys.Select(Regex.Escape));
        var pattern = new Regex($@"^(?:{keyPattern})_(\d{{8}}-\d{{6}})\.(?:reads\.bin|diskio\.csv|longframes\.csv|fileio\.bin|frames\.bin)$", RegexOptions.CultureInvariant);
        var files = new List<(string Path, string Stamp)>();
        foreach (string key in keys)
        {
            foreach (string path in Directory.EnumerateFiles(directory, key + "_*"))
            {
                Match match = pattern.Match(Path.GetFileName(path));
                if (match.Success)
                {
                    files.Add((path, match.Groups[1].Value));
                }
            }
        }

        // 최근 KeepPerGame 회 가운데 파일 크기의 합이 MaxDiagnosticBytes 를 넘기 전까지만 남깁니다 (가장 최근 회는 크기와 무관하게 남김).
        HashSet<string> keep = [];
        long keptBytes = 0;
        foreach (string stamp in files.Select(file => file.Stamp).Distinct().OrderByDescending(stamp => stamp, StringComparer.Ordinal).Take(KeepPerGame))
        {
            keptBytes += files.Where(file => file.Stamp == stamp).Sum(file => File.Exists(file.Path) ? new FileInfo(file.Path).Length : 0);
            if (keep.Count == 0 || keptBytes <= MaxDiagnosticBytes)
            {
                _ = keep.Add(stamp);
            }
        }

        foreach ((string path, string stamp) in files.Where(file => !keep.Contains(file.Stamp)))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 다음 플레이의 보존 정리에서 다시 시도합니다.
            }
        }
    }

    private void Add(StringBuilder buffer, string line)
    {
        lock (_gate)
        {
            if (!_closed && !_failed)
            {
                _ = buffer.Append(line).Append('\n');
            }
        }
    }

    private void WriteLocked()
    {
        _lastFlush = now();
        if (_failed || (_rows.Length == 0 && _lists.Length == 0))
        {
            return;
        }

        try
        {
            _ = Directory.CreateDirectory(directory);
            if (!_created)
            {
                AvoidOtherHeader();
            }

            Append(FileName, PlaySeriesFormat.Header, _rows);
            Append(ListsFileName, PlaySeriesFormat.ListsHeader, _lists);
            if (!_created)
            {
                _created = true;
                log.Info($"{gameName}: play record series: {FileName}");
                Prune();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _failed = true;
            _ = _rows.Clear();
            _ = _lists.Clear();
            log.Warn("play series not written: " + e.GetType().Name);
        }
    }

    // 같은 이름의 기존 파일이 (같은 초에 다시 시작한 서비스, 열이 다른 예전 버전) 다른 헤더이면 이어 쓰지 않고 시작 시각을 1 초씩 늦춰 새 파일로 씁니다.
    private void AvoidOtherHeader()
    {
        for (int i = 0; i < 60 && File.Exists(Path.Combine(directory, FileName)) && !HasHeader(Path.Combine(directory, FileName)); i++)
        {
            _stampAt = _stampAt.AddSeconds(1);
        }
    }

    private static bool HasHeader(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        string? first = reader.ReadLine();
        return first is null || first == PlaySeriesFormat.Header; // 빈 파일은 헤더부터 쓰므로 이어 써도 됨
    }

    private void Append(string fileName, string header, StringBuilder buffer)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        using var stream = new FileStream(Path.Combine(directory, fileName), FileMode.Append, FileAccess.Write, FileShare.Read);
        string text = (stream.Length == 0 ? header + "\n" : string.Empty) + buffer;
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        stream.Write(bytes);
        _ = buffer.Clear();
    }

    // 같은 게임 키의 파일 가운데 시작 시각이 가장 늦은 KeepPerGame 개의 기록만 남깁니다 (초 단위 기록과 목록 파일을 같은 한 개로 셈). 지우지 못해도 다음 플레이에서 다시 시도합니다.
    private void Prune() => PruneSeriesFiles(directory, gameName, null); // 설정의 이름 목록을 받지 않는 경로: 새 키 파일만 정리

    /// 플레이 기록 csv 와 목록 csv 를 최근 KeepPerGame 회만 남깁니다.
    /// knownNames: 설정의 게임 이름 전체 (옛 키 파일이 다른 게임의 것인지 가리는 데 씀). null 이면 새 키 파일만 정리합니다.
    internal static void PruneSeriesFiles(string directory, string gameName, IEnumerable<string>? knownNames)
    {
        List<string> keys = PlaySeriesKeys.KeysFor(gameName, knownNames);
        if (keys.Count == 0)
        {
            return;
        }

        string keyPattern = string.Join("|", keys.Select(Regex.Escape));
        var pattern = new Regex($@"^(?:{keyPattern})_(\d{{8}}-\d{{6}})(\.lists)?\.csv$", RegexOptions.CultureInvariant);
        List<(string Path, string Stamp)> files = [];
        foreach (string key in keys)
        {
            foreach (string path in Directory.EnumerateFiles(directory, key + "_*.csv"))
            {
                Match m = pattern.Match(Path.GetFileName(path));
                if (m.Success)
                {
                    files.Add((path, m.Groups[1].Value));
                }
            }
        }

        HashSet<string> keep = [.. files.Select(f => f.Stamp).Distinct().OrderDescending().Take(KeepPerGame)];
        foreach ((string path, string stamp) in files.Where(f => !keep.Contains(f.Stamp)))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 지우지 못한 옛 파일은 다음 플레이에서 다시 지움
            }
        }
    }
}

/// 한 플레이의 초 단위 기록: 시스템 값을 읽고 (Read), 앞뒤 차이로 초 단위 값을 만들고 (Point), 프레임 값과 합쳐 줄을 파일에 더하고 (AddSecond), 30 초마다 우선순위별 대기 목록을 남깁니다 (SampleLists).
/// 서비스의 동작에는 쓰지 않고 파일에만 남깁니다.
internal sealed class PlaySeriesRecorder(IPlaySeriesProbe probe, PlaySeriesFile file) : IDisposable
{
    /// 우선순위별 대기 목록을 남기는 간격 (초).
    public const int ListsEverySeconds = 30;

    private readonly PlaySeriesBuilder _builder = new();
    private readonly object _probeGate = new(); // 조회 (그래픽 카운터를 포함) 와 그래픽 닫기를 직렬화함: 닫은 뒤에는 어느 조회도 그래픽을 읽지 않음
    private long _nextLists;

    public string FileStem => file.FileStem;

    private PlaySeriesSystemRaw? _wide;

    /// 지금 값에 가장 최근에 읽어 둔 시스템 전체 값 (RefreshWide) 을 붙임: 표본 처리 앞에서 느린 조회를 기다리지 않음 (그 값은 한 표본 주기 앞선 시점).
    public PlaySeriesRaw Read(IReadOnlyCollection<int> gamePids)
    {
        lock (_probeGate)
        {
            return probe.Read(gamePids) with { SystemWide = _wide };
        }
    }

    /// 시스템 전체 값을 새로 읽어 둡니다 (표본 루프가 그 초의 처리를 마친 뒤). 읽다가 실패하면 앞 값을 다시 쓰지 않고 비움.
    public void RefreshWide()
    {
        lock (_probeGate)
        {
            _wide = null;
            _wide = probe.ReadWide();
        }
    }

    public PlaySeriesPoint Point(PlaySeriesRaw raw, IReadOnlyCollection<int> gamePids, IReadOnlyList<PlayDiskCounters> previousDisk, IReadOnlyList<PlayDiskCounters> currentDisk, LoadState load = LoadState.Unknown) =>
        _builder.Next(raw, gamePids, previousDisk, currentDisk, load);

    public void Reset() => _builder.Reset();

    public void StopGraphics()
    {
        lock (_probeGate)
        {
            probe.StopGraphics();
        }
    }

    public void AddSecond(long second, FrameSecond frame, PlaySeriesPoint? point, bool withFrames = true, PlaySeriesExtras? extras = null)
    {
        file.AddRow(PlaySeriesFormat.Line(second, frame, point, withFrames, extras));
    }

    /// 플레이를 시작할 때 처음 읽은 우선순위별 대기 목록 (읽지 못했으면 null): 시작 때의 대기 목록 크기를 플레이 기록에 남기는 데 씀.
    public MemoryPriorityLists? StartLists { get; private set; }

    /// 시작 뒤 elapsedSeconds 초에 부르면 ListsEverySeconds 마다 한 줄 (처음 부를 때 한 줄) 남깁니다.
    public void SampleLists(double elapsedSeconds)
    {
        long second = (long)Math.Floor(elapsedSeconds);
        if (second < _nextLists)
        {
            return;
        }

        _nextLists = (second / ListsEverySeconds * ListsEverySeconds) + ListsEverySeconds;
        if (probe.ReadLists() is { } lists)
        {
            StartLists ??= lists;
            file.AddListsRow(PlaySeriesFormat.ListsLine(second, lists));
        }
    }

    public void FlushIfDue() => file.FlushIfDue();

    public void Dispose()
    {
        if (PlaySeriesFormat.OtherCpuSummary(_builder.PlayCpuByName, _builder.PlayCpuOverflow) is { } summary)
        {
            file.Note(summary);
        }

        file.Close();
        probe.Dispose();
    }
}

/// 초 단위 기록의 끝 열에 더하는 값: 네트워크 (측정 세션이 열린 플레이만 NetworkMeasured, 그 초에 이벤트가 없으면 Net 은 null 이고 0 으로 적음) 와 세션별 그 초의 이벤트 유실 수.
internal readonly record struct PlaySeriesExtras(bool NetworkMeasured, NetworkSecond? Net, long FrameEventsLost, long NetworkEventsLost);

/// 읽지 못한 값을 플레이당 한 번만 로그에 알립니다 (그 칸은 비고, 같은 실패를 초마다 적지 않음). 처음 알린 항목만 적고 뒤의 실패는 적지 않습니다.
internal sealed class PlaySeriesWarning(ILog? log)
{
    private int _noted;

    public void Note(string source)
    {
        if (Interlocked.Exchange(ref _noted, 1) == 0)
        {
            log?.Warn($"play series: {source} could not be read, its cells stay empty (not logged again for this play)");
        }
    }
}

/// 프로세스별 그래픽 값을 펼치는 읽기 한 번이 LimitMs 를 넘으면 그 플레이에서는 그 읽기만 더 하지 않습니다 (수집을 포함한 다른 값의 읽기는 재지 않고 그대로 이어짐).
internal sealed class GpuProcessReadGate(ILog? log)
{
    public const double LimitMs = 50;
    private bool _off;

    public T? Run<T>(Func<T?> read)
        where T : class
    {
        if (_off)
        {
            return null;
        }

        long start = Stopwatch.GetTimestamp();
        T? result = read();
        if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > LimitMs)
        {
            _off = true;
            log?.Warn($"play series: reading the graphics counters per process took over {LimitMs:F0} ms once, those values are not read again for this play");
        }

        return result;
    }
}

/// 초 단위 기록의 시스템 값 읽기: 프로세스를 열지 않는 조회만 씁니다 (프로세스별 CPU 시간·쓰기 바이트는 SystemProcessInformation 한 번, 그래픽 메모리·3D 엔진은 성능 카운터).
/// 끝의 열들 (PlaySeriesSystemRaw) 은 시스템 전체 값만 읽습니다: 페이지 파일 쓰기·논리 프로세서별 시간·메모리 목록은 NtQuerySystemInformation, 시스템 드라이브는 디스크 성능 조회. 카운터와 디스크 핸들은 플레이 시작 때 한 번 열어 재사용합니다.
internal sealed class WindowsPlaySeriesProbe(Func<long>? yieldApplied = null, ILog? log = null, bool graphics = true) : IPlaySeriesProbe
{
    private readonly List<ProcessUsage> _processes = [];
    private readonly PlaySeriesWarning _warning = new(log);
    private DiskActivity.GpuProcessMemory? _gpuProcesses; // 게임 프로세스 번호가 처음 넘어올 때만 엶: 번호를 받지 않는 플레이 (프레임이 막힌 게임) 는 이 카운터를 열지도 읽지도 않음
    private bool _gpuProcessesOpened;
    private DiskActivity.GpuSystemLoad? _gpuLoad = graphics ? Open(DiskActivity.GpuSystemLoad.Open) : null; // graphics 가 거짓이면 (프레임이 막힌 게임) 그래픽 카운터를 하나도 열지 않음
    private bool _graphics = graphics;
    private DiskActivity.ProcessorPerformance? _cpuPerformance = Open(DiskActivity.ProcessorPerformance.Open);
    private IReadOnlyCollection<int> _gamePids = [];
    private int _wideReads;
    private readonly GpuProcessReadGate _gpuProcessGate = new(log);
    private readonly DiskPerformanceMonitor? _systemDisk = Open(() => PagefileRoot() is { } root ? DiskInfo.OpenPerformanceMonitor(root, keepEnabled: true) : null);

    /// yieldApplied: 배경 프로그램 우선순위 낮추기가 새로 우선순위를 적용한 프로세스 수의 누계 (없으면 그 열은 빈 칸). log: 읽지 못한 값을 플레이당 한 번 알릴 곳.
    public static IPlaySeriesProbe Open(Func<long>? yieldApplied = null, ILog? log = null, bool graphics = true) => new WindowsPlaySeriesProbe(yieldApplied, log, graphics);

    public PlaySeriesRaw Read(IReadOnlyCollection<int> gamePids)
    {
        _gamePids = gamePids;
        bool times = CpuLoad.Times(out long idle, out long total);
        _ = ProcessFaults.Snapshot(_processes); // 못 읽으면 목록이 비어 프로세스 값만 빠짐
        long available = SystemMemory.AvailableMib();
        return new PlaySeriesRaw(times ? idle : null, times ? total : null, _processes, Environment.ProcessId, available > 0 ? available : null,
            MemoryListInfo.Query()?.CacheRepurposedBytes, SystemPageReads.Query(), null, gamePids.Count == 0 ? null : GpuProcesses()?.Mib(gamePids), ServiceActivity.Take(), yieldApplied?.Invoke());
    }

    private DiskActivity.GpuProcessMemory? GpuProcesses()
    {
        if (!_gpuProcessesOpened && _graphics)
        {
            (_gpuProcessesOpened, _gpuProcesses) = (true, Open(DiskActivity.GpuProcessMemory.Open));
        }

        return _gpuProcesses;
    }

    public MemoryPriorityLists? ReadLists() => MemoryListInfo.QueryPriorities();

    public void StopGraphics()
    {
        _graphics = false;
        _gpuProcesses?.Dispose();
        _gpuProcesses = null;
        _gpuLoad?.Dispose();
        _gpuLoad = null;
    }

    public void Dispose()
    {
        _gpuProcesses?.Dispose();
        _gpuLoad?.Dispose();
        _systemDisk?.Dispose();
        _cpuPerformance?.Dispose();
    }

    /// 조회마다 예외를 가두어 그 값만 비웁니다 (다른 열과 기존 열은 그대로).
    public PlaySeriesSystemRaw? ReadWide()
    {
        uint? writes = Guard<uint?>(SystemPageReads.QueryPagefileWrites, "the page file write count");
        ProcessorTime[]? cores = Guard(ProcessorTimes.Query, "the per-processor times");
        long? modified = Guard<long?>(() => MemoryListInfo.Query() is { ModifiedBytes: >= 0 } l ? l.ModifiedBytes >> 20 : null, "the modified page list size");
        (int? sharedMib, double? engine3d) = _gpuLoad is { } gpu ? Guard<(int?, double?)>(gpu.Read, "the graphics counters") : (null, null);
        PlayGpuProcesses? gpuProcesses = _wideReads++ % 2 == 0 && _gpuLoad is { } load ? Guard(() => _gpuProcessGate.Run(() => ReadGpuProcesses(load)), "the per-process graphics counters") : null;
        double? performance = Guard<double?>(() => _cpuPerformance?.Percent(), "the CPU performance percentage");
        IReadOnlyList<PlayDiskCounters>? disk = Guard(() => _systemDisk?.Read()?.Select(s => new PlayDiskCounters(s.DiskNumber, s.ReadBytes, s.ReadCount, s.ReadTime100ns, s.IdleTime100ns, s.QueueDepth, s.WriteBytes, s.WriteCount, s.WriteTime100ns)).ToArray(), "the disk counters of the page file drive");
        NoteMissing(writes is null, "the page file write count");
        NoteMissing(modified is null, "the modified page list size");
        NoteMissing(cores is null, "the per-processor times (all processors cannot be read at once on a PC with several processor groups)");
        NoteMissing(_graphics && sharedMib is null, "the graphics shared memory");
        NoteMissing(_graphics && engine3d is null, "the 3D engine usage");
        NoteMissing(disk is null, "the disk counters of the page file drive");
        NoteMissing(performance is null, "the CPU performance percentage");
        return new PlaySeriesSystemRaw(writes, modified, cores, sharedMib, engine3d, disk, performance, gpuProcesses);
    }

    // 직전에 수집한 그래픽 카운터를 프로세스 번호별로 펼쳐 게임 값과 게임 밖 상위 4개를 고름 (수집은 gpu.Read 가 이미 함). 걸린 시간의 한도는 GpuProcessReadGate 가 지킴.
    private PlayGpuProcesses? ReadGpuProcesses(DiskActivity.GpuSystemLoad load)
    {
        (Dictionary<int, double>? pct, Dictionary<int, double>? bytes) = load.ReadProcesses();
        if (pct is null && bytes is null)
        {
            NoteMissing(true, "the per-process graphics counters");
            return null;
        }

        Dictionary<int, string> names = [];
        foreach (ProcessUsage p in _processes)
        {
            names[p.Pid] = p.Name;
        }

        List<(string, double)> Top(Dictionary<int, double>? values, double scale) => values is null ? [] :
            [.. values.Where(v => !_gamePids.Contains(v.Key) && v.Value > 0).GroupBy(v => names.GetValueOrDefault(v.Key) ?? "pid" + v.Key)
                .Select(g => (g.Key, g.Sum(v => v.Value) / scale)).OrderByDescending(t => t.Item2).Take(4)];
        return new PlayGpuProcesses(pct is null ? null : _gamePids.Sum(id => pct.GetValueOrDefault(id)), Top(pct, 1), Top(bytes, 1_048_576d));
    }

    private T? Guard<T>(Func<T?> read, string source)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            _warning.Note(source);
            return default;
        }
    }

    private void NoteMissing(bool missing, string source)
    {
        if (missing)
        {
            _warning.Note(source);
        }
    }

    // 페이지 파일이 있는 드라이브: `ExistingPageFiles` 의 첫 항목 (`\??\C:\pagefile.sys`), 읽지 못하거나 없으면 null (시스템 드라이브로 대신하지 않고 그 열을 비움).
    // shortcut: 페이지 파일이 여러 드라이브에 있어도 첫 항목의 드라이브만 봄, 드라이브별 값이 필요해지면 항목마다 모니터를 엶.
    private static string? PagefileRoot()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management");
            if (key?.GetValue("ExistingPageFiles") is string[] { Length: > 0 } files && files[0] is { Length: > 6 } first && first.StartsWith(@"\??\", StringComparison.Ordinal) && char.IsAsciiLetter(first[4]) && first[5] == ':')
            {
                return first[4] + ":";
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // 읽지 못하면 그 열을 비움
        }

        return null;
    }

    private static T? Open<T>(Func<T?> open)
        where T : class
    {
        try
        {
            return open();
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            return null; // 그 값만 없이 나머지는 계속 남김
        }
    }
}
