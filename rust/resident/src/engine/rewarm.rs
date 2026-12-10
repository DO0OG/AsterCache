//! 배경 재예열의 최소 간격과 하루 횟수, 디스크가 바빠 멈출 때의 재시도 간격과 반복 로그 요약. 판단은 `rewarm_gap`·`warm_rules` 에 있고,
//! 여기는 그 규칙을 엔진의 장부(`state.json`)와 예열 요청 대기열에 이어 줍니다. 플레이 직전 예열(런처 실행, 제어 코드 128)은 간격과 횟수의 영향을 받지 않습니다.

use super::*;
use crate::warm_rules::next_busy_retry;

/// 같은 게임·같은 작업이 같은 사유로 이어서 멈춘 기록.
pub(super) struct StopStreak {
    reason: String,
    count: u32,
    read_bytes: u64,
}

impl Engine<'_> {
    /// 디스크가 바빠 멈춘 예열 요청의 다음 재시도 대기(ms): 5초에서 시작해 이어서 멈출 때마다 두 배로 늘려 60초까지입니다.
    /// 멈추기 전에 16 MiB 이상 읽었으면 진전이 있었으므로 5초부터 다시 셉니다. 요청을 찾지 못하면 60초입니다.
    pub(super) fn busy_retry_delay(&mut self, request_game: &Option<String>, read_bytes: u64) -> u64 {
        let Some(request) = self.warm_requests.iter_mut().find(|request| request.game == *request_game) else { return BUSY_RETRY_MS };
        let (wait_ms, streak) = next_busy_retry(request.busy_streak, read_bytes);
        request.busy_streak = streak;
        wait_ms
    }

    /// 그 요청이 디스크가 바빠 멈추기까지 읽은 양을 누적하고 합계를 돌려줍니다 (요청이 없으면 0).
    pub(super) fn add_request_read(&mut self, request_game: &Option<String>, read_bytes: u64) -> u64 {
        let Some(request) = self.warm_requests.iter_mut().find(|request| request.game == *request_game) else { return 0 };
        request.read_total = request.read_total.saturating_add(read_bytes);
        request.read_total
    }

    /// 자동 재예열 요청(캐시 점검, 게임이 없을 때의 유지)을 지금 낼 수 없는 사유 (없으면 None): 오늘 배경 예열 횟수를 다 썼거나,
    /// 마지막으로 완료한 예열 뒤 서비스가 다시 시작되지도, 범위 목록(`set_fingerprint`)이 바뀌지도, 그 게임의 플레이가 끝나지도 않았을 때입니다.
    pub(super) fn rewarm_request_blocker(&self, game: &str, set_fingerprint: u64) -> Option<&'static str> {
        let state = self.ledger.rewarm(game);
        if state.daily_limit_reached() {
            Some("background_prewarm_daily_limit")
        } else if !state.may_prewarm_again(self.run_start_ft, self.last_play_end_ft.get(game).copied().unwrap_or(0), set_fingerprint) {
            Some("rewarm_done_since_last_play")
        } else {
            None
        }
    }

    /// 예열이 끝까지 갔을 때: 마지막 완료 시각과 범위 목록 지문을 적습니다. 배경 예열이면 오늘 횟수에도 세고, 플레이 직전 예열이면 세지 않습니다(완료 시각은 둘 다 갱신).
    pub(super) fn note_prewarm_ended(&mut self, game: &str, set_fingerprint: u64, before_play: bool) {
        self.ledger.rewarm_mut(game).note_prewarm_end(filetime_now(), set_fingerprint, before_play);
        self.save_ledger();
    }

    /// 디스크가 바빠 여러 번 멈추다 요청이 끝난 배경 예열: 오늘 횟수에만 세고 완료로 기록하지 않습니다.
    pub(super) fn note_background_prewarm_unfinished(&mut self, game: &str) {
        self.ledger.rewarm_mut(game).note_unfinished_attempt();
        self.save_ledger();
    }

    /// 그 게임의 플레이가 끝났음을 적습니다: 그 뒤에는 그 게임의 배경 재예열만 한 번 다시 허용됩니다. 다른 게임의 재예열에는 영향이 없습니다.
    pub(super) fn note_play_end_for_rewarm(&mut self, game: &str) {
        self.last_play_end_ft.insert(game.to_string(), filetime_now());
    }

    /// 예열·캐시 점검이 끝났을 때 개별 로그 줄을 남길지 정합니다. `reason` 은 `disk_busy` 로 멈춘 사유이고, 다른 결과이면 None 입니다.
    /// 같은 게임·작업이 같은 사유로 이어서 열 번째 멈추면 요약 시작 줄만 남기고, 그 뒤 같은 사유의 개별 줄은 줄입니다.
    /// 다른 결과가 나와 이어짐이 끝나면 그 묶음의 요약 줄을 한 번 남깁니다. 개별 줄을 남겨야 하면 true.
    pub(super) fn note_stop_streak(&mut self, game: &str, action: WaitAction, reason: Option<&str>, read_bytes: u64) -> bool {
        let key = (game.to_string(), action);
        let continues = self.stop_streaks.get(&key).zip(reason).is_some_and(|(streak, now)| streak.reason == now);
        let ended = if continues { None } else { self.stop_streaks.remove(&key) };
        if let Some(done) = ended.filter(|done| done.count >= BUSY_STOP_LOG_STREAK) {
            self.log(&format!("{game}: {} stopped {} times in a row ({}), read {} KiB in total; the streak ended", action.label(), done.count, done.reason, done.read_bytes >> 10));
        }
        let Some(reason) = reason else { return true };
        let streak = self.stop_streaks.entry(key).or_insert_with(|| StopStreak { reason: reason.to_string(), count: 0, read_bytes: 0 });
        streak.count = streak.count.saturating_add(1);
        streak.read_bytes = streak.read_bytes.saturating_add(read_bytes);
        let count = streak.count;
        if count == BUSY_STOP_LOG_STREAK {
            self.log(&format!("{game}: {} stopped {count} times in a row ({reason}); individual lines are suppressed until it ends", action.label()));
        }
        count < BUSY_STOP_LOG_STREAK
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::stop::StopSignal;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("astercache_resident_rewarm_{}_{}", tag, std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn log_text(engine: &Engine) -> String {
        std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default()
    }

    #[test]
    fn the_busy_retry_wait_of_a_request_grows_and_starts_over_after_a_walk_that_read_16_mib() {
        let dir = temp_dir("retry");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let general: Option<String> = None;
        engine.enqueue_warm(Some("A".to_string()), 0);
        let a = Some("A".to_string());
        let waits: Vec<u64> = [0, 0, 0, 0, 0].iter().map(|&read| engine.busy_retry_delay(&a, read)).collect();
        assert_eq!(waits, [5_000, 10_000, 20_000, 40_000, 60_000]);
        assert_eq!(engine.busy_retry_delay(&a, 16 * MIB), 5_000, "16 MiB 이상 읽고 멈췄으면 5초부터 다시");
        assert_eq!(engine.busy_retry_delay(&a, 0), 10_000);
        assert_eq!(engine.busy_retry_delay(&general, 0), 5_000, "게임 요청과 일반 요청은 따로 셈");
        assert_eq!(engine.busy_retry_delay(&Some("none".to_string()), 0), BUSY_RETRY_MS, "요청이 없으면 60초");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_request_is_blocked_by_the_daily_count_and_after_a_completed_prewarm_until_a_new_run_list_or_play() {
        let dir = temp_dir("blocker");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        assert_eq!(engine.rewarm_request_blocker("A", 1), None, "기록이 없으면 허용");
        engine.note_prewarm_ended("A", 1, false);
        assert_eq!(engine.rewarm_request_blocker("A", 1), Some("rewarm_done_since_last_play"));
        assert_eq!(engine.rewarm_request_blocker("B", 1), None, "다른 게임에는 영향 없음");
        // 범위 목록이 바뀌면 다시 허용
        assert_eq!(engine.rewarm_request_blocker("A", 2), None);
        // 마지막 완료 뒤 그 게임의 플레이가 끝나면 다시 허용, 다른 게임의 플레이 끝은 허용하지 않음
        std::thread::sleep(std::time::Duration::from_millis(5));
        engine.note_play_end_for_rewarm("B");
        assert_eq!(engine.rewarm_request_blocker("A", 1), Some("rewarm_done_since_last_play"));
        engine.note_play_end_for_rewarm("A");
        assert_eq!(engine.rewarm_request_blocker("A", 1), None);
        // 다시 완료하면 또 막힘
        std::thread::sleep(std::time::Duration::from_millis(5));
        engine.note_prewarm_ended("A", 1, false);
        assert_eq!(engine.rewarm_request_blocker("A", 1), Some("rewarm_done_since_last_play"));
        // 서비스가 시작되기 전에 끝난 예열은 막지 않음 (재부팅 뒤 캐시가 비었음)
        engine.run_start_ft = filetime_now() + 10_000_000;
        assert_eq!(engine.rewarm_request_blocker("A", 1), None);
        // 오늘 4번을 채우면 막음
        for _ in 0..2 {
            engine.note_prewarm_ended("A", 1, false);
        }
        assert_eq!(engine.rewarm_request_blocker("A", 1), Some("background_prewarm_daily_limit"));
        // 플레이 직전 예열은 오늘 횟수에 세지 않음
        engine.note_prewarm_ended("A", 1, true);
        assert_eq!(engine.ledger.rewarm("A").prewarms_today, 4);
        // 날이 바뀌면 횟수를 지움
        assert!(engine.ledger.roll_day(engine.ledger.day + 1));
        assert_eq!(engine.rewarm_request_blocker("A", 1), None);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_background_request_that_ended_by_disk_busy_counts_for_the_day_but_does_not_block_the_next_one() {
        let dir = temp_dir("unfinished");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.note_background_prewarm_unfinished("A");
        assert_eq!(engine.ledger.rewarm("A").prewarms_today, 1);
        assert_eq!(engine.rewarm_request_blocker("A", 1), None, "완료하지 못했으므로 배경 예열이 다시 허용됨");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_read_total_of_one_request_accumulates_and_a_missing_request_adds_nothing() {
        let dir = temp_dir("read_total");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.enqueue_warm(Some("A".to_string()), 0);
        let a = Some("A".to_string());
        assert_eq!(engine.add_request_read(&a, 3 * MIB), 3 * MIB);
        assert_eq!(engine.add_request_read(&a, 4 * MIB), 7 * MIB, "재시도마다 읽은 양이 쌓여 요청 범위의 2배 상한과 비교됨");
        assert_eq!(engine.add_request_read(&Some("none".to_string()), MIB), 0);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_completed_prewarm_survives_a_restart() {
        let dir = temp_dir("gap_state");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.note_prewarm_ended("A", 5, false);
        drop(engine);
        let engine = Engine::new(dir.clone(), false, &stop).unwrap();
        assert_eq!((engine.ledger.rewarm("A").set_fingerprint, engine.ledger.rewarm("A").prewarms_today), (5, 1));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_tenth_stop_for_the_same_reason_leaves_one_summary_and_the_end_of_the_streak_one_more() {
        let dir = temp_dir("streak");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let reason = Some("disk_busy (other_io)");
        let shown: Vec<bool> = (0..12).map(|_| engine.note_stop_streak("A", WaitAction::Lift, reason, 4096)).collect();
        assert_eq!(shown, [true, true, true, true, true, true, true, true, true, false, false, false], "열 번째부터 개별 줄을 줄임");
        let text = log_text(&engine);
        assert_eq!(text.matches("stopped 10 times in a row (disk_busy (other_io)); individual lines are suppressed").count(), 1, "{text}");
        // 다른 게임·다른 작업은 따로 셈
        assert!(engine.note_stop_streak("B", WaitAction::Lift, reason, 0) && engine.note_stop_streak("A", WaitAction::Probe, reason, 0));
        // 다른 결과가 나오면 묶음의 요약을 한 번 남기고 개별 줄이 돌아옴
        assert!(engine.note_stop_streak("A", WaitAction::Lift, None, 0));
        let text = log_text(&engine);
        assert_eq!(text.matches("A: lifting stopped 12 times in a row (disk_busy (other_io)), read 48 KiB in total; the streak ended").count(), 1, "{text}");
        assert!(engine.note_stop_streak("A", WaitAction::Lift, None, 0));
        assert_eq!(log_text(&engine).matches("the streak ended").count(), 1, "요약은 한 번만");
        // 열 번에 못 미친 묶음은 끝나도 요약을 남기지 않음
        for _ in 0..3 {
            engine.note_stop_streak("B", WaitAction::Lift, reason, 0);
        }
        engine.note_stop_streak("B", WaitAction::Lift, None, 0);
        assert_eq!(log_text(&engine).matches("the streak ended").count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_new_reason_ends_the_old_streak_and_starts_counting_again() {
        let dir = temp_dir("streak_reason");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        for _ in 0..10 {
            engine.note_stop_streak("A", WaitAction::Lift, Some("disk_busy (other_io)"), 0);
        }
        assert!(engine.note_stop_streak("A", WaitAction::Lift, Some("disk_busy (slow_read)"), 0), "다른 사유는 새로 셈");
        assert_eq!(log_text(&engine).matches("the streak ended").count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }
}
