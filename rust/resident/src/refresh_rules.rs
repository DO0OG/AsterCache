//! 새로 고침(R-4)의 시점 규칙. R1 기본값은 꺼짐(`REFRESH_ENABLED`)이고, 측정 명령이 효과를 재어 켤지 정합니다. 순수 코드입니다.

use crate::constants::{MISS_RATIO_LIMIT, REFRESH_MAX_INTERVAL_MS, REFRESH_MIN_INTERVAL_MS, REFRESH_REPURPOSE_RATIO};

/// 메모리 목록 조회에서 읽은 값 (`SystemMemoryListInformation`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct MemoryLists {
    /// 우선순위 5~7 대기 목록의 재사용 누계 바이트.
    pub repurposed_bytes: u64,
    /// 우선순위 5~7 대기 목록의 크기 바이트 (A).
    pub cache_standby_bytes: u64,
}

/// 지난 새로 고침을 끝낸 때의 기준.
#[derive(Debug, Clone, Copy)]
pub struct RefreshMark {
    pub at_ms: u64,
    pub repurposed_bytes: u64,
}

/// 새로 고칠 때인가: 가장 짧은 간격 60초가 지났고, 재사용 증가분 R 이 그때 대기 양 A 의 0.2 배에 닿았거나 30분이 지남.
/// 메모리 목록을 읽지 못하면(`None`) 30분 시간 기준만 씁니다.
pub fn refresh_due(mark: &RefreshMark, now_ms: u64, lists: Option<MemoryLists>) -> bool {
    let since = now_ms.saturating_sub(mark.at_ms);
    if since < REFRESH_MIN_INTERVAL_MS {
        return false;
    }

    if since >= REFRESH_MAX_INTERVAL_MS {
        return true;
    }

    lists.is_some_and(|l| {
        let grown = l.repurposed_bytes.saturating_sub(mark.repurposed_bytes);
        l.cache_standby_bytes > 0 && grown as f64 >= REFRESH_REPURPOSE_RATIO * l.cache_standby_bytes as f64
    })
}

/// 묶음 하나를 만지는 동안 빠진 것으로 어림한 바이트가 묶음의 10% 를 넘으면 새로 고침을 멈추고 올리기로 넘깁니다.
pub fn bundle_missing_exceeds_limit(estimated_read_bytes: u64, bundle_bytes: u64) -> bool {
    bundle_bytes > 0 && estimated_read_bytes as f64 / bundle_bytes as f64 > MISS_RATIO_LIMIT
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;

    const MIN: u64 = 60_000;

    fn mark() -> RefreshMark {
        RefreshMark { at_ms: 0, repurposed_bytes: 1000 * MIB }
    }

    fn lists(repurposed_mib: u64, standby_mib: u64) -> Option<MemoryLists> {
        Some(MemoryLists { repurposed_bytes: repurposed_mib * MIB, cache_standby_bytes: standby_mib * MIB })
    }

    #[test]
    fn r4_never_sooner_than_60_seconds() {
        assert!(!refresh_due(&mark(), 59_999, lists(9000, 1000)));
        assert!(refresh_due(&mark(), MIN, lists(9000, 1000)));
    }

    #[test]
    fn r4_due_when_repurposed_growth_reaches_0_2_of_the_standby_amount() {
        // A = 1000 MiB, 기준 1000 MiB: 증가분 200 MiB 가 문턱
        assert!(!refresh_due(&mark(), 2 * MIN, lists(1199, 1000)));
        assert!(refresh_due(&mark(), 2 * MIN, lists(1200, 1000)));
    }

    #[test]
    fn r4_due_after_30_minutes_even_without_growth_or_without_the_memory_lists() {
        assert!(!refresh_due(&mark(), 30 * MIN - 1, lists(1000, 1000)));
        assert!(refresh_due(&mark(), 30 * MIN, lists(1000, 1000)));
        assert!(refresh_due(&mark(), 30 * MIN, None));
        assert!(!refresh_due(&mark(), 29 * MIN, None));
    }

    #[test]
    fn r4_a_counter_that_went_backwards_is_not_growth() {
        assert!(!refresh_due(&mark(), 2 * MIN, lists(10, 1000)));
        assert!(!refresh_due(&mark(), 2 * MIN, lists(5000, 0)));
    }

    #[test]
    fn r4_a_bundle_with_over_10_percent_missing_stops_the_refresh() {
        assert!(!bundle_missing_exceeds_limit(0, MIB));
        assert!(!bundle_missing_exceeds_limit(MIB / 10, MIB));
        assert!(bundle_missing_exceeds_limit(MIB / 10 + 1, MIB));
        assert!(bundle_missing_exceeds_limit(64 * 1024 * 2, MIB)); // 64 KiB 읽기 두 번 = 12.5%
        assert!(!bundle_missing_exceeds_limit(1, 0));
    }
}
