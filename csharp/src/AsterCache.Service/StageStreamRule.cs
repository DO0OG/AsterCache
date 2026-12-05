using AsterCache.Core.Settings;

namespace AsterCache.Service;

/// 시작 스트림의 우선순위 전환과 메모리 멈춤 조건을 판정하는 순수 규칙입니다.
internal static class StageStreamRule
{
    public static readonly TimeSpan QuietToRaise = TimeSpan.FromSeconds(5);
    private const long Mib = 1L << 20;

    public static bool WantLow(long gameReadDeltaBytes, double seconds) => seconds > 0 && gameReadDeltaBytes / seconds >= DiskActivity.BusyBytesPerSecond;

    /// 스트림은 낮음으로 시작해, 게임 읽기가 QuietToRaise 동안 조용했을 때만 보통으로 올리고 다시 바빠지면 바로 낮춥니다.
    /// busy 는 WantLow 결과, quietSince 는 조용해지기 시작한 시각(바쁘면 null). 호출한 쪽이 돌려준 QuietSince 를 다음 호출에 넘깁니다.
    public static (bool Low, DateTimeOffset? QuietSince) NextPriority(bool low, DateTimeOffset? quietSince, bool busy, DateTimeOffset now)
    {
        if (busy)
        {
            return (true, null);
        }

        DateTimeOffset since = quietSince ?? now;
        return (low && now - since < QuietToRaise, since);
    }

    public static bool MemoryStop(long availableMib, long reserveMib, long nextBytes)
    {
        if (nextBytes <= 0)
        {
            return false;
        }

        if (availableMib < reserveMib)
        {
            return true;
        }

        long remainingMib = availableMib - reserveMib;
        return remainingMib <= long.MaxValue / Mib && remainingMib * Mib < nextBytes;
    }

    public static long ReserveMib(GameSettings game) => Math.Max(game.Prewarm.MinFreeRamMib, Prewarmer.GapFillReserveMib);
}
