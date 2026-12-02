//! 하루 읽기 예산과 빠른 종료 횟수 (R-2, R-7, 5.1, 5.6). 서비스가 다시 시작해도 이어지도록 `state.json` 에 담는 값입니다.

use crate::constants::{DAILY_READ_MULTIPLE, FAST_EXIT_LIMIT};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct GameLedger {
    /// 오늘 올리기·빠짐 확인·새로 고침·만지기가 일으킨 읽기 (폴트 수로 어림한 바이트 포함).
    #[serde(default)]
    pub read_bytes_today: u64,
    /// 이어진 빠른 종료 횟수. 정상 플레이가 끝나면 0.
    #[serde(default)]
    pub fast_exit_streak: u32,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Ledger {
    #[serde(default)]
    pub version: u32,
    /// `read_bytes_today` 가 셈한 UTC 날짜 (1601-01-01 부터의 날 수).
    #[serde(default)]
    pub day: u64,
    #[serde(default)]
    pub games: BTreeMap<String, GameLedger>,
}

impl Ledger {
    pub const VERSION: u32 = 1;

    /// 날이 바뀌었으면 읽기 합계를 비웁니다 (빠른 종료 횟수는 그대로).
    pub fn roll_day(&mut self, day: u64) {
        if self.day != day {
            self.day = day;
            self.version = Self::VERSION;
            self.games.values_mut().for_each(|g| g.read_bytes_today = 0);
        }
    }

    /// 오늘 더 읽어도 되는 양: 집합 크기의 4배에서 이미 읽은 양을 뺀 값.
    pub fn read_room(&self, game: &str, set_bytes: u64) -> u64 {
        let used = self.games.get(game).map_or(0, |g| g.read_bytes_today);
        set_bytes.saturating_mul(DAILY_READ_MULTIPLE).saturating_sub(used)
    }

    pub fn add_read(&mut self, game: &str, bytes: u64) {
        let g = self.games.entry(game.to_string()).or_default();
        g.read_bytes_today = g.read_bytes_today.saturating_add(bytes);
    }

    /// 플레이가 끝났을 때: 빠른 종료면 횟수를 늘리고 아니면 0 으로 돌림.
    pub fn note_play_end(&mut self, game: &str, fast_exit: bool) {
        let g = self.games.entry(game.to_string()).or_default();
        g.fast_exit_streak = if fast_exit { g.fast_exit_streak.saturating_add(1) } else { 0 };
    }

    /// 빠른 종료가 두 번 이어졌으면 다음 정상 플레이까지 그 게임의 만지기·쥐기를 쉽니다 (R-7).
    pub fn actions_paused(&self, game: &str) -> bool {
        self.games.get(game).is_some_and(|g| g.fast_exit_streak >= FAST_EXIT_LIMIT)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;

    #[test]
    fn r2_daily_room_is_four_times_the_set_minus_what_was_read() {
        let mut l = Ledger::default();
        assert_eq!(l.read_room("g", 100 * MIB), 400 * MIB);
        l.add_read("g", 150 * MIB);
        l.add_read("g", 150 * MIB);
        assert_eq!(l.read_room("g", 100 * MIB), 100 * MIB);
        l.add_read("g", 500 * MIB);
        assert_eq!(l.read_room("g", 100 * MIB), 0);
        assert_eq!(l.read_room("other", 100 * MIB), 400 * MIB); // 게임마다 따로 셈
    }

    #[test]
    fn r2_the_budget_survives_a_restart_through_the_state_file_form() {
        let mut l = Ledger::default();
        l.roll_day(7);
        l.add_read("g", 300 * MIB);
        let again: Ledger = serde_json::from_str(&serde_json::to_string(&l).unwrap()).unwrap();
        assert_eq!(again, l);
        assert_eq!(again.read_room("g", 100 * MIB), 100 * MIB);
    }

    #[test]
    fn r2_a_new_day_clears_the_reads_but_not_the_fast_exit_streak() {
        let mut l = Ledger::default();
        l.roll_day(7);
        l.add_read("g", 300 * MIB);
        l.note_play_end("g", true);
        l.roll_day(7);
        assert_eq!(l.games["g"].read_bytes_today, 300 * MIB);
        l.roll_day(8);
        assert_eq!(l.games["g"].read_bytes_today, 0);
        assert_eq!(l.games["g"].fast_exit_streak, 1);
    }

    #[test]
    fn r7_two_fast_exits_in_a_row_pause_actions_until_a_normal_play() {
        let mut l = Ledger::default();
        l.note_play_end("g", true);
        assert!(!l.actions_paused("g"));
        l.note_play_end("g", true);
        assert!(l.actions_paused("g"));
        assert!(!l.actions_paused("other"));
        l.note_play_end("g", false);
        assert!(!l.actions_paused("g"));
    }

    #[test]
    fn a_state_file_with_missing_or_unknown_keys_still_loads() {
        let l: Ledger = serde_json::from_str(r#"{"day": 3, "games": {"g": {"read_bytes_today": 5}}, "extra": 1}"#).unwrap();
        assert_eq!((l.day, l.games["g"].read_bytes_today, l.games["g"].fast_exit_streak), (3, 5, 0));
    }
}
