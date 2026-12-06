using AsterCache.Core.Settings;

namespace AsterCache.Service;

/// 시작 스트림의 메모리 멈춤 조건을 판정하는 순수 규칙입니다.
internal static class StageStreamRule
{
    private const long Mib = 1L << 20;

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
