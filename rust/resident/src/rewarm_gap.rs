//! 배경 재예열의 최소 간격과 하루 횟수: 예열한 범위가 캐시에 남아 있던 시간이 짧으면 같은 게임을 다시 예열하기까지의 간격을 늘리고, 길면 기본값으로 되돌립니다.
//! 운영체제를 부르지 않는 순수 코드입니다. 값은 게임마다 `state.json` 의 선택 필드(`rewarm`)로 저장되어 서비스를 다시 시작해도 이어집니다 (없으면 기본값).
//! 플레이 직전 예열(런처 실행, 서비스 제어 코드 128)은 이 간격의 영향을 받지 않습니다.

use crate::constants::{BACKGROUND_PREWARMS_PER_DAY, REWARM_GAP_BASE_MIN, REWARM_GAP_MAX_MIN, REWARM_LONG_STAY_MIN, REWARM_SHORT_STAY_MIN};
use serde::{Deserialize, Serialize};

/// FILETIME(100 ns) 한 분의 눈금 수.
const TICKS_PER_MIN: u64 = 600_000_000;

/// 한 게임의 배경 재예열 상태. 모든 필드가 선택 필드이므로 이 값이 없는 옛 `state.json` 은 기본값(간격 60분, 기록 없음)으로 읽습니다.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct RewarmGap {
    /// 다음 배경 재예열까지의 최소 간격(분). 0 이면 기본값(`REWARM_GAP_BASE_MIN`)입니다.
    #[serde(default)]
    pub gap_min: u64,
    /// 마지막으로 예열이 끝까지 간 시각(FILETIME, 0 이면 기록 없음).
    #[serde(default)]
    pub last_prewarm_end_filetime: u64,
    /// 그 예열이 캐시에서 밀려난 것으로 판정된 시각 (0 이면 아직 판정하지 않음).
    #[serde(default)]
    pub evicted_filetime: u64,
    /// 오늘 끝난 배경 예열 횟수 (날이 바뀌면 지움).
    #[serde(default)]
    pub prewarms_today: u32,
}

impl RewarmGap {
    /// 저장할 내용이 없는 기본값인가 (`state.json` 에 쓰지 않는 조건).
    pub fn is_unused(&self) -> bool {
        *self == Self::default()
    }

    /// 지금 적용되는 최소 간격(분).
    pub fn gap_min(&self) -> u64 {
        if self.gap_min == 0 {
            REWARM_GAP_BASE_MIN
        } else {
            self.gap_min.min(REWARM_GAP_MAX_MIN)
        }
    }

    /// 예열이 끝까지 갔을 때. 플레이 직전 예열이면 간격을 기본값으로 되돌리고, 배경 예열이면 오늘 횟수에 셉니다.
    pub fn note_prewarm_end(&mut self, now_filetime: u64, before_play: bool) {
        self.last_prewarm_end_filetime = now_filetime;
        self.evicted_filetime = 0;
        if before_play {
            self.gap_min = 0;
        } else {
            self.prewarms_today = self.prewarms_today.saturating_add(1);
        }
    }

    /// 그 게임을 플레이했거나 그 게임의 런처가 시작됐을 때: 간격을 기본값으로 되돌립니다.
    pub fn note_play(&mut self) {
        self.gap_min = 0;
    }

    /// 마지막 예열이 캐시에서 밀려난 것으로 판정됐을 때. 그 예열에 대한 첫 판정일 때만 남아 있던 시간(분)으로 간격을 바꾸고, 그 시간을 돌려줍니다.
    /// 남아 있던 시간이 60분 미만이면 간격을 두 배로(최대 480분), 120분 이상이면 기본값으로 되돌리고, 그 사이면 그대로 둡니다.
    /// 마지막 예열 기록이 없거나 이미 판정했으면 아무것도 바꾸지 않고 None 입니다.
    pub fn note_evicted(&mut self, now_filetime: u64) -> Option<u64> {
        if self.last_prewarm_end_filetime == 0 || self.evicted_filetime != 0 {
            return None;
        }
        // 시계가 마지막 예열 끝보다 과거로 돌아갔으면 남아 있던 시간을 알 수 없으므로 판정하지 않습니다 (0분으로 확정해 간격을 늘리지 않음).
        let stay_min = now_filetime.checked_sub(self.last_prewarm_end_filetime)? / TICKS_PER_MIN;
        self.evicted_filetime = now_filetime.max(1);
        let gap = self.gap_min();
        if stay_min < REWARM_SHORT_STAY_MIN {
            self.gap_min = gap.saturating_mul(2).min(REWARM_GAP_MAX_MIN);
        } else if stay_min >= REWARM_LONG_STAY_MIN {
            self.gap_min = 0;
        }
        Some(stay_min)
    }

    /// 배경 재예열 요청을 지금 내도 되는가. 마지막 예열이 이번 실행(`run_start_filetime` 이후)에서 끝난 경우에만 그 뒤 최소 간격이 지나야 합니다:
    /// 재부팅 뒤에는 파일 캐시가 비었으므로 이전 실행의 예열 기록으로 막지 않습니다.
    pub fn gap_allows(&self, now_filetime: u64, run_start_filetime: u64) -> bool {
        let end = self.last_prewarm_end_filetime;
        end == 0 || end < run_start_filetime || now_filetime.saturating_sub(end) >= self.gap_min().saturating_mul(TICKS_PER_MIN)
    }

    /// 오늘 할 수 있는 배경 예열(그날의 첫 예열 포함)을 다 썼는가.
    pub fn daily_limit_reached(&self) -> bool {
        self.prewarms_today >= BACKGROUND_PREWARMS_PER_DAY
    }

    /// 날이 바뀜: 오늘 횟수를 지웁니다. 간격과 마지막 예열 기록은 지우지 않습니다.
    pub fn start_new_day(&mut self) {
        self.prewarms_today = 0;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const MIN: u64 = TICKS_PER_MIN;

    fn after_prewarm() -> RewarmGap {
        let mut gap = RewarmGap::default();
        gap.note_prewarm_end(1_000 * MIN, false);
        gap
    }

    #[test]
    fn the_gap_doubles_when_the_ranges_stayed_in_the_cache_under_an_hour_up_to_480_minutes() {
        let mut gap = after_prewarm();
        assert_eq!(gap.gap_min(), 60, "처음은 60분");
        let mut now = 1_000 * MIN;
        let mut seen = Vec::new();
        for _ in 0..5 {
            now += 30 * MIN; // 30분 만에 밀려남
            assert_eq!(gap.note_evicted(now), Some(30));
            seen.push(gap.gap_min());
            gap.note_prewarm_end(now, false);
        }
        assert_eq!(seen, [120, 240, 480, 480, 480], "60 → 120 → 240 → 480 분, 최대 480분");
    }

    #[test]
    fn the_gap_goes_back_to_60_minutes_after_two_hours_and_stays_between_one_and_two_hours() {
        let mut gap = RewarmGap { gap_min: 240, ..RewarmGap::default() };
        gap.note_prewarm_end(0, false);
        gap.last_prewarm_end_filetime = 5 * MIN;
        assert_eq!(gap.note_evicted(5 * MIN + 90 * MIN), Some(90));
        assert_eq!(gap.gap_min(), 240, "60분 이상 120분 미만이면 그대로");
        gap.note_prewarm_end(100 * MIN, false);
        assert_eq!(gap.note_evicted(100 * MIN + 120 * MIN), Some(120));
        assert_eq!(gap.gap_min(), 60, "120분 이상이면 기본값");
        assert_eq!(gap.gap_min, 0, "기본값은 저장하지 않는 0 으로 둠");
    }

    #[test]
    fn an_eviction_counts_once_per_prewarm_and_needs_a_recorded_prewarm() {
        let mut gap = RewarmGap::default();
        assert_eq!(gap.note_evicted(10 * MIN), None, "예열 기록이 없으면 판정하지 않음");
        gap.note_prewarm_end(10 * MIN, false);
        assert_eq!(gap.note_evicted(20 * MIN), Some(10));
        assert_eq!(gap.note_evicted(30 * MIN), None, "같은 예열의 두 번째 판정은 간격을 또 늘리지 않음");
        assert_eq!(gap.gap_min(), 120);
        gap.note_prewarm_end(40 * MIN, false);
        assert_eq!(gap.note_evicted(50 * MIN), Some(10), "새 예열이 끝나면 다시 판정함");
    }

    #[test]
    fn a_clock_set_back_before_the_prewarm_end_does_not_judge_the_stay_as_zero_minutes() {
        let mut gap = after_prewarm();
        assert_eq!(gap.note_evicted(999 * MIN), None, "마지막 예열 끝보다 과거이면 판정하지 않음");
        assert_eq!((gap.gap_min(), gap.evicted_filetime), (60, 0));
        assert_eq!(gap.note_evicted(1_100 * MIN), Some(100), "시계가 돌아오면 그때 판정함");
    }

    #[test]
    fn a_play_a_launcher_start_or_a_before_play_prewarm_resets_the_gap() {
        let mut gap = RewarmGap { gap_min: 480, ..RewarmGap::default() };
        gap.note_play();
        assert_eq!(gap.gap_min(), 60);
        gap.gap_min = 240;
        gap.note_prewarm_end(MIN, true);
        assert_eq!((gap.gap_min(), gap.prewarms_today), (60, 0), "플레이 직전 예열은 간격을 되돌리고 하루 횟수에 세지 않음");
    }

    #[test]
    fn the_gap_blocks_a_request_only_after_a_prewarm_of_this_run() {
        let mut gap = RewarmGap { gap_min: 120, ..RewarmGap::default() };
        gap.note_prewarm_end(500 * MIN, false);
        let run_start = 400 * MIN;
        assert!(!gap.gap_allows(500 * MIN + 119 * MIN, run_start), "120분이 지나기 전에는 막음");
        assert!(gap.gap_allows(500 * MIN + 120 * MIN, run_start));
        assert!(gap.gap_allows(500 * MIN + MIN, 501 * MIN), "이번 실행 이전의 예열 기록은 막지 않음(재부팅 뒤 캐시가 비었음)");
        assert!(RewarmGap::default().gap_allows(0, 0), "기록이 없으면 허용");
    }

    #[test]
    fn at_most_four_background_prewarms_a_day_and_a_new_day_clears_only_the_count() {
        let mut gap = RewarmGap::default();
        for _ in 0..3 {
            gap.note_prewarm_end(MIN, false);
            assert!(!gap.daily_limit_reached());
        }
        gap.note_prewarm_end(2 * MIN, false);
        assert!(gap.daily_limit_reached(), "첫 예열을 포함해 4번이면 그날은 끝");
        gap.note_prewarm_end(3 * MIN, true);
        assert_eq!(gap.prewarms_today, 4, "플레이 직전 예열은 세지 않음");
        gap.start_new_day();
        assert!(!gap.daily_limit_reached());
        assert_eq!(gap.last_prewarm_end_filetime, 3 * MIN, "마지막 예열 기록은 지우지 않음");
    }

    #[test]
    fn the_state_is_saved_only_when_used_and_an_old_file_without_the_field_reads_as_the_default() {
        assert!(RewarmGap::default().is_unused());
        let used = RewarmGap { gap_min: 120, last_prewarm_end_filetime: 7, evicted_filetime: 9, prewarms_today: 2 };
        assert!(!used.is_unused());
        let again: RewarmGap = serde_json::from_str(&serde_json::to_string(&used).unwrap()).unwrap();
        assert_eq!(again, used);
        let partial: RewarmGap = serde_json::from_str(r#"{"gap_min":240}"#).unwrap();
        assert_eq!((partial.gap_min(), partial.last_prewarm_end_filetime, partial.prewarms_today), (240, 0, 0));
        let empty: RewarmGap = serde_json::from_str("{}").unwrap();
        assert!(empty.is_unused() && empty.gap_min() == 60);
    }
}
