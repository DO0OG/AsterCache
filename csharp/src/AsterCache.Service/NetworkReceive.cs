using System.Diagnostics;
using AsterCache.Tracer;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace AsterCache.Service;

/// 그 초 (시작 틱 기준 정수 초) 에 게임 프로세스들이 TCP·UDP 로 받고 보낸 바이트와 패킷 수.
internal readonly record struct NetworkSecond(long Second, long RecvBytes, long SentBytes, long RecvPackets, long SentPackets);

/// 게임 프로세스의 네트워크 수신·송신량 공급원. ETW 수신과 집계를 분리해 테스트가 가짜로 바꿀 수 있게 합니다.
internal interface INetworkSource : IDisposable
{
    /// 이 프로세스 번호의 이벤트만 셉니다 (서비스가 이미 아는 값만 넘김, 프로세스를 열지 않음).
    void AddProcess(int pid);

    /// 이 프로세스 번호가 끝났음을 알립니다 (그 뒤 같은 번호를 다른 프로세스가 쓰면 세지 않음).
    void EndProcess(int pid);

    /// 세션을 멈추고 전달 중이던 이벤트까지 처리합니다 (집계는 그대로 남아 TakeSettled 로 읽을 수 있음). 집계를 마지막으로 읽기 전에 부릅니다.
    void Stop() { }

    /// `throughSecond` 이하의 확정된 초를 한 번씩만 돌려줍니다 (표본 루프 스레드에서만 부름).
    IReadOnlyList<NetworkSecond> TakeSettled(long throughSecond);

    /// 게임 프로세스에서 받은 네트워크 이벤트 수 (0 이면 이벤트가 안 오는 것과 0 바이트를 구분함).
    long AcceptedEvents { get; }

    /// 세션이 버퍼 부족으로 잃은 이벤트 수.
    long EventsLost { get; }
}

/// `Microsoft-Windows-Kernel-Network` 이벤트의 번호와 페이로드 해석. 이 PC 에서 제공자 등록 정보 (`Get-WinEvent -ListProvider`) 로 확인한 값입니다:
/// 보낸 데이터는 TCPv4 10, TCPv6 26, UDPv4 42, UDPv6 58, 받은 데이터는 TCPv4 11, TCPv6 27, UDPv4 43, UDPv6 59 이고,
/// 이 이벤트들의 페이로드는 PID (u32, 오프셋 0), size (u32, 오프셋 4) 로 시작합니다. 연결·재전송·사용자 복사 이벤트 (12~18, 28~34, 49) 는 세지 않습니다.
internal static class NetworkEventDecoder
{
    public const int MinPayloadBytes = 8;

    public static bool TryDecode(int eventId, ReadOnlySpan<byte> payload, out bool receive, out int pid, out uint size)
    {
        receive = false;
        pid = 0;
        size = 0;
        bool send = eventId is 10 or 26 or 42 or 58;
        receive = eventId is 11 or 27 or 43 or 59;
        if ((!send && !receive) || payload.Length < MinPayloadBytes)
        {
            return false;
        }

        pid = unchecked((int)BitConverter.ToUInt32(payload[..4]));
        size = BitConverter.ToUInt32(payload.Slice(4, 4));
        return true;
    }

    /// `Microsoft-Windows-Kernel-Process` 의 프로세스 시작 (번호 1) 과 종료 (번호 2) 해석. 프로세스 번호는 페이로드 앞 4 바이트, 부모 프로세스 번호는 버전 2 이하에서 12 바이트째, 버전 3 이상에서 20 바이트째입니다 (등록 정보로 확인).
    /// 종료 이벤트는 parentPid 를 -1 로 돌려줍니다.
    public static bool TryDecodeProcess(int eventId, int version, ReadOnlySpan<byte> payload, out int pid, out int parentPid)
    {
        pid = 0;
        parentPid = -1;
        if (eventId is not (1 or 2) || payload.Length < 4)
        {
            return false;
        }

        pid = unchecked((int)BitConverter.ToUInt32(payload[..4]));
        if (eventId == 2)
        {
            return true;
        }

        int offset = version >= 3 ? 20 : 12;
        if (payload.Length < offset + 4)
        {
            return false;
        }

        parentPid = unchecked((int)BitConverter.ToUInt32(payload.Slice(offset, 4)));
        return true;
    }
}

/// 게임 프로세스 번호의 네트워크 이벤트를 초별로 합산합니다. 이벤트 처리 스레드가 Add, 표본 루프 스레드가 Take 를 부릅니다 (잠금으로 보호).
/// 게임 프로세스의 자식 프로세스도 셉니다: 프로세스 시작 이벤트 (StartProcess) 의 부모가 집계 대상이면 그 프로세스를 더하고, 프로세스 종료 이벤트 (StopProcess) 에서 뺍니다. 그래서 종료 뒤 같은 번호를 다른 프로그램이 쓰면 세지 않습니다.
/// 프로세스 종료 이벤트 (EndProcess) 와 알림으로 끝난 번호는 세지 않습니다.
/// 이미 가져간 초에 늦게 도착한 이벤트는 버리고 Late 로 셉니다.
internal sealed class NetworkBuckets(long originTick, long frequency, long startSecond = 0)
{
    public const int MaxAheadSeconds = 64;

    private readonly object _gate = new();
    private readonly HashSet<int> _pids = [];
    private readonly SortedDictionary<long, long[]> _seconds = [];
    private long _next = startSecond;
    private long _accepted;
    private long _late;

    public long Accepted { get { lock (_gate) { return _accepted; } } }

    public long Late { get { lock (_gate) { return _late; } } }

    public void AddProcess(int pid)
    {
        lock (_gate)
        {
            _ = _pids.Add(pid);
        }
    }

    public void EndProcess(int pid)
    {
        lock (_gate)
        {
            _ = _pids.Remove(pid);
        }
    }

    /// 프로세스 시작 이벤트: 부모가 집계 대상이면 이 프로세스도 대상으로 더합니다. 부모가 대상이 아니어도 이미 등록된 게임 프로세스는 빼지 않습니다 (등록 알림이 시작 이벤트보다 먼저 올 수 있음).
    public void StartProcess(int pid, int parentPid)
    {
        lock (_gate)
        {
            if (_pids.Contains(parentPid))
            {
                _ = _pids.Add(pid);
            }
        }
    }

    /// 프로세스 종료 이벤트: 대상에서 뺍니다 (번호가 재사용돼도 새 프로세스는 시작 이벤트로 다시 판정).
    public void StopProcess(int pid) => EndProcess(pid);

    /// 게임 프로세스의 이벤트면 true (다른 프로세스는 버림).
    public bool Add(int pid, long qpc, bool receive, uint size)
    {
        lock (_gate)
        {
            if (!_pids.Contains(pid))
            {
                return false;
            }

            _accepted++;
            long relative = qpc - originTick;
            long second = relative / frequency;
            if (relative < 0 || second < _next || second - _next >= MaxAheadSeconds)
            {
                _late++;
                return true;
            }

            if (!_seconds.TryGetValue(second, out long[]? totals))
            {
                _seconds[second] = totals = new long[4];
            }

            totals[receive ? 0 : 1] += size;
            totals[receive ? 2 : 3]++;
            return true;
        }
    }

    public List<NetworkSecond> Take(long throughSecond)
    {
        lock (_gate)
        {
            var taken = new List<NetworkSecond>();
            foreach ((long second, long[] t) in _seconds)
            {
                if (second > throughSecond)
                {
                    break;
                }

                taken.Add(new NetworkSecond(second, t[0], t[1], t[2], t[3]));
            }

            foreach (NetworkSecond s in taken)
            {
                _ = _seconds.Remove(s.Second);
            }

            if (throughSecond != long.MaxValue)
            {
                _next = Math.Max(_next, throughSecond + 1);
            }

            return taken;
        }
    }
}

/// `Microsoft-Windows-Kernel-Network` 공급자만 받는 일반 ETW 실시간 세션 하나 (커널 로거와 프레임 세션과는 별개): 게임 프로세스를 열지 않고, 이벤트 페이로드의 프로세스 번호와 크기만 읽습니다.
/// 프레임 세션과 같은 안티치트 판정을 통과한 게임에서만 서비스가 엽니다 (기록이 금지된 게임에는 열지 않음).
internal sealed class NetworkReceiveSession : INetworkSource
{
    public const string SessionName = "AsterCache-Network";
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(500);

    private static readonly Guid KernelNetwork = new("7DD42A49-5329-4832-8DFD-43D979153A88");
    private static readonly Guid KernelProcess = new("22FB2CD6-0E7B-422B-A0C7-2FAD1FD0E716"); // 프로세스 시작·종료 (자식 프로세스 추적): 이 PC 의 공급자 등록 정보로 확인한 번호 1 (시작), 2 (종료)
    private const ulong ProcessKeyword = 0x10; // 프로세스 시작·종료 이벤트의 키워드 (WINEVENT_KEYWORD_PROCESS)
    private const ulong Ipv4AndIpv6Keywords = 0x30; // 공급자의 IPv4 키워드 (0x10) 와 IPv6 키워드 (0x20)
    private const int BufferSizeMb = 4;

    private readonly TraceEventSession _session;
    private readonly NetworkBuckets _buckets;
    private readonly Timer _flusher;
    private readonly Task _pump;
    private long _lost;
    private int _disposed;
    private int _stopped;

    private NetworkReceiveSession(string name, long originTick)
    {
        _buckets = new NetworkBuckets(originTick, Stopwatch.Frequency, Math.Max(0, (Stopwatch.GetTimestamp() - originTick) / Stopwatch.Frequency - 1));
        _session = new TraceEventSession(name) { BufferSizeMB = BufferSizeMb };
        try
        {
            _ = _session.EnableProvider(KernelNetwork, TraceEventLevel.Informational, Ipv4AndIpv6Keywords);
            _ = _session.EnableProvider(KernelProcess, TraceEventLevel.Informational, ProcessKeyword);
            _session.Source.AllEvents += OnEvent;
            _flusher = new Timer(_ => _ = EtwFlush.Flush(name), null, FlushInterval, FlushInterval);
            _pump = Task.Run(_session.Source.Process);
        }
        catch
        {
            _session.Dispose();
            throw;
        }
    }

    /// 세션을 엽니다 (slot 은 동시에 도는 게임마다 다른 이름을 줌). 권한이나 세션 수 한도 때문에 못 열면 예외.
    public static NetworkReceiveSession Open(int slot, long originTick) => new(NameOf(slot), originTick);

    public static string NameOf(int slot) => slot == 0 ? SessionName : $"{SessionName}-{slot}";

    /// 서비스 시작 때: 비정상 종료로 남은 세션을 치웁니다.
    public static void StopStale()
    {
        for (int slot = 0; slot < FrameTimeSession.MaxSlots; slot++)
        {
            try
            {
                _ = LiveSession.StopStale(NameOf(slot));
            }
            catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
            {
                // 치우지 못해도 서비스 시작을 막지 않음: 다음 세션 생성이 같은 이름을 다시 치움
            }
        }
    }

    public long AcceptedEvents => _buckets.Accepted;

    public long EventsLost => Interlocked.Read(ref _lost);

    public void AddProcess(int pid) => _buckets.AddProcess(pid);

    public void EndProcess(int pid) => _buckets.EndProcess(pid);

    public IReadOnlyList<NetworkSecond> TakeSettled(long throughSecond)
    {
        try
        {
            Interlocked.Exchange(ref _lost, _session.EventsLost);
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            // 유실 수를 못 읽으면 직전 값 유지
        }

        return _buckets.Take(throughSecond);
    }

    private void OnEvent(Microsoft.Diagnostics.Tracing.TraceEvent data)
    {
        if (data.ProviderGuid == KernelProcess)
        {
            OnProcessEvent((int)data.ID, data.Version, data.EventData());
            return;
        }

        if (data.ProviderGuid != KernelNetwork)
        {
            return;
        }

        if (NetworkEventDecoder.TryDecode((int)data.ID, data.EventData(), out bool receive, out int pid, out uint size))
        {
            _ = _buckets.Add(pid, QpcOf(data), receive, size);
        }
    }

    private void OnProcessEvent(int eventId, int version, ReadOnlySpan<byte> payload)
    {
        if (NetworkEventDecoder.TryDecodeProcess(eventId, version, payload, out int pid, out int parentPid))
        {
            if (parentPid < 0)
            {
                _buckets.StopProcess(pid);
            }
            else
            {
                _buckets.StartProcess(pid, parentPid);
            }
        }
    }

    /// 세션을 멈추고 처리 스레드가 남은 이벤트를 모두 처리하기를 기다립니다 (집계는 남음). 여러 번 불러도 한 번만 멈춥니다.
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            _session.Stop();
            _ = _pump.Wait(TimeSpan.FromSeconds(3));
            Interlocked.Exchange(ref _lost, _session.EventsLost);
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            // 정지 실패는 세션 정리를 막지 않음
        }
    }

    // 이벤트 머리의 QPC 틱을 그대로 씀 (프레임 세션과 같은 시계)
#pragma warning disable CS0618
    private static long QpcOf(Microsoft.Diagnostics.Tracing.TraceEvent data) => data.TimeStampQPC;
#pragma warning restore CS0618

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _flusher.Dispose();
        Stop();
        _session.Dispose();
    }
}
