namespace AsterCache.Core.Trace;

/// ETW 세션이 잃은 이벤트 수 (세션 시작부터의 누계) 를 주기적으로 받아, 수가 늘어난 초마다 그 초의 증가분을 남깁니다.
/// 한 주기에 한 번 부르는 호출 (타이머 스레드) 과 끝난 뒤 읽는 쪽이 달라 잠금으로 보호합니다. 남기는 초는 MaxSeconds 개까지이고, 넘으면 이후 증가분은 합계에만 더합니다.
public sealed class LostSecondTracker
{
    public const int MaxSeconds = 3600;

    private readonly object _gate = new();
    private readonly SortedDictionary<long, long> _bySecond = [];
    private long _lastTotal;
    private long _overflow;

    /// second: 관찰 시작 뒤 초, total: 세션이 지금까지 잃은 이벤트 수 (줄어든 값은 무시).
    public void Note(long second, long total)
    {
        lock (_gate)
        {
            long delta = total - _lastTotal;
            if (delta <= 0)
            {
                return;
            }

            _lastTotal = total;
            if (_bySecond.TryGetValue(second, out long existing))
            {
                _bySecond[second] = existing + delta;
            }
            else if (_bySecond.Count < MaxSeconds)
            {
                _bySecond[second] = delta;
            }
            else
            {
                _overflow += delta;
            }
        }
    }

    /// 유실이 있었던 초와 그 초의 증가분 (복사본).
    public IReadOnlyDictionary<long, long> BySecond
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<long, long>(_bySecond);
            }
        }
    }

    /// 지금까지 알린 누계.
    public long Total
    {
        get
        {
            lock (_gate)
            {
                return _lastTotal;
            }
        }
    }

    /// 초를 담지 못하고 합계에만 더한 증가분.
    public long Overflow
    {
        get
        {
            lock (_gate)
            {
                return _overflow;
            }
        }
    }
}
