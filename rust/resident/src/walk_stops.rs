//! 단계(예열·캐시 점검·게임 시작 시 접근) 도중과 시작 전의 멈춤 판단 (R-2·R-5·R-9·R-10). 운영체제를 부르지 않는 순수 코드입니다.
//! 서비스가 상태(프로세스 표본·알림·가용 메모리)를 모아 `Signals` 로 넘기면 어떤 사유로 멈출지 돌려줍니다.

use crate::touch_walk::StopReason;

/// 단계의 종류: 게임이 실행된 순간의 게임 시작 시 접근, 게임이 실행 중이 아닐 때의 읽기.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Start,
    Idle,
}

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

/// 이번 확인에서 프로세스 표본이 어떠했는가.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum SampleState {
    /// 표본을 뜰 때가 아님: 가장 최근의 완전한 표본이 기준.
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
    /// 등록 게임이 하나라도 실행 중임 (게임이 실행 중이 아닐 때의 단계용).
    pub game_active: bool,
    /// 그 게임의 플레이 종료(20초 유예가 지남)가 이미 알려짐.
    pub play_ended: bool,
    /// 가장 최근의 완전한 표본에 그 게임의 프로세스가 하나도 없음 (20초 유예를 기다리지 않음).
    pub game_absent: bool,
    /// 같은 이름의 프로세스가 여럿이라 어느 것이 게임인지 가를 수 없음.
    pub ambiguous: bool,
    pub overlap: bool,
    /// 게임이 실행된 순간의 게임 시작 시 접근만: 그 게임의 업데이트 프로세스 사건이 쌓임.
    pub update_process: bool,
    /// 게임 프로세스 읽기 누계가 최근 5초에 80 MiB 를 넘음.
    pub big_read: bool,
    /// 그 게임의 범위 목록 파일 변경 알림이나 감시 실패.
    pub files_changed: bool,
    pub plan_changed: bool,
    pub deadline: bool,
    /// 가용 < 하한 + 다음 묶음 + 1,024 MiB.
    pub memory_low: bool,
    /// 가용 메모리를 조회하지 못함 (시스템 부족 알림 조회 실패 포함).
    pub memory_unknown: bool,
    /// 시스템의 메모리 부족 알림이 켜졌거나 커밋 여유가 모자람 (매핑을 유지하는 동안의 긴급 판정과 같은 `memory_decision`): 게임이 실행된 순간의 게임 시작 시 접근만 봄.
    pub memory_emergency: bool,
}

/// 묶음(표본)을 시작하기 전마다 부릅니다. 파일이 바뀔 수 있다는 신호는 다른 모든 것보다 앞서 (열린 뷰를 바로 해제할 수 있게),
/// 그다음 "게임의 유무를 모름" 을 게임이 실행 중이 아닐 때의 단계가 시작되지 않을 사유로, 시스템 메모리 압박, 게임 쪽 사유, 마지막이 메모리 여유입니다.
pub fn stop_reason(kind: Kind, s: &Signals) -> Option<StopReason> {
    if s.service_stopping {
        return Some(StopReason::ServiceStopping);
    }

    if kind == Kind::Start && s.update_process {
        return Some(StopReason::UpdateProcess);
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

    // 시스템 압박은 게임 쪽 사유보다 앞: 어느 것이든 만든 뷰를 유지하지 않고 바로 해제하게 함
    if s.memory_emergency {
        return Some(StopReason::MemoryEmergency);
    }

    let by_game = match kind {
        Kind::Idle => s.game_active.then_some(StopReason::GameStarted),
        Kind::Start => {
            if s.play_ended {
                Some(StopReason::GameEnded)
            } else if s.game_absent {
                Some(StopReason::GameAbsent)
            } else if s.ambiguous {
                Some(StopReason::Ambiguous)
            } else if s.overlap {
                Some(StopReason::Overlap)
            } else if s.big_read {
                Some(StopReason::GameReadRate)
            } else if s.deadline {
                Some(StopReason::Deadline)
            } else {
                None
            }
        }
    };

    by_game.or_else(|| if s.memory_unknown { Some(StopReason::MemoryUnknown) } else { s.memory_low.then_some(StopReason::LowMemory) })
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

/// 게임이 실행된 순간 게임 시작 시 접근을 시작해도 되는지 가르는 상황 (R-5·R-7·R-8·R-9·R-10).
#[derive(Debug, Clone, Copy)]
pub struct StartGate {
    pub plan_active: bool,
    pub game_in_plan: bool,
    pub ambiguous: bool,
    /// 빠른 종료가 두 번 이어져 다음 정상 플레이까지 일시 중지 (R-7).
    pub actions_paused: bool,
    pub overlap: bool,
    pub start_touch_allowed: bool,
    pub has_set: bool,
    /// 범위 목록 파일 변경 감시가 서 있지 않음.
    pub unwatched: bool,
    /// 범위 목록 파일 변경으로 30분 일시 중지 중.
    pub paused: bool,
    /// 범위 목록 파일 변경 알림이 아직 처리되지 않음.
    pub update_pending: bool,
    /// 시작을 알아챈 표본의 게임 읽기 증가량이 이미 큰 읽기(5초에 80 MiB 초과)임.
    pub big_read_already: bool,
    /// 게임이 실행된 것을 본 뒤 첫 파일을 열기 전에 다시 본 계획 파일이 읽은 것과 다름 (허락이 꺼졌거나 내용이 바뀜): 그 플레이는 게임 시작 시 접근을 하지 않음.
    pub plan_changed: bool,
    /// 게임의 물리 디스크 번호를 앎: 모르면 하루 읽기 예산을 물리 디스크에 매길 수 없어 디스크 읽기를 할 수 있는 게임 시작 시 접근을 하지 않음.
    pub disk_known: bool,
}

/// 게임 시작 시 접근을 하지 않을 사유 (없으면 접근함). 기록의 `no_action_reason` 에 그대로 씁니다.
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
    } else if !g.start_touch_allowed || !g.has_set {
        Some("start_touch_not_allowed_or_no_set")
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
            start_touch_allowed: true,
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
    fn r5_the_start_touch_is_blocked_with_a_recorded_reason_by_each_condition() {
        assert_eq!(start_blocker(&open_gate()), None);
        let cases: [(&str, Mutate<StartGate>); 12] = [
            ("plan_idle", |g| g.plan_active = false),
            ("game_not_in_plan", |g| g.game_in_plan = false),
            ("ambiguous_process", |g| g.ambiguous = true),
            ("paused_after_two_fast_exits", |g| g.actions_paused = true),
            ("overlap", |g| g.overlap = true),
            ("start_touch_not_allowed_or_no_set", |g| g.start_touch_allowed = false),
            ("start_touch_not_allowed_or_no_set", |g| g.has_set = false),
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
    fn r9_a_game_start_seen_with_a_pending_file_change_or_during_the_pause_is_not_touched() {
        let mut g = open_gate();
        g.paused = true; // 범위 목록 파일 변경 알림이 먼저 처리되어 30분 일시 중지가 기록됨
        assert_eq!(start_blocker(&g), Some("update_or_file_change_pause"));
        let mut g = open_gate();
        g.update_pending = true; // 아직 처리되지 않은 변경 알림
        assert_eq!(start_blocker(&g), Some("update_or_file_change_pause"));
    }

    #[test]
    fn r5_a_start_whose_first_sample_is_already_a_big_read_is_not_touched_but_other_blockers_come_first() {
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
        assert_eq!(stop_reason(Kind::Idle, &calm()), None);
        assert_eq!(stop_reason(Kind::Idle, &Signals { sample: SampleState::Unavailable, ..calm() }), Some(StopReason::ProcessSampleUnavailable));
        assert_eq!(stop_reason(Kind::Idle, &Signals { game_active: true, ..calm() }), Some(StopReason::GameStarted));
        assert_eq!(stop_reason(Kind::Idle, &Signals { memory_low: true, ..calm() }), Some(StopReason::LowMemory));
        assert_eq!(stop_reason(Kind::Idle, &Signals { memory_unknown: true, memory_low: true, ..calm() }), Some(StopReason::MemoryUnknown));
        // 표본을 뜰 때가 아니면 가장 최근의 완전한 표본이 기준: 새 신호가 없으면 계속
        assert_eq!(stop_reason(Kind::Idle, &Signals::default()), None);
    }

    #[test]
    fn r5_a_start_walk_stops_at_once_when_the_game_is_absent_without_waiting_for_the_20_second_grace() {
        assert_eq!(stop_reason(Kind::Start, &Signals { game_absent: true, ..calm() }), Some(StopReason::GameAbsent));
        assert_eq!(stop_reason(Kind::Start, &Signals { play_ended: true, game_absent: true, ..calm() }), Some(StopReason::GameEnded));
        // 게임이 없다는 신호는 게임이 실행 중이 아닐 때의 단계가 멈출 사유가 아님 (그 단계는 게임이 실행 중이어야 멈춤)
        assert_eq!(stop_reason(Kind::Idle, &Signals { game_absent: true, ..calm() }), None);
    }

    #[test]
    fn r10_ambiguity_found_during_the_walk_stops_it() {
        assert_eq!(stop_reason(Kind::Start, &Signals { ambiguous: true, ..calm() }), Some(StopReason::Ambiguous));
        assert!(!StopReason::Ambiguous.keeps_views());
    }

    #[test]
    fn r5_the_other_start_conditions_each_stop_with_their_own_reason() {
        for (signals, expected) in [
            (Signals { overlap: true, ..calm() }, StopReason::Overlap),
            (Signals { big_read: true, ..calm() }, StopReason::GameReadRate),
            (Signals { deadline: true, ..calm() }, StopReason::Deadline),
            (Signals { memory_low: true, ..calm() }, StopReason::LowMemory),
            (Signals { memory_unknown: true, ..calm() }, StopReason::MemoryUnknown),
            (Signals { sample: SampleState::Unavailable, ..calm() }, StopReason::ProcessSampleUnavailable),
        ] {
            assert_eq!(stop_reason(Kind::Start, &signals), Some(expected));
        }
    }

    #[test]
    fn r9_an_update_process_stops_only_the_start_touch_not_the_walks_that_run_without_a_game() {
        let both = Signals { update_process: true, ..calm() };
        assert_eq!(stop_reason(Kind::Start, &both), Some(StopReason::UpdateProcess));
        assert_eq!(stop_reason(Kind::Idle, &both), None);
        assert!(!StopReason::UpdateProcess.keeps_views());
    }

    #[test]
    fn r9_change_signals_stop_both_kinds_of_walk_before_anything_else_but_the_service_stop() {
        for kind in [Kind::Start, Kind::Idle] {
            let busy = Signals { game_active: true, game_absent: true, big_read: true, memory_low: true, ..calm() };
            assert_eq!(stop_reason(kind, &Signals { files_changed: true, ..busy }), Some(StopReason::FilesChanged));
            assert_eq!(stop_reason(kind, &Signals { plan_changed: true, ..busy }), Some(StopReason::PlanChanged));
            assert_eq!(stop_reason(kind, &Signals { service_stopping: true, files_changed: true, ..busy }), Some(StopReason::ServiceStopping));
        }

        // 이 사유들은 접근한 뷰를 유지하지 않고 바로 해제하게 함. 범위 목록 파일 변경은 일단 유지하고 호출한 쪽이 바뀐 파일의 뷰만 해제함.
        for reason in [StopReason::PlanChanged, StopReason::ServiceStopping] {
            assert!(!reason.keeps_views());
        }
        assert!(StopReason::FilesChanged.keeps_views());
    }

    #[test]
    fn r6_a_system_memory_emergency_stops_the_start_walk_before_any_game_reason_and_releases_the_views() {
        assert_eq!(stop_reason(Kind::Start, &Signals { memory_emergency: true, ..calm() }), Some(StopReason::MemoryEmergency));
        let busy = Signals { memory_emergency: true, big_read: true, overlap: true, deadline: true, memory_low: true, memory_unknown: true, ..calm() };
        assert_eq!(stop_reason(Kind::Start, &busy), Some(StopReason::MemoryEmergency));
        // 변경 신호와 서비스 멈춤은 여전히 앞
        assert_eq!(stop_reason(Kind::Start, &Signals { files_changed: true, ..busy }), Some(StopReason::FilesChanged));
        assert!(!StopReason::MemoryEmergency.keeps_views());
        // 조회 실패는 긴급과 따로 가려짐 (지금처럼 전부 해제함)
        assert_eq!(stop_reason(Kind::Start, &Signals { memory_unknown: true, ..calm() }), Some(StopReason::MemoryUnknown));
        assert!(!StopReason::MemoryUnknown.keeps_views());
    }

    #[test]
    fn r5_a_changed_plan_or_an_unknown_disk_blocks_before_the_other_start_reasons_that_follow_them() {
        let mut g = open_gate();
        g.plan_changed = true;
        g.start_touch_allowed = false;
        assert_eq!(start_blocker(&g), Some("plan_file_changed_at_start"));
        let mut g = open_gate();
        g.disk_known = false;
        g.unwatched = true;
        assert_eq!(start_blocker(&g), Some("game_disk_unknown"));
    }
}
