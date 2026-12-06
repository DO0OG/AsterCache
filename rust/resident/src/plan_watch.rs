//! 계획 파일이 믿을 만한지의 시간 규칙 (R-1, 형식 문서 8절, 5.6·5.7). 시각을 인자로 받는 순수 코드입니다.

use crate::constants::{PLAN_FIRST_MAX_AGE_FT, PLAN_FUTURE_SLACK_FT, PLAN_STALE_MS, STALE_EXIT_CHECKS, STALE_RECHECK_MS};
use crate::plan::ConfigStamp;

/// 이번 확인에서 계획 파일을 읽은 결과 (내용 전체가 아니라 판단에 필요한 값만).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Input {
    Missing,
    /// 읽을 수 없거나 형식 오류.
    Invalid,
    /// 이 서비스가 받지 않는 형식 이름이나 버전 (예: 버전 2): 오래됨으로 세지 않고 받을 수 있는 버전을 기다림.
    Unsupported,
    Plan {
        generation: u64,
        stamped_at_filetime: u64,
        config_stamp: ConfigStamp,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IdleReason {
    NoPlan,
    Invalid,
    /// 받지 않는 버전의 계획 파일이 놓여 있음: 받을 수 있는 버전이 올 때까지 기다림 (스스로 끝내지 않음).
    Unsupported,
    /// 30분 넘게 새로 찍히지 않았거나 처음 읽을 때 너무 오래됨·미래.
    Stale,
    /// `config.json` 의 길이·수정 시각이 계획 파일의 `config_stamp` 와 다름: 새 세대까지 기다림.
    ConfigChanged,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    Active {
        generation: u64,
    },
    /// 모든 기능을 하지 않음 (열린 뷰를 모두 풀고 새 읽기를 하지 않음).
    Idle(IdleReason),
    /// 오래됨이 세 번 이어 확인됨: 서비스를 멈춤으로 알리고 끝냅니다.
    Exit,
}

#[derive(Debug)]
pub struct PlanWatch {
    last_stamp: Option<u64>,
    last_change_ms: u64,
    /// 처음 읽은 계획 파일이 시계 조건을 통과했는가 (통과하지 못한 파일은 새로 찍힐 때까지 받아들이지 않음).
    accepted: bool,
    blocked_generation: Option<u64>,
    stale_since_ms: Option<u64>,
    stale_checks: u32,
    last_stale_check_ms: u64,
}

impl PlanWatch {
    pub fn new(start_ms: u64) -> Self {
        Self { last_stamp: None, last_change_ms: start_ms, accepted: false, blocked_generation: None, stale_since_ms: None, stale_checks: 0, last_stale_check_ms: start_ms }
    }

    /// `now_ms`: 단조 시계, `now_filetime`: UTC. `current_config`: 지금 `config.json` 의 길이·수정 시각 (읽을 수 없으면 None).
    pub fn observe(&mut self, now_ms: u64, now_filetime: u64, input: Input, current_config: Option<ConfigStamp>) -> Verdict {
        // 설치본을 교체한 직후 옛 서비스가 버전 3 을 늦게 찍어도 상주 서비스가 살아 있게: 받지 않는 버전은 오래됨으로 세지 않음
        if input == Input::Unsupported {
            self.stale_since_ms = None;
            self.stale_checks = 0;
            return Verdict::Idle(IdleReason::Unsupported);
        }

        if let Input::Plan { stamped_at_filetime, .. } = input {
            if self.last_stamp != Some(stamped_at_filetime) {
                let first = self.last_stamp.is_none();
                self.last_stamp = Some(stamped_at_filetime);
                self.last_change_ms = now_ms;
                // 처음 읽은 것만 UTC 시계로 거릅니다. 그 뒤의 새로 찍힘은 단조 시계로 바뀐 것을 직접 봤으므로 믿습니다.
                self.accepted = !first || first_read_is_fresh(now_filetime, stamped_at_filetime);
            }
        }

        let stale = !self.accepted && self.last_stamp.is_some() || now_ms.saturating_sub(self.last_change_ms) >= PLAN_STALE_MS;
        if stale {
            return self.on_stale(now_ms);
        }

        self.stale_since_ms = None;
        self.stale_checks = 0;
        match input {
            Input::Missing => Verdict::Idle(IdleReason::NoPlan),
            Input::Invalid => Verdict::Idle(IdleReason::Invalid),
            Input::Unsupported => Verdict::Idle(IdleReason::Unsupported), // 위에서 먼저 걸러짐
            Input::Plan { generation, config_stamp, .. } => {
                if self.blocked_generation != Some(generation) {
                    self.blocked_generation = None;
                }

                if self.blocked_generation.is_none() && current_config != Some(config_stamp) {
                    self.blocked_generation = Some(generation); // 같은 세대에서는 설정이 되돌아와도 풀지 않음
                }

                if self.blocked_generation.is_some() {
                    Verdict::Idle(IdleReason::ConfigChanged)
                } else {
                    Verdict::Active { generation }
                }
            }
        }
    }

    fn on_stale(&mut self, now_ms: u64) -> Verdict {
        match self.stale_since_ms {
            None => {
                self.stale_since_ms = Some(now_ms);
                self.last_stale_check_ms = now_ms;
                self.stale_checks = 0;
            }
            Some(_) if now_ms.saturating_sub(self.last_stale_check_ms) >= STALE_RECHECK_MS => {
                self.last_stale_check_ms = now_ms;
                self.stale_checks += 1;
                if self.stale_checks >= STALE_EXIT_CHECKS {
                    return Verdict::Exit;
                }
            }
            Some(_) => {}
        }

        Verdict::Idle(IdleReason::Stale)
    }
}

/// 서비스 시작 때 처음 읽는 계획 파일: 찍은 지 30분 이내이고 미래로 5분을 넘지 않아야 받아들입니다.
fn first_read_is_fresh(now_filetime: u64, stamped_at_filetime: u64) -> bool {
    if stamped_at_filetime > now_filetime {
        stamped_at_filetime - now_filetime <= PLAN_FUTURE_SLACK_FT
    } else {
        now_filetime - stamped_at_filetime <= PLAN_FIRST_MAX_AGE_FT
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const MIN_MS: u64 = 60_000;
    const MIN_FT: u64 = 600_000_000;
    const NOW_FT: u64 = 134_090_208_000_000_000;
    const CFG: ConfigStamp = ConfigStamp { length: 10, mtime_filetime: 20 };

    fn plan(generation: u64, stamped: u64) -> Input {
        Input::Plan { generation, stamped_at_filetime: stamped, config_stamp: CFG }
    }

    #[test]
    fn r1_first_read_accepts_within_30_minutes_and_5_minutes_ahead() {
        for (age_min, ok) in [(29, true), (30, true), (31, false)] {
            let mut w = PlanWatch::new(0);
            let v = w.observe(0, NOW_FT, plan(1, NOW_FT - age_min * MIN_FT), Some(CFG));
            assert_eq!(v == Verdict::Active { generation: 1 }, ok, "age {age_min} min");
        }

        for (ahead_min, ok) in [(4, true), (5, true), (6, false)] {
            let mut w = PlanWatch::new(0);
            let v = w.observe(0, NOW_FT, plan(1, NOW_FT + ahead_min * MIN_FT), Some(CFG));
            assert_eq!(v == Verdict::Active { generation: 1 }, ok, "ahead {ahead_min} min");
        }
    }

    #[test]
    fn r1_becomes_stale_30_minutes_after_the_stamp_last_changed_and_recovers_when_it_changes() {
        let mut w = PlanWatch::new(0);
        assert!(matches!(w.observe(0, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Active { .. }));
        assert!(matches!(w.observe(29 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Active { .. }));
        assert_eq!(w.observe(30 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale));
        // 새로 찍히면 UTC 시계 검사 없이 (단조 시계로 바뀐 것을 봤으므로) 바로 되살아남
        assert!(matches!(w.observe(31 * MIN_MS, NOW_FT, plan(1, NOW_FT + 10), Some(CFG)), Verdict::Active { .. }));
    }

    #[test]
    fn r1_exits_after_three_stale_checks_ten_minutes_apart() {
        let mut w = PlanWatch::new(0);
        let _ = w.observe(0, NOW_FT, plan(1, NOW_FT), Some(CFG));
        assert_eq!(w.observe(30 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale)); // 오래됨 판정
        for minutes in [31, 39, 40, 41, 49] {
            assert_eq!(w.observe(minutes * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale), "{minutes}");
        }

        // 40분: 첫 번째 확인, 50분: 두 번째, 60분: 세 번째에 끝남
        assert_eq!(w.observe(50 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale));
        assert_eq!(w.observe(60 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Exit);
    }

    #[test]
    fn r1_a_fresh_stamp_between_checks_resets_the_exit_count() {
        let mut w = PlanWatch::new(0);
        let _ = w.observe(0, NOW_FT, plan(1, NOW_FT), Some(CFG));
        let _ = w.observe(30 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG));
        let _ = w.observe(40 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG));
        assert!(matches!(w.observe(45 * MIN_MS, NOW_FT, plan(1, NOW_FT + 1), Some(CFG)), Verdict::Active { .. }));
        assert_eq!(w.observe(75 * MIN_MS, NOW_FT, plan(1, NOW_FT + 1), Some(CFG)), Verdict::Idle(IdleReason::Stale));
        assert_ne!(w.observe(85 * MIN_MS, NOW_FT, plan(1, NOW_FT + 1), Some(CFG)), Verdict::Exit);
    }

    #[test]
    fn r1_a_too_old_first_read_counts_as_stale_at_once_and_ends_after_three_checks() {
        let mut w = PlanWatch::new(0);
        assert_eq!(w.observe(0, NOW_FT, plan(1, NOW_FT - 60 * MIN_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale));
        let _ = w.observe(10 * MIN_MS, NOW_FT, plan(1, NOW_FT - 60 * MIN_FT), Some(CFG));
        let _ = w.observe(20 * MIN_MS, NOW_FT, plan(1, NOW_FT - 60 * MIN_FT), Some(CFG));
        assert_eq!(w.observe(30 * MIN_MS, NOW_FT, plan(1, NOW_FT - 60 * MIN_FT), Some(CFG)), Verdict::Exit);
    }

    #[test]
    fn r1_revert_to_old_installer_ends_the_service_by_itself() {
        // 5.7: 옛 서비스가 계획 파일을 더는 쓰지 않으면 (파일이 없어지거나 남은 채 낡음) 아무 일도 하지 않고 스스로 끝남.
        for input in [Input::Missing, plan(1, NOW_FT)] {
            let mut w = PlanWatch::new(0);
            let mut exited_at = None;
            for minute in 0..=100 {
                let v = w.observe(minute * MIN_MS, NOW_FT, input, Some(CFG));
                if v == Verdict::Exit {
                    exited_at = Some(minute);
                    break;
                }
            }

            assert_eq!(exited_at, Some(60), "{input:?}");
        }
    }

    #[test]
    fn r1_config_stamp_mismatch_blocks_until_a_new_generation() {
        let mut w = PlanWatch::new(0);
        let changed = ConfigStamp { length: 11, mtime_filetime: 20 };
        assert!(matches!(w.observe(0, NOW_FT, plan(5, NOW_FT), Some(CFG)), Verdict::Active { generation: 5 }));
        assert_eq!(w.observe(MIN_MS, NOW_FT, plan(5, NOW_FT + 1), Some(changed)), Verdict::Idle(IdleReason::ConfigChanged));
        // 설정이 되돌아와도 같은 세대에서는 풀지 않음
        assert_eq!(w.observe(2 * MIN_MS, NOW_FT, plan(5, NOW_FT + 2), Some(CFG)), Verdict::Idle(IdleReason::ConfigChanged));
        // 새 세대는 새 config_stamp 를 담으므로 풀림
        let new_gen = Input::Plan { generation: 6, stamped_at_filetime: NOW_FT + 3, config_stamp: changed };
        assert!(matches!(w.observe(3 * MIN_MS, NOW_FT, new_gen, Some(changed)), Verdict::Active { generation: 6 }));
    }

    #[test]
    fn r1_unreadable_config_counts_as_mismatch() {
        let mut w = PlanWatch::new(0);
        assert_eq!(w.observe(0, NOW_FT, plan(1, NOW_FT), None), Verdict::Idle(IdleReason::ConfigChanged));
    }

    #[test]
    fn r10_an_unaccepted_version_waits_for_an_accepted_one_and_never_counts_toward_the_exit() {
        let mut w = PlanWatch::new(0);
        for minute in 0..=180 {
            assert_eq!(w.observe(minute * MIN_MS, NOW_FT, Input::Unsupported, Some(CFG)), Verdict::Idle(IdleReason::Unsupported), "{minute}");
        }

        // 세 시간 뒤 버전 3 이 새로 찍혀 오면 바로 받음
        let late = NOW_FT + 180 * MIN_FT;
        assert!(matches!(w.observe(181 * MIN_MS, late, plan(1, late), Some(CFG)), Verdict::Active { generation: 1 }));
    }

    #[test]
    fn r10_a_stale_version_3_plan_still_ends_the_service_but_an_unaccepted_one_in_between_resets_the_count() {
        let mut w = PlanWatch::new(0);
        let _ = w.observe(0, NOW_FT, plan(1, NOW_FT), Some(CFG));
        assert_eq!(w.observe(30 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale));
        let _ = w.observe(40 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG));
        let _ = w.observe(50 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)); // 두 번째 확인
                                                                            // 받지 않는 버전이 끼면 센 횟수를 지움: 같은 오래된 버전 3 이 돌아와도 처음부터 다시 셈
        assert_eq!(w.observe(55 * MIN_MS, NOW_FT, Input::Unsupported, Some(CFG)), Verdict::Idle(IdleReason::Unsupported));
        assert_eq!(w.observe(60 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Idle(IdleReason::Stale));
        assert_ne!(w.observe(70 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Exit);
        assert_ne!(w.observe(80 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Exit);
        assert_eq!(w.observe(90 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Exit);
    }

    #[test]
    fn r1_missing_or_invalid_plan_does_nothing() {
        let mut w = PlanWatch::new(0);
        assert_eq!(w.observe(0, NOW_FT, Input::Missing, Some(CFG)), Verdict::Idle(IdleReason::NoPlan));
        assert_eq!(w.observe(MIN_MS, NOW_FT, Input::Invalid, Some(CFG)), Verdict::Idle(IdleReason::Invalid));
        assert!(matches!(w.observe(2 * MIN_MS, NOW_FT, plan(1, NOW_FT), Some(CFG)), Verdict::Active { .. }));
    }
}
