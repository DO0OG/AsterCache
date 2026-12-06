//! 하루 읽기 예산과 빠른 종료 횟수 (R-2, R-7, 5.1, 5.6). 서비스가 다시 시작해도 이어지도록 `state.json` 에 담는 값입니다.

use crate::constants::{DAILY_DISK_READ_BYTES, FAST_EXIT_LIMIT};
use crate::guarded_walk::StopReason;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// 하루 읽기 예산은 물리 디스크마다 센다 (옛 `state.json` 의 게임별 `read_bytes_today` 는 읽을 때 버림: 이 구조체에 그 키가 없어 serde 가 무시).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct DiskLedger {
    /// 오늘 예열과 캐시 점검과 게임 시작 시 접근에서 센 캐시 미스 읽기 바이트.
    #[serde(default)]
    pub read_bytes_today: u64,
}

/// 게임별 하루 할당량의 입력: 디스크마다 범위 목록을 가진 게임 수, 게임마다 예열 범위 목록 바이트. 새 세대 때 한 번 셉니다.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct GameShares {
    pub games_per_disk: BTreeMap<String, usize>,
    pub set_bytes: BTreeMap<String, u64>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct GameLedger {
    /// 오늘 게임별·물리 디스크별로 읽은 양.
    #[serde(default)]
    pub read_bytes_today_by_disk: BTreeMap<String, u64>,
    /// 이어진 빠른 종료 횟수. 정상 플레이가 끝나면 0.
    #[serde(default)]
    pub fast_exit_streak: u32,
    /// 게임별 누적 매핑을 유지하지 않은 플레이 수.
    #[serde(default)]
    pub no_hold_plays: u32,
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
    /// 디스크 이름(`Game::disk_key`)별 오늘 읽은 양.
    #[serde(default)]
    pub disks: BTreeMap<String, DiskLedger>,
}

impl Ledger {
    pub const VERSION: u32 = 2;

    /// 날이 바뀌었으면 읽기 합계를 비우고 true 를 돌려줍니다 (빠른 종료 횟수는 그대로).
    pub fn roll_day(&mut self, day: u64) -> bool {
        if self.day == day {
            return false;
        }
        self.day = day;
        self.version = Self::VERSION;
        self.disks.values_mut().for_each(|d| d.read_bytes_today = 0);
        self.games.values_mut().for_each(|g| g.read_bytes_today_by_disk.clear());
        true
    }

    /// 오늘 그 디스크에서 더 읽어도 되는 양: 디스크마다 32 GiB 에서 이미 읽은 양을 뺀 값.
    pub fn read_room(&self, disk: &str) -> u64 {
        let used = self.disks.get(disk).map_or(0, |d| d.read_bytes_today);
        DAILY_DISK_READ_BYTES.saturating_sub(used)
    }

    pub fn add_read(&mut self, disk: &str, bytes: u64) {
        let d = self.disks.entry(disk.to_string()).or_default();
        d.read_bytes_today = d.read_bytes_today.saturating_add(bytes);
    }

    /// 게임이 걸친 물리 디스크 모두에서 더 읽어도 되는 양: 그중 가장 적은 할당량입니다 (하나라도 예산이 없으면 0). 디스크를 모르는 게임(빈 목록)은 0.
    pub fn read_room_of(&self, disks: &[String]) -> u64 {
        disks.iter().map(|d| self.read_room(d)).min().unwrap_or(0)
    }

    /// 이 게임이 오늘 더 읽어도 되는 양과, 그 양이 다 차면 기록할 멈춘 사유입니다.
    /// 디스크마다 `max(하루 예산 ÷ 그 디스크에 범위 목록을 가진 게임 수, 그 게임의 예열 범위 목록 바이트)` 에서 그 게임이 오늘 읽은 양을 빼고,
    /// 디스크 전체의 남은 예산보다 크지 않게 하며, 걸친 디스크 가운데 가장 적은 값을 씁니다. 게임별 할당량이 먼저 제한하면 사유가 `GameBudgetExhausted` 입니다.
    pub fn game_room(&self, game: &str, disks: &[String], shares: &GameShares) -> (u64, StopReason) {
        let set_bytes = shares.set_bytes.get(game).copied().unwrap_or(0);
        let room = disks
            .iter()
            .map(|disk| {
                let users = shares.games_per_disk.get(disk).copied().unwrap_or(0);
                if users == 0 {
                    return 0;
                }
                let cap = (DAILY_DISK_READ_BYTES / users as u64).max(set_bytes);
                let used = self.games.get(game).and_then(|g| g.read_bytes_today_by_disk.get(disk)).copied().unwrap_or(0);
                self.read_room(disk).min(cap.saturating_sub(used))
            })
            .min()
            .unwrap_or(0);
        let reason = if room < self.read_room_of(disks) { StopReason::GameBudgetExhausted } else { StopReason::BudgetExhausted };
        (room, reason)
    }

    /// 읽은 양을 걸친 물리 디스크 모두에 더합니다.
    pub fn add_read_to(&mut self, disks: &[String], bytes: u64) {
        for d in disks {
            self.add_read(d, bytes);
        }
    }

    /// 읽은 양을 디스크 전체 누계와 해당 게임의 디스크별 누계에 더합니다.
    pub fn add_game_read_to(&mut self, game: &str, disks: &[String], bytes: u64) {
        self.add_read_to(disks, bytes);
        let game = self.games.entry(game.to_string()).or_default();
        for disk in disks {
            let used = game.read_bytes_today_by_disk.entry(disk.clone()).or_default();
            *used = used.saturating_add(bytes);
        }
    }

    /// 플레이가 끝났을 때: 빠른 종료 연속 수와 누적 매핑을 유지하지 않은 플레이 횟수를 기록합니다.
    pub fn note_play_end(&mut self, game: &str, fast_exit: bool, no_hold: bool) {
        let g = self.games.entry(game.to_string()).or_default();
        g.fast_exit_streak = if fast_exit { g.fast_exit_streak.saturating_add(1) } else { 0 };
        if no_hold {
            g.no_hold_plays = g.no_hold_plays.saturating_add(1);
        }
    }

    pub fn no_hold_plays(&self, game: &str) -> u32 {
        self.games.get(game).map_or(0, |g| g.no_hold_plays)
    }

    /// 빠른 종료가 두 번 이어졌으면 다음 정상 플레이까지 그 게임의 게임 시작 시 접근·매핑 유지를 일시 중지합니다 (R-7).
    pub fn actions_paused(&self, game: &str) -> bool {
        self.games.get(game).is_some_and(|g| g.fast_exit_streak >= FAST_EXIT_LIMIT)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;

    #[test]
    fn r2_daily_room_is_32_gib_per_disk_minus_what_was_read_there() {
        let mut l = Ledger::default();
        assert_eq!(DAILY_DISK_READ_BYTES, 32 * 1024 * MIB);
        assert_eq!(l.read_room("disk 1"), DAILY_DISK_READ_BYTES);
        l.add_read("disk 1", 15 * 1024 * MIB);
        l.add_read("disk 1", 15 * 1024 * MIB);
        assert_eq!(l.read_room("disk 1"), 2 * 1024 * MIB);
        l.add_read("disk 1", 5 * 1024 * MIB);
        assert_eq!(l.read_room("disk 1"), 0);
        assert_eq!(l.read_room("disk 2"), DAILY_DISK_READ_BYTES); // 디스크마다 따로 셈
    }

    #[test]
    fn r9_a_game_on_several_disks_charges_each_and_stops_when_any_of_them_has_no_room_left() {
        let (both, one) = (["disk 0".to_string(), "disk 1".to_string()], ["disk 1".to_string()]);
        let mut l = Ledger::default();
        l.add_read_to(&both, 20 * 1024 * MIB);
        assert_eq!((l.read_room("disk 0"), l.read_room("disk 1")), (12 * 1024 * MIB, 12 * 1024 * MIB));
        // 같은 물리 디스크는 어떤 게임에서 불러도 같은 할당량: `disk 1` 만 쓰는 게임이 32 GiB 를 더 얻지 않음
        l.add_read_to(&one, 11 * 1024 * MIB);
        assert_eq!((l.read_room_of(&one), l.read_room_of(&both), l.read_room("disk 0")), (MIB * 1024, MIB * 1024, 12 * 1024 * MIB));
        l.add_read_to(&one, 11 * 1024 * MIB);
        assert_eq!((l.read_room_of(&both), l.read_room("disk 0")), (0, 12 * 1024 * MIB), "한쪽 디스크의 예산이 없으면 걸친 게임은 읽지 않음");
        assert_eq!(l.read_room_of(&[]), 0, "디스크를 모르는 게임에는 예산이 없음");
    }

    #[test]
    fn r2_two_games_on_one_disk_share_the_room_and_do_not_cut_each_others_share_by_set_size() {
        let mut l = Ledger::default();
        l.add_read("disk 1", 3 * 1024 * MIB); // 한 게임이 읽은 양
        assert_eq!(l.read_room("disk 1"), 29 * 1024 * MIB); // 다른 게임도 같은 할당량에서 씀
    }

    fn shares(games: usize, set_bytes: &[(&str, u64)]) -> GameShares {
        GameShares { games_per_disk: BTreeMap::from([("disk 1".to_string(), games)]), set_bytes: set_bytes.iter().map(|(game, bytes)| (game.to_string(), *bytes)).collect() }
    }

    #[test]
    fn two_games_on_one_disk_keep_the_other_games_share_after_repeated_lifts() {
        let mut l = Ledger::default();
        let disks = ["disk 1".to_string()];
        let shares = shares(2, &[("a", MIB), ("b", MIB)]);
        let share = DAILY_DISK_READ_BYTES / 2;

        for _ in 0..3 {
            let (room, _) = l.game_room("a", &disks, &shares);
            l.add_game_read_to("a", &disks, room.min(8 * 1024 * MIB));
        }

        assert_eq!(l.game_room("a", &disks, &shares), (0, StopReason::GameBudgetExhausted));
        assert_eq!(l.game_room("b", &disks, &shares).0, share);
        assert_eq!(l.read_room("disk 1"), DAILY_DISK_READ_BYTES - share);
    }

    #[test]
    fn a_game_whose_set_is_larger_than_its_share_can_still_lift_it_once() {
        let mut l = Ledger::default();
        let disks = ["disk 1".to_string()];
        let shares = shares(4, &[("big", 9 * 1024 * MIB)]); // 하루 예산 ÷ 4 = 8 GiB 보다 큰 범위 목록
        assert_eq!(l.game_room("big", &disks, &shares).0, 9 * 1024 * MIB);
        l.add_game_read_to("big", &disks, 9 * 1024 * MIB);
        assert_eq!(l.game_room("big", &disks, &shares), (0, StopReason::GameBudgetExhausted));

        // 범위 목록 크기가 디스크 전체의 남은 예산을 넘게 하지는 못하고, 그때는 디스크 예산이 사유입니다.
        let mut tight = Ledger::default();
        tight.add_read("disk 1", DAILY_DISK_READ_BYTES - 2 * 1024 * MIB);
        assert_eq!(tight.game_room("big", &disks, &shares), (2 * 1024 * MIB, StopReason::BudgetExhausted));
    }

    #[test]
    fn per_game_disk_reads_roll_over_and_old_state_files_still_load() {
        let old = r#"{"version":2,"day":9,"games":{"g":{"fast_exit_streak":1,"no_hold_plays":3}},"disks":{"disk 1":{"read_bytes_today":5}}}"#;
        let mut ledger: Ledger = serde_json::from_str(old).unwrap();
        assert!(ledger.games["g"].read_bytes_today_by_disk.is_empty());
        ledger.add_game_read_to("g", &["disk 1".into()], MIB);
        assert!(ledger.roll_day(10));
        assert!(ledger.games["g"].read_bytes_today_by_disk.is_empty());
        assert_eq!(ledger.games["g"].no_hold_plays, 3);
    }

    #[test]
    fn r2_the_budget_survives_a_restart_through_the_state_file_form() {
        let mut l = Ledger::default();
        l.roll_day(7);
        l.add_read("disk 1", 300 * MIB);
        let again: Ledger = serde_json::from_str(&serde_json::to_string(&l).unwrap()).unwrap();
        assert_eq!(again, l);
        assert_eq!(again.read_room("disk 1"), DAILY_DISK_READ_BYTES - 300 * MIB);
    }

    #[test]
    fn r2_an_old_state_file_with_per_game_reads_loses_those_values_and_keeps_the_play_counts() {
        let old = r#"{"version":1,"day":9,"games":{"g":{"read_bytes_today":5000000000,"fast_exit_streak":1,"no_hold_plays":3}}}"#;
        let l: Ledger = serde_json::from_str(old).unwrap();
        assert_eq!(l.read_room("disk 1"), DAILY_DISK_READ_BYTES);
        assert_eq!((l.games["g"].fast_exit_streak, l.no_hold_plays("g")), (1, 3));
        assert!(!serde_json::to_string(&l).unwrap().contains("5000000000"));
    }

    #[test]
    fn r2_a_new_day_clears_the_reads_but_not_the_fast_exit_streak() {
        let mut l = Ledger::default();
        assert!(l.roll_day(7));
        l.add_read("disk 1", 300 * MIB);
        l.note_play_end("g", true, false);
        assert!(!l.roll_day(7), "같은 날이면 false");
        assert_eq!(l.disks["disk 1"].read_bytes_today, 300 * MIB);
        assert!(l.roll_day(8), "날이 바뀌면 true");
        assert_eq!(l.disks["disk 1"].read_bytes_today, 0);
        assert_eq!(l.games["g"].fast_exit_streak, 1);
    }

    #[test]
    fn r7_two_fast_exits_in_a_row_pause_actions_until_a_normal_play() {
        let mut l = Ledger::default();
        l.note_play_end("g", true, false);
        assert!(!l.actions_paused("g"));
        l.note_play_end("g", true, false);
        assert!(l.actions_paused("g"));
        assert!(!l.actions_paused("other"));
        l.note_play_end("g", false, false);
        assert!(!l.actions_paused("g"));
    }

    #[test]
    fn a_state_file_with_missing_or_unknown_keys_still_loads() {
        let l: Ledger = serde_json::from_str(r#"{"day": 3, "disks": {"d": {"read_bytes_today": 5}}, "games": {"g": {}}, "extra": 1}"#).unwrap();
        assert_eq!((l.day, l.disks["d"].read_bytes_today, l.games["g"].fast_exit_streak, l.games["g"].no_hold_plays), (3, 5, 0, 0));
    }

    #[test]
    fn no_hold_play_count_is_saved_per_game_and_old_state_defaults_to_zero() {
        let mut l: Ledger = serde_json::from_str(r#"{"games":{"g":{"read_bytes_today":1,"fast_exit_streak":0}}}"#).unwrap();
        assert_eq!(l.no_hold_plays("g"), 0);
        l.note_play_end("g", false, true);
        l.note_play_end("g", false, true);
        assert_eq!(l.no_hold_plays("g"), 2);
        assert_eq!(l.no_hold_plays("other"), 0);
        let again: Ledger = serde_json::from_str(&serde_json::to_string(&l).unwrap()).unwrap();
        assert_eq!(again.no_hold_plays("g"), 2);
    }
}
