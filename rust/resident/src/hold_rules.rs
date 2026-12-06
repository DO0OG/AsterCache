//! 매핑 유지와 해제의 판단 (R-6, 5.6, 5.8). 시각·가용 메모리·신호를 인자로 받는 순수 코드입니다.

use crate::constants::{AVAIL_MARGIN_MIB, COMMIT_HEADROOM_MIN_MIB, HOLD_DEADLINE_MS, MIB, NO_HOLD_PLAY_LIMIT, RELEASE_HYSTERESIS_MIB};

/// 매핑 유지 플레이 구분: 게임이 실행된 순간 무작위로 반반 배정하고 기록합니다 (5.8). 유지하지 않는 비교용 플레이는 접근한 뷰를 바로 해제합니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Arm {
    Hold,
    NoHold,
}

impl Arm {
    /// 난수 한 바이트의 최하위 비트로 가름.
    pub fn from_random(byte: u8) -> Arm {
        if byte & 1 == 1 {
            Arm::Hold
        } else {
            Arm::NoHold
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Arm::Hold => "hold",
            Arm::NoHold => "no_hold",
        }
    }
}

/// 매핑 유지가 허용된 게임만 플레이를 배정하고, 매핑을 유지하지 않은 플레이가 `NO_HOLD_PLAY_LIMIT`(두 번) 쌓이면 항상 매핑을 유지합니다.
pub fn choose_arm(hold_allowed: bool, no_hold_plays: u32, random_byte: Option<u8>) -> Option<Arm> {
    if !hold_allowed {
        None
    } else if no_hold_plays >= NO_HOLD_PLAY_LIMIT {
        Some(Arm::Hold)
    } else {
        random_byte.map(Arm::from_random)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ReleaseReason {
    /// (가) 첫 긴 로딩 끝.
    LoadEnded,
    /// (나) 첫 프로세스가 실행된 때부터 300초.
    Deadline,
    /// (다) 가용 메모리가 하한 아래로 가서 단계 해제로 유지 중인 것을 모두 해제함.
    LowMemory,
    /// (다) 가용 메모리 조회 실패: 전부 해제함.
    MemoryUnknown,
    /// (다) 시스템의 메모리 부족 알림(`LowMemoryResourceNotification`): 전부 해제함.
    SystemLowMemory,
    /// (다) 커밋 여유(커밋 한도 − 커밋 사용)가 `COMMIT_HEADROOM_MIN_MIB` 아래: 전부 해제함.
    CommitLow,
    /// (라) 게임 종료.
    GameExit,
    /// (마) 계획 파일 오래됨·설정 변경으로 모든 동작을 멈춤.
    PlanIdle,
    /// (마) 새 세대에서 `hold` 가 거짓이 됨.
    HoldDisabled,
    /// (마) 새 세대에서 범위 목록이 바뀜.
    SetChanged,
    /// (마) 업데이트 프로세스가 새로 뜸.
    UpdateProcess,
    /// (마) 범위 목록 파일이 바뀌거나 변경 감시가 끊김.
    FilesChanged,
    /// (R-10) 같은 이름의 프로세스가 여럿이라 어느 것이 게임인지 가를 수 없게 됨.
    Ambiguous,
}

impl ReleaseReason {
    pub fn label(self) -> &'static str {
        match self {
            ReleaseReason::LoadEnded => "load_ended",
            ReleaseReason::Deadline => "deadline_300s",
            ReleaseReason::LowMemory => "low_available_memory",
            ReleaseReason::MemoryUnknown => "available_memory_unknown",
            ReleaseReason::SystemLowMemory => "system_low_memory_signal",
            ReleaseReason::CommitLow => "commit_headroom_low",
            ReleaseReason::GameExit => "game_exit",
            ReleaseReason::PlanIdle => "plan_idle",
            ReleaseReason::HoldDisabled => "hold_disabled",
            ReleaseReason::SetChanged => "set_changed",
            ReleaseReason::UpdateProcess => "update_process",
            ReleaseReason::FilesChanged => "files_changed",
            ReleaseReason::Ambiguous => "ambiguous_game_process",
        }
    }
}

/// 매핑을 유지하기 전과 묶음마다: `가용 >= 하한 + 묶음 + 1,024 MiB`. 조회 실패는 거짓.
pub fn may_grab(available_mib: Option<u64>, bundle_bytes: u64, floor_mib: u64) -> bool {
    available_mib.is_some_and(|avail| avail >= floor_mib + bundle_bytes.div_ceil(MIB) + AVAIL_MARGIN_MIB)
}

/// 게임이 실행된 순간 처음 매핑을 유지할 때 접근하고 유지할 수 있는 양: `가용 − 하한 − 1,024 MiB` (조회 실패는 0). 등급이 높은 쪽부터 이만큼만 유지합니다.
pub fn grab_cap_bytes(available_mib: Option<u64>, floor_mib: u64) -> u64 {
    available_mib.map_or(0, |avail| avail.saturating_sub(floor_mib).saturating_sub(AVAIL_MARGIN_MIB).saturating_mul(MIB))
}

/// 매핑을 유지하는 동안 1초마다 재는 메모리 상태.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct MemoryReading {
    pub available_mib: Option<u64>,
    /// 커밋 한도 − 커밋 사용 (MiB).
    pub commit_headroom_mib: Option<u64>,
    /// 시스템의 메모리 부족 알림이 켜져 있음.
    pub low_memory_signal: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MemoryDecision {
    Keep,
    /// 등급이 낮은 뷰부터 필요한 만큼만 해제함.
    Step,
    /// 유지 중인 것을 모두 해제함.
    All(ReleaseReason),
}

/// 가용 메모리 조회 실패·시스템 부족 알림·커밋 여유 부족은 전부 해제하고, 하한 아래면 단계 해제합니다.
/// `releasing`: 이미 단계 해제 중이면 하한 + 히스테리시스 위로 돌아올 때까지 이어서 해제합니다.
pub fn memory_decision(r: &MemoryReading, floor_mib: u64, releasing: bool) -> MemoryDecision {
    let Some(avail) = r.available_mib else {
        return MemoryDecision::All(ReleaseReason::MemoryUnknown);
    };

    if r.low_memory_signal {
        MemoryDecision::All(ReleaseReason::SystemLowMemory)
    } else if r.commit_headroom_mib.map_or(true, |c| c < COMMIT_HEADROOM_MIN_MIB) {
        MemoryDecision::All(ReleaseReason::CommitLow) // 조회 실패도 전부 해제함
    } else if avail < floor_mib || (releasing && avail < floor_mib + RELEASE_HYSTERESIS_MIB) {
        MemoryDecision::Step
    } else {
        MemoryDecision::Keep
    }
}

/// 매핑을 유지하고 있는 동안 매번 넣는 상황.
#[derive(Debug, Clone, Copy)]
pub struct ReleaseInput {
    pub now_ms: u64,
    /// 그 플레이의 첫 프로세스가 실행된 때 (단조 시계).
    pub play_started_ms: u64,
    pub first_long_load_ended: bool,
    pub game_exited: bool,
    pub plan_idle: bool,
    pub hold_allowed: bool,
    pub set_changed: bool,
    pub update_process_started: bool,
    pub files_changed: bool,
    pub ambiguous: bool,
}

/// 메모리 말고 먼저 도래하는 해제 시점을 가립니다 (메모리는 `memory_decision` 이 먼저 봄). 같은 순간에 겹치면 종료 → (마) → 기한 → 로딩 끝 순으로 사유를 적습니다.
pub fn release_reason(i: &ReleaseInput) -> Option<ReleaseReason> {
    if i.game_exited {
        Some(ReleaseReason::GameExit)
    } else if i.plan_idle {
        Some(ReleaseReason::PlanIdle)
    } else if !i.hold_allowed {
        Some(ReleaseReason::HoldDisabled)
    } else if i.set_changed {
        Some(ReleaseReason::SetChanged)
    } else if i.update_process_started {
        Some(ReleaseReason::UpdateProcess)
    } else if i.files_changed {
        Some(ReleaseReason::FilesChanged)
    } else if i.ambiguous {
        Some(ReleaseReason::Ambiguous)
    } else if i.now_ms.saturating_sub(i.play_started_ms) >= HOLD_DEADLINE_MS {
        Some(ReleaseReason::Deadline)
    } else if i.first_long_load_ended {
        Some(ReleaseReason::LoadEnded)
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn two_no_hold_plays_force_hold_and_earlier_plays_keep_the_random_split() {
        assert_eq!(choose_arm(true, 0, Some(0)), Some(Arm::NoHold));
        assert_eq!(choose_arm(true, 1, Some(0)), Some(Arm::NoHold));
        assert_eq!(choose_arm(true, 2, Some(0)), Some(Arm::Hold));
        assert_eq!(choose_arm(true, 3, Some(0)), Some(Arm::Hold));
        assert_eq!(choose_arm(true, 99, None), Some(Arm::Hold));
        assert_eq!(choose_arm(false, 99, Some(1)), None);
    }

    type Mutator = fn(&mut ReleaseInput);

    fn calm() -> ReleaseInput {
        ReleaseInput {
            now_ms: 100_000,
            play_started_ms: 90_000,
            first_long_load_ended: false,
            game_exited: false,
            plan_idle: false,
            hold_allowed: true,
            set_changed: false,
            update_process_started: false,
            files_changed: false,
            ambiguous: false,
        }
    }

    #[test]
    fn r6_arms_are_split_by_the_random_bit() {
        assert_eq!(Arm::from_random(0), Arm::NoHold);
        assert_eq!(Arm::from_random(1), Arm::Hold);
        assert_eq!(Arm::from_random(254), Arm::NoHold);
        assert_eq!(Arm::from_random(255), Arm::Hold);
    }

    #[test]
    fn r6_nothing_to_release_while_calm() {
        assert_eq!(release_reason(&calm()), None);
    }

    #[test]
    fn r6_each_release_condition_is_reported_with_its_reason() {
        let cases: [(Mutator, ReleaseReason); 7] = [
            (|i| i.first_long_load_ended = true, ReleaseReason::LoadEnded),
            (|i| i.now_ms = i.play_started_ms + HOLD_DEADLINE_MS, ReleaseReason::Deadline),
            (|i| i.game_exited = true, ReleaseReason::GameExit),
            (|i| i.plan_idle = true, ReleaseReason::PlanIdle),
            (|i| i.hold_allowed = false, ReleaseReason::HoldDisabled),
            (|i| i.set_changed = true, ReleaseReason::SetChanged),
            (|i| i.update_process_started = true, ReleaseReason::UpdateProcess),
        ];
        for (mutate, expected) in cases {
            let mut i = calm();
            mutate(&mut i);
            assert_eq!(release_reason(&i), Some(expected));
        }

        let mut i = calm();
        i.files_changed = true;
        assert_eq!(release_reason(&i), Some(ReleaseReason::FilesChanged));
        let mut i = calm();
        i.ambiguous = true;
        assert_eq!(release_reason(&i), Some(ReleaseReason::Ambiguous));
    }

    #[test]
    fn r6_deadline_is_not_reached_one_millisecond_early() {
        let mut i = calm();
        i.now_ms = i.play_started_ms + HOLD_DEADLINE_MS - 1;
        assert_eq!(release_reason(&i), None);
    }

    fn reading(available: Option<u64>) -> MemoryReading {
        MemoryReading { available_mib: available, commit_headroom_mib: Some(8000), low_memory_signal: false }
    }

    #[test]
    fn r6_grab_needs_floor_plus_bundle_plus_margin() {
        assert!(may_grab(Some(4096 + 1 + 1024), MIB, 4096));
        assert!(!may_grab(Some(4096 + 1 + 1024 - 1), MIB, 4096));
        assert!(may_grab(Some(4096 + 2 + 1024), MIB + 1, 4096)); // 묶음은 올림
        assert!(!may_grab(None, MIB, 4096));
        assert!(may_grab(Some(2048 + 1 + 1024), MIB, 2048)); // 하한은 계획 파일이 정함
    }

    #[test]
    fn r6_the_first_grab_is_limited_to_available_minus_floor_minus_margin() {
        assert_eq!(grab_cap_bytes(Some(10_000), 4096), (10_000 - 4096 - 1024) * MIB);
        assert_eq!(grab_cap_bytes(Some(5120), 4096), 0);
        assert_eq!(grab_cap_bytes(Some(100), 4096), 0);
        assert_eq!(grab_cap_bytes(None, 4096), 0);
    }

    #[test]
    fn r6_below_the_floor_steps_down_and_a_step_in_progress_continues_until_the_hysteresis_is_cleared() {
        assert_eq!(memory_decision(&reading(Some(4096)), 4096, false), MemoryDecision::Keep);
        assert_eq!(memory_decision(&reading(Some(4095)), 4096, false), MemoryDecision::Step);
        // 단계 해제 중이 아니면 하한 위의 히스테리시스 구간은 그냥 둠
        assert_eq!(memory_decision(&reading(Some(4096 + RELEASE_HYSTERESIS_MIB - 1)), 4096, false), MemoryDecision::Keep);
        assert_eq!(memory_decision(&reading(Some(4096 + RELEASE_HYSTERESIS_MIB - 1)), 4096, true), MemoryDecision::Step);
        assert_eq!(memory_decision(&reading(Some(4096 + RELEASE_HYSTERESIS_MIB)), 4096, true), MemoryDecision::Keep);
    }

    #[test]
    fn r6_a_failed_lookup_the_system_signal_and_a_thin_commit_release_everything_with_their_own_reason() {
        assert_eq!(memory_decision(&reading(None), 4096, false), MemoryDecision::All(ReleaseReason::MemoryUnknown));
        let signal = MemoryReading { low_memory_signal: true, ..reading(Some(20_000)) };
        assert_eq!(memory_decision(&signal, 4096, false), MemoryDecision::All(ReleaseReason::SystemLowMemory));
        let thin = MemoryReading { commit_headroom_mib: Some(COMMIT_HEADROOM_MIN_MIB - 1), ..reading(Some(20_000)) };
        assert_eq!(memory_decision(&thin, 4096, false), MemoryDecision::All(ReleaseReason::CommitLow));
        let edge = MemoryReading { commit_headroom_mib: Some(COMMIT_HEADROOM_MIN_MIB), ..reading(Some(20_000)) };
        assert_eq!(memory_decision(&edge, 4096, false), MemoryDecision::Keep);
        let unknown_commit = MemoryReading { commit_headroom_mib: None, ..reading(Some(20_000)) };
        assert_eq!(memory_decision(&unknown_commit, 4096, false), MemoryDecision::All(ReleaseReason::CommitLow));
        // 하한 아래이면서 시스템 알림이 있으면 단계로 해제하지 않고 전부 해제함
        let both = MemoryReading { low_memory_signal: true, ..reading(Some(100)) };
        assert_eq!(memory_decision(&both, 4096, false), MemoryDecision::All(ReleaseReason::SystemLowMemory));
    }
}
