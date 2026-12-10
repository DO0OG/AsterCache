//! 기록할 값의 꼴과 로그 문구 (2.3, 5.5, 5.8). 파일에 쓰는 일은 `store` 가 합니다.

use serde::Serialize;
use std::collections::BTreeMap;

/// 플레이마다 `plays.jsonl` 에 한 줄. 값마다 어떻게 쟀는지를 키 이름에 담았습니다.
#[derive(Debug, Default, Clone, Serialize)]
pub struct PlayRecord {
    pub game: String,
    pub started_at: String,
    pub started_at_filetime: u64,
    /// 이 플레이를 다룬 계획 파일의 세대.
    pub plan_generation: u64,
    /// 매핑 유지 플레이 구분 (`hold` 또는 `no_hold`), 정하지 않았으면 없음.
    pub arm: Option<String>,
    /// 계획 파일 범위 목록의 크기 (MiB).
    pub set_mib: u64,
    /// 게임이 실행된 순간 메모리에 있던 비율: 범위 목록에 접근하며 늘어난 하드 폴트로 어림한 읽은 양을 접근한 양에서 뺀 값 (0~1, 접근하지 못했으면 없음).
    pub resident_share_by_touch_faults: Option<f64>,
    pub touch_bytes: u64,
    pub touch_hard_faults: u64,
    pub touch_seconds: f64,
    pub touch_stop_reason: Option<String>,
    /// 틈에서 읽은 양 (MiB): 게임 시작 시 접근이 일으킨 폴트 수 × 64 KiB 로 어림한 값이며 디스크 읽기량을 직접 잰 것이 아님.
    pub gap_read_mib_fault_estimate: f64,
    /// 접근한 뒤 유지 중인 뷰의 매핑 바이트(뷰 길이의 합)와, `QueryWorkingSetEx` 로 본 그 뷰의 페이지 가운데 작업 집합에 실제로 남은 바이트 (따로).
    pub mapped_bytes: u64,
    pub working_set_bytes_after_touch: Option<u64>,
    /// 매핑을 유지하는 동안 마지막으로 잰 값 (해제를 늦추지 않으려고 해제할 때는 재지 않음).
    pub working_set_bytes_last_sampled_while_holding: Option<u64>,
    /// 유지한 양의 최대 (MiB): 접근한 뒤 유지 중인 뷰의 매핑 바이트 (유지한 뒤로는 늘지 않음).
    pub held_peak_mib: u64,
    /// 단계 해제: 가용 메모리가 하한 아래로 가서 등급이 낮은 뷰부터 해제한 묶음 수와 해제한 양 (MiB). 해제하지 않았으면 0.
    pub staged_release_batches: u32,
    pub staged_released_mib: u64,
    /// 플레이가 끝나거나 전부 해제될 때까지 유지하고 있던 양 (MiB): 전부 해제하기 직전의 매핑 바이트.
    pub held_at_end_mib: u64,
    pub held_seconds: f64,
    /// 유지 중인 것을 전부 해제한 사유 (유지 중인 것이 없었으면 없음).
    pub release_reason: Option<String>,
    /// 매핑을 유지하는 동안 본 가용 메모리의 최소 (MiB)와 그동안 시스템이 페이지 파일에 쓴 바이트.
    pub available_min_mib_while_holding: Option<u64>,
    pub pagefile_written_bytes_while_holding: Option<u64>,
    pub skipped_files: u32,
    pub skipped_reasons: BTreeMap<String, u32>,
    pub fast_exit: bool,
    /// 이 플레이에서 아무것도 하지 않은 사유 (모호한 프로세스, 빠른 종료 두 번, 겹침, 허락 없음 등).
    pub no_action_reason: Option<String>,
    pub ran_seconds: f64,
    /// R4 게임 중 다시 읽기: R4 를 켰는지, 멈춘 사유와 우선순위 0~7 합의 마지막 표본.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_started: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_stop_reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_standby_pages_last: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_repurposed_pages_last: Option<u64>,
    /// 부분별 후보·지킨 바이트, 덜어 낸 바이트, 회차·시간·CPU와 oplock/열기/빗나감 계측.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_candidate_r4a1_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_candidate_r4a2_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_candidate_r4c_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_kept_r4a1_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_kept_r4a2_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_kept_r4c_bytes: Option<u64>,
    /// 회차에서 선택한 양(실제 적중량과 구분).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_selected_r4a1_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_selected_r4a2_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_selected_r4c_bytes: Option<u64>,
    /// 완료가 확인된 캐시 적중 바이트.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_cache_hit_bytes: Option<u64>,
    /// 최근 발행 판정에 쓴 기준 대기량과 재사용 증가량.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_s0_bytes_last: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_reused_bytes_last: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_trimmed_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_rounds: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_round_elapsed_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_thread_cpu_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_oplock_rejected: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_oplock_broken: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_open_errors: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_open_failures: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_misses: Option<u32>,
    /// 반환 때 대기 중이거나 오류·짧은 읽기여서 캐시 적중으로 확인되지 않은 요청 수.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_unconfirmed_requests: Option<u32>,
    /// 판정 보류 표본 수: 캐시 적중 기준(0.1 ms)은 넘고 1 ms 미만에 완료된 표본. 크면 적중 기준을 다시 봐야 한다는 신호입니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_undecided_samples: Option<u32>,
    /// 미확인 뒤 같은 범위의 다른 위치에서 표본을 다시 읽은 횟수와, 그중 적중이 확인돼 범위를 계속 읽은 횟수.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_rechecks: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_rechecks_survived: Option<u32>,
    /// 디스크로 간 것으로 분류한 요청의 바이트 합: 하루 디스크 읽기 예산에 청구한 양과 같습니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_miss_request_bytes: Option<u64>,
    /// 일시적인 조건으로 일시 중지한 횟수, 재개한 횟수, 마지막 일시 중지 사유, 일시 중지한 총 시간(초). 옛 기록에는 없습니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_pause_count: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_resume_count: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_last_pause_reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_paused_seconds: Option<f64>,
    /// 밀려난 경계 찾기 횟수, 그것으로 제외한 범위의 바이트 합, 경계 찾기가 디스크로 요청한 바이트. 옛 기록에는 없습니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_search_count: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_search_excluded_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_search_disk_bytes: Option<u64>,
    /// 발행한 요청 바이트의 합: 캐시에서 끝난 것과 디스크로 간 것(`reread_miss_request_bytes`)을 함께 셉니다. 하루 디스크 읽기 예산에는 디스크로 간 것만 청구합니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_requested_bytes: Option<u64>,
    /// 다시 읽기가 켜져 있던 시간(초): 켠 때부터 멈춘 때(멈추지 않았으면 기록한 때)까지.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_active_seconds: Option<f64>,
    /// 회차를 건너뛰거나 취소한 사유별 횟수 (메모리 부족 알림, 페이지 파일 쓰기, 대기 목록 표본 없음·낡음).
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub reread_skipped_reasons: BTreeMap<String, u32>,
    /// 다시 읽기가 켜져 있던 동안 회차 판단 결과별 횟수(기준 표본 다시 잡음, 압박으로 건너뜀, 고를 범위 없음, 최소 간격 대기, 문턱 미달 대기, 발행, 시간 기준 발행).
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub reread_decisions: BTreeMap<String, u32>,
    /// 고를 범위가 없어 건너뛴 마지막 판단 때의 후보 수.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_no_range_candidates_last: Option<u64>,
    /// 게임 중 미스 시간 한도에서 청구한 시간의 합(ms)과, 한도가 채워지기를 기다리느라 일시 중지한 횟수. 옛 기록에는 없습니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_miss_time_charged_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_miss_time_waits: Option<u32>,
    /// 캐시에 있다고 확인된 적이 없어 게임 중 후보에서 뺀 바이트(마지막 판단 때 값)와, 발행한 범위 가운데 확인 뒤 재사용량이 0 인 바이트·0 보다 큰 바이트·목록 크기 이상인 바이트의 합. 옛 기록에는 없습니다.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_unconfirmed_dropped_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_target_zero_reuse_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_target_reused_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_target_late_bytes: Option<u64>,
    /// 확인 뒤 재사용량이 0 인 범위에서 느린 완료로 그 범위의 나머지만 건너뛴 횟수와 그 요청이 청구한 시간(ms).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_zero_reuse_skips: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_zero_reuse_charged_ms: Option<u64>,
    /// 보호 장치가 한 바퀴를 끝낸 횟수와, 한도 대기에서 재개한 뒤 첫 회차의 수.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_lap_guard_ends: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_resume_rounds: Option<u32>,
    /// 이전 플레이에서 되풀이해 읽힌 범위: 계획이 담은 바이트, 후보였던 바이트 합과 실제 고른(유지한) 바이트 합, 캐시에 올라왔는지 확인한 회차·범위 수, 확인에서 적중해 후보로 돌아온 바이트.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_repeat_plan_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_candidate_repeat_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_kept_repeat_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_repeat_check_rounds: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_repeat_check_ranges: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reread_repeat_returned_bytes: Option<u64>,
}

/// 게임 중 회차나 경계 찾기가 끝날 때마다 `reread_rounds.jsonl` 에 한 줄.
#[derive(Debug, Clone, Serialize)]
pub struct RereadRoundLine {
    pub game: String,
    /// 플레이 시작부터의 초.
    pub t_s: f64,
    /// `round`(회차) 또는 `boundary_search`(경계 찾기).
    pub kind: &'static str,
    /// 발행 조건 (`issue`, `issue_by_time`, `issue_first_round`, `issue_resumed_ranges`, `boundary_search`).
    pub trigger: &'static str,
    /// 발행 때의 대기 목록 크기와, 기준 표본 뒤 재사용량 (바이트).
    pub standby_bytes: u64,
    pub reused_bytes: u64,
    /// 고른 범위의 수와 바이트 합.
    pub ranges: u32,
    pub range_bytes: u64,
    pub cache_hit_bytes: u64,
    /// 적중으로 확인되지 않은 요청 수(4 KiB 표본, 본문 요청)와 판정 보류 수.
    pub unconfirmed_samples: u32,
    pub unconfirmed_bodies: u32,
    pub undecided: u32,
    /// 미스 시간 한도에서 청구한 시간과 남은 한도 (ms).
    pub charged_ms: u64,
    pub budget_left_ms: u64,
    /// 요청 완료 시간 분포: 0.1 ms 미만, 0.1~1, 1~10, 10~100, 100 ms 이상의 건수. 반환 때 대기 중이 아니었던 요청과 대기 중이었던 요청을 나눕니다.
    pub completion_sync_ms: [u32; 5],
    pub completion_pending_ms: [u32; 5],
    pub thread_cpu_ms: u64,
    pub elapsed_ms: u64,
    pub stopped: Option<String>,
    pub search_steps: u32,
    pub search_excluded_bytes: u64,
    /// 이 플레이의 제외 목록 크기.
    pub excluded_ranges: u64,
    /// 후보에서 뺀 확인 기록 없는 바이트, 고른 범위 가운데 확인 뒤 재사용량이 0 인 바이트·0 보다 큰 바이트·목록 크기 이상인 바이트.
    pub unconfirmed_dropped_bytes: u64,
    pub target_zero_reuse_bytes: u64,
    pub target_reused_bytes: u64,
    pub target_late_bytes: u64,
    /// 확인 뒤 재사용량이 0 인 범위에서 느린 완료로 건너뛴 횟수와 그 요청이 청구한 시간(ms).
    pub zero_reuse_skips: u32,
    pub zero_reuse_charged_ms: u64,
    /// 한 바퀴의 대상 바이트, 그 바퀴에서 지금까지 처리한 바이트, 보호 장치가 한 바퀴를 끝낸 횟수 (플레이 누계).
    pub lap_target_bytes: u64,
    pub lap_processed_bytes: u64,
    pub lap_guard_ends: u32,
    /// 이 회차가 고른 범위 가운데 이전 플레이에서 되풀이해 읽힌 범위에서 온 바이트와, 이 플레이에서 그 범위에서 지금까지 고른 바이트의 합.
    pub kept_repeat_bytes: u64,
    pub kept_repeat_total_bytes: u64,
    /// 경계 찾기를 하지 않는 때라 연속 미스에서 멈추지 않고 계속 읽은 횟수.
    pub surge_continued: u32,
    /// 대기 목록의 우선순위(0~7)별 페이지 수와 재사용 누계: 기록만 하고 판정에는 쓰지 않습니다. 조회에 실패하면 없음.
    pub standby_pages_by_priority: Option<[u64; 8]>,
    pub repurposed_pages_by_priority: Option<[u64; 8]>,
}

impl RereadRoundLine {
    pub fn to_line(&self) -> String {
        serde_json::to_string(self).unwrap_or_else(|e| format!("{{\"error\":\"{e}\"}}"))
    }
}

impl PlayRecord {
    pub fn to_line(&self) -> String {
        serde_json::to_string(self).unwrap_or_else(|e| format!("{{\"error\":\"{e}\"}}"))
    }
}

/// 실제 겹친 읽기·캐시 점검의 결과 한 줄 (`resident.log`).
pub struct OpLine<'a> {
    pub op: &'a str,
    pub game: &'a str,
    pub read_bytes: u64,
    pub cache_hits: u64,
    pub cache_misses: u64,
    pub seconds: f64,
    pub stopped_because: &'a str,
    pub budget_left_bytes: u64,
}

impl OpLine<'_> {
    pub fn format(&self) -> String {
        format!(
            "{} {}: read {} KiB, cache hits {}, cache misses {}, {:.1} s, stopped: {}, daily read budget left {} MiB",
            self.op,
            self.game,
            self.read_bytes >> 10,
            self.cache_hits,
            self.cache_misses,
            self.seconds,
            self.stopped_because,
            self.budget_left_bytes >> 20
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn play_record_serializes_every_required_item_under_a_descriptive_key() {
        let line = PlayRecord { game: "Call of Duty".into(), arm: Some("hold".into()), ..PlayRecord::default() }.to_line();
        assert!(!line.contains('\n'));
        let v: serde_json::Value = serde_json::from_str(&line).unwrap();
        for key in [
            "game",
            "started_at",
            "arm",
            "set_mib",
            "resident_share_by_touch_faults",
            "gap_read_mib_fault_estimate",
            "mapped_bytes",
            "held_peak_mib",
            "staged_release_batches",
            "staged_released_mib",
            "held_at_end_mib",
            "working_set_bytes_after_touch",
            "working_set_bytes_last_sampled_while_holding",
            "held_seconds",
            "release_reason",
            "available_min_mib_while_holding",
            "pagefile_written_bytes_while_holding",
            "skipped_files",
            "skipped_reasons",
            "fast_exit",
            "plan_generation",
        ] {
            assert!(v.get(key).is_some(), "missing {key}");
        }
    }

    #[test]
    fn r4_play_record_adds_optional_metrics_without_changing_old_rows() {
        let old = PlayRecord { game: "old".into(), ..PlayRecord::default() }.to_line();
        let old_value: serde_json::Value = serde_json::from_str(&old).unwrap();
        assert!(old_value.get("reread_started").is_none());
        assert!(old_value.get("reread_selected_r4a1_bytes").is_none());

        let record = PlayRecord {
            game: "new".into(),
            reread_started: Some(true),
            reread_stop_reason: Some("game_exit".into()),
            reread_standby_pages_last: Some(42),
            reread_repurposed_pages_last: Some(12),
            reread_selected_r4a1_bytes: Some(10),
            reread_selected_r4a2_bytes: Some(20),
            reread_selected_r4c_bytes: Some(30),
            reread_cache_hit_bytes: Some(40),
            reread_s0_bytes_last: Some(50),
            reread_reused_bytes_last: Some(60),
            reread_open_failures: Some(2),
            reread_requested_bytes: Some(64 * 1024),
            reread_active_seconds: Some(12.5),
            reread_skipped_reasons: BTreeMap::from([("pagefile_write".to_string(), 3)]),
            reread_undecided_samples: Some(4),
            reread_rechecks: Some(3),
            reread_rechecks_survived: Some(2),
            reread_decisions: BTreeMap::from([("threshold_wait".to_string(), 7)]),
            reread_no_range_candidates_last: Some(0),
            reread_pause_count: Some(2),
            reread_resume_count: Some(1),
            reread_last_pause_reason: Some("cancel_completion_over_100ms".into()),
            reread_paused_seconds: Some(180.0),
            reread_search_count: Some(2),
            reread_search_excluded_bytes: Some(3 << 20),
            reread_search_disk_bytes: Some(8192),
            ..PlayRecord::default()
        };
        let value: serde_json::Value = serde_json::from_str(&record.to_line()).unwrap();
        assert_eq!(value["reread_started"], true);
        assert_eq!(value["reread_stop_reason"], "game_exit");
        assert_eq!(value["reread_standby_pages_last"], 42);
        assert_eq!(value["reread_selected_r4a1_bytes"], 10);
        assert_eq!(value["reread_selected_r4a2_bytes"], 20);
        assert_eq!(value["reread_selected_r4c_bytes"], 30);
        assert_eq!(value["reread_cache_hit_bytes"], 40);
        assert_eq!(value["reread_s0_bytes_last"], 50);
        assert_eq!(value["reread_reused_bytes_last"], 60);
        assert_eq!(value["reread_open_failures"], 2);
        assert_eq!(value["reread_requested_bytes"], 64 * 1024);
        assert_eq!(value["reread_active_seconds"], 12.5);
        assert_eq!(value["reread_skipped_reasons"]["pagefile_write"], 3);
        assert_eq!(value["reread_undecided_samples"], 4);
        assert_eq!((value["reread_rechecks"].clone(), value["reread_rechecks_survived"].clone()), (3.into(), 2.into()));
        assert_eq!(value["reread_decisions"]["threshold_wait"], 7);
        assert_eq!(value["reread_no_range_candidates_last"], 0);
        assert_eq!((value["reread_pause_count"].clone(), value["reread_resume_count"].clone(), value["reread_paused_seconds"].clone()), (2.into(), 1.into(), 180.0.into()));
        assert_eq!(value["reread_last_pause_reason"], "cancel_completion_over_100ms");
        assert_eq!((value["reread_search_count"].clone(), value["reread_search_excluded_bytes"].clone(), value["reread_search_disk_bytes"].clone()), (2.into(), (3u64 << 20).into(), 8192.into()));
        assert!(old_value.get("reread_search_count").is_none() && old_value.get("reread_search_disk_bytes").is_none());
        assert!(old_value.get("reread_pause_count").is_none() && old_value.get("reread_paused_seconds").is_none());
        assert!(old_value.get("reread_decisions").is_none() && old_value.get("reread_no_range_candidates_last").is_none());
        assert!(!PlayRecord::default().to_line().contains("reread_skipped_reasons"), "비어 있으면 줄에 넣지 않음");
    }

    #[test]
    fn op_line_reports_direct_read_bytes_cache_status_and_the_stop_reason() {
        let line =
            OpLine { op: "warm", game: "Call of Duty", read_bytes: 5 << 20, cache_hits: 8, cache_misses: 80, seconds: 1.25, stopped_because: "completed", budget_left_bytes: 100 << 20 }.format();
        assert!(line.contains("5120 KiB") && line.contains("cache hits 8") && line.contains("cache misses 80") && line.contains("completed") && line.contains("100 MiB"));
    }

    #[test]
    fn the_round_line_and_the_new_play_fields_are_written_under_descriptive_keys() {
        let line = RereadRoundLine {
            game: "g".into(),
            t_s: 1.5,
            kind: "round",
            trigger: "issue_first_round",
            standby_bytes: 10,
            reused_bytes: 2,
            ranges: 3,
            range_bytes: 4,
            cache_hit_bytes: 5,
            unconfirmed_samples: 6,
            unconfirmed_bodies: 7,
            undecided: 1,
            charged_ms: 8,
            budget_left_ms: 1900,
            completion_sync_ms: [1, 2, 3, 4, 5],
            completion_pending_ms: [5, 4, 3, 2, 1],
            thread_cpu_ms: 9,
            elapsed_ms: 10,
            stopped: Some("miss_time_budget".into()),
            search_steps: 0,
            search_excluded_bytes: 0,
            excluded_ranges: 11,
            unconfirmed_dropped_bytes: 12,
            target_zero_reuse_bytes: 13,
            target_reused_bytes: 14,
            target_late_bytes: 15,
            zero_reuse_skips: 2,
            zero_reuse_charged_ms: 3,
            lap_target_bytes: 100,
            lap_processed_bytes: 40,
            lap_guard_ends: 1,
            kept_repeat_bytes: 16,
            kept_repeat_total_bytes: 17,
            surge_continued: 1,
            standby_pages_by_priority: Some([1; 8]),
            repurposed_pages_by_priority: None,
        }
        .to_line();
        assert!(!line.contains('\n'));
        let v: serde_json::Value = serde_json::from_str(&line).unwrap();
        for key in [
            "game",
            "t_s",
            "kind",
            "trigger",
            "standby_bytes",
            "reused_bytes",
            "ranges",
            "range_bytes",
            "cache_hit_bytes",
            "unconfirmed_samples",
            "unconfirmed_bodies",
            "undecided",
            "charged_ms",
            "budget_left_ms",
            "completion_sync_ms",
            "completion_pending_ms",
            "thread_cpu_ms",
            "elapsed_ms",
            "stopped",
            "excluded_ranges",
            "unconfirmed_dropped_bytes",
            "target_zero_reuse_bytes",
            "target_reused_bytes",
            "target_late_bytes",
            "zero_reuse_skips",
            "zero_reuse_charged_ms",
            "lap_target_bytes",
            "lap_processed_bytes",
            "lap_guard_ends",
            "kept_repeat_bytes",
            "kept_repeat_total_bytes",
            "standby_pages_by_priority",
            "repurposed_pages_by_priority",
        ] {
            assert!(v.get(key).is_some(), "{key}");
        }
        assert_eq!(v["completion_pending_ms"][0], 5);
        let record = PlayRecord { reread_miss_time_charged_ms: Some(120), reread_miss_time_waits: Some(2), ..PlayRecord::default() };
        let value: serde_json::Value = serde_json::from_str(&record.to_line()).unwrap();
        assert_eq!((value["reread_miss_time_charged_ms"].clone(), value["reread_miss_time_waits"].clone()), (120.into(), 2.into()));
        assert!(serde_json::from_str::<serde_json::Value>(&PlayRecord::default().to_line()).unwrap().get("reread_miss_time_waits").is_none(), "옛 기록에는 없음");
        let record = PlayRecord { reread_zero_reuse_skips: Some(4), reread_lap_guard_ends: Some(1), reread_unconfirmed_dropped_bytes: Some(9), ..PlayRecord::default() };
        let value: serde_json::Value = serde_json::from_str(&record.to_line()).unwrap();
        assert_eq!((value["reread_zero_reuse_skips"].clone(), value["reread_lap_guard_ends"].clone(), value["reread_unconfirmed_dropped_bytes"].clone()), (4.into(), 1.into(), 9.into()));
        assert!(serde_json::from_str::<serde_json::Value>(&PlayRecord::default().to_line()).unwrap().get("reread_lap_guard_ends").is_none(), "옛 기록에는 없음");
    }
}
