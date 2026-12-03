//! 게임이 없을 때의 올리기(R-2)를 정하는 규칙: 대상 고르기, 읽을 양, 디스크가 한가한지. 순수 코드입니다.
//! 디스크 한가함 판정은 `Prewarm.DiskGate.cs`·`SystemProbes.cs` 의 `DiskActivity` 를 옮긴 것입니다.

use crate::constants::{
    DISK_BUSY_BYTES_PER_SEC, DISK_BUSY_IDLE_PERCENT, DISK_OBSERVE_EVERY_MS, FOREIGN_BUSY_BYTES_PER_SEC, FOREIGN_WINDOW_MAX_MS, FOREIGN_WINDOW_MIN_MS, MIB, READ_DELAY_LIMIT, READ_DELAY_LIMIT_MS,
    READ_DELAY_WINDOW,
};
use crate::plan::{Game, Plan};
use std::collections::VecDeque;

/// 올릴 게임 하나: 런처가 새로 떴으면 그 런처의 게임, 아니면 가장 최근에 한 게임. 올릴 집합과 `idle_warm` 이 있는 게임 가운데 `usable`(변경 감시가 서 있고 쉬는 중이 아님 등)인 것만 후보입니다.
pub fn choose_target(plan: &Plan, launcher_game: Option<&str>, usable: &dyn Fn(&Game) -> bool) -> Option<usize> {
    let eligible = |i: &usize| plan.games[*i].warm_set().is_some() && usable(&plan.games[*i]);
    if let Some(i) = launcher_game.and_then(|name| plan.game_index(name)).filter(eligible) {
        return Some(i);
    }

    let mut best: Option<(usize, u64)> = None;
    for i in (0..plan.games.len()).filter(eligible) {
        let played = plan.games[i].last_play_end_filetime.unwrap_or(0);
        if best.map_or(true, |(_, b)| played > b) {
            best = Some((i, played));
        }
    }

    best.map(|(i, _)| i)
}

/// 한 표본에 여러 런처가 있으면 올릴 수 있는 게임 중 마지막 플레이가 가장 최근인 게임을 고릅니다.
pub fn choose_launcher_target(plan: &Plan, launcher_games: &[String], usable: &dyn Fn(&Game) -> bool) -> Option<usize> {
    let mut best: Option<(usize, u64)> = None;
    for (i, game) in plan.games.iter().enumerate() {
        if !launcher_games.iter().any(|name| name == &game.name) || game.warm_set().is_none() || !usable(game) {
            continue;
        }

        let played = game.last_play_end_filetime.unwrap_or(0);
        if best.map_or(true, |(_, previous)| played > previous) {
            best = Some((i, played));
        }
    }

    best.map(|(i, _)| i)
}

#[derive(Debug, Default, Clone)]
pub struct DiskReadDelayWindow {
    slow: VecDeque<bool>,
    slow_count: usize,
}

impl DiskReadDelayWindow {
    /// 캐시에 없던 읽기의 지연을 셉니다 (64 KiB 올리기와 4 KiB 빠짐 확인 모두: 크기와 상관없이 250 ms 이상 걸린 읽기는 느린 읽기).
    pub fn observe(&mut self, cache_hit: bool, elapsed_ms: f64) {
        if cache_hit {
            return;
        }

        let slow = elapsed_ms >= READ_DELAY_LIMIT_MS;
        self.slow.push_back(slow);
        self.slow_count += usize::from(slow);
        if self.slow.len() > READ_DELAY_WINDOW {
            self.slow_count -= usize::from(self.slow.pop_front().unwrap_or(false));
        }
    }

    pub fn disk_busy(&self) -> bool {
        self.slow_count >= READ_DELAY_LIMIT
    }
}

/// 읽는 도중 짧은 간격으로 쌓는 표본: 디스크 성능 누계(읽은·쓴 바이트)와 우리가 "디스크 읽기"로 센 바이트의 누계.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LoadSample {
    pub at_ms: u64,
    pub disk_read_bytes: u64,
    pub disk_write_bytes: u64,
    pub own_read_bytes: u64,
}

/// 10초 관측 사이에도 다른 프로그램의 디스크 작업을 알아채는 창. 지난 창(0.5~1초)에서 디스크가 읽은 바이트에서 우리가 센 바이트를 뺀 값과 쓴 바이트의 합이
/// 초당 문턱 이상이면 바쁨입니다 (혼자 읽을 때 디스크 읽기 ÷ 센 바이트가 0.997~1.0005 였으므로 뺀 값은 거의 0).
#[derive(Debug, Default, Clone)]
pub struct ForeignLoadWindow {
    samples: VecDeque<LoadSample>,
}

impl ForeignLoadWindow {
    pub fn clear(&mut self) {
        self.samples.clear();
    }

    /// 새 표본을 더하고 다른 프로그램이 디스크를 쓰고 있는지 돌려줍니다. 창이 0.5초에 못 미치거나 누계가 줄었으면(드라이버가 다시 켜짐) 모름이라 false.
    pub fn push(&mut self, now: LoadSample) -> bool {
        self.push_rate(now).is_some_and(|rate| rate >= FOREIGN_BUSY_BYTES_PER_SEC)
    }

    /// `push` 의 값: 지난 창에서 다른 프로그램이 일으킨 디스크 읽기·쓰기(바이트/초). 판정할 수 없으면 None (문턱을 정하는 실측에도 씁니다).
    pub fn push_rate(&mut self, now: LoadSample) -> Option<f64> {
        self.samples.push_back(now);
        while self.samples.front().is_some_and(|s| now.at_ms.saturating_sub(s.at_ms) > FOREIGN_WINDOW_MAX_MS) {
            self.samples.pop_front();
        }

        let oldest = self.samples.front().copied()?;
        let span_ms = now.at_ms.saturating_sub(oldest.at_ms);
        if span_ms < FOREIGN_WINDOW_MIN_MS {
            return None;
        }

        let (Some(read), Some(write), Some(own)) =
            (now.disk_read_bytes.checked_sub(oldest.disk_read_bytes), now.disk_write_bytes.checked_sub(oldest.disk_write_bytes), now.own_read_bytes.checked_sub(oldest.own_read_bytes))
        else {
            self.samples.clear();
            return None;
        };
        let foreign = read.saturating_sub(own).saturating_add(write);
        Some(foreign as f64 * 1000.0 / span_ms as f64)
    }
}

/// 이번에 읽어도 되는 양의 상한: 집합 크기, 올린 뒤에도 가용 메모리가 바닥(지시 파일의 `hold_floor_mib`) 밑으로 내려가지 않을 양, 오늘 그 디스크에 남은 예산 가운데 가장 작은 값.
/// 가용 메모리를 모르면 0 (읽지 않음).
pub fn warm_allowance(set_bytes: u64, available_mib: Option<u64>, floor_mib: u64, daily_room: u64) -> u64 {
    let headroom = available_mib.map_or(0, |a| a.saturating_sub(floor_mib).saturating_mul(MIB));
    set_bytes.min(headroom).min(daily_room)
}

/// 물리 디스크 하나의 누계 (`IOCTL_DISK_PERFORMANCE`). 시간은 100 ns.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct DiskCounters {
    pub disk_number: u32,
    pub read_bytes: u64,
    pub write_bytes: u64,
    /// 읽기와 쓰기 요청 수의 누계: 쉬는 시간 비율이 믿을 만한 구간인지 가르는 데 씁니다.
    pub requests: u64,
    /// 조회한 순간 처리 중인 요청 수: 구간을 가로지르는 긴 요청은 끝나지 않아 요청 수 누계에 잡히지 않음.
    pub queue_depth: u64,
    pub idle_time: u64,
    pub query_time: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DiskState {
    Idle,
    /// 우리가 읽기를 멈춘 구간에 다른 읽기·쓰기가 보임.
    Busy,
    /// 표본이 모자라거나 이상함: 한가하다고 보지 않습니다.
    Unknown,
}

/// 우리 읽기를 멈춘 구간의 앞뒤 표본으로 판정: 처리량(읽기+쓰기)이 4 MiB/초 이상이거나, 요청이 있었던 디스크의 쉬는 시간 비율이 75% 미만이면 바쁨.
/// 쉬는 시간 누계(`IdleTime`)는 요청이 없는 디스크에서 고르게 늘지 않고 몇 초 주기로 몰아서 늘어나, 읽기·쓰기가 하나도 없는 0.8 초 구간에서도 0~90% 로 읽힙니다
/// (이 PC 의 게임 디스크 실측: 요청·바이트가 모두 0 인 0.8 초 구간 23 개 가운데 19 개가 75% 미만). 그래서 요청이 하나도 없던 구간은 쉬는 시간 비율을 보지 않고 한가함으로 봅니다.
/// 앞뒤 표본 가운데 하나라도 처리 중인 요청(대기열 깊이)이 있으면 요청이 없던 구간으로 보지 않습니다.
/// shortcut: 탐색이 드는 디스크(HDD)인지 가리지 않고 쉬는 시간 비율을 모든 디스크에 적용합니다 (SSD 는 병렬 처리라 한가해도 바쁨으로 읽힐 수 있음). SSD 게임 디스크를 다루게 되면 탐색 비용 조회를 더할 것.
pub fn disk_state(before: &[DiskCounters], after: &[DiskCounters]) -> DiskState {
    if before.is_empty() || before.len() != after.len() {
        return DiskState::Unknown;
    }

    let (mut bytes, mut worst_idle) = (0u64, 100.0f64);
    let mut seconds = 0.0f64;
    for (b, a) in before.iter().zip(after) {
        let (Some(dr), Some(dw), Some(di), Some(dq)) =
            (a.read_bytes.checked_sub(b.read_bytes), a.write_bytes.checked_sub(b.write_bytes), a.idle_time.checked_sub(b.idle_time), a.query_time.checked_sub(b.query_time))
        else {
            return DiskState::Unknown; // 카운터가 줄었거나 다른 디스크 (드라이버가 다시 켜짐)
        };
        let Some(requests) = a.requests.checked_sub(b.requests) else {
            return DiskState::Unknown;
        };
        if a.disk_number != b.disk_number || dq == 0 {
            return DiskState::Unknown;
        }

        bytes = bytes.saturating_add(dr).saturating_add(dw);
        seconds = seconds.max(dq as f64 / 1e7);
        if requests > 0 || a.queue_depth > 0 || b.queue_depth > 0 {
            worst_idle = worst_idle.min((di as f64 / dq as f64 * 100.0).min(100.0));
        }
    }

    if bytes as f64 / seconds >= DISK_BUSY_BYTES_PER_SEC || worst_idle < DISK_BUSY_IDLE_PERCENT {
        DiskState::Busy
    } else {
        DiskState::Idle
    }
}

/// 읽는 도중 마지막 관측 뒤 10초가 지났는가 (그때 읽기를 멈추고 다시 잼).
pub fn observe_due(now_ms: u64, last_observed_ms: u64) -> bool {
    now_ms.saturating_sub(last_observed_ms) >= DISK_OBSERVE_EVERY_MS
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn r2_observe_every_10_seconds() {
        assert!(!observe_due(9_999, 0));
        assert!(observe_due(10_000, 0));
    }

    use crate::plan::parse;
    use serde_json::json;

    fn plan_with(a: (bool, Option<u64>), b: (bool, Option<u64>)) -> Plan {
        let mut v: serde_json::Value = serde_json::from_str(include_str!("../tests/data/plan_v3_example.json")).unwrap();
        let cod_set = v["games"][0]["set"].clone();
        v["games"][1]["set"] = cod_set;
        for (i, (warm, played)) in [a, b].into_iter().enumerate() {
            v["games"][i]["allow"]["idle_warm"] = json!(warm);
            v["games"][i]["last_play_end_filetime"] = json!(played);
        }

        parse(v.to_string().as_bytes()).unwrap()
    }

    #[test]
    fn r2_target_is_the_game_played_most_recently() {
        assert_eq!(choose_target(&plan_with((true, Some(5)), (true, Some(9))), None, &|_| true), Some(1));
        assert_eq!(choose_target(&plan_with((true, Some(9)), (true, Some(5))), None, &|_| true), Some(0));
        assert_eq!(choose_target(&plan_with((true, Some(9)), (true, None)), None, &|_| true), Some(0));
    }

    #[test]
    fn r2_target_skips_games_without_idle_warm_or_set() {
        assert_eq!(choose_target(&plan_with((true, Some(5)), (false, Some(9))), None, &|_| true), Some(0));
        assert_eq!(choose_target(&plan_with((false, Some(5)), (false, Some(9))), None, &|_| true), None);
        let example = parse(include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        assert_eq!(choose_target(&example, None, &|_| true), Some(0)); // VALORANT 은 집합이 없음
    }

    #[test]
    fn r2_target_skips_games_the_caller_cannot_use_such_as_unwatched_or_paused_ones() {
        let plan = plan_with((true, Some(5)), (true, Some(9)));
        assert_eq!(choose_target(&plan, None, &|g| g.name != "VALORANT"), Some(0));
        assert_eq!(choose_target(&plan, Some("VALORANT"), &|g| g.name != "VALORANT"), Some(0)); // 런처의 게임을 쓸 수 없으면 가장 최근 게임
        assert_eq!(choose_target(&plan, None, &|_| false), None);
    }

    #[test]
    fn r2_a_new_launcher_overrides_the_most_recent_game_when_that_game_can_warm() {
        let plan = plan_with((true, Some(5)), (true, Some(9)));
        assert_eq!(choose_target(&plan, Some("Call of Duty"), &|_| true), Some(0));
        let plan = plan_with((false, Some(5)), (true, Some(9)));
        assert_eq!(choose_target(&plan, Some("Call of Duty"), &|_| true), Some(1)); // 그 게임이 올릴 수 없으면 가장 최근 게임
        assert_eq!(choose_target(&plan, Some("unknown"), &|_| true), Some(1));
    }

    #[test]
    fn r2_multiple_launcher_matches_choose_the_most_recent_eligible_game() {
        let plan = plan_with((true, Some(5)), (true, Some(9)));
        let matches = ["Call of Duty".to_string(), "VALORANT".to_string()];
        assert_eq!(choose_launcher_target(&plan, &matches, &|_| true), Some(1));
        assert_eq!(choose_launcher_target(&plan, &matches, &|g| g.name != "VALORANT"), Some(0));
        assert_eq!(choose_launcher_target(&plan, &matches, &|_| false), None);
    }

    #[test]
    fn read_delay_stops_after_two_slow_misses_in_the_latest_64_64k_reads() {
        let mut window = DiskReadDelayWindow::default();
        window.observe(false, READ_DELAY_LIMIT_MS);
        assert!(!window.disk_busy());
        window.observe(true, 500.0);
        assert!(!window.disk_busy());
        window.observe(false, READ_DELAY_LIMIT_MS + 1.0);
        assert!(window.disk_busy());

        for _ in 0..READ_DELAY_WINDOW {
            window.observe(false, 1.0);
        }
        assert!(!window.disk_busy());
        // 4 KiB 빠짐 확인 읽기도 같은 규칙: 느린 읽기 두 번이면 바쁨
        window.observe(false, 500.0);
        assert!(!window.disk_busy());
        window.observe(false, 500.0);
        assert!(window.disk_busy());
    }

    fn sample(at_ms: u64, disk_read: u64, disk_write: u64, own: u64) -> LoadSample {
        LoadSample { at_ms, disk_read_bytes: disk_read, disk_write_bytes: disk_write, own_read_bytes: own }
    }

    #[test]
    fn our_own_reads_alone_never_look_like_another_program() {
        let mut window = ForeignLoadWindow::default();
        // 100 MiB/초로 읽고, 디스크는 우리가 센 것의 1.0005 배(미리 읽기 몫)를 읽음
        for i in 0..40u64 {
            let own = i * 10 * MIB;
            assert!(!window.push(sample(i * 100, own + own / 2000, 0, own)), "false stop at {i}");
        }
    }

    #[test]
    fn a_reader_or_writer_appearing_during_the_read_is_noticed_within_a_second() {
        for (extra_read, extra_write) in [(4 * MIB, 0), (0, 3 * MIB)] {
            // extra_* 는 100 ms 당 늘어나는 양: 초당 40 MiB 읽기 또는 30 MiB 쓰기
            let mut window = ForeignLoadWindow::default();
            let mut noticed_at = None;
            for i in 0..40u64 {
                let late = i.saturating_sub(10);
                let own = i * 10 * MIB;
                let busy = window.push(sample(i * 100, own + late * extra_read, late * extra_write, own));
                if busy && noticed_at.is_none() {
                    noticed_at = Some(i * 100);
                }
            }
            // 1000 ms 에 시작: 1초 안(2000 ms 이전)에 알아챔
            let at = noticed_at.expect("noticed");
            assert!(at > 1000 && at <= 2000, "{at}");
        }
    }

    #[test]
    fn a_window_shorter_than_half_a_second_or_a_counter_that_goes_back_decides_nothing() {
        let mut window = ForeignLoadWindow::default();
        assert!(!window.push(sample(0, 0, 0, 0)));
        assert!(!window.push(sample(400, 400 * MIB, 0, 0))); // 아직 0.4초
        let mut window = ForeignLoadWindow::default();
        window.push(sample(0, 500 * MIB, 0, 0));
        assert!(!window.push(sample(600, 10 * MIB, 0, 0))); // 누계가 줄어듦
    }

    #[test]
    fn r2_allowance_is_the_smallest_of_set_headroom_and_daily_room() {
        assert_eq!(warm_allowance(100 * MIB, Some(10_000), 4096, 1000 * MIB), 100 * MIB);
        assert_eq!(warm_allowance(3000 * MIB, Some(5000), 4096, 4000 * MIB), 904 * MIB); // 5000 - 4096
        assert_eq!(warm_allowance(3000 * MIB, Some(5000), 2048, 4000 * MIB), 2952 * MIB); // 바닥은 지시 파일이 정함
        assert_eq!(warm_allowance(100 * MIB, Some(10_000), 4096, 7 * MIB), 7 * MIB);
        assert_eq!(warm_allowance(100 * MIB, Some(4096), 4096, u64::MAX), 0);
        assert_eq!(warm_allowance(100 * MIB, Some(100), 4096, u64::MAX), 0);
        assert_eq!(warm_allowance(100 * MIB, None, 4096, u64::MAX), 0);
    }

    /// 요청 수는 읽고 쓴 바이트 수와 같다고 둠 (바이트가 있으면 요청도 있음).
    fn disk(read: u64, write: u64, idle_100ns: u64, query_100ns: u64) -> DiskCounters {
        DiskCounters { disk_number: 1, read_bytes: read, write_bytes: write, requests: read + write, queue_depth: 0, idle_time: idle_100ns, query_time: query_100ns }
    }

    #[test]
    fn r2_a_quiet_disk_is_idle() {
        let (b, a) = (disk(0, 0, 0, 0), disk(100 * 1024, 0, 9_900_000, 10_000_000));
        assert_eq!(disk_state(&[b], &[a]), DiskState::Idle);
    }

    #[test]
    fn r2_other_reads_or_writes_above_4_mib_per_second_are_busy() {
        let b = disk(0, 0, 0, 0);
        assert_eq!(disk_state(&[b], &[disk(5 * MIB, 0, 9_900_000, 10_000_000)]), DiskState::Busy);
        assert_eq!(disk_state(&[b], &[disk(0, 5 * MIB, 9_900_000, 10_000_000)]), DiskState::Busy);
        assert_eq!(disk_state(&[b], &[disk(2 * MIB, 2 * MIB - 1, 9_900_000, 10_000_000)]), DiskState::Idle);
    }

    #[test]
    fn r2_a_disk_that_is_working_most_of_the_time_is_busy_even_with_low_throughput() {
        let b = disk(0, 0, 0, 0);
        assert_eq!(disk_state(&[b], &[disk(MIB, 0, 7_400_000, 10_000_000)]), DiskState::Busy);
        assert_eq!(disk_state(&[b], &[disk(MIB, 0, 7_600_000, 10_000_000)]), DiskState::Idle);
    }

    #[test]
    fn r2_a_window_without_any_request_is_idle_whatever_the_idle_time_counter_shows() {
        // 요청도 바이트도 없는데 쉬는 시간 누계가 0 인 구간 (누계가 몰아서 늘어나는 디스크의 실측 모양)
        let b = disk(0, 0, 0, 0);
        assert_eq!(disk_state(&[b], &[disk(0, 0, 0, 8_000_000)]), DiskState::Idle);
        // 요청이 있으면 쉬는 시간 비율을 그대로 봄
        let mut one_request = disk(0, 0, 0, 8_000_000);
        one_request.requests = 1;
        assert_eq!(disk_state(&[b], &[one_request]), DiskState::Busy);
        // 끝난 요청은 없어도 처리 중인 요청이 있으면 (대기열 깊이 1) 쉬는 시간 비율을 그대로 봄
        let mut in_flight = disk(0, 0, 0, 8_000_000);
        in_flight.queue_depth = 1;
        assert_eq!(disk_state(&[b], &[in_flight]), DiskState::Busy);
        let mut in_flight_before = b;
        in_flight_before.queue_depth = 1;
        assert_eq!(disk_state(&[in_flight_before], &[disk(0, 0, 0, 8_000_000)]), DiskState::Busy);
    }

    #[test]
    fn r2_odd_samples_are_unknown_not_idle() {
        let b = disk(10, 10, 10, 10);
        assert_eq!(disk_state(&[], &[]), DiskState::Unknown);
        assert_eq!(disk_state(&[b], &[]), DiskState::Unknown);
        assert_eq!(disk_state(&[b], &[b]), DiskState::Unknown); // 시간이 흐르지 않음
        assert_eq!(disk_state(&[b], &[disk(5, 10, 20, 20)]), DiskState::Unknown); // 읽기 누계가 줄어듦
        let mut other = disk(10, 10, 20, 20);
        other.disk_number = 2;
        assert_eq!(disk_state(&[b], &[other]), DiskState::Unknown);
    }

    #[test]
    fn r2_the_worst_of_several_disks_decides() {
        let b = disk(0, 0, 0, 0);
        let busy = disk(9 * MIB, 0, 9_900_000, 10_000_000);
        let quiet = disk(0, 0, 9_900_000, 10_000_000);
        assert_eq!(disk_state(&[b, b], &[quiet, busy]), DiskState::Busy);
    }
}
