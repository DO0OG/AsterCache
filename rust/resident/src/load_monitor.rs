//! 게임 프로세스의 읽기 누계로 "큰 읽기가 시작됨" 과 "첫 긴 로딩이 끝남" 을 가립니다 (R-5, R-6 (가)).
//! 읽기 누계는 프로세스 입출력 누계(캐시 적중 포함)이며 디스크 읽기량이 아닙니다 (5.6).

use crate::constants::{BIG_READ_BYTES, BIG_READ_WINDOW_MS, LOAD_ACTIVE_BYTES_PER_SEC, LOAD_QUIET_MS, LOAD_READ_MIN_MS};
use std::collections::VecDeque;

#[derive(Debug, Default)]
pub struct LoadMonitor {
    /// 최근 표본의 (시각, 그 표본 사이에 늘어난 읽기 바이트).
    window: VecDeque<(u64, u64)>,
    reading_since_ms: Option<u64>,
    last_active_ms: Option<u64>,
    ended: bool,
}

impl LoadMonitor {
    /// `delta_bytes`: 직전 표본 뒤 게임 프로세스들의 읽기 누계가 늘어난 양, `elapsed_ms`: 직전 표본과의 간격.
    pub fn record(&mut self, now_ms: u64, delta_bytes: u64, elapsed_ms: u64) {
        self.window.push_back((now_ms, delta_bytes));
        while self.window.front().is_some_and(|(t, _)| now_ms.saturating_sub(*t) > BIG_READ_WINDOW_MS) {
            self.window.pop_front();
        }

        let active = elapsed_ms > 0 && u128::from(delta_bytes) * 1000 >= u128::from(LOAD_ACTIVE_BYTES_PER_SEC) * u128::from(elapsed_ms);
        if active {
            self.reading_since_ms.get_or_insert(now_ms.saturating_sub(elapsed_ms));
            self.last_active_ms = Some(now_ms);
        } else if let (Some(since), Some(last)) = (self.reading_since_ms, self.last_active_ms) {
            if now_ms.saturating_sub(last) >= LOAD_QUIET_MS {
                if last.saturating_sub(since) > LOAD_READ_MIN_MS {
                    self.ended = true;
                } else {
                    // 짧은 읽기 한 번은 로딩이 아니었음: 처음부터 다시 셈
                    (self.reading_since_ms, self.last_active_ms) = (None, None);
                }
            }
        }
    }

    /// 최근 5초 동안 읽기 누계가 80 MiB 를 넘었는가 (R-5 의 멈춤 조건).
    pub fn big_read_started(&self) -> bool {
        self.window.iter().map(|(_, b)| *b).sum::<u64>() > BIG_READ_BYTES
    }

    /// 게임 읽기가 20초 넘게 이어진 뒤 15초 조용했는가 (R-6 (가)).
    pub fn first_long_load_ended(&self) -> bool {
        self.ended
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;

    #[test]
    fn r5_big_read_is_over_80_mib_within_5_seconds() {
        let mut m = LoadMonitor::default();
        m.record(1000, 40 * MIB, 1000);
        m.record(2000, 40 * MIB, 1000);
        assert!(!m.big_read_started()); // 정확히 80 MiB 는 넘지 않음
        m.record(3000, MIB, 1000);
        assert!(m.big_read_started());
    }

    #[test]
    fn r5_old_reads_leave_the_window() {
        let mut m = LoadMonitor::default();
        m.record(1000, 100 * MIB, 1000);
        assert!(m.big_read_started());
        m.record(7000, 0, 6000);
        assert!(!m.big_read_started());
    }

    #[test]
    fn r6_load_ends_after_a_long_read_followed_by_15_quiet_seconds() {
        let mut m = LoadMonitor::default();
        for s in 1..=25 {
            m.record(s * 1000, 10 * MIB, 1000);
        }

        for s in 26..=39 {
            m.record(s * 1000, 0, 1000);
            assert!(!m.first_long_load_ended(), "quiet {s}");
        }

        m.record(40_000, 0, 1000); // 마지막 읽기(25초)부터 15초 조용함
        assert!(m.first_long_load_ended());
    }

    #[test]
    fn r6_a_pause_shorter_than_15_seconds_does_not_end_the_load() {
        let mut m = LoadMonitor::default();
        for s in 1..=10 {
            m.record(s * 1000, 10 * MIB, 1000);
        }

        for s in 11..=20 {
            m.record(s * 1000, 0, 1000);
        }

        for s in 21..=40 {
            m.record(s * 1000, 10 * MIB, 1000);
        }

        assert!(!m.first_long_load_ended());
        for s in 41..=55 {
            m.record(s * 1000, 0, 1000);
        }

        assert!(m.first_long_load_ended());
    }

    #[test]
    fn r6_a_short_read_burst_is_not_a_first_long_load() {
        let mut m = LoadMonitor::default();
        for s in 1..=10 {
            m.record(s * 1000, 10 * MIB, 1000);
        }

        for s in 11..=40 {
            m.record(s * 1000, 0, 1000);
        }

        assert!(!m.first_long_load_ended());
    }

    #[test]
    fn slow_reads_below_1_mib_per_second_are_not_reading() {
        let mut m = LoadMonitor::default();
        for s in 1..=60 {
            m.record(s * 1000, 100 * 1024, 1000);
        }

        assert!(!m.first_long_load_ended() && m.reading_since_ms.is_none());
    }
}
