//! 단계 해제 (W277 R3 2.1): 가용 메모리가 하한 아래로 가면 유지 중인 것을 전부 해제하지 않고, 등급이 낮은 뷰부터 묶음으로 해제하며
//! 묶음마다 가용 메모리를 다시 재서 하한 위(히스테리시스 포함)로 돌아오면 멈춥니다. 해제한 양으로 계산하지 않고 재는 값만 봅니다
//! (다른 참조가 남은 페이지는 풀어도 가용 메모리가 늘지 않음). 운영체제를 부르지 않는 순수 코드입니다.

use crate::hold_rules::{memory_decision, MemoryDecision, MemoryReading, ReleaseReason};
use crate::plan::Range;

/// 등급 순으로 해제할 수 있는 유지 중인 뷰의 모음.
pub trait Releasable {
    /// 등급이 가장 낮은 뷰부터 `bytes` 이상이 될 때까지, 뷰는 `max_views` 개까지만 풀고, 푼 매핑 바이트를 돌려줍니다 (`u64::MAX`·`usize::MAX` 면 전부).
    fn release_lowest(&mut self, bytes: u64, max_views: usize) -> u64;
    fn view_count(&self) -> usize;
    fn is_empty(&self) -> bool;
    /// 직전 해제에서 실제로 접근한 파일 범위. 긴급 전부 해제분은 호출자가 버립니다.
    fn take_released_ranges(&mut self) -> Vec<Range>;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StepEnd {
    /// 가용 메모리가 하한 + 히스테리시스 위로 돌아와 멈춤.
    Recovered,
    /// 이번 단계에 해제할 수 있는 묶음 수나 뷰 수를 다 씀: 다음 단계에 이어서 해제함.
    Limited,
    /// 유지 중인 뷰를 모두 해제했는데도 하한 아래.
    Exhausted,
    /// 도중 조회 실패·시스템 알림·커밋 부족이 나와 남은 것을 전부 해제함.
    All(ReleaseReason),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct StepReport {
    /// 단계로 푼 묶음 수와 그 매핑 바이트.
    pub batches: u32,
    pub released_bytes: u64,
    /// 도중에 남은 것을 전부 해제했을 때(`StepEnd::All`) 그 마지막 한 번에 해제한 매핑 바이트 (전부 해제하기 직전까지 유지하고 있던 양).
    pub released_all_bytes: u64,
    /// 단계 해제로 실제로 풀린 범위. 긴급 전부 해제분은 포함하지 않습니다.
    pub released_ranges: Vec<Range>,
    pub end: StepEnd,
}

/// 한 단계의 단계 해제. `first` 는 이 단계에서 이미 잰 값이고, 묶음을 해제할 때마다 `measure` 로 다시 잽니다. 한 단계에 묶음은 `max_batches` 개, 뷰는 `max_views` 개까지만 해제합니다 (긴급 전부 해제는 제외).
pub fn step_release(target: &mut dyn Releasable, first: MemoryReading, measure: &mut dyn FnMut() -> MemoryReading, floor_mib: u64, batch_bytes: u64, max_batches: u32, max_views: usize) -> StepReport {
    let mut report = StepReport { batches: 0, released_bytes: 0, released_all_bytes: 0, released_ranges: Vec::new(), end: StepEnd::Recovered };
    let views_at_start = target.view_count();
    let mut reading = first;
    loop {
        match memory_decision(&reading, floor_mib, true) {
            MemoryDecision::Keep => break,
            MemoryDecision::All(reason) => {
                report.released_all_bytes = target.release_lowest(u64::MAX, usize::MAX);
                let _ = target.take_released_ranges();
                report.end = StepEnd::All(reason);
                break;
            }
            MemoryDecision::Step => {}
        }

        if target.is_empty() {
            report.end = StepEnd::Exhausted;
            break;
        }

        let released_views = views_at_start - target.view_count();
        if report.batches >= max_batches || released_views >= max_views {
            report.end = StepEnd::Limited;
            break;
        }

        report.released_bytes += target.release_lowest(batch_bytes, max_views - released_views);
        report.released_ranges.extend(target.take_released_ranges());
        report.batches += 1;
        reading = measure();
    }

    report
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::{MIB, RELEASE_HYSTERESIS_MIB};

    /// (등급, 바이트) 뷰 목록: 앞이 높은 등급, 뒤가 낮은 등급.
    struct Views(Vec<(u8, u64)>);

    impl Releasable for Views {
        fn release_lowest(&mut self, bytes: u64, max_views: usize) -> u64 {
            let (mut released, mut views) = (0, 0);
            while released < bytes && views < max_views {
                let Some((_, len)) = self.0.pop() else { break };
                released += len;
                views += 1;
            }

            released
        }

        fn view_count(&self) -> usize {
            self.0.len()
        }

        fn is_empty(&self) -> bool {
            self.0.is_empty()
        }

        fn take_released_ranges(&mut self) -> Vec<Range> {
            Vec::new()
        }
    }

    fn reading(available: u64) -> MemoryReading {
        MemoryReading { available_mib: Some(available), commit_headroom_mib: Some(8000), low_memory_signal: false }
    }

    /// 푼 양과 상관없이 정해 둔 값을 차례로 돌려주는 측정.
    fn measures(values: Vec<MemoryReading>) -> impl FnMut() -> MemoryReading {
        let mut it = values.into_iter();
        move || it.next().expect("측정을 더 부르지 않아야 함")
    }

    #[test]
    fn r6_lowest_grades_go_first_and_it_stops_as_soon_as_the_measured_value_is_back_above_the_floor_and_hysteresis() {
        let mut views = Views(vec![(7, 64 * MIB), (7, 64 * MIB), (5, 64 * MIB), (2, 64 * MIB), (0, 64 * MIB)]);
        // 첫 측정은 하한 아래, 한 묶음 뒤에도 아래, 두 묶음 뒤에 하한 + 히스테리시스
        let mut measure = measures(vec![reading(4000), reading(4096 + RELEASE_HYSTERESIS_MIB)]);
        let r = step_release(&mut views, reading(3900), &mut measure, 4096, 64 * MIB, 8, usize::MAX);
        assert_eq!((r.batches, r.released_bytes, r.end), (2, 128 * MIB, StepEnd::Recovered));
        assert_eq!(views.0, [(7, 64 * MIB), (7, 64 * MIB), (5, 64 * MIB)]); // 등급 0 과 2 가 풀리고 높은 등급은 남음
    }

    #[test]
    fn r6_the_released_amount_is_not_trusted_only_the_measured_value_decides_when_to_stop() {
        // 해제해도 가용 메모리가 늘지 않으면(다른 참조가 남은 페이지) 단계의 상한까지 해제하고 다음 단계로 넘김
        let mut views = Views(vec![(1, 64 * MIB); 20]);
        let mut measure = measures(vec![reading(3000); 3]);
        let r = step_release(&mut views, reading(3000), &mut measure, 4096, 64 * MIB, 3, usize::MAX);
        assert_eq!((r.batches, r.end), (3, StepEnd::Limited));
        assert_eq!(views.0.len(), 17);
    }

    #[test]
    fn r6_a_reading_already_above_the_floor_and_hysteresis_releases_nothing() {
        let mut views = Views(vec![(1, 64 * MIB)]);
        let r = step_release(&mut views, reading(9000), &mut measures(vec![]), 4096, 64 * MIB, 8, usize::MAX);
        assert_eq!((r.batches, r.released_bytes, r.end), (0, 0, StepEnd::Recovered));
        assert_eq!(views.0.len(), 1);
    }

    #[test]
    fn r6_when_every_view_is_released_and_memory_is_still_below_the_floor_the_step_ends_exhausted() {
        let mut views = Views(vec![(3, 64 * MIB), (1, 64 * MIB)]);
        let mut measure = measures(vec![reading(100), reading(100)]);
        let r = step_release(&mut views, reading(100), &mut measure, 4096, 64 * MIB, 8, usize::MAX);
        assert_eq!((r.batches, r.end), (2, StepEnd::Exhausted));
        assert!(views.is_empty());
    }

    #[test]
    fn r6_a_failed_measurement_or_a_system_signal_in_the_middle_releases_the_rest_at_once() {
        let mut views = Views(vec![(7, 64 * MIB), (5, 64 * MIB), (1, 64 * MIB)]);
        let mut measure = measures(vec![MemoryReading { available_mib: None, ..reading(0) }]);
        let r = step_release(&mut views, reading(3000), &mut measure, 4096, 64 * MIB, 8, usize::MAX);
        assert_eq!((r.batches, r.released_bytes, r.released_all_bytes, r.end), (1, 64 * MIB, 128 * MIB, StepEnd::All(ReleaseReason::MemoryUnknown)));
        assert!(views.is_empty());

        let mut views = Views(vec![(7, 64 * MIB), (1, 64 * MIB)]);
        let mut measure = measures(vec![MemoryReading { low_memory_signal: true, ..reading(9000) }]);
        let r = step_release(&mut views, reading(3000), &mut measure, 4096, 64 * MIB, 8, usize::MAX);
        assert_eq!(r.end, StepEnd::All(ReleaseReason::SystemLowMemory));
        assert!(views.is_empty());
    }

    #[test]
    fn r6_a_step_frees_at_most_the_view_cap_and_continues_next_second_but_an_emergency_release_has_no_cap() {
        // 4 KiB 짜리 뷰 3,000 개: 64 MiB 묶음 하나가 뷰 수천 개일 수 있어도 한 단계에는 상한까지만 해제함
        let mut views = Views(vec![(1, 4096); 3000]);
        let mut measure = measures(vec![reading(3000); 4]);
        let r = step_release(&mut views, reading(3000), &mut measure, 4096, 64 * MIB, 8, 1024);
        assert_eq!((r.batches, r.end, views.0.len()), (1, StepEnd::Limited, 3000 - 1024));
        // 다음 단계는 남은 것에서 다시 상한만큼
        let r = step_release(&mut views, reading(3000), &mut measures(vec![reading(3000); 4]), 4096, 64 * MIB, 8, 1024);
        assert_eq!((r.end, views.0.len()), (StepEnd::Limited, 3000 - 2048));
        // 도중에 긴급 신호가 나오면 상한 없이 남은 것을 모두 해제함
        let mut measure = measures(vec![MemoryReading { low_memory_signal: true, ..reading(9000) }]);
        let r = step_release(&mut views, reading(3000), &mut measure, 4096, 64 * MIB, 8, 1024);
        assert_eq!(r.end, StepEnd::All(ReleaseReason::SystemLowMemory));
        assert!(views.is_empty());
    }
}
