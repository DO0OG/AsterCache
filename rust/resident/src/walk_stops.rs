//! 단계(예열·캐시 점검) 도중과 게임 중 다시 읽기 시작 전의 멈춤 판단 (R-2·R-5·R-9·R-10). 운영체제를 부르지 않는 순수 코드입니다.
//! 서비스가 상태(프로세스 표본·알림·가용 메모리)를 모아 `Signals` 로 넘기면 어떤 사유로 멈출지 돌려줍니다.

use crate::guarded_walk::StopReason;
use crate::warm_rules::ForeignRates;

/// 예열·캐시 점검이 `disk_busy` 로 멈추거나 시작을 미룰 때의 사유: 다른 프로그램의 디스크 읽기·쓰기(100 ms 표본 창),
/// 디스크 관측(800 ms 관측에서 바쁨), 느린 읽기(250 ms 이상 두 번).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum BusyCause {
    OtherIo,
    Observation,
    /// 순회 중 디스크 관측이 실패함 (바쁨 판정이 아님).
    ObservationFailed,
    SlowRead,
}

impl BusyCause {
    pub fn label(self) -> &'static str {
        match self {
            Self::OtherIo => "other_io",
            Self::Observation => "observation",
            Self::ObservationFailed => "observation_failed",
            Self::SlowRead => "slow_read",
        }
    }
}

/// 로그 줄에 쓸 멈춘 사유: `disk_busy` 에는 사유를 괄호로 붙입니다 (예: `disk_busy (other_io)`).
pub fn stop_label(stop: StopReason, cause: Option<BusyCause>) -> String {
    match (stop, cause) {
        (StopReason::DiskBusy, Some(cause)) => format!("{} ({})", stop.label(), cause.label()),
        _ => stop.label().to_string(),
    }
}

/// `stop_label` 에, 다른 프로그램의 입출력 때문에 멈췄으면 판정에 쓴 측정값(창에서의 다른 읽기·쓰기 속도와 창 길이)을 붙입니다.
pub fn stop_label_with_load(stop: StopReason, cause: Option<BusyCause>, load: Option<ForeignRates>) -> String {
    let label = stop_label(stop, cause);
    match (stop, cause, load) {
        (StopReason::DiskBusy, Some(BusyCause::OtherIo), Some(rates)) => format!("{label}: {}", rates.label()),
        _ => label,
    }
}

/// 이번 확인에서 프로세스 표본이 어떠했는가.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum SampleState {
    /// 표본을 수집할 때가 아님: 가장 최근의 완전한 표본이 기준.
    #[default]
    NotDue,
    /// 방금 완전한 표본을 받음.
    Fresh,
    /// 표본이 실패하거나 불완전함: 게임의 유무를 알 수 없음.
    Unavailable,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Signals {
    pub service_stopping: bool,
    pub sample: SampleState,
    /// 등록 게임이 하나라도 실행 중임.
    pub game_active: bool,
    /// 그 게임의 범위 목록 파일 변경 알림이나 감시 실패.
    pub files_changed: bool,
    pub plan_changed: bool,
    /// 가용 < 하한 + 다음 묶음 + 1,024 MiB.
    pub memory_low: bool,
    /// 가용 메모리를 조회하지 못함.
    pub memory_unknown: bool,
}

/// 묶음(표본)을 시작하기 전마다 부릅니다. 파일이 바뀔 수 있다는 신호는 다른 모든 것보다 앞서,
/// 그다음 "게임의 유무를 모름" 을 단계가 시작되지 않을 사유로, 게임이 실행됨, 마지막이 메모리 여유입니다.
pub fn stop_reason(s: &Signals) -> Option<StopReason> {
    if s.service_stopping {
        return Some(StopReason::ServiceStopping);
    }

    if s.files_changed {
        return Some(StopReason::FilesChanged);
    }

    if s.plan_changed {
        return Some(StopReason::PlanChanged);
    }

    if s.sample == SampleState::Unavailable {
        return Some(StopReason::ProcessSampleUnavailable);
    }

    if s.game_active {
        return Some(StopReason::GameStarted);
    }

    if s.memory_unknown {
        Some(StopReason::MemoryUnknown)
    } else {
        s.memory_low.then_some(StopReason::LowMemory)
    }
}

/// 게임이 실행 중이 아닐 때의 단계(예열·캐시 점검)를 시작해도 되는 상황인가.
#[derive(Debug, Clone, Copy)]
pub struct IdleGate {
    /// 이번 확인에서 완전한 프로세스 표본을 받았는가 (실패하거나 불완전하면 "게임이 없음" 이 아니라 "모름").
    pub sampled: bool,
    /// 추적기가 완전한 표본을 한 번이라도 받았는가.
    pub tracker_observed: bool,
    pub game_active: bool,
    pub play_in_progress: bool,
    pub plan_active: bool,
    pub stopping: bool,
    /// 그 게임의 범위 목록 파일 변경 감시가 서 있는가 (못 세웠거나 실패했으면 변경을 알 수 없음).
    pub watched: bool,
    /// 그 게임이 범위 목록 파일 변경으로 일시 중지 중인가.
    pub paused: bool,
    /// 그 게임의 범위 목록 파일 변경 알림이 아직 처리되지 않고 쌓여 있는가.
    pub update_pending: bool,
}

pub fn idle_may_start(g: &IdleGate) -> bool {
    g.sampled && g.tracker_observed && !g.game_active && !g.play_in_progress && g.plan_active && !g.stopping && g.watched && !g.paused && !g.update_pending
}

/// 게임이 실행된 순간 게임 중 다시 읽기를 시작해도 되는지 가르는 상황 (R-5·R-7·R-8·R-9·R-10).
#[derive(Debug, Clone, Copy)]
pub struct StartGate {
    pub plan_active: bool,
    pub game_in_plan: bool,
    pub ambiguous: bool,
    /// 빠른 종료가 두 번 이어져 다음 정상 플레이까지 일시 중지 (R-7).
    pub actions_paused: bool,
    pub overlap: bool,
    /// 그 게임의 예열 허락 (`idle_warm`): 예열한 범위만 다시 읽으므로 같은 허락을 따릅니다.
    pub keep_allowed: bool,
    pub has_set: bool,
    /// 범위 목록 파일 변경 감시가 서 있지 않음.
    pub unwatched: bool,
    /// 범위 목록 파일 변경으로 30분 일시 중지 중.
    pub paused: bool,
    /// 범위 목록 파일 변경 알림이 아직 처리되지 않음.
    pub update_pending: bool,
    /// 시작을 알아챈 표본의 게임 읽기 증가량이 이미 큰 읽기(5초에 80 MiB 초과)임.
    pub big_read_already: bool,
    /// 게임이 실행된 것을 본 뒤 첫 파일을 열기 전에 다시 본 계획 파일이 읽은 것과 다름 (허락이 꺼졌거나 내용이 바뀜): 그 플레이는 다시 읽지 않음.
    pub plan_changed: bool,
    /// 게임의 물리 디스크 번호를 앎: 모르면 하루 읽기 예산을 물리 디스크에 매길 수 없어 디스크 읽기를 할 수 있는 다시 읽기를 하지 않음.
    pub disk_known: bool,
}

/// 게임 중 다시 읽기를 하지 않을 사유 (없으면 함). 기록의 `no_action_reason` 에 그대로 씁니다.
pub fn start_blocker(g: &StartGate) -> Option<&'static str> {
    if !g.plan_active {
        Some("plan_idle")
    } else if g.plan_changed {
        Some("plan_file_changed_at_start")
    } else if !g.game_in_plan {
        Some("game_not_in_plan")
    } else if g.ambiguous {
        Some("ambiguous_process")
    } else if g.actions_paused {
        Some("paused_after_two_fast_exits")
    } else if g.overlap {
        Some("overlap")
    } else if !g.keep_allowed || !g.has_set {
        Some("prewarm_not_allowed_or_no_set")
    } else if !g.disk_known {
        Some("game_disk_unknown")
    } else if g.unwatched {
        Some("file_change_watch_unavailable")
    } else if g.paused || g.update_pending {
        Some("update_or_file_change_pause")
    } else if g.big_read_already {
        Some("game_read_rate_already_high")
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn disk_busy_stop_labels_carry_their_cause_and_other_stops_do_not() {
        assert_eq!(stop_label(StopReason::DiskBusy, Some(BusyCause::OtherIo)), "disk_busy (other_io)");
        assert_eq!(stop_label(StopReason::DiskBusy, Some(BusyCause::Observation)), "disk_busy (observation)");
        assert_eq!(stop_label(StopReason::DiskBusy, Some(BusyCause::SlowRead)), "disk_busy (slow_read)");
        assert_eq!(stop_label(StopReason::DiskBusy, Some(BusyCause::ObservationFailed)), "disk_busy (observation_failed)");
        assert_eq!(stop_label(StopReason::DiskBusy, None), "disk_busy");
        assert_eq!(stop_label(StopReason::Completed, Some(BusyCause::OtherIo)), "completed");
    }

    type Mutate<T> = fn(&mut T);

    fn open_gate() -> StartGate {
        StartGate {
            plan_active: true,
            game_in_plan: true,
            ambiguous: false,
            actions_paused: false,
            overlap: false,
            keep_allowed: true,
            has_set: true,
            unwatched: false,
            paused: false,
            update_pending: false,
            big_read_already: false,
            plan_changed: false,
            disk_known: true,
        }
    }

    #[test]
    fn r5_the_cache_only_re_read_is_blocked_with_a_recorded_reason_by_each_condition() {
        assert_eq!(start_blocker(&open_gate()), None);
        let cases: [(&str, Mutate<StartGate>); 12] = [
            ("plan_idle", |g| g.plan_active = false),
            ("game_not_in_plan", |g| g.game_in_plan = false),
            ("ambiguous_process", |g| g.ambiguous = true),
            ("paused_after_two_fast_exits", |g| g.actions_paused = true),
            ("overlap", |g| g.overlap = true),
            ("prewarm_not_allowed_or_no_set", |g| g.keep_allowed = false),
            ("prewarm_not_allowed_or_no_set", |g| g.has_set = false),
            ("file_change_watch_unavailable", |g| g.unwatched = true),
            ("update_or_file_change_pause", |g| g.update_pending = true),
            ("game_read_rate_already_high", |g| g.big_read_already = true),
            ("plan_file_changed_at_start", |g| g.plan_changed = true),
            ("game_disk_unknown", |g| g.disk_known = false),
        ];
        for (reason, mutate) in cases {
            let mut g = open_gate();
            mutate(&mut g);
            assert_eq!(start_blocker(&g), Some(reason));
        }
    }

    #[test]
    fn r9_a_game_start_seen_with_a_pending_file_change_or_during_the_pause_does_not_start_the_re_read() {
        let mut g = open_gate();
        g.paused = true; // 범위 목록 파일 변경 알림이 먼저 처리되어 30분 일시 중지가 기록됨
        assert_eq!(start_blocker(&g), Some("update_or_file_change_pause"));
        let mut g = open_gate();
        g.update_pending = true; // 아직 처리되지 않은 변경 알림
        assert_eq!(start_blocker(&g), Some("update_or_file_change_pause"));
    }

    #[test]
    fn r5_a_start_whose_first_sample_is_already_a_big_read_does_not_start_the_re_read_but_other_blockers_come_first() {
        let mut g = open_gate();
        g.big_read_already = true;
        g.paused = true;
        assert_eq!(start_blocker(&g), Some("update_or_file_change_pause"));
    }

    fn calm() -> Signals {
        Signals { sample: SampleState::Fresh, ..Signals::default() }
    }

    fn gate() -> IdleGate {
        IdleGate { sampled: true, tracker_observed: true, game_active: false, play_in_progress: false, plan_active: true, stopping: false, watched: true, paused: false, update_pending: false }
    }

    #[test]
    fn r10_idle_work_starts_only_when_the_complete_sample_says_no_game_is_running() {
        assert!(idle_may_start(&gate()));
        let cases: [(&str, Mutate<IdleGate>); 8] = [
            ("failed or incomplete sample", |g| g.sampled = false),
            ("tracker never saw a complete sample", |g| g.tracker_observed = false),
            ("game running", |g| g.game_active = true),
            ("play in progress", |g| g.play_in_progress = true),
            ("plan idle", |g| g.plan_active = false),
            ("service stopping", |g| g.stopping = true),
            ("file watch not standing", |g| g.watched = false),
            ("file change notice pending", |g| g.update_pending = true),
        ];
        for (name, mutate) in cases {
            let mut g = gate();
            mutate(&mut g);
            assert!(!idle_may_start(&g), "{name}");
        }

        let mut g = gate();
        g.paused = true;
        assert!(!idle_may_start(&g));
    }

    #[test]
    fn r10_an_idle_walk_stops_when_the_sample_fails_or_a_game_appears() {
        assert_eq!(stop_reason(&calm()), None);
        assert_eq!(stop_reason(&Signals { sample: SampleState::Unavailable, ..calm() }), Some(StopReason::ProcessSampleUnavailable));
        assert_eq!(stop_reason(&Signals { game_active: true, ..calm() }), Some(StopReason::GameStarted));
        assert_eq!(stop_reason(&Signals { memory_low: true, ..calm() }), Some(StopReason::LowMemory));
        assert_eq!(stop_reason(&Signals { memory_unknown: true, memory_low: true, ..calm() }), Some(StopReason::MemoryUnknown));
        // 표본을 수집할 때가 아니면 가장 최근의 완전한 표본이 기준: 새 신호가 없으면 계속
        assert_eq!(stop_reason(&Signals::default()), None);
    }

    #[test]
    fn r9_change_signals_stop_the_walk_before_anything_else_but_the_service_stop() {
        let busy = Signals { game_active: true, memory_low: true, ..calm() };
        assert_eq!(stop_reason(&Signals { files_changed: true, ..busy }), Some(StopReason::FilesChanged));
        assert_eq!(stop_reason(&Signals { plan_changed: true, ..busy }), Some(StopReason::PlanChanged));
        assert_eq!(stop_reason(&Signals { service_stopping: true, files_changed: true, ..busy }), Some(StopReason::ServiceStopping));
    }

    #[test]
    fn a_stop_for_other_io_carries_the_measured_rates_and_other_stops_do_not() {
        let rates = ForeignRates { read_per_s: 1.5 * 1048576.0, write_per_s: 0.25 * 1048576.0, window_ms: 640 };
        assert_eq!(stop_label_with_load(StopReason::DiskBusy, Some(BusyCause::OtherIo), Some(rates)), "disk_busy (other_io): other reads 1.50 MiB/s, writes 0.25 MiB/s, window 640 ms");
        assert_eq!(stop_label_with_load(StopReason::DiskBusy, Some(BusyCause::SlowRead), Some(rates)), "disk_busy (slow_read)");
        assert_eq!(stop_label_with_load(StopReason::DiskBusy, Some(BusyCause::OtherIo), None), "disk_busy (other_io)");
        assert_eq!(stop_label_with_load(StopReason::Completed, None, Some(rates)), "completed");
    }

    #[test]
    fn r5_a_changed_plan_or_an_unknown_disk_blocks_before_the_other_start_reasons_that_follow_them() {
        let mut g = open_gate();
        g.plan_changed = true;
        g.keep_allowed = false;
        assert_eq!(start_blocker(&g), Some("plan_file_changed_at_start"));
        let mut g = open_gate();
        g.disk_known = false;
        g.unwatched = true;
        assert_eq!(start_blocker(&g), Some("game_disk_unknown"));
    }
}
