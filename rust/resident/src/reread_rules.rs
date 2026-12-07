//! R4 회차 판정과 후보 범위 고르기. 운영체제 호출은 `os::reread` 에 둡니다.

use crate::constants::{REREAD_ALPHA, REREAD_BETA_DENOMINATOR, REREAD_BETA_NUMERATOR, REREAD_MAX_IDLE_MS, REREAD_MIN_ROUND_GAP_MS, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_MAX_OPENS};
use crate::plan::Range;
use std::collections::HashSet;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct StandbySample {
    pub at_ms: u64,
    pub standby_pages: u64,
    pub repurposed_pages: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CandidateCohort {
    FirstLoad,
    Released,
    Match,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RereadCandidate {
    pub range: Range,
    pub cohort: CandidateCohort,
    /// 직전 회차가 상한에 닿아 남긴 구간은 다음 회차에서 먼저 잇습니다.
    pub resume: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RoundDecision {
    /// 첫 표본, 조회 실패 또는 누계 역행. 현재 표본부터 다시 기준을 잡습니다.
    Reset(Option<StandbySample>),
    /// 회차 최소 간격이 아직 지나지 않았습니다.
    WaitMinGap,
    /// 회차 최소 간격은 지났지만 문턱까지 재사용이 늘지 않았고 마지막 발행 뒤 `REREAD_MAX_IDLE_MS` 도 지나지 않았습니다.
    WaitThreshold,
    /// 메모리 압박이라 발행하지 않고 현재 표본부터 다시 셉니다.
    SkipPressure(StandbySample),
    /// 지킬 범위가 없어 발행하지 않고 현재 표본부터 다시 셉니다.
    SkipNoRange(StandbySample),
    Issue {
        ranges: Vec<Range>,
        deferred: Vec<Range>,
        s0_bytes: u64,
        reused_bytes: u64,
        /// 재사용 문턱이 아니라 마지막 발행 뒤 경과 시간으로 발행했는가.
        by_time: bool,
    },
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RangeSelection {
    pub ranges: Vec<Range>,
    /// 회차 파일·바이트 상한 때문에 다음 회차로 넘길 구간.
    pub deferred: Vec<Range>,
}

pub fn decide_round(previous: Option<StandbySample>, current: Option<StandbySample>, candidates: &[RereadCandidate], first_long_load_ended: bool, pressure: bool, last_issue_ms: u64) -> RoundDecision {
    let Some(current) = current else { return RoundDecision::Reset(None) };
    let Some(previous) = previous else { return RoundDecision::Reset(Some(current)) };
    if current.repurposed_pages < previous.repurposed_pages || current.standby_pages == 0 {
        return RoundDecision::Reset(Some(current));
    }
    if pressure {
        return RoundDecision::SkipPressure(current);
    }

    let s0_bytes = previous.standby_pages.saturating_mul(4096);
    let selection = choose_ranges_with_deferred(candidates, current.standby_pages.saturating_mul(4096), first_long_load_ended, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_MAX_OPENS);
    let RangeSelection { ranges, deferred } = selection;
    let keep_bytes: u64 = ranges.iter().map(|r| r.length).sum();
    if keep_bytes == 0 {
        return RoundDecision::SkipNoRange(current);
    }
    if current.at_ms.saturating_sub(previous.at_ms) < REREAD_MIN_ROUND_GAP_MS {
        return RoundDecision::WaitMinGap;
    }

    let required_bytes = s0_bytes.saturating_sub(keep_bytes);
    let reused_bytes = current.repurposed_pages.saturating_sub(previous.repurposed_pages).saturating_mul(4096);
    if reused_bytes as f64 >= REREAD_ALPHA * required_bytes as f64 {
        RoundDecision::Issue { ranges, deferred, s0_bytes, reused_bytes, by_time: false }
    } else if current.at_ms.saturating_sub(last_issue_ms) >= REREAD_MAX_IDLE_MS {
        RoundDecision::Issue { ranges, deferred, s0_bytes, reused_bytes, by_time: true }
    } else {
        RoundDecision::WaitThreshold
    }
}

/// 낮은 등급부터 잘라낼 때의 역순이 되도록 높은 등급과 보호 우선순위를 먼저 고릅니다.
pub fn choose_ranges(candidates: &[RereadCandidate], standby_bytes: u64, first_long_load_ended: bool, round_bytes: u64, max_files: usize) -> Vec<Range> {
    choose_ranges_with_deferred(candidates, standby_bytes, first_long_load_ended, round_bytes, max_files).ranges
}

pub fn choose_ranges_with_deferred(candidates: &[RereadCandidate], standby_bytes: u64, first_long_load_ended: bool, round_bytes: u64, max_files: usize) -> RangeSelection {
    let beta_bytes = standby_bytes.saturating_mul(REREAD_BETA_NUMERATOR) / REREAD_BETA_DENOMINATOR;
    let mut ordered = candidates.to_vec();
    ordered.sort_by_key(|c| {
        let cohort = match (first_long_load_ended, c.cohort) {
            (false, CandidateCohort::FirstLoad | CandidateCohort::Released) | (true, CandidateCohort::Match) => 0,
            (false, CandidateCohort::Match) | (true, CandidateCohort::FirstLoad | CandidateCohort::Released) => 1,
        };
        (!c.resume, cohort, std::cmp::Reverse(c.range.grade), c.range.file, c.range.offset)
    });

    let byte_limit = beta_bytes.min(round_bytes);
    let (mut picked, mut deferred, mut total, mut files) = (Vec::new(), Vec::new(), 0u64, HashSet::new());
    for (index, candidate) in ordered.iter().enumerate() {
        if total >= byte_limit {
            if beta_bytes >= round_bytes {
                deferred.extend(ordered[index..].iter().map(|candidate| candidate.range));
            }
            break;
        }
        let new_file = !files.contains(&candidate.range.file);
        if new_file && files.len() >= max_files {
            deferred.push(candidate.range);
            continue;
        }
        let length = candidate.range.length.min(byte_limit - total);
        if length == 0 {
            continue;
        }
        files.insert(candidate.range.file);
        picked.push(Range { length, ..candidate.range });
        total += length;
        if length < candidate.range.length && beta_bytes >= round_bytes {
            deferred.push(Range { offset: candidate.range.offset.saturating_add(length), length: candidate.range.length - length, ..candidate.range });
        }
    }
    RangeSelection { ranges: picked, deferred }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::{CACHE_HIT_MAX_MS, MIB, REREAD_PLAY_REQUEST_CAP_BYTES, REREAD_SAMPLE_EVERY_MS, REREAD_SYNC_MISS_MS};

    fn sample(at_ms: u64, standby_pages: u64, repurposed_pages: u64) -> StandbySample {
        StandbySample { at_ms, standby_pages, repurposed_pages }
    }

    fn candidate(file: usize, offset: u64, length: u64, grade: u8, cohort: CandidateCohort) -> RereadCandidate {
        RereadCandidate { range: Range { file, offset, length, grade }, cohort, resume: false }
    }

    #[test]
    fn reread_threshold_is_checked_at_the_exact_boundary() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        // S0=3 MiB, K=1 MiB, so alpha*(S0-K)=0.5 MiB at alpha=0.25.
        let before = decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 768, 127)), &ranges, false, false, 0);
        let at = decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 768, 128)), &ranges, false, false, 0);
        assert_eq!(before, RoundDecision::WaitThreshold);
        assert!(matches!(at, RoundDecision::Issue { .. }));
        assert_eq!(REREAD_SAMPLE_EVERY_MS, 500);
        assert_eq!(REREAD_ALPHA, 0.25);
        assert_eq!(REREAD_SYNC_MISS_MS, CACHE_HIT_MAX_MS);
    }

    #[test]
    fn a_round_does_not_issue_before_the_two_second_minimum_gap() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(sample(0, 768, 0)), Some(sample(1999, 768, 128)), &ranges, false, false, 0), RoundDecision::WaitMinGap);
        assert!(matches!(decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 768, 128)), &ranges, false, false, 0), RoundDecision::Issue { .. }));
    }

    #[test]
    fn a_round_is_issued_by_time_even_without_reuse_but_not_before_and_not_under_pressure() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        let baseline = sample(0, 768, 0);
        // 재사용량이 0 이어도 마지막 발행 뒤 30초가 지나면 발행함
        assert!(matches!(decide_round(Some(baseline), Some(sample(30_000, 768, 0)), &ranges, false, false, 0), RoundDecision::Issue { by_time: true, .. }));
        // 30초 전에는 문턱 미달이면 기다림
        assert_eq!(decide_round(Some(baseline), Some(sample(29_999, 768, 0)), &ranges, false, false, 0), RoundDecision::WaitThreshold);
        // 기준은 마지막 발행 시각임
        assert_eq!(decide_round(Some(baseline), Some(sample(40_000, 768, 0)), &ranges, false, false, 20_000), RoundDecision::WaitThreshold);
        // 압박이면 30초가 지나도 건너뜀
        assert_eq!(decide_round(Some(baseline), Some(sample(60_000, 768, 0)), &ranges, false, true, 0), RoundDecision::SkipPressure(sample(60_000, 768, 0)));
    }

    #[test]
    fn counter_reverse_and_query_failure_reset_the_sample_baseline() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(sample(0, 768, 100)), Some(sample(1000, 768, 99)), &ranges, false, false, 0), RoundDecision::Reset(Some(sample(1000, 768, 99))));
        assert_eq!(decide_round(Some(sample(0, 768, 100)), None, &ranges, false, false, 0), RoundDecision::Reset(None));
    }

    #[test]
    fn zero_candidates_pressure_and_zero_standby_never_issue() {
        let baseline = sample(0, 768, 0);
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 500)), &[], false, false, 0), RoundDecision::SkipNoRange(sample(2000, 768, 500)));
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 500)), &ranges, false, true, 0), RoundDecision::SkipPressure(sample(2000, 768, 500)));
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 0, 500)), &ranges, false, false, 0), RoundDecision::Reset(Some(sample(2000, 0, 500))));
        assert_eq!(REREAD_PLAY_REQUEST_CAP_BYTES, 16 * MIB);
    }

    #[test]
    fn candidate_order_changes_after_first_long_load_and_grades_break_ties() {
        let candidates = [candidate(2, 0, MIB, 4, CandidateCohort::Match), candidate(1, 0, MIB, 7, CandidateCohort::FirstLoad), candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(choose_ranges(&candidates, 9 * MIB, false, 9 * MIB, 10).iter().map(|r| r.file).collect::<Vec<_>>(), [0, 1, 2]);
        assert_eq!(choose_ranges(&candidates, 9 * MIB, true, 9 * MIB, 10).iter().map(|r| r.file).collect::<Vec<_>>(), [2, 0, 1]);
    }

    #[test]
    fn candidate_selection_applies_beta_round_byte_and_open_limits() {
        let candidates = [candidate(0, 0, 4 * MIB, 7, CandidateCohort::FirstLoad), candidate(1, 0, 4 * MIB, 6, CandidateCohort::FirstLoad), candidate(2, 0, 4 * MIB, 5, CandidateCohort::FirstLoad)];
        let selected = choose_ranges(&candidates, 6 * MIB, false, 3 * MIB, 2);
        assert_eq!(selected.iter().map(|r| r.length).sum::<u64>(), 2 * MIB);
        assert_eq!(selected.len(), 1); // beta=2 MiB 이므로 beta 한도가 먼저 적용
        let limited = choose_ranges(&candidates, 30 * MIB, false, MIB, 2);
        assert_eq!(limited.iter().map(|r| r.length).sum::<u64>(), MIB);
    }

    #[test]
    fn ranges_left_by_a_round_cap_resume_before_new_high_grade_candidates() {
        let candidates =
            [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad), RereadCandidate { range: Range { file: 1, offset: 0, length: MIB, grade: 1 }, cohort: CandidateCohort::Match, resume: true }];
        assert_eq!(choose_ranges(&candidates, 6 * MIB, false, MIB, 1), [Range { file: 1, offset: 0, length: MIB, grade: 1 }]);
    }

    #[test]
    fn decision_uses_s0_for_reuse_threshold_and_current_standby_for_beta() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        let decision = decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 48, 190)), &ranges, false, false, 0);
        let RoundDecision::Issue { ranges, s0_bytes, reused_bytes, .. } = decision else { panic!("the reuse threshold should be reached") };
        assert_eq!(s0_bytes, 3 * MIB);
        assert_eq!(reused_bytes, 760 * 1024);
        assert_eq!(ranges.iter().map(|range| range.length).sum::<u64>(), 64 * 1024, "beta uses the current 192 KiB standby sample");
    }

    #[test]
    fn ranges_beyond_the_round_open_limit_are_deferred_for_the_next_round() {
        let candidates: Vec<_> = (0..REREAD_ROUND_MAX_OPENS + 2).map(|file| candidate(file, 0, 64 * 1024, 7, CandidateCohort::FirstLoad)).collect();
        let selection = choose_ranges_with_deferred(&candidates, 60 * MIB, false, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_MAX_OPENS);
        assert_eq!(selection.ranges.len(), REREAD_ROUND_MAX_OPENS);
        assert_eq!(selection.deferred.iter().map(|range| range.file).collect::<Vec<_>>(), [REREAD_ROUND_MAX_OPENS, REREAD_ROUND_MAX_OPENS + 1]);
    }
}
