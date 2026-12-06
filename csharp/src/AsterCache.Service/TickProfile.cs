using System.Diagnostics;
using AsterCache.Core.Logging;

namespace AsterCache.Service;

/// 주기 하나의 단계별 경과 시간. 주기 전체가 문턱을 넘을 때만 한 줄 (단계 이름과 ms) 을 남기고, 같은 주기 종류의 줄은 최소 간격 안에는 다시 남기지 않아 평소에는 로그가 늘지 않습니다.
/// 한 주기는 한 스레드가 순서대로 처리하지만 서비스 시작 때의 종료 점검처럼 주기 밖의 호출이 Mark 를 부를 수 있어 잠급니다 (잠금은 주기 하나에 열 번 안팎). Begin 하지 않은 동안의 Mark 는 무시합니다.
internal sealed class TickProfile(ILog log, string name, Func<long>? clock = null, TimeSpan? threshold = null, TimeSpan? minInterval = null)
{
    private readonly Func<long> _clock = clock ?? Stopwatch.GetTimestamp;
    private readonly TimeSpan _threshold = threshold ?? TimeSpan.FromMilliseconds(100);
    private readonly TimeSpan _minInterval = minInterval ?? TimeSpan.FromMinutes(10);
    private readonly List<(string Stage, long Ticks)> _stages = new(32); // 평소 주기에서 배열을 늘리지 않게 미리 확보 (한 주기의 단계는 열 개 안팎)
    private long _begin;
    private long _mark;
    private long? _lastLogged;
    private readonly object _lock = new();
    private bool _active;

    public void Begin()
    {
        lock (_lock)
        {
            _stages.Clear();
            _begin = _mark = _clock();
            _active = true;
        }
    }

    /// 지금까지 (직전 Mark 또는 Begin 뒤) 의 시간을 stage 로 기록합니다.
    public void Mark(string stage)
    {
        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            long now = _clock();
            _stages.Add((stage, now - _mark));
            _mark = now;
        }
    }

    public void End()
    {
        string line;
        lock (_lock)
        {
            if (!_active)
            {
                return;
            }

            _active = false;
            long now = _clock();
            TimeSpan total = Elapsed(_begin, now);
            if (total <= _threshold || (_lastLogged is { } last && Elapsed(last, now) < _minInterval))
            {
                return;
            }

            _lastLogged = now;
            line = $"{name} took {total.TotalMilliseconds:F0} ms: {string.Join(", ", _stages.Select(s => (s.Stage, Ms: Elapsed(0, s.Ticks).TotalMilliseconds)).Where(s => s.Ms >= 1).Select(s => $"{s.Stage} {s.Ms:F0} ms"))}";
        }

        try
        {
            log.Info(line);
        }
        catch (Exception)
        {
            // 진단 줄을 못 남겨도 주기 본체와 재적용 루프는 영향받지 않아야 함 (로그 출력 예외를 삼킴)
        }
    }

    private static TimeSpan Elapsed(long from, long to) => Stopwatch.GetElapsedTime(from, to);
}
