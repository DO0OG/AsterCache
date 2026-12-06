using System.Collections.Concurrent;
using System.Diagnostics;

namespace AsterCache.Core.Trace;

/// 긴 프레임 하나가 걸쳐 있던 게임 디스크 요청의 요약. 시각은 모두 QPC (Stopwatch) 틱이고 없으면 0 입니다.
/// 걸쳐 있음 = 요청의 시작이 프레임 끝보다 앞이고 요청의 끝이 프레임 시작보다 뒤입니다 (맞닿기만 한 요청은 아님).
/// Partial: 링 버퍼가 덮어쓴 요청 가운데 이 프레임 구간에 걸치거나 시작 직전 구간에 끝났을 수 있는 것이 있음 (그 요청은 세지 못했음).
public readonly record struct LongFrameDisk(
    int Reads, long ReadBytes, int Writes, long WriteBytes,
    long ReadLongestStart, long ReadLongestEnd, long ReadLongestBytes,
    long WriteLongestStart, long WriteLongestEnd, long WriteLongestBytes,
    int PriorWrites, long PriorWriteLongestTicks,
    bool Partial);

/// 게임 프로세스의 디스크 요청 (이미 받고 있는 디스크 완료 이벤트) 의 최근 것을 고정 크기 링 버퍼에 담아 둡니다. 긴 프레임이 확정되고 일정 시간이 지나면 그 구간에 걸친 요청을 한 번 훑어 셉니다.
/// 요청마다 객체를 만들지 않고 (구조체 칸에 쓰기만) 긴 프레임이 없으면 훑지 않으므로, 긴 프레임이 없을 때의 비용은 이벤트당 잠금 한 번과 칸 하나 쓰기입니다.
/// 칸 배열은 첫 요청 때 한 번 만듭니다 (관찰을 켜지 않은 게임은 배열을 만들지 않음).
/// 시계: 요청의 끝 시각은 이벤트 헤더의 QPC 틱을 그대로, 걸린 시간은 전체 주파수의 틱으로 (반올림한 마이크로초가 아니라) 담습니다. 프레임 이벤트도 같은 QPC 틱이라 변환이 없습니다.
/// ClockErrorMs 는 이벤트 시각이 받은 순간의 Stopwatch 틱과 같은 시계인지 (미래이거나 60초 넘게 뒤지는지) 만 가립니다. 틱 변환 오차나 두 세션이 시각을 찍는 지점의 차이는 잡지 못합니다.
/// 도착 순서: 완료 이벤트는 끝 시각 순서로 오지 않을 수 있습니다. 훑기는 지금까지 본 가장 큰 어긋남 (_maxDisorder) 만큼 여유를 두고 멈추므로 늦게 온 오래된 이벤트 하나가 앞선 요청을 가리지 않습니다.
public sealed class DiskRequestRing
{
    /// 칸 수 (16 바이트씩 1 MiB). 프레임 확정이 5초 늦고 그 뒤 확인까지 미루므로 초당 8,000건이어도 약 8초어치이며, 넘쳐 덮은 요청은 Partial 로 표시합니다.
    public const int Capacity = 65536;

    /// 이벤트 시각이 받은 순간보다 이만큼 이상 앞서면 (미래) 또는 뒤지면 (과거) 같은 시계가 아니라고 봅니다 (밀리초).
    public const double ClockFutureToleranceMs = 1;
    public const double ClockPastLimitMs = 60_000;

    /// This ring belongs to an every-play diagnostic collection instead of a raw trace.
    public bool DiskReadLogOnly { get; init; }
    public bool Discarded => Volatile.Read(ref _discarded) != 0;

    private readonly object _gate = new();
    private Slot[]? _slots;
    private int _next;
    private long _total;
    private long _late;
    private long _resolvedThrough;
    private long _openedTick;
    private long _closedTick = long.MaxValue;
    private bool _observing;
    private long _minLagTicks = long.MaxValue;
    private long _maxLagTicks = long.MinValue;
    private long _runningMaxEnd = long.MinValue;
    private long _maxDisorder;
    private long _overwrittenMaxEnd = long.MinValue;
    private long _watermark = long.MinValue;
    private int _discarded;
    private string? _stopReason;

    public void MarkDiscarded() => Interlocked.Exchange(ref _discarded, 1);

    private struct Slot
    {
        public long EndTick;
        public uint LatencyTicks; // 전체 주파수의 틱 (10 MHz 에서 429초까지, 넘으면 상한)
        public uint BytesAndKind; // 최상위 비트가 쓰기, 나머지가 바이트 (2 GiB 넘는 요청은 상한으로 자름)
    }

    /// 밀리초를 주파수의 틱으로 (반올림한 마이크로초를 거치지 않음). 100 ms 는 3.125 MHz 에서 312,500 틱.
    public static long TicksOf(double milliseconds, long frequency) =>
        double.IsFinite(milliseconds) && milliseconds > 0 ? (long)Math.Min(long.MaxValue / 2, Math.Round(milliseconds * frequency / 1000d)) : 0;

    /// 게임 디스크 관찰이 켜졌습니다 (게임의 물리 디스크를 알아 집계를 시작한 세션만 부름). openedTick 은 관찰을 시작한 QPC 틱.
    public void Begin(long openedTick)
    {
        lock (_gate)
        {
            _observing = true;
            _openedTick = openedTick;
        }
    }

    /// 관찰이 끝났습니다 (이미 닫았으면 처음 시각을 유지). 이 시각 뒤의 프레임에는 디스크 기록이 없고, 그 시각까지 끝나지 않은 요청은 알 수 없습니다.
    public void Close(long tick, string? reason = null)
    {
        lock (_gate)
        {
            _closedTick = Math.Min(_closedTick, tick);
            _stopReason ??= string.IsNullOrWhiteSpace(reason) ? null : reason;
        }
    }

    public string? StopReason
    {
        get
        {
            lock (_gate)
            {
                return _stopReason;
            }
        }
    }

    /// 닫은 시각이 이 틱보다 앞인가 (앞 플레이의 낡은 링 버퍼를 가려내는 데 씀). 아직 닫지 않았으면 거짓.
    public bool ClosedBefore(long tick)
    {
        lock (_gate)
        {
            return _closedTick < tick;
        }
    }

    /// 게임 디스크의 이벤트 하나를 봤습니다 (게임이 아닌 프로세스의 것 포함): 그 시각까지의 이벤트가 전달되고 있다는 표시.
    public void Touch(long tick)
    {
        lock (_gate)
        {
            if (_observing && tick <= _closedTick)
            {
                _watermark = Math.Max(_watermark, tick);
            }
        }
    }

    /// 게임 요청 하나를 담습니다: endTick 은 완료 이벤트의 QPC, latencyTicks 는 요청이 나간 뒤 끝날 때까지의 틱.
    public void Add(bool write, long endTick, long latencyTicks, long bytes)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (!_observing || endTick > _closedTick)
            {
                return;
            }

            _slots ??= new Slot[Capacity];
            if (_total >= Capacity)
            {
                _overwrittenMaxEnd = Math.Max(_overwrittenMaxEnd, _slots[_next].EndTick); // 덮이는 칸: 어느 프레임에 걸쳤을 수 있었는지 가리는 데 씀
            }

            _slots[_next] = new Slot
            {
                EndTick = endTick,
                LatencyTicks = (uint)Math.Clamp(latencyTicks, 0, uint.MaxValue),
                BytesAndKind = (uint)Math.Clamp(bytes, 0, int.MaxValue) | (write ? 0x8000_0000u : 0),
            };
            _next = (_next + 1) % Capacity;
            _total++;
            _late += endTick < _resolvedThrough ? 1 : 0;
            _maxDisorder = Math.Max(_maxDisorder, _runningMaxEnd == long.MinValue ? 0 : _runningMaxEnd - endTick);
            _runningMaxEnd = Math.Max(_runningMaxEnd, endTick);
            _watermark = Math.Max(_watermark, endTick);
            long lag = now - endTick;
            _minLagTicks = Math.Min(_minLagTicks, lag);
            _maxLagTicks = Math.Max(_maxLagTicks, lag);
        }
    }

    /// 확정한 프레임의 끝 시각 이하로 도착한 요청 (이미 센 뒤에 온 것) 의 수: 그 프레임들의 수가 이만큼 모자랄 수 있습니다.
    public long LateRequests
    {
        get
        {
            lock (_gate)
            {
                return _late;
            }
        }
    }

    /// 받은 요청 수 (링 버퍼에 남은 수가 아님).
    public long Total
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    /// 지금까지 전달된 게임 디스크 이벤트 가운데 가장 늦은 시각 (QPC 틱, 없으면 long.MinValue).
    public long Watermark
    {
        get
        {
            lock (_gate)
            {
                return _watermark;
            }
        }
    }

    /// 요청 시각이 받은 순간의 Stopwatch 틱과 같은 시계인지 본 결과 (밀리초, 0 이면 같은 시계로 보임). 이벤트 시각이 받은 순간보다 앞서거나 (미래) 60초 넘게 뒤지면 그 만큼을 돌려줍니다.
    /// 같은 시계로 보일 때 정렬 오차는 0 으로 둡니다 (같은 QPC 틱이라 변환이 없음). 두 세션이 이벤트 시각을 찍는 지점의 몇 ms 이하 차이와 도착 지연은 잴 수 없습니다.
    public double ClockErrorMs
    {
        get
        {
            lock (_gate)
            {
                if (_total == 0)
                {
                    return 0;
                }

                double freq = Stopwatch.Frequency;
                double future = -_minLagTicks * 1000d / freq;
                double past = _maxLagTicks * 1000d / freq;
                return future > ClockFutureToleranceMs ? future : past > ClockPastLimitMs ? past : 0;
            }
        }
    }

    /// 이 구간 전체를 관찰하고 있었는가 (켜진 뒤, 닫히기 전).
    public bool Covers(long startTick, long endTick)
    {
        lock (_gate)
        {
            return _observing && startTick >= _openedTick && endTick <= _closedTick;
        }
    }

    /// 프레임 구간 [frameStart, frameEnd] 에 걸친 요청과 시작 직전 priorTicks 안에 끝난 쓰기를 훑어 요약합니다. 끝나면 이 프레임 끝까지 확정한 것으로 표시합니다 (늦게 오는 요청 세기).
    public LongFrameDisk Resolve(long frameStart, long frameEnd, long priorTicks)
    {
        lock (_gate)
        {
            _resolvedThrough = Math.Max(_resolvedThrough, frameEnd);
            int reads = 0, writes = 0, priorWrites = 0;
            long readBytes = 0, writeBytes = 0, priorLongest = 0;
            (long Start, long End, long Bytes, long Len) readTop = default, writeTop = default;
            long floor = frameStart - priorTicks; // 이보다 일찍 끝난 요청은 이 프레임과 무관
            if (_slots is { } slots)
            {
                int count = (int)Math.Min(_total, Capacity);
                for (int k = 0; k < count; k++)
                {
                    Slot s = slots[(((_next - 1 - k) % Capacity) + Capacity) % Capacity]; // 새로 도착한 것부터 거슬러 올라감
                    if (s.EndTick + _maxDisorder < floor)
                    {
                        break; // 이보다 먼저 도착한 요청의 끝 시각은 (이 요청 + 지금까지 본 가장 큰 어긋남) 을 넘지 못함
                    }

                    bool isWrite = (s.BytesAndKind & 0x8000_0000u) != 0;
                    long bytes = s.BytesAndKind & 0x7FFF_FFFFu;
                    long latency = s.LatencyTicks;
                    long start = s.EndTick - latency;
                    if (isWrite && s.EndTick >= floor && s.EndTick < frameStart)
                    {
                        priorWrites++;
                        priorLongest = Math.Max(priorLongest, latency);
                    }

                    if (start >= frameEnd || s.EndTick <= frameStart)
                    {
                        continue;
                    }

                    if (isWrite)
                    {
                        writes++;
                        writeBytes += bytes;
                        writeTop = latency > writeTop.Len ? (start, s.EndTick, bytes, latency) : writeTop;
                    }
                    else
                    {
                        reads++;
                        readBytes += bytes;
                        readTop = latency > readTop.Len ? (start, s.EndTick, bytes, latency) : readTop;
                    }
                }
            }

            bool partial = _overwrittenMaxEnd >= floor; // 덮인 요청 가운데 이 프레임과 무관하다고 말할 수 없는 것이 있음
            return new LongFrameDisk(reads, readBytes, writes, writeBytes, readTop.Start, readTop.End, readTop.Bytes, writeTop.Start, writeTop.End, writeTop.Bytes, priorWrites, priorLongest, partial);
        }
    }
}

/// 플레이 식별자별 요청 링 버퍼. 디스크 요청을 받는 쪽 (추적 세션) 이 열고 세션이 끝나면 닫고 뺍니다. 긴 프레임 기록은 플레이 식별자로 링 버퍼를 찾습니다.
public sealed class DiskRequestRegistry
{
    private readonly ConcurrentDictionary<string, DiskRequestRing> _rings = new(StringComparer.OrdinalIgnoreCase);

    /// 새 링 버퍼를 만들어 같은 게임의 앞 링 버퍼를 대신합니다 (추적 세션이 열릴 때).
    public DiskRequestRing Open(string playId, bool diskReadLogOnly = false)
    {
        var ring = new DiskRequestRing { DiskReadLogOnly = diskReadLogOnly };
        _rings[playId] = ring;
        return ring;
    }

    public DiskRequestRing? TryGet(string playId) => _rings.TryGetValue(playId, out DiskRequestRing? ring) ? ring : null;

    /// 같은 링 버퍼일 때만 닫고 뺍니다 (그 사이 새 세션이 연 링 버퍼를 지우지 않게). 관찰이 끝난 시각으로 닫습니다.
    public void Release(string playId, DiskRequestRing ring)
    {
        ring.Close(Stopwatch.GetTimestamp());
        _ = _rings.TryRemove(new KeyValuePair<string, DiskRequestRing>(playId, ring));
    }
}
