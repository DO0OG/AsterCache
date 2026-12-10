//! R4 회차 판정과 후보 범위 고르기. 운영체제 호출은 `os::reread` 에 둡니다.

use crate::constants::{
    AVAILABLE_FLOOR_MIB, AVAIL_MARGIN_MIB, IDLE_KEEP_REWARM_MIN_INTERVAL_MS, IDLE_KEEP_REWARM_MISS_PERCENT, MIB, REREAD_ALPHA, REREAD_BETA_DENOMINATOR, REREAD_BETA_NUMERATOR,
    REREAD_BOUNDARY_MAX_STEPS, REREAD_CANCEL_MAX_MS, REREAD_MAX_IDLE_MS, REREAD_MIN_ROUND_GAP_MS, REREAD_MISS_TIME_CAP_MS, REREAD_MISS_TIME_REFILL_MS_PER_S, REREAD_MISS_TIME_RESUME_MS,
    REREAD_MISS_WINDOW_MS, REREAD_PAUSE_INITIAL_MS, REREAD_PAUSE_MAX_MS, REREAD_PLAY_LIST_CAP_MIN_BYTES, REREAD_PLAY_LIST_CAP_MULTIPLE, REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES, REREAD_ROUND_CAP_BYTES,
    REREAD_ROUND_MAX_OPENS, REREAD_SAMPLE_BYTES, REREAD_SEARCH_REUSE_DENOMINATOR, REREAD_SEARCH_REUSE_NUMERATOR, REREAD_SURGE_MISS_RANGES,
};
use crate::os::memory::MemoryLists;
use crate::os::reread::RereadOutcome;
use crate::plan::Range;
use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};

/// 하루 읽기 상한으로 멈췄다고 알리는 값: 어느 상한인지는 엔진의 `reread_stop_reason` 이 정합니다.
pub const REREAD_DAILY_BUDGET_REASON: &str = "daily_read_budget_exhausted";

/// 회차 결과가 정하는 플레이의 다음 상태.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OutcomeVerdict {
    /// 계속 진행합니다.
    Continue,
    /// 일시적인 조건이라 그 플레이를 끝내지 않고 일시 중지한 뒤 재개합니다.
    Pause(&'static str),
    /// 일시 중지로 풀 수 없는 사유라 그 플레이 전체에서 끝냅니다.
    Stop(&'static str),
    /// 한 회차에서 캐시 미스가 연속으로 나와 회차를 멈췄으므로, 대기 목록에서 밀려난 경계를 찾습니다.
    SearchBoundary,
}

/// 회차 결과에서 플레이를 끝낼 사유를 먼저 판정하고, 없으면 일시 중지할 사유를 판정합니다.
/// 입출력 완료 미확인과 CPU 시간 조회 실패는 버퍼를 어디까지 믿을 수 있는지 모르는 상태이고, 디스크 전체 하루 상한은 일시 중지로 풀리지 않으므로 일시 중지 사유보다 앞섭니다.
pub fn judge_outcome(outcome: &RereadOutcome) -> OutcomeVerdict {
    const PAUSE_WORKER_REASONS: [&str; 3] = ["play_miss_budget", "play_open_failure_limit", "cancel_completion_over_100ms"];
    if let Some(reason @ ("unconfirmed_io_completion" | "thread_cpu_time_unavailable")) = outcome.stopped_reason {
        return OutcomeVerdict::Stop(reason);
    }
    if outcome.budget_exhausted {
        return OutcomeVerdict::Stop(REREAD_DAILY_BUDGET_REASON);
    }
    if outcome.stop_play && !outcome.stopped_reason.is_some_and(|reason| PAUSE_WORKER_REASONS.contains(&reason)) {
        return OutcomeVerdict::Stop(outcome.stopped_reason.unwrap_or("reread_worker_stopped"));
    }
    // 미스 시간 한도로 도는 회차(게임 중)는 취소 지연을 따로 일시 중지 사유로 삼지 않습니다: 취소가 오래 걸린 요청은 그 시간만큼 한도에서 빠집니다.
    if !outcome.time_budgeted && outcome.cancel_wait_max_ms > REREAD_CANCEL_MAX_MS as f64 {
        OutcomeVerdict::Pause("cancel_completion_over_100ms")
    } else if outcome.opened_files > 0 && u64::from(outcome.oplock_rejected) * 2 > u64::from(outcome.opened_files) {
        OutcomeVerdict::Pause("oplock_not_granted_for_most_files")
    } else if outcome.stopped_reason == Some("miss_time_budget") {
        OutcomeVerdict::Pause("miss_time_budget")
    } else if outcome.stopped_reason == Some("play_miss_budget") {
        OutcomeVerdict::Pause("miss_request_budget_16_mib")
    } else if outcome.stopped_reason == Some("play_open_failure_limit") {
        OutcomeVerdict::Pause("play_open_failure_limit")
    } else if outcome.surge {
        OutcomeVerdict::SearchBoundary
    } else {
        OutcomeVerdict::Continue
    }
}

/// 연속으로 캐시 미스가 난 범위의 수를 갱신하고, 회차를 멈추고 경계를 찾을 만큼(`REREAD_SURGE_MISS_RANGES` 개) 쌓였는지 함께 돌려줍니다. 미스가 아닌 범위가 나오면 처음부터 다시 셉니다.
pub fn update_miss_streak(streak: u32, missed: bool) -> (u32, bool) {
    let streak = if missed { streak.saturating_add(1) } else { 0 };
    (streak, streak >= REREAD_SURGE_MISS_RANGES)
}

/// 연속으로 `consecutive_pauses` 번 일시 중지한 뒤 다음 일시 중지의 대기 시간(ms): 60초에서 시작해 두 배씩, 최대 600초.
pub fn pause_wait_ms(consecutive_pauses: u32) -> u64 {
    REREAD_PAUSE_INITIAL_MS.saturating_mul(1u64 << consecutive_pauses.min(16)).min(REREAD_PAUSE_MAX_MS)
}

/// 최근 600초 동안 적중으로 확인되지 않은 요청 길이의 합. 구간을 벗어난 항목은 지웁니다(항목은 (회차가 끝난 시각 ms, 요청 길이)).
pub fn miss_bytes_in_window(window: &mut VecDeque<(u64, u64)>, now_ms: u64) -> u64 {
    while window.front().is_some_and(|(at, _)| now_ms.saturating_sub(*at) >= REREAD_MISS_WINDOW_MS) {
        window.pop_front();
    }
    window.iter().map(|(_, bytes)| *bytes).sum()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct StandbySample {
    pub at_ms: u64,
    pub standby_pages: u64,
    pub repurposed_pages: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CandidateCohort {
    FirstLoad,
    Released,
    Match,
    /// 이전 플레이에서 캐시를 거쳐 되풀이해 읽힌 범위: 예열 여부와 무관하며 다른 묶음보다 먼저 지킵니다.
    Repeat,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RereadCandidate {
    pub range: Range,
    pub cohort: CandidateCohort,
    /// 직전 회차가 상한에 닿아 남긴 구간은 다음 회차에서 먼저 잇습니다.
    pub resume: bool,
    /// 확인 뒤 재사용량이 확인 때의 우선순위 5 목록 크기 이상이라 이미 재사용됐을 가능성이 높은 범위: 같은 등급 안에서 가장 나중에 읽습니다.
    pub late: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RoundDecision {
    /// 첫 표본, 조회 실패 또는 누계 역행. 현재 표본부터 다시 기준을 잡습니다.
    Reset(Option<StandbySample>),
    /// 회차 최소 간격이 아직 지나지 않았습니다.
    WaitMinGap,
    /// 회차 최소 간격은 지났지만 문턱까지 재사용이 늘지 않았고 마지막 발행 뒤 `REREAD_MAX_IDLE_MS` 도 지나지 않았습니다.
    WaitThreshold,
    /// 메모리 압박이라 발행하지 않고 현재 표본부터 다시 셉니다.
    SkipPressure(StandbySample),
    /// 지킬 범위가 없어 발행하지 않고 현재 표본부터 다시 셉니다.
    SkipNoRange(StandbySample),
    Issue {
        ranges: Vec<Range>,
        deferred: Vec<Range>,
        s0_bytes: u64,
        reused_bytes: u64,
        /// 어떤 조건으로 발행했는가.
        trigger: IssueTrigger,
    },
}

/// 회차를 발행한 조건.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IssueTrigger {
    /// 페이지 재사용량이 문턱에 닿았습니다.
    Reuse,
    /// 마지막 발행 뒤 `REREAD_MAX_IDLE_MS` 가 지났습니다.
    Time,
    /// 플레이를 시작하거나 일시 중지에서 재개한 뒤의 첫 회차라서 문턱을 기다리지 않았습니다.
    FirstRound,
    /// 직전 회차가 상한 때문에 다음으로 넘긴 범위가 있어 문턱을 기다리지 않았습니다.
    ResumedRanges,
}

impl IssueTrigger {
    /// 한도 대기에서 재개한 뒤의 첫 회차(`after_resume`)는 플레이 시작 때의 첫 회차와 따로 세는 이름을 씁니다.
    pub fn decision_name_after(self, after_resume: bool) -> &'static str {
        if after_resume && self == Self::FirstRound {
            "issue_after_resume"
        } else {
            self.decision_name()
        }
    }

    /// 재사용량 문턱이나 시간 기준을 거치지 않고 낸 회차인가: 한 바퀴 보호 장치가 이런 회차의 요청 바이트를 합산합니다.
    pub fn skips_threshold(self) -> bool {
        matches!(self, Self::FirstRound | Self::ResumedRanges)
    }

    /// 판정 집계에 쓰는 이름.
    pub fn decision_name(self) -> &'static str {
        match self {
            Self::Reuse => "issue",
            Self::Time => "issue_by_time",
            Self::FirstRound => "issue_first_round",
            Self::ResumedRanges => "issue_resumed_ranges",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RangeSelection {
    pub ranges: Vec<Range>,
    /// 회차 파일·바이트 상한 때문에 다음 회차로 넘길 구간.
    pub deferred: Vec<Range>,
}

/// 회차 발행 규칙의 한도: 시간 기준 발행 간격과 한 회차에 고를 바이트 상한. 게임 중 캐시 유지는 기본값(30초, 1 GiB)을 쓰고,
/// 게임이 실행 중이 아닐 때는 시간 기준을 300초로, 상한을 가용 메모리 여유로 더 줄여 씁니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RoundLimits {
    pub max_idle_ms: u64,
    pub round_cap_bytes: u64,
}

impl Default for RoundLimits {
    fn default() -> Self {
        Self { max_idle_ms: REREAD_MAX_IDLE_MS, round_cap_bytes: REREAD_ROUND_CAP_BYTES }
    }
}

/// 게임 중 캐시 유지의 회차 판정 (기본 한도).
pub fn decide_round(
    previous: Option<StandbySample>,
    current: Option<StandbySample>,
    candidates: &[RereadCandidate],
    first_long_load_ended: bool,
    pressure: bool,
    last_issue_ms: u64,
    first_round: bool,
) -> RoundDecision {
    decide_round_with_limits(previous, current, candidates, first_long_load_ended, pressure, last_issue_ms, first_round, RoundLimits::default())
}

#[allow(clippy::too_many_arguments)] // `decide_round` 와 같은 입력에 한도만 더한 것이라 이 변경 범위에서 묶지 않음
pub fn decide_round_with_limits(
    previous: Option<StandbySample>,
    current: Option<StandbySample>,
    candidates: &[RereadCandidate],
    first_long_load_ended: bool,
    pressure: bool,
    last_issue_ms: u64,
    first_round: bool,
    limits: RoundLimits,
) -> RoundDecision {
    let Some(current) = current else { return RoundDecision::Reset(None) };
    let Some(previous) = previous else { return RoundDecision::Reset(Some(current)) };
    if current.repurposed_pages < previous.repurposed_pages || current.standby_pages == 0 {
        return RoundDecision::Reset(Some(current));
    }
    if pressure {
        return RoundDecision::SkipPressure(current);
    }

    let s0_bytes = previous.standby_pages.saturating_mul(4096);
    let selection = choose_ranges_with_deferred(candidates, current.standby_pages.saturating_mul(4096), first_long_load_ended, limits.round_cap_bytes, REREAD_ROUND_MAX_OPENS);
    let RangeSelection { ranges, deferred } = selection;
    let keep_bytes: u64 = ranges.iter().map(|r| r.length).sum();
    if keep_bytes == 0 {
        return RoundDecision::SkipNoRange(current);
    }
    if current.at_ms.saturating_sub(previous.at_ms) < REREAD_MIN_ROUND_GAP_MS {
        return RoundDecision::WaitMinGap;
    }

    let required_bytes = s0_bytes.saturating_sub(keep_bytes);
    let reused_bytes = current.repurposed_pages.saturating_sub(previous.repurposed_pages).saturating_mul(4096);
    // 첫 회차와 넘긴 범위를 잇는 회차는 재사용량 문턱을 기다리지 않습니다: 메모리가 급증하는 동안 오래된 예열 범위부터 밀려나기 때문입니다.
    let trigger = if first_round {
        Some(IssueTrigger::FirstRound)
    } else if candidates.iter().any(|candidate| candidate.resume) {
        Some(IssueTrigger::ResumedRanges)
    } else if reused_bytes > 0 && reused_bytes as f64 >= REREAD_ALPHA * required_bytes as f64 {
        // 재사용량이 0 이면 `required_bytes` 가 0 이어도 문턱을 통과하지 않습니다.
        Some(IssueTrigger::Reuse)
    } else if current.at_ms.saturating_sub(last_issue_ms) >= limits.max_idle_ms {
        Some(IssueTrigger::Time)
    } else {
        None
    };
    match trigger {
        Some(trigger) => RoundDecision::Issue { ranges, deferred, s0_bytes, reused_bytes, trigger },
        None => RoundDecision::WaitThreshold,
    }
}

/// 한 플레이에서 캐시를 다시 읽는 요청 총량의 상한: 범위 목록 크기의 8배(최소 4 GiB)이고 64 GiB 를 넘지 않습니다.
pub fn play_request_cap_bytes(list_bytes: u64) -> u64 {
    list_bytes.saturating_mul(REREAD_PLAY_LIST_CAP_MULTIPLE).clamp(REREAD_PLAY_LIST_CAP_MIN_BYTES, REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES)
}

/// 게임이 실행 중이 아닐 때 한 회차에 고를 수 있는 바이트 상한: 회차 상한(1 GiB)과 `가용 메모리 − 가용 메모리 하한(최소 4,096 MiB) − 1,024 MiB` 가운데 작은 값입니다.
/// 대기 메모리의 ⅓ 은 회차 판정이 따로 적용합니다. 가용 메모리를 모르거나 여유가 없으면 None (그 주기에는 발행하지 않음).
pub fn idle_round_cap_bytes(available_mib: Option<u64>, floor_mib: u64) -> Option<u64> {
    let room_mib = available_mib?.checked_sub(floor_mib.max(AVAILABLE_FLOOR_MIB))?.checked_sub(AVAIL_MARGIN_MIB).filter(|room| *room > 0)?;
    Some(room_mib.saturating_mul(MIB).min(REREAD_ROUND_CAP_BYTES))
}

/// 최근 구간에 이미 쓴 캐시 미스 요청 길이 `used` 에 표본 하나(4 KiB)를 더해도 상한 `cap` 을 넘지 않는가.
pub fn miss_room_left(used: u64, cap: u64) -> bool {
    used.saturating_add(REREAD_SAMPLE_BYTES) <= cap
}

/// 전원 상태가 읽기를 허용하는가: 배터리 전원이거나 상태를 알 수 없으면 사유를 돌려줍니다 (`GetSystemPowerStatus` 의 교류 전원 여부).
pub fn power_hold_reason(on_ac_power: Option<bool>) -> Option<&'static str> {
    match on_ac_power {
        Some(true) => None,
        Some(false) => Some("on_battery"),
        None => Some("power_status_unknown"),
    }
}

/// 한 바퀴를 도는 동안 판정한 바이트가 대상의 절반 이상이고 그중 미스가 25% 이상이면 재예열이 필요합니다.
pub fn rewarm_needed(target_bytes: u64, judged_bytes: u64, missed_bytes: u64) -> bool {
    judged_bytes > 0 && judged_bytes.saturating_mul(2) >= target_bytes && missed_bytes.saturating_mul(100) >= judged_bytes.saturating_mul(IDLE_KEEP_REWARM_MISS_PERCENT)
}

/// 같은 게임의 마지막 자동 재예열 요청에서 한 시간이 지났는가 (요청한 적이 없으면 허용).
pub fn rewarm_allowed(last_requested_ms: Option<u64>, now_ms: u64) -> bool {
    last_requested_ms.map_or(true, |last| now_ms.saturating_sub(last) >= IDLE_KEEP_REWARM_MIN_INTERVAL_MS)
}

/// 대기 목록 우선순위 5 의 목록 번호(`os::memory::MemoryLists` 의 배열 위치).
const CONFIRM_PRIORITY: usize = 5;

/// 확인 기록: 어떤 범위가 캐시에 있다고 마지막으로 확인됐을 때의 대기 목록 우선순위 5 의 재사용 누계(`reused_pages`)와 목록 크기(`standby_pages`)입니다. 단위는 페이지입니다.
/// 대기 목록의 페이지는 우선순위가 낮은 목록부터, 같은 목록 안에서는 오래된 것부터 재사용됩니다. 그래서 확인 뒤 재사용량(지금의 재사용 누계에서 확인 때의 누계를 뺀 값)이 0 이면
/// 우선순위 5 목록에 있던 그 범위의 페이지는 재사용될 수 없었습니다. 한계: 파일이 바뀌어 캐시가 비워졌거나 페이지가 다른 우선순위 목록에 있었다면 이 판단이 맞지 않습니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Confirm {
    pub reused_pages: u64,
    pub standby_pages: u64,
}

impl Confirm {
    /// 메모리 목록 조회 결과에서 우선순위 5 의 값을 뽑습니다 (조회에 실패했으면 None).
    pub fn from_lists(lists: Option<MemoryLists>) -> Option<Self> {
        lists.map(|lists| Self { reused_pages: lists.repurposed_pages[CONFIRM_PRIORITY], standby_pages: lists.standby_pages[CONFIRM_PRIORITY] })
    }

    /// 이 확인 기록을 적은 뒤 `now` 까지의 재사용량(페이지). 지금 값이 없거나, 확인 때의 목록 크기가 0 이라 표본으로 쓸 수 없거나, 누계가 거꾸로 갔으면 None (기존 표본·시간 판정을 씁니다).
    pub fn reused_since(self, now: Option<Confirm>) -> Option<u64> {
        if self.standby_pages == 0 {
            return None;
        }
        now?.reused_pages.checked_sub(self.reused_pages)
    }
}

/// 한 회차의 확인 기록 값을 고릅니다: 회차 시작과 끝의 값이 모두 있어야 하고, 그 사이에 재사용 누계가 늘지 않았으면 끝의 값을, 늘었으면 시작의 값을 씁니다.
/// 더 이른 값은 확인 뒤 재사용량을 크게 보게 하므로 안전한 쪽입니다.
pub fn pick_confirm(start: Option<Confirm>, end: Option<Confirm>) -> Option<Confirm> {
    let (start, end) = (start?, end?);
    Some(if end.reused_pages > start.reused_pages { start } else { end })
}

/// 파일 번호별 구간 모음 (시작 → 끝): 확인 뒤 재사용량으로 나눈 범위의 종류를 회차 작업과 진단에 넘길 때 씁니다.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct Intervals {
    files: HashMap<usize, BTreeMap<u64, u64>>,
}

impl Intervals {
    /// 구간을 더합니다. 같은 종류의 구간은 서로 겹치지 않게 들어옵니다 (후보를 확인 기록의 경계에서 나눈 조각).
    pub fn insert(&mut self, file: usize, start: u64, end: u64) {
        if start < end {
            self.files.entry(file).or_default().insert(start, end);
        }
    }

    pub fn contains(&self, file: usize, offset: u64) -> bool {
        self.files.get(&file).and_then(|spans| spans.range(..=offset).next_back()).is_some_and(|(_, end)| *end > offset)
    }

    /// `range` 와 겹치는 바이트 수.
    pub fn overlap_bytes(&self, range: &Range) -> u64 {
        let (start, end) = (range.offset, range.offset.saturating_add(range.length));
        let Some(spans) = self.files.get(&range.file) else { return 0 };
        let before = spans.range(..start).next_back().into_iter();
        before.chain(spans.range(start..end)).map(|(span_start, span_end)| (*span_end).min(end).saturating_sub((*span_start).max(start))).sum()
    }
}

/// 순번 구간 하나: 시작은 맵의 키이고, (끝, 순번, 확인 기록) 을 값으로 둡니다.
type Span = (u64, u64, Option<Confirm>);

/// 순번 구간의 한 조각 (`SeqMap::pieces` 의 결과). 순번이 0 이면 순번을 준 적이 없는 빈 구간입니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SeqPiece {
    pub start: u64,
    pub end: u64,
    pub seq: u64,
    pub confirm: Option<Confirm>,
}

/// 범위가 마지막으로 캐시에 있다고 확인된 순번: 파일 번호별로 구간마다 순번을 둡니다. 순번이 작을수록 대기 목록에서 오래된 페이지입니다.
/// 예열은 읽은 순서대로 작은 순번을 받고, 게임 중 회차에서 적중이 확인돼 읽힌 범위는 그때마다 늘어나는 더 큰 순번을 받습니다.
/// 구간마다 선택 항목으로 확인 기록(`Confirm`)을 붙입니다. 구간을 나눌 때 기존 조각의 순번과 확인 기록은 그대로 보존합니다.
#[derive(Debug, Default)]
pub struct SeqMap {
    /// 파일 번호 -> (구간 시작 -> (구간 끝, 순번, 확인 기록)). 구간은 서로 겹치지 않습니다.
    files: HashMap<usize, BTreeMap<u64, Span>>,
    last: u64,
}

/// `[start, end)` 와 겹치는 기존 구간을 떼어 내고, 그 밖에 남는 앞뒤 조각은 원래 값으로 되돌립니다.
fn carve(spans: &mut BTreeMap<u64, Span>, start: u64, end: u64) {
    let mut overlapping: Vec<u64> = spans.range(..start).next_back().filter(|(_, (span_end, _, _))| *span_end > start).map(|(span_start, _)| *span_start).into_iter().collect();
    overlapping.extend(spans.range(start..end).map(|(span_start, _)| *span_start));
    for span_start in overlapping {
        let Some((span_end, seq, confirm)) = spans.remove(&span_start) else { continue };
        if span_start < start {
            spans.insert(span_start, (start, seq, confirm));
        }
        if span_end > end {
            spans.insert(end, (span_end, seq, confirm));
        }
    }
}

impl SeqMap {
    /// `[offset, offset + length)` 에 지금까지 준 것보다 큰 순번을 주고 그 순번을 돌려줍니다 (확인 기록은 붙이지 않음).
    pub fn assign_next(&mut self, file: usize, offset: u64, length: u64) -> u64 {
        self.assign_confirmed(file, offset, length, None)
    }

    /// `assign_next` 와 같고, 그 구간에 확인 기록을 함께 붙입니다.
    pub fn assign_confirmed(&mut self, file: usize, offset: u64, length: u64, confirm: Option<Confirm>) -> u64 {
        self.last += 1;
        let (start, end) = (offset, offset.saturating_add(length));
        if start < end {
            let spans = self.files.entry(file).or_default();
            carve(spans, start, end);
            spans.insert(start, (end, self.last, confirm));
        }
        self.last
    }

    /// `offset` 가 속한 구간의 순번. 순번을 준 적이 없으면 0(가장 오래됨)입니다.
    pub fn seq_at(&self, file: usize, offset: u64) -> u64 {
        self.files.get(&file).and_then(|spans| spans.range(..=offset).next_back()).filter(|(_, (end, _, _))| *end > offset).map_or(0, |(_, (_, seq, _))| *seq)
    }

    /// `assign_confirmed` 와 같지만 `confirm` 이 None 이면(메모리 목록 조회 실패) 그 구간의 기존 확인 기록을 지우지 않고 조각마다 보존합니다.
    pub fn assign_keeping_confirm(&mut self, file: usize, offset: u64, length: u64, confirm: Option<Confirm>) -> u64 {
        if confirm.is_some() {
            return self.assign_confirmed(file, offset, length, confirm);
        }
        let pieces = self.pieces(file, offset, length);
        self.last += 1;
        let (start, end) = (offset, offset.saturating_add(length));
        if start < end {
            let spans = self.files.entry(file).or_default();
            carve(spans, start, end);
            for piece in pieces {
                spans.insert(piece.start, (piece.end, self.last, piece.confirm));
            }
        }
        self.last
    }

    /// `[offset, offset + length)` 를 순번·확인 기록이 같은 조각으로 나눕니다. 순서대로 빈틈 없이 이어지고, 순번을 준 적이 없는 곳은 순번 0 입니다.
    pub fn pieces(&self, file: usize, offset: u64, length: u64) -> Vec<SeqPiece> {
        let end = offset.saturating_add(length);
        let mut output = Vec::new();
        let mut cursor = offset;
        if cursor >= end {
            return output;
        }
        if let Some(spans) = self.files.get(&file) {
            let before = spans.range(..offset).next_back().into_iter();
            for (span_start, (span_end, seq, confirm)) in before.chain(spans.range(offset..end)) {
                let (start, stop) = ((*span_start).max(cursor), (*span_end).min(end));
                if start >= stop {
                    continue;
                }
                if cursor < start {
                    output.push(SeqPiece { start: cursor, end: start, seq: 0, confirm: None });
                }
                output.push(SeqPiece { start, end: stop, seq: *seq, confirm: *confirm });
                cursor = stop;
            }
        }
        if cursor < end {
            output.push(SeqPiece { start: cursor, end, seq: 0, confirm: None });
        }
        output
    }

    /// `[offset, offset + length)` 의 확인 기록을 지웁니다 (캐시에 없다고 판정된 범위). 순번은 그대로 둡니다.
    pub fn clear_confirm(&mut self, file: usize, offset: u64, length: u64) {
        let pieces = self.pieces(file, offset, length);
        if !pieces.iter().any(|piece| piece.confirm.is_some()) {
            return;
        }
        let Some(spans) = self.files.get_mut(&file) else { return };
        carve(spans, offset, offset.saturating_add(length));
        for piece in pieces.into_iter().filter(|piece| piece.seq > 0) {
            spans.insert(piece.start, (piece.end, piece.seq, None));
        }
    }
}

/// 게임 중 캐시 유지의 미스 시간 한도: 적중으로 확인되지 않은 요청이 디스크에 머문 시간을 청구하는 연속 채움 방식입니다.
/// 담을 수 있는 최대량(`REREAD_MISS_TIME_CAP_MS`)과 채워지는 속도(`REREAD_MISS_TIME_REFILL_MS_PER_S`)는 상수에 있고, 플레이를 시작할 때는 가득 차 있습니다.
/// 요청 하나가 한도보다 오래 걸리면 한도는 음수가 되고, 그 초과분만큼 다음 회차를 낼 때까지 더 기다립니다.
/// 값은 마이크로초로 들고 있어 1초에 20 ms 를 채우는 것이 밀리초당 20 마이크로초가 됩니다 (소수점 없이 셈).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct MissTimeBudget {
    level_us: i64,
    last_ms: u64,
}

impl Default for MissTimeBudget {
    fn default() -> Self {
        Self { level_us: (REREAD_MISS_TIME_CAP_MS * 1000) as i64, last_ms: 0 }
    }
}

impl MissTimeBudget {
    /// `now_ms` 까지 흐른 시간만큼 채웁니다 (시각이 거꾸로 가면 채우지 않음).
    pub fn refill(&mut self, now_ms: u64) {
        let elapsed_ms = now_ms.saturating_sub(self.last_ms);
        self.last_ms = self.last_ms.max(now_ms);
        let added = i64::try_from(elapsed_ms.saturating_mul(REREAD_MISS_TIME_REFILL_MS_PER_S)).unwrap_or(i64::MAX);
        self.level_us = self.level_us.saturating_add(added).min((REREAD_MISS_TIME_CAP_MS * 1000) as i64);
    }

    /// 미스 요청이 디스크에 머문 시간(ms)을 청구합니다. 0 아래로 내려가도 그대로 둡니다.
    pub fn charge(&mut self, ms: u64) {
        self.level_us = self.level_us.saturating_sub(i64::try_from(ms.saturating_mul(1000)).unwrap_or(i64::MAX));
    }

    /// 지금 청구할 수 있는 시간(ms): 음수이면 0.
    pub fn available_ms(&self) -> u64 {
        u64::try_from(self.level_us / 1000).unwrap_or(0)
    }

    /// 한도를 다 썼는가(쓸 수 있는 시간이 0): 한도 대기에 들어가는 조건입니다. 대기를 푸는 조건은 `ready` 입니다.
    pub fn exhausted(&self) -> bool {
        self.available_ms() == 0
    }

    /// 다음 회차를 낼 수 있을 만큼(`REREAD_MISS_TIME_RESUME_MS` 이상) 채워졌는가.
    pub fn ready(&self) -> bool {
        self.level_us >= (REREAD_MISS_TIME_RESUME_MS * 1000) as i64
    }

    /// 지금부터 한도가 가득 찰 때까지 걸리는 시간(ms): 한도 대기가 재개 뒤 거의 읽지 못하고 반복될 때 쓰는 긴 대기입니다.
    pub fn wait_until_full_ms(&self) -> u64 {
        let missing_us = (REREAD_MISS_TIME_CAP_MS * 1000) as i64 - self.level_us;
        u64::try_from(missing_us).unwrap_or(0).div_ceil(REREAD_MISS_TIME_REFILL_MS_PER_S)
    }

    /// 지금부터 `ready` 가 될 때까지 걸리는 시간(ms): 채워지는 속도가 일정하므로 정확히 셀 수 있습니다.
    pub fn wait_until_ready_ms(&self) -> u64 {
        let missing_us = (REREAD_MISS_TIME_RESUME_MS * 1000) as i64 - self.level_us;
        u64::try_from(missing_us).unwrap_or(0).div_ceil(REREAD_MISS_TIME_REFILL_MS_PER_S)
    }
}

/// 게임 중 경계 찾기를 해도 되는가: 이 플레이에서 한 적이 없거나, 마지막 경계 찾기 뒤 시스템 전체 재사용량이 그때 대기 목록 크기의 1/4 이상 늘었을 때입니다.
/// 재사용 누계가 거꾸로 갔거나 표본이 없으면 판단할 수 없으므로 허용합니다.
/// 한계: 재사용 누계는 시스템 전체 값이라 우선순위가 다른 목록의 재사용도 섞여 있습니다. 여기서는 경계 찾기를 얼마나 자주 할지만 정하고 범위를 제외하는 데는 쓰지 않습니다.
pub fn search_allowed(last_search: Option<StandbySample>, current: Option<StandbySample>) -> bool {
    let (Some(last), Some(current)) = (last_search, current) else { return true };
    let Some(reused_pages) = current.repurposed_pages.checked_sub(last.repurposed_pages) else { return true };
    reused_pages.saturating_mul(REREAD_SEARCH_REUSE_DENOMINATOR) >= last.standby_pages.saturating_mul(REREAD_SEARCH_REUSE_NUMERATOR)
}

/// 회차 판정이 쓸 기준 표본(`previous`)을 정합니다. 기준을 다시 잡느라 주기를 더 쓰지 않게 하는 규칙입니다.
/// - 이미 기준이 있으면 그대로 씁니다.
/// - 넘긴 범위가 남아 있고 직전 회차의 발행 표본이 있으면 그 표본을 기준으로 삼아, 발행 뒤 최소 간격(2초)이 지나면 바로 다음 회차를 냅니다.
/// - 플레이를 시작하거나 재개한 뒤 첫 회차이면(직전 발행이 없으면) 지금 표본을 최소 간격 전의 표본으로 보아 바로 낼 수 있게 합니다.
/// - 그 밖에는 None: 지금 표본으로 기준을 새로 잡습니다.
pub fn round_baseline(previous: Option<StandbySample>, current: StandbySample, last_issue_sample: Option<StandbySample>, resume_pending: bool, first_round: bool) -> Option<StandbySample> {
    if previous.is_some() {
        return previous;
    }
    match last_issue_sample {
        Some(issued) if resume_pending => Some(issued),
        None if first_round => Some(StandbySample { at_ms: current.at_ms.saturating_sub(REREAD_MIN_ROUND_GAP_MS), ..current }),
        _ => None,
    }
}

/// 밀려난 경계를 찾는 이분 탐색의 단계 결정. 후보는 순번 오름차순이고, 대기 목록에서는 순번이 작은 것부터 재사용되므로
/// 앞쪽 후보는 이미 밀려났고 뒤쪽 후보는 아직 남아 있다고 봅니다(경계 앞은 미스, 경계부터는 적중).
#[derive(Debug, Clone, Copy)]
pub struct BoundarySearch {
    low: usize,
    high: usize,
    steps: u32,
}

impl BoundarySearch {
    pub fn new(candidates: usize) -> Self {
        Self { low: 0, high: candidates, steps: 0 }
    }

    /// 다음에 표본을 읽을 후보의 위치. 경계가 정해졌거나 최대 단계(`REREAD_BOUNDARY_MAX_STEPS`)에 닿았으면 None.
    pub fn next_probe(&self) -> Option<usize> {
        (self.low < self.high && self.steps < REREAD_BOUNDARY_MAX_STEPS).then(|| (self.low + self.high) / 2)
    }

    /// 방금 읽은 위치의 표본 결과를 반영합니다: 적중이면 경계는 그 위치나 더 오래된 쪽, 미스이면 더 최근 쪽입니다.
    pub fn record(&mut self, hit: bool) {
        let probe = (self.low + self.high) / 2;
        if hit {
            self.high = probe;
        } else {
            self.low = probe + 1;
        }
        self.steps += 1;
    }

    /// 지금까지 미스로 확인된 앞쪽 후보의 수: 이 위치보다 앞의 후보가 제외 대상입니다. 최대 단계에 닿아 경계가 덜 좁혀졌으면 확인된 만큼만 제외합니다.
    pub fn boundary(&self) -> usize {
        self.low
    }

    pub fn steps(&self) -> u32 {
        self.steps
    }

    /// 더 읽을 위치가 없어 경계가 정해졌는가 (최대 단계에 닿았지만 아직 좁혀지지 않은 경우는 아님).
    pub fn settled(&self) -> bool {
        self.low >= self.high
    }
}

/// 낮은 등급부터 잘라낼 때의 역순이 되도록 높은 등급과 보호 우선순위를 먼저 고릅니다.
pub fn choose_ranges(candidates: &[RereadCandidate], standby_bytes: u64, first_long_load_ended: bool, round_bytes: u64, max_files: usize) -> Vec<Range> {
    choose_ranges_with_deferred(candidates, standby_bytes, first_long_load_ended, round_bytes, max_files).ranges
}

/// 로딩 단계 묶음의 읽기 순서: 되풀이 읽기 범위가 가장 먼저이고, 첫 긴 로딩이 끝나기 전에는 첫 로딩·해제 구간이, 끝난 뒤에는 경기 중 로딩 구간이 먼저입니다.
fn cohort_rank(first_long_load_ended: bool, cohort: CandidateCohort) -> u8 {
    match (first_long_load_ended, cohort) {
        (_, CandidateCohort::Repeat) => 0,
        (false, CandidateCohort::FirstLoad | CandidateCohort::Released) | (true, CandidateCohort::Match) => 1,
        (false, CandidateCohort::Match) | (true, CandidateCohort::FirstLoad | CandidateCohort::Released) => 2,
    }
}

/// 직전 회차나 경계 찾기가 실제로 수락된 때(`last_issue_ms`)부터 최소 간격(2초)이 지났는가. 기준 표본의 시각이 아니라 실제 발행 시각으로 봅니다.
pub fn issue_gap_elapsed(last_issue_ms: Option<u64>, now_ms: u64) -> bool {
    last_issue_ms.map_or(true, |last| now_ms.saturating_sub(last) >= REREAD_MIN_ROUND_GAP_MS)
}

/// 게임 중 한 바퀴의 대상: 고정 순서(로딩 단계 묶음, 등급 내림차순, 파일, 위치)로 후보를 채워 합계가 대기 메모리의 1/3 을 넘지 않는 앞부분입니다.
/// 순번을 이 순서에 넣지 않는 것은, 같은 등급 안에서 대상이 회차마다 바뀌어 모든 범위를 조금씩만 읽게 되는 것을 막기 위해서입니다.
/// 한도에 걸친 마지막 범위는 앞부분만 대상에 넣습니다. 대상 밖의 범위는 이번 회차에서 넘기지도 읽지도 않습니다.
pub fn select_round_target(candidates: &[RereadCandidate], first_long_load_ended: bool, standby_bytes: u64) -> Vec<RereadCandidate> {
    let limit = standby_bytes.saturating_mul(REREAD_BETA_NUMERATOR) / REREAD_BETA_DENOMINATOR;
    // 1/3 이 회차 상한(1 GiB) 미만이면 한 바퀴가 한 회차에 끝나므로 대상을 따로 줄이지 않습니다: 넘긴 구간을 먼저 읽는 기존 우선순위로 `choose_ranges_with_deferred` 가 고릅니다.
    if limit < REREAD_ROUND_CAP_BYTES {
        return candidates.to_vec();
    }
    let mut ordered = candidates.to_vec();
    ordered.sort_by_key(|c| (cohort_rank(first_long_load_ended, c.cohort), std::cmp::Reverse(c.range.grade), c.late, c.range.file, c.range.offset));
    let mut total = 0u64;
    let mut target = Vec::new();
    for candidate in ordered {
        if total >= limit {
            break;
        }
        let length = candidate.range.length.min(limit - total);
        total += length;
        target.push(RereadCandidate { range: Range { length, ..candidate.range }, ..candidate });
    }
    target
}

pub fn choose_ranges_with_deferred(candidates: &[RereadCandidate], standby_bytes: u64, first_long_load_ended: bool, round_bytes: u64, max_files: usize) -> RangeSelection {
    let beta_bytes = standby_bytes.saturating_mul(REREAD_BETA_NUMERATOR) / REREAD_BETA_DENOMINATOR;
    let mut ordered = candidates.to_vec();
    ordered.sort_by_key(|c| (!c.resume, cohort_rank(first_long_load_ended, c.cohort), std::cmp::Reverse(c.range.grade), c.late, c.range.file, c.range.offset));

    let byte_limit = beta_bytes.min(round_bytes);
    let (mut picked, mut deferred, mut total, mut files) = (Vec::new(), Vec::new(), 0u64, HashSet::new());
    for (index, candidate) in ordered.iter().enumerate() {
        if total >= byte_limit {
            if beta_bytes >= round_bytes {
                deferred.extend(ordered[index..].iter().map(|candidate| candidate.range));
            }
            break;
        }
        let new_file = !files.contains(&candidate.range.file);
        if new_file && files.len() >= max_files {
            deferred.push(candidate.range);
            continue;
        }
        let length = candidate.range.length.min(byte_limit - total);
        if length == 0 {
            continue;
        }
        files.insert(candidate.range.file);
        picked.push(Range { length, ..candidate.range });
        total += length;
        if length < candidate.range.length && beta_bytes >= round_bytes {
            deferred.push(Range { offset: candidate.range.offset.saturating_add(length), length: candidate.range.length - length, ..candidate.range });
        }
    }
    RangeSelection { ranges: picked, deferred }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::{CACHE_HIT_MAX_MS, MIB, REREAD_PLAY_REQUEST_CAP_BYTES, REREAD_SAMPLE_EVERY_MS, REREAD_SYNC_MISS_MS};

    fn sample(at_ms: u64, standby_pages: u64, repurposed_pages: u64) -> StandbySample {
        StandbySample { at_ms, standby_pages, repurposed_pages }
    }

    fn candidate(file: usize, offset: u64, length: u64, grade: u8, cohort: CandidateCohort) -> RereadCandidate {
        RereadCandidate { range: Range { file, offset, length, grade }, cohort, resume: false, late: false }
    }

    #[test]
    fn the_play_request_cap_is_eight_times_the_list_between_four_gib_and_the_safety_limit() {
        assert_eq!(play_request_cap_bytes(400 * MIB), 4 * 1024 * MIB, "작은 목록은 최소 4 GiB");
        assert_eq!(play_request_cap_bytes(1024 * MIB), 8 * 1024 * MIB);
        assert_eq!(play_request_cap_bytes(100 * 1024 * MIB), 64 * 1024 * MIB, "큰 목록도 64 GiB 를 넘지 않음");
    }

    #[test]
    fn reread_threshold_is_checked_at_the_exact_boundary() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        // S0=3 MiB, K=1 MiB, so alpha*(S0-K)=0.5 MiB at alpha=0.25.
        let before = decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 768, 127)), &ranges, false, false, 0, false);
        let at = decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 768, 128)), &ranges, false, false, 0, false);
        assert_eq!(before, RoundDecision::WaitThreshold);
        assert!(matches!(at, RoundDecision::Issue { .. }));
        assert_eq!(REREAD_SAMPLE_EVERY_MS, 500);
        assert_eq!(REREAD_ALPHA, 0.25);
        assert_eq!(REREAD_SYNC_MISS_MS, CACHE_HIT_MAX_MS);
    }

    #[test]
    fn a_round_does_not_issue_before_the_two_second_minimum_gap() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(sample(0, 768, 0)), Some(sample(1999, 768, 128)), &ranges, false, false, 0, false), RoundDecision::WaitMinGap);
        assert!(matches!(decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 768, 128)), &ranges, false, false, 0, false), RoundDecision::Issue { .. }));
    }

    #[test]
    fn a_round_is_issued_by_time_even_without_reuse_but_not_before_and_not_under_pressure() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        let baseline = sample(0, 768, 0);
        // 재사용량이 0 이어도 마지막 발행 뒤 30초가 지나면 발행함
        assert!(matches!(decide_round(Some(baseline), Some(sample(30_000, 768, 0)), &ranges, false, false, 0, false), RoundDecision::Issue { trigger: IssueTrigger::Time, .. }));
        // 30초 전에는 문턱 미달이면 기다림
        assert_eq!(decide_round(Some(baseline), Some(sample(29_999, 768, 0)), &ranges, false, false, 0, false), RoundDecision::WaitThreshold);
        // 기준은 마지막 발행 시각임
        assert_eq!(decide_round(Some(baseline), Some(sample(40_000, 768, 0)), &ranges, false, false, 20_000, false), RoundDecision::WaitThreshold);
        // 압박이면 30초가 지나도 건너뜀
        assert_eq!(decide_round(Some(baseline), Some(sample(60_000, 768, 0)), &ranges, false, true, 0, false), RoundDecision::SkipPressure(sample(60_000, 768, 0)));
    }

    #[test]
    fn counter_reverse_and_query_failure_reset_the_sample_baseline() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(sample(0, 768, 100)), Some(sample(1000, 768, 99)), &ranges, false, false, 0, false), RoundDecision::Reset(Some(sample(1000, 768, 99))));
        assert_eq!(decide_round(Some(sample(0, 768, 100)), None, &ranges, false, false, 0, false), RoundDecision::Reset(None));
    }

    #[test]
    fn zero_candidates_pressure_and_zero_standby_never_issue() {
        let baseline = sample(0, 768, 0);
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 500)), &[], false, false, 0, false), RoundDecision::SkipNoRange(sample(2000, 768, 500)));
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 500)), &ranges, false, true, 0, false), RoundDecision::SkipPressure(sample(2000, 768, 500)));
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 0, 500)), &ranges, false, false, 0, false), RoundDecision::Reset(Some(sample(2000, 0, 500))));
        assert_eq!(REREAD_PLAY_REQUEST_CAP_BYTES, 16 * MIB);
    }

    #[test]
    fn candidate_order_changes_after_first_long_load_and_grades_break_ties() {
        let candidates = [candidate(2, 0, MIB, 4, CandidateCohort::Match), candidate(1, 0, MIB, 7, CandidateCohort::FirstLoad), candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(choose_ranges(&candidates, 9 * MIB, false, 9 * MIB, 10).iter().map(|r| r.file).collect::<Vec<_>>(), [0, 1, 2]);
        assert_eq!(choose_ranges(&candidates, 9 * MIB, true, 9 * MIB, 10).iter().map(|r| r.file).collect::<Vec<_>>(), [2, 0, 1]);
    }

    #[test]
    fn candidate_selection_applies_beta_round_byte_and_open_limits() {
        let candidates = [candidate(0, 0, 4 * MIB, 7, CandidateCohort::FirstLoad), candidate(1, 0, 4 * MIB, 6, CandidateCohort::FirstLoad), candidate(2, 0, 4 * MIB, 5, CandidateCohort::FirstLoad)];
        let selected = choose_ranges(&candidates, 6 * MIB, false, 3 * MIB, 2);
        assert_eq!(selected.iter().map(|r| r.length).sum::<u64>(), 2 * MIB);
        assert_eq!(selected.len(), 1); // beta=2 MiB 이므로 beta 한도가 먼저 적용
        let limited = choose_ranges(&candidates, 30 * MIB, false, MIB, 2);
        assert_eq!(limited.iter().map(|r| r.length).sum::<u64>(), MIB);
    }

    #[test]
    fn ranges_left_by_a_round_cap_resume_before_new_high_grade_candidates() {
        let candidates = [
            candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad),
            RereadCandidate { range: Range { file: 1, offset: 0, length: MIB, grade: 1 }, cohort: CandidateCohort::Match, resume: true, late: false },
        ];
        assert_eq!(choose_ranges(&candidates, 6 * MIB, false, MIB, 1), [Range { file: 1, offset: 0, length: MIB, grade: 1 }]);
    }

    #[test]
    fn decision_uses_s0_for_reuse_threshold_and_current_standby_for_beta() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        let decision = decide_round(Some(sample(0, 768, 0)), Some(sample(2000, 48, 190)), &ranges, false, false, 0, false);
        let RoundDecision::Issue { ranges, s0_bytes, reused_bytes, .. } = decision else { panic!("the reuse threshold should be reached") };
        assert_eq!(s0_bytes, 3 * MIB);
        assert_eq!(reused_bytes, 760 * 1024);
        assert_eq!(ranges.iter().map(|range| range.length).sum::<u64>(), 64 * 1024, "beta uses the current 192 KiB standby sample");
    }

    #[test]
    fn ranges_beyond_the_round_open_limit_are_deferred_for_the_next_round() {
        let candidates: Vec<_> = (0..REREAD_ROUND_MAX_OPENS + 2).map(|file| candidate(file, 0, 64 * 1024, 7, CandidateCohort::FirstLoad)).collect();
        let selection = choose_ranges_with_deferred(&candidates, 60 * MIB, false, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_MAX_OPENS);
        assert_eq!(selection.ranges.len(), REREAD_ROUND_MAX_OPENS);
        assert_eq!(selection.deferred.iter().map(|range| range.file).collect::<Vec<_>>(), [REREAD_ROUND_MAX_OPENS, REREAD_ROUND_MAX_OPENS + 1]);
    }

    fn outcome() -> RereadOutcome {
        RereadOutcome::default()
    }

    #[test]
    fn transient_reasons_pause_and_the_other_reasons_stop_the_play() {
        let mut o = outcome();
        o.cancel_wait_max_ms = 101.0;
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Pause("cancel_completion_over_100ms"));
        let mut o = outcome();
        (o.opened_files, o.oplock_rejected) = (4, 3);
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Pause("oplock_not_granted_for_most_files"));
        let mut o = outcome();
        (o.stopped_reason, o.stop_play) = (Some("play_open_failure_limit"), true);
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Pause("play_open_failure_limit"));
        let mut o = outcome();
        (o.stopped_reason, o.stop_play) = (Some("play_miss_budget"), true);
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Pause("miss_request_budget_16_mib"));
        assert_eq!(judge_outcome(&outcome()), OutcomeVerdict::Continue);
        let mut o = outcome();
        o.stop_play = true;
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Stop("reread_worker_stopped"));
    }

    #[test]
    fn unconfirmed_completion_cpu_failure_and_the_daily_budget_win_over_every_pause_reason() {
        for reason in ["unconfirmed_io_completion", "thread_cpu_time_unavailable"] {
            let mut o = outcome();
            (o.stopped_reason, o.stop_play, o.cancel_wait_max_ms) = (Some(reason), true, 500.0);
            (o.opened_files, o.oplock_rejected) = (2, 2);
            assert_eq!(judge_outcome(&o), OutcomeVerdict::Stop(reason));
        }
        let mut o = outcome();
        (o.budget_exhausted, o.cancel_wait_max_ms, o.stopped_reason, o.stop_play) = (true, 500.0, Some("cancel_completion_over_100ms"), true);
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Stop(REREAD_DAILY_BUDGET_REASON));
    }

    #[test]
    fn the_pause_wait_doubles_from_60_s_up_to_600_s() {
        assert_eq!((0..6).map(pause_wait_ms).collect::<Vec<_>>(), [60_000, 120_000, 240_000, 480_000, 600_000, 600_000]);
        assert_eq!(pause_wait_ms(u32::MAX), REREAD_PAUSE_MAX_MS);
    }

    #[test]
    fn the_miss_window_drops_an_entry_exactly_600_s_after_it_was_added() {
        let mut window = VecDeque::from([(1_000, 10), (400_000, 5)]);
        assert_eq!(miss_bytes_in_window(&mut window, 600_999), 15, "599.999초 지난 항목은 아직 셈");
        assert_eq!(miss_bytes_in_window(&mut window, 601_000), 5, "600초가 되면 빠짐");
        assert_eq!(miss_bytes_in_window(&mut window, 1_000_000), 0);
    }

    #[test]
    fn the_first_round_is_issued_after_the_minimum_gap_without_waiting_for_the_reuse_threshold() {
        let ranges = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        let baseline = sample(0, 768, 0);
        assert_eq!(decide_round(Some(baseline), Some(sample(1999, 768, 0)), &ranges, false, false, 0, true), RoundDecision::WaitMinGap);
        let decision = decide_round(Some(baseline), Some(sample(2000, 768, 0)), &ranges, false, false, 0, true);
        assert!(matches!(decision, RoundDecision::Issue { trigger: IssueTrigger::FirstRound, .. }), "재사용량 0 이어도 발행함");
        assert_eq!(IssueTrigger::FirstRound.decision_name(), "issue_first_round");
        // 첫 회차가 아니면 같은 조건에서 문턱을 기다림
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 0)), &ranges, false, false, 0, false), RoundDecision::WaitThreshold);
        // 압박이면 첫 회차도 발행하지 않음
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 0)), &ranges, false, true, 0, true), RoundDecision::SkipPressure(sample(2000, 768, 0)));
    }

    #[test]
    fn ranges_left_by_a_round_cap_are_issued_after_the_minimum_gap_and_only_while_they_remain() {
        let resumed = RereadCandidate { resume: true, ..candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad) };
        let baseline = sample(0, 768, 0);
        assert_eq!(decide_round(Some(baseline), Some(sample(1999, 768, 0)), &[resumed], false, false, 0, false), RoundDecision::WaitMinGap);
        let decision = decide_round(Some(baseline), Some(sample(2000, 768, 0)), &[resumed], false, false, 0, false);
        assert!(matches!(decision, RoundDecision::Issue { trigger: IssueTrigger::ResumedRanges, .. }));
        // 넘긴 범위가 없으면 다시 재사용량 문턱과 시간 기준을 따름
        let plain = [candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad)];
        assert_eq!(decide_round(Some(baseline), Some(sample(2000, 768, 0)), &plain, false, false, 0, false), RoundDecision::WaitThreshold);
        assert!(matches!(decide_round(Some(baseline), Some(sample(30_000, 768, 0)), &plain, false, false, 0, false), RoundDecision::Issue { trigger: IssueTrigger::Time, .. }));
    }

    #[test]
    fn a_surge_stop_asks_for_a_boundary_search_unless_a_pause_or_stop_reason_comes_first() {
        let mut o = outcome();
        o.surge = true;
        assert_eq!(judge_outcome(&o), OutcomeVerdict::SearchBoundary);
        o.cancel_wait_max_ms = 101.0;
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Pause("cancel_completion_over_100ms"));
        o.stopped_reason = Some("unconfirmed_io_completion");
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Stop("unconfirmed_io_completion"));
    }

    /// 경계 `evicted` 앞의 후보는 미스, 그 뒤는 적중이라고 보고 이분 탐색을 끝까지 돌려 (경계, 읽은 표본 수)를 돌려줍니다.
    fn run_search(candidates: usize, evicted: usize) -> (usize, u32) {
        let mut search = BoundarySearch::new(candidates);
        while let Some(index) = search.next_probe() {
            search.record(index >= evicted);
        }
        (search.boundary(), search.steps())
    }

    #[test]
    fn the_boundary_search_finds_the_exact_boundary_for_every_split_of_a_small_list() {
        for candidates in 0..40 {
            for evicted in 0..=candidates {
                assert_eq!(run_search(candidates, evicted).0, evicted, "{candidates} 후보 중 앞 {evicted} 개가 밀려남");
            }
        }
    }

    #[test]
    fn the_boundary_search_handles_all_evicted_all_cached_and_a_single_candidate() {
        assert_eq!(run_search(1, 1), (1, 1));
        assert_eq!(run_search(1, 0), (0, 1));
        assert_eq!(run_search(0, 0), (0, 0), "후보가 없으면 읽지 않음");
        assert_eq!(run_search(1000, 1000).0, 1000);
        assert_eq!(run_search(1000, 0).0, 0);
    }

    #[test]
    fn the_boundary_search_reads_at_most_16_samples_and_keeps_only_the_proven_prefix() {
        assert_eq!(run_search(65_535, 40_000), (40_000, 16));
        // 후보가 17 단계로도 모자라게 많으면 16 단계에서 멈추고, 미스로 확인된 앞부분만 경계로 삼음
        let (boundary, steps) = run_search(1 << 20, 1 << 19);
        assert_eq!(steps, REREAD_BOUNDARY_MAX_STEPS);
        assert!(boundary <= 1 << 19, "확인되지 않은 후보는 제외하지 않음");
    }

    #[test]
    fn seqs_follow_the_assignment_order_and_a_newer_assignment_overrides_only_its_own_span() {
        let mut seqs = SeqMap::default();
        let (a, b, c) = (seqs.assign_next(0, 0, 3 * MIB), seqs.assign_next(1, 0, MIB), seqs.assign_next(0, 3 * MIB, MIB));
        assert!(a < b && b < c);
        assert_eq!((seqs.seq_at(0, 0), seqs.seq_at(0, 3 * MIB - 1), seqs.seq_at(0, 3 * MIB), seqs.seq_at(1, 0)), (a, a, c, b));
        assert_eq!(seqs.seq_at(0, 4 * MIB), 0, "순번을 준 적 없는 곳은 0");
        // 가운데 1 MiB 에 새 순번을 주면 앞뒤 조각은 원래 순번을 유지함
        let d = seqs.assign_next(0, MIB, MIB);
        assert_eq!((seqs.seq_at(0, MIB - 1), seqs.seq_at(0, MIB), seqs.seq_at(0, 2 * MIB - 1), seqs.seq_at(0, 2 * MIB)), (a, d, d, a));
        // 여러 구간에 걸친 새 순번은 걸친 구간을 모두 덮음
        let e = seqs.assign_next(0, 512 * 1024, 3 * MIB);
        assert_eq!((seqs.seq_at(0, 0), seqs.seq_at(0, 512 * 1024), seqs.seq_at(0, 3 * MIB + 512 * 1024 - 1), seqs.seq_at(0, 3 * MIB + 512 * 1024)), (a, e, e, c));
    }

    #[test]
    fn four_missed_ranges_in_a_row_reach_the_surge_and_any_other_range_resets_the_count() {
        let mut streak = 0;
        let reached: Vec<bool> = [true, true, true, true]
            .iter()
            .map(|&missed| {
                let (next, reached) = update_miss_streak(streak, missed);
                streak = next;
                reached
            })
            .collect();
        assert_eq!(reached, [false, false, false, true]);
        let (streak, reached) = update_miss_streak(3, false);
        assert_eq!((streak, reached), (0, false), "중간에 적중이나 판정 보류가 나오면 다시 셈");
        assert_eq!(update_miss_streak(2, true), (3, false));
    }

    #[test]
    fn the_miss_time_budget_starts_full_refills_20_ms_per_second_and_may_go_negative() {
        let mut budget = MissTimeBudget::default();
        assert_eq!((budget.available_ms(), budget.ready()), (2_000, true), "플레이 시작 때는 가득 참");
        budget.charge(2_000);
        assert_eq!((budget.available_ms(), budget.ready(), budget.wait_until_ready_ms()), (0, false, 10_000), "0 에서 200 ms 까지 10초");
        budget.refill(5_000);
        assert_eq!(budget.available_ms(), 100);
        budget.refill(10_000);
        assert!(budget.ready() && budget.wait_until_ready_ms() == 0, "200 ms 에서 재개");
        budget.refill(1_000_000);
        assert_eq!(budget.available_ms(), 2_000, "가득 찬 값을 넘지 않음");
        budget.charge(2_500);
        assert_eq!(budget.available_ms(), 0, "음수이면 쓸 수 있는 시간은 0");
        assert_eq!(budget.wait_until_ready_ms(), (200 + 500) * 1000 / 20, "초과분만큼 더 기다림");
        budget.refill(0);
        assert_eq!(budget.wait_until_ready_ms(), 35_000, "시각이 거꾸로 가면 채우지 않음");
    }

    #[test]
    fn a_boundary_search_is_allowed_the_first_time_and_after_a_quarter_of_the_standby_list_was_reused() {
        let last = sample(1_000, 1_000, 500);
        assert!(search_allowed(None, Some(sample(2_000, 800, 500))), "이 플레이에서 한 적이 없음");
        assert!(search_allowed(Some(last), None), "표본이 없으면 허용");
        assert!(!search_allowed(Some(last), Some(sample(2_000, 800, 749))), "249 페이지 < 1/4");
        assert!(search_allowed(Some(last), Some(sample(2_000, 800, 750))), "정확히 1/4");
        assert!(search_allowed(Some(last), Some(sample(2_000, 800, 499))), "누계가 거꾸로 갔으면 허용");
    }

    #[test]
    fn the_round_target_is_a_fixed_order_prefix_of_one_third_of_the_standby_list() {
        let gib = 1024 * MIB;
        let candidates = [candidate(2, 0, 4 * gib, 4, CandidateCohort::FirstLoad), candidate(1, 0, 4 * gib, 7, CandidateCohort::FirstLoad), candidate(0, 0, 4 * gib, 7, CandidateCohort::FirstLoad)];
        let target = select_round_target(&candidates, false, 18 * gib); // 한도는 6 GiB (대기 목록의 3분의 1)
        assert_eq!(target.iter().map(|c| (c.range.file, c.range.length)).collect::<Vec<_>>(), [(0, 4 * gib), (1, 2 * gib)], "높은 등급부터, 한도에 걸친 범위는 앞부분만");
        let resumed = [RereadCandidate { resume: true, ..candidates[0] }, candidates[1], candidates[2]];
        assert_eq!(select_round_target(&resumed, false, 18 * gib).iter().map(|c| c.range.file).collect::<Vec<_>>(), [0, 1], "넘긴 구간 표시는 대상 선정 순서에 영향을 주지 않음");
        assert!(select_round_target(&candidates, false, 0).len() == 3, "1/3 이 1 GiB 미만이면 줄이지 않고 기존 우선순위로 고름");
        assert_eq!(select_round_target(&candidates, false, 90 * gib).len(), 3, "대상이 후보 전체보다 크면 전체");
    }

    #[test]
    fn the_two_second_gap_counts_from_the_real_issue_time_not_the_sample_time() {
        assert!(issue_gap_elapsed(None, 0));
        assert!(!issue_gap_elapsed(Some(10_400), 11_999), "표본은 10.0초였어도 실제 발행이 10.4초면 12.0초 표본은 이르다");
        assert!(issue_gap_elapsed(Some(10_400), 12_400));
    }

    #[test]
    fn the_baseline_for_the_next_round_is_the_issue_sample_while_ranges_remain_and_the_first_round_needs_no_gap() {
        let issued = sample(10_000, 768, 5);
        let now = sample(12_000, 700, 9);
        assert_eq!(round_baseline(Some(sample(1, 1, 1)), now, Some(issued), true, false), Some(sample(1, 1, 1)), "이미 있는 기준은 그대로");
        assert_eq!(round_baseline(None, now, Some(issued), true, false), Some(issued));
        assert_eq!(round_baseline(None, now, Some(issued), false, false), None, "넘긴 범위가 없으면 새로 잡음");
        let first = round_baseline(None, now, None, false, true).unwrap();
        assert_eq!((first.at_ms, first.standby_pages), (10_000, 700));
        // 이 기준으로 직전 발행 뒤 2초가 지난 주기에는 바로 발행하고, 1999 ms 에서는 발행하지 않음
        let ranges = [RereadCandidate { resume: true, ..candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad) }];
        assert!(matches!(decide_round(Some(issued), Some(sample(12_000, 768, 5)), &ranges, false, false, 10_000, false), RoundDecision::Issue { trigger: IssueTrigger::ResumedRanges, .. }));
        assert_eq!(decide_round(Some(issued), Some(sample(11_999, 768, 5)), &ranges, false, false, 10_000, false), RoundDecision::WaitMinGap);
    }

    #[test]
    fn a_time_budgeted_round_does_not_pause_for_a_slow_cancel_and_waits_for_the_budget_instead() {
        let mut o = outcome();
        (o.time_budgeted, o.cancel_wait_max_ms) = (true, 500.0);
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Continue);
        o.stopped_reason = Some("miss_time_budget");
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Pause("miss_time_budget"));
        o.stopped_reason = Some("unconfirmed_io_completion");
        o.stop_play = true;
        assert_eq!(judge_outcome(&o), OutcomeVerdict::Stop("unconfirmed_io_completion"), "입출력 완료 미확인 중지가 우선");
        let mut idle = outcome();
        idle.cancel_wait_max_ms = 500.0;
        assert_eq!(judge_outcome(&idle), OutcomeVerdict::Pause("cancel_completion_over_100ms"), "게임이 없을 때는 기존 규칙 그대로");
    }

    fn confirm(reused_pages: u64, standby_pages: u64) -> Option<Confirm> {
        Some(Confirm { reused_pages, standby_pages })
    }

    #[test]
    fn a_confirmation_is_stored_with_its_seq_and_kept_on_the_pieces_left_when_a_span_is_split() {
        let mut seqs = SeqMap::default();
        let first = seqs.assign_confirmed(0, 0, 4 * MIB, confirm(10, 100));
        let second = seqs.assign_confirmed(0, MIB, MIB, confirm(20, 100));
        let pieces = seqs.pieces(0, 0, 4 * MIB);
        assert_eq!(
            pieces,
            [
                SeqPiece { start: 0, end: MIB, seq: first, confirm: confirm(10, 100) },
                SeqPiece { start: MIB, end: 2 * MIB, seq: second, confirm: confirm(20, 100) },
                SeqPiece { start: 2 * MIB, end: 4 * MIB, seq: first, confirm: confirm(10, 100) },
            ],
            "가운데에 새 값을 주면 앞뒤 조각은 원래 순번과 확인 기록을 유지함"
        );
        // 순번을 준 적 없는 곳은 순번 0 의 빈 조각으로 이어짐
        assert_eq!(seqs.pieces(0, 3 * MIB, 3 * MIB).last(), Some(&SeqPiece { start: 4 * MIB, end: 6 * MIB, seq: 0, confirm: None }));
        // 확인 기록 없이 순번만 주면 그 구간의 확인 기록은 없어짐
        seqs.assign_next(0, 0, MIB);
        assert_eq!(seqs.pieces(0, 0, MIB)[0].confirm, None);
    }

    #[test]
    fn clearing_a_confirmation_keeps_the_seq_and_leaves_the_neighbouring_pieces_alone() {
        let mut seqs = SeqMap::default();
        let seq = seqs.assign_confirmed(0, 0, 4 * MIB, confirm(10, 100));
        seqs.clear_confirm(0, MIB, 2 * MIB);
        let pieces = seqs.pieces(0, 0, 4 * MIB);
        assert_eq!(
            pieces.iter().map(|piece| (piece.start, piece.end, piece.seq, piece.confirm.is_some())).collect::<Vec<_>>(),
            [(0, MIB, seq, true), (MIB, 3 * MIB, seq, false), (3 * MIB, 4 * MIB, seq, true)]
        );
        seqs.clear_confirm(9, 0, MIB); // 구간이 없는 파일은 무시함
        assert_eq!(seqs.seq_at(0, 2 * MIB), seq);
    }

    #[test]
    fn the_reuse_since_a_confirmation_is_unknown_when_the_sample_cannot_be_trusted() {
        let at_confirm = Confirm { reused_pages: 100, standby_pages: 50 };
        assert_eq!(at_confirm.reused_since(confirm(100, 40)), Some(0));
        assert_eq!(at_confirm.reused_since(confirm(130, 40)), Some(30));
        assert_eq!(at_confirm.reused_since(confirm(99, 40)), None, "누계가 거꾸로 감");
        assert_eq!(at_confirm.reused_since(None), None, "지금 값이 없음");
        assert_eq!(Confirm { reused_pages: 100, standby_pages: 0 }.reused_since(confirm(100, 40)), None, "확인 때의 목록 크기가 0 이면 표본으로 쓰지 않음");
    }

    #[test]
    fn a_rounds_confirmation_takes_the_end_value_unless_the_reuse_counter_grew_during_the_round() {
        assert_eq!(pick_confirm(confirm(10, 5), confirm(10, 6)), confirm(10, 6), "누계가 늘지 않았으면 끝의 값");
        assert_eq!(pick_confirm(confirm(10, 5), confirm(12, 6)), confirm(10, 5), "늘었으면 시작의 값 (더 이른 값이 안전한 쪽)");
        assert_eq!(pick_confirm(None, confirm(10, 6)), None);
        assert_eq!(pick_confirm(confirm(10, 5), None), None);
    }

    #[test]
    fn interval_sets_find_a_point_and_count_overlapping_bytes_per_file() {
        let mut spans = Intervals::default();
        spans.insert(0, MIB, 3 * MIB);
        spans.insert(0, 5 * MIB, 6 * MIB);
        spans.insert(1, 0, MIB);
        assert!(spans.contains(0, MIB) && spans.contains(0, 3 * MIB - 1) && !spans.contains(0, 3 * MIB) && !spans.contains(0, 0) && spans.contains(1, 0) && !spans.contains(2, 0));
        let range = |file, offset, length| Range { file, offset, length, grade: 1 };
        assert_eq!(spans.overlap_bytes(&range(0, 0, 10 * MIB)), 3 * MIB);
        assert_eq!(spans.overlap_bytes(&range(0, 2 * MIB, MIB)), MIB);
        assert_eq!(spans.overlap_bytes(&range(0, 3 * MIB, 2 * MIB)), 0);
        assert_eq!(spans.overlap_bytes(&range(1, 0, MIB / 2)), MIB / 2);
    }

    #[test]
    fn a_boundary_search_is_settled_only_when_no_position_is_left_to_read() {
        let mut search = BoundarySearch::new(8);
        assert!(!search.settled());
        while search.next_probe().is_some() {
            search.record(true);
        }
        assert!(search.settled());
        // 최대 단계에 닿았지만 좁혀지지 않은 경우는 끝난 것이 아님
        let mut wide = BoundarySearch::new(1 << 20);
        while wide.next_probe().is_some() {
            wide.record(false);
        }
        assert!(wide.steps() == REREAD_BOUNDARY_MAX_STEPS && !wide.settled());
    }

    #[test]
    fn the_budget_wait_until_full_is_100_seconds_from_empty() {
        let mut budget = MissTimeBudget::default();
        budget.charge(2_000);
        assert_eq!(budget.wait_until_full_ms(), 100_000);
        budget.refill(40_000);
        assert_eq!(budget.wait_until_full_ms(), 60_000);
        budget.refill(1_000_000);
        assert_eq!(budget.wait_until_full_ms(), 0);
    }

    #[test]
    fn a_late_candidate_is_picked_after_the_others_of_its_grade_but_before_a_lower_grade() {
        let late = RereadCandidate { late: true, ..candidate(0, 0, MIB, 7, CandidateCohort::FirstLoad) };
        let candidates = [late, candidate(1, 0, MIB, 7, CandidateCohort::FirstLoad), candidate(2, 0, MIB, 3, CandidateCohort::FirstLoad)];
        assert_eq!(choose_ranges(&candidates, 90 * MIB, false, 90 * MIB, 10).iter().map(|range| range.file).collect::<Vec<_>>(), [1, 0, 2]);
    }
}
