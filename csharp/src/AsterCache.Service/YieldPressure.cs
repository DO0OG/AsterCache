namespace AsterCache.Service;

/// 배경 메모리 양보의 판정 논리: 프로세스·시계 없이 값만으로 결정합니다.
/// 비우기는 가용 메모리 전체에서 게임이 앞으로 가져갈 것으로 보이는 양을 뺀 값이 하한 아래일 때만, 모자라는 만큼만 합니다. 캐시 재사용량 = 우선순위 5~7 재사용 누계의 증가분.
public static class YieldPressure
{
    /// 비운 뒤에도 남아 있어야 하는 가용 메모리의 하한 (게임이 가져간 뒤 기준).
    public static long TargetHeadroomBytes(long physicalBytes) => Math.Max(BackgroundYield.HeadroomFloorBytes, physicalBytes / 4);

    /// 하한 + 게임이 앞으로 가져갈 양 - 지금 가용 메모리: 이만큼을 비워 만들어야 합니다 (0 이면 모자라지 않음).
    public static long ShortfallBytes(long availableBytes, long gameBytesLeft, long floorBytes) => Math.Max(0, floorBytes + gameBytesLeft - availableBytes);

    /// 마지막 비우기 뒤 every (기본 RetrimEvery) 가 지났고 그사이 캐시가 충분히 재사용됐을 때만. 증가분을 모르면 (조회 실패·기준점 없음) 비우지 않습니다.
    public static bool ShouldRetrim(TimeSpan sinceLastTrim, long? cacheRepurposedBytes, TimeSpan? every = null) =>
        sinceLastTrim >= (every ?? BackgroundYield.RetrimEvery) && cacheRepurposedBytes >= BackgroundYield.RetrimCacheBytes;

    /// 세션 시작 (Begin) 뒤 지난 시간으로 본 다시 비우기 사이의 최소 간격: 처음 EarlyRetrimWindow 동안은 EarlyRetrimEvery, 그 뒤는 RetrimEvery.
    public static TimeSpan RetrimInterval(TimeSpan sinceBegin) => sinceBegin < BackgroundYield.EarlyRetrimWindow ? BackgroundYield.EarlyRetrimEvery : BackgroundYield.RetrimEvery;

    /// 비운 직후보다 RetrimGrowthFactor 배 이상이고 RetrimGrowthMinBytes 이상 늘었을 때만 같은 프로세스를 다시 비웁니다.
    public static bool GrewMarkedly(long current, long afterTrim) =>
        current >= afterTrim * BackgroundYield.RetrimGrowthFactor && current - afterTrim >= BackgroundYield.RetrimGrowthMinBytes;

    /// 비운 직후 이후 늘어난 양 (regained) 이 그 대상 회수량의 절반 이상이면 실제로 쓰는 프로세스라 다시 비우지 않습니다 (회수량이 0 이면 판정하지 않음).
    public static bool RegainedHalf(long regainedBytes, long reclaimedBytes) => reclaimedBytes > 0 && regainedBytes * 2 >= reclaimedBytes;
}
