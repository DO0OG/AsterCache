using System.Collections.Concurrent;
using System.Diagnostics;

namespace AsterCache.Core.Trace;

/// 긴 프레임 하나가 걸쳐 있던 게임 디스크 요청의 요약. 시각은 모두 Stopwatch 틱 (ETW 의 QPC 와 같은 시계) 이고 없으면 0 입니다.
/// 걸쳐 있음 = 요청의 시작이 프레임 끝보다 앞이고 요청의 끝이 프레임 시작보다 뒤입니다 (맞닿기만 한 요청은 아님).
public readonly record struct LongFrameDisk(
    int Reads, long ReadBytes, int Writes, long WriteBytes,
    long ReadLongestStart, long ReadLongestEnd, long ReadLongestBytes,
    long WriteLongestStart, long WriteLongestEnd, long WriteLongestBytes,
    int PriorWrites, long PriorWriteLongestTicks,
    bool Partial);

/// 게임 프로세스의 디스크 요청 (이미 받고 있는 디스크 완료 이벤트) 의 최근 것을 고정 크기 고리에 담아 둡니다. 긴 프레임이 확정되면 그 구간에 걸친 요청을 한 번 훑어 셉니다.
/// 요청마다 객체를 만들지 않고 (구조체 칸에 쓰기만) 긴 프레임이 없으면 훑지 않으므로, 긴 프레임이 없을 때의 비용은 이벤트당 잠금 한 번과 칸 하나 쓰기입니다.
/// 칸 배열은 첫 요청 때 한 번 만듭니다 (관찰을 켜지 않은 게임은 배열을 만들지 않음).
/// 시계: 요청 시각은 이벤트 머리의 QPC 틱을 그대로 씁니다 (프레임 이벤트도 같은 QPC 틱이라 변환이 없음). 두 세션이 같은 QPC 를 쓴다는 가정은 이벤트 시각이 받은 순간의 Stopwatch 틱과 같은 시계인지 보는 것으로만 확인합니다 (ClockErrorMs).
public sealed class DiskRequestRing
{
    /// 칸 수 (16 바이트씩 1 MiB). 프레임 확정이 5초 늦고 직전 1초까지 보므로 초당 8,000건까지는 버티고, 넘쳐 덮인 요청은 Partial 로 표시합니다.
    public const int Capacity = 65536;

    /// 이벤트 시각이 받은 순간보다 이만큼 이상 앞서면 (미래) 또는 뒤지면 (과거) 같은 시계가 아니라고 봅니다 (밀리초).
    public const double ClockFutureToleranceMs = 1;
    public const double ClockPastLimitMs = 60_000;

    private static readonly long OrderSlackTicks = Stopwatch.Frequency; // 도착 순서가 끝 시각 순서에서 어긋나는 한도 (1 초)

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

    private struct Slot
    {
        public long EndTick;
        public uint LatencyUs;
        public uint BytesAndKind; // 최상위 비트가 쓰기, 나머지가 바이트 (2 GiB 넘는 요청은 상한으로 자름)
    }

    /// 게임 디스크 관찰이 켜졌습니다 (게임의 물리 디스크를 알아 집계를 시작한 세션만 부름). openedTick 은 관찰을 시작한 QPC 틱.
    public void Begin(long openedTick)
    {
        lock (_gate)
        {
            _observing = true;
            _openedTick = openedTick;
        }
    }

    /// 관찰이 끝났습니다 (이미 닫았으면 처음 시각을 유지). 이 시각 뒤의 프레임에는 디스크 기록이 없습니다.
    public void Close(long tick)
    {
        lock (_gate)
        {
            _closedTick = Math.Min(_closedTick, tick);
        }
    }

    /// 요청 하나를 담습니다: endTick 은 완료 이벤트의 QPC, latencyUs 는 요청이 나간 뒤 끝날 때까지 (마이크로초).
    public void Add(bool write, long endTick, long latencyUs, long bytes)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (!_observing)
            {
                return;
            }

            _slots ??= new Slot[Capacity];
            _slots[_next] = new Slot
            {
                EndTick = endTick,
                LatencyUs = (uint)Math.Clamp(latencyUs, 0, uint.MaxValue),
                BytesAndKind = (uint)Math.Clamp(bytes, 0, int.MaxValue) | (write ? 0x8000_0000u : 0),
            };
            _next = (_next + 1) % Capacity;
            _total++;
            _late += endTick < _resolvedThrough ? 1 : 0;
            long lag = now - endTick;
            _minLagTicks = Math.Min(_minLagTicks, lag);
            _maxLagTicks = Math.Max(_maxLagTicks, lag);
        }
    }

    /// 확정이 끝난 프레임의 끝 시각 이하로 도착한 요청 (이미 센 뒤에 온 것) 의 수: 그 프레임들의 수가 이만큼 모자랄 수 있습니다.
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

    /// 받은 요청 수 (고리에 남은 수가 아님).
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

    /// 요청 시각이 받은 순간의 Stopwatch 틱과 같은 시계인지 본 결과 (밀리초, 0 이면 같은 시계로 보임). 이벤트 시각이 받은 순간보다 앞서거나 (미래) 60초 넘게 뒤지면 그 만큼을 돌려줍니다.
    /// 같은 시계로 보일 때의 정렬 오차는 0 으로 둡니다 (같은 QPC 틱이라 변환이 없음). 그 뒤의 몇 ms 이하 어긋남 (두 세션의 이벤트 시각을 찍는 지점 차이) 은 잴 수 없습니다.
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

    /// 이 시각에 관찰하고 있었는가 (켜진 뒤, 닫히기 전).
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
        long ticksPerUs = Math.Max(1, Stopwatch.Frequency / 1_000_000);
        lock (_gate)
        {
            _resolvedThrough = Math.Max(_resolvedThrough, frameEnd);
            int reads = 0, writes = 0, priorWrites = 0;
            long readBytes = 0, writeBytes = 0, priorLongest = 0;
            (long Start, long End, long Bytes, long Len) readTop = default, writeTop = default;
            bool exhausted = true;
            if (_slots is { } slots)
            {
                int count = (int)Math.Min(_total, Capacity);
                for (int k = 0; k < count; k++)
                {
                    Slot s = slots[((_next - 1 - k) % Capacity + Capacity) % Capacity]; // 새것부터 거슬러 올라감
                    if (s.EndTick < frameStart - priorTicks - OrderSlackTicks)
                    {
                        exhausted = false; // 이보다 앞선 요청은 이 프레임과 무관 (도착 순서는 끝 시각 순서에서 OrderSlackTicks 안에서만 어긋난다고 봄)
                        break;
                    }

                    bool isWrite = (s.BytesAndKind & 0x8000_0000u) != 0;
                    long bytes = s.BytesAndKind & 0x7FFF_FFFFu;
                    long latency = s.LatencyUs * ticksPerUs;
                    long start = s.EndTick - latency;
                    if (isWrite && s.EndTick >= frameStart - priorTicks && s.EndTick < frameStart)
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

            // 고리가 한 바퀴 돌았는데 끝까지 거슬러도 이 프레임보다 앞선 요청을 못 만났으면 앞쪽이 덮였을 수 있음
            bool partial = _total > Capacity && exhausted;
            return new LongFrameDisk(reads, readBytes, writes, writeBytes, readTop.Start, readTop.End, readTop.Bytes, writeTop.Start, writeTop.End, writeTop.Bytes, priorWrites, priorLongest, partial);
        }
    }
}

/// 게임 이름별 요청 고리. 디스크 요청을 받는 쪽 (트레이스 세션) 이 열고, 긴 프레임을 확정하는 쪽 (플레이 기록) 이 찾아 씁니다.
public sealed class DiskRequestRegistry
{
    private readonly ConcurrentDictionary<string, DiskRequestRing> _rings = new(StringComparer.OrdinalIgnoreCase);

    /// 새 고리를 만들어 같은 게임의 앞 고리를 대신합니다 (트레이스 세션이 열릴 때).
    public DiskRequestRing Open(string game)
    {
        var ring = new DiskRequestRing();
        _rings[game] = ring;
        return ring;
    }

    public DiskRequestRing? TryGet(string game) => _rings.TryGetValue(game, out DiskRequestRing? ring) ? ring : null;

    /// 같은 고리일 때만 뺍니다 (그 사이 새 세션이 연 고리를 지우지 않게).
    public void Remove(string game, DiskRequestRing ring) => _ = _rings.TryRemove(new KeyValuePair<string, DiskRequestRing>(game, ring));
}
