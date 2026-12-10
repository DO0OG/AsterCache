//! 배경 재예열을 다시 허용하는 조건과 하루 횟수. 같은 게임의 배경 예열은 마지막 완료 뒤 아래 셋 가운데 하나가 생길 때만 다시 허용합니다.
//! (가) 서비스 시작 뒤 아직 예열이 완료된 적 없음(재부팅으로 파일 캐시가 비었음), (나) 계획의 범위 목록이 바뀜, (다) 마지막 완료 뒤 어떤 게임이든 플레이가 끝남(플레이로 캐시가 밀려났을 수 있음).
//! 운영체제를 부르지 않는 순수 코드입니다. 값은 게임마다 `state.json` 의 선택 필드(`rewarm`)로 저장되어 서비스를 다시 시작해도 이어집니다 (없으면 기본값).
//! 플레이 직전 예열(런처 실행, 서비스 제어 코드 128)은 이 조건과 하루 횟수의 영향을 받지 않지만, 완료되면 마지막 완료 시각은 같이 갱신합니다.

use crate::constants::BACKGROUND_PREWARMS_PER_DAY;
use serde::{Deserialize, Serialize};

/// 한 게임의 배경 재예열 상태. 모든 필드가 선택 필드이므로 이 값이 없는 옛 `state.json` 은 기본값(기록 없음)으로 읽습니다.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct RewarmGap {
    /// 마지막으로 예열이 끝까지 간(완료) 시각 (FILETIME, 0 이면 기록 없음). 도중에 멈춘 예열은 기록하지 않습니다.
    #[serde(default)]
    pub last_prewarm_end_filetime: u64,
    /// 그 예열을 완료했을 때의 범위 목록 지문.
    #[serde(default)]
    pub set_fingerprint: u64,
    /// 오늘 끝난 배경 예열 횟수 (날이 바뀌면 지움).
    #[serde(default)]
    pub prewarms_today: u32,
}

impl RewarmGap {
    /// 저장할 내용이 없는 기본값인가 (`state.json` 에 쓰지 않는 조건).
    pub fn is_unused(&self) -> bool {
        *self == Self::default()
    }

    /// 예열이 끝까지 갔을 때. 마지막 완료 시각과 범위 목록 지문을 적고, 배경 예열이면 오늘 횟수에 셉니다.
    pub fn note_prewarm_end(&mut self, now_filetime: u64, set_fingerprint: u64, before_play: bool) {
        self.last_prewarm_end_filetime = now_filetime;
        self.set_fingerprint = set_fingerprint;
        if !before_play {
            self.prewarms_today = self.prewarms_today.saturating_add(1);
        }
    }

    /// 완료하지 못하고 끝난 배경 예열 요청: 오늘 횟수에만 세고 마지막 완료 기록은 바꾸지 않습니다.
    pub fn note_unfinished_attempt(&mut self) {
        self.prewarms_today = self.prewarms_today.saturating_add(1);
    }

    /// 배경 재예열 요청을 지금 내도 되는가. 완료한 적이 없거나, 이번 실행(`run_start_filetime`) 이전의 완료이거나, 범위 목록이 바뀌었거나,
    /// 마지막 완료 뒤 그 게임의 플레이가 끝났으면(`last_play_end_filetime`, 다른 게임의 것은 넘기지 않음) 허용합니다.
    pub fn may_prewarm_again(&self, run_start_filetime: u64, last_play_end_filetime: u64, current_set_fingerprint: u64) -> bool {
        let end = self.last_prewarm_end_filetime;
        end == 0 || end < run_start_filetime || self.set_fingerprint != current_set_fingerprint || last_play_end_filetime > end
    }

    /// 오늘 할 수 있는 배경 예열(그날의 첫 예열 포함)을 다 썼는가.
    pub fn daily_limit_reached(&self) -> bool {
        self.prewarms_today >= BACKGROUND_PREWARMS_PER_DAY
    }

    /// 날이 바뀜: 오늘 횟수를 지웁니다. 마지막 완료 기록은 지우지 않습니다.
    pub fn start_new_day(&mut self) {
        self.prewarms_today = 0;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_background_prewarm_is_allowed_again_only_after_a_new_run_a_new_range_list_or_a_play() {
        let mut gap = RewarmGap::default();
        assert!(gap.may_prewarm_again(0, 0, 7), "기록이 없으면 허용");
        gap.note_prewarm_end(500, 7, false);
        assert!(!gap.may_prewarm_again(400, 0, 7), "이번 실행에서 완료했고 목록·플레이 변화가 없으면 막음");
        assert!(!gap.may_prewarm_again(400, 500, 7), "완료와 같은 시각의 플레이 끝은 그 뒤가 아님");
        assert!(gap.may_prewarm_again(501, 0, 7), "이번 실행 이전의 완료는 막지 않음(재부팅 뒤 캐시가 비었음)");
        assert!(gap.may_prewarm_again(400, 0, 8), "범위 목록이 바뀌면 허용");
        assert!(gap.may_prewarm_again(400, 501, 7), "마지막 완료 뒤 플레이가 끝났으면 허용");
    }

    #[test]
    fn an_unfinished_attempt_counts_for_the_day_but_does_not_record_a_completed_prewarm() {
        let mut gap = RewarmGap::default();
        gap.note_unfinished_attempt();
        assert_eq!((gap.prewarms_today, gap.last_prewarm_end_filetime), (1, 0));
        assert!(gap.may_prewarm_again(0, 0, 1), "완료한 적이 없으므로 허용");
    }

    #[test]
    fn at_most_four_background_prewarms_a_day_and_a_new_day_clears_only_the_count() {
        let mut gap = RewarmGap::default();
        for _ in 0..3 {
            gap.note_prewarm_end(1, 0, false);
            assert!(!gap.daily_limit_reached());
        }
        gap.note_prewarm_end(2, 0, false);
        assert!(gap.daily_limit_reached(), "첫 예열을 포함해 4번이면 그날은 끝");
        gap.note_prewarm_end(3, 0, true);
        assert_eq!(gap.prewarms_today, 4, "플레이 직전 예열은 세지 않음");
        gap.start_new_day();
        assert!(!gap.daily_limit_reached());
        assert_eq!(gap.last_prewarm_end_filetime, 3, "마지막 완료 기록은 지우지 않음");
    }

    #[test]
    fn the_state_is_saved_only_when_used_and_an_old_file_with_other_fields_reads_without_error() {
        assert!(RewarmGap::default().is_unused());
        let used = RewarmGap { last_prewarm_end_filetime: 7, set_fingerprint: 9, prewarms_today: 2 };
        assert!(!used.is_unused());
        let again: RewarmGap = serde_json::from_str(&serde_json::to_string(&used).unwrap()).unwrap();
        assert_eq!(again, used);
        let old: RewarmGap = serde_json::from_str(r#"{"gap_min":240,"evicted_filetime":5,"prewarms_today":1}"#).unwrap();
        assert_eq!((old.last_prewarm_end_filetime, old.prewarms_today), (0, 1));
    }
}
