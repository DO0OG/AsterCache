//! 하루 읽기 예산과 빠른 종료 횟수 (R-2, R-7, 5.1, 5.6). 서비스가 다시 시작해도 이어지도록 `state.json` 에 담는 값입니다.

use crate::constants::{BACKGROUND_DAILY_DISK_READ_BYTES, DAILY_DISK_READ_BYTES, FAST_EXIT_LIMIT};
use crate::guarded_walk::StopReason;
use crate::rewarm_gap::RewarmGap;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// 읽기가 속한 종류. 플레이 직전 예열은 디스크의 하루 상한 전체까지, 배경 읽기는 그 절반까지만 쓸 수 있습니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ReadKind {
    /// 런처 실행이나 서비스 제어 코드 128("게임 준비")로 요청한 예열.
    BeforePlay,
    /// 그 밖의 모든 디스크 읽기: 서비스 시작 뒤의 예열, 캐시 점검과 그 결과의 재예열.
    Background,
    /// 게임 실행 중 다시 읽기(캐시 유지). 디스크 하루 상한 전체에만 청구하고 배경 상한에는 청구하지 않습니다:
    /// 배경 읽기가 그날 상한을 다 써도 게임 중 캐시 유지는 계속 동작해야 하기 때문입니다.
    InPlay,
}

/// 하루 읽기 예산은 물리 디스크마다 센다 (옛 `state.json` 의 게임별 `read_bytes_today` 는 읽을 때 버림: 이 구조체에 그 키가 없어 serde 가 무시).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct DiskLedger {
    /// 오늘 예열과 캐시 점검과 게임 실행 중 다시 읽기에서 센 캐시 미스 읽기 바이트 (두 종류의 합계).
    #[serde(default)]
    pub read_bytes_today: u64,
    /// 그중 배경 읽기가 쓴 바이트. 이 필드가 없는 옛 `state.json` 은 0 으로 읽습니다.
    #[serde(default)]
    pub background_bytes_today: u64,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct GameLedger {
    /// 오늘 게임별·물리 디스크별로 읽은 양 (기록용이고 읽기 허용량에는 쓰지 않음).
    #[serde(default)]
    pub read_bytes_today_by_disk: BTreeMap<String, u64>,
    /// 이어진 빠른 종료 횟수. 정상 플레이가 끝나면 0.
    #[serde(default)]
    pub fast_exit_streak: u32,
    /// 게임별 누적 매핑을 유지하지 않은 플레이 수.
    #[serde(default)]
    pub no_hold_plays: u32,
    /// 배경 재예열의 최소 간격과 하루 횟수 (기본값이면 저장하지 않음).
    #[serde(default, skip_serializing_if = "RewarmGap::is_unused")]
    pub rewarm: RewarmGap,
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
        // 날짜가 같거나 시계가 뒤로 갔으면(전날로 돌림) 누계를 지우지 않습니다. 복구되면 같은 날짜로 이어집니다.
        if day <= self.day {
            return false;
        }
        self.day = day;
        self.version = Self::VERSION;
        self.disks.values_mut().for_each(|d| *d = DiskLedger::default());
        self.games.values_mut().for_each(|g| {
            g.read_bytes_today_by_disk.clear();
            g.rewarm.start_new_day();
        });
        true
    }

    /// 오늘 그 디스크에서 이 종류의 읽기가 더 읽어도 되는 양.
    /// 플레이 직전 예열은 디스크 하루 상한에서 두 종류가 이미 읽은 합을 뺀 값이고, 배경 읽기는 거기에 더해 배경 상한에서 배경으로 읽은 양을 뺀 값을 넘지 못합니다.
    pub fn read_room(&self, disk: &str, kind: ReadKind) -> u64 {
        let used = self.disks.get(disk).cloned().unwrap_or_default();
        let total = DAILY_DISK_READ_BYTES.saturating_sub(used.read_bytes_today);
        match kind {
            ReadKind::BeforePlay | ReadKind::InPlay => total,
            ReadKind::Background => total.min(BACKGROUND_DAILY_DISK_READ_BYTES.saturating_sub(used.background_bytes_today)),
        }
    }

    pub fn add_read(&mut self, disk: &str, bytes: u64, kind: ReadKind) {
        let d = self.disks.entry(disk.to_string()).or_default();
        d.read_bytes_today = d.read_bytes_today.saturating_add(bytes);
        if kind == ReadKind::Background {
            d.background_bytes_today = d.background_bytes_today.saturating_add(bytes);
        }
    }

    /// 게임이 걸친 물리 디스크 모두에서 더 읽어도 되는 양: 그중 가장 적은 값입니다 (하나라도 예산이 없으면 0). 디스크를 모르는 게임(빈 목록)은 0.
    pub fn read_room_of(&self, disks: &[String], kind: ReadKind) -> u64 {
        disks.iter().map(|d| self.read_room(d, kind)).min().unwrap_or(0)
    }

    /// 더 읽어도 되는 양과, 그 양이 다 차면 기록할 멈춘 사유입니다.
    /// 배경 읽기의 양이 디스크 하루 상한의 남은 양보다 적어서 걸렸으면 `BackgroundBudgetExhausted`, 디스크 하루 상한에 걸렸으면 `BudgetExhausted` 입니다.
    pub fn read_room_and_stop(&self, disks: &[String], kind: ReadKind) -> (u64, StopReason) {
        let room = self.read_room_of(disks, kind);
        let reason = if room < self.read_room_of(disks, ReadKind::BeforePlay) { StopReason::BackgroundBudgetExhausted } else { StopReason::BudgetExhausted };
        (room, reason)
    }

    /// 읽은 양을 걸친 물리 디스크 모두에 더합니다.
    pub fn add_read_to(&mut self, disks: &[String], bytes: u64, kind: ReadKind) {
        for d in disks {
            self.add_read(d, bytes, kind);
        }
    }

    /// 읽은 양을 디스크 전체 누계와 해당 게임의 디스크별 누계에 더합니다.
    pub fn add_game_read_to(&mut self, game: &str, disks: &[String], bytes: u64, kind: ReadKind) {
        self.add_read_to(disks, bytes, kind);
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

    /// 그 게임의 배경 재예열 상태 (기록이 없으면 기본값).
    pub fn rewarm(&self, game: &str) -> RewarmGap {
        self.games.get(game).map(|g| g.rewarm.clone()).unwrap_or_default()
    }

    /// 그 게임의 배경 재예열 상태를 고치려고 엽니다 (기록이 없으면 만듦).
    pub fn rewarm_mut(&mut self, game: &str) -> &mut RewarmGap {
        &mut self.games.entry(game.to_string()).or_default().rewarm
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

    use ReadKind::{Background, BeforePlay};

    const GIB: u64 = 1024 * MIB;

    #[test]
    fn r2_daily_room_is_64_gib_per_disk_minus_what_was_read_there() {
        let mut l = Ledger::default();
        assert_eq!(DAILY_DISK_READ_BYTES, 64 * GIB);
        assert_eq!(l.read_room("disk 1", BeforePlay), DAILY_DISK_READ_BYTES);
        l.add_read("disk 1", 30 * GIB, BeforePlay);
        l.add_read("disk 1", 30 * GIB, BeforePlay);
        assert_eq!(l.read_room("disk 1", BeforePlay), 4 * GIB);
        l.add_read("disk 1", 5 * GIB, BeforePlay);
        assert_eq!(l.read_room("disk 1", BeforePlay), 0);
        assert_eq!(l.read_room("disk 2", BeforePlay), DAILY_DISK_READ_BYTES); // 디스크마다 따로 셈
    }

    #[test]
    fn r9_a_game_on_several_disks_charges_each_and_stops_when_any_of_them_has_no_room_left() {
        let (both, one) = (["disk 0".to_string(), "disk 1".to_string()], ["disk 1".to_string()]);
        let mut l = Ledger::default();
        l.add_read_to(&both, 40 * GIB, BeforePlay);
        assert_eq!((l.read_room("disk 0", BeforePlay), l.read_room("disk 1", BeforePlay)), (24 * GIB, 24 * GIB));
        // 같은 물리 디스크는 어떤 게임에서 불러도 같은 할당량: `disk 1` 만 쓰는 게임이 64 GiB 를 더 얻지 않음
        l.add_read_to(&one, 23 * GIB, BeforePlay);
        assert_eq!((l.read_room_of(&one, BeforePlay), l.read_room_of(&both, BeforePlay), l.read_room("disk 0", BeforePlay)), (GIB, GIB, 24 * GIB));
        l.add_read_to(&one, GIB, BeforePlay);
        assert_eq!((l.read_room_of(&both, BeforePlay), l.read_room("disk 0", BeforePlay)), (0, 24 * GIB), "한쪽 디스크의 예산이 없으면 걸친 게임은 읽지 않음");
        assert_eq!(l.read_room_of(&[], BeforePlay), 0, "디스크를 모르는 게임에는 예산이 없음");
    }

    #[test]
    fn games_do_not_split_the_disk_room_so_one_game_can_use_all_of_it() {
        let mut l = Ledger::default();
        let disks = ["disk 1".to_string()];
        // 한 게임이 오늘 이미 많이 읽어도 다른 게임의 읽기 허용량이 줄지 않고, 게임별 누계는 기록으로만 남음
        l.add_game_read_to("a", &disks, 20 * GIB, BeforePlay);
        assert_eq!(l.read_room_and_stop(&disks, BeforePlay), (44 * GIB, StopReason::BudgetExhausted));
        l.add_game_read_to("a", &disks, 44 * GIB, BeforePlay);
        assert_eq!(l.read_room_and_stop(&disks, BeforePlay), (0, StopReason::BudgetExhausted));
        assert_eq!(l.games["a"].read_bytes_today_by_disk["disk 1"], 64 * GIB);
    }

    #[test]
    fn background_reads_stop_at_half_of_the_disk_room_with_their_own_stop_reason() {
        let mut l = Ledger::default();
        let disks = ["disk 1".to_string()];
        assert_eq!(BACKGROUND_DAILY_DISK_READ_BYTES, DAILY_DISK_READ_BYTES / 2);
        assert_eq!(l.read_room_and_stop(&disks, Background), (32 * GIB, StopReason::BackgroundBudgetExhausted));
        l.add_game_read_to("a", &disks, 31 * GIB, Background);
        assert_eq!(l.read_room_and_stop(&disks, Background), (GIB, StopReason::BackgroundBudgetExhausted));
        l.add_game_read_to("b", &disks, GIB, Background);
        assert_eq!(l.read_room_and_stop(&disks, Background), (0, StopReason::BackgroundBudgetExhausted));
        // 배경 읽기가 절반을 다 써도 플레이 직전 예열에는 절반이 남음
        assert_eq!(l.read_room_and_stop(&disks, BeforePlay), (32 * GIB, StopReason::BudgetExhausted));
    }

    #[test]
    fn before_play_reads_use_the_rest_and_the_two_kinds_never_pass_the_disk_limit_together() {
        let mut l = Ledger::default();
        let disks = ["disk 1".to_string()];
        l.add_read_to(&disks, 32 * GIB, Background);
        l.add_read_to(&disks, 20 * GIB, BeforePlay);
        assert_eq!(l.read_room_of(&disks, BeforePlay), 12 * GIB);
        assert_eq!(l.read_room_and_stop(&disks, Background), (0, StopReason::BackgroundBudgetExhausted));
        l.add_read_to(&disks, 12 * GIB, BeforePlay);
        assert_eq!(l.disks["disk 1"].read_bytes_today, DAILY_DISK_READ_BYTES);
        assert_eq!(l.read_room_and_stop(&disks, BeforePlay), (0, StopReason::BudgetExhausted));
        // 배경 상한보다 디스크 전체 상한의 남은 양이 먼저 다 쓰이면 사유는 디스크 전체 상한
        let mut full = Ledger::default();
        full.add_read_to(&disks, 60 * GIB, BeforePlay);
        assert_eq!(full.read_room_and_stop(&disks, Background), (4 * GIB, StopReason::BudgetExhausted));
        full.add_read_to(&disks, 4 * GIB, BeforePlay);
        assert_eq!(full.read_room_and_stop(&disks, Background), (0, StopReason::BudgetExhausted));
    }

    #[test]
    fn a_new_day_clears_both_the_total_and_the_background_reads() {
        let mut l = Ledger::default();
        l.roll_day(7);
        l.add_read("disk 1", 5 * GIB, Background);
        l.add_read("disk 1", 6 * GIB, BeforePlay);
        assert!(l.roll_day(8));
        assert_eq!(l.disks["disk 1"], DiskLedger::default());
        assert_eq!((l.read_room("disk 1", BeforePlay), l.read_room("disk 1", Background)), (DAILY_DISK_READ_BYTES, BACKGROUND_DAILY_DISK_READ_BYTES));
    }

    #[test]
    fn an_old_state_file_without_the_background_field_starts_with_zero_background_reads_and_keeps_the_disk_total() {
        let old = r#"{"version":2,"day":9,"disks":{"disk 1":{"read_bytes_today":20000000000}}}"#;
        let l: Ledger = serde_json::from_str(old).unwrap();
        assert_eq!(l.disks["disk 1"].background_bytes_today, 0);
        assert_eq!(l.read_room("disk 1", BeforePlay), DAILY_DISK_READ_BYTES - 20_000_000_000);
        assert_eq!(l.read_room("disk 1", Background), BACKGROUND_DAILY_DISK_READ_BYTES);
        let again: Ledger = serde_json::from_str(&serde_json::to_string(&l).unwrap()).unwrap();
        assert_eq!(again, l);
    }

    #[test]
    fn per_game_disk_reads_roll_over_and_old_state_files_still_load() {
        let old = r#"{"version":2,"day":9,"games":{"g":{"fast_exit_streak":1,"no_hold_plays":3}},"disks":{"disk 1":{"read_bytes_today":5}}}"#;
        let mut ledger: Ledger = serde_json::from_str(old).unwrap();
        assert!(ledger.games["g"].read_bytes_today_by_disk.is_empty());
        ledger.add_game_read_to("g", &["disk 1".into()], MIB, Background);
        assert!(ledger.roll_day(10));
        assert!(ledger.games["g"].read_bytes_today_by_disk.is_empty());
        assert_eq!(ledger.games["g"].no_hold_plays, 3);
    }

    #[test]
    fn r2_the_budget_survives_a_restart_through_the_state_file_form() {
        let mut l = Ledger::default();
        l.roll_day(7);
        l.add_read("disk 1", 300 * MIB, Background);
        let again: Ledger = serde_json::from_str(&serde_json::to_string(&l).unwrap()).unwrap();
        assert_eq!(again, l);
        assert_eq!(again.read_room("disk 1", BeforePlay), DAILY_DISK_READ_BYTES - 300 * MIB);
        assert_eq!(again.read_room("disk 1", Background), BACKGROUND_DAILY_DISK_READ_BYTES - 300 * MIB);
    }

    #[test]
    fn r2_an_old_state_file_with_per_game_reads_loses_those_values_and_keeps_the_play_counts() {
        let old = r#"{"version":1,"day":9,"games":{"g":{"read_bytes_today":5000000000,"fast_exit_streak":1,"no_hold_plays":3}}}"#;
        let l: Ledger = serde_json::from_str(old).unwrap();
        assert_eq!(l.read_room("disk 1", BeforePlay), DAILY_DISK_READ_BYTES);
        assert_eq!((l.games["g"].fast_exit_streak, l.no_hold_plays("g")), (1, 3));
        assert!(!serde_json::to_string(&l).unwrap().contains("5000000000"));
    }

    #[test]
    fn r2_a_new_day_clears_the_reads_but_not_the_fast_exit_streak() {
        let mut l = Ledger::default();
        assert!(l.roll_day(7));
        l.add_read("disk 1", 300 * MIB, Background);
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
    fn the_rewarm_gap_state_is_saved_only_when_used_survives_the_state_file_and_only_its_count_resets_each_day() {
        let mut l = Ledger::default();
        l.roll_day(7);
        l.note_play_end("g", false, false);
        assert!(!serde_json::to_string(&l).unwrap().contains("rewarm"), "기본값이면 저장하지 않음");
        l.rewarm_mut("g").note_prewarm_end(100, false);
        assert_eq!(l.rewarm_mut("g").note_evicted(200), Some(0)); // 바로 밀려남: 간격이 120분으로 늘어남
        let again: Ledger = serde_json::from_str(&serde_json::to_string(&l).unwrap()).unwrap();
        assert_eq!(again.rewarm("g"), l.rewarm("g"));
        assert_eq!((again.rewarm("g").gap_min(), again.rewarm("g").prewarms_today), (120, 1));
        assert!(l.roll_day(8));
        assert_eq!((l.rewarm("g").prewarms_today, l.rewarm("g").gap_min()), (0, 120), "날이 바뀌면 횟수만 지움");
        assert_eq!(l.rewarm("other"), RewarmGap::default());
    }

    #[test]
    fn a_clock_set_back_to_an_earlier_day_keeps_the_counts_and_the_return_does_not_clear_them_either() {
        let mut l = Ledger::default();
        l.roll_day(8);
        l.add_read("disk 1", 5 * MIB, Background);
        l.rewarm_mut("g").note_prewarm_end(1, false);
        assert!(!l.roll_day(7), "전날로 돌아간 시계는 날짜 바뀜이 아님");
        assert!(!l.roll_day(8), "복구돼도 다시 지우지 않음");
        assert_eq!((l.disks["disk 1"].read_bytes_today, l.rewarm("g").prewarms_today), (5 * MIB, 1));
        assert!(l.roll_day(9));
        assert_eq!(l.disks["disk 1"].read_bytes_today, 0);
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
