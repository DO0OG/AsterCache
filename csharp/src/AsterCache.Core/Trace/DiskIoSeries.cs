using System.Diagnostics;

namespace AsterCache.Core.Trace;

/// 게임 디스크의 한 초 (관찰 시작 뒤 T 초째)의 쓰기·읽기 완료 요약. 지연은 마이크로초, 쓰기 바이트는 발행 프로세스의 종류별입니다.
/// ObservedMs 는 그 초 가운데 세션이 켜져 있던 길이 (밀리초): 세션을 멈춘 초는 1000 보다 짧습니다.
public readonly record struct DiskIoSecond(
    long T,
    long GameWriteBytes,
    long ServiceWriteBytes,
    long SystemWriteBytes,
    long OtherWriteBytes,
    long UnknownWriteBytes,
    string? OtherTopName,
    long OtherTopBytes,
    long WriteCount,
    long WriteLatencySumUs,
    long WriteLatencyMaxUs,
    long GameReadCount,
    long GameReadLatencySumUs,
    long GameReadLatencyMaxUs,
    long FlushCount,
    long ObservedMs = 1000);

/// 관찰이 끝난 뒤의 초별 모음. Mapped 가 거짓이면 게임의 물리 디스크를 몰라 집계하지 않았고 (Rows 는 비어 있음), Capped 가 참이면 행 상한 뒤의 초는 담지 못했습니다.
/// LostBySecond 는 세션이 이벤트를 잃은 초 (T) 와 그 초의 증가분입니다 (1 초 주기로 읽은 값이라 한 초의 어긋남이 있을 수 있고, 없으면 null).
public sealed record DiskIoSeriesSnapshot(DateTimeOffset OriginUtc, bool Mapped, bool Capped, long EventsLost, IReadOnlyList<DiskIoSecond> Rows, string? StopReason = null,
    IReadOnlyDictionary<long, long>? LostBySecond = null);

/// 게임이 설치된 물리 디스크의 쓰기·읽기·플러시 완료를 초별로 모읍니다 (프로세스 종류별 쓰기 바이트, 쓰기 지연, 게임 읽기 지연).
/// 이벤트 콜백 안에서 부르므로 정수 집계만 합니다 (이름 문자열은 프로세스 시작 때 한 번, 이벤트마다 할당 없음). 처리 스레드 하나에서만 부르고 (잠금 없음), Snapshot 은 처리 스레드가 끝난 뒤에 부릅니다.
/// 행은 초 경계 (관찰 시작 기준)마다 확정하고 비어 있던 초도 0 인 행으로 채워 T 가 곧 행 번호입니다 (관찰을 멈춘 시각 뒤는 채우지 않음). 확정한 초보다 늦게 도착한 이벤트는 현재 초에 넣습니다 (ETW 전달 순서의 밀리초 어긋남).
/// 프로세스는 시작 시각과 함께 담아, 요청이 그 프로세스의 시작 전에 나갔으면 (PID 재사용 앞의 요청이 뒤늦게 완료) 미상으로 셉니다.
public sealed class DiskIoSeries
{
    /// 행 상한 (2 시간). 넘는 초는 담지 않고 Capped 로 표시합니다.
    public const int MaxRows = 7200;

    /// 살아 있는 프로세스 표 상한. 가득 차면 새 프로세스의 쓰기는 PID 미상으로 셉니다.
    public const int MaxProcesses = 8192;

    private const int SystemPid = 4;
    private const long UsPerSecond = 1_000_000;

    private readonly IReadOnlySet<uint>? _gameDisks;
    private readonly int _servicePid;
    private readonly Func<int, bool> _isGame;
    private readonly DiskRequestRing? _ring; // 긴 프레임이 걸친 요청을 찾는 데 쓰는 최근 게임 요청 (없으면 담지 않음)
    private readonly Dictionary<int, Writer> _processes = [];
    private readonly List<DiskIoSecond> _rows = [];
    private string? _topName; // 이번 초에 '그 밖' 가운데 가장 많이 쓴 프로세스 (쓸 때마다 갱신해 목록을 두지 않음)
    private long _topBytes;
    private long _second; // 지금 모으는 초: 행 번호와 같고 (확정한 행 수), 관찰 시작이 0
    private bool _capped;
    private long _game;
    private long _service;
    private long _system;
    private long _other;
    private long _unknown;
    private long _writes;
    private long _writeLatencySum;
    private long _writeLatencyMax;
    private long _reads;
    private long _readLatencySum;
    private long _readLatencyMax;
    private long _flushes;

    /// gameDiskNumbers: 게임 볼륨이 놓인 물리 디스크 번호들 (모르면 null: 집계하지 않음). isGame: 그 PID 가 게임 프로세스 트리에 드는가.
    public DiskIoSeries(DateTimeOffset originUtc, IReadOnlySet<uint>? gameDiskNumbers, int servicePid, Func<int, bool> isGame, DiskRequestRing? ring = null)
    {
        OriginUtc = originUtc.ToUniversalTime();
        _gameDisks = gameDiskNumbers;
        _servicePid = servicePid;
        _isGame = isGame;
        _ring = gameDiskNumbers is null ? null : ring; // 게임의 물리 디스크를 모르면 집계하지 않으므로 요청 링 버퍼도 관찰을 켜지 않음
        _ring?.Begin(Stopwatch.GetTimestamp());
    }

    public DateTimeOffset OriginUtc { get; }

    /// 프로세스 시작 (세션 시작 때 이미 실행 중이던 프로세스는 startUs 를 long.MinValue 로): 같은 PID 의 앞 항목은 재사용된 것이라 바꿉니다.
    public void StartProcess(int pid, string image, long startUs = long.MinValue)
    {
        if (_gameDisks is null || pid <= 0 || (!_processes.ContainsKey(pid) && _processes.Count >= MaxProcesses))
        {
            return;
        }

        _processes[pid] = new Writer(image[(image.LastIndexOfAny(['\\', '/']) + 1)..], startUs);
    }

    public void StopProcess(int pid) => _processes.Remove(pid);

    /// 쓰기 완료. timeUs 는 관찰 시작을 0 으로 한 마이크로초, qpc 는 이벤트의 QPC 틱 (0 이면 요청 링 버퍼에 담지 않음), latencyTicks 는 걸린 시간의 틱 (0 이면 latencyUs 에서 환산).
    /// 초별 행이 상한에 닿아도 요청 링 버퍼는 계속 갱신합니다 (두 기록의 상한은 따로).
    public void AddWrite(int disk, int pid, long bytes, long latencyUs, long timeUs, long qpc = 0, long latencyTicks = 0)
    {
        if (!OnGameDisk(disk, timeUs))
        {
            return;
        }

        Touch(qpc);
        bool rows = Begin(timeUs);
        bytes = Math.Max(0, bytes);
        latencyUs = Math.Max(0, latencyUs);
        Writer? writer = null;
        bool known = pid > 0 && _processes.TryGetValue(pid, out writer);
        bool system = pid == SystemPid; // 시작 이벤트를 놓쳤어도 PID 4 는 System (이미지 이름으로는 판정하지 않음)
        bool stale = !system && known && IsBeforeStart(writer!, timeUs - latencyUs); // PID 가 재사용되기 전의 요청이 뒤늦게 완료됨: 지금 그 PID 의 프로세스 것이 아님
        bool game = !system && !stale && _isGame(pid);
        if (game)
        {
            AddToRing(true, qpc, latencyTicks, latencyUs, bytes);
        }

        if (!rows)
        {
            return;
        }

        _writes++;
        _writeLatencySum += latencyUs;
        _writeLatencyMax = Math.Max(_writeLatencyMax, latencyUs);
        if (system)
        {
            _system += bytes;
        }
        else if (stale)
        {
            _unknown += bytes;
        }
        else if (game)
        {
            _game += bytes;
        }
        else if (pid == _servicePid)
        {
            _service += bytes;
        }
        else if (!known)
        {
            _unknown += bytes; // 헤더 PID 가 비었거나 시작을 못 본 프로세스
        }
        else
        {
            _other += bytes;
            if (writer!.Second != _second)
            {
                (writer.Second, writer.Bytes) = (_second, 0);
            }

            writer.Bytes += bytes;
            if (writer.Bytes > _topBytes)
            {
                (_topName, _topBytes) = (writer.Name, writer.Bytes);
            }
        }
    }

    // 요청이 나간 시각 (완료 시각 - 지연) 이 이 프로세스의 시작보다 앞서면 앞 주인의 요청
    private static bool IsBeforeStart(Writer writer, long requestUs) => requestUs < writer.StartUs;

    /// 읽기 완료: 게임 프로세스의 것만 셉니다.
    public void AddRead(int disk, int pid, long latencyUs, long timeUs, long bytes = 0, long qpc = 0, long latencyTicks = 0)
    {
        if (!OnGameDisk(disk, timeUs))
        {
            return;
        }

        Touch(qpc);
        if (!_isGame(pid))
        {
            return;
        }

        bool rows = Begin(timeUs);
        latencyUs = Math.Max(0, latencyUs);
        if (pid > 0 && _processes.TryGetValue(pid, out Writer? writer) && IsBeforeStart(writer, timeUs - latencyUs))
        {
            return; // PID 가 재사용되기 전의 요청
        }

        AddToRing(false, qpc, latencyTicks, latencyUs, bytes);
        if (!rows)
        {
            return;
        }

        _reads++;
        _readLatencySum += latencyUs;
        _readLatencyMax = Math.Max(_readLatencyMax, latencyUs);
    }

    private void Touch(long qpc)
    {
        if (qpc != 0)
        {
            _ring?.Touch(qpc);
        }
    }

    private void AddToRing(bool write, long qpc, long latencyTicks, long latencyUs, long bytes)
    {
        if (qpc != 0)
        {
            _ring?.Add(write, qpc, latencyTicks != 0 ? latencyTicks : latencyUs * Stopwatch.Frequency / UsPerSecond, bytes);
        }
    }

    public void AddFlush(int disk, long timeUs)
    {
        if (OnGameDisk(disk, timeUs) && Begin(timeUs))
        {
            _flushes++;
        }
    }

    /// 세션을 멈춘 시각 (observedUntilUtc) 까지의 초를 채워 (이벤트 없는 초도 0 인 행) 돌려줍니다. 그 뒤는 채우지 않고, 멈춘 초는 켜져 있던 길이만 ObservedMs 로 적습니다.
    /// eventsLost 가 0 이 아니면 어느 초인지 모르는 유실이 있었다는 뜻입니다.
    public DiskIoSeriesSnapshot Snapshot(DateTimeOffset observedUntilUtc, long eventsLost)
    {
        _ring?.Close(Stopwatch.GetTimestamp() - (long)((DateTimeOffset.UtcNow - observedUntilUtc.ToUniversalTime()).TotalSeconds * Stopwatch.Frequency)); // 관찰을 멈춘 시각의 QPC 틱
        if (_gameDisks is null)
        {
            return new DiskIoSeriesSnapshot(OriginUtc, false, false, eventsLost, [], _ring?.StopReason);
        }

        long endUs = Math.Max(0, (long)(observedUntilUtc.ToUniversalTime() - OriginUtc).TotalMicroseconds);
        Advance(endUs / UsPerSecond);
        long partialUs = endUs % UsPerSecond;
        bool empty = _writes + _reads + _flushes == 0;
        if (!_capped && (partialUs > 0 || !empty))
        {
            // 멈춘 초는 부분 초 (이벤트가 있는데 길이가 0 이면 1 ms 로 표시)
            CloseSecond(_second == endUs / UsPerSecond ? Math.Max(1, (partialUs + 999) / 1000) : 1000);
        }

        return new DiskIoSeriesSnapshot(OriginUtc, true, _capped, eventsLost, [.. _rows], _ring?.StopReason);
    }

    // 게임이 설치된 물리 디스크의 이벤트인가 (관찰 시작 전의 이벤트는 아님)
    private bool OnGameDisk(int disk, long timeUs) => _gameDisks is not null && disk >= 0 && _gameDisks.Contains((uint)disk) && timeUs >= 0;

    // 그 시각의 초까지 앞 초를 확정합니다. 행 상한을 넘었으면 거짓 (행은 더 담지 않음).
    private bool Begin(long timeUs)
    {
        Advance(timeUs / UsPerSecond);
        return !_capped;
    }

    // 현재 초를 second 까지 밀며 지나간 초를 확정합니다 (빈 초는 0 인 행). 현재 초보다 이른 second 는 현재 초에 그대로 넣음.
    private void Advance(long second)
    {
        while (_second < second && !_capped)
        {
            CloseSecond();
            _second++;
            _capped = _second >= MaxRows;
        }
    }

    // 지금 모으는 초를 행 번호 = 초로 확정하고 누적을 비웁니다.
    private void CloseSecond(long observedMs = 1000)
    {
        _rows.Add(new DiskIoSecond(_second, _game, _service, _system, _other, _unknown, _topName, _topBytes,
            _writes, _writeLatencySum, _writeLatencyMax, _reads, _readLatencySum, _readLatencyMax, _flushes, observedMs));
        (_topName, _topBytes) = (null, 0);
        _game = _service = _system = _other = _unknown = _writes = _writeLatencySum = _writeLatencyMax = _reads = _readLatencySum = _readLatencyMax = _flushes = 0;
    }

    private sealed class Writer(string name, long startUs)
    {
        public string Name { get; } = name;

        public long StartUs { get; } = startUs;

        public long Second { get; set; } = -1;

        public long Bytes { get; set; }
    }
}
