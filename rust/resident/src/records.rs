//! 기록할 값의 꼴과 로그 문구 (2.3, 5.5, 5.8). 파일에 쓰는 일은 `store` 가 합니다.

use serde::Serialize;
use std::collections::BTreeMap;

/// 플레이마다 `plays.jsonl` 에 한 줄. 값마다 어떻게 쟀는지를 키 이름에 담았습니다.
#[derive(Debug, Default, Clone, Serialize)]
pub struct PlayRecord {
    pub game: String,
    pub started_at: String,
    pub started_at_filetime: u64,
    /// 이 플레이를 다룬 지시 파일의 세대.
    pub plan_generation: u64,
    /// 매핑 유지 팔 (`hold` 또는 `no_hold`), 팔을 정하지 않았으면 없음.
    pub arm: Option<String>,
    /// 지시 파일 집합의 크기 (MiB).
    pub set_mib: u64,
    /// 게임이 뜬 순간 메모리에 있던 몫: 집합을 만지며 늘어난 하드 폴트로 어림한 읽은 양을 만진 양에서 뺀 값 (0~1, 만지지 못했으면 없음).
    pub resident_share_by_touch_faults: Option<f64>,
    pub touch_bytes: u64,
    pub touch_hard_faults: u64,
    pub touch_seconds: f64,
    pub touch_stop_reason: Option<String>,
    /// 틈에서 읽은 양 (MiB): 만지기가 일으킨 폴트 수 × 64 KiB 로 어림한 값이며 디스크 읽기량을 직접 잰 것이 아님.
    pub gap_read_mib_fault_estimate: f64,
    /// 만진 뒤 쥔 뷰의 매핑 바이트(뷰 길이의 합)와, `QueryWorkingSetEx` 로 본 그 뷰의 페이지 가운데 작업 집합에 실제로 남은 바이트 (따로).
    pub mapped_bytes: u64,
    pub working_set_bytes_after_touch: Option<u64>,
    /// 쥐는 동안 마지막으로 잰 값 (해제를 늦추지 않으려고 풀 때는 재지 않음).
    pub working_set_bytes_last_sampled_while_holding: Option<u64>,
    /// 쥔 양의 최대 (MiB): 만진 뒤 쥔 뷰의 매핑 바이트 (쥔 뒤로는 늘지 않음).
    pub held_peak_mib: u64,
    /// 단계 해제: 가용 메모리가 바닥 아래로 가서 등급이 낮은 뷰부터 푼 묶음 수와 푼 양 (MiB). 풀지 않았으면 0.
    pub staged_release_batches: u32,
    pub staged_released_mib: u64,
    /// 플레이가 끝나거나 전부 놓일 때까지 쥐고 있던 양 (MiB): 전부 놓기 직전의 매핑 바이트.
    pub held_at_end_mib: u64,
    pub held_seconds: f64,
    /// 쥔 것을 전부 놓은 까닭 (쥔 것이 없었으면 없음).
    pub release_reason: Option<String>,
    /// 쥐는 동안 본 가용 메모리의 최소 (MiB)와 그동안 시스템이 페이지 파일에 쓴 바이트.
    pub available_min_mib_while_holding: Option<u64>,
    pub pagefile_written_bytes_while_holding: Option<u64>,
    pub skipped_files: u32,
    pub skipped_reasons: BTreeMap<String, u32>,
    pub fast_exit: bool,
    /// 이 플레이에서 아무것도 하지 않은 까닭 (모호한 프로세스, 빠른 종료 두 번, 겹침, 허락 없음 등).
    pub no_action_reason: Option<String>,
    pub ran_seconds: f64,
}

impl PlayRecord {
    pub fn to_line(&self) -> String {
        serde_json::to_string(self).unwrap_or_else(|e| format!("{{\"error\":\"{e}\"}}"))
    }
}

/// 실제 겹친 읽기·빠짐 확인의 결과 한 줄 (`resident.log`).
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
    fn op_line_reports_direct_read_bytes_cache_status_and_the_stop_reason() {
        let line =
            OpLine { op: "warm", game: "Call of Duty", read_bytes: 5 << 20, cache_hits: 8, cache_misses: 80, seconds: 1.25, stopped_because: "completed", budget_left_bytes: 100 << 20 }.format();
        assert!(line.contains("5120 KiB") && line.contains("cache hits 8") && line.contains("cache misses 80") && line.contains("completed") && line.contains("100 MiB"));
    }
}
