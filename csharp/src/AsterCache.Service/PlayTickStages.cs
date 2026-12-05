using System.Diagnostics;
using System.Globalization;

namespace AsterCache.Service;

/// 플레이 기록의 초 단위 표본 한 번이 거치는 단계.
internal enum PlayTickStage
{
    Lookup,
    Decide,
    Sample,
    Record,
}

/// 초 단위 표본 한 번의 단계별 걸린 벽시계 시간 (Stopwatch 로 잰 동기 구간이라 기다린 시간도 들어가며 CPU 시간이 아님) 을 플레이 동안 메모리에만 모읍니다 (게임 중 쓰기 없음). 플레이가 끝날 때 Summary 로 로그 한 줄을 냅니다.
internal sealed class PlayTickStages
{
    private readonly long[] _ticks = new long[Enum.GetValues<PlayTickStage>().Length];
    private int _samples;

    /// since 부터 지금까지를 stage 에 더하고 지금 시각을 돌려줍니다 (다음 단계의 시작 시각으로 이어 씀).
    public long Mark(PlayTickStage stage, long since)
    {
        long now = Stopwatch.GetTimestamp();
        _ticks[(int)stage] += Math.Max(0, now - since);
        return now;
    }

    /// 표본 한 번이 끝났음을 셉니다.
    public void EndSample() => _samples++;

    /// 단계별 벽시계 시간의 합계와 표본당 평균 (ms) 한 줄. 표본이 없으면 null.
    public string? Summary(string game)
    {
        if (_samples == 0)
        {
            return null;
        }

        IEnumerable<string> stages = Enum.GetValues<PlayTickStage>().Select(stage =>
        {
            double total = _ticks[(int)stage] * 1000.0 / Stopwatch.Frequency;
            return string.Create(CultureInfo.InvariantCulture, $"{stage.ToString().ToLowerInvariant()} {total:F1}/{total / _samples:F2}");
        });
        return $"{game}: play record tick stage wall time over {_samples.ToString(CultureInfo.InvariantCulture)} samples (wall-clock ms total/mean per sample, not CPU time): {string.Join(", ", stages)}";
    }
}
