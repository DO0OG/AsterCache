//! 게임이 실행 중이 아닐 때의 예열(R-2)을 정하는 규칙: 대상 고르기, 읽을 양, 디스크가 유휴 상태인지. 순수 코드입니다.
//! 디스크 유휴 상태 판정은 `Prewarm.DiskGate.cs`·`SystemProbes.cs` 의 `DiskActivity` 를 옮긴 것입니다.

use crate::constants::{
    AVAIL_MARGIN_MIB, BUSY_RETRY_FIRST_MS, BUSY_RETRY_MAX_MS, BUSY_RETRY_PROGRESS_BYTES, DISK_BUSY_BYTES_PER_SEC, DISK_BUSY_IDLE_PERCENT, DISK_OBSERVE_EVERY_MS, FOREIGN_BUSY_BYTES_PER_SEC,
    FOREIGN_WINDOW_MAX_MS, FOREIGN_WINDOW_MIN_MS, MIB, PROBE_EVERY_MS, READ_DELAY_LIMIT, READ_DELAY_LIMIT_MS, READ_DELAY_WINDOW,
};
use crate::guarded_walk::StopReason;
use crate::plan::{Game, Plan};
use std::cmp::Reverse;
use std::collections::{HashMap, VecDeque};

/// 예열 묶음을 읽기 전에: `가용 >= 하한 + 묶음 + 1,024 MiB`. 조회 실패는 거짓.
pub fn may_prewarm(available_mib: Option<u64>, bundle_bytes: u64, floor_mib: u64) -> bool {
    available_mib.is_some_and(|avail| avail >= floor_mib + bundle_bytes.div_ceil(MIB) + AVAIL_MARGIN_MIB)
}

/// 디스크가 바빠 멈춘 뒤 다시 시도하기까지의 대기(ms): 연속으로 멈춘 횟수(`streak`, 처음은 0)마다 5초 → 10초 → 20초 → 40초 → 60초(최대)입니다.
pub fn busy_retry_ms(streak: u32) -> u64 {
    BUSY_RETRY_FIRST_MS.saturating_mul(1u64 << streak.min(16)).min(BUSY_RETRY_MAX_MS)
}

/// 이번 멈춤의 재시도 대기(ms)와 다음 멈춤에 쓸 연속 횟수. 멈추기 전에 16 MiB 이상 읽었으면 진전이 있었으므로 연속 횟수를 0 으로 되돌려 5초부터 다시 셉니다.
pub fn next_busy_retry(streak: u32, read_bytes: u64) -> (u64, u32) {
    let streak = if read_bytes >= BUSY_RETRY_PROGRESS_BYTES { 0 } else { streak };
    (busy_retry_ms(streak), streak.saturating_add(1))
}

/// 예열할 게임 하나: 가장 최근에 한 게임. 예열할 범위 목록과 `idle_warm` 이 있는 게임 가운데 `usable`(변경 감시가 서 있고 일시 중지 중이 아님 등)인 것만 후보입니다.
pub fn choose_target(plan: &Plan, usable: &dyn Fn(&Game) -> bool) -> Option<usize> {
    let eligible = |i: &usize| plan.games[*i].warm_set().is_some() && usable(&plan.games[*i]);
    let mut best: Option<(usize, u64)> = None;
    for i in (0..plan.games.len()).filter(eligible) {
        let played = plan.games[i].last_play_end_filetime.unwrap_or(0);
        if best.map_or(true, |(_, b)| played > b) {
            best = Some((i, played));
        }
    }

    best.map(|(i, _)| i)
}

/// 한 캐시 점검 회차에서 점검할 게임을 차례대로: 예열할 범위 목록이 있고 `usable` 인 게임 전부.
/// 최근에 끝난 플레이가 가까운 게임부터, 플레이 기록이 없는 게임은 맨 뒤(그 안에서는 계획 파일 순서)입니다.
pub fn probe_order(plan: &Plan, usable: &dyn Fn(&Game) -> bool) -> Vec<usize> {
    let mut order: Vec<usize> = (0..plan.games.len()).filter(|&i| plan.games[i].warm_set().is_some() && usable(&plan.games[i])).collect();
    order.sort_by_key(|&i| {
        let played = plan.games[i].last_play_end_filetime;
        (played.is_none(), Reverse(played.unwrap_or(0)))
    });
    order
}

/// 캐시 점검 회차의 진행: 회차를 시작할 때 게임 순서를 받아 두고 호출마다 하나씩 꺼냅니다.
/// 다음 회차는 이번 회차를 시작한 때부터 `PROBE_EVERY_MS` 뒤입니다. 디스크가 바쁘거나 관측하지 못해 확인을 시작하지 못한 게임은 그 회차의 끝으로 되돌려
/// 5초(연속이면 60초까지 늘려) 뒤에 다시 시도하고 (그 시각 전에는 다른 게임을 먼저 보며, 다음 회차가 시작되면 남은 것은 버림), 예산이 없어 건너뛴 게임은 되돌리지 않고 다음 회차에서 봅니다.
#[derive(Debug, Default)]
pub struct ProbeRound {
    pending: VecDeque<usize>,
    /// 시작하지 못해 되돌려진 게임과 다시 시도할 시각.
    retry: VecDeque<(usize, u64)>,
    next_start_ms: u64,
    /// 점검 회차 번호: 회차를 시작할 때마다 1 늘고, 표본 위치를 회차마다 바꾸는 데 씁니다.
    number: u64,
    /// 게임마다 디스크가 바빠 시작하지 못한 연속 횟수: 다시 시도하기까지의 대기를 5초에서 60초까지 늘리는 데 씁니다.
    busy_streak: HashMap<usize, u32>,
}

impl ProbeRound {
    /// 회차 번호의 시작값을 정해 만듭니다: 서비스를 다시 시작해도 직전 실행과 같은 위치가 되풀이되지 않도록 호출한 쪽이 시각에서 얻은 값을 줍니다.
    pub fn with_start_number(number: u64) -> Self {
        ProbeRound { number, ..ProbeRound::default() }
    }

    /// 지금 회차의 번호.
    pub fn number(&self) -> u64 {
        self.number
    }

    /// 새 회차를 시작할 때인가: 진행 중인 회차가 없고 시작 시각이 됨.
    pub fn due(&self, now_ms: u64) -> bool {
        self.pending.is_empty() && now_ms >= self.next_start_ms
    }

    /// 회차를 시작합니다: 순서를 받아 두고 다음 회차 시각을 정합니다.
    pub fn begin(&mut self, now_ms: u64, order: Vec<usize>) {
        self.pending = order.into();
        self.busy_streak.clear();
        self.retry.clear(); // 지난 회차에서 되돌려진 채 남은 게임은 이번 회차의 순서에서 봄
        self.number = self.number.wrapping_add(1);
        self.next_start_ms = now_ms.saturating_add(PROBE_EVERY_MS);
    }

    /// 진행 중인 회차에서 다음 게임을 꺼냅니다: 아직 보지 않은 게임이 먼저, 그 뒤에 되돌려진 게임 가운데 시각이 된 것 (모두 기다리는 중이거나 다 돌았으면 None).
    pub fn take_next(&mut self, now_ms: u64) -> Option<usize> {
        if let Some(game) = self.pending.pop_front() {
            return Some(game);
        }
        let ready = self.retry.iter().position(|&(_, at_ms)| at_ms <= now_ms)?;
        self.retry.remove(ready).map(|(game, _)| game)
    }

    /// 확인을 시작하지 못한 게임을 회차의 끝으로 되돌립니다: 5초 뒤에 다시 꺼내지고, 연속으로 못 하면 10초, 20초, 40초, 60초(최대) 뒤입니다.
    pub fn defer(&mut self, game: usize, now_ms: u64) {
        let streak = self.busy_streak.entry(game).or_insert(0);
        let wait_ms = busy_retry_ms(*streak);
        *streak = streak.saturating_add(1);
        self.retry.push_back((game, now_ms.saturating_add(wait_ms)));
    }

    /// 그 게임의 점검을 시작했으면 연속으로 못 한 횟수를 지웁니다.
    pub fn note_started(&mut self, game: usize) {
        self.busy_streak.remove(&game);
    }

    /// 다음 회차 시작을 `at_ms` 보다 늦지 않게 예약합니다 (이미 더 이른 시작이 예약돼 있으면 그대로 둠).
    pub fn schedule_by(&mut self, at_ms: u64) {
        self.next_start_ms = self.next_start_ms.min(at_ms);
    }

    /// 서비스 시작·새 계획 파일 세대·날짜 바뀜: 진행 중인 회차를 버리고 다음 호출에서 바로 새 회차를 시작하게 합니다.
    pub fn restart_now(&mut self, now_ms: u64) {
        self.pending.clear();
        self.busy_streak.clear();
        self.retry.clear();
        self.next_start_ms = now_ms;
    }
}

#[derive(Debug, Default, Clone)]
pub struct DiskReadDelayWindow {
    slow: VecDeque<bool>,
    slow_count: usize,
}

impl DiskReadDelayWindow {
    /// 캐시에 없던 읽기의 지연을 셉니다 (64 KiB 예열과 4 KiB 캐시 점검 모두: 크기와 상관없이 250 ms 이상 걸린 읽기는 느린 읽기).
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
        self.push_detail(now).map(|rates| rates.total_per_s())
    }

    /// `push_rate` 와 같고, 읽기와 쓰기를 나누고 창 길이를 함께 돌려줍니다 (`disk_busy` 로 멈출 때 로그 줄에 판정에 쓴 값을 적는 데 씀).
    pub fn push_detail(&mut self, now: LoadSample) -> Option<ForeignRates> {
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
        let per_s = |bytes: u64| bytes as f64 * 1000.0 / span_ms as f64;
        Some(ForeignRates { read_per_s: per_s(read.saturating_sub(own)), write_per_s: per_s(write), window_ms: span_ms })
    }
}

/// 다른 프로그램의 디스크 작업을 재는 창의 결과: 그 창에서 디스크가 읽은 바이트에서 우리가 센 바이트를 뺀 읽기 속도, 쓰기 속도(바이트/초), 창 길이(ms).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ForeignRates {
    pub read_per_s: f64,
    pub write_per_s: f64,
    pub window_ms: u64,
}

impl ForeignRates {
    /// 멈춤 판정에 쓰는 값: 다른 읽기와 쓰기의 합(바이트/초).
    pub fn total_per_s(&self) -> f64 {
        self.read_per_s + self.write_per_s
    }

    /// 로그 줄에 붙이는 측정값.
    pub fn label(&self) -> String {
        format!("other reads {:.2} MiB/s, writes {:.2} MiB/s, window {} ms", self.read_per_s / MIB as f64, self.write_per_s / MIB as f64, self.window_ms)
    }
}

/// 이번에 읽어도 되는 양의 상한: 범위 목록 크기, 예열한 뒤에도 가용 메모리가 하한(계획 파일의 `hold_floor_mib`) 밑으로 내려가지 않을 양, 오늘 그 디스크에 남은 예산 가운데 가장 작은 값.
/// 가용 메모리를 모르면 0 (읽지 않음).
pub fn warm_allowance(set_bytes: u64, available_mib: Option<u64>, floor_mib: u64, daily_room: u64) -> u64 {
    let headroom = available_mib.map_or(0, |a| a.saturating_sub(floor_mib).saturating_mul(MIB));
    set_bytes.min(headroom).min(daily_room)
}

/// 예열이 허용량에서 멈출 때 기록할 사유: 허용량을 줄인 조건에 맞춥니다.
/// 하루 읽기의 남은 양(`daily_room`)이 허용량과 같거나 범위 목록 전체(`set_bytes`)가 들어가면 하루 읽기 상한 사유(`budget_stop`: 디스크 전체 또는 배경)이고,
/// 가용 메모리 하한이 허용량을 더 줄였으면 가용 메모리 부족입니다. 값이 같으면 하루 읽기 상한 → 가용 메모리 순으로 고릅니다.
pub fn allowance_stop(allowance: u64, set_bytes: u64, daily_room: u64, budget_stop: StopReason) -> StopReason {
    if allowance < set_bytes && allowance < daily_room {
        StopReason::LowMemory
    } else {
        budget_stop
    }
}

/// 물리 디스크 하나의 누계 (`IOCTL_DISK_PERFORMANCE`). 시간은 100 ns.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct DiskCounters {
    pub disk_number: u32,
    pub read_bytes: u64,
    pub write_bytes: u64,
    /// 읽기와 쓰기 요청 수의 누계: 유휴 시간 비율이 믿을 만한 구간인지 가르는 데 씁니다.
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
    /// 표본이 모자라거나 이상함: 유휴 상태라고 보지 않습니다.
    Unknown,
}

/// 우리 읽기를 멈춘 구간의 앞뒤 표본으로 판정: 처리량(읽기+쓰기)이 4 MiB/초 이상이거나, 요청이 있었던 디스크의 유휴 시간 비율이 75% 미만이면 바쁨.
/// 유휴 시간 누계(`IdleTime`)는 요청이 없는 디스크에서 고르게 늘지 않고 몇 초 주기로 몰아서 늘어나, 읽기·쓰기가 하나도 없는 0.8 초 구간에서도 0~90% 로 읽힙니다
/// (이 PC 의 게임 디스크 실측: 요청·바이트가 모두 0 인 0.8 초 구간 23 개 가운데 19 개가 75% 미만). 그래서 요청이 하나도 없던 구간은 유휴 시간 비율을 보지 않고 유휴 상태로 봅니다.
/// 앞뒤 표본 가운데 하나라도 처리 중인 요청(대기열 깊이)이 있으면 요청이 없던 구간으로 보지 않습니다.
/// shortcut: 탐색이 드는 디스크(HDD)인지 가리지 않고 유휴 시간 비율을 모든 디스크에 적용합니다 (SSD 는 병렬 처리라 유휴 상태여도 바쁨으로 읽힐 수 있음). SSD 게임 디스크를 다루게 되면 탐색 비용 조회를 더할 것.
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

/// 읽기를 멈추고 기다리지 않고, 엔진 주기마다 읽은 디스크 누계의 앞뒤 표본으로 구간의 디스크 상태를 판정합니다 (게임이 실행 중이 아닐 때의 캐시 유지가 씀).
/// 앞 표본이 없거나 `max_gap_ms` 보다 오래됐거나 조회에 실패했으면 모름입니다.
pub fn sampled_disk_state(previous: Option<(u64, &[DiskCounters])>, now_ms: u64, current: Option<&[DiskCounters]>, max_gap_ms: u64) -> DiskState {
    match (previous, current) {
        (Some((at_ms, before)), Some(after)) if now_ms.saturating_sub(at_ms) <= max_gap_ms => disk_state(before, after),
        _ => DiskState::Unknown,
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
        assert_eq!(choose_target(&plan_with((true, Some(5)), (true, Some(9))), &|_| true), Some(1));
        assert_eq!(choose_target(&plan_with((true, Some(9)), (true, Some(5))), &|_| true), Some(0));
        assert_eq!(choose_target(&plan_with((true, Some(9)), (true, None)), &|_| true), Some(0));
    }

    #[test]
    fn r2_target_skips_games_without_idle_warm_or_set() {
        assert_eq!(choose_target(&plan_with((true, Some(5)), (false, Some(9))), &|_| true), Some(0));
        assert_eq!(choose_target(&plan_with((false, Some(5)), (false, Some(9))), &|_| true), None);
        let example = parse(include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        assert_eq!(choose_target(&example, &|_| true), Some(0)); // VALORANT 은 범위 목록이 없음
    }

    #[test]
    fn r2_target_skips_games_the_caller_cannot_use_such_as_unwatched_or_paused_ones() {
        let plan = plan_with((true, Some(5)), (true, Some(9)));
        assert_eq!(choose_target(&plan, &|g| g.name != "VALORANT"), Some(0));
        assert_eq!(choose_target(&plan, &|_| false), None);
    }

    #[test]
    fn a_probe_round_covers_every_usable_game_most_recent_play_first_and_games_without_a_record_last() {
        assert_eq!(probe_order(&plan_with((true, Some(9)), (true, Some(5))), &|_| true), [0, 1]);
        assert_eq!(probe_order(&plan_with((true, Some(5)), (true, Some(9))), &|_| true), [1, 0]);
        assert_eq!(probe_order(&plan_with((true, None), (true, Some(5))), &|_| true), [1, 0], "기록 없는 게임은 맨 뒤");
        assert_eq!(probe_order(&plan_with((true, Some(5)), (true, None)), &|_| true), [0, 1]);
        assert_eq!(probe_order(&plan_with((true, None), (true, None)), &|_| true), [0, 1], "둘 다 기록이 없으면 지시 파일 순서");
        assert_eq!(probe_order(&plan_with((true, Some(9)), (true, Some(5))), &|g| g.name == "VALORANT"), [1]);
        assert!(probe_order(&plan_with((true, Some(9)), (true, Some(5))), &|_| false).is_empty());
    }

    #[test]
    fn a_probe_round_hands_out_all_games_then_waits_ten_minutes_from_its_start() {
        let mut round = ProbeRound::default();
        assert!(round.due(0), "서비스 시작 때는 바로 시작");
        round.begin(1_000, vec![2, 0, 1]);
        assert!(!round.due(1_000), "진행 중인 회차가 있으면 새 회차가 아님");
        assert_eq!((round.take_next(1_000), round.take_next(1_000), round.take_next(1_000), round.take_next(1_000)), (Some(2), Some(0), Some(1), None));
        assert!(!round.due(1_000 + PROBE_EVERY_MS - 1));
        assert!(round.due(1_000 + PROBE_EVERY_MS), "다음 회차는 회차 시작에서 10분 뒤");
        round.begin(1_000 + PROBE_EVERY_MS, vec![0]);
        round.restart_now(5);
        assert!(round.due(5) && round.take_next(5).is_none(), "새 세대에서는 진행 중이던 회차를 버리고 바로 시작");
    }

    #[test]
    fn a_game_that_could_not_start_returns_to_the_end_of_the_round_and_is_taken_again_after_five_seconds_growing_to_sixty() {
        let mut round = ProbeRound::default();
        round.begin(0, vec![0, 1, 2]);
        assert_eq!(round.take_next(1_000), Some(0));
        round.defer(0, 1_000); // 디스크가 바빠 시작하지 못함
                               // 되돌린 게임의 시각이 되기 전에는 다른 게임을 먼저 보고, 모두 기다리는 중이면 아무것도 꺼내지 않음
        assert_eq!((round.take_next(2_000), round.take_next(3_000)), (Some(1), Some(2)));
        assert_eq!(round.take_next(1_000 + BUSY_RETRY_FIRST_MS - 1), None);
        assert!(!round.due(1_000 + BUSY_RETRY_FIRST_MS), "되돌린 게임이 남아 있어도 다음 회차는 회차 시작 10분 뒤");
        assert_eq!(round.take_next(1_000 + BUSY_RETRY_FIRST_MS), Some(0), "5초 뒤 그 회차 안에서 다시 시도");
        assert_eq!(round.take_next(1_000 + BUSY_RETRY_FIRST_MS), None);
        // 연속으로 시작하지 못하면 대기가 10초, 20초로 늘고, 시작하면 연속 횟수를 지움
        round.defer(0, 10_000);
        assert_eq!((round.take_next(19_999), round.take_next(20_000)), (None, Some(0)), "두 번째는 10초");
        round.defer(0, 30_000);
        assert_eq!((round.take_next(49_999), round.take_next(50_000)), (None, Some(0)), "세 번째는 20초");
        round.note_started(0);
        round.defer(0, 60_000);
        assert_eq!(round.take_next(65_000), Some(0), "시작한 뒤에는 다시 5초부터");
        // 새 회차가 시작되면 되돌려진 채 남은 게임은 버려 새 순서에서 봄
        round.defer(0, 70_000);
        round.begin(PROBE_EVERY_MS, vec![1]);
        assert_eq!((round.take_next(PROBE_EVERY_MS), round.take_next(PROBE_EVERY_MS + BUSY_RETRY_MAX_MS * 5)), (Some(1), None));
    }

    #[test]
    fn the_busy_retry_wait_doubles_from_five_to_sixty_seconds_and_a_walk_that_read_16_mib_starts_over() {
        let waits: Vec<u64> = (0..7).map(busy_retry_ms).collect();
        assert_eq!(waits, [5_000, 10_000, 20_000, 40_000, 60_000, 60_000, 60_000]);
        assert_eq!(busy_retry_ms(u32::MAX), BUSY_RETRY_MAX_MS, "아주 큰 횟수에서도 넘치지 않음");
        // 진전 없이 멈추면 대기가 늘고, 16 MiB 이상 읽고 멈추면 연속 횟수가 0 으로 돌아가 5초부터
        let (first, streak) = next_busy_retry(0, 0);
        let (second, streak) = next_busy_retry(streak, 16 * MIB - 1);
        let (third, streak) = next_busy_retry(streak, 0);
        assert_eq!((first, second, third, streak), (5_000, 10_000, 20_000, 3));
        let (after_progress, streak) = next_busy_retry(streak, 16 * MIB);
        assert_eq!((after_progress, streak), (5_000, 1), "정확히 16 MiB 를 읽고 멈추면 5초부터 다시");
    }

    #[test]
    fn a_game_skipped_for_budget_is_not_handed_back_within_the_round() {
        let mut round = ProbeRound::default();
        round.begin(0, vec![0]);
        assert_eq!(round.take_next(0), Some(0)); // 예산이 없어 건너뜀: defer 를 부르지 않음
        assert_eq!(round.take_next(BUSY_RETRY_MAX_MS * 3), None);
    }

    #[test]
    fn a_play_end_schedules_the_next_round_but_never_postpones_an_earlier_start() {
        let mut round = ProbeRound::default();
        round.begin(0, vec![]);
        round.schedule_by(100_000 + 60_000);
        assert!(!round.due(159_999) && round.due(160_000), "플레이 종료 60초 뒤에 시작");
        round.schedule_by(300_000);
        assert!(round.due(160_000), "더 이른 예약을 늦추지 않음");
        round.begin(160_000, vec![0]);
        round.restart_now(200_000);
        round.schedule_by(900_000);
        assert!(round.due(200_000), "새 세대가 먼저 오면 그쪽이 바로 시작");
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
        // 4 KiB 캐시 점검 읽기도 같은 규칙: 느린 읽기 두 번이면 바쁨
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
        // 100 MiB/초로 읽고, 디스크는 우리가 센 것의 1.0005 배(미리 읽기 비율)를 읽음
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
        assert_eq!(warm_allowance(3000 * MIB, Some(5000), 2048, 4000 * MIB), 2952 * MIB); // 하한은 계획 파일이 정함
        assert_eq!(warm_allowance(100 * MIB, Some(10_000), 4096, 7 * MIB), 7 * MIB);
        assert_eq!(warm_allowance(100 * MIB, Some(4096), 4096, u64::MAX), 0);
        assert_eq!(warm_allowance(100 * MIB, Some(100), 4096, u64::MAX), 0);
        assert_eq!(warm_allowance(100 * MIB, None, 4096, u64::MAX), 0);
    }

    #[test]
    fn the_probe_round_number_starts_from_the_given_value_and_grows_with_each_round() {
        let mut round = ProbeRound::with_start_number(1_000);
        assert_eq!(round.number(), 1_000);
        round.begin(0, vec![0]);
        round.begin(PROBE_EVERY_MS, vec![0]);
        assert_eq!(round.number(), 1_002);
        round.restart_now(0);
        assert_eq!(round.number(), 1_002, "회차를 다시 시작하라는 요청만으로는 번호가 늘지 않음");
        round.begin(0, vec![0]);
        assert_eq!(round.number(), 1_003);
        assert_eq!(ProbeRound::with_start_number(u64::MAX).number(), u64::MAX);
        let mut wrap = ProbeRound::with_start_number(u64::MAX);
        wrap.begin(0, vec![]);
        assert_eq!(wrap.number(), 0, "한 바퀴 돌아도 멈추지 않음");
    }

    #[test]
    fn the_stop_reason_follows_the_condition_that_limited_the_allowance() {
        let background = StopReason::BackgroundBudgetExhausted;
        // 가용 메모리가 허용량을 줄임: 3000 MiB 중 904 MiB 만 읽을 수 있고 하루 남은 양은 4000 MiB
        let allowance = warm_allowance(3000 * MIB, Some(5000), 4096, 4000 * MIB);
        assert_eq!(allowance_stop(allowance, 3000 * MIB, 4000 * MIB, background), StopReason::LowMemory);
        // 하루 남은 양이 허용량을 줄임, 또는 메모리와 값이 같으면 하루 읽기 상한 사유
        let allowance = warm_allowance(3000 * MIB, Some(9000), 4096, 100 * MIB);
        assert_eq!(allowance_stop(allowance, 3000 * MIB, 100 * MIB, background), background);
        let allowance = warm_allowance(3000 * MIB, Some(4096 + 100), 4096, 100 * MIB);
        assert_eq!(allowance_stop(allowance, 3000 * MIB, 100 * MIB, StopReason::BudgetExhausted), StopReason::BudgetExhausted);
        // 범위 목록 전체가 들어가면 어느 쪽도 허용량을 줄이지 않음
        assert_eq!(allowance_stop(100 * MIB, 100 * MIB, 4000 * MIB, background), background);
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
        // 요청도 바이트도 없는데 유휴 시간 누계가 0 인 구간 (누계가 몰아서 늘어나는 디스크의 실측 모양)
        let b = disk(0, 0, 0, 0);
        assert_eq!(disk_state(&[b], &[disk(0, 0, 0, 8_000_000)]), DiskState::Idle);
        // 요청이 있으면 유휴 시간 비율을 그대로 봄
        let mut one_request = disk(0, 0, 0, 8_000_000);
        one_request.requests = 1;
        assert_eq!(disk_state(&[b], &[one_request]), DiskState::Busy);
        // 끝난 요청은 없어도 처리 중인 요청이 있으면 (대기열 깊이 1) 유휴 시간 비율을 그대로 봄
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
