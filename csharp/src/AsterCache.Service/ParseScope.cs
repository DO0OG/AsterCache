using AsterCache.Core.Trace;

namespace AsterCache.Service;

/// 한 게임의 예산 추정 (목록 크기, 관찰량) 을 계산하는 동안만 쓰는 임시 보관함: 같은 추적 파일을 추정마다 다시 해석하지 않고 한 번만 해석합니다.
/// 키는 호출 쪽이 입력 파일의 길이·수정 시각을 넣어 만들므로 범위 안에서 파일이 바뀌면 낡은 행을 쓰지 않습니다 (키는 범위 안일 때만 만듦).
/// 가장 바깥 범위가 닫히면 비워지므로 해석한 행을 주기 사이에 붙잡지 않습니다 (안쪽 범위는 바깥 보관함을 같이 씀). 같은 스레드에서만 보이고, 돌려주는 목록은 호출마다 사본입니다 (호출 쪽이 목록을 고쳐도 다른 호출에 섞이지 않음).
internal sealed class ParseScope : IDisposable
{
    [ThreadStatic]
    private static ParseScope? _current;

    private readonly ParseScope? _outer = _current;
    private readonly Dictionary<string, List<TraceEvent>> _ranges;
    private readonly Dictionary<string, (List<TraceEvent> Rows, int WarmOnlyStart)> _loaded;
    private bool _disposed;

    private ParseScope()
    {
        _ranges = _outer?._ranges ?? new(StringComparer.OrdinalIgnoreCase);
        _loaded = _outer?._loaded ?? new(StringComparer.OrdinalIgnoreCase);
        _current = this;
    }

    public static ParseScope Begin() => new();

    /// 열린 범위가 있는가.
    public static bool Active => _current is not null;

    /// 범위 안이면 key 의 행을 한 번만 compute 로 풀고 사본을 돌려주고, 범위 밖이면 늘 compute 를 부릅니다. compute 가 던지면 저장하지 않습니다.
    public static List<TraceEvent> Ranges(Func<string> key, Func<List<TraceEvent>> compute)
    {
        if (_current is not { } scope)
        {
            return compute();
        }

        string k = key();
        if (!scope._ranges.TryGetValue(k, out List<TraceEvent>? rows))
        {
            scope._ranges[k] = rows = compute();
        }

        return [.. rows];
    }

    /// Ranges 와 같되 파일을 푼 뒤 출처 복원까지 마친 예열 행 (LoadRows 의 결과와 예열 전용 행의 시작 위치) 입니다.
    public static (List<TraceEvent> Rows, int WarmOnlyStart) Loaded(Func<string> key, Func<(List<TraceEvent> Rows, int WarmOnlyStart)> compute)
    {
        if (_current is not { } scope)
        {
            return compute();
        }

        string k = key();
        if (!scope._loaded.TryGetValue(k, out (List<TraceEvent> Rows, int WarmOnlyStart) hit))
        {
            scope._loaded[k] = hit = compute();
        }

        return ([.. hit.Rows], hit.WarmOnlyStart);
    }

    /// 두 번 불러도 안전합니다 (읽기 전에 미리 닫고 using 이 다시 닫는 경우).
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _current = _outer;
        if (_outer is null)
        {
            _ranges.Clear();
            _loaded.Clear();
        }
    }
}
