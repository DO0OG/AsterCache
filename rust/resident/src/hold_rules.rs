//! 쥐기와 놓기의 판단 (R-6, 5.6, 5.8). 시각·가용 메모리·신호를 인자로 받는 순수 코드입니다.

use crate::constants::{AVAIL_FLOOR_MIB, AVAIL_MARGIN_MIB, HOLD_DEADLINE_MS, MIB, NO_HOLD_PLAY_LIMIT};

/// 매핑 유지 팔: 게임이 뜬 순간 무작위로 반반 배정하고 기록합니다 (5.8). 유지하지 않는 팔은 만진 뷰를 바로 풉니다.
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

/// 쥐기가 허용된 게임만 팔을 배정하고, 쥐지 않은 플레이가 네 번 쌓이면 항상 쥡니다.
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
    /// (나) 첫 프로세스가 뜬 때부터 300초.
    Deadline,
    /// (다) 가용 메모리 < 4,096 MiB 또는 조회 실패.
    LowMemory,
    /// (라) 게임 종료.
    GameExit,
    /// (마) 지시 파일 오래됨·설정 변경으로 모든 동작을 멈춤.
    PlanIdle,
    /// (마) 새 세대에서 `hold` 가 거짓이 됨.
    HoldDisabled,
    /// (마) 새 세대에서 집합이 바뀜.
    SetChanged,
    /// (마) 업데이트 프로세스가 새로 뜸.
    UpdateProcess,
    /// (마) 집합 파일이 바뀌거나 변경 감시가 끊김.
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

/// 쥐기 전과 묶음마다: `가용 >= 4,096 + 묶음 + 1,024 MiB`. 조회 실패는 거짓.
pub fn may_grab(available_mib: Option<u64>, bundle_bytes: u64) -> bool {
    available_mib.is_some_and(|avail| avail >= AVAIL_FLOOR_MIB + bundle_bytes.div_ceil(MIB) + AVAIL_MARGIN_MIB)
}

/// 가용 메모리가 바닥 아래로 내려갔거나 조회가 실패했는가 (쥐는 동안 1초마다 봄).
pub fn below_floor(available_mib: Option<u64>) -> bool {
    available_mib.map_or(true, |avail| avail < AVAIL_FLOOR_MIB)
}

/// 쥐고 있는 동안 매번 넣는 상황.
#[derive(Debug, Clone, Copy)]
pub struct ReleaseInput {
    pub now_ms: u64,
    /// 그 플레이의 첫 프로세스가 뜬 때 (단조 시계).
    pub play_started_ms: u64,
    pub available_mib: Option<u64>,
    pub first_long_load_ended: bool,
    pub game_exited: bool,
    pub plan_idle: bool,
    pub hold_allowed: bool,
    pub set_changed: bool,
    pub update_process_started: bool,
    pub files_changed: bool,
    pub ambiguous: bool,
}

/// 먼저 올 때를 가립니다. 같은 순간에 겹치면 메모리 → 종료 → (마) → 기한 → 로딩 끝 순으로 까닭을 적습니다.
pub fn release_reason(i: &ReleaseInput) -> Option<ReleaseReason> {
    if below_floor(i.available_mib) {
        Some(ReleaseReason::LowMemory)
    } else if i.game_exited {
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
    fn four_no_hold_plays_force_hold_and_earlier_plays_keep_the_random_split() {
        assert_eq!(choose_arm(true, 0, Some(0)), Some(Arm::NoHold));
        assert_eq!(choose_arm(true, 3, Some(0)), Some(Arm::NoHold));
        assert_eq!(choose_arm(true, 4, Some(0)), Some(Arm::Hold));
        assert_eq!(choose_arm(true, 99, None), Some(Arm::Hold));
        assert_eq!(choose_arm(false, 99, Some(1)), None);
    }

    type Mutator = fn(&mut ReleaseInput);

    fn calm() -> ReleaseInput {
        ReleaseInput {
            now_ms: 100_000,
            play_started_ms: 90_000,
            available_mib: Some(8000),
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
        let cases: [(Mutator, ReleaseReason); 9] = [
            (|i| i.first_long_load_ended = true, ReleaseReason::LoadEnded),
            (|i| i.now_ms = i.play_started_ms + HOLD_DEADLINE_MS, ReleaseReason::Deadline),
            (|i| i.available_mib = Some(AVAIL_FLOOR_MIB - 1), ReleaseReason::LowMemory),
            (|i| i.available_mib = None, ReleaseReason::LowMemory),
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
    fn r6_a_drop_below_the_floor_is_released_at_the_next_one_second_check_so_within_two_seconds() {
        // 가용 메모리를 1초마다 보므로 바닥 아래로 내려간 다음 확인에서 곧바로 풂 (한 걸음 1초 + 처리 시간 < 2초)
        let mut i = calm();
        assert_eq!(release_reason(&i), None);
        i.now_ms += crate::constants::PROCESS_SAMPLE_MS;
        i.available_mib = Some(AVAIL_FLOOR_MIB - 1);
        assert_eq!(release_reason(&i), Some(ReleaseReason::LowMemory));
        const { assert!(crate::constants::PROCESS_SAMPLE_MS < 2000) };
    }

    #[test]
    fn r6_deadline_is_not_reached_one_millisecond_early() {
        let mut i = calm();
        i.now_ms = i.play_started_ms + HOLD_DEADLINE_MS - 1;
        assert_eq!(release_reason(&i), None);
    }

    #[test]
    fn r6_low_memory_wins_over_other_reasons() {
        let mut i = calm();
        i.first_long_load_ended = true;
        i.game_exited = true;
        i.available_mib = Some(100);
        assert_eq!(release_reason(&i), Some(ReleaseReason::LowMemory));
    }

    #[test]
    fn r6_grab_needs_floor_plus_bundle_plus_margin() {
        assert!(may_grab(Some(4096 + 1 + 1024), MIB));
        assert!(!may_grab(Some(4096 + 1 + 1024 - 1), MIB));
        assert!(may_grab(Some(4096 + 2 + 1024), MIB + 1)); // 묶음은 올림
        assert!(!may_grab(None, MIB));
    }

    #[test]
    fn r6_below_floor_is_strict_and_a_failed_lookup_counts_as_below() {
        assert!(!below_floor(Some(4096)));
        assert!(below_floor(Some(4095)));
        assert!(below_floor(None));
    }
}
