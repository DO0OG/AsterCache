namespace AsterCache.Core.Trace;

/// 게임 디스크의 한 초 (관찰 시작 뒤 T 초째)의 쓰기·읽기 완료 요약. 지연은 마이크로초, 쓰기 바이트는 발행 프로세스의 종류별입니다.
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
    long FlushCount);

/// 관찰이 끝난 뒤의 초별 모음. Mapped 가 거짓이면 게임의 물리 디스크를 몰라 집계하지 않았고 (Rows 는 비어 있음), Capped 가 참이면 행 상한 뒤의 초는 담지 못했습니다.
public sealed record DiskIoSeriesSnapshot(DateTimeOffset OriginUtc, bool Mapped, bool Capped, long EventsLost, IReadOnlyList<DiskIoSecond> Rows);

/// 게임이 설치된 물리 디스크의 쓰기·읽기·플러시 완료를 초별로 모읍니다 (프로세스 종류별 쓰기 바이트, 쓰기 지연, 게임 읽기 지연).
/// 이벤트 콜백 안에서 부르므로 정수 집계만 합니다 (이름 문자열은 프로세스 시작 때 한 번, 이벤트마다 할당 없음). 처리 스레드 하나에서만 부르고 (잠금 없음), Snapshot 은 처리 스레드가 끝난 뒤에 부릅니다.
/// 행은 초 경계 (관찰 시작 기준)마다 확정하고 비어 있던 초도 0 인 행으로 채워 T 가 곧 행 번호입니다. 확정한 초보다 늦게 도착한 이벤트는 현재 초에 넣습니다 (ETW 전달 순서의 밀리초 어긋남).
public sealed class DiskIoSeries
{
    /// 행 상한 (2 시간). 넘는 초는 담지 않고 Capped 로 표시합니다.
    public const int MaxRows = 7200;

    /// 살아 있는 프로세스 표 상한. 가득 차면 새 프로세스의 쓰기는 PID 미상으로 셉니다.
    public const int MaxProcesses = 8192;

    private const int SystemPid = 4;
    private const string SystemImage = "System";
    private const long UsPerSecond = 1_000_000;

    private readonly IReadOnlySet<uint>? _gameDisks;
    private readonly int _servicePid;
    private readonly Func<int, bool> _isGame;
    private readonly Dictionary<int, Writer> _processes = [];
    private readonly List<DiskIoSecond> _rows = [];
    private readonly List<Writer> _touched = []; // 이번 초에 쓴 '그 밖' 프로세스 (1위를 고르는 용도)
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
    public DiskIoSeries(DateTimeOffset originUtc, IReadOnlySet<uint>? gameDiskNumbers, int servicePid, Func<int, bool> isGame)
    {
        OriginUtc = originUtc.ToUniversalTime();
        _gameDisks = gameDiskNumbers;
        _servicePid = servicePid;
        _isGame = isGame;
    }

    public DateTimeOffset OriginUtc { get; }

    /// 프로세스 시작 (세션 시작 때 이미 떠 있던 프로세스 포함): 같은 PID 의 앞 항목은 재사용된 것이라 바꿉니다.
    public void StartProcess(int pid, string image)
    {
        if (_gameDisks is null || pid <= 0 || (!_processes.ContainsKey(pid) && _processes.Count >= MaxProcesses))
        {
            return;
        }

        _processes[pid] = new Writer(image[(image.LastIndexOfAny(['\\', '/']) + 1)..]);
    }

    public void StopProcess(int pid) => _processes.Remove(pid);

    /// 쓰기 완료. timeUs 는 관찰 시작을 0 으로 한 마이크로초.
    public void AddWrite(int disk, int pid, long bytes, long latencyUs, long timeUs)
    {
        if (!Begin(disk, timeUs))
        {
            return;
        }

        bytes = Math.Max(0, bytes);
        latencyUs = Math.Max(0, latencyUs);
        _writes++;
        _writeLatencySum += latencyUs;
        _writeLatencyMax = Math.Max(_writeLatencyMax, latencyUs);
        if (_isGame(pid))
        {
            _game += bytes;
        }
        else if (pid == _servicePid)
        {
            _service += bytes;
        }
        else if (pid <= 0 || !_processes.TryGetValue(pid, out Writer? writer))
        {
            _unknown += bytes; // 헤더 PID 가 비었거나 시작을 못 본 프로세스
        }
        else if (pid == SystemPid || writer.Name.Equals(SystemImage, StringComparison.OrdinalIgnoreCase))
        {
            _system += bytes;
        }
        else
        {
            _other += bytes;
            if (writer.Second != _second)
            {
                (writer.Second, writer.Bytes) = (_second, 0);
                _touched.Add(writer);
            }

            writer.Bytes += bytes;
        }
    }

    /// 읽기 완료: 게임 프로세스의 것만 셉니다.
    public void AddRead(int disk, int pid, long latencyUs, long timeUs)
    {
        if (!_isGame(pid) || !Begin(disk, timeUs))
        {
            return;
        }

        latencyUs = Math.Max(0, latencyUs);
        _reads++;
        _readLatencySum += latencyUs;
        _readLatencyMax = Math.Max(_readLatencyMax, latencyUs);
    }

    public void AddFlush(int disk, long timeUs)
    {
        if (Begin(disk, timeUs))
        {
            _flushes++;
        }
    }

    /// 끝난 시각까지의 초를 채워 (이벤트 없는 끝 초도 0 인 행) 돌려줍니다. eventsLost 가 0 이 아니면 어느 초인지 모르는 유실이 있었다는 뜻입니다.
    public DiskIoSeriesSnapshot Snapshot(DateTimeOffset endedUtc, long eventsLost)
    {
        if (_gameDisks is null)
        {
            return new DiskIoSeriesSnapshot(OriginUtc, false, false, eventsLost, []);
        }

        Advance(Math.Max(0, (long)(endedUtc.ToUniversalTime() - OriginUtc).TotalMicroseconds) / UsPerSecond);
        if (!_capped)
        {
            CloseSecond(); // 끝난 초도 행으로
        }

        return new DiskIoSeriesSnapshot(OriginUtc, true, _capped, eventsLost, [.. _rows]);
    }

    // 게임 디스크의 완료 이벤트인가 (맞으면 그 시각의 초까지 앞 초를 확정). 관찰 시작 전이거나 행 상한을 넘었으면 거짓.
    private bool Begin(int disk, long timeUs)
    {
        if (_gameDisks is null || disk < 0 || !_gameDisks.Contains((uint)disk) || timeUs < 0)
        {
            return false;
        }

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
    private void CloseSecond()
    {
        Writer? top = null;
        foreach (Writer w in _touched)
        {
            if (top is null || w.Bytes > top.Bytes)
            {
                top = w;
            }
        }

        _rows.Add(new DiskIoSecond(_second, _game, _service, _system, _other, _unknown, top?.Name, top?.Bytes ?? 0,
            _writes, _writeLatencySum, _writeLatencyMax, _reads, _readLatencySum, _readLatencyMax, _flushes));
        _touched.Clear();
        _game = _service = _system = _other = _unknown = _writes = _writeLatencySum = _writeLatencyMax = _reads = _readLatencySum = _readLatencyMax = _flushes = 0;
    }

    private sealed class Writer(string name)
    {
        public string Name { get; } = name;

        public long Second { get; set; } = -1;

        public long Bytes { get; set; }
    }
}
