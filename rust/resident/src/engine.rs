//! 상주 서비스의 한 단계 루프: 판단 규칙 모듈과 운영체제 모듈을 이어, 1초마다 계획 파일·프로세스 표본·게임 중 다시 읽기를 살피고
//! 게임이 실행 중이 아닐 때의 일(예열·캐시 점검)을 합니다. 판단은 규칙 모듈에 있고 여기는 순서와 기록만 맡습니다.

use crate::budget::{Ledger, ReadKind};
use crate::constants::*;
use crate::guarded_walk::{lift_with_budget_stop as guarded_lift, probe_with_budget_stop as guarded_probe, GuardedReport, OpenGate, SkipReason, StopCheck, StopReason};
use crate::load_monitor::LoadMonitor;
use crate::os::clock::filetime_now;
use crate::os::disk::DiskMonitor;
use crate::os::guarded_read::GuardedReader;
use crate::os::memory::{available_mib, memory_status, pagefile_written_bytes, LowMemoryNotice};
use crate::os::processes::Sampler;
use crate::os::reread::{RereadOutcome, RereadTicket, RereadWorker};
use crate::os::watch::{DirWatcher, Notice};
use crate::plan::{normalize_path, warm_ranges, ConfigStamp, Game, Plan, Range, SetData};
use crate::plan_io::{config_stamp, PlanFile, PlanRead};
use crate::plan_watch::{Input, PlanWatch, Verdict};
use crate::probe_rules::{lift_gained_nothing, missing_ratio, needs_rewarm, pick_samples, probe_may_request_lift};
use crate::records::{OpLine, PlayRecord, RereadRoundLine};
use crate::repeat_keep::{self, RepeatChecks};
use crate::reread_rules::{
    decide_round, issue_gap_elapsed, judge_outcome, miss_bytes_in_window, pause_wait_ms, pick_confirm, play_request_cap_bytes, round_baseline, search_allowed, select_round_target, CandidateCohort,
    Confirm, Intervals, MissTimeBudget, OutcomeVerdict, RereadCandidate, RoundDecision, SeqMap, StandbySample, REREAD_DAILY_BUDGET_REASON,
};
use crate::stop::{PublishGate, StopSignal};
use crate::store::Store;
use crate::timefmt::{day_number, utc_string};
use crate::tracker::{Event, Tracker};
use crate::walk_stops::{idle_may_start, start_blocker, stop_label_with_load, stop_reason, BusyCause, IdleGate, SampleState, Signals, StartGate};
use crate::warm_rules::{
    allowance_stop, choose_target, disk_state, may_prewarm, observe_due, probe_order, warm_allowance, DiskReadDelayWindow, DiskState, ForeignLoadWindow, ForeignRates, ProbeRound,
};
use std::borrow::Cow;
use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::path::PathBuf;
use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::Arc;
use std::time::{Duration, Instant};

mod idle_keep;
mod rewarm;
use idle_keep::IdleKeep;
use rewarm::StopStreak;

/// 디스크 상태를 알 수 없어 멈춘 뒤 다시 시도하기까지의 대기. 디스크가 바빠 멈춘 경우의 대기는 5초에서 이 값까지 늘어납니다 (`warm_rules::next_busy_retry`).
const BUSY_RETRY_MS: u64 = BUSY_RETRY_MAX_MS;
const NO_MEMORY_RETRY_MS: u64 = 5 * 60_000;
const WAIT_LOG_INTERVAL_MS: u64 = 10 * 60_000;
/// 모아 둔 회차 진단 기록을 파일에 쓰는 간격.
const ROUNDS_FLUSH_EVERY_MS: u64 = 30_000;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
enum WaitAction {
    Lift,
    Probe,
}

impl WaitAction {
    fn label(self) -> &'static str {
        match self {
            Self::Lift => "lifting",
            Self::Probe => "probe",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
enum WaitReason {
    DiskBusy(BusyCause),
    DiskUnknown,
    MemoryLow,
    MemoryUnknown,
}

impl WaitReason {
    fn label(self) -> &'static str {
        match self {
            Self::DiskBusy(BusyCause::OtherIo) => "disk_busy (other_io)",
            Self::DiskBusy(BusyCause::Observation) => "disk_busy (observation)",
            Self::DiskBusy(BusyCause::ObservationFailed) => "disk_busy (observation_failed)",
            Self::DiskBusy(BusyCause::SlowRead) => "disk_busy (slow_read)",
            Self::DiskUnknown => "disk_unknown",
            Self::MemoryLow => "low_available_memory",
            Self::MemoryUnknown => "available_memory_unknown",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
struct WaitLogKey {
    game: String,
    action: WaitAction,
    reason: WaitReason,
}

struct WaitLogState {
    started_ms: u64,
    last_logged_ms: Option<u64>,
    retries: u32,
}

#[derive(Clone)]
struct WarmRequest {
    /// `None` 는 서비스 시작·새 계획 파일 뒤의 일반 예열 요청입니다.
    game: Option<String>,
    requested_at_ms: u64,
    retry_at_ms: u64,
    retries: u32,
    waiting: bool,
    /// 디스크가 바빠 이어서 멈춘 횟수: 다시 시도하기까지의 대기를 5초에서 60초까지 늘리는 데 씁니다.
    busy_streak: u32,
    /// 이 요청이 디스크가 바빠 멈추기 전까지 재시도로 읽은 누적 바이트 (배경 요청 하나의 상한 판정용).
    read_total: u64,
    /// 런처 실행이나 제어 코드 128 로 걸린 플레이 직전 예열 요청이면 참. 같은 게임의 요청은 하나로 합치고, 합친 요청에 플레이 직전 요청이 섞였으면 플레이 직전 예열로 처리합니다.
    /// 이 표시는 그 요청에만 붙고 요청이 끝나면 함께 사라지므로, 같은 게임의 다른 요청(일반 요청, 캐시 점검에서 온 요청)의 읽기 종류에는 영향을 주지 않습니다.
    before_play: bool,
}

pub struct Engine<'a> {
    data_dir: PathBuf,
    echo: bool,
    store: Store,
    stop: &'a StopSignal,
    started: Instant,
    plan_file: PlanFile,
    plan_watch: PlanWatch,
    plan: Option<Arc<Plan>>,
    plan_active: bool,
    last_verdict: String,
    next_plan_check_ms: u64,
    world: World,
    ledger: Ledger,
    play: Option<PlayState>,
    watchers: Vec<DirWatcher>,
    reread_gates: HashMap<String, Arc<PublishGate>>,
    /// 이번 실행에서 게임이 실행되기 전에 예열이 끝까지 간 범위: 게임 → 파일 번호 → 구간. 다시 읽기는 여기에 든 범위만 읽습니다.
    prewarmed: HashMap<String, HashMap<u64, BTreeMap<u64, u64>>>,
    /// 게임별 예열이 범위를 끝낸 실제 순서와 그때 범위 목록의 지문: 범위 목록이 같을 때만 순번의 기준으로 씁니다.
    prewarm_order: HashMap<String, (u64, Vec<Range>)>,
    /// 게임별 예열이 끝난 범위에 붙일 확인 기록: 예열을 시작할 때와 끝났을 때의 대기 목록 우선순위 5 값으로 고른 것입니다 (`prewarm_order` 와 함께 갱신·삭제).
    prewarm_confirm: HashMap<String, Option<Confirm>>,
    /// 제어 코드 128 이 게임별로 마지막에 받아들여진 시각 (60초에 한 번만 받음).
    prewarm_requested_at_ms: HashMap<String, u64>,
    changes_tx: Sender<Notice>,
    pause_until_ms: HashMap<String, u64>,
    /// 게임별로 바뀐 범위 목록 파일(정규화한 경로)만 일시 중지하는 시각: 예열·캐시 점검·게임 시작 시 접근에서 그 파일만 뺍니다 (이슈 #456).
    pause_files_until_ms: HashMap<String, HashMap<String, u64>>,
    /// 게임별 예열 요청. 바쁜 게임의 재시도와 새 런처 요청을 따로 보존합니다.
    warm_requests: VecDeque<WarmRequest>,
    /// 캐시 점검 회차: 예열 재시도 대기와 따로 돌고, 회차마다 예열할 범위 목록이 있는 게임을 모두 점검합니다.
    probe_round: ProbeRound,
    /// 예열이 끝까지 갔는데 디스크에서 읽은 것이 없던 게임이 점검에서 예열 요청을 다시 낼 수 있게 되는 시각 (`NO_GAIN_LIFT_PAUSE_MS`).
    lift_no_gain_until_ms: HashMap<String, u64>,
    next_watch_retry_ms: u64,
    wait_logs: HashMap<WaitLogKey, WaitLogState>,
    /// 건너뜀 줄을 마지막으로 남긴 때: 게임·행동·사유마다 첫 줄과 그 뒤 10분마다만 남깁니다.
    skip_logs: HashMap<(String, WaitAction, &'static str), u64>,
    reread_worker: Option<RereadWorker>,
    /// 회차 진단 기록을 마지막으로 파일에 쓴 시각(ms).
    last_round_flush_ms: u64,
    reread_finishing: VecDeque<PlayState>,
    pagefile_samples: VecDeque<(u64, Option<u64>)>,
    bad_match_ranges_logged: HashSet<(String, u64)>,
    bad_idle_only_logged: HashSet<(String, u64)>,
    /// 게임이 실행 중이 아닐 때 예열한 범위를 캐시에서만 다시 읽어 유지하는 상태 (`engine/idle_keep.rs`).
    idle_keep: IdleKeep,
    /// 이 서비스가 시작된 시각 (FILETIME): 배경 재예열 간격은 이번 실행에서 끝난 예열만 기준으로 합니다.
    run_start_ft: u64,
    /// 게임마다 이번 실행에서 마지막으로 플레이가 끝난 시각(FILETIME, 없으면 이번 실행에서 끝난 적 없음): 그 게임의 배경 재예열을 다시 허용하는 조건에 씁니다.
    last_play_end_ft: HashMap<String, u64>,
    /// 게임·작업마다 같은 사유로 이어서 멈춘 기록: 같은 줄이 로그를 채우지 않게 요약만 남기는 데 씁니다.
    stop_streaks: HashMap<(String, WaitAction), StopStreak>,
}

/// 진행 중인 플레이 하나의 상태.
struct PlayState {
    game: String,
    load: LoadMonitor,
    record: PlayRecord,
    set_fingerprint: Option<u64>,
    plan_config_stamp: Option<ConfigStamp>,
    update_started: bool,
    files_changed: bool,
    /// 시스템의 메모리 부족 알림 (게임 중 다시 읽기의 압박 판정에 씀).
    low_memory: Option<LowMemoryNotice>,
    /// 시작 때 게임 읽기 속도가 높아 다시 읽기를 미뤘고, 속도가 내려가면 시작을 다시 시도해야 하는가.
    start_retry_after_load: bool,
    reread: RereadPlayState,
}

#[derive(Default)]
struct RereadPlayState {
    started: bool,
    stopped: bool,
    stop_reason: Option<String>,
    previous: Option<StandbySample>,
    last_sample: Option<StandbySample>,
    resume_ranges: Vec<Range>,
    excluded_ranges: Vec<Range>,
    excluded_files: HashSet<usize>,
    ticket: Option<RereadTicket>,
    /// 끝난 회차들이 발행한 요청 바이트의 합 (진행 중인 회차는 티켓에서 더함).
    requested_done: u64,
    disks: Vec<String>,
    /// 압박으로 취소한 티켓의 세대: 같은 티켓은 건너뜀 횟수에 한 번만 셉니다.
    cancelled_ticket: Option<u64>,
    /// 플레이 끝 로그 줄의 앞부분: 마지막 회차의 정산이 끝난 뒤 요약을 붙여 남깁니다.
    end_log_prefix: String,
    /// 다시 읽기를 켠 때와, 멈춘 뒤 고정한 켜져 있던 시간(초).
    started_at: Option<Instant>,
    active_seconds: Option<f64>,
    /// 회차를 건너뛰거나 취소한 사유별 횟수.
    skipped_reasons: BTreeMap<String, u32>,
    /// 회차 판단 결과별 횟수와, 고를 범위가 없던 마지막 판단 때의 후보 수.
    decisions: BTreeMap<String, u32>,
    no_range_candidates_last: Option<u64>,
    /// 마지막 발행 시각(없으면 첫 표본 시각): 시간 기준 발행의 기준.
    last_issue_ms: Option<u64>,
    /// 플레이를 시작하거나 재개한 뒤 발행한 회차 수: 0 이면 다음 회차는 재사용량 문턱을 기다리지 않습니다.
    rounds_since_start: u32,
    /// 플레이를 시작할 때의 가용 메모리 하한(MiB): 계획이 이 값을 바꾸면 이 플레이의 다시 읽기를 멈춥니다 (하한은 읽을 수 있는 양을 정함).
    start_floor_mib: Option<u64>,
    /// 범위가 마지막으로 캐시에 있다고 확인된 순번(예열 순서 < 게임 중 회차의 적중 확인 순서).
    seqs: SeqMap,
    /// 연속 미스로 회차가 멈춰 밀려난 경계 찾기를 할 차례인가, 마지막으로 찾기를 시작한 시각(ms).
    search_pending: bool,
    last_search_ms: Option<u64>,
    /// 경계 찾기 횟수, 그것으로 제외한 범위의 바이트 합, 경계 찾기가 디스크로 요청한 바이트.
    search_count: u32,
    search_excluded_bytes: u64,
    search_disk_bytes: u64,
    candidate_r4a1_bytes: u64,
    candidate_r4a2_bytes: u64,
    candidate_r4c_bytes: u64,
    kept_r4a1_bytes: u64,
    kept_r4a2_bytes: u64,
    kept_r4c_bytes: u64,
    trimmed_bytes: u64,
    cache_hit_bytes: u64,
    s0_bytes_last: u64,
    reused_bytes_last: u64,
    rounds: u32,
    round_elapsed_ms: u64,
    thread_cpu_ms: u64,
    oplock_rejected: u32,
    oplock_broken: u32,
    open_errors: u32,
    open_failures: u32,
    misses: u32,
    /// 캐시 적중으로 확인되지 않은 요청 수.
    unconfirmed: u32,
    /// 판정 보류 표본 수와, 범위(파일 번호, 시작 오프셋)별 연속 보류 횟수.
    undecided_samples: u32,
    /// 미확인 뒤 다른 위치에서 표본을 다시 읽은 횟수와, 그중 둘째 표본이 적중이어서 범위를 계속 읽은 횟수(재확인에서 적중한 횟수).
    rechecks: u32,
    rechecks_survived: u32,
    undecided_streak: HashMap<(usize, u64), u32>,
    miss_request_bytes: u64,
    /// 최근 600초의 캐시 미스 요청 길이 계산용: (회차가 끝난 시각 ms, 그 회차의 미스 요청 길이).
    miss_window: VecDeque<(u64, u64)>,
    /// 일시 중지 중이면 시작한 시각(ms)과 재개할 수 있게 되는 시각(ms).
    paused_since_ms: Option<u64>,
    resume_at_ms: u64,
    /// 캐시 적중이 있는 정상 회차 없이 이어서 일시 중지한 횟수: 다음 대기 시간을 정합니다.
    consecutive_pauses: u32,
    pause_count: u32,
    resume_count: u32,
    last_pause_reason: Option<String>,
    paused_total_ms: u64,
    /// 마지막 재개 때의 열기 실패 누계: 재개 뒤 열기 실패 상한은 이 값 이후로 셉니다.
    open_failures_base: u32,
    /// 게임 시작 때 가져온, 이번 실행에서 예열이 끝난 범위 (파일 번호 → 구간).
    prewarmed: HashMap<u64, BTreeMap<u64, u64>>,
    /// 게임이 실행될 때 게임이 없을 때의 유지 회차가 아직 끝나지 않아 순번을 못 받았으면, 그 회차가 정산된 뒤 받아야 할 범위 목록 지문 (첫 회차를 내기 전에 넘겨받음).
    await_idle_seqs: Option<u64>,
    /// 미스 시간 한도(게임 중 전용)와, 그 한도에서 청구한 시간의 합(ms), 한도가 채워지기를 기다리느라 일시 중지한 횟수.
    miss_time: MissTimeBudget,
    time_charged_ms: u64,
    time_waits: u32,
    /// 마지막으로 회차(또는 경계 찾기)를 발행한 때의 대기 목록 표본: 넘긴 범위를 잇는 다음 회차의 기준 표본입니다.
    last_issue_sample: Option<StandbySample>,
    /// 마지막으로 경계 찾기를 맡긴 때의 대기 목록 표본: 다음 경계 찾기를 허용할 만큼 재사용이 늘었는지 봅니다.
    last_search_sample: Option<StandbySample>,
    /// 마지막으로 회차나 경계 찾기가 실제로 수락된 시각(ms): 최소 간격(2초)은 기준 표본의 시각이 아니라 이 시각에서 셉니다.
    last_issue_actual_ms: Option<u64>,
    /// 이 한 바퀴의 대상 구간(첫 회차가 고른 범위와 상한 때문에 넘긴 범위)과, 지금까지 실제로 처리한 구간. 한 바퀴가 끝나면 둘 다 비웁니다.
    /// 이어 읽을 구간(`resume_ranges`)은 결과를 정산할 때마다 대상에서 처리한 구간과 제외한 구간을 빼서 새로 셉니다.
    lap_target: Vec<Range>,
    lap_done: Vec<Range>,
    /// 마지막 한 바퀴의 대상 바이트와 처리한 바이트 (한 바퀴가 끝나도 다음 바퀴를 시작할 때까지 진단용으로 남김).
    lap_total_bytes: u64,
    lap_processed_bytes: u64,
    /// 이 한 바퀴에서 재사용량 문턱과 시간 기준을 거치지 않고 낸 회차(첫 회차, 이어 읽기 회차)의 요청 바이트 합: 대상 크기의 2배를 넘으면 보호 장치가 한 바퀴를 끝냅니다.
    lap_free_bytes: u64,
    lap_guard_ends: u32,
    /// 진행 중인 회차를 문턱을 거치지 않고 냈는가, 한도 대기에서 재개한 뒤의 첫 회차인가.
    round_free: bool,
    round_after_resume: bool,
    /// 진행 중인 회차를 낼 때와 결과를 받을 때의 대기 목록 우선순위 5 값: 그 회차에서 적중한 범위의 확인 기록을 고르는 데 씁니다.
    round_start_lists: Option<Confirm>,
    round_end_lists: Option<Confirm>,
    /// 재개 뒤 첫 회차가 캐시에서 1 MiB 미만을 읽고 다시 한도를 다 쓴 일의 연속 횟수와, 재개 뒤 첫 회차의 수.
    starved_resumes: u32,
    resume_rounds: u32,
    /// 게임 중 후보에서 빠진 확인 기록 없는 범위의 바이트(마지막 판단 때 값), 발행한 범위 가운데 확인 뒤 재사용량이 0 인 바이트·0 보다 큰 바이트·목록 크기 이상인 바이트의 합.
    unconfirmed_dropped_bytes: u64,
    target_zero_bytes: u64,
    target_reused_bytes: u64,
    target_late_bytes: u64,
    /// 확인 뒤 재사용량이 0 인 범위에서 느린 완료로 건너뛴 횟수와 그 요청이 청구한 시간(ms).
    zero_reuse_skips: u32,
    zero_reuse_charged_ms: u64,
    /// 범위(파일 번호, 시작 오프셋)별로 확인 뒤 재사용량 0 의 느린 완료가 이어진 횟수: `REREAD_UNDECIDED_LIMIT` 번 이어지면 그 범위는 기존 판정(미스로 봄)으로 돌아갑니다. 적중이 확인되면 지웁니다.
    zero_reuse_streak: HashMap<(usize, u64), u32>,
    /// 진행 중인 회차(또는 경계 찾기)를 발행할 때의 진단 기록 입력: 결과를 받으면 `reread_rounds.jsonl` 에 한 줄로 남깁니다.
    round_issue: Option<RoundIssue>,
    /// 이전 플레이에서 되풀이해 읽힌 범위와 제외된 범위가 캐시에 올라왔는지 확인하는 상태와 진단 누계.
    repeat: RepeatChecks,
}

/// 회차나 경계 찾기를 발행할 때 적어 두는 진단 기록 입력.
#[derive(Debug, Clone)]
struct RoundIssue {
    kind: &'static str,
    trigger: &'static str,
    standby_bytes: u64,
    reused_bytes: u64,
    ranges: u32,
    range_bytes: u64,
    /// 후보에서 빠진 확인 기록 없는 바이트와, 고른 범위 가운데 확인 뒤 재사용량이 0 인 바이트·0 보다 큰 바이트·목록 크기 이상인 바이트.
    dropped_bytes: u64,
    zero_bytes: u64,
    reused_bytes_by_range: u64,
    late_bytes: u64,
    /// 고른 범위 가운데 이전 플레이에서 되풀이해 읽힌 범위에서 온 바이트.
    kept_repeat_bytes: u64,
}

impl RereadPlayState {
    /// 한 바퀴가 진행 중인가 (대상이 정해졌고 아직 끝나지 않음).
    fn lap_active(&self) -> bool {
        !self.lap_target.is_empty()
    }

    /// 새 한 바퀴를 시작합니다: 대상은 첫 회차가 고른 범위와 상한 때문에 넘긴 범위입니다.
    fn begin_lap(&mut self, picked: &[Range], deferred: &[Range]) {
        self.lap_target = picked.iter().chain(deferred).copied().collect();
        self.lap_done.clear();
        self.lap_total_bytes = self.lap_target.iter().map(|range| range.length).sum();
        self.lap_processed_bytes = 0;
        self.lap_free_bytes = 0;
    }

    /// 한 바퀴를 끝냅니다: 이어 읽을 구간도 함께 비웁니다.
    fn end_lap(&mut self) {
        self.lap_target.clear();
        self.lap_done.clear();
        self.lap_free_bytes = 0;
        self.resume_ranges.clear();
    }

    /// 회차 결과를 정산한 뒤 한 바퀴가 끝났는지 판단합니다: 처리한 구간을 더하고, 대상에서 처리한 구간과 제외한 구간을 뺀 것을 이어 읽을 구간으로 삼습니다.
    /// 이어 읽을 구간이 없으면 한 바퀴가 끝납니다. 문턱을 거치지 않고 낸 회차의 요청 바이트 합이 대상 크기의 2배를 넘으면 보호 장치로 한 바퀴를 끝내고 횟수를 셉니다.
    fn settle_lap(&mut self, outcome: &RereadOutcome) {
        self.lap_done.extend(outcome.processed_ranges.iter().copied());
        self.lap_processed_bytes = self.lap_processed_bytes.saturating_add(outcome.processed_ranges.iter().map(|range| range.length).sum());
        if self.round_free {
            self.lap_free_bytes = self.lap_free_bytes.saturating_add(outcome.requested_bytes);
        }
        self.resume_ranges = lap_pending(&self.lap_target, &self.lap_done, &self.excluded_ranges, &self.excluded_files);
        if self.resume_ranges.is_empty() {
            self.end_lap();
        } else if self.lap_free_bytes > self.lap_total_bytes.saturating_mul(2) {
            self.lap_guard_ends = self.lap_guard_ends.saturating_add(1);
            self.end_lap();
        }
    }

    /// 압박으로 진행 중인 회차를 취소한 횟수: 같은 티켓은 압박이 이어져도 한 번만 셉니다.
    fn note_round_cancel(&mut self, reason: &str) {
        let generation = self.ticket.as_ref().map(|ticket| ticket.generation);
        if self.cancelled_ticket != generation {
            self.cancelled_ticket = generation;
            self.note_skip(&format!("{reason}_during_round"));
        }
    }

    fn note_decision(&mut self, name: &str) {
        *self.decisions.entry(name.to_string()).or_default() += 1;
    }

    fn note_skip(&mut self, reason: &str) {
        *self.skipped_reasons.entry(reason.to_string()).or_default() += 1;
    }

    fn is_paused(&self) -> bool {
        self.paused_since_ms.is_some()
    }

    /// 일시 중지를 시작하고 대기 시간(ms)을 돌려줍니다: 처음 60초이고 연속으로 일시 중지될 때마다 두 배입니다.
    fn begin_pause(&mut self, reason: &str, now_ms: u64) -> u64 {
        let wait_ms = pause_wait_ms(self.consecutive_pauses);
        self.consecutive_pauses = self.consecutive_pauses.saturating_add(1);
        self.begin_pause_for(reason, now_ms, wait_ms)
    }

    /// 미스 시간 한도가 재개 기준(200 ms)까지 채워지기를 기다리는 일시 중지: 대기 시간은 채워질 때까지이며 두 배로 늘리지 않습니다.
    fn begin_budget_pause(&mut self, now_ms: u64) -> u64 {
        self.miss_time.refill(now_ms);
        self.time_waits = self.time_waits.saturating_add(1);
        // 재개 뒤 거의 읽지 못한 채 한도를 다시 다 쓰는 일이 연속으로 이어지면 한도가 가득 찰 때까지 기다립니다.
        let wait_ms = if self.starved_resumes >= REREAD_STARVED_RESUME_LIMIT { self.miss_time.wait_until_full_ms() } else { self.miss_time.wait_until_ready_ms() };
        self.begin_pause_for("miss_time_budget", now_ms, wait_ms)
    }

    fn begin_pause_for(&mut self, reason: &str, now_ms: u64, wait_ms: u64) -> u64 {
        self.pause_count = self.pause_count.saturating_add(1);
        self.last_pause_reason = Some(reason.to_string());
        self.paused_since_ms = Some(now_ms);
        self.resume_at_ms = now_ms.saturating_add(wait_ms);
        wait_ms
    }

    /// 일시 중지한 시간을 누계에 더하고 일시 중지 상태를 끝냅니다 (재개와 플레이 종료가 함께 씁니다).
    fn end_pause(&mut self, now_ms: u64) {
        if let Some(since) = self.paused_since_ms.take() {
            self.paused_total_ms = self.paused_total_ms.saturating_add(now_ms.saturating_sub(since));
        }
    }

    /// 재개: 최초 시작 시각·예열 범위·제외 목록·누적 통계는 그대로 두고, 표본 기준과 재개 구간용 카운터(회차 수, 열기 실패)만 새로 잡습니다.
    fn resume(&mut self, now_ms: u64) {
        self.end_pause(now_ms);
        self.resume_count = self.resume_count.saturating_add(1);
        self.rounds_since_start = 0;
        self.open_failures_base = self.open_failures;
        self.previous = None;
        self.last_sample = None;
        self.last_issue_ms = None;
        self.last_issue_sample = None;
    }
}

/// 변경 알림이 가리키는 범위: 바뀐 범위 목록 파일만, 아니면 (경로를 알 수 없음·감시 실패) 게임 전체.
#[derive(Debug, Clone, PartialEq, Eq)]
enum ChangeScope {
    Game,
    Files(HashSet<String>),
}

impl ChangeScope {
    /// 같은 게임의 알림을 합칩니다: 게임 전체가 파일 몇 개를 포함합니다.
    fn merge(&mut self, other: ChangeScope) {
        match other {
            ChangeScope::Game => *self = ChangeScope::Game,
            ChangeScope::Files(more) => {
                if let ChangeScope::Files(mine) = self {
                    mine.extend(more);
                }
            }
        }
    }
}

/// 캐시 점검을 시작했는지: 디스크가 바빠 (또는 관측하지 못해) 못 한 게임만 같은 회차에서 다시 시도합니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ProbeStart {
    Started,
    DiskBusy,
    Skipped,
}

/// 단계와 한 단계 루프가 함께 보는 바깥 세계의 상태: 프로세스 표본·추적기·사건 대기열·변경 알림.
struct World {
    started: Instant,
    sampler: Sampler,
    tracker: Tracker,
    pending: VecDeque<Event>,
    notices: Receiver<Notice>,
    /// 범위 목록 파일 변경 알림이 온 게임과 그 범위 (한 단계 루프가 처리하기 전까지 둠).
    changed: HashMap<String, ChangeScope>,
    /// 게임이 실행 중이 아닐 때만 예열하는 파일만 바뀐 알림: 게임과 바뀐 파일 경로 (게임 중 다시 읽기·시작 접근을 멈추지 않으므로 `changed` 와 따로 둠).
    idle_changed: HashMap<String, HashSet<String>>,
    /// 지금 세운 감시의 세대 번호: `rebuild_watchers` 마다 증가하고, 알림에 실린 번호가 다르면 옛 감시가 보낸 알림입니다.
    watch_epoch: u64,
    /// 변경 감시를 세우지 못했거나 도중에 끊긴 게임: 변경을 알 수 없으므로 그 게임은 예열·게임 시작 시 접근·매핑 유지를 하지 않습니다.
    unwatched: HashSet<String>,
    last_poll_ms: u64,
    last_stamp_ms: u64,
    /// 단계 도중 계획 파일의 길이·수정 시각이 바뀐 것을 알았음 (한 단계 루프가 바로 다시 읽음).
    plan_dirty: bool,
    /// 가장 최근 표본 시도의 결과.
    sample: SampleState,
    /// 게임 시작 사건이 대기열에 있는 동안, 그 플레이의 첫 프로세스를 처음 본 표본부터의 게임 읽기 누계 (게임이 실행 중이 아닐 때의 읽기 도중 발견해도 처음 읽기를 놓치지 않게).
    start_load: Option<LoadMonitor>,
}

impl World {
    fn new(started: Instant, notices: Receiver<Notice>) -> World {
        World {
            started,
            sampler: Sampler::default(),
            tracker: Tracker::default(),
            pending: VecDeque::new(),
            notices,
            changed: HashMap::new(),
            idle_changed: HashMap::new(),
            watch_epoch: 0,
            unwatched: HashSet::new(),
            last_poll_ms: 0,
            last_stamp_ms: 0,
            plan_dirty: false,
            sample: SampleState::NotDue,
            start_load: None,
        }
    }

    fn now_ms(&self) -> u64 {
        self.started.elapsed().as_millis() as u64
    }

    /// 직전 표본 뒤 `min_gap_ms` 가 지났으면 표본을 수집해 추적기에 반영하고 사건을 쌓습니다. 새 표본을 반영했으면 게임 프로세스의 읽기 증가량과 간격을 돌려줍니다.
    /// 표본이 실패하거나 비어 있으면 상태를 그대로 두고 `Unavailable` 로 기록합니다 ("게임이 없음" 이 아니라 "모름").
    fn poll(&mut self, plan: &Plan, min_gap_ms: u64) -> Option<(u64, u64)> {
        let now_ms = self.now_ms();
        if now_ms.saturating_sub(self.last_poll_ms) < min_gap_ms {
            self.sample = SampleState::NotDue;
            return None;
        }

        self.last_poll_ms = now_ms;
        let Some(procs) = self.sampler.processes().filter(|p| !p.is_empty()) else {
            self.sample = SampleState::Unavailable;
            return None;
        };

        self.sample = SampleState::Fresh;
        let obs = self.tracker.observe(now_ms, filetime_now(), plan, &procs);
        self.carry_start_load(&obs.events, now_ms, obs.game_read_delta, obs.elapsed_ms);
        self.pending.extend(obs.events);
        Some((obs.game_read_delta, obs.elapsed_ms))
    }

    /// 시작 사건이 나온 표본부터 그 사건을 처리할 때까지의 읽기 증가량을 모읍니다.
    fn carry_start_load(&mut self, events: &[Event], now_ms: u64, delta: u64, elapsed_ms: u64) {
        if events.iter().any(|e| matches!(e, Event::PlayStarted { .. })) {
            self.start_load = Some(LoadMonitor::default());
        }

        if let Some(load) = self.start_load.as_mut() {
            load.record(now_ms, delta, elapsed_ms);
        }
    }

    /// 감시 스레드의 알림을 모읍니다. 감시 실패도 "바뀔 수 있음" 으로 다룹니다 (게임 전체).
    fn drain_notices(&mut self) {
        while let Ok(notice) = self.notices.try_recv() {
            match notice {
                Notice::IdleChanged { game, files, epoch } if epoch == self.watch_epoch => {
                    self.idle_changed.entry(game).or_default().extend(files);
                    continue;
                }
                // 옛 감시가 게임이 실행 중이 아닐 때만 예열하는 파일로 본 알림: 그 파일이 지금 계획 파일에서 기존 범위 목록 파일일 수 있으므로 새 판정에 쓰지 않고, 기존 범위 목록의 파일 변경으로 (보수적으로) 다룸.
                // 그러면 그 파일의 예열을 일시 중지하고 다시 읽기를 멈추기만 하고 (놓친 변경이 새 세대에 남지 않게), 게임이 실행 중이 아닐 때만 예열하는 파일이면 한 번 더 일시 중지하는 것뿐입니다.
                Notice::IdleChanged { game, files, .. } => {
                    self.merge_change(game, ChangeScope::Files(files.into_iter().collect()));
                    continue;
                }
                _ => {}
            }

            if let Notice::WatchFailed(game) = &notice {
                self.unwatched.insert(game.clone());
            }

            let game = notice.game().to_string();
            let scope = match notice {
                Notice::Changed { files, .. } if !files.is_empty() => ChangeScope::Files(files.into_iter().collect()),
                _ => ChangeScope::Game,
            };
            self.merge_change(game, scope);
        }
    }

    fn merge_change(&mut self, game: String, scope: ChangeScope) {
        match self.changed.get_mut(&game) {
            Some(seen) => seen.merge(scope),
            None => {
                self.changed.insert(game, scope);
            }
        }
    }

    /// 계획 파일의 길이·수정 시각이 바뀌었는지 1초에 한 번 이하로 봅니다 (가벼운 메타데이터 조회).
    /// 바뀌었으면 한 번 `reread_max_bytes` 까지만 다시 읽어, 대상 게임 `game` 의 항목(범위 목록 지문·허락·실행 파일 이름 등)과 설정 표시·하한이 `plan` 과 같은 새로 찍기는 멈추지 않는 변경으로 봅니다
    /// (세대 번호만 바뀐 경우와 다른 게임만 바뀐 경우 포함. 새로 찍힌 시각은 다음 계획 파일 확인이 캐시에서 받음). 다르거나 읽지 못하거나 상한을 넘으면 멈춥니다.
    /// 게임이 실행된 순간의 게임 시작 시 접근은 시작을 늦추지 않으려고 작은 상한(4 MiB)을, 게임이 실행 중이 아닐 때의 단계는 형식 상한을 씁니다.
    fn watch_plan_stamp(&mut self, file: &mut PlanFile, plan: &Plan, game: &str, reread_max_bytes: u64) {
        let now_ms = self.now_ms();
        if now_ms.saturating_sub(self.last_stamp_ms) >= PLAN_STAMP_CHECK_MS {
            self.last_stamp_ms = now_ms;
            self.recheck_plan_stamp(file, plan, game, reread_max_bytes);
        }
    }

    /// `watch_plan_stamp` 의 1초 간격을 기다리지 않고 지금 한 번 봅니다 (게임이 실행된 것을 본 뒤 첫 파일을 열기 전).
    fn recheck_plan_stamp(&mut self, file: &mut PlanFile, plan: &Plan, game: &str, reread_max_bytes: u64) {
        self.plan_dirty |= file.differs_from(plan, game, reread_max_bytes);
    }
}

impl<'a> Engine<'a> {
    /// `echo`: 로그 줄을 표준 출력에도 냅니다 (콘솔 개발 모드).
    pub fn new(data_dir: PathBuf, echo: bool, stop: &'a StopSignal) -> std::io::Result<Engine<'a>> {
        let store = Store::open(&data_dir)?;
        let (changes_tx, changes_rx) = channel();
        let ledger = store.load_ledger();
        let started = Instant::now();
        let initial_pagefile_sample = pagefile_written_bytes();
        Ok(Engine {
            plan_file: PlanFile::new(&data_dir),
            data_dir,
            echo,
            store,
            stop,
            started,
            plan_watch: PlanWatch::new(0),
            plan: None,
            plan_active: false,
            last_verdict: String::new(),
            next_plan_check_ms: 0,
            world: World::new(started, changes_rx),
            ledger,
            play: None,
            watchers: Vec::new(),
            reread_gates: HashMap::new(),
            prewarmed: HashMap::new(),
            prewarm_order: HashMap::new(),
            prewarm_confirm: HashMap::new(),
            prewarm_requested_at_ms: HashMap::new(),
            changes_tx,
            pause_until_ms: HashMap::new(),
            pause_files_until_ms: HashMap::new(),
            warm_requests: VecDeque::from([WarmRequest { game: None, requested_at_ms: 0, retry_at_ms: 0, retries: 0, waiting: false, busy_streak: 0, read_total: 0, before_play: false }]),
            probe_round: ProbeRound::with_start_number(filetime_now()),
            lift_no_gain_until_ms: HashMap::new(),
            next_watch_retry_ms: PROBE_EVERY_MS,
            wait_logs: HashMap::new(),
            skip_logs: HashMap::new(),
            reread_worker: RereadWorker::spawn(started).ok(),
            last_round_flush_ms: 0,
            reread_finishing: VecDeque::new(),
            pagefile_samples: VecDeque::from([(0, initial_pagefile_sample)]),
            bad_match_ranges_logged: HashSet::new(),
            bad_idle_only_logged: HashSet::new(),
            idle_keep: IdleKeep::default(),
            run_start_ft: filetime_now(),
            last_play_end_ft: HashMap::new(),
            stop_streaks: HashMap::new(),
        })
    }

    fn now_ms(&self) -> u64 {
        self.started.elapsed().as_millis() as u64
    }

    fn log(&self, message: &str) {
        let now = filetime_now();
        self.store.log(now, message);
        if self.echo {
            println!("{} {}", utc_string(now), message);
        }
    }

    /// 멈춤 신호가 오거나 계획 파일이 오래돼 스스로 끝날 때까지 돕니다.
    pub fn run(&mut self) {
        self.log(&format!("resident service started (data dir {}, version {})", self.data_dir.display(), env!("CARGO_PKG_VERSION")));
        let mut exit = false;
        while !exit && !self.stop.is_stopped() {
            exit = self.tick();
            if self.stop.sleep(Duration::from_millis(PROCESS_SAMPLE_MS)) {
                break;
            }
        }

        self.shutdown();
    }

    fn shutdown(&mut self) {
        if let Some(mut play) = self.play.take() {
            self.stop_reread(&mut play, "service_stopping");
            play.reread.end_log_prefix = format!("{}: play cut short by service stop", play.game);
            if self.reread_worker.as_ref().is_some_and(RereadWorker::has_round_in_flight) {
                self.reread_finishing.push_back(play);
            } else {
                sync_reread_record(&mut play);
                self.store.append_play(&play.record);
                self.log_play_end(&play);
            }
        }

        // 취소한 회차의 마지막 결과를 짧게 기다려, 작업 스레드가 마지막에 더한 디스크 바이트까지 장부와 종료 기록에 넣습니다.
        let outcome = if let Some(worker) = self.reread_worker.as_mut().filter(|worker| worker.has_round_in_flight()) {
            worker.invalidate();
            let deadline = Instant::now() + Duration::from_millis(REREAD_SHUTDOWN_SETTLE_MS);
            let mut outcome = worker.try_outcome();
            while outcome.is_none() && Instant::now() < deadline {
                std::thread::sleep(Duration::from_millis(5));
                outcome = worker.try_outcome();
            }
            outcome
        } else {
            None
        };
        self.bill_all_reread_requests();
        if let Some(outcome) = outcome {
            self.apply_reread_outcome(outcome, self.now_ms());
        }
        while let Some(mut play) = self.reread_finishing.pop_front() {
            sync_reread_record(&mut play);
            self.store.append_play(&play.record);
            self.log_play_end(&play);
        }

        self.watchers.clear();
        self.log("resident service stopped");
    }

    /// 한 단계. 계획 파일이 오래돼 끝내야 하면 true.
    fn tick(&mut self) -> bool {
        let (now_ms, now_ft) = (self.now_ms(), filetime_now());
        self.record_pagefile_sample(now_ms);
        if self.world.plan_dirty {
            self.next_plan_check_ms = 0; // 단계 도중 계획 파일이 바뀜: 바로 다시 읽어 R-1 판정을 적용
        }

        if now_ms >= self.next_plan_check_ms {
            self.next_plan_check_ms = now_ms + PLAN_CHECK_MS;
            if self.check_plan(now_ms, now_ft) {
                return true;
            }
        }

        self.roll_ledger_day(now_ms, now_ft);
        if crate::os::service::take_prewarm_request() {
            if let Some(plan) = self.plan.clone() {
                self.request_prewarm_of_latest_game(&plan, now_ms);
            }
        }
        self.collect_reread_outcome(now_ms);
        if let Some(plan) = self.plan.clone() {
            let sample = self.world.poll(&plan, 0);
            self.process_changes(now_ms);
            self.prune_file_pauses(&plan, now_ms);
            if let Some((delta, elapsed)) = sample {
                if let Some(p) = self.play.as_mut() {
                    p.load.record(now_ms, delta, elapsed);
                }

                self.handle_pending(now_ft, &plan);
            }

            self.guard_idle_round();
            self.guard_idle_round_resources();
            self.maintain_reread(now_ms, &plan);
            self.collect_reread_outcome(now_ms);
            self.retry_watchers(now_ms, &plan);
            self.idle_work(now_ms, &plan);
        }

        false
    }

    /// 서비스 제어 코드 128: 마지막 플레이 종료 시각이 가장 가까운, 예열이 허용된 게임의 예열을 요청합니다.
    /// 게임이 실행 중이거나 조건이 안 맞으면 사유만 로그에 남기고 아무것도 하지 않습니다.
    fn request_prewarm_of_latest_game(&mut self, plan: &Plan, now_ms: u64) {
        if self.world.tracker.game_active() || self.play.is_some() {
            self.log("prewarm request (control 128) ignored: a registered game is running");
            return;
        }
        let latest = plan.games.iter().filter(|g| g.warm_set().is_some() && self.usable(g, now_ms)).max_by_key(|g| g.last_play_end_filetime);
        let Some(game) = latest else {
            self.log("prewarm request (control 128) ignored: no registered game can be prewarmed (no range list, not allowed, paused or not watched)");
            return;
        };
        let name = game.name.clone();
        // 같은 게임의 요청은 60초에 한 번만 받고, 이미 대기 중인 요청의 재시도 시각이나 효과 없는 예열 뒤의 쉼은 건드리지 않습니다.
        if self.prewarm_requested_at_ms.get(&name).is_some_and(|&last| now_ms.saturating_sub(last) < PREWARM_REQUEST_MIN_GAP_MS) {
            self.log(&format!("{name}: prewarm request (control 128) ignored: another one was accepted in the last 60 s"));
            return;
        }
        self.prewarm_requested_at_ms.insert(name.clone(), now_ms);
        if self.warm_requests.iter().any(|request| request.game.as_deref() == Some(name.as_str())) {
            self.mark_before_play(&name);
            self.log(&format!("{name}: prewarm request (control 128) merged into the waiting request"));
        } else {
            self.enqueue_before_play_warm(name.clone(), now_ms);
            self.log(&format!("{name}: prewarm requested by control 128"));
        }
    }

    /// 날이 바뀌어 하루 읽기 예산이 돌아오면, 예산이 없어 지워졌던 일반 예열 요청을 다시 만들고 캐시 점검 회차를 바로 시작합니다.
    fn roll_ledger_day(&mut self, now_ms: u64, now_ft: u64) {
        if self.ledger.roll_day(day_number(now_ft)) {
            self.enqueue_warm(None, now_ms);
            self.probe_round.restart_now(now_ms);
        }
    }

    // ---- 계획 파일 (R-1) ----

    fn check_plan(&mut self, now_ms: u64, now_ft: u64) -> bool {
        let read = self.plan_file.read();
        self.world.plan_dirty = false;
        let input = match &read {
            PlanRead::Missing => Input::Missing,
            PlanRead::Invalid(_) => Input::Invalid,
            PlanRead::Unsupported(_) => Input::Unsupported,
            PlanRead::Ok(p) => Input::Plan { generation: p.generation, stamped_at_filetime: p.stamped_at_filetime, config_stamp: p.config_stamp },
        };
        let verdict = self.plan_watch.observe(now_ms, now_ft, input, config_stamp(&self.data_dir));
        let label = match (&verdict, &read) {
            (Verdict::Active { generation }, _) => format!("active (generation {generation})"),
            (Verdict::Idle(reason), PlanRead::Invalid(why) | PlanRead::Unsupported(why)) => format!("idle ({reason:?}: {why})"),
            (Verdict::Idle(reason), _) => format!("idle ({reason:?})"),
            (Verdict::Exit, _) => "exit".to_string(),
        };
        if label != self.last_verdict {
            self.log(&format!("plan file: {label}"));
            self.last_verdict = label;
        }

        if let PlanRead::Ok(new) = read {
            for game in &new.games {
                if let Some(why) = game.set.as_ref().and_then(|set| set.match_ranges_problem.as_ref()) {
                    let key = (game.name.clone(), new.generation);
                    if self.bad_match_ranges_logged.insert(key) {
                        self.log(&format!("{}: invalid match_ranges ignored ({why})", game.name));
                    }
                }
                if let Some(why) = game.set.as_ref().and_then(|set| set.idle.problem.as_ref()) {
                    if self.bad_idle_only_logged.insert((game.name.clone(), new.generation)) {
                        self.log(&format!("{}: {why}", game.name));
                    }
                }
            }
            let changed_generation = self.plan.as_ref().map(|p| p.generation) != Some(new.generation);
            self.plan = Some(Arc::clone(&new));
            if changed_generation {
                self.on_new_generation(&new);
            }
        }

        self.plan_active = matches!(verdict, Verdict::Active { .. });
        verdict == Verdict::Exit
    }

    /// 새 세대: 진행 중이던 예열·캐시 점검은 이미 멈췄고, 새 내용으로 다시 정합니다.
    fn on_new_generation(&mut self, plan: &Plan) {
        let now_ms = self.now_ms();
        let can_lift = |name: &str| plan.game_index(name).is_some_and(|i| plan.games[i].warm_set().is_some());
        self.warm_requests.retain(|request| request.game.as_deref().map_or(true, can_lift));
        self.wait_logs.retain(|key, _| can_lift(&key.game));
        self.skip_logs.retain(|(game, _, _), _| can_lift(game));
        for request in &mut self.warm_requests {
            request.retry_at_ms = now_ms;
        }
        self.enqueue_warm(None, now_ms);
        self.probe_round.restart_now(now_ms);
        self.lift_no_gain_until_ms.clear();
        self.idle_forget_all("plan_generation_changed");
        self.rebuild_watchers(plan);
    }

    /// 범위 목록이 있는 게임의 허용 폴더마다 변경 감시를 세웁니다. 하나라도 세우지 못한 게임은 변경을 알 수 없으므로 `unwatched` 에 두어 아무것도 하지 않습니다.
    fn rebuild_watchers(&mut self, plan: &Plan) {
        self.watchers.clear();
        self.world.watch_epoch += 1;
        self.reread_gates.clear();
        self.world.unwatched.clear();
        for game in plan.games.iter().filter(|g| g.set.is_some() && g.allow.idle_warm) {
            let Some(set) = &game.set else { continue };
            let publish_gate = Arc::new(PublishGate::new());
            self.reread_gates.insert(game.name.clone(), Arc::clone(&publish_gate));
            let files: Arc<HashSet<String>> = Arc::new(set.files.iter().filter(|f| f.in_roots).map(|f| normalize_path(&f.path)).collect());
            let idle_files: Arc<HashSet<String>> = Arc::new(set.idle.files.iter().filter(|f| f.in_roots).map(|f| normalize_path(&f.path)).collect());
            let mut standing = !game.allowed_roots.is_empty();
            for root in &game.allowed_roots {
                match DirWatcher::spawn(game.name.clone(), root, Arc::clone(&files), Arc::clone(&idle_files), self.world.watch_epoch, self.changes_tx.clone(), Arc::clone(&publish_gate)) {
                    Some(w) => self.watchers.push(w),
                    None => standing = false,
                }
            }

            if !standing {
                publish_gate.block();
                self.world.unwatched.insert(game.name.clone());
                self.log(&format!("{}: set file watch could not be set up; lifting, touching and holding are skipped for this game", game.name));
            }
        }
    }

    /// 감시를 세우지 못한 게임이 있으면 10분마다 다시 시도합니다 (플레이 중에는 감시를 건드리지 않음).
    fn retry_watchers(&mut self, now_ms: u64, plan: &Plan) {
        if !self.world.unwatched.is_empty() && self.play.is_none() && now_ms >= self.next_watch_retry_ms {
            self.next_watch_retry_ms = now_ms + PROBE_EVERY_MS;
            self.rebuild_watchers(plan);
        }
    }

    // ---- 사건 처리 ----

    fn handle_pending(&mut self, now_ft: u64, plan: &Arc<Plan>) {
        let mut launcher_logged = HashSet::new();
        while let Some(event) = self.world.pending.pop_front() {
            match event {
                Event::PlayStarted { game, started_ms, ambiguous } => self.on_play_started(plan, &game, started_ms, now_ft, ambiguous),
                Event::PlayEnded { game, ran_ms, fast_exit } => self.on_play_ended(&game, ran_ms, fast_exit),
                Event::LauncherStarted { game } => self.on_launcher_started(plan, &game, &mut launcher_logged),
                Event::UpdateProcessStarted { game } => self.on_update_process_started(&game),
            }
        }
    }

    /// 런처가 실행됨: 예열할 범위 목록이 있고 `idle_warm` 이 허락된 게임이면 그 게임의 예열을 바로 요청합니다 (런처가 실행되는 때는 곧 게임을 할 때).
    /// 같은 게임의 요청이 이미 있거나 이번 묶음(`logged`)에서 이미 남겼으면 (런처 프로세스가 여럿 실행된 경우) 줄은 다시 남기지 않고 재시도 대기만 해제합니다.
    fn on_launcher_started(&mut self, plan: &Plan, game: &str, logged: &mut HashSet<String>) {
        let now_ms = self.now_ms();
        let can_warm = plan.game_index(game).is_some_and(|i| plan.games[i].warm_set().is_some() && self.usable(&plan.games[i], now_ms));
        if self.world.tracker.game_active() || !can_warm {
            return;
        }

        self.lift_no_gain_until_ms.remove(game);
        if self.enqueue_before_play_warm(game.to_string(), now_ms) && logged.insert(game.to_string()) {
            self.log(&format!("{game}: launcher started, queued a first-load set lift if it is not in memory"));
        }
    }

    /// 플레이 중인 게임의 업데이트 프로세스가 실행됨: 게임 중 다시 읽기를 멈춥니다 (R-9).
    /// 예열·캐시 점검은 일시 중지하지 않습니다: 런처는 실행 중인 동안 아무 때나 업데이트하므로 "런처가 실행된 뒤 30분" 은 업데이트를 가려내지 못하고,
    /// 런처가 실행되는 때는 곧 게임을 할 때라 예열이 가장 필요한 때입니다. 런처의 업데이트로부터는 범위 목록 파일 변경 알림(`on_files_may_change`)이 지킵니다.
    fn on_update_process_started(&mut self, game: &str) {
        let Some(mut p) = self.play.take() else { return };
        if p.game != game {
            self.play = Some(p);
            return;
        }
        p.update_started = true;
        self.stop_reread(&mut p, "update_process_started");
        self.play = Some(p);
    }

    /// 범위 목록 파일이 바뀜 (R-9, 이슈 #456): 그 파일만 예열·캐시 점검·다시 읽기에서 30분 뺍니다.
    /// 경로를 알 수 없는 알림과 감시 실패(`ChangeScope::Game`)는 게임 전체를 30분 일시 중지합니다.
    fn on_files_may_change(&mut self, game: &str, now_ms: u64, scope: &ChangeScope, why: &str) {
        let until = now_ms + UPDATE_PAUSE_MS;
        self.prewarmed.remove(game);
        self.prewarm_confirm.remove(game);
        self.prewarm_order.remove(game); // 바뀐 파일이 있으면 예열한 내용을 믿을 수 없으므로 다시 예열할 때까지 다시 읽지 않음
        self.idle_forget_game(game, "set_file_changed");
        if let Some(gate) = self.reread_gates.get(game) {
            gate.block();
        }
        let what = match scope {
            ChangeScope::Game => {
                self.pause_until_ms.insert(game.to_string(), until);
                if let Some(p) = self.play.as_mut().filter(|p| p.game == game) {
                    p.files_changed = true;
                }

                "the changed files are unknown, whole game".to_string()
            }
            ChangeScope::Files(paths) => {
                let pauses = self.pause_files_until_ms.entry(game.to_string()).or_default();
                for path in paths {
                    pauses.insert(path.clone(), until);
                }

                format!("{} set file(s)", paths.len())
            }
        };

        if let Some(mut p) = self.play.take() {
            if p.game == game {
                self.stop_reread(&mut p, "set_file_changed");
            }
            self.play = Some(p);
        }

        self.log(&format!("{game}: {why}; {what} changed, lifting, probing and re-reading paused for 30 min"));
    }

    /// 감시 스레드의 알림을 처리합니다 (한 단계에 한 번, 사건 처리보다 먼저: 같은 단계에 시작한 플레이가 이 일시 중지를 보게).
    fn process_changes(&mut self, now_ms: u64) {
        self.world.drain_notices();
        // 게임이 실행 중이 아닐 때만 예열하는 파일의 변경: 그 파일의 예열만 30분 일시 중지하고, 뷰·다시 읽기·발행 문은 건드리지 않음
        for (game, paths) in self.world.idle_changed.drain().collect::<Vec<_>>() {
            let pauses = self.pause_files_until_ms.entry(game.clone()).or_default();
            pauses.extend(paths.iter().map(|path| (path.clone(), now_ms + UPDATE_PAUSE_MS)));
            self.log(&format!("{game}: {} idle-only file(s) changed, lifting of those files paused for 30 min", paths.len()));
        }
        let changes: Vec<(String, ChangeScope)> = self.world.changed.drain().collect();
        for (game, scope) in changes {
            // 감시가 끊긴 게임은 어느 파일이 바뀌는지 알 수 없으므로 게임 전체로 봄
            let (scope, why) = if self.world.unwatched.contains(&game) { (ChangeScope::Game, "set file watch failed") } else { (scope, "a set file changed") };
            self.on_files_may_change(&game, now_ms, &scope, why);
        }
    }

    /// 지금 일시 중지 중인 범위 목록 파일의 번호 (게임 전체가 일시 중지되는 것과 따로: 그 파일만 예열·캐시 점검·게임 시작 시 접근에서 뺌).
    fn paused_files(&self, game: &str, set: &SetData, now_ms: u64) -> HashSet<usize> {
        let Some(pauses) = self.pause_files_until_ms.get(game) else { return HashSet::new() };
        let paths: HashSet<String> = pauses.iter().filter(|(_, &until)| now_ms < until).map(|(path, _)| path.clone()).collect();
        set.file_indices(&paths)
    }

    /// 일시 중지 중인 파일을 뺀 범위 목록 (뺄 파일이 없으면 그대로 빌려 줌).
    fn live_set<'s>(&self, game: &str, set: &'s SetData, now_ms: u64) -> Cow<'s, SetData> {
        let paused = self.paused_files(game, set, now_ms);
        if paused.is_empty() {
            Cow::Borrowed(set)
        } else {
            Cow::Owned(set.without_files(&paused))
        }
    }

    /// 파일별 일시 중지 목록에서 만료된 항목과 계획 파일에서 없어진 게임을 지웁니다 (세대마다 다른 파일이 들어와도 경로가 메모리에 쌓이지 않게).
    fn prune_file_pauses(&mut self, plan: &Plan, now_ms: u64) {
        self.pause_files_until_ms.retain(|game, pauses| {
            pauses.retain(|_, &mut until| now_ms < until);
            plan.game_index(game).is_some() && !pauses.is_empty()
        });
    }

    // ---- 게임이 실행된 순간 (R-5, R-6, R-7) ----

    /// 시작을 처음 알아챈 표본부터 모은 게임 읽기 누계를 플레이의 읽기 기록으로 넘겨, 이미 큰 읽기면 접근하지 않습니다.
    fn on_play_started(&mut self, plan: &Arc<Plan>, game_name: &str, _started_ms: u64, now_ft: u64, ambiguous: bool) {
        let mut play = PlayState {
            game: game_name.to_string(),
            load: self.world.start_load.take().unwrap_or_default(),
            record: PlayRecord { game: game_name.to_string(), started_at: utc_string(now_ft), started_at_filetime: now_ft, plan_generation: plan.generation, ..PlayRecord::default() },
            set_fingerprint: None,
            plan_config_stamp: Some(plan.config_stamp),
            update_started: false,
            files_changed: false,
            low_memory: None,
            start_retry_after_load: false,
            reread: RereadPlayState::default(),
        };

        play.reread.start_floor_mib = Some(plan.hold_floor_mib);
        let game = plan.game_index(game_name).map(|i| &plan.games[i]);
        let blocker = self.start_blocker_for(plan, game_name, &play, ambiguous);
        match (game, blocker) {
            (Some(g), None) => {
                self.log(&format!("{game_name}: play started; re-reading the prewarmed ranges from the file cache only"));
                self.start_reread(g, &mut play);
            }
            (_, why) => {
                play.record.no_action_reason = why.map(String::from);
                // 시작 직후의 큰 읽기(로딩)는 곧 가라앉으므로, 그 사유만은 읽기 속도가 내려간 뒤 다시 시도합니다.
                play.start_retry_after_load = why == Some("game_read_rate_already_high");
                self.log(&format!("{game_name}: play started; nothing done ({})", why.unwrap_or("?")));
            }
        }

        self.play = Some(play);
        // 시작하는 도중 온 변경 알림을 바로 처리해, 바뀐 파일을 다시 읽지 않게 함
        if !self.world.changed.is_empty() {
            self.process_changes(self.now_ms());
        }
    }

    /// 게임이 실행된 것을 본 뒤 첫 파일을 열기 전에 계획 파일의 지금 상태를 한 번 보고, 다시 읽기를 시작하지 못하게 하는 사유를 돌려줍니다 (없으면 None).
    /// 허락이 꺼졌거나 내용이 바뀌었으면 이 플레이는 접근하지 않습니다.
    fn start_blocker_for(&mut self, plan: &Plan, game_name: &str, play: &PlayState, ambiguous: bool) -> Option<&'static str> {
        let now_ms = self.now_ms();
        let game = plan.game_index(game_name).map(|i| &plan.games[i]);
        self.world.recheck_plan_stamp(&mut self.plan_file, plan, game_name, PLAN_START_REREAD_MAX_BYTES);
        let gate = StartGate {
            plan_active: self.plan_active,
            game_in_plan: game.is_some(),
            ambiguous,
            actions_paused: self.ledger.actions_paused(game_name),
            overlap: self.world.tracker.overlapping(),
            keep_allowed: game.is_some_and(|g| g.allow.idle_warm),
            has_set: game.is_some_and(|g| g.set.is_some()),
            unwatched: self.world.unwatched.contains(game_name),
            paused: self.paused(game_name, now_ms),
            // 같은 표본에 업데이트 프로세스가 함께 들어왔거나 변경 알림이 아직 처리되지 않았으면 접근하지 않음
            update_pending: self.world.pending.iter().any(|e| matches!(e, Event::UpdateProcessStarted { game } if game == game_name)) || self.world.changed.contains_key(game_name),
            big_read_already: play.load.big_read_started(),
            plan_changed: self.world.plan_dirty,
            disk_known: game.is_some_and(|g| !g.disk_numbers.is_empty()),
        };
        start_blocker(&gate)
    }

    /// 시작 때 큰 읽기 때문에 미룬 다시 읽기를, 읽기 속도가 내려간 뒤 시작합니다. 다른 사유가 생기면 그 사유로 포기합니다.
    fn retry_deferred_reread_start(&mut self, plan: &Plan, play: &mut PlayState) {
        let ambiguous = self.world.tracker.play().is_some_and(|p| p.ambiguous);
        let blocker = self.start_blocker_for(plan, &play.game, play, ambiguous);
        if blocker == Some("game_read_rate_already_high") {
            return;
        }
        let Some(game) = plan.game_index(&play.game).map(|i| &plan.games[i]) else {
            play.start_retry_after_load = false;
            play.record.no_action_reason = Some("game_not_in_plan".to_string());
            return;
        };
        // 시작한 뒤 첫 회차에서 바로 멈출 사유(처리된 업데이트, 파일 변경, 계획 변경 등)가 이미 있으면 시작하지 않고 그 사유로 포기합니다.
        // 범위 목록 지문은 `start_reread` 가 정하므로 같은 판정(`reread_stop_gate`)을 쓰려고 먼저 맞춥니다.
        play.set_fingerprint = game.set.as_ref().map(|set| set.fingerprint);
        let now_ms = self.now_ms();
        let why = blocker.or_else(|| match self.reread_stop_gate(play, plan, now_ms) {
            // 프로세스 표본이 잠깐 없거나 낡은 것은 곧 회복되므로 포기하지 않고 다음 주기에 다시 봅니다.
            Some("process_sample_unavailable_or_stale") => Some("game_read_rate_already_high"),
            other => other,
        });
        match why {
            Some("game_read_rate_already_high") => {}
            None => {
                play.start_retry_after_load = false;
                play.record.no_action_reason = None;
                self.log(&format!("{}: game read rate dropped; re-reading the prewarmed ranges from the file cache only", play.game));
                self.start_reread(game, play);
            }
            why => {
                play.start_retry_after_load = false;
                play.record.no_action_reason = why.map(String::from);
                self.log(&format!("{}: re-reading not started after the game read rate dropped ({})", play.game, why.unwrap_or("?")));
            }
        }
    }

    /// 일시 중지한 다시 읽기를 재개할 수 있는지 봅니다: 대기 시간이 지났고 시작 보류 해제와 같은 검사(게임 프로세스의 최근 읽기 속도와 안전 검사)를 통과하면 재개합니다.
    /// 통과하지 못하면 다음 엔진 주기에 다시 봅니다. 안전 검사의 다른 사유가 생겼으면 그 사유로 이 플레이의 다시 읽기를 끝냅니다.
    fn resume_reread_if_ready(&mut self, plan: &Plan, play: &mut PlayState, now_ms: u64) {
        if now_ms < play.reread.resume_at_ms {
            return;
        }
        let ambiguous = self.world.tracker.play().is_some_and(|p| p.ambiguous);
        let blocker = self.start_blocker_for(plan, &play.game, play, ambiguous);
        // 미스 시간 한도가 채워지기를 기다린 일시 중지는 게임의 읽기 속도가 높아도 재개를 미루지 않습니다 (다른 안전 검사는 그대로).
        let budget_wait = play.reread.last_pause_reason.as_deref() == Some("miss_time_budget");
        match blocker.filter(|reason| !(budget_wait && *reason == "game_read_rate_already_high")) {
            Some("game_read_rate_already_high") => {}
            Some(reason) => self.stop_reread(play, reason),
            None => {
                let paused_s = play.reread.paused_since_ms.map_or(0, |since| now_ms.saturating_sub(since) / 1000);
                play.reread.resume(now_ms);
                if let Some(worker) = self.reread_worker.as_ref() {
                    worker.start_sampling();
                }
                self.log(&format!("{}: R4 resumed after {paused_s} s (last pause reason: {})", play.game, play.reread.last_pause_reason.as_deref().unwrap_or("?")));
            }
        }
    }

    /// 게임이 실행된 순간 게임 중 다시 읽기를 켭니다. 매핑을 만들지 않고 게임 시작 시 접근도 하지 않으며,
    /// 읽기는 작업 스레드가 파일 캐시에 있는 범위만 다시 읽습니다 (디스크로 가는 읽기는 확인용 표본뿐).
    fn start_reread(&mut self, game: &Game, play: &mut PlayState) {
        let Some(full_set) = game.set.as_ref() else { return };
        play.record.set_mib = full_set.bytes >> 20;
        play.set_fingerprint = Some(full_set.fingerprint);
        play.reread.started = true;
        play.reread.started_at = Some(Instant::now());
        play.reread.disks = game.disk_keys();
        play.reread.prewarmed = self.prewarmed.get(&game.name).cloned().unwrap_or_default();
        // 게임이 실행 중이 아닐 때 확인한 순번(범위마다 마지막으로 캐시에 있다고 확인된 순번)이 있으면 이어받고, 없으면 예열 순서로 새로 줍니다.
        if let Some(seqs) = self.idle_keep.take_seqs(&game.name, full_set.fingerprint) {
            play.reread.seqs = seqs;
            self.log(&format!("{}: idle keep handed over to the in-play re-read (sequence numbers carried over)", game.name));
        } else {
            self.assign_prewarm_seqs(&game.name, full_set, &mut play.reread.seqs);
            // 게임이 없을 때의 유지 회차가 아직 끝나지 않았으면 그 회차가 정산된 뒤, 첫 회차를 내기 전에 확인한 순번을 넘겨받습니다.
            if self.idle_keep.round_pending_for(&game.name, full_set.fingerprint) {
                play.reread.await_idle_seqs = Some(full_set.fingerprint);
            }
        }
        play.record.reread_started = Some(true);
        play.record.reread_repeat_plan_bytes = Some(full_set.repeat.ranges.iter().map(|range| range.length).sum());
        play.reread.repeat.arm(self.now_ms());
        self.store.request_round_log_reset();
        self.log(&format!("{}: R4 started (cache-only re-read)", game.name));
        play.low_memory = LowMemoryNotice::create();
        if play.low_memory.is_none() {
            self.log("system low-memory notification could not be created; R4 rounds will be skipped while its state is unknown");
        }
        if let Some(worker) = self.reread_worker.as_ref() {
            worker.start_sampling();
        } else {
            self.stop_reread(play, "worker_unavailable");
        }
    }

    /// 게임 시작과 겹쳐 취소한 유지 회차의 순번을 넘겨받습니다. 그 회차가 아직 정산되지 않았으면 true (이번 주기에는 회차를 내지 않음).
    fn take_pending_idle_seqs(&mut self, play: &mut PlayState) -> bool {
        let Some(fingerprint) = play.reread.await_idle_seqs else { return false };
        if self.idle_keep.round_pending_for(&play.game, fingerprint) {
            return true;
        }
        play.reread.await_idle_seqs = None;
        if let Some(seqs) = self.idle_keep.take_seqs(&play.game, fingerprint) {
            play.reread.seqs = seqs;
            self.log(&format!("{}: idle keep handed over to the in-play re-read (sequence numbers carried over after the cancelled round was settled)", play.game));
        }
        false
    }

    /// 예열이 범위를 끝낸 실제 순서대로 작은 순번을 줍니다: 대기 목록에서는 먼저 읽은 페이지가 먼저 재사용됩니다.
    /// 기록한 순서는 지금 범위 목록과 지문이 같을 때만 쓰고, 아니면 계획 파일의 범위 순서를 씁니다.
    fn assign_prewarm_seqs(&self, game: &str, full_set: &SetData, seqs: &mut SeqMap) {
        let (order, confirm) = match self.prewarm_order.get(game) {
            Some((fingerprint, order)) if *fingerprint == full_set.fingerprint => (order.clone(), self.prewarm_confirm.get(game).copied().flatten()),
            // 기본 순서로 순번만 주는 경우는 캐시에 있다고 확인한 적이 없으므로 확인 기록을 붙이지 않습니다.
            _ => (warm_ranges(&full_set.files, &full_set.ranges, &full_set.match_ranges), None),
        };
        for range in order {
            seqs.assign_confirmed(range.file, range.offset, range.length, confirm);
        }
    }

    fn on_play_ended(&mut self, game: &str, ran_ms: u64, fast_exit: bool) {
        let Some(mut play) = self.play.take().filter(|p| p.game == game) else { return };
        self.idle_on_play_ended(game);
        // 새 세대가 오지 않는 종료 경로가 있으므로, 종료 뒤 처리와 다시 읽기 정산이 끝날 시간을 두고 점검 회차를 예약합니다 (게임이 실행 중이거나 디스크가 바쁘면 회차는 돌지 않음).
        self.probe_round.schedule_by(self.now_ms().saturating_add(PLAY_END_PROBE_DELAY_MS));
        self.stop_reread(&mut play, "game_exit");

        play.record.fast_exit = fast_exit;
        play.record.ran_seconds = ran_ms as f64 / 1000.0;
        self.ledger.note_play_end(game, fast_exit, false);
        self.note_play_end_for_rewarm(game);
        self.bill_reread_requests(&mut play);
        self.save_ledger();
        let has_in_flight = self.reread_worker.as_ref().is_some_and(RereadWorker::has_round_in_flight);
        play.reread.end_log_prefix = format!("{game}: play ended after {:.0} s{}", play.record.ran_seconds, if fast_exit { " (fast exit)" } else { "" });
        if has_in_flight {
            self.reread_finishing.push_back(play); // 마지막 회차의 정산이 끝난 뒤 기록과 같은 누계로 끝 줄을 남김
        } else {
            sync_reread_record(&mut play);
            self.store.append_play(&play.record);
            self.log_play_end(&play);
        }
    }

    /// 플레이 끝 로그 줄: `plays.jsonl` 에 쓴 것과 같은 누계로 다시 읽기 요약을 붙입니다.
    fn log_play_end(&self, play: &PlayState) {
        self.store.flush_round_log();
        let summary = if play.reread.started { format!("{} ({})", play.record.reread_stop_reason.as_deref().unwrap_or("running"), reread_summary(&play.reread)) } else { "not enabled".to_string() };
        self.log(&format!("{}; R4 {summary}", play.reread.end_log_prefix));
    }

    /// R4 는 게임이 실행 중일 때만 움직입니다. 파일 읽기는 작업 스레드에 맡기고 이 루프는 표본·허락·압박만 살핍니다.
    fn maintain_reread(&mut self, now_ms: u64, plan: &Plan) {
        let Some(mut play) = self.play.take() else { return };
        if play.start_retry_after_load {
            self.retry_deferred_reread_start(plan, &mut play);
        }
        if !play.reread.started || play.reread.stopped {
            self.play = Some(play);
            return;
        }

        if let Some(reason) = self.reread_stop_gate(&play, plan, now_ms) {
            // 일시 중지 중의 프로세스 표본 누락·만료는 곧 회복되므로 플레이를 끝내지 않고 다음 주기에 다시 검사합니다 (계획·설정 변경 같은 종료 조건은 그대로 적용).
            if !(play.reread.is_paused() && reason == "process_sample_unavailable_or_stale") {
                self.stop_reread(&mut play, reason);
            }
            self.play = Some(play);
            return;
        }
        if play.reread.is_paused() {
            self.resume_reread_if_ready(plan, &mut play, now_ms);
            sync_reread_record(&mut play);
            self.play = Some(play);
            return;
        }
        if self.take_pending_idle_seqs(&mut play) {
            self.play = Some(play);
            return;
        }
        if self.world.sample != SampleState::Fresh {
            if let Some(worker) = self.reread_worker.as_ref() {
                worker.discard_samples();
            }
            play.reread.previous = None;
            play.reread.last_sample = None;
            if play.reread.ticket.is_some() {
                self.stop_reread(&mut play, "process_sample_unavailable");
            }
            sync_reread_record(&mut play);
            self.play = Some(play);
            return;
        }
        let samples = self.reread_worker.as_ref().map_or_else(Vec::new, RereadWorker::take_samples);
        if play.reread.ticket.is_some() {
            let latest_sample = samples.last().copied().flatten().or(play.reread.last_sample);
            let invalid_sample = latest_sample.map_or(true, |sample| now_ms.saturating_sub(sample.at_ms) > REREAD_PROCESS_SAMPLE_MAX_AGE_MS) || samples.iter().any(Option::is_none);
            if invalid_sample {
                self.stop_reread(&mut play, "standby_sample_unavailable_or_stale");
                self.play = Some(play);
                return;
            }
            if let Some(reason) = self.reread_pressure(now_ms, play.low_memory.as_ref()) {
                if let Some(worker) = self.reread_worker.as_mut() {
                    worker.cancel_round();
                }
                play.reread.note_round_cancel(reason);
                play.reread.previous = None;
            }
            if let Some(sample) = latest_sample {
                play.reread.last_sample = Some(sample);
            }
            play.reread.previous = None;
            self.play = Some(play);
            return;
        }
        if samples.is_empty() {
            self.play = Some(play);
            return;
        }
        let Some(game) = plan.game_index(&play.game).map(|i| &plan.games[i]) else {
            self.stop_reread(&mut play, "game_removed_from_plan");
            self.play = Some(play);
            return;
        };
        let Some(set) = game.set.as_ref() else {
            self.stop_reread(&mut play, "set_removed_from_plan");
            self.play = Some(play);
            return;
        };
        // 일시 중지 중인 파일(30분)은 게임 시작 시 접근·예열과 같이 다시 읽기 후보에서도 뺍니다.
        // 되풀이 읽기 범위의 파일 표를 이은 복사본으로 후보를 고릅니다 (기존 범위 목록의 파일 번호는 그대로).
        // 복제는 주기마다 한 번이고 범위 3만 개 안팎의 벡터 복사 (밀리초 미만) 라 따로 캐시하지 않습니다.
        let with_repeat = set.with_repeat();
        let live = self.live_set(&play.game, &with_repeat, now_ms);
        let set: &SetData = &live;
        let pressure = self.reread_pressure(now_ms, play.low_memory.as_ref());
        if samples.iter().any(Option::is_none) {
            // 실패한 대기열 표본 뒤에서 이전 표본만으로 발행하지 않습니다.
            play.reread.note_skip("standby_sample_missing");
            let latest = samples.last().copied().flatten();
            play.reread.last_sample = latest;
            play.reread.previous = latest;
            sync_reread_record(&mut play);
            self.play = Some(play);
            return;
        }
        let Some(current) = samples.last().copied().flatten() else {
            self.play = Some(play);
            return;
        };
        play.reread.last_sample = Some(current);
        if now_ms.saturating_sub(current.at_ms) > REREAD_PROCESS_SAMPLE_MAX_AGE_MS {
            play.reread.note_skip("standby_sample_stale");
            play.reread.previous = None;
            sync_reread_record(&mut play);
            self.play = Some(play);
            return;
        }

        // 되풀이 읽기 범위와 제외된 범위가 캐시에 올라왔는지 확인할 차례이면 이번 주기는 그 확인 회차로 씁니다.
        if self.start_repeat_check(&mut play, plan, game, set, pressure, current, now_ms) {
            sync_reread_record(&mut play);
            self.play = Some(play);
            return;
        }
        // 후보: 예열이 끝난 범위 가운데 제외하지 않은 것. 한 바퀴의 대상은 고정 순서로 대기 메모리의 1/3 까지로 줄입니다 (대상 밖의 범위는 이번 회차에서 넘기지도 읽지도 않음).
        // 회차를 낼 수 없는 주기에는 후보를 나누고 분류하지 않습니다: 한 바퀴가 진행 중이 아니고 검색 예약도 없으며 압박도 없을 때, 기준 표본 뒤 재사용량이 0 이고
        // 시간 기준도 아직이면 어떤 후보 목록이어도 판정은 문턱 대기입니다.
        if !play.reread.lap_active() && !play.reread.search_pending && pressure.is_none() && play.reread.rounds_since_start > 0 && current.standby_pages > 0 {
            let last_issue = play.reread.last_issue_ms.unwrap_or(current.at_ms);
            if play.reread.previous.is_some_and(|previous| current.repurposed_pages == previous.repurposed_pages && current.at_ms.saturating_sub(previous.at_ms) >= REREAD_MIN_ROUND_GAP_MS)
                && current.at_ms.saturating_sub(last_issue) < REREAD_MAX_IDLE_MS
            {
                play.reread.note_decision("threshold_wait");
                sync_reread_record(&mut play);
                self.play = Some(play);
                return;
            }
        }
        // 캐시에 있다고 확인된 범위만 후보로 삼습니다: 확인 기록이 없는 범위(예열이 끝내지 못했거나 게임이 없을 때의 유지에서 캐시에 없다고 판정된 범위)는 게임 중에 읽지도 표본을 내지도 않습니다.
        let confirm_now = Confirm::from_lists(crate::os::memory::memory_lists());
        let all_confirmed = confirmed_candidates(&play.reread.seqs, reread_candidates(&play, set), confirm_now, &play.reread.zero_reuse_streak);
        let candidates = all_confirmed.rereadable();
        let ConfirmedCandidates { zero, positive, late, dropped_bytes, .. } = all_confirmed;
        let confirmed = ConfirmedCandidates { candidates: Vec::new(), zero, positive, late, dropped_bytes };
        play.reread.unconfirmed_dropped_bytes = dropped_bytes;
        // 한 바퀴가 진행 중이면 이어 읽을 후보만 대상으로 삼습니다: 이미 읽은 범위로 빈자리를 채우지 않습니다. 이어 읽을 후보가 하나도 없으면 한 바퀴를 끝냅니다.
        if play.reread.lap_active() && !candidates.iter().any(|candidate| candidate.resume) {
            play.reread.end_lap();
        }
        let target = if play.reread.lap_active() {
            candidates.iter().filter(|candidate| candidate.resume).copied().collect()
        } else {
            select_round_target(&candidates, play.load.first_long_load_ended(), current.standby_pages.saturating_mul(4096))
        };
        // 대상 안에 넘긴 범위가 있거나 첫 회차이면 기준 표본을 다시 잡느라 주기를 쓰지 않습니다: 직전 회차의 발행 표본을 기준으로 최소 간격만 지키면 바로 낼 수 있습니다.
        let resume_pending = target.iter().any(|candidate| candidate.resume);
        play.reread.previous = round_baseline(play.reread.previous, current, play.reread.last_issue_sample, resume_pending, play.reread.rounds_since_start == 0);
        // 후보가 일시적으로 없어 예약된 경계 찾기를 맡기지 못하면 그동안 일반 회차 판정을 계속합니다.
        let mut try_normal_round = false;
        if play.reread.search_pending {
            // 경계 찾기도 일반 회차처럼 기준 표본을 두고 최소 간격(2초)이 지난 뒤에 맡깁니다.
            match play.reread.previous {
                None => play.reread.previous = Some(current),
                Some(previous) if current.at_ms.saturating_sub(previous.at_ms) >= REREAD_MIN_ROUND_GAP_MS => {
                    // 경계 찾기는 확인 뒤 재사용량이 0 인 범위를 뺀 후보만 대상으로 합니다: 그 범위는 재사용되지 않았으므로 밀려났는지 찾을 이유가 없습니다.
                    let search_target: Vec<RereadCandidate> = target.iter().filter(|candidate| !confirmed.zero.contains(candidate.range.file, candidate.range.offset)).copied().collect();
                    if search_target.is_empty() {
                        play.reread.search_pending = false;
                        try_normal_round = true;
                    } else {
                        // 예약 표시는 작업이 수락됐을 때만 지웁니다: 압박, 발행 직전 검사, 후보가 일시적으로 없는 경우에는 다음 주기에 다시 시도합니다.
                        self.start_boundary_search(&mut play, plan, game, set, &search_target, pressure, now_ms);
                        try_normal_round = target.is_empty() && play.reread.ticket.is_none() && !play.reread.stopped;
                    }
                }
                Some(_) => {}
            }
            if !try_normal_round {
                sync_reread_record(&mut play);
                self.play = Some(play);
                return;
            }
        }
        let last_issue_ms = *play.reread.last_issue_ms.get_or_insert(current.at_ms);
        let decision = decide_round(play.reread.previous, Some(current), &target, play.load.first_long_load_ended(), pressure.is_some(), last_issue_ms, play.reread.rounds_since_start == 0);
        match &decision {
            RoundDecision::Reset(_) => play.reread.note_decision("baseline_reset"),
            RoundDecision::SkipPressure(_) => play.reread.note_decision("pressure_skip"),
            RoundDecision::SkipNoRange(_) => {
                play.reread.note_decision("no_range");
                play.reread.no_range_candidates_last = Some(candidates.len() as u64);
            }
            RoundDecision::WaitMinGap => play.reread.note_decision("min_gap_wait"),
            RoundDecision::WaitThreshold => play.reread.note_decision("threshold_wait"),
            // 발행은 작업 요청이 수락된 뒤에 셉니다. 발행하지 못한 경우는 `reread_skipped_reasons` 나 멈춘 사유에 남습니다.
            RoundDecision::Issue { .. } => {}
        }
        match decision {
            RoundDecision::Reset(sample) => play.reread.previous = sample,
            RoundDecision::SkipPressure(sample) => {
                // 압박 판정은 후보 고르기보다 앞이라, 압박이 있을 때의 건너뜀은 압박 때문입니다.
                if let Some(reason) = pressure {
                    play.reread.note_skip(reason);
                }
                play.reread.previous = Some(sample);
            }
            RoundDecision::SkipNoRange(sample) => play.reread.previous = Some(sample),
            RoundDecision::WaitMinGap | RoundDecision::WaitThreshold => {}
            RoundDecision::Issue { ranges, deferred, s0_bytes, reused_bytes, trigger } => {
                'publish: {
                    // 실제 발행 시각에서 최소 간격(2초)이 지나지 않았으면 이번 주기에는 내지 않습니다 (기준 표본의 시각은 실제 발행보다 앞설 수 있음).
                    if !issue_gap_elapsed(play.reread.last_issue_actual_ms, now_ms) {
                        break 'publish;
                    }
                    if let Some(reason) = self.reread_stop_gate(&play, plan, now_ms) {
                        self.stop_reread(&mut play, reason);
                        break 'publish;
                    }
                    if let Some(reason) = self.reread_pressure(now_ms, play.low_memory.as_ref()) {
                        play.reread.note_skip(reason);
                        play.reread.previous = Some(current);
                        break 'publish;
                    }
                    let Some(publish_gate) = self.reread_publish_gate(&mut play) else { break 'publish };
                    let candidate_bytes = cohort_bytes(&candidates);
                    let kept_bytes = selected_cohort_bytes(&candidates, &ranges);
                    let files = round_files(set, ranges.iter().map(|r| r.file));
                    let (budget, miss_time_ms, open_failures) = self.reread_round_limits(&mut play, now_ms);
                    // 연속 미스가 나왔을 때 회차를 멈추고 경계를 찾아도 되는지: 이 플레이에서 처음이거나 마지막 경계 찾기 뒤 재사용이 충분히 늘었을 때만 허용합니다.
                    let stop_on_surge = search_allowed(play.reread.last_search_sample, Some(current));
                    let ranges_read = ranges.clone();
                    // 한도 대기에서 재개한 뒤의 첫 회차는 플레이를 시작할 때의 첫 회차와 따로 셉니다.
                    let after_resume = play.reread.resume_count > 0 && play.reread.rounds_since_start == 0;
                    let (zero_bytes, reused_bytes_by_range, late_bytes) = confirmed.class_bytes(&ranges);
                    let round_issue = RoundIssue {
                        kind: "round",
                        trigger: trigger.decision_name_after(after_resume),
                        standby_bytes: current.standby_pages.saturating_mul(4096),
                        reused_bytes,
                        ranges: ranges.len() as u32,
                        range_bytes: ranges.iter().map(|range| range.length).sum(),
                        dropped_bytes,
                        zero_bytes,
                        reused_bytes_by_range,
                        late_bytes,
                        kept_repeat_bytes: kept_bytes[3],
                    };
                    let started = self.reread_worker.as_mut().and_then(|worker| {
                        worker.start_round_with_reuse(game.normalized_roots(), files, ranges, Vec::new(), budget, miss_time_ms, stop_on_surge, open_failures, publish_gate, confirmed.zero.clone())
                    });
                    if let Some(ticket) = started {
                        play.reread.ticket = Some(ticket);
                        play.reread.last_issue_sample = Some(current);
                        play.reread.last_issue_actual_ms = Some(now_ms);
                        play.reread.round_issue = Some(round_issue);
                        // 새 한 바퀴의 대상은 첫 회차가 고른 범위와 상한 때문에 넘긴 범위입니다. 한 바퀴가 끝났는지는 결과를 정산한 뒤에 판단합니다.
                        if !play.reread.lap_active() {
                            play.reread.begin_lap(&ranges_read, &deferred);
                        }
                        play.reread.round_free = trigger.skips_threshold();
                        play.reread.round_after_resume = after_resume;
                        play.reread.round_start_lists = confirm_now;
                        play.reread.target_zero_bytes = play.reread.target_zero_bytes.saturating_add(zero_bytes);
                        play.reread.target_reused_bytes = play.reread.target_reused_bytes.saturating_add(reused_bytes_by_range);
                        play.reread.target_late_bytes = play.reread.target_late_bytes.saturating_add(late_bytes);
                        play.reread.candidate_r4a1_bytes = play.reread.candidate_r4a1_bytes.saturating_add(candidate_bytes[0]);
                        play.reread.candidate_r4a2_bytes = play.reread.candidate_r4a2_bytes.saturating_add(candidate_bytes[1]);
                        play.reread.candidate_r4c_bytes = play.reread.candidate_r4c_bytes.saturating_add(candidate_bytes[2]);
                        play.reread.kept_r4a1_bytes = play.reread.kept_r4a1_bytes.saturating_add(kept_bytes[0]);
                        play.reread.kept_r4a2_bytes = play.reread.kept_r4a2_bytes.saturating_add(kept_bytes[1]);
                        play.reread.kept_r4c_bytes = play.reread.kept_r4c_bytes.saturating_add(kept_bytes[2]);
                        play.reread.repeat.candidate_bytes = play.reread.repeat.candidate_bytes.saturating_add(candidate_bytes[3]);
                        play.reread.repeat.kept_bytes = play.reread.repeat.kept_bytes.saturating_add(kept_bytes[3]);
                        play.reread.trimmed_bytes = play.reread.trimmed_bytes.saturating_add(candidate_bytes.iter().sum::<u64>().saturating_sub(kept_bytes.iter().sum()));
                        play.reread.s0_bytes_last = s0_bytes;
                        play.reread.reused_bytes_last = reused_bytes;
                        play.reread.rounds = play.reread.rounds.saturating_add(1);
                        play.reread.note_decision(trigger.decision_name_after(after_resume));
                        play.reread.rounds_since_start = play.reread.rounds_since_start.saturating_add(1);
                        play.reread.last_issue_ms = Some(current.at_ms);
                        // 기준은 회차가 끝난 뒤 새 표본으로 다시 잡습니다.
                        play.reread.previous = None;
                        sync_reread_record(&mut play);
                    } else if self.reread_worker.as_ref().is_some_and(|worker| !worker.has_round_in_flight()) {
                        self.stop_reread(&mut play, "worker_unavailable");
                    }
                }
            }
        }
        sync_reread_record(&mut play);
        self.play = Some(play);
    }

    /// 되풀이 읽기 범위와 시작 때 제외된 범위가 나중에 캐시에 올라왔는지 확인하는 회차를 맡깁니다. 이번 주기를 확인에 썼으면 true.
    /// 확인 간격 (45초) 이 지났고 진행 중인 회차가 없으며 압박이 없고 미스 시간 한도가 남았을 때만 하고, 그 밖의 한도와 발행 직전 검사는 일반 회차와 같습니다.
    /// 적중한 범위는 일반 회차처럼 새 순번과 확인 기록을 받고 제외 목록에서 빠져 후보로 돌아옵니다 (`absorb_outcome_into`).
    #[allow(clippy::too_many_arguments)] // 일반 회차 발행과 같은 입력을 쓰며 이 변경 범위에서 묶지 않음
    fn start_repeat_check(&mut self, play: &mut PlayState, plan: &Plan, game: &Game, set: &SetData, pressure: Option<&'static str>, current: StandbySample, now_ms: u64) -> bool {
        // 게임이 큰 읽기 (로딩) 를 하는 동안과 확인이 디스크로 보낸 양이 상한에 닿은 뒤에는 확인하지 않습니다 (시작 때 다시 읽기를 미루는 판정과 같은 기준).
        if play.load.big_read_started() || play.reread.repeat.disk_bytes >= REPEAT_CHECK_DISK_CAP_BYTES {
            return false;
        }
        if play.reread.ticket.is_some() || pressure.is_some() || !play.reread.repeat.due(now_ms) || !play.reread.miss_time.ready() || !issue_gap_elapsed(play.reread.last_issue_actual_ms, now_ms) {
            return false;
        }
        if let Some(reason) = self.reread_stop_gate(play, plan, now_ms) {
            self.stop_reread(play, reason);
            return true;
        }
        let Some(publish_gate) = self.reread_publish_gate(play) else { return true };
        let ranges = play.reread.repeat.select(set, &play.reread.seqs, &play.reread.excluded_ranges, &play.reread.excluded_files, now_ms);
        if ranges.is_empty() {
            return false;
        }
        let (budget, miss_time_ms, open_failures) = self.reread_round_limits(play, now_ms);
        let files = round_files(set, ranges.iter().map(|range| range.file));
        let round_issue = RoundIssue {
            kind: "repeat_check",
            trigger: "repeat_check",
            standby_bytes: current.standby_pages.saturating_mul(4096),
            reused_bytes: 0,
            ranges: ranges.len() as u32,
            range_bytes: ranges.iter().map(|range| range.length).sum(),
            dropped_bytes: 0,
            zero_bytes: 0,
            reused_bytes_by_range: 0,
            late_bytes: 0,
            kept_repeat_bytes: 0,
        };
        let confirm_now = Confirm::from_lists(crate::os::memory::memory_lists());
        let started = self
            .reread_worker
            .as_mut()
            .and_then(|worker| worker.start_round_with_reuse(game.normalized_roots(), files, ranges, Vec::new(), budget, miss_time_ms, false, open_failures, publish_gate, Default::default()));
        if let Some(ticket) = started {
            play.reread.repeat.in_flight_generation = Some(ticket.generation);
            play.reread.ticket = Some(ticket);
            play.reread.last_issue_actual_ms = Some(now_ms);
            play.reread.round_issue = Some(round_issue);
            play.reread.round_free = false;
            play.reread.round_start_lists = confirm_now;
            play.reread.previous = None;
        } else if self.reread_worker.as_ref().is_some_and(|worker| !worker.has_round_in_flight()) {
            self.stop_reread(play, "worker_unavailable");
        }
        true
    }

    /// 발행 직전 검사 가운데 파일 감시 게이트: 없거나 막혀 있으면 이 플레이의 다시 읽기를 끝내고 None.
    fn reread_publish_gate(&mut self, play: &mut PlayState) -> Option<Arc<PublishGate>> {
        let Some(publish_gate) = self.reread_gates.get(&play.game).cloned() else {
            self.stop_reread(play, "file_watch_unavailable");
            return None;
        };
        self.stop.register_publish_gate(&publish_gate);
        if publish_gate.is_blocked() {
            self.stop_reread(play, "file_watch_publish_blocked");
            return None;
        }
        Some(publish_gate)
    }

    /// 회차나 경계 찾기를 맡길 때 넘기는 한도: (디스크 전체 하루 잔여량, 미스 시간 한도에서 지금 쓸 수 있는 시간(ms), 재개 뒤 열기 실패 수).
    fn reread_round_limits(&self, play: &mut PlayState, now_ms: u64) -> (u64, u64, u32) {
        let budget = self.ledger.read_room_of(&play.reread.disks, ReadKind::InPlay);
        play.reread.miss_time.refill(now_ms);
        (budget, play.reread.miss_time.available_ms(), play.reread.open_failures.saturating_sub(play.reread.open_failures_base))
    }

    /// 연속 미스로 멈춘 회차 뒤에 밀려난 경계를 찾는 작업을 맡깁니다. 후보(그때의 한 바퀴 대상)를 순번 오름차순으로 넘기고, 작업 스레드가 이분 탐색으로 앞쪽의 밀려난 후보를 가려냅니다.
    /// 발행 직전 검사는 일반 회차와 같고, 압박이면 이번 탐색은 미루고 예약 표시를 남겨 다음 주기에 다시 시도합니다.
    #[allow(clippy::too_many_arguments)] // 일반 회차 발행과 같은 입력을 쓰며 이 변경 범위에서 묶지 않음
    fn start_boundary_search(&mut self, play: &mut PlayState, plan: &Plan, game: &Game, set: &SetData, candidates: &[RereadCandidate], pressure: Option<&'static str>, now_ms: u64) {
        if let Some(reason) = self.reread_stop_gate(play, plan, now_ms) {
            self.stop_reread(play, reason);
            return;
        }
        if let Some(reason) = pressure {
            play.reread.note_skip(reason);
            return;
        }
        if !issue_gap_elapsed(play.reread.last_issue_actual_ms, now_ms) {
            return;
        }
        let Some((files, ranges)) = boundary_search_inputs(&play.reread.seqs, set, candidates) else { return };
        let Some(publish_gate) = self.reread_publish_gate(play) else { return };
        let (budget, miss_time_ms, open_failures) = self.reread_round_limits(play, now_ms);
        let reused_bytes = play.reread.previous.zip(play.reread.last_sample).map_or(0, |(previous, last)| last.repurposed_pages.saturating_sub(previous.repurposed_pages).saturating_mul(4096));
        let round_issue = RoundIssue {
            kind: "boundary_search",
            trigger: "boundary_search",
            standby_bytes: play.reread.last_sample.map_or(0, |sample| sample.standby_pages.saturating_mul(4096)),
            reused_bytes,
            ranges: ranges.len() as u32,
            range_bytes: ranges.iter().map(|range| range.length).sum(),
            dropped_bytes: 0,
            zero_bytes: 0,
            reused_bytes_by_range: 0,
            late_bytes: 0,
            kept_repeat_bytes: 0,
        };
        let started = self.reread_worker.as_mut().and_then(|worker| worker.start_round(game.normalized_roots(), files, Vec::new(), ranges, budget, miss_time_ms, true, open_failures, publish_gate));
        if let Some(ticket) = started {
            play.reread.ticket = Some(ticket);
            play.reread.round_issue = Some(round_issue);
            play.reread.round_free = false;
            play.reread.round_after_resume = false;
            play.reread.last_issue_sample = play.reread.last_sample;
            play.reread.previous = None;
            play.reread.search_pending = false;
            play.reread.last_issue_actual_ms = Some(now_ms);
            play.reread.last_search_sample = play.reread.last_sample;
            play.reread.last_search_ms = Some(now_ms);
        } else if self.reread_worker.as_ref().is_some_and(|worker| !worker.has_round_in_flight()) {
            self.stop_reread(play, "worker_unavailable");
        }
    }

    /// 이 플레이 도중 업데이트 프로세스가 새로 시작되었는가(플레이가 시작된 표본에서 함께 발견된 경우도 포함). 게임 시작 전부터 실행 중이던 런처는 해당하지 않습니다(런처는 게임을 하는 내내 실행 중임).
    fn update_started_during_play(&self, play: &PlayState) -> bool {
        play.update_started || self.world.pending.iter().any(|e| matches!(e, Event::UpdateProcessStarted { game } if game == &play.game))
    }

    fn reread_stop_gate(&mut self, play: &PlayState, plan: &Plan, now_ms: u64) -> Option<&'static str> {
        // 캐시에서 끝난 것으로 분류돼 청구되지 않은 요청도 플레이당 누적 상한을 넘으면 멈춥니다.
        if play.reread.requested_done >= REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES {
            return Some("play_request_total_cap_64_gib");
        }
        let list_bytes = plan.game_index(&play.game).and_then(|i| plan.games[i].set.as_ref()).map_or(0, |set| set.bytes);
        if play.reread.requested_done >= play_request_cap_bytes(list_bytes) {
            return Some("play_request_total_cap_8x_list");
        }
        self.world.recheck_plan_stamp(&mut self.plan_file, plan, &play.game, PLAN_START_REREAD_MAX_BYTES);
        if self.stop.is_stopped() {
            return Some("service_stopping");
        }
        if !self.plan_active || self.world.plan_dirty {
            return Some("plan_inactive_or_changed");
        }
        // 세대 번호는 보지 않습니다: 이 게임의 범위 목록 지문(아래 `set_changed`)·허락·설정 표시가 같으면 세대만 바뀐 계획 파일로는 멈추지 않습니다.
        if Some(plan.config_stamp) != play.plan_config_stamp {
            return Some("plan_generation_or_config_changed");
        }
        if config_stamp(&self.data_dir) != Some(plan.config_stamp) {
            return Some("config_stamp_changed");
        }
        if play.reread.start_floor_mib.is_some_and(|floor| floor != plan.hold_floor_mib) {
            return Some("plan_floor_changed");
        }
        if self.world.sample != SampleState::Fresh || now_ms.saturating_sub(self.world.last_poll_ms) > REREAD_PROCESS_SAMPLE_MAX_AGE_MS {
            return Some("process_sample_unavailable_or_stale");
        }
        let Some(game) = plan.game_index(&play.game).map(|i| &plan.games[i]) else { return Some("game_removed_from_plan") };
        if !game.allow.idle_warm {
            return Some("prewarm_permission_revoked");
        }
        // 청구하는 물리 디스크는 플레이를 시작할 때 정했으므로, 계획이 디스크 번호를 바꾸면 멈춥니다 (시작 전에는 비어 있음).
        if !play.reread.disks.is_empty() && game.disk_keys() != play.reread.disks {
            return Some("game_disks_changed");
        }
        if game.set.as_ref().map(|set| set.fingerprint) != play.set_fingerprint {
            return Some("set_changed");
        }
        if !self.world.tracker.game_present_now() || self.world.tracker.play().map_or(true, |p| p.game != play.game) {
            return Some("game_absent");
        }
        if self.world.tracker.play().is_some_and(|p| p.ambiguous) {
            return Some("ambiguous_game_process");
        }
        if self.world.tracker.overlapping() {
            return Some("overlapping_game_processes");
        }
        if self.update_started_during_play(play) {
            return Some("update_process_started");
        }
        if play.files_changed || self.world.changed.contains_key(&play.game) || self.world.unwatched.contains(&play.game) {
            return Some("set_file_changed_or_unwatched");
        }
        if self.reread_gates.get(&play.game).map_or(true, |gate| gate.is_blocked()) {
            return Some("file_watch_publish_blocked");
        }
        // 하루 디스크 읽기 예산은 여기서 보지 않습니다: 작업 스레드가 요청을 내기 전에 남은 양과 비교하고, 회차 결과를 정산한 뒤 `apply_reread_outcome` 이 남은 양 0 을 판정합니다.
        None
    }

    fn record_pagefile_sample(&mut self, now_ms: u64) {
        if self.pagefile_samples.back().is_some_and(|(at, _)| *at == now_ms) {
            return;
        }
        self.pagefile_samples.push_back((now_ms, pagefile_written_bytes()));
        let cutoff = now_ms.saturating_sub(REREAD_PAGEFILE_WINDOW_MS + REREAD_SAMPLE_EVERY_MS);
        while self.pagefile_samples.len() > 2 && self.pagefile_samples.get(1).is_some_and(|(at, _)| *at < cutoff) {
            self.pagefile_samples.pop_front();
        }
    }

    /// 이번 회차를 건너뛸 사유 (없으면 None).
    fn reread_pressure(&self, now_ms: u64, notice: Option<&LowMemoryNotice>) -> Option<&'static str> {
        // 가용 메모리 하한은 보지 않습니다: 다시 읽기는 파일 캐시(대기 목록)에 있는 범위만 읽어 가용 메모리를 낮추지 않고,
        // 캐시에 없는 범위는 표본 4 KiB 로 확인해 그 범위를 멈추며 플레이당 미확인 요청에 16 MiB 상한이 있습니다.
        reread_pressure_reason(notice.and_then(LowMemoryNotice::is_low), memory_status().map(|status| status.commit_headroom_mib), &self.pagefile_samples, now_ms)
    }

    fn stop_reread(&mut self, play: &mut PlayState, reason: &str) {
        if !play.reread.started || play.reread.stopped {
            return;
        }
        play.reread.stopped = true;
        play.reread.end_pause(self.now_ms());
        play.reread.active_seconds = play.reread.started_at.map(|at| at.elapsed().as_secs_f64());
        play.reread.stop_reason = Some(reason.to_string());
        if let Some(worker) = self.reread_worker.as_mut() {
            worker.stop_sampling();
            worker.invalidate();
        }
        sync_reread_record(play);
        self.log(&format!("{}: R4 stopped ({reason})", play.game));
    }

    fn bill_reread_requests(&mut self, play: &mut PlayState) {
        if bill_reread_requests(play, &mut self.ledger) {
            self.save_ledger();
        }
        sync_reread_record(play);
    }

    fn bill_all_reread_requests(&mut self) {
        let mut changed = false;
        if let Some(play) = self.play.as_mut() {
            changed |= bill_reread_requests(play, &mut self.ledger);
            sync_reread_record(play);
        }
        for play in &mut self.reread_finishing {
            changed |= bill_reread_requests(play, &mut self.ledger);
            sync_reread_record(play);
        }
        changed |= self.idle_keep.bill_requests(&mut self.ledger);
        if changed {
            self.save_ledger();
        }
    }

    fn collect_reread_outcome(&mut self, now_ms: u64) {
        if now_ms.saturating_sub(self.last_round_flush_ms) >= ROUNDS_FLUSH_EVERY_MS {
            self.last_round_flush_ms = now_ms;
            self.store.flush_round_log();
        }
        let outcome = self.reread_worker.as_mut().and_then(RereadWorker::try_outcome);
        // 결과가 도착한 뒤에는 작업 스레드가 더는 요청량을 늘리지 않으므로 마지막 바이트까지 정확히 정산합니다.
        self.bill_all_reread_requests();
        if let Some(outcome) = outcome {
            // 600초 합계의 항목 시각은 결과를 받은 직후의 시각입니다: 요청은 그 전에 일어났으므로 더 이른 시각으로 적으면 합계에서 일찍 빠집니다.
            self.apply_reread_outcome(outcome, self.now_ms().max(now_ms));
        }
        let mut index = 0;
        while index < self.reread_finishing.len() {
            if self.reread_finishing[index].reread.ticket.is_none() {
                let mut play = self.reread_finishing.remove(index).expect("play index exists");
                sync_reread_record(&mut play);
                self.store.append_play(&play.record);
                self.log_play_end(&play);
            } else {
                index += 1;
            }
        }
    }

    fn apply_reread_outcome(&mut self, outcome: RereadOutcome, now_ms: u64) {
        let mut active_stop = None;
        let mut pause_log = None;
        let mut search_log = None;
        let mut round_line = None;
        // 결과를 받은 시각의 대기 목록 우선순위별 값: 회차 기록과, 그 회차에서 적중한 범위의 확인 기록을 고르는 데 함께 씁니다.
        let end_lists = crate::os::memory::memory_lists();
        if let Some(play) = self.play.as_mut().filter(|play| play.reread.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation)) {
            play.reread.round_end_lists = Confirm::from_lists(end_lists);
            let mut verdict = absorb_reread_outcome(play, &outcome, now_ms);
            search_log = search_log_line(&play.game, &outcome);
            round_line = round_log_line(&play.game, play.record.started_at_filetime, &mut play.reread, &outcome, end_lists);
            if play.reread.stopped {
                // 이미 끝난 다시 읽기에 늦게 온 결과는 바이트와 회차 통계만 정산하고 일시 중지하지 않습니다.
                verdict = OutcomeVerdict::Continue;
            } else if !matches!(verdict, OutcomeVerdict::Stop(_)) && self.ledger.read_room_of(&play.reread.disks, ReadKind::InPlay) == 0 {
                // 정산 뒤 디스크 전체 하루 잔여량이 0 이면 일시 중지로 풀리지 않으므로 일시 중지보다 먼저 플레이 전체를 끝냅니다.
                verdict = OutcomeVerdict::Stop(REREAD_DAILY_BUDGET_REASON);
            } else {
                // 게임 중에는 연속 미스로 유지 전체를 일시 중지하지 않고, 경계 찾기도 횟수 제한 없이 맡깁니다 (일시 중지 여부는 미스 시간 한도가 정함).
                if verdict == OutcomeVerdict::SearchBoundary {
                    play.reread.search_pending = true;
                    verdict = OutcomeVerdict::Continue;
                }
                // 미스 시간 한도를 다 썼으면 재개 기준(200 ms)까지 채워질 때까지 다음 회차를 내지 않습니다 (한도가 남은 채 끝난 회차 뒤에는 기다리지 않음).
                if verdict == OutcomeVerdict::Continue && play.reread.miss_time.exhausted() {
                    verdict = OutcomeVerdict::Pause("miss_time_budget");
                }
            }
            match verdict {
                OutcomeVerdict::Stop(reason) => active_stop = Some(reread_stop_reason(&self.ledger, &play.reread.disks, reason)),
                OutcomeVerdict::Pause(reason) => {
                    let budget_wait = reason == "miss_time_budget";
                    let wait_ms = if budget_wait { play.reread.begin_budget_pause(now_ms) } else { play.reread.begin_pause(reason, now_ms) };
                    if let Some(worker) = self.reread_worker.as_ref() {
                        worker.stop_sampling();
                    }
                    if budget_wait {
                        self.store.flush_round_log();
                    }
                    pause_log = Some(if budget_wait {
                        format!("{}: R4 paused ({reason}), resumes after {wait_ms} ms at the earliest", play.game)
                    } else {
                        format!("{}: R4 paused ({reason}), resumes after {} s at the earliest", play.game, wait_ms / 1000)
                    });
                }
                OutcomeVerdict::Continue | OutcomeVerdict::SearchBoundary => {}
            }
            if let Some(worker) = self.reread_worker.as_ref() {
                worker.discard_samples();
            }
        } else if let Some(play) = self.reread_finishing.iter_mut().find(|play| play.reread.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation)) {
            play.reread.round_end_lists = Confirm::from_lists(end_lists);
            let _ = absorb_reread_outcome(play, &outcome, now_ms);
            search_log = search_log_line(&play.game, &outcome);
            round_line = round_log_line(&play.game, play.record.started_at_filetime, &mut play.reread, &outcome, end_lists);
        } else {
            self.apply_idle_outcome(&outcome, now_ms);
        }
        if let Some(line) = round_line {
            self.store.queue_round_line(line.to_line());
        }
        if let Some(line) = search_log {
            self.log(&line);
        }
        if let Some(line) = pause_log {
            self.log(&line);
        }
        if let Some(reason) = active_stop {
            if let Some(mut play) = self.play.take() {
                self.stop_reread(&mut play, reason);
                self.play = Some(play);
            }
        }
    }

    // ---- 게임이 실행 중이 아닐 때 (R-2, R-3) ----

    fn paused(&self, game: &str, now_ms: u64) -> bool {
        self.pause_until_ms.get(game).is_some_and(|&until| now_ms < until)
    }

    /// 예열·캐시 점검의 대상으로 쓸 수 있는 게임: 변경 감시가 서 있고 일시 중지 중이 아님.
    fn usable(&self, game: &Game, now_ms: u64) -> bool {
        !self.world.unwatched.contains(&game.name) && !self.paused(&game.name, now_ms)
    }

    /// 이 게임에 게임이 실행 중이 아닐 때의 작업을 시작해도 되는가 (R-10): 이번 확인에서 완전한 프로세스 표본으로 게임이 없음을 알아야 합니다.
    fn can_start_idle(&self, game: &Game, now_ms: u64) -> bool {
        idle_may_start(&IdleGate {
            sampled: self.world.sample == SampleState::Fresh,
            tracker_observed: self.world.tracker.observed(),
            game_active: self.world.tracker.game_active(),
            play_in_progress: self.play.is_some(),
            plan_active: self.plan_active,
            stopping: self.stop.is_stopped(),
            watched: !self.world.unwatched.contains(&game.name),
            paused: self.paused(&game.name, now_ms),
            update_pending: self.world.changed.contains_key(&game.name),
        })
    }

    fn idle_work(&mut self, now_ms: u64, plan: &Arc<Plan>) {
        let w = &self.world;
        if !self.plan_active || self.play.is_some() || self.stop.is_stopped() || w.sample != SampleState::Fresh || !w.tracker.observed() || w.tracker.game_active() {
            return;
        }

        // 유지 회차가 진행 중이면 예열·캐시 점검을 시작하지 않고 그 결과를 기다립니다.
        if self.idle_keep.has_round() {
            return; // 대기 중인 예열 요청 때문에 회차를 취소해야 하면 `guard_idle_round` 가 처리함
        }
        self.refresh_idle_targets(plan, now_ms);

        // 유지가 넣은 재예열 요청은 실행 직전에 전원 상태를 다시 확인합니다 (배터리로 바뀌었으면 실행하지 않음). 그런 요청은 건너뛰고 지금 실행할 수 있는 다른 요청 안에서 고릅니다.
        let mut skipped: Vec<usize> = Vec::new();
        let warm_candidate = loop {
            let Some((request_index, target)) = self.warm_candidate_excluding(plan, now_ms, &skipped) else { break None };
            let request_game = self.warm_requests[request_index].game.clone();
            let queued: Vec<&str> = self.warm_requests.iter().filter_map(|request| request.game.as_deref()).collect();
            if self.idle_keep.rewarm_blocked_by_power(&queued, request_game.as_deref()) {
                skipped.push(request_index);
                continue;
            }
            break Some((request_index, target));
        };
        if let Some((request_index, target)) = warm_candidate {
            let request_game = self.warm_requests[request_index].game.clone();
            if now_ms >= self.warm_requests[request_index].retry_at_ms && self.can_start_idle(&plan.games[target], now_ms) {
                self.warm(plan, target, request_game, now_ms);
                return;
            }
        }

        // 실행할 예열 요청이 없을 때만 유지 회차를 냅니다 (유지 대상 게임은 10분 캐시 점검을 받지 않고 회차의 결과가 대신함).
        self.maintain_idle_keep(now_ms, plan);
        if self.idle_keep.has_round() {
            return;
        }

        // 캐시 점검은 재시도 중인 예열과 따로 돕니다. 한 회차에 쓸 수 있는 게임을 모두 차례로 점검하고, 한 번의 호출에서는 한 게임만 점검합니다.
        // 디스크가 바쁘거나 관측하지 못해 점검을 시작하지 못한 게임은 그 회차의 끝으로 되돌려 60초 뒤에 다시 시도하고, 예산이 없는 등 다른 사유로 못 한 게임은 다음 회차에 봅니다.
        if self.probe_round.due(now_ms) {
            let order = probe_order(plan, &|g| self.usable(g, now_ms) && !self.idle_keep.is_target(&g.name, now_ms));
            self.probe_round.begin(now_ms, order);
        }

        let exclude = warm_candidate.map(|(_, target)| target);
        while let Some(target) = self.probe_round.take_next(now_ms) {
            if Some(target) != exclude && plan.games.get(target).is_some_and(|g| self.usable(g, now_ms) && !self.idle_keep.is_target(&g.name, now_ms) && self.can_start_idle(g, now_ms)) {
                match self.probe_game(plan, target, now_ms) {
                    ProbeStart::DiskBusy => self.probe_round.defer(target, self.world.now_ms()), // 그 회차의 끝으로 되돌려 5초(연속이면 60초까지 늘려) 뒤에 다시 시도
                    ProbeStart::Started => self.probe_round.note_started(target),
                    ProbeStart::Skipped => {}
                }
                break;
            }
        }
    }

    /// 예열할 요청과 그 게임: 기한이 된 게임 요청(런처·캐시 점검에서 온 것), 기한이 된 일반 요청, 아직 기다리는 요청 순입니다.
    /// 기다리는 요청의 게임도 돌려주므로 호출한 쪽이 그 게임을 캐시 점검에서 뺄 수 있습니다.
    #[cfg(test)]
    fn warm_candidate(&self, plan: &Plan, now_ms: u64) -> Option<(usize, usize)> {
        self.warm_candidate_excluding(plan, now_ms, &[])
    }

    /// `warm_candidate` 와 같고, 지금 실행할 수 없어 건너뛴 요청(`skipped`: 대기열 위치)은 고르지 않습니다.
    fn warm_candidate_excluding(&self, plan: &Plan, now_ms: u64, skipped: &[usize]) -> Option<(usize, usize)> {
        let usable = |game: &Game| self.usable(game, now_ms);
        let resolve = |request: &WarmRequest| match request.game.as_deref() {
            Some(name) => plan.game_index(name).filter(|&target| plan.games[target].warm_set().is_some() && usable(&plan.games[target])),
            None => choose_target(plan, &usable),
        };
        let find = |game_request: bool, due_only: bool| {
            let wanted =
                self.warm_requests.iter().enumerate().filter(|(index, request)| request.game.is_some() == game_request && !skipped.contains(index) && (!due_only || request.retry_at_ms <= now_ms));
            let mut resolved = wanted.filter_map(|(index, request)| resolve(request).map(|target| (index, target)));
            if game_request {
                // 여러 게임이 기다리면 플레이 직전 요청을 먼저, 그다음 가장 최근에 플레이한 게임부터 하고, 같으면 대기열에 들어온 순서입니다.
                resolved.max_by_key(|&(index, target)| (self.warm_requests[index].before_play, plan.games[target].last_play_end_filetime, std::cmp::Reverse(index)))
            } else {
                resolved.next()
            }
        };
        find(true, true).or_else(|| find(false, true)).or_else(|| find(true, false)).or_else(|| find(false, false))
    }

    /// 캐시 점검이 내는 예열 요청: 같은 게임의 요청이 이미 있으면 그 요청의 재시도 시각(디스크 바쁨·메모리 부족의 기다림)을 당기지 않습니다.
    fn enqueue_warm_from_probe(&mut self, game: String, now_ms: u64) -> bool {
        if self.warm_requests.iter().any(|request| request.game.as_deref() == Some(game.as_str())) {
            return false;
        }
        self.enqueue_warm(Some(game), now_ms)
    }

    /// 플레이 직전 예열 요청(런처 실행, 제어 코드 128): 이미 같은 게임의 배경 요청이 있으면 그 요청을 플레이 직전 요청으로 바꿉니다.
    fn enqueue_before_play_warm(&mut self, game: String, now_ms: u64) -> bool {
        let created = self.enqueue_warm(Some(game.clone()), now_ms);
        self.mark_before_play(&game);
        created
    }

    fn mark_before_play(&mut self, game: &str) {
        self.warm_requests.iter_mut().filter(|request| request.game.as_deref() == Some(game)).for_each(|request| request.before_play = true);
    }

    /// 이번 예열의 읽기 종류: 예열을 수행하는 그 요청의 표시만 봅니다. 같은 게임의 다른 요청이 플레이 직전 요청이어도 이 요청은 배경 읽기입니다.
    fn warm_read_kind(&self, request_game: &Option<String>) -> ReadKind {
        let before_play = self.warm_requests.iter().any(|request| request.before_play && request.game == *request_game);
        if before_play {
            ReadKind::BeforePlay
        } else {
            ReadKind::Background
        }
    }

    fn enqueue_warm(&mut self, game: Option<String>, now_ms: u64) -> bool {
        if let Some(request) = self.warm_requests.iter_mut().find(|request| request.game == game) {
            request.retry_at_ms = now_ms;
            return false;
        }
        let request = WarmRequest { game: game.clone(), requested_at_ms: now_ms, retry_at_ms: now_ms, retries: 0, waiting: false, busy_streak: 0, read_total: 0, before_play: false };
        if game.is_some() {
            let index = self.warm_requests.iter().position(|request| request.game.is_none()).unwrap_or(self.warm_requests.len());
            self.warm_requests.insert(index, request);
        } else {
            self.warm_requests.push_back(request);
        }
        true
    }

    /// 단계의 멈춤 확인과 읽기 예산 저장을 묶은 점검기. 호출한 쪽이 `load`·`disk` 등을 채웁니다.
    fn walk_check<'s>(&'s mut self, plan: &'s Plan, game: &'s str, disks: &'s [String], kind: ReadKind) -> WalkCheck<'s> {
        WalkCheck {
            world: &mut self.world,
            plan,
            plan_file: &mut self.plan_file,
            data_dir: &self.data_dir,
            game,
            stop: self.stop,
            spend: Spend { ledger: &mut self.ledger, store: &self.store, game, disks, kind, accounted: 0, saved: 0, save_failed: false },
            disk: None,
            last_observed_ms: 0,
            read_delay: DiskReadDelayWindow::default(),
            foreign: ForeignLoadWindow::default(),
            next_foreign_ms: 0,
            own_read_bytes: 0,
            busy_cause: None,
            busy_load: None,
            idle_from: None,
            idle_paths: Vec::new(),
        }
    }

    /// 예열: 메모리에 없는 블록을 물리 위치 순서로, 낮은 I/O 우선순위로, 디스크가 유휴 상태일 때만 읽습니다.
    fn warm(&mut self, plan: &Arc<Plan>, target: usize, request_game: Option<String>, now_ms: u64) {
        let game = &plan.games[target];
        let Some(base_set) = game.warm_set() else { return };
        let set = base_set.lift_set();
        if !self.can_start_idle(game, now_ms) {
            return;
        }
        let game_name = game.name.clone();

        // 배경 예열(런처·트레이의 플레이 직전 예열이 아닌 모든 요청)은 게임마다 하루 4번과 완료 뒤 재허용 조건을 읽기 직전에 한 번 더 확인합니다 (일반·자동 요청도 같음).
        let kind = self.warm_read_kind(&request_game);
        if kind == ReadKind::Background {
            if let Some(why) = self.rewarm_request_blocker(&game_name, base_set.fingerprint) {
                self.finish_warm_request(&request_game, &game_name);
                self.log_limited(&game_name, WaitAction::Lift, why, &format!("{game_name}: lifting skipped, {why}"));
                return;
            }
        }

        // 디스크 번호를 모르거나 디스크를 열지 못하는 게임은 하루 읽기 예산을 매길 수 없고 기다려도 나아지지 않으므로, 예산 확인보다 먼저 요청을 끝냅니다.
        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else {
            self.finish_warm_request(&request_game, &game_name);
            self.log_limited(&game_name, WaitAction::Lift, "disk_unknown", &format!("{game_name}: lifting skipped, the game disk is unknown or cannot be sampled"));
            return;
        };

        let disks = game.disk_keys();
        let (room, budget_stop) = self.ledger.read_room_and_stop(&disks, kind);
        if room == 0 {
            self.finish_warm_request(&request_game, &game_name);
            self.log_limited(&game_name, WaitAction::Lift, budget_stop.label(), &format!("{game_name}: lifting skipped, {}", budget_stop.label()));
            return;
        }

        let available = available_mib();
        let allowance = warm_allowance(set.bytes, available, plan.available_floor_mib(), room);
        let budget_stop = allowance_stop(allowance, set.bytes, room, budget_stop);
        if allowance == 0 {
            let reason = if available.is_some() { WaitReason::MemoryLow } else { WaitReason::MemoryUnknown };
            self.defer_warm_request(&request_game, &game_name, reason, now_ms, NO_MEMORY_RETRY_MS);
            return;
        }

        // 겹친 읽기의 I/O 우선순위는 파일 핸들의 힌트(낮음)로 낮춥니다. 스레드 우선순위를 VERY_LOW 로 낮추면 캐시 경유 ReadFile 이 동기로 끝나
        // 호출 직후 `OVERLAPPED.Internal` 이 대기 중이 아니게 되어 캐시에 없던 읽기가 모두 캐시 적중으로 세어집니다(W262 실측: 512 MiB 를 읽고도 센 바이트 0).

        // 시작 전에 읽기를 멈춘 구간을 한 번 재서 유휴 상태일 때만 읽습니다.
        let disk_state = observe_disk(&monitor, self.stop);
        if disk_state != DiskState::Idle {
            let (reason, delay) =
                if disk_state == DiskState::Busy { (WaitReason::DiskBusy(BusyCause::Observation), self.busy_retry_delay(&request_game, 0)) } else { (WaitReason::DiskUnknown, BUSY_RETRY_MS) };
            self.defer_warm_request(&request_game, &game_name, reason, now_ms, delay);
            return;
        }

        // 관측 대기(약 1초) 동안 게임이 실행됐을 수 있으므로 표본을 바로 다시 수집해서 확인합니다.
        self.world.poll(plan, 0);
        let observed_at = self.world.now_ms();
        if !self.can_start_idle(game, observed_at) {
            return;
        }

        self.begin_warm_request(&request_game, &game_name, observed_at);

        // 변경이 알려진 파일은 30분 뺍니다 (그 파일만).
        let live = self.live_set(&game_name, &set, observed_at);
        let set = &*live;
        let mut reader = GuardedReader::new(set, game.normalized_roots());
        let started = Instant::now();
        let mut check = self.walk_check(plan, &game_name, &disks, kind);
        check.disk = Some(&monitor);
        check.last_observed_ms = observed_at;
        // 예열 범위 목록 맨 뒤에 붙은 게임이 실행 중이 아닐 때만 예열하는 파일: 열기 직전마다 프로세스 표본을 새로 수집하고, 순회 중 온 변경 알림을 반영함
        let idle_from = set.files.len().saturating_sub(set.idle.files.len());
        if idle_from < set.files.len() {
            check.idle_from = Some(idle_from);
            check.idle_paths = set.files[idle_from..].iter().map(|f| normalize_path(&f.path)).collect();
        }
        let lists_start = Confirm::from_lists(crate::os::memory::memory_lists());
        let report = guarded_lift(&mut reader, set, allowance, budget_stop, &mut check);
        let lists_end = Confirm::from_lists(crate::os::memory::memory_lists());
        check.spend.settle(report.read_bytes);
        let (save_failed, busy_cause, busy_load) = (check.spend.save_failed, check.busy_cause, check.busy_load);
        self.after_idle_walk(&format!("lift source={}", set.source.label()), &game_name, &disks, &report, (busy_cause, busy_load), started.elapsed().as_secs_f64(), save_failed, kind);
        // 재시도 시각은 읽기를 시작한 때가 아니라 멈춘 때부터 셉니다 (긴 순회가 끝난 뒤 이미 만료돼 있지 않게).
        let stopped_at_ms = self.world.now_ms();
        if request_game.is_some() && lift_gained_nothing(report.stop == StopReason::Completed, report.read_bytes) {
            self.lift_no_gain_until_ms.insert(game_name.clone(), stopped_at_ms.saturating_add(NO_GAIN_LIFT_PAUSE_MS));
        } else {
            self.lift_no_gain_until_ms.remove(&game_name);
        }
        match report.stop {
            StopReason::Completed => {
                self.note_prewarmed(plan, &game_name, set, &report, pick_confirm(lists_start, lists_end));
                self.note_prewarm_ended(&game_name, set.fingerprint, kind == ReadKind::BeforePlay);
                self.finish_lifted_requests(plan, target, &request_game, stopped_at_ms)
            }
            StopReason::BudgetExhausted | StopReason::BackgroundBudgetExhausted => {
                self.note_partial_prewarm(&game_name, set, &report, pick_confirm(lists_start, lists_end));
                self.finish_warm_request(&request_game, &game_name)
            }
            StopReason::DiskBusy => {
                self.note_partial_prewarm(&game_name, set, &report, pick_confirm(lists_start, lists_end));
                // 배경 요청 하나가 재시도로 읽을 수 있는 누적량은 그 요청 범위 크기의 2배까지입니다: 넘으면 그 요청을 끝내고 하루 횟수 1번으로 셉니다.
                if kind == ReadKind::Background && self.add_request_read(&request_game, report.read_bytes) > set.bytes.saturating_mul(REWARM_REQUEST_READ_LIMIT_FACTOR) {
                    self.finish_warm_request(&request_game, &game_name);
                    self.note_background_prewarm_unfinished(&game_name);
                    self.log(&format!("{game_name}: lifting request ended, it kept stopping by disk_busy and read more than {REWARM_REQUEST_READ_LIMIT_FACTOR} times its ranges"));
                    return;
                }
                let delay = self.busy_retry_delay(&request_game, report.read_bytes);
                self.defer_warm_request(&request_game, &game_name, WaitReason::DiskBusy(busy_cause.unwrap_or(BusyCause::Observation)), stopped_at_ms, delay)
            }
            StopReason::LowMemory => {
                self.note_partial_prewarm(&game_name, set, &report, pick_confirm(lists_start, lists_end));
                self.defer_warm_request(&request_game, &game_name, WaitReason::MemoryLow, stopped_at_ms, NO_MEMORY_RETRY_MS)
            }
            StopReason::MemoryUnknown => {
                self.note_partial_prewarm(&game_name, set, &report, pick_confirm(lists_start, lists_end));
                self.defer_warm_request(&request_game, &game_name, WaitReason::MemoryUnknown, stopped_at_ms, NO_MEMORY_RETRY_MS)
            }
            _ => {} // 게임이 실행되거나 멈춤·변경: 일시 중지가 끝나거나 게임이 끝난 뒤 이어서
        }
    }

    /// 예열이 끝까지 간 범위를 기록합니다: 열기에 실패해 건너뛴 파일(공유 위반 등)은 뺍니다. 중간에 멈춘 예열은 어느 범위까지 갔는지 알 수 없으므로 기록하지 않습니다.
    /// `confirm` 은 예열을 시작할 때와 끝났을 때의 대기 목록 우선순위 5 값으로 고른 확인 기록입니다 (조회에 실패했으면 None).
    fn note_prewarmed(&mut self, plan: &Plan, game: &str, set: &SetData, report: &GuardedReport, confirm: Option<Confirm>) {
        let mut done: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
        for range in &set.ranges {
            let Some(file) = set.files.get(range.file).filter(|file| file.in_roots && !report.skipped.contains_key(&range.file)) else { continue };
            let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
            insert_interval(done.entry(file.file_ref).or_default(), range.offset, end);
        }
        self.prewarmed.insert(game.to_string(), done);
        let order = report.completed_ranges.iter().filter(|range| set.files.get(range.file).is_some_and(|file| file.in_roots) && !report.skipped.contains_key(&range.file)).copied().collect();
        self.prewarm_order.insert(game.to_string(), (set.fingerprint, order));
        self.prewarm_confirm.insert(game.to_string(), confirm);
        // 새 예열 결과로 유지 상태(제외 목록과 순번)를 다시 잡고, 이 예열이 어떤 계획 위에서 끝났는지 적어 둡니다.
        let roots = plan.game_index(game).map(|i| plan.games[i].allowed_roots.clone()).unwrap_or_default();
        self.idle_note_prewarmed(game, set.fingerprint, plan.config_stamp, roots);
    }

    /// 중간에 멈춘 예열에서 끝까지 읽은 범위(`completed_ranges`)만 예열이 끝난 범위로 기록하고 기존 기록과 합칩니다. 나머지는 어디까지 갔는지 알 수 없으므로 기록하지 않습니다.
    /// 확인 기록은 합친 범위 전체에 하나만 붙으므로, 기존 기록이 있으면 재사용 누계가 더 작은(더 이른) 쪽을 씁니다.
    fn note_partial_prewarm(&mut self, game: &str, set: &SetData, report: &GuardedReport, confirm: Option<Confirm>) {
        let completed = completed_intervals(set, report);
        if completed.is_empty() {
            return;
        }
        let done = self.prewarmed.entry(game.to_string()).or_default();
        for (file_ref, spans) in completed {
            for (start, end) in spans {
                insert_interval(done.entry(file_ref).or_default(), start, end);
            }
        }
        let added = report.completed_ranges.iter().filter(|range| set.files.get(range.file).is_some_and(|file| file.in_roots) && !report.skipped.contains_key(&range.file)).copied();
        let entry = self.prewarm_order.entry(game.to_string()).or_insert_with(|| (set.fingerprint, Vec::new()));
        if entry.0 != set.fingerprint {
            *entry = (set.fingerprint, Vec::new());
            self.prewarm_confirm.remove(game);
        }
        let had_earlier = !entry.1.is_empty();
        entry.1.extend(added);
        let merged = if had_earlier {
            match (self.prewarm_confirm.get(game).copied().flatten(), confirm) {
                (Some(old), Some(new)) => Some(if new.reused_pages < old.reused_pages { new } else { old }),
                _ => None,
            }
        } else {
            confirm
        };
        self.prewarm_confirm.insert(game.to_string(), merged);
    }

    fn defer_warm_request(&mut self, request_game: &Option<String>, game: &str, reason: WaitReason, now_ms: u64, delay_ms: u64) {
        let Some(index) = self.warm_requests.iter().position(|request| request.game == *request_game) else { return };
        let (started_ms, retries) = {
            let request = &mut self.warm_requests[index];
            request.retry_at_ms = now_ms.saturating_add(delay_ms);
            request.retries = request.retries.saturating_add(1);
            request.waiting = true;
            (request.requested_at_ms, request.retries)
        };
        self.note_wait(WaitAction::Lift, game, reason, started_ms, now_ms, retries);
    }

    fn begin_warm_request(&mut self, request_game: &Option<String>, game: &str, now_ms: u64) {
        let Some(index) = self.warm_requests.iter().position(|request| request.game == *request_game) else { return };
        let was_waiting = {
            let request = &mut self.warm_requests[index];
            if request.waiting {
                request.waiting = false;
                request.requested_at_ms = now_ms;
                request.retries = 0;
                true
            } else {
                false
            }
        };
        if was_waiting {
            self.finish_wait(WaitAction::Lift, game, now_ms);
        }
    }

    /// 예열 요청을 끝낼 때 다른 게임의 대기 요청은 그대로 두고, 이 게임의 예열 기다림 기록은 지웁니다.
    fn finish_warm_request(&mut self, request_game: &Option<String>, game: &str) {
        self.warm_requests.retain(|request| request.game != *request_game);
        self.wait_logs.retain(|key, _| !(key.action == WaitAction::Lift && key.game == game));
    }

    /// 예열이 끝난 게임으로 해소되는 요청을 모두 끝냅니다: 그 게임의 게임 요청, 그리고 지금 그 게임을 고르는 일반 요청 (같은 범위 목록을 두 번 예열하지 않게).
    fn finish_lifted_requests(&mut self, plan: &Plan, target: usize, request_game: &Option<String>, now_ms: u64) {
        let game = plan.games[target].name.clone();
        let general_picks_it = request_game.is_none() || choose_target(plan, &|g| self.usable(g, now_ms)) == Some(target);
        self.warm_requests.retain(|request| match request.game.as_deref() {
            Some(name) => name != game,
            None => !general_picks_it,
        });
        self.wait_logs.retain(|key, _| !(key.action == WaitAction::Lift && key.game == game));
    }

    /// 건너뜀·기다림 줄은 같은 게임·행동·사유이면 첫 줄과 그 뒤 10분마다만 남깁니다.
    fn log_limited(&mut self, game: &str, action: WaitAction, reason: &'static str, message: &str) {
        let now_ms = self.now_ms();
        let key = (game.to_string(), action, reason);
        if self.skip_logs.get(&key).is_some_and(|last| now_ms.saturating_sub(*last) < WAIT_LOG_INTERVAL_MS) {
            return;
        }
        self.skip_logs.insert(key, now_ms);
        self.log(message);
    }

    fn note_wait(&mut self, action: WaitAction, game: &str, reason: WaitReason, started_ms: u64, now_ms: u64, retries: u32) {
        let key = WaitLogKey { game: game.to_string(), action, reason };
        let message = {
            let state = self.wait_logs.entry(key).or_insert(WaitLogState { started_ms, last_logged_ms: None, retries: 0 });
            state.retries = state.retries.saturating_add(1);
            if state.last_logged_ms.map_or(true, |last| now_ms.saturating_sub(last) >= WAIT_LOG_INTERVAL_MS) {
                state.last_logged_ms = Some(now_ms);
                Some(format!("{game}: {} waits ({}, waited {} s, retries {})", action.label(), reason.label(), now_ms.saturating_sub(state.started_ms) / 1000, retries.max(state.retries)))
            } else {
                None
            }
        };
        if let Some(message) = message {
            self.log(&message);
        }
    }

    fn finish_wait(&mut self, action: WaitAction, game: &str, now_ms: u64) {
        let keys: Vec<WaitLogKey> = self.wait_logs.keys().filter(|key| key.game == game && key.action == action).cloned().collect();
        if keys.is_empty() {
            return;
        }
        let started_ms = keys.iter().filter_map(|key| self.wait_logs.get(key).map(|state| state.started_ms)).min().unwrap_or(now_ms);
        let retries = keys.iter().filter_map(|key| self.wait_logs.get(key).map(|state| state.retries)).fold(0u32, u32::saturating_add);
        let reason = keys.iter().max_by_key(|key| self.wait_logs.get(*key).and_then(|state| state.last_logged_ms).unwrap_or(0)).map_or("unknown", |key| key.reason.label());
        self.wait_logs.retain(|key, _| !(key.game == game && key.action == action));
        self.log(&format!("{game}: {} starts after waiting ({}, waited {} s, retries {})", action.label(), reason, now_ms.saturating_sub(started_ms) / 1000, retries));
    }

    /// 캐시 점검(R-3): 64 개의 4 KiB 조각을 겹친 읽기로 읽고 캐시에 없는 표본이 10% 를 넘으면 예열로 넘깁니다.
    fn probe_game(&mut self, plan: &Arc<Plan>, target: usize, now_ms: u64) -> ProbeStart {
        let game = &plan.games[target];
        let Some(base_set) = game.warm_set() else { return ProbeStart::Skipped };
        let set = base_set.warm_set();
        let game_name = game.name.clone();
        let disks = game.disk_keys();
        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else {
            self.note_wait(WaitAction::Probe, &game_name, WaitReason::DiskUnknown, now_ms, now_ms, 1);
            return ProbeStart::Skipped;
        };

        let (room, budget_stop) = self.ledger.read_room_and_stop(&disks, ReadKind::Background);
        if room < PROBE_MISS_COST_BYTES {
            self.log_limited(&game_name, WaitAction::Probe, budget_stop.label(), &format!("{game_name}: probe skipped, {}", budget_stop.label()));
            return ProbeStart::Skipped;
        }

        let disk_state = observe_disk(&monitor, self.stop);
        if disk_state != DiskState::Idle {
            let reason = if disk_state == DiskState::Busy { WaitReason::DiskBusy(BusyCause::Observation) } else { WaitReason::DiskUnknown };
            self.note_wait(WaitAction::Probe, &game_name, reason, now_ms, self.world.now_ms(), 1);
            return ProbeStart::DiskBusy;
        }
        self.world.poll(plan, 0);
        let observed_at = self.world.now_ms();
        if !self.can_start_idle(game, observed_at) {
            return ProbeStart::Skipped;
        }

        self.finish_wait(WaitAction::Probe, &game_name, observed_at);
        let live = self.live_set(&game_name, &set, observed_at);
        let set = &*live;
        let samples = pick_samples(set, PROBE_SAMPLES, self.probe_round.number());
        let started = Instant::now();
        let mut reader = GuardedReader::new(set, game.normalized_roots());
        let mut check = self.walk_check(plan, &game_name, &disks, ReadKind::Background);
        check.disk = Some(&monitor);
        check.last_observed_ms = observed_at;
        let result = guarded_probe(&mut reader, &samples, room, budget_stop, &mut check);
        check.spend.settle(result.read_bytes);
        let (save_failed, busy_cause, busy_load) = (check.spend.save_failed, check.busy_cause, check.busy_load);
        let ratio = missing_ratio(&result.samples);
        let reason = (result.stop == StopReason::DiskBusy).then(|| stop_label_with_load(result.stop, busy_cause, None));
        if self.note_stop_streak(&game_name, WaitAction::Probe, reason.as_deref(), result.read_bytes) {
            self.log(&format!(
                "probe {} source={}: {} samples, missing share {}, cache hits {}, cache misses {}, read {} KiB, {} files skipped, {:.2} s, stopped: {}",
                game_name,
                set.source.label(),
                result.samples.iter().flatten().count(),
                ratio.map_or("unknown".to_string(), |r| format!("{:.1}%", r * 100.0)),
                result.cache_hits,
                result.cache_misses,
                result.read_bytes >> 10,
                result.skipped.len(),
                started.elapsed().as_secs_f64(),
                stop_label_with_load(result.stop, busy_cause, busy_load)
            ));
        }
        if save_failed {
            self.log("state file write failed");
        }

        if result.stop == StopReason::DiskBusy {
            self.note_wait(WaitAction::Probe, &game_name, WaitReason::DiskBusy(busy_cause.unwrap_or(BusyCause::Observation)), observed_at, self.world.now_ms(), 1);
        }

        // 중간에 멈춘 점검의 일부 표본으로는 예열할지 정하지 않습니다.
        if result.stop == StopReason::Completed && needs_rewarm(ratio) {
            let now = self.world.now_ms();
            if probe_may_request_lift(self.lift_no_gain_until_ms.get(&game_name).copied(), now) {
                // 유지가 요청한 시각과 같은 시각을 씁니다: 자동 재예열 요청은 게임마다 한 시간에 한 번이고, 대기열에 실제로 넣었을 때만 기록합니다.
                // 거기에 하루 횟수 상한과 완료 뒤 재허용 조건이 더해집니다.
                if self.idle_keep.rewarm_allowed_for(&game_name, now) {
                    match self.rewarm_request_blocker(&game_name, set.fingerprint) {
                        Some(why) => self.log_limited(&game_name, WaitAction::Probe, why, &format!("{game_name}: probe found missing samples, re-prewarm request skipped ({why})")),
                        None => {
                            if self.enqueue_warm_from_probe(game_name.clone(), now) {
                                self.idle_keep.note_rewarm(&game_name, now);
                            }
                        }
                    }
                }
            } else {
                self.log_limited(
                    &game_name,
                    WaitAction::Probe,
                    "lift_gained_nothing",
                    &format!("{game_name}: probe found missing samples, lift request skipped (the last lift read nothing from the disk)"),
                );
            }
        }

        ProbeStart::Started
    }

    #[allow(clippy::too_many_arguments)]
    fn after_idle_walk(
        &mut self,
        operation: &str,
        game: &str,
        disks: &[String],
        report: &GuardedReport,
        busy: (Option<BusyCause>, Option<ForeignRates>),
        seconds: f64,
        save_failed: bool,
        kind: ReadKind,
    ) {
        let stopped_because = stop_label_with_load(report.stop, busy.0, busy.1);
        // 디스크가 바빠 같은 사유로 이어서 멈추면 열 번째부터 개별 줄 대신 요약만 남깁니다.
        let reason = (report.stop == StopReason::DiskBusy).then(|| stop_label_with_load(report.stop, busy.0, None));
        let individual = self.note_stop_streak(game, WaitAction::Lift, reason.as_deref(), report.read_bytes);
        if individual {
            let line = OpLine {
                op: operation,
                game,
                read_bytes: report.read_bytes,
                cache_hits: report.cache_hits,
                cache_misses: report.cache_misses,
                seconds,
                stopped_because: &stopped_because,
                budget_left_bytes: self.ledger.read_room_of(disks, kind),
            };
            self.log(&format!("{} (processed {} MiB, {} files skipped, {} retries)", line.format(), report.processed_bytes >> 20, report.skipped.len(), report.retries));
            for (file, why) in &report.skipped {
                self.log(&format!("{game}: file #{file} skipped ({})", why.label()));
            }
        }

        if save_failed {
            self.log("state file write failed");
        }
    }

    fn save_ledger(&self) {
        if let Err(e) = self.store.save_ledger(&self.ledger) {
            self.log(&format!("state file write failed: {e}"));
        }
    }
}

/// 읽기를 멈춘 구간(앞 200 ms 는 진행 중 읽기가 빠져나가게 비움, 뒤 800 ms 를 잼)의 디스크 상태.
fn observe_disk(monitor: &DiskMonitor, stop: &StopSignal) -> DiskState {
    if stop.sleep(Duration::from_millis(DISK_OBSERVE_DRAIN_MS)) {
        return DiskState::Unknown;
    }

    let before = monitor.read();
    if stop.sleep(Duration::from_millis(DISK_OBSERVE_WINDOW_MS - DISK_OBSERVE_DRAIN_MS)) {
        return DiskState::Unknown;
    }

    match (before, monitor.read()) {
        (Some(a), Some(b)) => disk_state(&a, &b),
        _ => DiskState::Unknown,
    }
}

// ---- 단계 도중 멈춤 확인과 예산 저장 ----

/// 단계가 일으킨 읽기를 게임이 걸친 물리 디스크 모두의 하루 예산에 더하고 도중에도(64 MiB 마다) 저장합니다. 끝나면 `settle` 로 남은 양을 더하고 한 번 더 저장합니다.
struct Spend<'a> {
    ledger: &'a mut Ledger,
    store: &'a Store,
    game: &'a str,
    /// 읽기를 센 물리 디스크들의 이름 (`Game::disk_keys`).
    disks: &'a [String],
    /// 이 읽기가 세는 종류: 배경 읽기이면 디스크 합계와 배경 합계에 모두 더합니다.
    kind: ReadKind,
    /// 지금까지 실제 캐시 미스 읽기량과 마지막으로 저장한 때의 값.
    accounted: u64,
    saved: u64,
    save_failed: bool,
}

impl Spend<'_> {
    fn account(&mut self, read_bytes: u64) {
        let add = read_bytes.saturating_sub(self.accounted);
        self.ledger.add_game_read_to(self.game, self.disks, add, self.kind);
        self.accounted += add;
    }

    fn save(&mut self) {
        self.saved = self.accounted;
        self.save_failed |= self.store.save_ledger(self.ledger).is_err();
    }

    fn progress(&mut self, read_bytes: u64) {
        self.account(read_bytes);
        if self.accounted - self.saved >= PROGRESS_SAVE_BYTES {
            self.save();
        }
    }

    fn settle(&mut self, read_bytes: u64) {
        self.account(read_bytes);
        self.save();
    }
}

/// 단계(게임 시작 시 접근·예열·캐시 점검)의 묶음·표본마다 멈출지 확인합니다: 표본을 500 ms 마다 다시 수집해 추적기에 반영하고,
/// 변경 알림·업데이트 프로세스·계획 파일 변경·가용 메모리를 보아 `walk_stops::stop_reason` 이 가르게 합니다.
struct WalkCheck<'a> {
    world: &'a mut World,
    plan: &'a Plan,
    plan_file: &'a mut PlanFile,
    data_dir: &'a std::path::Path,
    game: &'a str,
    stop: &'a StopSignal,
    spend: Spend<'a>,
    /// 예열·캐시 점검만: 실제 진행량이 1 MiB 늘 때마다 읽기를 멈추고 디스크 부하를 잼.
    disk: Option<&'a DiskMonitor>,
    last_observed_ms: u64,
    read_delay: DiskReadDelayWindow,
    /// 10초 관측 사이의 다른 프로그램 디스크 작업 감지: 표본 창, 다음 표본 시각, 지금까지 우리가 디스크 읽기로 센 바이트.
    foreign: ForeignLoadWindow,
    next_foreign_ms: u64,
    own_read_bytes: u64,
    /// 마지막으로 `disk_busy` 를 돌려준 사유 (로그 줄용)와, 다른 프로그램의 입출력 때문이면 그 판정에 쓴 측정값.
    busy_cause: Option<BusyCause>,
    busy_load: Option<ForeignRates>,
    /// 예열만: 예열 범위 목록에서 게임이 실행 중이 아닐 때만 예열하는 파일이 시작하는 파일 번호와 그 파일들의 정규화한 경로 (없으면 그런 파일이 없음).
    idle_from: Option<usize>,
    idle_paths: Vec<String>,
}

impl WalkCheck<'_> {
    /// `disk_busy` 로 멈춘다고 알리면서 사유를 남깁니다.
    fn busy(&mut self, cause: BusyCause) -> StopReason {
        self.busy_cause = Some(cause);
        StopReason::DiskBusy
    }

    fn signals_stop(&mut self, next_bundle_bytes: u64, include_memory: bool) -> Option<StopReason> {
        // 설정 파일(`config.json`)이 계획의 설정 표시와 달라졌으면 읽는 도중에도 멈춥니다.
        if config_stamp(self.data_dir) != Some(self.plan.config_stamp) {
            self.world.plan_dirty = true;
        }
        self.world.poll(self.plan, TOUCH_POLL_MS);
        self.world.drain_notices();
        self.world.watch_plan_stamp(self.plan_file, self.plan, self.game, PLAN_MAX_BYTES);
        let available = available_mib();
        let (w, game) = (&*self.world, self.game);
        let signals = Signals {
            service_stopping: self.stop.is_stopped(),
            sample: w.sample,
            game_active: w.tracker.game_active(),
            files_changed: w.changed.contains_key(game) || w.unwatched.contains(game),
            plan_changed: w.plan_dirty,
            memory_low: include_memory && available.is_some() && !may_prewarm(available, next_bundle_bytes, self.plan.available_floor_mib()),
            memory_unknown: include_memory && available.is_none(),
        };
        stop_reason(&signals)
    }
}

impl StopCheck for WalkCheck<'_> {
    fn should_stop(&mut self, _progress_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason> {
        if let Some(why) = self.signals_stop(next_bundle_bytes, true) {
            return Some(why);
        }

        let monitor = self.disk?;
        let now = self.world.now_ms();
        if !observe_due(now, self.last_observed_ms) {
            // 10초 관측 사이에도 100 ms 마다 디스크 성능 누계를 읽어(읽기를 멈추지 않음) 다른 프로그램의 읽기·쓰기를 알아챕니다.
            if now >= self.next_foreign_ms {
                self.next_foreign_ms = now + FOREIGN_SAMPLE_EVERY_MS;
                if let Some(rates) = monitor.foreign_detail(&mut self.foreign, now, self.own_read_bytes).filter(|rates| rates.total_per_s() >= FOREIGN_BUSY_BYTES_PER_SEC) {
                    self.busy_load = Some(rates);
                    return Some(self.busy(BusyCause::OtherIo));
                }
            }
            return None;
        }
        {
            let state = observe_disk(monitor, self.stop);
            self.last_observed_ms = self.world.now_ms();
            // 읽기를 멈춘 구간이 끼어 있으므로 다른 프로그램 감지 창을 새로 쌓습니다.
            self.foreign.clear();
            // 관측 대기 동안 게임이 실행됐거나 멈춤 신호가 왔을 수 있으므로 표본을 바로 다시 수집해서 확인합니다.
            self.world.last_poll_ms = 0;
            if let Some(why) = self.signals_stop(next_bundle_bytes, true) {
                return Some(why);
            }

            if state != DiskState::Idle {
                return Some(self.busy(if state == DiskState::Busy { BusyCause::Observation } else { BusyCause::ObservationFailed }));
            }
        }

        None
    }

    fn should_interrupt(&mut self, _progress_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason> {
        self.signals_stop(next_bundle_bytes, true)
    }

    /// 게임이 실행 중이 아닐 때만 예열하는 파일을 열기 직전: 프로세스 표본을 새로 수집해서 등록 게임이 없고 표본이 완전할 때만 엽니다 (500 ms 표본 직후에 실행된 게임과 겹치지 않게).
    /// 표본을 수집할 수 없으면 그 파일만 건너뛰고, 게임이 보이면 순회를 멈춥니다. 기존 범위의 파일은 지금처럼 표본을 새로 수집하지 않습니다.
    fn before_open(&mut self, file: usize) -> OpenGate {
        if !self.idle_from.is_some_and(|from| file >= from) {
            return OpenGate::Open;
        }
        if self.file_interrupted(file) {
            return OpenGate::Skip(SkipReason::FileChanged);
        }
        self.world.last_poll_ms = 0;
        let _ = self.world.poll(self.plan, 0);
        if self.world.sample != SampleState::Fresh {
            return OpenGate::Skip(SkipReason::ProcessSampleUnavailable);
        }
        if let Some(why) = self.signals_stop(GUARDED_READ_BYTES, true) {
            return OpenGate::Stop(why);
        }
        // 업데이트 프로세스 (런처) 는 보지 않습니다: 게임이 실행 중이 아닐 때의 단계는 업데이트 프로세스로 멈추지 않고 (런처는 예열이 가장 필요한 때에도 실행 중임),
        // 게임이 실행 중이 아닐 때만 예열하는 파일은 게임이 쓰는 파일이라 런처의 업데이트가 아니라 열린 핸들의 ID·길이·수정 시각·ChangeTime 대조와 변경 알림이 지킵니다.
        OpenGate::Open
    }

    /// 이 순회 중에 변경 알림이 온, 게임이 실행 중이 아닐 때만 예열하는 파일인가.
    fn file_interrupted(&mut self, file: usize) -> bool {
        let Some(from) = self.idle_from.filter(|&from| file >= from) else { return false };
        self.world.drain_notices();
        let Some(path) = self.idle_paths.get(file - from) else { return false };
        self.world.idle_changed.get(self.game).is_some_and(|changed| changed.contains(path))
    }

    fn on_read_progress(&mut self, read_bytes: u64) {
        self.spend.progress(read_bytes);
        self.own_read_bytes = read_bytes;
    }

    fn on_cache_read(&mut self, cache_hit: bool, _bytes: u64, elapsed_ms: f64) {
        self.read_delay.observe(cache_hit, elapsed_ms);
    }

    fn stop_for_read_delay(&mut self) -> Option<StopReason> {
        self.read_delay.disk_busy().then(|| self.busy(BusyCause::SlowRead))
    }
}

/// 다시 읽기 회차를 건너뛸 사유 (없으면 None): 메모리 부족 알림이 켜졌거나 알 수 없음, 커밋 여유가 `REREAD_COMMIT_HEADROOM_MIN_MIB` 아래이거나 알 수 없음,
/// 최근 `REREAD_PAGEFILE_WINDOW_MS` 동안 페이지 파일에 `REREAD_PAGEFILE_WRITE_MIN_BYTES` 이상 쓰임, 또는 창을 판정할 표본이 모자람.
fn reread_pressure_reason(low_memory_notice: Option<bool>, commit_headroom_mib: Option<u64>, pagefile_samples: &VecDeque<(u64, Option<u64>)>, now_ms: u64) -> Option<&'static str> {
    if low_memory_notice != Some(false) {
        return Some("low_memory_notice");
    }
    if commit_headroom_mib.map_or(true, |headroom| headroom < REREAD_COMMIT_HEADROOM_MIN_MIB) {
        return Some("commit_headroom_low");
    }
    match pagefile_write_window(pagefile_samples, now_ms) {
        PagefileWindow::Quiet => None,
        PagefileWindow::Written => Some("pagefile_write"),
        PagefileWindow::Unknown => Some("pagefile_sample_unavailable"),
    }
}

/// 최근 창의 페이지 파일 쓰기 판정.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PagefileWindow {
    /// 창에서 문턱 미만으로 쓰임.
    Quiet,
    /// 창에서 문턱 이상 쓰임.
    Written,
    /// 창을 판정할 수 없음: 기동한 지 창 길이가 안 됐거나 표본이 없음·낡음·조회 실패·누계 역행·표본 사이 간격이 큼.
    Unknown,
}

/// 창의 시작 시각의 누계는 그 앞뒤 표본 사이를 직선으로 이어 구합니다 (창 밖에서 쓰인 양을 넣지 않음).
fn pagefile_write_window(samples: &VecDeque<(u64, Option<u64>)>, now_ms: u64) -> PagefileWindow {
    if now_ms < REREAD_PAGEFILE_WINDOW_MS {
        return PagefileWindow::Unknown;
    }
    let Some((latest_at, latest_value)) = samples.back().copied() else { return PagefileWindow::Unknown };
    // 페이지 파일 값은 0.5초 표본기가 아니라 1초 엔진 단계마다 잽니다.
    let max_gap_ms = 2 * PROCESS_SAMPLE_MS;
    if latest_value.is_none() || now_ms.saturating_sub(latest_at) > max_gap_ms {
        return PagefileWindow::Unknown;
    }

    let cutoff = now_ms - REREAD_PAGEFILE_WINDOW_MS;
    let Some(before_index) = samples.iter().rposition(|(at, _)| *at <= cutoff) else { return PagefileWindow::Unknown };
    let (before_at, Some(before_value)) = samples[before_index] else { return PagefileWindow::Unknown };
    // 창 시작 직후의 표본(없으면 창 시작이 마지막 표본과 같거나 뒤): 직선 보간의 뒷점.
    let Some(&(after_at, Some(after_value))) = samples.get(before_index + 1) else { return PagefileWindow::Unknown };
    if after_at.saturating_sub(before_at) > max_gap_ms || after_value < before_value {
        return PagefileWindow::Unknown;
    }
    let span = (after_at - before_at).max(1);
    let at_cutoff = before_value + ((after_value - before_value) as u128 * (cutoff - before_at) as u128 / span as u128) as u64;

    let (mut previous, mut previous_at) = (after_value, after_at);
    for (at, value) in samples.iter().copied().skip(before_index + 2).filter(|(at, _)| *at <= now_ms) {
        if at.saturating_sub(previous_at) > max_gap_ms {
            return PagefileWindow::Unknown;
        }
        let Some(value) = value else { return PagefileWindow::Unknown };
        if value < previous {
            return PagefileWindow::Unknown;
        }
        previous = value;
        previous_at = at;
    }
    if previous - at_cutoff >= REREAD_PAGEFILE_WRITE_MIN_BYTES {
        PagefileWindow::Written
    } else {
        PagefileWindow::Quiet
    }
}

fn reread_candidates(play: &PlayState, set: &SetData) -> Vec<RereadCandidate> {
    reread_candidates_of(&play.reread, set)
}

/// 다시 읽을 후보 범위: 이번 실행에서 예열이 끝난 구간 가운데 제외하지 않은 것 (게임 중 캐시 유지와 게임이 실행 중이 아닐 때의 캐시 유지가 함께 씀).
fn reread_candidates_of(state: &RereadPlayState, set: &SetData) -> Vec<RereadCandidate> {
    let excluded_file_refs: HashSet<u64> = state.excluded_files.iter().filter_map(|i| set.files.get(*i).map(|f| f.file_ref)).collect();
    let mut blocked: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    let mut match_blocked: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    for range in &state.excluded_ranges {
        let Some(file_ref) = set.files.get(range.file).map(|file| file.file_ref) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        insert_interval(blocked.entry(file_ref).or_default(), range.offset, end);
        insert_interval(match_blocked.entry(file_ref).or_default(), range.offset, end);
    }
    let mut output = Vec::new();
    // 이전 플레이에서 되풀이해 읽힌 범위는 예열했는지와 무관하게 후보이고, 같은 바이트는 이 부분에만 둡니다 (아래 두 부분은 이 구간을 뺌).
    let repeat_ranges: &[Range] = if set.repeat.merged { &set.repeat.ranges } else { &[] };
    let mut repeat_blocked = blocked.clone();
    append_reread_candidates(&mut output, &mut repeat_blocked, set, repeat_ranges, CandidateCohort::Repeat, &excluded_file_refs, None);
    let mut first_load_blocked = blocked.clone();
    for candidate in &output {
        let Some(file) = set.files.get(candidate.range.file) else { continue };
        insert_interval(first_load_blocked.entry(file.file_ref).or_default(), candidate.range.offset, candidate.range.offset + candidate.range.length);
    }
    let prewarmed = Some(&state.prewarmed);
    append_reread_candidates(&mut output, &mut first_load_blocked, set, &set.ranges, CandidateCohort::FirstLoad, &excluded_file_refs, prewarmed);
    // 같은 바이트는 한 부분에만 둡니다: 경기 중 로딩 범위는 첫 로딩 범위가 이미 가진 구간을 뺍니다.
    for candidate in &output {
        let Some(file) = set.files.get(candidate.range.file) else { continue };
        insert_interval(match_blocked.entry(file.file_ref).or_default(), candidate.range.offset, candidate.range.offset + candidate.range.length);
    }
    append_reread_candidates(&mut output, &mut match_blocked, set, &set.match_ranges, CandidateCohort::Match, &excluded_file_refs, prewarmed);
    prioritize_resume_candidates(output, &state.resume_ranges, &set.files)
}

/// 회차가 읽을 파일들: 범위가 가리키는 파일 번호마다 한 번씩 (번호, 파일 정보).
fn round_files(set: &SetData, file_indices: impl Iterator<Item = usize>) -> Vec<(usize, crate::plan::SetFile)> {
    let mut indices: Vec<usize> = file_indices.collect();
    indices.sort_unstable();
    indices.dedup();
    indices.into_iter().filter_map(|index| set.files.get(index).cloned().map(|file| (index, file))).collect()
}

/// 경계 찾기에 맡길 입력: 읽을 파일들과 순번 오름차순의 후보 범위.
type SearchInputs = (Vec<(usize, crate::plan::SetFile)>, Vec<Range>);

/// 경계 찾기에 맡길 입력: 후보를 순번 오름차순으로 놓은 범위 목록과 그 파일들. 후보가 없으면 None.
fn boundary_search_inputs(seqs: &SeqMap, set: &SetData, candidates: &[RereadCandidate]) -> Option<SearchInputs> {
    let mut ordered: Vec<(u64, Range)> = candidates.iter().map(|candidate| (seqs.seq_at(candidate.range.file, candidate.range.offset), candidate.range)).collect();
    ordered.sort_by_key(|(seq, range)| (*seq, range.file, range.offset));
    if ordered.is_empty() {
        return None;
    }
    let files = round_files(set, ordered.iter().map(|(_, range)| range.file));
    Some((files, ordered.into_iter().map(|(_, range)| range).collect()))
}

fn append_reread_candidates(
    output: &mut Vec<RereadCandidate>,
    blocked: &mut HashMap<u64, BTreeMap<u64, u64>>,
    set: &SetData,
    ranges: &[Range],
    cohort: CandidateCohort,
    excluded_file_refs: &HashSet<u64>,
    prewarmed: Option<&HashMap<u64, BTreeMap<u64, u64>>>,
) {
    for range in ranges {
        let Some(file) = set.files.get(range.file).filter(|file| file.in_roots && !excluded_file_refs.contains(&file.file_ref)) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        let blocked_file = blocked.entry(file.file_ref).or_default();
        let pieces = unblocked_pieces(blocked_file, range.offset, end);
        insert_interval(blocked_file, range.offset, end);
        // 이번 실행에서 예열이 끝난 구간과 겹치는 부분만 후보로 둡니다.
        // 예열 여부를 보지 않는 부분 (되풀이 읽기 범위) 은 `prewarmed` 가 None 입니다.
        let pieces = pieces.into_iter().flat_map(|(start, end)| match prewarmed {
            Some(prewarmed) => overlap_with(prewarmed.get(&file.file_ref), start, end),
            None => vec![(start, end)],
        });
        for (start, end) in pieces.filter(|(start, end)| start < end) {
            let piece = Range { file: range.file, offset: start, length: end - start, grade: range.grade };
            output.push(RereadCandidate { range: piece, cohort, resume: false, late: false });
        }
    }
}

fn prioritize_resume_candidates(candidates: Vec<RereadCandidate>, resume_ranges: &[Range], files: &[crate::plan::SetFile]) -> Vec<RereadCandidate> {
    let mut resume_by_file: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    for range in resume_ranges {
        let Some(file_ref) = files.get(range.file).map(|file| file.file_ref) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        insert_interval(resume_by_file.entry(file_ref).or_default(), range.offset, end);
    }
    let mut output = Vec::new();
    for candidate in candidates {
        let Some(file_ref) = files.get(candidate.range.file).map(|file| file.file_ref) else { continue };
        let Some(end) = candidate.range.offset.checked_add(candidate.range.length) else { continue };
        let pieces = resume_by_file.get(&file_ref).map_or_else(|| vec![(candidate.range.offset, end, false)], |spans| resume_pieces(spans, candidate.range.offset, end));
        output.extend(pieces.into_iter().filter(|(start, end, _)| start < end).map(|(start, end, resume)| RereadCandidate {
            range: Range { file: candidate.range.file, offset: start, length: end - start, grade: candidate.range.grade },
            cohort: candidate.cohort,
            resume,
            late: false,
        }));
    }
    output
}

/// 예열 보고서에서 끝까지 읽은 범위를 파일 식별자별 구간으로 모읍니다: 열기에 실패해 건너뛴 파일과 범위 밖 파일은 뺍니다.
fn completed_intervals(set: &SetData, report: &GuardedReport) -> HashMap<u64, BTreeMap<u64, u64>> {
    let mut done: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    for range in &report.completed_ranges {
        let Some(file) = set.files.get(range.file).filter(|file| file.in_roots && !report.skipped.contains_key(&range.file)) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        insert_interval(done.entry(file.file_ref).or_default(), range.offset, end);
    }
    done
}

/// 한 바퀴 대상에서 처리한 구간(`done`)과 제외한 구간(`excluded`, 제외한 파일 포함)을 뺀, 이어 읽을 구간.
fn lap_pending(target: &[Range], done: &[Range], excluded: &[Range], excluded_files: &HashSet<usize>) -> Vec<Range> {
    let mut covered: HashMap<usize, BTreeMap<u64, u64>> = HashMap::new();
    for range in done.iter().chain(excluded) {
        if let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) {
            insert_interval(covered.entry(range.file).or_default(), range.offset, end);
        }
    }
    let mut remaining = Vec::new();
    for range in target.iter().filter(|range| !excluded_files.contains(&range.file)) {
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        let pieces = covered.get(&range.file).map_or_else(|| vec![(range.offset, end)], |spans| unblocked_pieces(spans, range.offset, end));
        remaining.extend(pieces.into_iter().filter(|(start, end)| start < end).map(|(start, end)| Range { offset: start, length: end - start, ..*range }));
    }
    remaining
}

/// 확인 기록으로 거른 게임 중 후보와 진단 값.
#[derive(Default)]
struct ConfirmedCandidates {
    candidates: Vec<RereadCandidate>,
    /// 확인 뒤 재사용량이 0 인 구간 / 0 보다 큰 구간 / 목록 크기 이상이라 가장 나중에 읽는 구간.
    zero: Intervals,
    positive: Intervals,
    late: Intervals,
    /// 확인 기록이 없어 후보에서 뺀 바이트.
    dropped_bytes: u64,
}

impl ConfirmedCandidates {
    /// 다시 읽을 후보: 확인 뒤 재사용 누계가 늘지 않은 구간은 밀려난 페이지가 없으므로 뺍니다 (되풀이 읽기 방지). 모두 빠지면 회차를 내지 않습니다.
    fn rereadable(&self) -> Vec<RereadCandidate> {
        self.candidates.iter().filter(|candidate| !self.zero.contains(candidate.range.file, candidate.range.offset)).copied().collect()
    }

    /// 고른 범위 가운데 (확인 뒤 재사용량 0, 0 보다 큼, 목록 크기 이상) 인 바이트.
    fn class_bytes(&self, ranges: &[Range]) -> (u64, u64, u64) {
        ranges.iter().fold((0, 0, 0), |(zero, positive, late), range| (zero + self.zero.overlap_bytes(range), positive + self.positive.overlap_bytes(range), late + self.late.overlap_bytes(range)))
    }
}

/// 캐시에 있다고 확인된 범위만 게임 중 유지의 후보로 남기고, 후보를 확인 기록의 경계에서 나눠 확인 뒤 재사용량(`now` 와 비교)으로 종류를 정합니다.
/// 지금의 메모리 목록(`now`)을 읽을 수 있으면 확인 기록이 있는 조각만 남깁니다. 읽을 수 없는 환경에서는 확인 기록 없이 순번이 있는 조각만 남기고 종류는 정하지 않습니다 (기존 표본·시간 판정).
fn confirmed_candidates(seqs: &SeqMap, candidates: Vec<RereadCandidate>, now: Option<Confirm>, repeated: &HashMap<(usize, u64), u32>) -> ConfirmedCandidates {
    let mut output = ConfirmedCandidates::default();
    for candidate in candidates {
        let range = candidate.range;
        for piece in seqs.pieces(range.file, range.offset, range.length) {
            let bytes = piece.end - piece.start;
            let unconfirmed = if now.is_some() { piece.confirm.is_none() } else { piece.seq == 0 };
            if unconfirmed {
                output.dropped_bytes = output.dropped_bytes.saturating_add(bytes);
                continue;
            }
            let reused = piece.confirm.and_then(|confirm| confirm.reused_since(now).map(|pages| (pages, confirm.standby_pages)));
            // 같은 범위에서 느린 완료가 되풀이되면 확인 뒤 재사용량 0 의 근거가 틀렸을 수 있으므로 기존 판정으로 돌아갑니다.
            let reused = reused.filter(|(pages, _)| *pages > 0 || repeated.get(&(range.file, piece.start)).map_or(true, |count| *count < REREAD_UNDECIDED_LIMIT));
            match reused {
                Some((0, _)) => output.zero.insert(range.file, piece.start, piece.end),
                Some(_) => output.positive.insert(range.file, piece.start, piece.end),
                None => {}
            }
            let late = reused.is_some_and(|(pages, standby)| pages > 0 && pages >= standby);
            if late {
                output.late.insert(range.file, piece.start, piece.end);
            }
            output.candidates.push(RereadCandidate { range: Range { offset: piece.start, length: bytes, ..range }, late, ..candidate });
        }
    }
    output
}

/// `[start, end)` 가운데 `spans` 와 겹치는 구간들 (`spans` 가 없으면 빈 목록).
fn overlap_with(spans: Option<&BTreeMap<u64, u64>>, start: u64, end: u64) -> Vec<(u64, u64)> {
    let Some(spans) = spans else { return Vec::new() };
    spans.range(..end).filter(|(_, &span_end)| span_end > start).map(|(&span_start, &span_end)| (span_start.max(start), span_end.min(end))).collect()
}

fn unblocked_pieces(spans: &BTreeMap<u64, u64>, start: u64, end: u64) -> Vec<(u64, u64)> {
    let mut pieces = Vec::new();
    let mut cursor = start;
    if let Some((_, &block_end)) = spans.range(..=start).next_back() {
        if block_end > cursor {
            cursor = block_end.min(end);
        }
    }
    for (&block_start, &block_end) in spans.range(start..end) {
        if block_end <= cursor {
            continue;
        }
        if cursor < block_start {
            pieces.push((cursor, block_start.min(end)));
        }
        cursor = cursor.max(block_end.min(end));
        if cursor >= end {
            break;
        }
    }
    if cursor < end {
        pieces.push((cursor, end));
    }
    pieces
}

fn resume_pieces(spans: &BTreeMap<u64, u64>, start: u64, end: u64) -> Vec<(u64, u64, bool)> {
    let mut pieces = Vec::new();
    let mut cursor = start;
    if let Some((_, &block_end)) = spans.range(..=start).next_back() {
        if block_end > cursor {
            let overlap_end = block_end.min(end);
            pieces.push((cursor, overlap_end, true));
            cursor = overlap_end;
        }
    }
    for (&block_start, &block_end) in spans.range(start..end) {
        if block_end <= cursor {
            continue;
        }
        if cursor < block_start {
            pieces.push((cursor, block_start.min(end), false));
        }
        let overlap_start = cursor.max(block_start);
        let overlap_end = block_end.min(end);
        if overlap_start < overlap_end {
            pieces.push((overlap_start, overlap_end, true));
            cursor = overlap_end;
        }
        if cursor >= end {
            break;
        }
    }
    if cursor < end {
        pieces.push((cursor, end, false));
    }
    pieces
}

fn insert_interval(spans: &mut BTreeMap<u64, u64>, start: u64, end: u64) {
    let mut merged_start = start;
    let mut merged_end = end;
    let previous = spans.range(..=start).next_back().map(|(&span_start, &span_end)| (span_start, span_end));
    if let Some((previous_start, previous_end)) = previous {
        if previous_end >= start {
            merged_start = previous_start;
            merged_end = merged_end.max(previous_end);
            spans.remove(&previous_start);
        }
    }
    loop {
        let starts: Vec<u64> = spans.range(merged_start..=merged_end).map(|(&span_start, _)| span_start).collect();
        if starts.is_empty() {
            break;
        }
        for span_start in starts {
            if let Some(span_end) = spans.remove(&span_start) {
                merged_end = merged_end.max(span_end);
            }
        }
    }
    spans.insert(merged_start, merged_end);
}

fn cohort_bytes(candidates: &[RereadCandidate]) -> [u64; 4] {
    let mut bytes = [0u64; 4];
    for candidate in candidates {
        let index = match candidate.cohort {
            CandidateCohort::FirstLoad => 0,
            CandidateCohort::Released => 1,
            CandidateCohort::Match => 2,
            CandidateCohort::Repeat => 3,
        };
        bytes[index] = bytes[index].saturating_add(candidate.range.length);
    }
    bytes
}

fn selected_cohort_bytes(candidates: &[RereadCandidate], selected: &[Range]) -> [u64; 4] {
    let cohort_by_range: HashMap<(usize, u64, u8), CandidateCohort> =
        candidates.iter().map(|candidate| ((candidate.range.file, candidate.range.offset, candidate.range.grade), candidate.cohort)).collect();
    let mut bytes = [0u64; 4];
    for range in selected {
        let Some(cohort) = cohort_by_range.get(&(range.file, range.offset, range.grade)) else {
            continue;
        };
        let index = match cohort {
            CandidateCohort::FirstLoad => 0,
            CandidateCohort::Released => 1,
            CandidateCohort::Match => 2,
            CandidateCohort::Repeat => 3,
        };
        bytes[index] = bytes[index].saturating_add(range.length);
    }
    bytes
}

fn bill_reread_requests(play: &mut PlayState, ledger: &mut Ledger) -> bool {
    bill_ticket_requests(&mut play.reread, ledger, ReadKind::InPlay)
}

/// 진행 중이거나 막 끝난 회차의 디스크 요청 바이트 가운데 아직 청구하지 않은 만큼을 `kind` 로 하루 예산에 청구합니다 (게임 중은 `InPlay`, 게임이 실행 중이 아닐 때는 `Background`).
fn bill_ticket_requests(state: &mut RereadPlayState, ledger: &mut Ledger, kind: ReadKind) -> bool {
    let Some(ticket) = state.ticket.as_ref() else { return false };
    // 하루 예산에는 디스크로 간 것으로 분류한 요청만 청구합니다 (캐시에서 끝난 요청은 청구하지 않음).
    let on_disk = ticket.disk_bytes.load(std::sync::atomic::Ordering::Acquire);
    let previously_billed = ticket.billed_bytes.swap(on_disk, std::sync::atomic::Ordering::AcqRel);
    let delta = on_disk.saturating_sub(previously_billed);
    if delta == 0 {
        return false;
    }
    ledger.add_read_to(&state.disks, delta, kind);
    true
}

/// 플레이 끝 로그 줄에 붙이는 다시 읽기 요약: 켜져 있던 시간, 회차 수, 캐시에서 끝난 양, 디스크로 간 요청 양, 건너뛴 사유별 횟수.
fn reread_summary(state: &RereadPlayState) -> String {
    let active = state.active_seconds.or_else(|| state.started_at.map(|at| at.elapsed().as_secs_f64())).unwrap_or(0.0);
    let skipped = if state.skipped_reasons.is_empty() { "none".to_string() } else { state.skipped_reasons.iter().map(|(reason, n)| format!("{reason}={n}")).collect::<Vec<_>>().join(",") };
    let decisions = if state.decisions.is_empty() { "none".to_string() } else { state.decisions.iter().map(|(name, n)| format!("{name}={n}")).collect::<Vec<_>>().join(",") };
    format!(
        "active {active:.0} s, {} rounds, cache {} MiB, disk {} KiB, undecided {}, rechecked {}/{}, paused {}x resumed {}x, boundary searches {}x excluded {} MiB, miss time charged {} ms, budget waits {}x, unconfirmed dropped {} MiB, zero-reuse targets {} MiB, reused targets {} MiB, late targets {} MiB, zero-reuse skips {}x ({} ms), lap guard ends {}x, resumed rounds {}, repeated-read ranges kept {} MiB of {} MiB candidates, cache checks {} rounds/{} ranges returned {} MiB (disk {} KiB), skipped {skipped}, decisions {decisions}",
        state.rounds,
        state.cache_hit_bytes >> 20,
        state.miss_request_bytes >> 10,
        state.undecided_samples,
        state.rechecks_survived,
        state.rechecks,
        state.pause_count,
        state.resume_count,
        state.search_count,
        state.search_excluded_bytes >> 20,
        state.time_charged_ms,
        state.time_waits,
        state.unconfirmed_dropped_bytes >> 20,
        state.target_zero_bytes >> 20,
        state.target_reused_bytes >> 20,
        state.target_late_bytes >> 20,
        state.zero_reuse_skips,
        state.zero_reuse_charged_ms,
        state.lap_guard_ends,
        state.resume_rounds,
        state.repeat.kept_bytes >> 20,
        state.repeat.candidate_bytes >> 20,
        state.repeat.rounds,
        state.repeat.ranges,
        state.repeat.returned_bytes >> 20,
        state.repeat.disk_bytes >> 10
    )
}

fn sync_reread_record(play: &mut PlayState) {
    if !play.reread.started {
        return;
    }
    let record = &mut play.record;
    record.reread_started = Some(true);
    record.reread_stop_reason = play.reread.stop_reason.clone();
    record.reread_standby_pages_last = play.reread.last_sample.map(|sample| sample.standby_pages);
    record.reread_repurposed_pages_last = play.reread.last_sample.map(|sample| sample.repurposed_pages);
    record.reread_candidate_r4a1_bytes = Some(play.reread.candidate_r4a1_bytes);
    record.reread_candidate_r4a2_bytes = Some(play.reread.candidate_r4a2_bytes);
    record.reread_candidate_r4c_bytes = Some(play.reread.candidate_r4c_bytes);
    record.reread_kept_r4a1_bytes = Some(play.reread.kept_r4a1_bytes);
    record.reread_kept_r4a2_bytes = Some(play.reread.kept_r4a2_bytes);
    record.reread_kept_r4c_bytes = Some(play.reread.kept_r4c_bytes);
    record.reread_selected_r4a1_bytes = Some(play.reread.kept_r4a1_bytes);
    record.reread_selected_r4a2_bytes = Some(play.reread.kept_r4a2_bytes);
    record.reread_selected_r4c_bytes = Some(play.reread.kept_r4c_bytes);
    record.reread_cache_hit_bytes = Some(play.reread.cache_hit_bytes);
    record.reread_s0_bytes_last = Some(play.reread.s0_bytes_last);
    record.reread_reused_bytes_last = Some(play.reread.reused_bytes_last);
    record.reread_trimmed_bytes = Some(play.reread.trimmed_bytes);
    record.reread_rounds = Some(play.reread.rounds);
    record.reread_round_elapsed_ms = Some(play.reread.round_elapsed_ms);
    record.reread_thread_cpu_ms = Some(play.reread.thread_cpu_ms);
    record.reread_oplock_rejected = Some(play.reread.oplock_rejected);
    record.reread_oplock_broken = Some(play.reread.oplock_broken);
    record.reread_open_errors = Some(play.reread.open_errors);
    record.reread_open_failures = Some(play.reread.open_failures);
    record.reread_misses = Some(play.reread.misses);
    record.reread_unconfirmed_requests = Some(play.reread.unconfirmed);
    record.reread_undecided_samples = Some(play.reread.undecided_samples);
    record.reread_rechecks = Some(play.reread.rechecks);
    record.reread_rechecks_survived = Some(play.reread.rechecks_survived);
    record.reread_miss_request_bytes = Some(play.reread.miss_request_bytes);
    record.reread_pause_count = Some(play.reread.pause_count);
    record.reread_resume_count = Some(play.reread.resume_count);
    record.reread_last_pause_reason = play.reread.last_pause_reason.clone();
    record.reread_paused_seconds = Some(play.reread.paused_total_ms as f64 / 1000.0);
    record.reread_search_count = Some(play.reread.search_count);
    record.reread_search_excluded_bytes = Some(play.reread.search_excluded_bytes);
    record.reread_search_disk_bytes = Some(play.reread.search_disk_bytes);
    record.reread_miss_time_charged_ms = Some(play.reread.time_charged_ms);
    record.reread_miss_time_waits = Some(play.reread.time_waits);
    record.reread_unconfirmed_dropped_bytes = Some(play.reread.unconfirmed_dropped_bytes);
    record.reread_target_zero_reuse_bytes = Some(play.reread.target_zero_bytes);
    record.reread_target_reused_bytes = Some(play.reread.target_reused_bytes);
    record.reread_target_late_bytes = Some(play.reread.target_late_bytes);
    record.reread_zero_reuse_skips = Some(play.reread.zero_reuse_skips);
    record.reread_zero_reuse_charged_ms = Some(play.reread.zero_reuse_charged_ms);
    record.reread_lap_guard_ends = Some(play.reread.lap_guard_ends);
    record.reread_resume_rounds = Some(play.reread.resume_rounds);
    record.reread_candidate_repeat_bytes = Some(play.reread.repeat.candidate_bytes);
    record.reread_kept_repeat_bytes = Some(play.reread.repeat.kept_bytes);
    record.reread_repeat_check_rounds = Some(play.reread.repeat.rounds);
    record.reread_repeat_check_ranges = Some(play.reread.repeat.ranges);
    record.reread_repeat_returned_bytes = Some(play.reread.repeat.returned_bytes);
    let in_flight = play.reread.ticket.as_ref().map_or(0, |ticket| ticket.requested_bytes.load(std::sync::atomic::Ordering::Acquire));
    record.reread_requested_bytes = Some(play.reread.requested_done.saturating_add(in_flight));
    record.reread_active_seconds = play.reread.active_seconds.or_else(|| play.reread.started_at.map(|at| at.elapsed().as_secs_f64()));
    record.reread_skipped_reasons = play.reread.skipped_reasons.clone();
    record.reread_decisions = play.reread.decisions.clone();
    record.reread_no_range_candidates_last = play.reread.no_range_candidates_last;
}

/// 하루 읽기 상한으로 멈춘 다시 읽기의 사유를 실제로 걸린 상한으로 바꿉니다. 게임 중 다시 읽기는 디스크 전체 상한에만 청구하므로 `read_budget_exhausted`
/// (예열과 같은 문자열)입니다. 정산이 끝난 뒤에 부르므로 장부의 남은 양이 멈춘 때의 값입니다. 다른 사유는 그대로 돌려줍니다.
fn reread_stop_reason(ledger: &Ledger, disks: &[String], reason: &'static str) -> &'static str {
    if reason == REREAD_DAILY_BUDGET_REASON {
        ledger.read_room_and_stop(disks, ReadKind::InPlay).1.label()
    } else {
        reason
    }
}

/// 회차(또는 경계 찾기) 결과를 받았을 때 `reread_rounds.jsonl` 에 남길 한 줄. 발행할 때 적어 둔 입력이 없으면 None.
/// 대기 목록의 우선순위별 페이지 수와 재사용 누계는 기록만 하고 판정에는 쓰지 않습니다 (조회에 실패하면 비움).
fn round_log_line(game: &str, play_started_filetime: u64, state: &mut RereadPlayState, outcome: &RereadOutcome, lists: Option<crate::os::memory::MemoryLists>) -> Option<RereadRoundLine> {
    let issue = state.round_issue.take()?;
    Some(RereadRoundLine {
        game: game.to_string(),
        t_s: filetime_now().saturating_sub(play_started_filetime) as f64 / 10_000_000.0,
        kind: issue.kind,
        trigger: issue.trigger,
        standby_bytes: issue.standby_bytes,
        reused_bytes: issue.reused_bytes,
        ranges: issue.ranges,
        range_bytes: issue.range_bytes,
        cache_hit_bytes: outcome.cache_hits,
        unconfirmed_samples: outcome.unconfirmed_samples,
        unconfirmed_bodies: outcome.unconfirmed_bodies,
        undecided: outcome.undecided_samples,
        charged_ms: outcome.charged_ms,
        budget_left_ms: state.miss_time.available_ms(),
        completion_sync_ms: outcome.completion_buckets[0],
        completion_pending_ms: outcome.completion_buckets[1],
        thread_cpu_ms: outcome.thread_cpu_ms,
        elapsed_ms: outcome.elapsed_ms,
        stopped: outcome.stopped_reason.map(str::to_string),
        search_steps: outcome.search_steps,
        search_excluded_bytes: outcome.search_excluded.iter().map(|range| range.length).sum(),
        excluded_ranges: state.excluded_ranges.len() as u64,
        surge_continued: outcome.surge_continued,
        unconfirmed_dropped_bytes: issue.dropped_bytes,
        target_zero_reuse_bytes: issue.zero_bytes,
        target_reused_bytes: issue.reused_bytes_by_range,
        target_late_bytes: issue.late_bytes,
        zero_reuse_skips: outcome.zero_reuse_skips,
        zero_reuse_charged_ms: outcome.zero_reuse_charged_ms,
        lap_target_bytes: state.lap_total_bytes,
        lap_processed_bytes: state.lap_processed_bytes,
        lap_guard_ends: state.lap_guard_ends,
        kept_repeat_bytes: issue.kept_repeat_bytes,
        kept_repeat_total_bytes: state.repeat.kept_bytes,
        standby_pages_by_priority: lists.map(|lists| lists.standby_pages),
        repurposed_pages_by_priority: lists.map(|lists| lists.repurposed_pages),
    })
}

/// 경계 찾기 결과를 정산할 때 남기는 로그 한 줄(단계 수, 제외한 범위 수와 MiB). 경계 찾기 결과가 아니면 None.
fn search_log_line(game: &str, outcome: &RereadOutcome) -> Option<String> {
    let excluded_bytes: u64 = outcome.search_excluded.iter().map(|range| range.length).sum();
    outcome.searched.then(|| format!("{game}: R4 boundary search: {} steps, excluded {} ranges / {} MiB", outcome.search_steps, outcome.search_excluded.len(), excluded_bytes >> 20))
}

fn absorb_reread_outcome(play: &mut PlayState, outcome: &RereadOutcome, now_ms: u64) -> OutcomeVerdict {
    let state = &mut play.reread;
    if outcome.time_budgeted && state.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation) {
        // 미스 시간 한도: 요청마다 한 번 청구한 시간을 한도에서 빼고, 초과분은 음수로 남겨 다음 회차까지의 대기에 반영합니다.
        state.miss_time.refill(now_ms);
        state.miss_time.charge(outcome.charged_ms);
        state.time_charged_ms = state.time_charged_ms.saturating_add(outcome.charged_ms);
    }
    let verdict = absorb_outcome_into(&mut play.reread, outcome, now_ms);
    let state = &mut play.reread;
    if outcome.time_budgeted {
        if outcome.cache_hits >= REREAD_STARVED_HIT_BYTES {
            // 순서와 관계없이 1 MiB 이상을 캐시에서 읽은 회차가 나오면 부족 횟수를 처음부터 다시 셉니다.
            state.starved_resumes = 0;
        } else if state.round_after_resume && state.last_pause_reason.as_deref() == Some("miss_time_budget") && state.miss_time.exhausted() {
            // 미스 시간 한도 대기에서 재개한 첫 회차가 거의 읽지 못하고 한도를 다시 다 썼습니다 (다른 사유로 일시 중지했다 돌아온 회차는 세지 않음).
            state.starved_resumes = state.starved_resumes.saturating_add(1);
        }
        if state.round_after_resume {
            state.resume_rounds = state.resume_rounds.saturating_add(1);
        }
    }
    state.round_after_resume = false;
    sync_reread_record(play);
    verdict
}

/// 회차 결과를 상태에 반영하고 다음 상태를 판정합니다 (게임 중 캐시 유지와 게임이 실행 중이 아닐 때의 캐시 유지가 함께 씀).
fn absorb_outcome_into(state: &mut RereadPlayState, outcome: &RereadOutcome, now_ms: u64) -> OutcomeVerdict {
    if !state.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation) {
        return OutcomeVerdict::Continue;
    }
    state.ticket = None;
    let is_repeat_check = state.repeat.in_flight_generation == Some(outcome.generation);
    state.repeat.in_flight_generation = None;
    state.previous = None;
    state.requested_done = state.requested_done.saturating_add(outcome.requested_bytes);
    state.round_elapsed_ms = state.round_elapsed_ms.saturating_add(outcome.elapsed_ms);
    state.thread_cpu_ms = state.thread_cpu_ms.saturating_add(outcome.thread_cpu_ms);
    state.oplock_rejected = state.oplock_rejected.saturating_add(outcome.oplock_rejected);
    state.oplock_broken = state.oplock_broken.saturating_add(outcome.oplock_broken);
    state.open_errors = state.open_errors.saturating_add(outcome.open_errors);
    state.open_failures = state.open_failures.saturating_add(outcome.open_failures);
    state.misses = state.misses.saturating_add(outcome.misses);
    state.unconfirmed = state.unconfirmed.saturating_add(outcome.unconfirmed_requests);
    state.undecided_samples = state.undecided_samples.saturating_add(outcome.undecided_samples);
    state.rechecks = state.rechecks.saturating_add(outcome.rechecks);
    state.rechecks_survived = state.rechecks_survived.saturating_add(outcome.rechecks_survived);
    for key in &outcome.confirmed_ranges {
        state.undecided_streak.remove(key);
        state.zero_reuse_streak.remove(key);
    }
    for range in &outcome.zero_reuse_ranges {
        *state.zero_reuse_streak.entry((range.file, range.offset)).or_default() += 1;
    }
    for range in &outcome.undecided_ranges {
        let range = &if is_repeat_check { state.repeat.original_of(range) } else { *range };
        let streak = state.undecided_streak.entry((range.file, range.offset)).or_default();
        *streak += 1;
        if *streak >= REREAD_UNDECIDED_LIMIT {
            state.excluded_ranges.push(*range);
        }
    }
    state.cache_hit_bytes = state.cache_hit_bytes.saturating_add(outcome.cache_hits);
    state.miss_request_bytes = state.miss_request_bytes.saturating_add(outcome.miss_bytes);
    if outcome.miss_bytes > 0 && !outcome.time_budgeted {
        // 최근 600초 합계는 게임이 실행 중이 아닐 때의 유지만 씁니다 (게임 중은 미스 시간 한도).
        state.miss_window.push_back((now_ms, outcome.miss_bytes));
    }
    // 적중으로 읽힌 범위는 새 순번과 확인 기록을 받고, 캐시에 없다고 판정된 범위는 확인 기록이 지워집니다 (순번은 그대로).
    let confirm = pick_confirm(state.round_start_lists.take(), state.round_end_lists.take());
    for range in &outcome.hit_ranges {
        state.seqs.assign_keeping_confirm(range.file, range.offset, range.length, confirm);
        // 캐시에 올라왔다고 확인된 범위는 제외 목록에서 빼 후보로 돌립니다 (시작 때 캐시에 없어 제외됐던 범위도 나중에 게임이 읽어 올라오면 돌아옴).
        repeat_keep::forget_hit(&mut state.excluded_ranges, range);
        if is_repeat_check {
            state.repeat.returned_bytes = state.repeat.returned_bytes.saturating_add(range.length);
        }
    }
    for range in outcome.excluded_ranges.iter().chain(&outcome.search_excluded) {
        state.seqs.clear_confirm(range.file, range.offset, range.length);
    }
    state.zero_reuse_skips = state.zero_reuse_skips.saturating_add(outcome.zero_reuse_skips);
    state.zero_reuse_charged_ms = state.zero_reuse_charged_ms.saturating_add(outcome.zero_reuse_charged_ms);
    if outcome.searched {
        state.search_count = state.search_count.saturating_add(1);
        state.search_excluded_bytes = state.search_excluded_bytes.saturating_add(outcome.search_excluded.iter().map(|range| range.length).sum());
        state.search_disk_bytes = state.search_disk_bytes.saturating_add(outcome.miss_bytes);
        state.excluded_ranges.extend(outcome.search_excluded.iter().copied());
    }
    state.excluded_files.extend(outcome.excluded_files.iter().copied());
    if is_repeat_check {
        // 확인 회차의 미스는 표본 위치를 옮긴 범위가 아니라 원래 범위로 제외 목록에 돌려, 확인 횟수가 이어지고 같은 범위가 중복되지 않게 합니다.
        for missed in &outcome.excluded_ranges {
            let original = state.repeat.original_of(missed);
            if !state.excluded_ranges.contains(&original) {
                state.excluded_ranges.push(original);
            }
        }
        state.repeat.settle(outcome.miss_bytes);
    } else {
        state.excluded_ranges.extend(outcome.excluded_ranges.iter().copied());
    }
    if is_repeat_check {
        // 확인 회차의 범위는 한 바퀴의 대상이 아니므로 이어 읽을 구간 계산에 넣지 않습니다.
    } else if state.lap_active() {
        state.settle_lap(outcome);
    } else {
        state.resume_ranges.extend(outcome.resume_ranges.iter().copied());
    }
    state.round_free = false;

    let verdict = judge_outcome(outcome);
    // 캐시 적중이 있고 일시 중지 사유 없이 끝난 회차가 나오면 다음 일시 중지의 대기 시간을 60초로 되돌립니다.
    if verdict == OutcomeVerdict::Continue && outcome.cache_hits > 0 {
        state.consecutive_pauses = 0;
    }
    verdict
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("astercache_resident_engine_{}_{}", tag, std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        dir
    }

    #[test]
    fn r2_the_read_budget_is_saved_every_64_mib_during_a_walk_and_settled_at_its_end() {
        let dir = temp_dir("spend");
        let store = Store::open(&dir).unwrap();
        let mut ledger = Ledger::default();
        let disks = ["g".to_string()];
        let mut spend = Spend { ledger: &mut ledger, store: &store, game: "test", disks: &disks, kind: ReadKind::Background, accounted: 0, saved: 0, save_failed: false };
        spend.progress(10 * MIB);
        assert!(!store.load_ledger().disks.contains_key("g"), "64 MiB 에 못 미치면 아직 저장하지 않음");
        spend.progress(70 * MIB);
        assert_eq!(store.load_ledger().disks["g"].read_bytes_today, 70 * MIB);
        spend.progress(80 * MIB);
        assert_eq!(store.load_ledger().disks["g"].read_bytes_today, 70 * MIB);
        spend.settle(90 * MIB);
        assert_eq!(store.load_ledger().disks["g"].read_bytes_today, 90 * MIB);
        assert!(!spend.save_failed);
        assert_eq!(ledger.disks["g"].read_bytes_today, 90 * MIB); // 단계 안 누계가 줄거나 두 번 더해지지 않음
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 1초마다 잰 페이지 파일 누계 표본: (시각 ms, 그 시각까지 쓰인 바이트).
    fn pagefile_series(points: &[(u64, u64)]) -> VecDeque<(u64, Option<u64>)> {
        points.iter().map(|&(at, bytes)| (at, Some(bytes))).collect()
    }

    #[test]
    fn r4_pagefile_window_needs_16_mib_written_in_the_last_5_seconds() {
        // 1초 간격 표본, 지금은 7초: 창은 2초부터 7초까지
        let at = |written_by_now: u64| pagefile_series(&[(1000, 0), (2000, 100 * MIB), (3000, 100 * MIB), (4000, 100 * MIB), (5000, 100 * MIB), (6000, 100 * MIB), (7000, 100 * MIB + written_by_now)]);
        assert_eq!(pagefile_write_window(&at(0), 7000), PagefileWindow::Quiet, "창 앞의 큰 쓰기는 세지 않음");
        assert_eq!(pagefile_write_window(&at(16 * MIB - 1), 7000), PagefileWindow::Quiet, "문턱보다 1바이트 적음");
        assert_eq!(pagefile_write_window(&at(16 * MIB), 7000), PagefileWindow::Written, "문턱과 같으면 건너뜀");

        // 창 시작이 표본 사이에 있으면 앞뒤 표본을 직선으로 이어 창 시작의 값을 구함: 창 밖에서 쓰인 양을 넣지 않음
        let jump = pagefile_series(&[(2000, 0), (3000, 20 * MIB), (4000, 20 * MIB), (5000, 20 * MIB), (6000, 20 * MIB), (7000, 20 * MIB)]);
        assert_eq!(pagefile_write_window(&jump, 7200), PagefileWindow::Written, "창 시작 2.2초의 값은 4 MiB: 16 MiB 가 창 안에서 쓰임");
        assert_eq!(pagefile_write_window(&jump, 7500), PagefileWindow::Quiet, "창 시작 2.5초의 값은 10 MiB: 창 안에서 쓰인 양은 10 MiB");
    }

    #[test]
    fn r4_pagefile_window_is_unknown_when_it_cannot_be_judged() {
        let quiet = pagefile_series(&(0..=6).map(|second| (1000 + second * 1000, 7 * MIB)).collect::<Vec<_>>());
        assert_eq!(pagefile_write_window(&quiet, 7000), PagefileWindow::Quiet);

        let mut failed = quiet.clone();
        failed[3] = (4000, None);
        assert_eq!(pagefile_write_window(&failed, 7000), PagefileWindow::Unknown, "조회 실패가 창 안에 있음");
        assert_eq!(pagefile_write_window(&pagefile_series(&[(0, 0), (1000, 0), (2000, 0), (3000, 0)]), 3000), PagefileWindow::Unknown, "기동한 지 5초가 안 됨");
        assert_eq!(pagefile_write_window(&pagefile_series(&[(3000, 0), (4000, 0), (5000, 0), (6000, 0)]), 6000), PagefileWindow::Unknown, "창 시작 앞의 표본이 없음");
        assert_eq!(pagefile_write_window(&quiet, 15_000), PagefileWindow::Unknown, "낡은 표본");
        assert_eq!(pagefile_write_window(&VecDeque::new(), 7000), PagefileWindow::Unknown);
        let reset = pagefile_series(&[(1000, 9 * MIB), (2000, 9 * MIB), (3000, 9 * MIB), (4000, 9 * MIB), (5000, 9 * MIB), (6000, 9 * MIB), (7000, MIB)]);
        assert_eq!(pagefile_write_window(&reset, 7000), PagefileWindow::Unknown, "누계가 줄면 모름");

        let normal_engine_ticks = pagefile_series(&(0..=6).map(|second| (1000 + second * 1020, 0)).collect::<Vec<_>>());
        assert_eq!(pagefile_write_window(&normal_engine_ticks, 7120), PagefileWindow::Quiet, "1초 엔진 걸음에 처리 시간이 더해져도 완전한 표본 창으로 인정");
    }

    #[test]
    fn r4_pressure_reason_names_the_cause_and_skips_below_512_mib_of_commit_headroom() {
        let quiet = pagefile_series(&(0..=6).map(|second| (1000 + second * 1000, 0)).collect::<Vec<_>>());
        let wrote = pagefile_series(&[(1000, 0), (2000, 0), (3000, 0), (4000, 0), (5000, 0), (6000, 0), (7000, 20 * MIB)]);
        assert_eq!(reread_pressure_reason(Some(false), Some(9000), &quiet, 7000), None, "커밋 여유 3 GiB 미만이어도 512 MiB 이상이면 건너뛰지 않음");
        assert_eq!(reread_pressure_reason(Some(false), Some(1024), &quiet, 7000), None);
        assert_eq!(reread_pressure_reason(Some(false), Some(REREAD_COMMIT_HEADROOM_MIN_MIB - 1), &quiet, 7000), Some("commit_headroom_low"));
        assert_eq!(reread_pressure_reason(Some(false), None, &quiet, 7000), Some("commit_headroom_low"), "조회 실패는 건너뜀");
        assert_eq!(reread_pressure_reason(Some(false), Some(9000), &wrote, 7000), Some("pagefile_write"));
        assert_eq!(reread_pressure_reason(Some(false), Some(9000), &quiet, 3000), Some("pagefile_sample_unavailable"), "표본 부족은 쓰기와 구분");
        assert_eq!(reread_pressure_reason(Some(true), Some(9000), &quiet, 7000), Some("low_memory_notice"));
        assert_eq!(reread_pressure_reason(None, Some(9000), &quiet, 7000), Some("low_memory_notice"), "알림 상태를 모르면 건너뜀");
    }

    #[test]
    fn r4_candidates_cover_first_load_ranges_exclude_misses_and_deduplicate_match_ranges() {
        let files = vec![
            crate::plan::SetFile { path: "a".into(), file_ref: 10, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
            crate::plan::SetFile { path: "b".into(), file_ref: 11, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: true, change_time: None },
            crate::plan::SetFile { path: "c".into(), file_ref: 12, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
        ];
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 8 * MIB,
            bytes: 6 * MIB,
            files,
            ranges: vec![Range { file: 0, offset: 0, length: 3 * MIB, grade: 4 }, Range { file: 1, offset: 0, length: 2 * MIB, grade: 2 }],
            match_ranges: vec![Range { file: 0, offset: MIB, length: 2 * MIB, grade: 7 }, Range { file: 2, offset: 0, length: MIB, grade: 5 }],
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        allow_all(&mut play, &set);
        play.reread.excluded_ranges.push(Range { file: 0, offset: 0, length: MIB / 2, grade: 4 });

        let candidates = reread_candidates(&play, &set);
        assert_eq!(cohort_bytes(&candidates), [9 * MIB / 2, 0, MIB, 0], "파일 b 의 첫 로딩 범위 2 MiB 도 후보");
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::FirstLoad && candidate.range.offset == MIB / 2));
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::FirstLoad && candidate.range.file == 1 && candidate.range.length == 2 * MIB));
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::Match && candidate.range.file == 2));
        assert!(!candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::Match && candidate.range.file == 0), "ranges 가 match_ranges 와 겹치는 바이트를 소유");
    }

    fn repeat_test_set(repeat: Vec<Range>) -> SetData {
        let files = vec![
            crate::plan::SetFile { path: "a".into(), file_ref: 10, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
            crate::plan::SetFile { path: "r".into(), file_ref: 10, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
        ];
        SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 8 * MIB,
            bytes: 4 * MIB,
            files,
            ranges: vec![Range { file: 0, offset: 0, length: 4 * MIB, grade: 4 }],
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: crate::plan::RepeatOnly { files: Vec::new(), ranges: repeat, problem: None, merged: true },
            fingerprint: 0,
        }
    }

    #[test]
    fn repeated_read_ranges_are_candidates_without_prewarm_first_in_order_and_own_the_overlapping_bytes() {
        // 같은 파일 ID (10) 가 파일 표에 두 번 있어도 (되풀이 읽기 항목의 자기 표) 겹침은 파일 ID 로 가려짐
        let set = repeat_test_set(vec![Range { file: 1, offset: 2 * MIB, length: 4 * MIB, grade: 6 }, Range { file: 1, offset: 10 * MIB, length: MIB, grade: 2 }]);
        let mut play = bare_play("g");
        allow_all(&mut play, &set);
        let candidates = reread_candidates(&play, &set);
        assert_eq!(cohort_bytes(&candidates), [2 * MIB, 0, 0, 5 * MIB], "되풀이 범위 5 MiB, 첫 로딩은 겹친 2 MiB 를 내줌");
        // 예열한 적 없는 (예열 기록이 비어 있는) 플레이도 되풀이 범위는 후보
        let mut cold = bare_play("g");
        let from_cold = reread_candidates(&cold, &set);
        assert_eq!(cohort_bytes(&from_cold), [0, 0, 0, 5 * MIB], "예열 여부와 무관");
        cold.reread.excluded_ranges.push(Range { file: 1, offset: 10 * MIB, length: MIB, grade: 2 });
        assert_eq!(cohort_bytes(&reread_candidates(&cold, &set)), [0, 0, 0, 4 * MIB], "제외된 되풀이 범위는 후보에서 빠짐");
        let mut unmerged = set.clone();
        unmerged.repeat.merged = false;
        assert_eq!(cohort_bytes(&reread_candidates(&bare_play("g"), &unmerged)), [0, 0, 0, 0], "이은 복사본이 아니면 쓰지 않음");
        let order = crate::reread_rules::choose_ranges(&candidates, 64 * MIB, false, 64 * MIB, 8);
        assert_eq!(order[0].file, 1, "되풀이 범위가 첫 로딩보다 먼저");
        assert_eq!(order.iter().map(|range| range.length).sum::<u64>(), 7 * MIB);
    }

    /// 확인 회차 하나를 제외 목록 갱신까지 거쳐 돌립니다: 선택한 범위가 모두 캐시 미스라고 보고합니다. 고른 범위들을 돌려줍니다.
    fn run_missing_check(play: &mut PlayState, set: &SetData, generation: u64, now_ms: u64) -> Vec<Range> {
        let excluded = play.reread.excluded_ranges.clone();
        let seqs = std::mem::take(&mut play.reread.seqs);
        let probes = play.reread.repeat.select(set, &seqs, &excluded, &HashSet::new(), now_ms);
        play.reread.seqs = seqs;
        play.reread.ticket = Some(RereadTicket { generation, requested_bytes: Default::default(), disk_bytes: Default::default(), billed_bytes: Default::default() });
        play.reread.repeat.in_flight_generation = Some(generation);
        let outcome = RereadOutcome { generation, excluded_ranges: probes.clone(), miss_bytes: 4096 * probes.len() as u64, ..RereadOutcome::default() };
        absorb_outcome_into(&mut play.reread, &outcome, now_ms);
        probes
    }

    #[test]
    fn a_range_that_keeps_missing_is_checked_at_most_three_times_at_new_pages_and_stays_one_excluded_entry() {
        let set = repeat_test_set(Vec::new());
        let mut play = bare_play("g");
        let original = Range { file: 0, offset: 0, length: MIB, grade: 4 };
        play.reread.excluded_ranges.push(original);
        let mut starts = Vec::new();
        for turn in 0..6 {
            let probes = run_missing_check(&mut play, &set, 10 + turn, turn * REPEAT_CHECK_INTERVAL_MS);
            starts.extend(probes.iter().map(|range| range.offset));
            assert_eq!(play.reread.excluded_ranges, [original], "미스는 원래 범위로 돌아가고 중복되지 않음");
        }
        assert_eq!(starts, [0, 4096, 8192], "표본으로 올린 페이지를 다시 표본으로 쓰지 않고 3번을 넘지 않음");
        assert_eq!(play.reread.repeat.disk_bytes, 3 * 4096);
    }

    #[test]
    fn an_untried_repeat_range_that_misses_becomes_one_excluded_entry_and_counts_toward_the_same_limit() {
        let set = repeat_test_set(vec![Range { file: 1, offset: 0, length: MIB, grade: 6 }]);
        let mut play = bare_play("g");
        let mut count = 0;
        for turn in 0..6 {
            count += run_missing_check(&mut play, &set, 20 + turn, turn * REPEAT_CHECK_INTERVAL_MS).len();
        }
        assert_eq!(count, 3);
        assert_eq!(play.reread.excluded_ranges, [Range { file: 1, offset: 0, length: MIB, grade: 6 }]);
    }

    #[test]
    fn checks_stop_alone_when_their_disk_bytes_reach_the_cap_and_a_long_range_is_checked_in_parts() {
        let set = repeat_test_set(Vec::new());
        let mut play = bare_play("g");
        play.reread.excluded_ranges.push(Range { file: 0, offset: 0, length: 600 * MIB, grade: 4 });
        let probes = run_missing_check(&mut play, &set, 30, 0);
        assert_eq!(probes[0].length, REPEAT_CHECK_ROUND_BYTES, "한 회차의 바이트 상한보다 긴 범위는 앞부분만 확인");
        play.reread.repeat.settle(REPEAT_CHECK_DISK_CAP_BYTES);
        assert!(run_missing_check(&mut play, &set, 31, 10 * REPEAT_CHECK_INTERVAL_MS).is_empty(), "상한에 닿으면 확인만 멈춤");
        assert!(!play.reread.stopped, "게임 중 캐시 유지 전체는 멈추지 않음");
    }

    #[test]
    fn no_cache_check_is_issued_while_the_game_reads_heavily_such_as_during_a_load() {
        let dir = temp_dir("repeat_check_load");
        let stop = StopSignal::new();
        let (mut engine, plan, mut play) = deferred_start_setup(&dir, &stop);
        let game = plan.games.iter().find(|g| g.name == "Call of Duty").unwrap();
        let set = repeat_test_set(Vec::new());
        play.reread.excluded_ranges.push(Range { file: 0, offset: 0, length: MIB, grade: 4 });
        play.reread.repeat.arm(0);
        let sample = StandbySample { at_ms: 100_000, standby_pages: 1000, repurposed_pages: 0 };
        assert!(!engine.start_repeat_check(&mut play, &plan, game, &set, None, sample, 100_000), "큰 읽기 중에는 확인하지 않음");
        assert_eq!(play.reread.repeat.rounds, 0);
        play.load = LoadMonitor::default();
        assert!(engine.start_repeat_check(&mut play, &plan, game, &set, None, sample, 100_000), "큰 읽기가 없으면 이 주기를 확인에 씀 (여기서는 발행 직전 검사가 멈춤)");
    }

    #[test]
    fn a_hit_in_a_cache_check_returns_the_excluded_range_and_counts_the_returned_bytes() {
        let mut play = bare_play("g");
        let range = Range { file: 0, offset: 0, length: 4 * MIB, grade: 4 };
        play.reread.excluded_ranges.push(range);
        play.reread.seqs.assign_confirmed(0, 0, 4 * MIB, None);
        play.reread.seqs.clear_confirm(0, 0, 4 * MIB);
        let ticket = RereadTicket { generation: 9, requested_bytes: Default::default(), disk_bytes: Default::default(), billed_bytes: Default::default() };
        play.reread.ticket = Some(ticket);
        play.reread.repeat.in_flight_generation = Some(9);
        let outcome = RereadOutcome { generation: 9, hit_ranges: vec![Range { file: 0, offset: 4096, length: 4 * MIB - 4096, grade: 4 }], ..RereadOutcome::default() };
        absorb_outcome_into(&mut play.reread, &outcome, 1_000);
        assert_eq!(play.reread.excluded_ranges, [Range { file: 0, offset: 0, length: 4096, ..range }], "적중한 부분은 후보로 돌아오고 앞의 표본 자리만 제외로 남음");
        assert_eq!(play.reread.repeat.returned_bytes, 4 * MIB - 4096);
        assert!(play.reread.repeat.in_flight_generation.is_none());
        assert!(play.reread.seqs.seq_at(0, MIB) > 0, "순번을 받음");
    }

    #[test]
    fn r4_candidates_leave_out_failed_and_paused_files_and_give_overlapping_bytes_to_one_cohort() {
        let files = vec![
            crate::plan::SetFile { path: "C:/g/a.pak".into(), file_ref: 30, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: true, change_time: None },
            crate::plan::SetFile { path: "C:/g/b.pak".into(), file_ref: 31, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
            crate::plan::SetFile { path: "C:/g/c.pak".into(), file_ref: 32, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
        ];
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 16 * MIB,
            bytes: 3 * MIB,
            files,
            ranges: vec![Range { file: 0, offset: 0, length: MIB, grade: 5 }, Range { file: 1, offset: 0, length: MIB, grade: 5 }, Range { file: 2, offset: 0, length: MIB, grade: 5 }],
            match_ranges: vec![Range { file: 0, offset: 0, length: 2 * MIB, grade: 3 }],
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        allow_all(&mut play, &set);
        // 첫 로딩 [0, 1 MiB) 와 경기 [0, 2 MiB) 가 겹침: 겹치는 바이트는 첫 로딩 부분에만 두고 경기 부분은 나머지 [1, 2 MiB)
        let candidates = reread_candidates(&play, &set);
        assert_eq!(cohort_bytes(&candidates), [3 * MIB, 0, MIB, 0], "a, b, c 의 첫 로딩 3 MiB, 경기 1 MiB");
        assert!(candidates.iter().any(|c| c.cohort == CandidateCohort::Match && c.range == Range { file: 0, offset: MIB, length: MIB, grade: 3 }));

        // 다시 읽기에서 열기에 실패한 파일(c)은 후보에서 빠짐
        play.reread.excluded_files.insert(2);
        assert_eq!(cohort_bytes(&reread_candidates(&play, &set))[0], 2 * MIB);

        // 일시 중지 중인 파일(b)은 엔진의 일시 중지 목록으로 뺌
        let dir = temp_dir("candidates_paused");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.pause_files_until_ms.entry("g".into()).or_default().insert(normalize_path("C:/g/b.pak"), 10_000);
        let live = engine.live_set("g", &set, 0);
        assert_eq!(cohort_bytes(&reread_candidates(&play, &live))[0], MIB, "b 는 쉬고 c 는 실패, a 만 남음");
        let expired = engine.live_set("g", &set, 20_000);
        assert_eq!(cohort_bytes(&reread_candidates(&play, &expired))[0], 2 * MIB, "쉼이 끝나면 b 가 돌아옴");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_play_over_the_total_request_cap_stops_its_reread() {
        let dir = temp_dir("request_cap");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.requested_done = REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES;
        assert_eq!(engine.reread_stop_gate(&play, &plan, 0), Some("play_request_total_cap_64_gib"));
        play.reread.requested_done = REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES - 1;
        assert_ne!(engine.reread_stop_gate(&play, &plan, 0), Some("play_request_total_cap_64_gib"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_launcher_running_before_the_play_does_not_stop_the_reread_but_one_started_during_it_does() {
        let dir = temp_dir("update_gate");
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("config.json"), b"{}").unwrap();
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let mut plan = crate::plan::parse(EXAMPLE).unwrap();
        plan.config_stamp = config_stamp(&dir).unwrap();
        let plan = Arc::new(plan);
        let game = plan.games.iter().find(|g| g.name == "Call of Duty").unwrap();
        engine.plan_active = true;
        engine.world.sample = SampleState::Fresh;
        engine.world.last_poll_ms = 1_000;
        engine.reread_gates.insert(game.name.clone(), Arc::new(PublishGate::new()));
        let proc = |pid: u32, name: &str| crate::tracker::ProcSample { pid, create_time: 1, name: name.to_lowercase(), read_bytes: 0 };
        let base = vec![proc(4, "system"), proc(100, "explorer.exe")];
        let with = |extra: &[crate::tracker::ProcSample]| [base.clone(), extra.to_vec()].concat();
        let launcher = proc(10, "steam.exe");
        let cod = proc(20, "cod.exe");

        // 런처가 게임보다 먼저 실행 중이던 플레이: 새로 시작된 업데이트 프로세스가 없으므로 업데이트 사유로 멈추지 않음
        let _ = engine.world.tracker.observe(0, 0, &plan, &with(&[launcher.clone()]));
        let seen = engine.world.tracker.observe(500, 0, &plan, &with(&[launcher.clone(), cod.clone()]));
        assert!(seen.events.iter().all(|e| !matches!(e, Event::UpdateProcessStarted { .. })));
        let new_play = || {
            let mut play = bare_play(&game.name);
            play.record.plan_generation = plan.generation;
            play.plan_config_stamp = Some(plan.config_stamp);
            play.set_fingerprint = game.set.as_ref().map(|set| set.fingerprint);
            play.reread.started = true;
            play
        };
        let play = new_play();
        assert_eq!(engine.reread_stop_gate(&play, &plan, 1_000), None);
        // 세대 번호만 바뀐 계획(범위 목록 지문·허락·설정 표시가 같음)으로는 멈추지 않음
        let mut newer = (*plan).clone();
        newer.generation += 1;
        assert_eq!(engine.reread_stop_gate(&play, &newer, 1_000), None);
        // 설정 표시가 바뀌면 멈춤
        newer.config_stamp.length += 1;
        assert_eq!(engine.reread_stop_gate(&play, &newer, 1_000), Some("plan_generation_or_config_changed"));
        // 플레이를 시작할 때의 가용 메모리 하한과 디스크 번호가 바뀌면 설정 표시와 지문이 같아도 멈춤
        let mut guarded = new_play();
        guarded.reread.start_floor_mib = Some(plan.hold_floor_mib);
        guarded.reread.disks = game.disk_keys();
        assert_eq!(engine.reread_stop_gate(&guarded, &plan, 1_000), None);
        let mut floor_changed = (*plan).clone();
        floor_changed.hold_floor_mib += 1024;
        assert_eq!(engine.reread_stop_gate(&guarded, &floor_changed, 1_000), Some("plan_floor_changed"));
        let mut disks_changed = (*plan).clone();
        disks_changed.games.iter_mut().find(|g| g.name == "Call of Duty").unwrap().disk_numbers = vec![9];
        assert_eq!(engine.reread_stop_gate(&guarded, &disks_changed, 1_000), Some("game_disks_changed"));

        // 플레이 도중 다른 업데이트 프로세스가 새로 나타나면 멈춤
        let seen = engine.world.tracker.observe(1_000, 0, &plan, &with(&[launcher.clone(), cod.clone(), proc(11, "Battle.net.exe")]));
        engine.world.pending.extend(seen.events);
        assert_eq!(engine.reread_stop_gate(&play, &plan, 1_000), Some("update_process_started"));

        // 다음 플레이는 다시 허용됨
        engine.world.pending.clear();
        assert_eq!(engine.reread_stop_gate(&new_play(), &plan, 1_000), None);
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 미룬 시작을 시험하는 준비: 시작 판정과 중지 판정을 모두 통과하는 엔진과 계획 (게임 프로세스는 이미 보임).
    fn deferred_start_setup<'a>(dir: &std::path::Path, stop: &'a StopSignal) -> (Engine<'a>, Plan, PlayState) {
        std::fs::create_dir_all(dir).unwrap();
        std::fs::write(dir.join("config.json"), b"{}").unwrap();
        let mut engine = Engine::new(dir.to_path_buf(), false, stop).unwrap();
        let mut plan = crate::plan::parse(EXAMPLE).unwrap();
        plan.config_stamp = config_stamp(dir).unwrap();
        engine.plan_active = true;
        engine.world.sample = SampleState::Fresh;
        engine.world.last_poll_ms = engine.now_ms();
        engine.reread_gates.insert("Call of Duty".into(), Arc::new(PublishGate::new()));
        let proc = |pid: u32, name: &str| crate::tracker::ProcSample { pid, create_time: 1, name: name.to_lowercase(), read_bytes: 0 };
        let base = vec![proc(4, "system"), proc(100, "explorer.exe")];
        let _ = engine.world.tracker.observe(0, 0, &plan, &base);
        let _ = engine.world.tracker.observe(500, 0, &plan, &[base, vec![proc(20, "cod.exe")]].concat());
        let mut play = bare_play("Call of Duty");
        play.record.plan_generation = plan.generation;
        play.plan_config_stamp = Some(plan.config_stamp);
        play.start_retry_after_load = true;
        // 시작 직후 5초 동안 80 MiB 를 넘게 읽는 중
        play.load.record(1_000, 100 * MIB, 1_000);
        (engine, plan, play)
    }

    #[test]
    fn r4_a_start_deferred_by_a_big_game_read_is_retried_once_the_read_rate_falls() {
        let dir = temp_dir("deferred_start");
        let stop = StopSignal::new();
        let (mut engine, plan, mut play) = deferred_start_setup(&dir, &stop);
        engine.retry_deferred_reread_start(&plan, &mut play);
        assert!(!play.reread.started && play.start_retry_after_load, "읽기가 많은 동안은 계속 미룸");
        // 읽기가 가라앉아 창에서 빠지면 다시 읽기를 시작함
        play.load.record(7_000, 0, 6_000);
        engine.retry_deferred_reread_start(&plan, &mut play);
        assert!(play.reread.started && !play.start_retry_after_load && play.record.no_action_reason.is_none());
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 일시 중지한 플레이를 가진 엔진: 대기 시간(`resume_at_ms`)이 이미 지난 상태이고 게임 읽기 속도는 높습니다.
    fn paused_reread_setup<'a>(dir: &std::path::Path, stop: &'a StopSignal) -> (Engine<'a>, Plan) {
        let (mut engine, plan, mut play) = deferred_start_setup(dir, stop);
        play.start_retry_after_load = false;
        play.set_fingerprint = plan.games.iter().find(|g| g.name == "Call of Duty").and_then(|g| g.set.as_ref()).map(|set| set.fingerprint);
        play.reread.started = true;
        play.reread.begin_pause("cancel_completion_over_100ms", 0);
        play.reread.resume_at_ms = 0;
        engine.play = Some(play);
        (engine, plan)
    }

    #[test]
    fn r4_a_paused_reread_waits_for_the_wait_time_and_for_the_game_read_rate_to_fall_then_resumes() {
        let dir = temp_dir("pause_resume");
        let stop = StopSignal::new();
        let (mut engine, plan) = paused_reread_setup(&dir, &stop);
        let now = engine.now_ms();
        engine.play.as_mut().unwrap().reread.resume_at_ms = now + 60_000;
        engine.maintain_reread(now, &plan);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(reread.is_paused() && !reread.stopped, "대기 시간 안에는 계속 일시 중지");

        engine.play.as_mut().unwrap().reread.resume_at_ms = 0;
        engine.maintain_reread(now, &plan);
        assert!(engine.play.as_ref().unwrap().reread.is_paused(), "게임 읽기가 많으면 다음 주기에 다시 봄");

        engine.play.as_mut().unwrap().load.record(7_000, 0, 6_000);
        engine.maintain_reread(now, &plan);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(!reread.is_paused() && !reread.stopped && reread.resume_count == 1);
        assert!(reread.previous.is_none() && reread.last_issue_ms.is_none(), "표본 기준은 새로 잡음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_the_safety_checks_still_end_the_whole_play_while_it_is_paused() {
        let dir = temp_dir("pause_safety");
        let stop = StopSignal::new();
        let (mut engine, plan) = paused_reread_setup(&dir, &stop);
        let now = engine.now_ms();
        engine.play.as_mut().unwrap().update_started = true;
        engine.maintain_reread(now, &plan);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(reread.stopped && !reread.is_paused());
        assert_eq!(reread.stop_reason.as_deref(), Some("update_process_started"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 실제 엔진 경로의 회차 결과 처리 준비: 진행 중인 회차(작업 번호 `generation`)가 있고 게임 읽기 속도가 낮은 플레이를 엔진에 넣습니다.
    fn engine_with_round<'a>(dir: &std::path::Path, stop: &'a StopSignal) -> (Engine<'a>, Plan) {
        let (mut engine, plan, mut play) = deferred_start_setup(dir, stop);
        play.start_retry_after_load = false;
        play.set_fingerprint = plan.games.iter().find(|g| g.name == "Call of Duty").and_then(|g| g.set.as_ref()).map(|set| set.fingerprint);
        play.reread.started = true;
        play.reread.disks = vec!["disk 1".to_string()];
        play.load.record(7_000, 0, 6_000);
        engine.play = Some(play);
        (engine, plan)
    }

    #[test]
    fn r4_each_pause_reason_resumes_through_the_engine_and_the_paused_times_add_up() {
        let dir = temp_dir("pause_each_reason");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_round(&dir, &stop);
        let slow = |generation| RereadOutcome { generation, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        let oplock = |generation| RereadOutcome { generation, opened_files: 3, oplock_rejected: 2, ..RereadOutcome::default() };
        let open_failures = |generation| RereadOutcome { generation, stopped_reason: Some("play_open_failure_limit"), stop_play: true, ..RereadOutcome::default() };
        let budget = |generation| RereadOutcome { generation, stopped_reason: Some("play_miss_budget"), stop_play: true, ..RereadOutcome::default() };
        let cases =
            [("cancel_completion_over_100ms", slow(1)), ("oplock_not_granted_for_most_files", oplock(2)), ("play_open_failure_limit", open_failures(3)), ("miss_request_budget_16_mib", budget(4))];
        let (mut now, mut expected_paused_ms) = (1_000u64, 0u64);
        for (index, (reason, outcome)) in cases.into_iter().enumerate() {
            engine.play.as_mut().unwrap().reread.ticket = ticket(outcome.generation);
            engine.apply_reread_outcome(outcome, now);
            let reread = &engine.play.as_ref().unwrap().reread;
            assert!(reread.is_paused() && !reread.stopped, "{reason}");
            assert_eq!(reread.last_pause_reason.as_deref(), Some(reason));
            let wait = reread.resume_at_ms - now;
            assert_eq!(wait, pause_wait_ms(index as u32), "{reason}");
            now += wait;
            engine.world.last_poll_ms = now;
            engine.maintain_reread(now, &plan);
            let reread = &engine.play.as_ref().unwrap().reread;
            assert!(!reread.is_paused() && !reread.stopped && reread.resume_count as usize == index + 1, "{reason}");
            expected_paused_ms += wait;
            now += 1_000;
        }
        let reread = &engine.play.as_ref().unwrap().reread;
        assert_eq!(reread.paused_total_ms, expected_paused_ms);
        assert_eq!(expected_paused_ms, 60_000 + 120_000 + 240_000 + 480_000);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_zero_daily_room_after_billing_ends_the_play_instead_of_pausing() {
        let dir = temp_dir("pause_zero_room");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_round(&dir, &stop);
        let disks = engine.play.as_ref().unwrap().reread.disks.clone();
        engine.ledger.add_read_to(&disks, DAILY_DISK_READ_BYTES, ReadKind::InPlay);
        let slow = RereadOutcome { generation: 1, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        engine.play.as_mut().unwrap().reread.ticket = ticket(1);
        engine.apply_reread_outcome(slow, 1_000);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(reread.stopped && !reread.is_paused());
        assert_eq!((reread.stop_reason.as_deref(), reread.pause_count), (Some("read_budget_exhausted"), 0));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_late_round_result_after_the_play_ended_does_not_pause() {
        let dir = temp_dir("pause_late_result");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_round(&dir, &stop);
        let mut play = engine.play.take().unwrap();
        engine.stop_reread(&mut play, "update_process_started");
        play.reread.ticket = ticket(1);
        engine.play = Some(play);
        let slow = RereadOutcome { generation: 1, requested_bytes: 4096, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        engine.apply_reread_outcome(slow, 1_000);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert_eq!((reread.pause_count, reread.is_paused(), reread.requested_done), (0, false, 4096), "바이트는 정산하되 일시 중지는 하지 않음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_missing_process_sample_while_paused_is_checked_again_next_cycle_and_the_play_resumes() {
        let dir = temp_dir("pause_sample_missing");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_round(&dir, &stop);
        engine.play.as_mut().unwrap().reread.begin_pause("consecutive_miss_ranges_again_within_30_s", 0);
        engine.play.as_mut().unwrap().reread.resume_at_ms = 0;
        engine.world.sample = SampleState::Unavailable;
        let now = engine.now_ms();
        engine.maintain_reread(now, &plan);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(reread.is_paused() && !reread.stopped, "표본이 없어도 플레이는 끝나지 않음");
        engine.world.sample = SampleState::Fresh;
        engine.world.last_poll_ms = now;
        engine.maintain_reread(now, &plan);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(!reread.is_paused() && !reread.stopped && reread.resume_count == 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_round_result_is_recorded_at_the_time_it_was_received() {
        let dir = temp_dir("window_time");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_round(&dir, &stop);
        engine.play.as_mut().unwrap().reread.ticket = ticket(1);
        let miss = RereadOutcome { generation: 1, miss_bytes: 4096, ..RereadOutcome::default() };
        engine.apply_reread_outcome(miss, 5_000);
        assert_eq!(engine.play.as_ref().unwrap().reread.miss_window, [(5_000, 4096)]);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_play_ended_while_paused_counts_the_paused_time() {
        let dir = temp_dir("pause_game_exit");
        let stop = StopSignal::new();
        let (mut engine, _plan) = paused_reread_setup(&dir, &stop);
        let mut play = engine.play.take().unwrap();
        play.reread.paused_since_ms = Some(0);
        std::thread::sleep(Duration::from_millis(20));
        engine.stop_reread(&mut play, "game_exit");
        assert!(!play.reread.is_paused());
        assert_eq!(play.record.reread_stop_reason.as_deref(), Some("game_exit"));
        assert!(play.reread.paused_total_ms >= 20 && play.record.reread_paused_seconds.is_some_and(|seconds| seconds >= 0.02), "일시 중지 중 끝나면 그때까지의 시간을 더함");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_deferred_start_is_dropped_when_an_update_process_started_while_waiting() {
        let dir = temp_dir("deferred_update");
        let stop = StopSignal::new();
        let (mut engine, plan, mut play) = deferred_start_setup(&dir, &stop);
        play.update_started = true; // 미뤄진 동안 업데이트 프로세스가 시작돼 처리됨
        play.load.record(7_000, 0, 6_000);
        engine.retry_deferred_reread_start(&plan, &mut play);
        assert!(!play.reread.started && !play.start_retry_after_load);
        assert_eq!(play.record.no_action_reason.as_deref(), Some("update_process_started"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_ending_a_play_with_a_round_in_flight_does_not_block_the_next_play_of_the_same_game() {
        let dir = temp_dir("reread_restart");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let gate = Arc::new(PublishGate::new());
        engine.reread_gates.insert("g".into(), Arc::clone(&gate));
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.disks = vec!["disk 1".into()];
        play.reread.ticket = engine.reread_worker.as_mut().unwrap().start_round(Vec::new(), Vec::new(), Vec::new(), Vec::new(), 0, 2000, true, 0, Arc::clone(&gate));
        assert!(play.reread.ticket.is_some());
        engine.play = Some(play);

        engine.on_play_ended("g", 120_000, false); // 회차 도중 게임이 끝남: 취소·정산·기록을 실제 경로로 탐
        assert!(engine.reread_gates.get("g").is_some_and(|gate| !gate.is_blocked()), "reread_stop_gate 가 보는 게이트가 닫히면 다음 플레이가 file_watch_publish_blocked 로 막힘");

        // 끝난 회차를 거두면 이전 플레이의 기록이 남고 로그 줄이 같은 누계로 붙음
        let deadline = Instant::now() + Duration::from_secs(20);
        while !engine.reread_finishing.is_empty() {
            engine.collect_reread_outcome(engine.now_ms());
            assert!(Instant::now() < deadline);
            std::thread::sleep(Duration::from_millis(5));
        }
        assert!(log_text(&engine).contains("g: play ended after 120 s; R4 game_exit ("));
        assert!(std::fs::read_to_string(engine.store.dir().join("plays.jsonl")).unwrap().contains("\"reread_stop_reason\":\"game_exit\""));

        // 같은 게임의 다음 플레이가 같은 게이트로 회차를 시작함
        let next = engine.reread_worker.as_mut().unwrap().start_round(Vec::new(), Vec::new(), Vec::new(), Vec::new(), 0, 2000, true, 0, gate);
        assert!(next.is_some());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_skipped_reasons_are_counted_and_reach_the_record_and_the_summary() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.started_at = Some(Instant::now());
        play.reread.note_skip("pagefile_write");
        play.reread.note_skip("pagefile_write");
        play.reread.note_skip("low_memory_notice");
        sync_reread_record(&mut play);
        assert_eq!(play.record.reread_skipped_reasons["pagefile_write"], 2);
        assert_eq!(play.record.reread_skipped_reasons["low_memory_notice"], 1);
        assert!(play.record.reread_active_seconds.is_some());
        assert!(reread_summary(&play.reread).contains("low_memory_notice=1,pagefile_write=2"));

        // 취소 중인 같은 티켓은 압박이 이어지는 주기마다 다시 세지 않음
        play.reread.ticket = Some(RereadTicket {
            generation: 7,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        });
        for _ in 0..3 {
            play.reread.note_round_cancel("pagefile_write");
        }
        assert_eq!(play.reread.skipped_reasons["pagefile_write_during_round"], 1);
        play.reread.active_seconds = Some(7.0);
        sync_reread_record(&mut play);
        assert_eq!(play.record.reread_active_seconds, Some(7.0));
    }

    /// 한 바퀴 진행 중인 회차를 낸 것처럼 상태를 만듭니다: 대상 범위를 정하고 티켓을 둡니다.
    fn lap_play(target: &[Range]) -> PlayState {
        let mut play = bare_play("g");
        play.reread.begin_lap(target, &[]);
        play
    }

    /// 회차 결과를 받은 것처럼 정산합니다: 처리한 구간과 요청 바이트를 넣고, 문턱을 거치지 않고 낸 회차인지 정합니다.
    fn settle_round(play: &mut PlayState, generation: u64, processed: &[Range], requested_bytes: u64, free: bool) {
        play.reread.ticket = ticket(generation);
        play.reread.round_free = free;
        let outcome = RereadOutcome { generation, processed_ranges: processed.to_vec(), requested_bytes, ..RereadOutcome::default() };
        absorb_reread_outcome(play, &outcome, 0);
    }

    #[test]
    fn r4_a_finished_lap_leaves_nothing_to_resume_and_the_reuse_threshold_applies_again() {
        let (a, b) = (Range { file: 0, offset: 0, length: MIB, grade: 7 }, Range { file: 1, offset: 0, length: MIB, grade: 7 });
        let mut play = lap_play(&[a, b]);
        // 첫 회차는 a 만 처리하고, b 가 이어 읽을 구간으로 남음
        settle_round(&mut play, 1, &[a], MIB, true);
        assert_eq!(play.reread.resume_ranges, [b]);
        assert!(play.reread.lap_active());
        // 둘째 회차가 b 를 처리하면 한 바퀴가 끝나고 이어 읽을 구간이 비며, 한 바퀴 기록도 비워짐
        settle_round(&mut play, 2, &[b], MIB, true);
        assert!(play.reread.resume_ranges.is_empty() && !play.reread.lap_active() && play.reread.lap_done.is_empty());
        // 넘긴 범위가 없으니 재사용량이 0 이면 회차를 내지 않고 문턱을 기다림
        let sample = |at_ms| StandbySample { at_ms, standby_pages: 768, repurposed_pages: 0 };
        let candidate = |range| RereadCandidate { range, cohort: CandidateCohort::FirstLoad, resume: false, late: false };
        let plain = [candidate(a), candidate(b)];
        assert_eq!(decide_round(Some(sample(0)), Some(sample(2_000)), &plain, false, false, 0, false), RoundDecision::WaitThreshold);
    }

    #[test]
    fn a_lap_whose_every_round_stops_at_the_cpu_limit_ends_after_covering_its_target_once() {
        // League of Legends 플레이의 재현: 대상 908 MiB(범위 4개), 회차마다 약 300 MiB 만 읽고 CPU 상한으로 멈춤
        let target: Vec<Range> = (0..4).map(|file| Range { file, offset: 0, length: 227 * MIB, grade: 7 }).collect();
        let total: u64 = target.iter().map(|range| range.length).sum();
        assert_eq!(total, 908 * MIB);
        let mut play = lap_play(&target);
        let (mut requested, mut rounds) = (0u64, 0u64);
        while play.reread.lap_active() {
            rounds += 1;
            assert!(rounds <= 6, "한 바퀴가 끝나지 않고 이어짐");
            // 이어 읽을 구간 앞에서부터 300 MiB 를 처리
            let mut budget = 300 * MIB;
            let mut processed = Vec::new();
            for range in play.reread.resume_ranges.clone().into_iter().chain(if rounds == 1 { target.clone() } else { Vec::new() }).take(4) {
                let length = range.length.min(budget);
                if length == 0 {
                    break;
                }
                processed.push(Range { length, ..range });
                budget -= length;
                requested += length;
                if length < range.length {
                    break;
                }
            }
            settle_round(&mut play, rounds, &processed, processed.iter().map(|range| range.length).sum(), true);
        }
        assert_eq!(requested, total, "요청 합계가 대상 크기를 넘지 않음");
        assert_eq!(play.reread.lap_guard_ends, 0, "보호 장치 없이 끝남");
        assert_eq!(play.reread.lap_processed_bytes, total);
    }

    #[test]
    fn the_guard_ends_a_lap_when_free_rounds_request_more_than_twice_its_target_without_progress() {
        let range = Range { file: 0, offset: 0, length: 100 * MIB, grade: 7 };
        let mut play = lap_play(&[range]);
        for generation in 1..=3 {
            settle_round(&mut play, generation, &[], 60 * MIB, true);
            assert!(play.reread.lap_active(), "합계 {} MiB 는 대상의 2배(200 MiB) 이하", 60 * generation);
        }
        settle_round(&mut play, 4, &[], 60 * MIB, true);
        assert!(!play.reread.lap_active() && play.reread.resume_ranges.is_empty());
        assert_eq!(play.reread.lap_guard_ends, 1);
        // 문턱을 거친 회차의 요청은 합산하지 않음
        let mut play = lap_play(&[range]);
        for generation in 1..=5 {
            settle_round(&mut play, generation, &[], 60 * MIB, false);
        }
        assert!(play.reread.lap_active() && play.reread.lap_guard_ends == 0);
    }

    #[test]
    fn excluded_ranges_and_files_leave_the_lap_and_the_pending_list_follows_the_target() {
        let (a, b, c) = (Range { file: 0, offset: 0, length: 4 * MIB, grade: 7 }, Range { file: 1, offset: 0, length: MIB, grade: 7 }, Range { file: 2, offset: 0, length: MIB, grade: 7 });
        let done = [Range { file: 0, offset: MIB, length: MIB, grade: 7 }];
        let excluded = [Range { file: 0, offset: 3 * MIB, length: MIB, grade: 7 }];
        let files = HashSet::from([2usize]);
        assert_eq!(lap_pending(&[a, b, c], &done, &excluded, &files), [Range { file: 0, offset: 0, length: MIB, grade: 7 }, Range { file: 0, offset: 2 * MIB, length: MIB, grade: 7 }, b]);
    }

    #[test]
    fn r4_a_search_result_removes_the_older_candidates_from_the_next_candidate_list() {
        let files = vec![
            crate::plan::SetFile { path: "C:/g/a.pak".into(), file_ref: 30, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
            crate::plan::SetFile { path: "C:/g/b.pak".into(), file_ref: 31, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
        ];
        let ranges = vec![Range { file: 0, offset: 0, length: MIB, grade: 5 }, Range { file: 1, offset: 0, length: MIB, grade: 5 }];
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 16 * MIB,
            bytes: 2 * MIB,
            files,
            ranges: ranges.clone(),
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        allow_all(&mut play, &set);
        assert_eq!(reread_candidates(&play, &set).len(), 2);
        let outcome = RereadOutcome { generation: 1, searched: true, search_steps: 1, search_excluded: vec![ranges[0]], ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &outcome, 0), OutcomeVerdict::Continue);
        assert_eq!(reread_candidates(&play, &set).iter().map(|candidate| candidate.range).collect::<Vec<_>>(), [ranges[1]], "경계보다 오래된 후보는 다음 후보 목록에서 빠짐");
    }

    #[test]
    fn r4_a_round_continues_its_unread_suffix_before_normal_candidates() {
        let files = vec![crate::plan::SetFile { path: "a".into(), file_ref: 10, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None }];
        let original = RereadCandidate { range: Range { file: 0, offset: 0, length: 3 * MIB, grade: 7 }, cohort: CandidateCohort::FirstLoad, resume: false, late: false };
        let pending = [Range { file: 0, offset: MIB, length: MIB, grade: 7 }];
        let prioritized = prioritize_resume_candidates(vec![original], &pending, &files);
        assert_eq!(prioritized.len(), 3);
        assert!(prioritized.iter().any(|candidate| candidate.resume && candidate.range.offset == MIB && candidate.range.length == MIB));

        let not_sent = lap_pending(&pending, &[Range { file: 0, offset: MIB, length: MIB / 2, grade: 7 }], &[], &HashSet::new());
        assert_eq!(not_sent, [Range { file: 0, offset: 3 * MIB / 2, length: MIB / 2, grade: 7 }]);
        let selected = crate::reread_rules::choose_ranges(&prioritized, 9 * MIB, false, MIB, 1);
        assert_eq!(selected, [Range { file: 0, offset: MIB, length: MIB, grade: 7 }]);
    }

    #[test]
    fn r4_daily_budget_is_billed_only_for_requests_that_went_to_disk_and_only_once() {
        use std::sync::atomic::{AtomicU64, Ordering};
        let mut play = bare_play("g");
        play.reread.disks = vec!["disk 1".into()];
        let requested = Arc::new(AtomicU64::new(10 * GUARDED_READ_BYTES));
        let on_disk = Arc::new(AtomicU64::new(0));
        play.reread.ticket = Some(RereadTicket { generation: 1, requested_bytes: Arc::clone(&requested), disk_bytes: Arc::clone(&on_disk), billed_bytes: Arc::new(AtomicU64::new(0)) });
        let mut ledger = Ledger::default();
        assert!(!bill_reread_requests(&mut play, &mut ledger), "캐시에서 끝난 요청은 아무리 많아도 예산을 줄이지 않음");
        assert!(!ledger.disks.contains_key("disk 1"));

        on_disk.store(2 * GUARDED_READ_BYTES, Ordering::Release);
        assert!(bill_reread_requests(&mut play, &mut ledger));
        assert_eq!(ledger.disks["disk 1"].read_bytes_today, 2 * GUARDED_READ_BYTES);
        assert!(!bill_reread_requests(&mut play, &mut ledger));
        on_disk.store(3 * GUARDED_READ_BYTES, Ordering::Release);
        assert!(bill_reread_requests(&mut play, &mut ledger));
        assert_eq!(ledger.disks["disk 1"].read_bytes_today, 3 * GUARDED_READ_BYTES);

        play.reread.ticket = None;
        let second = Arc::new(AtomicU64::new(4 * GUARDED_READ_BYTES));
        play.reread.ticket =
            Some(RereadTicket { generation: 2, requested_bytes: Arc::new(AtomicU64::new(4 * GUARDED_READ_BYTES)), disk_bytes: Arc::clone(&second), billed_bytes: Arc::new(AtomicU64::new(0)) });
        assert!(bill_reread_requests(&mut play, &mut ledger));
        assert_eq!(ledger.disks["disk 1"].read_bytes_today, 7 * GUARDED_READ_BYTES, "두 번째 티켓도 이어서 청구합니다");
        assert!(!bill_reread_requests(&mut play, &mut ledger));

        // 게임 중 다시 읽기는 디스크 전체 합계에만 들어가고 배경 합계와 게임별 누계는 건드리지 않음
        assert!(ledger.games.get("g").map_or(true, |game| game.read_bytes_today_by_disk.is_empty()));
        assert_eq!(ledger.disks["disk 1"].read_bytes_today, 7 * GUARDED_READ_BYTES);
        assert_eq!(ledger.disks["disk 1"].background_bytes_today, 0);
        assert_eq!(ledger.read_room_of(&play.reread.disks, ReadKind::InPlay), DAILY_DISK_READ_BYTES - 7 * GUARDED_READ_BYTES);
        assert_eq!(ledger.read_room_of(&play.reread.disks, ReadKind::Background), BACKGROUND_DAILY_DISK_READ_BYTES);
    }

    #[test]
    fn r4_a_range_is_excluded_only_after_consecutive_undecided_samples_and_a_hit_resets_the_count() {
        let range = Range { file: 0, offset: 0, length: GUARDED_READ_BYTES, grade: 1 };
        let ticket = |generation| {
            Some(RereadTicket {
                generation,
                requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
                disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
                billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            })
        };
        let undecided = |generation| RereadOutcome { generation, undecided_samples: 1, undecided_ranges: vec![range], ..RereadOutcome::default() };
        let hit = |generation| RereadOutcome { generation, confirmed_ranges: vec![(0, 0)], ..RereadOutcome::default() };
        let mut play = bare_play("g");
        play.reread.started = true;
        // 보류는 제외하지 않고, 다음 회차에 다시 후보가 됨. 연속 횟수에 닿으면 제외됨
        for generation in 1..REREAD_UNDECIDED_LIMIT as u64 {
            play.reread.ticket = ticket(generation);
            absorb_reread_outcome(&mut play, &undecided(generation), 0);
            assert!(play.reread.excluded_ranges.is_empty(), "보류 {generation}회는 제외하지 않음");
        }
        // 중간에 캐시 적중으로 확인되면 연속 횟수가 처음부터 다시 시작됨
        play.reread.ticket = ticket(10);
        absorb_reread_outcome(&mut play, &hit(10), 0);
        for generation in 11..11 + REREAD_UNDECIDED_LIMIT as u64 - 1 {
            play.reread.ticket = ticket(generation);
            absorb_reread_outcome(&mut play, &undecided(generation), 0);
        }
        assert!(play.reread.excluded_ranges.is_empty());
        play.reread.ticket = ticket(20);
        absorb_reread_outcome(&mut play, &undecided(20), 0);
        assert_eq!(play.reread.excluded_ranges, [range], "연속 보류가 상수에 닿으면 제외");
        assert_eq!(play.reread.undecided_samples, 2 * REREAD_UNDECIDED_LIMIT - 1);
    }

    fn ticket(generation: u64) -> Option<RereadTicket> {
        Some(RereadTicket {
            generation,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        })
    }

    /// 회차 하나를 받아들여 판정을 돌려줍니다 (일시 중지 판정이면 엔진처럼 일시 중지를 시작함).
    fn absorb_and_pause(play: &mut PlayState, outcome: &RereadOutcome, now_ms: u64) -> OutcomeVerdict {
        play.reread.ticket = ticket(outcome.generation);
        let verdict = absorb_reread_outcome(play, outcome, now_ms);
        if let OutcomeVerdict::Pause(reason) = verdict {
            play.reread.begin_pause(reason, now_ms);
        }
        verdict
    }

    #[test]
    fn r4_missed_rounds_alone_do_not_pause_but_a_slow_cancel_does() {
        let miss = |generation| RereadOutcome { generation, miss_bytes: GUARDED_READ_BYTES, misses: 1, had_miss: true, ..RereadOutcome::default() };
        let mut play = bare_play("g");
        play.reread.started = true;
        assert_eq!(absorb_and_pause(&mut play, &miss(1), 0), OutcomeVerdict::Continue);
        assert_eq!(play.reread.miss_window, [(0, GUARDED_READ_BYTES)], "최근 600초 합계용 항목이 쌓임");
        assert_eq!(absorb_and_pause(&mut play, &miss(2), 0), OutcomeVerdict::Continue, "두 회차 연속 미스만으로는 일시 중지하지 않음");
        play.reread.resume(60_000);

        let slow = RereadOutcome { generation: 3, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &slow, 60_000), OutcomeVerdict::Pause("cancel_completion_over_100ms"));
    }

    #[test]
    fn r4_a_hit_round_gives_its_ranges_a_newer_seq_than_the_prewarm_order() {
        let mut play = bare_play("g");
        play.reread.started = true;
        for offset in [0, MIB, 2 * MIB] {
            play.reread.seqs.assign_next(0, offset, MIB); // 예열 순서: 0 < 1 MiB < 2 MiB
        }
        let hit = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let outcome = RereadOutcome { generation: 1, hit_ranges: vec![hit], ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &outcome, 0), OutcomeVerdict::Continue);
        let seq = |offset| play.reread.seqs.seq_at(0, offset);
        assert!(seq(0) > seq(2 * MIB) && seq(MIB) < seq(2 * MIB), "적중이 확인된 범위만 가장 큰 순번을 받음");
    }

    #[test]
    fn r4_a_surge_asks_for_a_boundary_search_without_a_30_s_limit_and_never_pauses_the_play() {
        let dir = temp_dir("boundary_repeat");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_round(&dir, &stop);
        let surge = |generation| RereadOutcome { generation, surge: true, time_budgeted: true, ..RereadOutcome::default() };
        engine.play.as_mut().unwrap().reread.ticket = ticket(1);
        engine.apply_reread_outcome(surge(1), 1_000);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(reread.search_pending && !reread.is_paused() && reread.last_search_ms.is_none(), "예약만으로는 아무 제한도 시작되지 않음");

        // 마지막 경계 찾기 뒤 30초가 지나지 않았어도 일시 중지하지 않고 다시 예약합니다.
        let reread = &mut engine.play.as_mut().unwrap().reread;
        (reread.search_pending, reread.last_search_ms, reread.ticket) = (false, Some(1_000), ticket(2));
        engine.apply_reread_outcome(surge(2), 2_000);
        let reread = &engine.play.as_ref().unwrap().reread;
        assert!(reread.search_pending && !reread.is_paused());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_in_play_cancel_delay_and_request_bytes_never_pause_and_a_spent_time_budget_waits_until_200_ms_is_refilled() {
        let mut play = bare_play("g");
        play.reread.started = true;
        // 취소가 오래 걸렸고 요청 길이 합계가 16 MiB 를 넘어도 시간 한도로 도는 회차는 일시 중지하지 않습니다.
        let slow = RereadOutcome { generation: 1, time_budgeted: true, cancel_wait_max_ms: 500.0, miss_bytes: 32 * MIB, charged_ms: 10, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &slow, 0), OutcomeVerdict::Continue);
        assert!(play.reread.miss_window.is_empty(), "게임 중에는 600초 합계를 쌓지 않음");
        assert_eq!(play.reread.time_charged_ms, 10);
        // 한도를 다 쓰고 초과한 회차: 한도가 음수가 되고 그 초과분만큼 더 기다린 뒤 재개 기준(200 ms)에 닿습니다.
        let over = RereadOutcome { generation: 2, time_budgeted: true, stopped_reason: Some("miss_time_budget"), charged_ms: 2_500, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &over, 0), OutcomeVerdict::Pause("miss_time_budget"));
        assert!(!play.reread.miss_time.ready());
        let doubled = play.reread.consecutive_pauses;
        let first = play.reread.begin_budget_pause(0);
        assert_eq!(first, (200 + 510) * 1000 / 20, "-510 ms 에서 200 ms 까지 1초에 20 ms 씩 채움");
        assert_eq!(play.reread.begin_budget_pause(0), first, "대기 시간을 두 배로 늘리지 않음");
        assert_eq!((play.reread.consecutive_pauses, play.reread.time_waits), (doubled, 2));
        play.reread.miss_time.refill(first);
        assert!(play.reread.miss_time.ready());
    }

    #[test]
    fn r4_a_budget_wait_resumes_at_200_ms_even_with_a_high_read_rate_but_an_ordinary_pause_does_not() {
        let dir = temp_dir("budget_resume");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_round(&dir, &stop);
        let mut play = engine.play.take().unwrap();
        play.load.record(0, 1 << 40, 1000); // 게임 읽기 속도가 매우 높은 상태
                                            // 같은 읽기 속도에서 일반 일시 중지는 기한이 지나도 재개를 미룹니다.
        play.reread.begin_pause("oplock_not_granted_for_most_files", 0);
        let ordinary_at = play.reread.resume_at_ms;
        engine.resume_reread_if_ready(&plan, &mut play, ordinary_at);
        assert!(play.reread.is_paused() && !play.reread.stopped, "읽기 속도가 높으면 일반 일시 중지는 유지됨");
        // 한도가 -510 ms 까지 내려간 한도 대기: 200 ms 에 닿기 1 ms 전에는 재개하지 않고, 닿으면 읽기 속도와 관계없이 재개합니다.
        play.reread.end_pause(ordinary_at);
        play.reread.miss_time.charge(2_000 + 510);
        let wait = play.reread.begin_budget_pause(0);
        assert_eq!(wait, 35_500);
        engine.resume_reread_if_ready(&plan, &mut play, wait - 1);
        assert!(play.reread.is_paused(), "200 ms 직전에는 재개하지 않음");
        play.reread.miss_time.refill(wait);
        engine.resume_reread_if_ready(&plan, &mut play, wait);
        assert!(!play.reread.is_paused() && !play.reread.stopped, "200 ms 에 닿으면 재개");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_round_that_ends_with_budget_left_does_not_wait_and_one_that_spends_it_does() {
        let dir = temp_dir("budget_enter");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_round(&dir, &stop);
        let done = |generation, charged_ms| RereadOutcome { generation, time_budgeted: true, charged_ms, ..RereadOutcome::default() };
        engine.play.as_mut().unwrap().reread.ticket = ticket(1);
        engine.apply_reread_outcome(done(1, 1_850), 1_000); // 150 ms 남음: 재개 기준보다 적어도 기다리지 않음
        assert!(!engine.play.as_ref().unwrap().reread.is_paused());
        engine.play.as_mut().unwrap().reread.ticket = ticket(2);
        engine.apply_reread_outcome(done(2, 200), 1_000); // 한도를 다 씀
        assert_eq!(engine.play.as_ref().unwrap().reread.last_pause_reason.as_deref(), Some("miss_time_budget"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_search_result_excludes_the_older_candidates_and_is_counted_in_the_record() {
        let mut play = bare_play("g");
        play.reread.started = true;
        let old = [Range { file: 0, offset: 0, length: 2 * MIB, grade: 1 }, Range { file: 0, offset: 2 * MIB, length: MIB, grade: 1 }];
        let outcome = RereadOutcome { generation: 1, searched: true, search_steps: 3, search_excluded: old.to_vec(), miss_bytes: 8192, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &outcome, 0), OutcomeVerdict::Continue);
        assert_eq!(play.reread.excluded_ranges, old);
        assert_eq!(play.reread.miss_window, [(0, 8192)], "탐색이 디스크로 요청한 양도 최근 600초 합계에 셈");
        sync_reread_record(&mut play);
        assert_eq!((play.record.reread_search_count, play.record.reread_search_excluded_bytes, play.record.reread_search_disk_bytes), (Some(1), Some(3 * MIB), Some(8192)));
        assert!(reread_summary(&play.reread).contains("boundary searches 1x excluded 3 MiB"));
    }

    #[test]
    fn r4_pauses_when_rh_is_rejected_for_most_files_in_a_round() {
        let mut play = bare_play("g");
        play.reread.started = true;
        let outcome = RereadOutcome { generation: 9, opened_files: 3, oplock_rejected: 2, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &outcome, 0), OutcomeVerdict::Pause("oplock_not_granted_for_most_files"));
    }

    #[test]
    fn r4_the_open_failure_limit_and_the_miss_request_limit_pause_the_play() {
        let mut play = bare_play("g");
        play.reread.started = true;
        let failures = RereadOutcome { generation: 1, stopped_reason: Some("play_open_failure_limit"), stop_play: true, open_failures: 3, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &failures, 0), OutcomeVerdict::Pause("play_open_failure_limit"));
        play.reread.resume(60_000);
        assert_eq!((play.reread.open_failures, play.reread.open_failures_base), (3, 3), "재개 뒤 열기 실패 상한은 재개 이후로 셈");
        let budget = RereadOutcome { generation: 2, stopped_reason: Some("play_miss_budget"), stop_play: true, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &budget, 60_000), OutcomeVerdict::Pause("miss_request_budget_16_mib"));
    }

    #[test]
    fn r4_unconfirmed_completion_beats_a_slow_cancel_and_stops_the_whole_play() {
        let mut play = bare_play("g");
        play.reread.started = true;
        let both = RereadOutcome { generation: 1, stopped_reason: Some("unconfirmed_io_completion"), stop_play: true, cancel_wait_max_ms: 500.0, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &both, 0), OutcomeVerdict::Stop("unconfirmed_io_completion"));
        assert!(!play.reread.is_paused());
    }

    #[test]
    fn r4_the_pause_wait_grows_to_600_s_and_a_round_with_cache_hits_resets_it() {
        let mut play = bare_play("g");
        play.reread.started = true;
        let waits: Vec<u64> = (0..6).map(|i| play.reread.begin_pause("cancel_completion_over_100ms", i)).collect();
        assert_eq!(waits, [60_000, 120_000, 240_000, 480_000, 600_000, 600_000]);
        assert_eq!(play.reread.pause_count, 6);
        let hit = RereadOutcome { generation: 1, cache_hits: GUARDED_READ_BYTES, ..RereadOutcome::default() };
        assert_eq!(absorb_and_pause(&mut play, &hit, 0), OutcomeVerdict::Continue);
        assert_eq!(play.reread.begin_pause("consecutive_miss_ranges_again_within_30_s", 0), 60_000);
        let no_hit = RereadOutcome { generation: 2, ..RereadOutcome::default() };
        absorb_and_pause(&mut play, &no_hit, 0);
        assert_eq!(play.reread.begin_pause("consecutive_miss_ranges_again_within_30_s", 0), 120_000, "적중 없는 회차는 되돌리지 않음");
    }

    #[test]
    fn r4_resume_keeps_the_play_totals_and_adds_up_the_paused_time() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.excluded_files.insert(4);
        play.reread.rounds = 3;
        play.reread.begin_pause("consecutive_miss_ranges_again_within_30_s", 10_000);
        assert!(play.reread.is_paused() && play.reread.resume_at_ms == 70_000);
        play.reread.resume(75_000);
        assert!(!play.reread.is_paused());
        assert_eq!((play.reread.pause_count, play.reread.resume_count, play.reread.paused_total_ms), (1, 1, 65_000));
        assert_eq!((play.reread.excluded_files.len(), play.reread.rounds), (1, 3));
        sync_reread_record(&mut play);
        assert_eq!((play.record.reread_pause_count, play.record.reread_resume_count, play.record.reread_paused_seconds), (Some(1), Some(1), Some(65.0)));
        assert_eq!(play.record.reread_last_pause_reason.as_deref(), Some("consecutive_miss_ranges_again_within_30_s"));
    }

    #[test]
    fn r5_reads_since_the_first_sample_that_saw_the_game_count_even_when_the_start_is_handled_later() {
        let (_tx, rx) = channel();
        let mut world = World::new(Instant::now(), rx);
        let started = [Event::PlayStarted { game: "g".into(), started_ms: 0, ambiguous: false }];
        world.carry_start_load(&[], 500, 100 * MIB, 500); // 시작 사건 전의 표본은 세지 않음
        assert!(world.start_load.is_none());
        world.carry_start_load(&started, 1000, 90 * MIB, 500); // 게임이 실행 중이 아닐 때의 읽기 도중 발견: 이미 80 MiB 초과
        world.carry_start_load(&[], 1500, MIB, 500); // 다음 표본의 증가량은 작음
        assert!(world.start_load.take().unwrap().big_read_started());
        world.carry_start_load(&[], 2000, 100 * MIB, 500); // 사건을 처리한 뒤에는 모으지 않음
        assert!(world.start_load.is_none());
    }

    const EXAMPLE: &[u8] = include_bytes!("../tests/data/plan_v3_example.json");

    fn example_plan() -> Arc<Plan> {
        Arc::new(crate::plan::parse(EXAMPLE).unwrap())
    }

    fn log_text(engine: &Engine) -> String {
        std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default()
    }

    /// 계획 파일의 한 값만 바꾼 내용 (바꾼 값의 자리수가 달라 길이도 바뀜).
    fn plan_bytes_with(from: &str, to: &str) -> Vec<u8> {
        String::from_utf8(EXAMPLE.to_vec()).unwrap().replacen(from, to, 1).into_bytes()
    }

    #[test]
    fn r1_a_restamp_or_a_generation_only_change_does_not_stop_a_walk_but_a_changed_set_config_or_broken_file_does() {
        let dir = temp_dir("restamp");
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, EXAMPLE).unwrap();
        let mut file = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = file.read() else { panic!("plan should read") };
        let (_tx, rx) = channel();
        let mut world = World::new(Instant::now().checked_sub(Duration::from_secs(5)).unwrap(), rx);

        // 옛 서비스가 시각만 새로 찍음: 멈추지 않고, 새로 찍힌 시각은 다음 계획 파일 읽기가 캐시에서 받음
        std::fs::write(&path, plan_bytes_with("134090208000000000", "1340902080000000000")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(!world.plan_dirty);
        assert!(matches!(file.read(), PlanRead::Ok(p) if p.generation == 7 && p.stamped_at_filetime == 1_340_902_080_000_000_000));
        world.last_stamp_ms = 0;
        world.watch_plan_stamp(&mut file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(!world.plan_dirty);

        // 세대만 바뀜 (아래 쓰기들은 바로 앞에 읽은 파일과 길이가 다르게 둠: 수정 시각이 같은 눈금에 찍혀도 변경으로 보이게)
        world.last_stamp_ms = 0;
        std::fs::write(&path, plan_bytes_with("\"generation\": 7", "\"generation\": 800")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(!world.plan_dirty, "세대만 바뀌고 그 게임의 내용이 같으면 멈추지 않음");
        assert!(matches!(file.read(), PlanRead::Ok(p) if p.generation == 800), "다시 읽은 새 세대는 다음 계획 파일 읽기가 캐시에서 받음");

        // 세대는 같지만 범위 목록이 달라짐 (지문이 바뀜)
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        std::fs::write(&path, plan_bytes_with("134090150000000000", "1340901500000000000")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(world.plan_dirty);

        // 설정 표시가 바뀜
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        std::fs::write(&path, plan_bytes_with("\"length\": 12034", "\"length\": 1203456")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(world.plan_dirty);

        // 읽을 수 없음
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        std::fs::write(&path, b"nope").unwrap();
        world.watch_plan_stamp(&mut file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(world.plan_dirty);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r9_a_game_that_starts_in_the_same_sample_as_its_update_process_is_not_touched() {
        let dir = temp_dir("start_update");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        engine.plan_active = true;
        engine.world.pending.push_back(Event::PlayStarted { game: "Call of Duty".into(), started_ms: 0, ambiguous: false });
        engine.world.pending.push_back(Event::UpdateProcessStarted { game: "Call of Duty".into() });
        engine.handle_pending(0, &plan);
        let play = engine.play.as_ref().unwrap();
        assert_eq!(play.record.no_action_reason.as_deref(), Some("update_or_file_change_pause"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r2_a_launcher_start_asks_for_a_lift_once_per_game_and_pauses_nothing_even_with_an_update_process_event() {
        let dir = temp_dir("launcher");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        engine.warm_requests.clear();
        for event in [
            Event::LauncherStarted { game: "Call of Duty".into() },
            Event::LauncherStarted { game: "Call of Duty".into() },
            Event::UpdateProcessStarted { game: "Call of Duty".into() },
            Event::LauncherStarted { game: "Call of Duty".into() },
        ] {
            engine.world.pending.push_back(event);
        }

        engine.handle_pending(0, &plan);
        assert_eq!(engine.warm_requests.iter().filter_map(|request| request.game.as_deref()).collect::<Vec<_>>(), ["Call of Duty"]);
        assert!(engine.pause_until_ms.is_empty() && !engine.paused("Call of Duty", 0));
        assert_eq!(log_text(&engine).matches("launcher started").count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r2_launcher_events_for_two_games_in_one_batch_keep_both_requests() {
        let dir = temp_dir("launcher_two");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let mut v: serde_json::Value = serde_json::from_slice(EXAMPLE).unwrap();
        v["games"][1]["set"] = v["games"][0]["set"].clone();
        v["games"][1]["allow"]["idle_warm"] = serde_json::json!(true);
        v["games"][1]["last_play_end_filetime"] = serde_json::json!(134090200000000000u64);
        let plan = Arc::new(crate::plan::parse(v.to_string().as_bytes()).unwrap());
        engine.warm_requests.clear();
        for game in ["Call of Duty", "VALORANT", "Call of Duty", "VALORANT"] {
            engine.world.pending.push_back(Event::LauncherStarted { game: game.into() });
        }

        engine.handle_pending(0, &plan);
        let log = log_text(&engine);
        assert_eq!((log.matches("Call of Duty: launcher started").count(), log.matches("VALORANT: launcher started").count()), (1, 1));
        assert_eq!(engine.warm_requests.iter().filter_map(|request| request.game.as_deref()).collect::<Vec<_>>(), ["Call of Duty", "VALORANT"]);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r2_a_launcher_of_a_game_without_a_lift_set_leaves_no_request_and_no_log_line() {
        let dir = temp_dir("launcher_noset");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        engine.warm_requests.clear();
        engine.world.pending.push_back(Event::LauncherStarted { game: "VALORANT".into() });
        engine.handle_pending(0, &plan);
        assert!(engine.warm_requests.is_empty());
        assert!(!log_text(&engine).contains("launcher started"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 아직 아무것도 하지 않은 플레이 (그 게임 이름으로).
    /// 계획의 모든 범위를 이번 실행에서 예열한 것으로 둡니다.
    fn allow_all(play: &mut PlayState, set: &SetData) {
        for range in set.ranges.iter().chain(&set.match_ranges) {
            if let Some(file) = set.files.get(range.file) {
                insert_interval(play.reread.prewarmed.entry(file.file_ref).or_default(), 0, file.length);
            }
        }
    }

    fn bare_play(game: &str) -> PlayState {
        PlayState {
            game: game.into(),
            load: LoadMonitor::default(),
            record: PlayRecord { game: game.into(), ..PlayRecord::default() },
            set_fingerprint: None,
            plan_config_stamp: None,
            update_started: false,
            files_changed: false,
            low_memory: None,
            start_retry_after_load: false,
            reread: RereadPlayState::default(),
        }
    }

    #[test]
    fn wait_logs_are_per_game_and_reason_and_repeat_at_most_every_ten_minutes() {
        let dir = temp_dir("wait_log");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.note_wait(WaitAction::Lift, "A", WaitReason::DiskBusy(BusyCause::OtherIo), 0, 0, 1);
        engine.note_wait(WaitAction::Lift, "A", WaitReason::DiskBusy(BusyCause::OtherIo), 0, 5 * 60_000, 2);
        engine.note_wait(WaitAction::Lift, "A", WaitReason::DiskUnknown, 0, 5 * 60_000, 3);
        let before = log_text(&engine);
        assert_eq!(before.matches("A: lifting waits (disk_busy").count(), 1);
        assert_eq!(before.matches("A: lifting waits (disk_unknown").count(), 1);

        engine.note_wait(WaitAction::Lift, "A", WaitReason::DiskBusy(BusyCause::OtherIo), 0, 10 * 60_000, 4);
        engine.finish_wait(WaitAction::Lift, "A", 10 * 60_000 + 1);
        let after = log_text(&engine);
        assert_eq!(after.matches("A: lifting waits (disk_busy").count(), 2);
        assert!(after.contains("lifting starts after waiting") && after.contains("retries 4"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_waiting_lift_request_survives_another_games_request_and_starts_once_the_disk_is_free() {
        let dir = temp_dir("wait_request");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.warm_requests.clear();
        let (a, b) = (Some("A".to_string()), Some("B".to_string()));
        engine.enqueue_warm(a.clone(), 0);
        engine.defer_warm_request(&a, "A", WaitReason::DiskBusy(BusyCause::OtherIo), 0, BUSY_RETRY_MS);
        engine.defer_warm_request(&a, "A", WaitReason::DiskBusy(BusyCause::OtherIo), BUSY_RETRY_MS, BUSY_RETRY_MS);

        assert!(engine.enqueue_warm(b.clone(), 2 * BUSY_RETRY_MS), "다른 게임의 새 요청이 앞 요청을 덮지 않음");
        assert_eq!(engine.warm_requests.iter().map(|request| request.game.clone()).collect::<Vec<_>>(), [a.clone(), b.clone()]);

        engine.begin_warm_request(&a, "A", 2 * BUSY_RETRY_MS);
        engine.finish_warm_request(&a, "A");
        assert_eq!(engine.warm_requests.iter().map(|request| request.game.clone()).collect::<Vec<_>>(), [b]);
        let log = log_text(&engine);
        assert_eq!(log.matches("A: lifting waits (disk_busy").count(), 1);
        assert_eq!(log.matches("A: lifting starts after waiting (disk_busy (other_io), waited 120 s, retries 2)").count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 예제 계획 파일의 첫 게임에 게임이 실행 중이 아닐 때만 예열하는 파일 하나(범위 [0, 0, 4096])를 더한 계획 파일.
    fn plan_with_idle_only_file() -> Plan {
        let mut v: serde_json::Value = serde_json::from_slice(EXAMPLE).unwrap();
        v["games"][0]["set"]["idle_only"] = serde_json::json!({
            "files": [{"path": r"D:\SteamLibrary\steamapps\common\Call of Duty\sp26\cache.bin", "file_ref": "0x0005000000020001", "length": 1_073_741_824u64, "mtime_filetime": 1u64, "hold": false}],
            "ranges": [[0, 0, 4096]]
        });
        crate::plan::parse(v.to_string().as_bytes()).unwrap()
    }

    #[test]
    fn idle_only_a_change_to_an_idle_only_file_pauses_only_its_lift_and_never_stops_the_reread_of_the_play() {
        let dir = temp_dir("idle_only_change");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = plan_with_idle_only_file();
        let set = plan.games[0].set.as_ref().unwrap();
        let (idle_path, set_path) = (normalize_path(&set.idle.files[0].path), normalize_path(&set.files[0].path));
        let mut play = bare_play("Call of Duty");
        play.reread.started = true;
        engine.play = Some(play);
        engine.changes_tx.send(Notice::IdleChanged { game: "Call of Duty".into(), files: vec![idle_path.clone()], epoch: 0 }).unwrap();
        engine.process_changes(1000);
        let play = engine.play.as_ref().unwrap();
        assert!(!play.reread.stopped && !play.files_changed, "유휴 전용 파일의 변경은 다시 읽기를 건드리지 않음");
        assert!(engine.world.changed.is_empty() && !engine.paused("Call of Duty", 1000));
        let lift = set.lift_set();
        assert_eq!(engine.paused_files("Call of Duty", &lift, 1000), HashSet::from([1]), "올리기 집합에서 그 파일만 쉼");
        assert!(engine.paused_files("Call of Duty", &lift, 1000 + UPDATE_PAUSE_MS).is_empty(), "30분 뒤에는 풀림");
        assert!(!engine.live_set("Call of Duty", &lift, 1000).files[1].in_roots && engine.live_set("Call of Duty", &lift, 1000).files[0].in_roots);
        // 같은 쪽에서 기존 범위 목록 파일이 바뀌면 지금처럼 다시 읽기가 멈춤
        engine.changes_tx.send(Notice::Changed { game: "Call of Duty".into(), files: vec![set_path], epoch: 0 }).unwrap();
        engine.process_changes(2000);
        assert!(engine.play.as_ref().unwrap().reread.stopped);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_probe_retry_interval_is_the_same_as_the_disk_retry_interval_of_the_lift() {
        assert_eq!(PROBE_RETRY_MS, BUSY_RETRY_MS);
    }

    #[test]
    fn idle_only_a_change_notice_during_a_walk_skips_that_file_and_not_the_others() {
        let dir = temp_dir("idle_only_walk");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = plan_with_idle_only_file();
        let lift = plan.games[0].set.as_ref().unwrap().lift_set();
        let idle_path = normalize_path(&lift.files[1].path);
        let disks = vec!["disk 1".to_string()];
        {
            let mut check = engine.walk_check(&plan, "Call of Duty", &disks, ReadKind::Background);
            check.idle_from = Some(1);
            check.idle_paths = vec![idle_path.clone()];
            assert!(!check.file_interrupted(0) && !check.file_interrupted(1));
            assert_eq!(check.before_open(0), OpenGate::Open, "기존 범위의 파일은 표본을 새로 뜨지 않고 그냥 엶");
        }
        engine.changes_tx.send(Notice::IdleChanged { game: "Call of Duty".into(), files: vec![idle_path], epoch: engine.world.watch_epoch }).unwrap();
        let mut check = engine.walk_check(&plan, "Call of Duty", &disks, ReadKind::Background);
        check.idle_from = Some(1);
        check.idle_paths = vec![normalize_path(&lift.files[1].path)];
        assert!(check.file_interrupted(1) && !check.file_interrupted(0));
        assert_eq!(check.before_open(1), OpenGate::Skip(SkipReason::FileChanged), "바뀐 유휴 전용 파일은 이 순회에서 다시 열지 않음");
        drop(check);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn idle_only_the_idle_file_is_opened_only_after_a_fresh_process_sample_shows_no_game() {
        let dir = temp_dir("idle_only_open");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = plan_with_idle_only_file();
        let disks = vec!["disk 1".to_string()];
        let mut check = engine.walk_check(&plan, "Call of Duty", &disks, ReadKind::Background);
        check.idle_from = Some(1);
        check.idle_paths = vec!["x".into()];
        let gate = check.before_open(1);
        drop(check);
        // 등록 게임이 실행 중이 아닌 PC 에서는 새 표본이 완전해 열고, 표본을 수집할 수 없으면 건너뜀. 어느 쪽이든 게임이 실행 중이 아니라는 새 표본 없이는 열지 않음.
        assert!(matches!(gate, OpenGate::Open | OpenGate::Skip(SkipReason::ProcessSampleUnavailable) | OpenGate::Stop(_)), "{gate:?}");
        if gate == OpenGate::Open {
            assert!(engine.world.tracker.observed(), "열기 직전에 뜬 새 표본이 추적기에 반영됐어야 함");
        }
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn idle_only_a_notice_from_an_older_watch_generation_is_handled_as_a_set_file_change_not_as_an_idle_only_one() {
        let (tx, rx) = channel();
        let mut world = World::new(Instant::now(), rx);
        world.watch_epoch = 2;
        tx.send(Notice::IdleChanged { game: "a".into(), files: vec!["x".into()], epoch: 2 }).unwrap();
        tx.send(Notice::IdleChanged { game: "b".into(), files: vec!["x".into()], epoch: 1 }).unwrap();
        world.drain_notices();
        assert_eq!(world.idle_changed["a"], HashSet::from(["x".to_string()]));
        assert!(!world.changed.contains_key("a"));
        assert!(!world.idle_changed.contains_key("b"));
        assert_eq!(world.changed["b"], ChangeScope::Files(HashSet::from(["x".to_string()])), "옛 세대의 유휴 전용 알림은 기존 방식의 파일 변경");
    }

    #[test]
    fn idle_only_ranges_never_become_reread_candidates_or_probe_samples() {
        let plan = plan_with_idle_only_file();
        let with_idle = plan.games[0].set.clone().unwrap();
        assert!(!with_idle.idle.ranges.is_empty());
        let without_idle = SetData { idle: Default::default(), ..with_idle.clone() };
        let play = bare_play("Call of Duty");
        assert_eq!(reread_candidates(&play, &with_idle), reread_candidates(&play, &without_idle));
        assert_eq!(pick_samples(&with_idle.warm_set(), 64, 0), pick_samples(&without_idle.warm_set(), 64, 0));
        assert!(with_idle.warm_set().files.len() == 1 && with_idle.lift_set().files.len() == 2);
    }

    #[test]
    fn r8_notices_with_paths_are_merged_per_game_and_a_notice_without_paths_or_a_failed_watch_covers_the_whole_game() {
        let (tx, rx) = channel();
        let mut world = World::new(Instant::now(), rx);
        let changed = |game: &str, files: &[&str]| Notice::Changed { game: game.into(), files: files.iter().map(|f| f.to_string()).collect(), epoch: 0 };
        tx.send(changed("a", &["x"])).unwrap();
        tx.send(changed("a", &["y", "x"])).unwrap();
        tx.send(changed("b", &["x"])).unwrap();
        tx.send(changed("b", &[])).unwrap(); // 경로를 모르는 알림 (버퍼 넘침)
        tx.send(changed("c", &[])).unwrap();
        tx.send(changed("c", &["x"])).unwrap(); // 게임 전체가 파일 몇 개를 포함함
        tx.send(Notice::WatchFailed("d".into())).unwrap();
        world.drain_notices();
        assert_eq!(world.changed["a"], ChangeScope::Files(HashSet::from(["x".to_string(), "y".to_string()])));
        assert_eq!((&world.changed["b"], &world.changed["c"], &world.changed["d"]), (&ChangeScope::Game, &ChangeScope::Game, &ChangeScope::Game));
        assert!(world.unwatched.contains("d") && !world.unwatched.contains("a"));
    }

    #[test]
    fn r9_a_failed_watch_marks_the_game_unwatched_and_both_kinds_of_notice_mark_it_changed() {
        let (tx, rx) = channel();
        let mut world = World::new(Instant::now(), rx);
        tx.send(Notice::Changed { game: "a".into(), files: vec!["x".into()], epoch: 0 }).unwrap();
        tx.send(Notice::WatchFailed("b".into())).unwrap();
        world.drain_notices();
        assert!(world.changed.contains_key("a") && world.changed.contains_key("b"));
        assert!(world.unwatched.contains("b") && !world.unwatched.contains("a"));
    }

    #[test]
    fn r9_expired_file_pauses_and_games_gone_from_the_plan_are_dropped_from_the_pause_list() {
        let dir = temp_dir("prune");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        engine.pause_files_until_ms.insert("Call of Duty".into(), HashMap::from([("a".to_string(), 1000), ("b".to_string(), 5000)]));
        engine.pause_files_until_ms.insert("VALORANT".into(), HashMap::from([("c".to_string(), 1000)]));
        engine.pause_files_until_ms.insert("Gone Game".into(), HashMap::from([("d".to_string(), 9000)]));
        engine.prune_file_pauses(&plan, 1000);
        assert_eq!(engine.pause_files_until_ms.len(), 1, "만료된 항목만 든 게임과 지시 파일에 없는 게임은 사라짐");
        assert_eq!(engine.pause_files_until_ms["Call of Duty"], HashMap::from([("b".to_string(), 5000)]));
        engine.prune_file_pauses(&plan, 5000);
        assert!(engine.pause_files_until_ms.is_empty());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r7_a_plan_file_that_changed_or_lost_its_prewarm_permission_after_it_was_read_does_not_start_the_re_read_of_this_play() {
        let dir = temp_dir("start_recheck");
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, EXAMPLE).unwrap();
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let PlanRead::Ok(plan) = engine.plan_file.read() else { panic!("plan should read") };
        engine.plan_active = true;
        // 읽은 뒤 허락이 꺼진 계획이 게시됨 (1초 확인 주기를 기다리지 않고 시작 직전에 봄)
        std::fs::write(&path, plan_bytes_with("\"idle_warm\": true, \"start_touch\": true", "\"idle_warm\": false, \"start_touch\": true")).unwrap();
        engine.on_play_started(&plan, "Call of Duty", 0, 0, false);
        let play = engine.play.as_ref().unwrap();
        assert_eq!(play.record.no_action_reason.as_deref(), Some("plan_file_changed_at_start"));
        assert!(engine.world.plan_dirty, "다음 걸음이 바로 다시 읽음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r9_a_game_without_disk_numbers_is_not_touched_because_its_read_budget_cannot_be_charged() {
        let dir = temp_dir("start_nodisk");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let mut plan = (*example_plan()).clone();
        plan.games[0].disk_numbers.clear();
        engine.plan_active = true;
        engine.on_play_started(&Arc::new(plan), "Call of Duty", 0, 0, false);
        assert_eq!(engine.play.as_ref().unwrap().record.no_action_reason.as_deref(), Some("game_disk_unknown"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 한 디스크를 쓰는 예열할 수 있는 게임 둘: VALORANT 가 가장 최근에 한 게임입니다.
    fn two_game_plan() -> Arc<Plan> {
        let mut v: serde_json::Value = serde_json::from_slice(EXAMPLE).unwrap();
        v["games"][1]["set"] = v["games"][0]["set"].clone();
        v["games"][1]["allow"]["idle_warm"] = serde_json::json!(true);
        v["games"][1]["last_play_end_filetime"] = serde_json::json!(134090200000000000u64);
        Arc::new(crate::plan::parse(v.to_string().as_bytes()).unwrap())
    }

    #[test]
    fn a_game_request_goes_before_the_general_one_and_a_waiting_game_is_left_out_of_the_probe() {
        let dir = temp_dir("warm_order");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        let cod = Some("Call of Duty".to_string());
        engine.warm_requests.clear();
        engine.enqueue_warm(None, 0);
        engine.enqueue_warm(cod.clone(), 0);
        assert_eq!(engine.warm_candidate(&plan, 0), Some((0, 0)), "게임 요청이 일반 요청(가장 최근 게임 VALORANT)보다 먼저");

        engine.defer_warm_request(&cod, "Call of Duty", WaitReason::DiskBusy(BusyCause::OtherIo), 0, BUSY_RETRY_MS);
        assert_eq!(engine.warm_candidate(&plan, 1000), Some((1, 1)), "게임 요청이 기다리는 동안은 기한이 된 일반 요청");

        engine.warm_requests.retain(|request| request.game.is_some());
        let (_, waiting) = engine.warm_candidate(&plan, 1000).unwrap();
        assert_eq!(waiting, 0, "기다리는 요청의 게임도 알려 줌");
        assert_eq!(probe_order(&plan, &|_| true), [1, 0], "빠짐 확인 순서: 가장 최근에 한 VALORANT 가 먼저");
        assert_ne!(Some(waiting), probe_order(&plan, &|_| true).first().copied(), "기다리는 게임은 호출 쪽에서 회차 안에서 건너뜀");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn several_waiting_game_requests_go_before_play_first_then_by_the_most_recent_play() {
        let dir = temp_dir("warm_recency");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        engine.enqueue_warm(Some("Call of Duty".to_string()), 0); // 먼저 들어온 요청
        engine.enqueue_warm(Some("VALORANT".to_string()), 0);
        assert_eq!(engine.warm_candidate(&plan, 0), Some((1, 1)), "대기열에 늦게 들어와도 더 최근에 플레이한 VALORANT 가 먼저");
        engine.mark_before_play("Call of Duty");
        assert_eq!(engine.warm_candidate(&plan, 0), Some((0, 0)), "플레이 직전 요청이 가장 먼저");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_new_plan_is_always_applied_by_the_engine_even_when_the_game_in_progress_is_unchanged() {
        let dir = temp_dir("generation_applied");
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, EXAMPLE).unwrap();
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.check_plan(0, filetime_now());
        assert_eq!(engine.plan.as_ref().map(|plan| plan.generation), Some(7));
        let plan = engine.plan.clone().unwrap();
        engine.warm_requests.clear();
        // 다른 게임(VALORANT)의 허락만 바뀐 새 세대를 대상 게임(Call of Duty)의 검사가 읽어 둠: 그 게임은 멈추지 않지만 바뀐 게임의 검사는 그 변경을 놓치지 않음
        let changed = String::from_utf8(EXAMPLE.to_vec()).unwrap().replacen("\"generation\": 7", "\"generation\": 800", 1).replacen("\"idle_warm\": false", "\"idle_warm\": true", 1);
        std::fs::write(&path, changed).unwrap();
        engine.world.plan_dirty = false;
        engine.world.recheck_plan_stamp(&mut engine.plan_file, &plan, "Call of Duty", PLAN_MAX_BYTES);
        assert!(!engine.world.plan_dirty, "대상 게임의 내용이 같으면 세대만 달라도 멈추지 않음");
        engine.world.recheck_plan_stamp(&mut engine.plan_file, &plan, "VALORANT", PLAN_MAX_BYTES);
        assert!(engine.world.plan_dirty, "이미 읽어 둔 새 계획이어도 바뀐 게임에는 적용 전 계획을 쓰지 않음");
        // 엔진은 새 세대를 적용하고 지금처럼 다시 시작함
        engine.check_plan(60_000, filetime_now());
        assert_eq!(engine.plan.as_ref().map(|plan| plan.generation), Some(800));
        assert!(engine.warm_requests.iter().any(|request| request.game.is_none()));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn several_waiting_requests_skip_one_that_cannot_run_now_and_pick_among_the_rest() {
        let dir = temp_dir("warm_skip");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        engine.enqueue_warm(Some("Call of Duty".to_string()), 0);
        engine.enqueue_warm(Some("VALORANT".to_string()), 0);
        assert_eq!(engine.warm_candidate_excluding(&plan, 0, &[]), Some((1, 1)));
        assert_eq!(engine.warm_candidate_excluding(&plan, 0, &[1]), Some((0, 0)), "실행할 수 없는 요청을 건너뛰면 다른 요청이 선택됨");
        assert_eq!(engine.warm_candidate_excluding(&plan, 0, &[0, 1]), None);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_new_generation_keeps_a_launcher_request_and_drops_one_whose_game_lost_its_lift_set() {
        let dir = temp_dir("generation_keeps_launcher");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        engine.world.pending.push_back(Event::LauncherStarted { game: "Call of Duty".into() });
        engine.handle_pending(0, &plan);

        engine.on_new_generation(&plan);
        assert_eq!(engine.warm_requests.iter().map(|request| request.game.as_deref()).collect::<Vec<_>>(), [Some("Call of Duty"), None], "런처 요청이 남고 일반 요청이 새로 생김");

        let mut without_set = (*plan).clone();
        without_set.games[0].set = None;
        engine.on_new_generation(&without_set);
        assert_eq!(engine.warm_requests.iter().map(|request| request.game.as_deref()).collect::<Vec<_>>(), [None]);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_finished_lift_also_ends_the_other_requests_that_resolve_to_the_same_game() {
        let dir = temp_dir("lift_done_requests");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        let (cod, valorant) = (Some("Call of Duty".to_string()), Some("VALORANT".to_string()));
        let requests = |engine: &Engine| engine.warm_requests.iter().map(|request| request.game.clone()).collect::<Vec<_>>();

        // 게임 요청으로 올렸고 일반 요청은 다른 게임(VALORANT)을 고름: 그 게임 요청만 끝남
        engine.warm_requests.clear();
        engine.enqueue_warm(None, 0);
        engine.enqueue_warm(cod.clone(), 0);
        engine.finish_lifted_requests(&plan, 0, &cod, 10);
        assert_eq!(requests(&engine), [None]);

        // 일반 요청으로 VALORANT 를 올렸으면 그 게임의 게임 요청도 끝남
        engine.enqueue_warm(valorant.clone(), 0);
        engine.enqueue_warm(cod.clone(), 0);
        engine.finish_lifted_requests(&plan, 1, &None, 10);
        assert_eq!(requests(&engine), [cod.clone()]);

        // 게임 요청으로 VALORANT 를 올렸고 일반 요청도 VALORANT 를 고르므로 둘 다 끝남
        engine.enqueue_warm(None, 0);
        engine.enqueue_warm(valorant.clone(), 0);
        engine.finish_lifted_requests(&plan, 1, &valorant, 10);
        assert_eq!(requests(&engine), [cod]);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn ending_a_request_clears_that_games_lift_wait_record_and_skip_lines_repeat_at_most_every_ten_minutes() {
        let dir = temp_dir("skip_logs");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let a = Some("A".to_string());
        engine.warm_requests.clear();
        engine.enqueue_warm(a.clone(), 0);
        engine.defer_warm_request(&a, "A", WaitReason::DiskBusy(BusyCause::OtherIo), 0, BUSY_RETRY_MS);
        engine.note_wait(WaitAction::Probe, "A", WaitReason::DiskBusy(BusyCause::OtherIo), 0, 0, 1);
        assert_eq!(engine.wait_logs.len(), 2);
        engine.finish_warm_request(&a, "A");
        assert!(engine.warm_requests.is_empty());
        assert_eq!(engine.wait_logs.keys().map(|key| key.action).collect::<Vec<_>>(), [WaitAction::Probe], "빠짐 확인의 기다림 기록은 그대로");

        for _ in 0..3 {
            engine.log_limited("A", WaitAction::Lift, "daily_budget", "A: lifting skipped, daily_budget");
        }
        engine.log_limited("A", WaitAction::Lift, "disk_unknown", "A: lifting skipped, disk_unknown");
        engine.log_limited("B", WaitAction::Lift, "daily_budget", "B: lifting skipped, daily_budget");
        let log = log_text(&engine);
        assert_eq!((log.matches("A: lifting skipped, daily_budget").count(), log.matches("A: lifting skipped, disk_unknown").count(), log.matches("B: lifting skipped").count()), (1, 1, 1));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn each_disk_busy_cause_leaves_its_own_wait_line() {
        let dir = temp_dir("busy_causes");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        for (game, cause) in [("A", BusyCause::OtherIo), ("B", BusyCause::Observation), ("C", BusyCause::SlowRead), ("D", BusyCause::ObservationFailed)] {
            engine.note_wait(WaitAction::Lift, game, WaitReason::DiskBusy(cause), 0, 0, 1);
        }
        let log = log_text(&engine);
        assert_eq!(log.matches("A: lifting waits (disk_busy (other_io), waited 0 s").count(), 1);
        assert_eq!(log.matches("B: lifting waits (disk_busy (observation), waited 0 s").count(), 1);
        assert_eq!(log.matches("C: lifting waits (disk_busy (slow_read), waited 0 s").count(), 1);
        assert_eq!(log.matches("D: lifting waits (disk_busy (observation_failed), waited 0 s").count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn two_slow_reads_stop_a_walk_as_disk_busy_with_the_slow_read_cause() {
        let dir = temp_dir("slow_read_cause");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        let disks = vec!["disk 1".to_string()];
        let mut check = engine.walk_check(&plan, "Call of Duty", &disks, ReadKind::Background);
        assert_eq!((check.stop_for_read_delay(), check.busy_cause), (None, None));
        check.on_cache_read(false, 65_536, 300.0);
        check.on_cache_read(false, 65_536, 300.0);
        assert_eq!(check.stop_for_read_delay(), Some(StopReason::DiskBusy));
        assert_eq!(check.busy_cause, Some(BusyCause::SlowRead));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_new_generation_and_a_new_day_start_the_probe_round_at_once_and_a_new_day_brings_the_general_request_back() {
        let dir = temp_dir("probe_round_restart");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        assert!(engine.probe_round.due(0), "서비스 시작 때는 바로 시작");
        engine.probe_round.begin(0, vec![0, 1]);
        assert!(!engine.probe_round.due(1000));

        engine.on_new_generation(&plan);
        assert!(engine.probe_round.due(engine.now_ms()), "새 세대에서는 진행 중이던 회차를 버리고 바로 시작");

        // 날이 바뀌면: 예산이 없어 지워진 일반 요청이 다시 생기고 회차가 바로 시작됨 (같은 날이면 아무것도 하지 않음)
        engine.warm_requests.clear();
        engine.probe_round.begin(5_000, vec![1]);
        engine.ledger.day = 7;
        engine.roll_ledger_day(5_000, 7 * 864_000_000_000);
        assert!(engine.warm_requests.is_empty() && !engine.probe_round.due(5_000), "같은 날");
        engine.roll_ledger_day(6_000, 8 * 864_000_000_000);
        assert_eq!(engine.warm_requests.iter().map(|request| request.game.as_deref()).collect::<Vec<_>>(), [None]);
        assert!(engine.probe_round.due(6_000));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_game_found_missing_in_a_probe_is_lifted_before_the_next_game_in_the_round_is_checked() {
        let dir = temp_dir("probe_then_lift");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        engine.probe_round.begin(0, probe_order(&plan, &|_| true));
        assert_eq!(engine.probe_round.take_next(0), Some(1)); // 가장 최근에 한 VALORANT 를 먼저 확인
        engine.enqueue_warm(Some("VALORANT".to_string()), 0); // 점검에서 캐시 미스가 나옴
                                                              // 게임이 실행 중이 아닐 때의 작업은 기한이 된 예열 요청을 먼저 고르므로, 회차의 다음 게임(Call of Duty)은 그 예열 뒤에 점검됨
        assert_eq!(engine.warm_candidate(&plan, 0), Some((0, 1)));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_probe_request_does_not_pull_forward_the_retry_time_of_a_request_that_is_already_waiting() {
        let dir = temp_dir("probe_keeps_retry");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.warm_requests.clear();
        let (a, b) = (Some("Call of Duty".to_string()), Some("VALORANT".to_string()));
        engine.enqueue_warm(a.clone(), 0);
        engine.enqueue_warm(b.clone(), 0);
        engine.defer_warm_request(&a, "Call of Duty", WaitReason::DiskBusy(BusyCause::OtherIo), 0, BUSY_RETRY_MS);
        engine.defer_warm_request(&b, "VALORANT", WaitReason::MemoryLow, 0, NO_MEMORY_RETRY_MS);
        let before: Vec<u64> = engine.warm_requests.iter().map(|request| request.retry_at_ms).collect();

        assert!(!engine.enqueue_warm_from_probe("Call of Duty".to_string(), 10_000));
        assert!(!engine.enqueue_warm_from_probe("VALORANT".to_string(), 10_000));
        assert_eq!(engine.warm_requests.iter().map(|request| request.retry_at_ms).collect::<Vec<_>>(), before, "확인이 기다림을 짧게 하지 않음");
        // 런처 신호와 새 세대는 지금처럼 재시도 시각을 당김
        assert!(!engine.enqueue_warm(a, 10_000));
        assert_eq!(engine.warm_requests[0].retry_at_ms, 10_000);
        // 요청이 없던 게임은 새로 생김
        engine.warm_requests.clear();
        assert!(engine.enqueue_warm_from_probe("Call of Duty".to_string(), 10_000));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_end_of_a_play_schedules_the_probe_round_sixty_seconds_later() {
        let dir = temp_dir("play_end_round");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.probe_round.begin(0, vec![]);
        assert!(!engine.probe_round.due(1000));
        engine.play = Some(bare_play("Call of Duty"));
        let before = engine.now_ms();
        engine.on_play_ended("Call of Duty", 100_000, false);
        assert!(!engine.probe_round.due(before + PLAY_END_PROBE_DELAY_MS - 1), "그 전에는 시작하지 않음");
        assert!(engine.probe_round.due(engine.now_ms() + PLAY_END_PROBE_DELAY_MS), "60초 뒤에는 시작");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn idle_work_checks_a_game_lifts_it_if_a_request_came_and_a_game_that_cannot_start_does_not_hold_the_round() {
        let dir = temp_dir("idle_work_round");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let mut plan = (*two_game_plan()).clone();
        plan.games.iter_mut().for_each(|g| g.disk_numbers.clear()); // 디스크를 열 수 없는 게임: 점검·예열을 시작하지 못함
        let plan = Arc::new(plan);
        engine.plan_active = true;
        engine.world.sample = SampleState::Fresh;
        engine.world.tracker.observe(0, 0, &plan, &[crate::tracker::ProcSample { pid: 1, create_time: 1, name: "unrelated.exe".into(), read_bytes: 0 }]);
        engine.warm_requests.clear();

        engine.idle_work(1_000, &plan); // 회차 시작: 가장 최근에 한 VALORANT 확인 (디스크를 열 수 없어 시작 못함)
        engine.enqueue_warm_from_probe("VALORANT".to_string(), 1_000); // 점검에서 캐시 미스가 나왔다고 가정
        engine.idle_work(2_000, &plan); // 예열 요청이 다음 게임 점검보다 먼저
        engine.idle_work(3_000, &plan); // 시작하지 못한 게임이 회차를 붙잡지 않고 다음 게임(Call of Duty)을 확인
        engine.idle_work(4_000, &plan); // 회차가 끝났으므로 10분 뒤까지 아무것도 하지 않음
        let log = log_text(&engine);
        let at = |needle: &str| log.find(needle).unwrap_or_else(|| panic!("{needle} 줄이 없음: {log}"));
        let (probe_v, lift_v, probe_c) = (at("VALORANT: probe waits (disk_unknown"), at("VALORANT: lifting skipped"), at("Call of Duty: probe waits (disk_unknown"));
        assert!(probe_v < lift_v && lift_v < probe_c, "확인 → 그 게임 올리기 → 다음 게임 확인");
        assert_eq!(log.matches("probe waits").count(), 2);
        assert!(engine.probe_round.due(1_000 + PROBE_EVERY_MS) && !engine.probe_round.due(1_000 + PROBE_EVERY_MS - 1));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_probe_does_not_ask_again_for_a_lift_that_read_nothing_until_the_pause_ends_or_a_new_generation_comes() {
        let dir = temp_dir("no_gain_pause");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.lift_no_gain_until_ms.insert("Call of Duty".to_string(), NO_GAIN_LIFT_PAUSE_MS);
        assert!(!probe_may_request_lift(engine.lift_no_gain_until_ms.get("Call of Duty").copied(), NO_GAIN_LIFT_PAUSE_MS - 1));
        assert!(probe_may_request_lift(engine.lift_no_gain_until_ms.get("Call of Duty").copied(), NO_GAIN_LIFT_PAUSE_MS));
        engine.on_new_generation(&plan);
        assert!(probe_may_request_lift(engine.lift_no_gain_until_ms.get("Call of Duty").copied(), 0), "새 세대는 쉼을 풂");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn control_128_queues_the_latest_prewarmable_game_and_does_nothing_while_a_game_runs() {
        let dir = temp_dir("control_128");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        engine.play = Some(bare_play("Call of Duty"));
        engine.request_prewarm_of_latest_game(&plan, 0);
        assert!(engine.warm_requests.is_empty() && log_text(&engine).contains("a registered game is running"));
        engine.play = None;
        engine.request_prewarm_of_latest_game(&plan, 0);
        assert_eq!(engine.warm_requests.len(), 1);
        assert_eq!(engine.warm_requests[0].game.as_deref(), Some("VALORANT"));
        assert!(log_text(&engine).contains("VALORANT: prewarm requested by control 128"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_only_ranges_prewarmed_to_the_end_in_this_run_are_candidates() {
        let files = vec![crate::plan::SetFile { path: "a".into(), file_ref: 10, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None }];
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 8 * MIB,
            bytes: 4 * MIB,
            files,
            ranges: vec![Range { file: 0, offset: 0, length: 4 * MIB, grade: 4 }],
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        assert!(reread_candidates(&play, &set).is_empty(), "예열 기록이 없으면 후보가 없음");
        insert_interval(play.reread.prewarmed.entry(10).or_default(), MIB, 3 * MIB);
        let candidates = reread_candidates(&play, &set);
        assert_eq!(candidates.iter().map(|c| (c.range.offset, c.range.length)).collect::<Vec<_>>(), [(MIB, 2 * MIB)], "예열한 구간과 겹치는 부분만");
    }

    #[test]
    fn the_available_memory_floor_is_never_below_4096_mib_and_blocks_reads_below_it() {
        let mut plan = (*example_plan()).clone();
        plan.hold_floor_mib = 1024;
        assert_eq!(plan.available_floor_mib(), 4096);
        plan.hold_floor_mib = 8192;
        assert_eq!(plan.available_floor_mib(), 8192);
        assert!(!may_prewarm(Some(4096 + AVAIL_MARGIN_MIB), MIB, 4096), "하한 + 묶음 + 여유 아래에서는 예열하지 않음");
    }

    #[test]
    fn a_before_play_mark_stays_on_its_own_request_and_goes_away_with_it() {
        let dir = temp_dir("read_kinds");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        let kind = |engine: &Engine, request_game: Option<&str>| engine.warm_read_kind(&request_game.map(str::to_string));
        let cod = Some("Call of Duty".to_string());

        // 일반 요청과 캐시 점검에서 온 요청은 배경 읽기
        engine.enqueue_warm(None, 0);
        assert!(engine.enqueue_warm_from_probe("Call of Duty".into(), 0));
        assert_eq!((kind(&engine, None), kind(&engine, Some("Call of Duty"))), (ReadKind::Background, ReadKind::Background));

        // 런처 실행은 같은 게임의 캐시 점검 요청을 하나의 플레이 직전 요청으로 합침. 재시도를 기다리는 동안에도 일반 요청은 그 표시를 가져가지 않음
        engine.world.pending.push_back(Event::LauncherStarted { game: "Call of Duty".into() });
        engine.handle_pending(0, &plan);
        engine.warm_requests.iter_mut().find(|request| request.game == cod).unwrap().retry_at_ms = 99_000;
        assert_eq!((kind(&engine, Some("Call of Duty")), kind(&engine, None), kind(&engine, Some("VALORANT"))), (ReadKind::BeforePlay, ReadKind::Background, ReadKind::Background));

        // 일반 요청이 배경 상한에서 끝나도 플레이 직전 요청은 그대로 남아 플레이 직전으로 읽음
        let disks = vec!["disk 1".to_string()];
        engine.ledger.add_read_to(&disks, BACKGROUND_DAILY_DISK_READ_BYTES, ReadKind::Background);
        assert_eq!(engine.ledger.read_room_and_stop(&disks, kind(&engine, None)), (0, StopReason::BackgroundBudgetExhausted));
        engine.finish_warm_request(&None, "Call of Duty");
        assert_eq!(kind(&engine, Some("Call of Duty")), ReadKind::BeforePlay);
        assert_eq!(engine.ledger.read_room_and_stop(&disks, kind(&engine, Some("Call of Duty"))).0, BACKGROUND_DAILY_DISK_READ_BYTES);

        // 플레이 직전 요청이 끝난 뒤의 다음 요청(캐시 점검에서 온 것)은 다시 배경 읽기
        engine.finish_warm_request(&cod, "Call of Duty");
        assert!(engine.enqueue_warm_from_probe("Call of Duty".into(), 0));
        assert_eq!(kind(&engine, Some("Call of Duty")), ReadKind::Background);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn with_the_background_limit_used_up_a_launcher_and_control_128_request_still_read_and_are_charged_to_the_total_only() {
        const GIB: u64 = 1024 * MIB;
        let dir = temp_dir("read_kinds_budget");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        let disks = vec!["disk 1".to_string()];
        engine.warm_requests.clear();
        engine.ledger.add_read_to(&disks, BACKGROUND_DAILY_DISK_READ_BYTES, ReadKind::Background);
        engine.world.pending.push_back(Event::LauncherStarted { game: "Call of Duty".into() });
        engine.handle_pending(0, &plan);
        engine.request_prewarm_of_latest_game(&plan, 0);
        assert_eq!(engine.warm_requests.iter().map(|request| (request.game.as_deref(), request.before_play)).collect::<Vec<_>>(), [(Some("Call of Duty"), true), (Some("VALORANT"), true)]);

        for game in ["Call of Duty", "VALORANT"] {
            let request_game = Some(game.to_string());
            let kind = engine.warm_read_kind(&request_game);
            assert_eq!(kind, ReadKind::BeforePlay, "{game}");
            let (room, reason) = engine.ledger.read_room_and_stop(&disks, kind);
            assert!(room >= BACKGROUND_DAILY_DISK_READ_BYTES - GIB && reason == StopReason::BudgetExhausted, "{game}: {room} {reason:?}");
            let mut check = engine.walk_check(&plan, game, &disks, kind);
            check.spend.progress(GIB);
        }
        let disk = &engine.ledger.disks["disk 1"];
        assert_eq!((disk.read_bytes_today, disk.background_bytes_today), (BACKGROUND_DAILY_DISK_READ_BYTES + 2 * GIB, BACKGROUND_DAILY_DISK_READ_BYTES), "플레이 직전 읽기는 디스크 합계에만 셈");

        // 같은 시각의 일반 요청은 배경 읽기라 더 읽지 못함
        engine.enqueue_warm(None, 0);
        assert_eq!(engine.ledger.read_room_and_stop(&disks, engine.warm_read_kind(&None)), (0, StopReason::BackgroundBudgetExhausted));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_reread_stopped_by_the_daily_limit_records_which_limit_stopped_it() {
        let disks = vec!["disk 1".to_string()];
        let mut background_full = Ledger::default();
        background_full.add_read_to(&disks, BACKGROUND_DAILY_DISK_READ_BYTES, ReadKind::Background);
        assert_eq!(background_full.read_room_of(&disks, ReadKind::InPlay), DAILY_DISK_READ_BYTES - BACKGROUND_DAILY_DISK_READ_BYTES, "배경 상한만 소진돼도 게임 중 다시 읽기는 남은 양이 있음");
        let mut disk_full = Ledger::default();
        disk_full.add_read_to(&disks, DAILY_DISK_READ_BYTES, ReadKind::BeforePlay);
        assert_eq!(reread_stop_reason(&disk_full, &disks, REREAD_DAILY_BUDGET_REASON), "read_budget_exhausted");
        assert_eq!(reread_stop_reason(&disk_full, &disks, "miss_request_budget_16_mib"), "miss_request_budget_16_mib", "다른 사유는 그대로");
    }

    #[test]
    fn control_128_is_accepted_once_per_minute_per_game_and_does_not_reset_a_waiting_request() {
        let dir = temp_dir("control_128_gap");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = two_game_plan();
        engine.warm_requests.clear();
        engine.request_prewarm_of_latest_game(&plan, 1_000);
        assert_eq!(engine.warm_requests.len(), 1);
        engine.warm_requests[0].retry_at_ms = 99_000; // 재시도 대기 중
        engine.request_prewarm_of_latest_game(&plan, 30_000);
        assert_eq!((engine.warm_requests.len(), engine.warm_requests[0].retry_at_ms), (1, 99_000), "60초 안의 반복 요청은 무시");
        assert!(log_text(&engine).contains("another one was accepted in the last 60 s"));
        engine.request_prewarm_of_latest_game(&plan, 61_000);
        assert_eq!((engine.warm_requests.len(), engine.warm_requests[0].retry_at_ms), (1, 99_000), "대기 중인 요청의 재시도 시각을 앞당기지 않음");
        assert!(log_text(&engine).contains("merged into the waiting request"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    fn confirm(reused_pages: u64, standby_pages: u64) -> Option<Confirm> {
        Some(Confirm { reused_pages, standby_pages })
    }

    fn plain_candidate(file: usize, offset: u64, length: u64) -> RereadCandidate {
        RereadCandidate { range: Range { file, offset, length, grade: 7 }, cohort: CandidateCohort::FirstLoad, resume: false, late: false }
    }

    #[test]
    fn a_range_without_a_confirmation_is_not_a_candidate_and_its_bytes_are_counted() {
        let mut seqs = SeqMap::default();
        seqs.assign_confirmed(0, 0, 2 * MIB, confirm(100, 1000));
        seqs.assign_next(1, 0, MIB); // 기본 순서로 순번만 받은 범위
        let candidates = vec![plain_candidate(0, 0, 2 * MIB), plain_candidate(1, 0, MIB), plain_candidate(2, 0, MIB)];
        let output = confirmed_candidates(&seqs, candidates.clone(), confirm(100, 1000), &HashMap::new());
        assert_eq!(output.candidates.iter().map(|candidate| (candidate.range.file, candidate.range.length)).collect::<Vec<_>>(), [(0, 2 * MIB)]);
        assert_eq!(output.dropped_bytes, 2 * MIB, "확인 기록이 없거나 순번이 없는 범위는 읽지도 표본을 내지도 않음");
        // 메모리 목록을 읽을 수 없는 환경에서는 순번이 있는 범위만 후보이고 종류는 정하지 않음
        let fallback = confirmed_candidates(&seqs, candidates, None, &HashMap::new());
        assert_eq!(fallback.candidates.iter().map(|candidate| candidate.range.file).collect::<Vec<_>>(), [0, 1]);
        assert_eq!(fallback.dropped_bytes, MIB);
        assert_eq!(fallback.class_bytes(&[fallback.candidates[0].range]), (0, 0, 0));
    }

    #[test]
    fn a_range_with_no_reuse_since_its_confirmation_is_not_read_again_until_the_reuse_grows() {
        let mut seqs = SeqMap::default();
        seqs.assign_confirmed(0, 0, MIB, confirm(100, 50));
        seqs.assign_confirmed(1, 0, MIB, confirm(100, 50));
        let candidates = vec![plain_candidate(0, 0, MIB), plain_candidate(1, 0, MIB)];
        // 재사용 누계가 확인 때와 같으면 두 범위 모두 후보에서 빠져 회차를 낼 대상이 없음
        let same = confirmed_candidates(&seqs, candidates.clone(), confirm(100, 50), &HashMap::new());
        assert!(same.rereadable().is_empty());
        // 누계가 늘면 다시 후보가 됨
        let grown = confirmed_candidates(&seqs, candidates, confirm(101, 50), &HashMap::new());
        assert_eq!(grown.rereadable().len(), 2);
    }

    #[test]
    fn a_range_whose_reuse_cannot_be_read_or_went_backwards_stays_a_candidate() {
        let mut seqs = SeqMap::default();
        seqs.assign_confirmed(0, 0, MIB, confirm(100, 50));
        let candidates = vec![plain_candidate(0, 0, MIB)];
        // 지금의 재사용 누계를 읽지 못함: 기존 판정을 씀
        assert_eq!(confirmed_candidates(&seqs, candidates.clone(), None, &HashMap::new()).rereadable().len(), 1);
        // 누계가 확인 때보다 줄어듦(되돌려진 값): 0 으로 단정하지 않고 후보로 남김
        assert_eq!(confirmed_candidates(&seqs, candidates, confirm(90, 50), &HashMap::new()).rereadable().len(), 1);
    }

    #[test]
    fn a_play_stops_its_reread_at_eight_times_the_range_list_but_not_below_four_gib() {
        let dir = temp_dir("request_cap_list");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        let game = plan.games[0].name.clone();
        let list = plan.games[0].set.as_ref().unwrap().bytes;
        let mut play = bare_play(&game);
        play.reread.started = true;
        let cap = play_request_cap_bytes(list);
        assert!((4 * 1024 * MIB..=REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES).contains(&cap));
        play.reread.requested_done = cap;
        assert_eq!(engine.reread_stop_gate(&play, &plan, 0), Some("play_request_total_cap_8x_list"));
        play.reread.requested_done = cap - 1;
        assert_ne!(engine.reread_stop_gate(&play, &plan, 0), Some("play_request_total_cap_8x_list"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn candidates_are_split_at_the_confirmation_boundaries_and_classified_by_the_reuse_since() {
        let mut seqs = SeqMap::default();
        seqs.assign_confirmed(0, 0, 4 * MIB, confirm(100, 50));
        seqs.assign_confirmed(0, MIB, MIB, confirm(120, 50)); // 가운데 1 MiB 만 나중에 다시 확인됨
        let now = confirm(150, 60);
        let output = confirmed_candidates(&seqs, vec![plain_candidate(0, 0, 4 * MIB)], now, &HashMap::new());
        let pieces: Vec<(u64, u64, bool)> = output.candidates.iter().map(|candidate| (candidate.range.offset, candidate.range.length, candidate.late)).collect();
        // 앞 조각: 150-100=50 >= 목록 크기 50 → 가장 나중에 읽음, 가운데: 150-120=30 < 50, 뒤 조각: 50 >= 50
        assert_eq!(pieces, [(0, MIB, true), (MIB, MIB, false), (2 * MIB, 2 * MIB, true)]);
        assert_eq!(output.class_bytes(&[Range { file: 0, offset: 0, length: 4 * MIB, grade: 7 }]), (0, 4 * MIB, 3 * MIB));
        // 지금 재사용 누계가 확인 때와 같으면 확인 뒤 재사용량이 0
        let same = confirmed_candidates(&seqs, vec![plain_candidate(0, 0, MIB)], confirm(100, 50), &HashMap::new());
        assert_eq!(same.class_bytes(&[Range { file: 0, offset: 0, length: MIB, grade: 7 }]), (MIB, 0, 0));
        assert!(same.zero.contains(0, 0) && !same.candidates[0].late);
        // 누계가 거꾸로 갔거나 확인 때의 목록 크기가 0 이면 기존 판정을 씀 (어느 종류도 아님)
        let backwards = confirmed_candidates(&seqs, vec![plain_candidate(0, 0, MIB)], confirm(99, 50), &HashMap::new());
        assert_eq!(backwards.class_bytes(&[Range { file: 0, offset: 0, length: MIB, grade: 7 }]), (0, 0, 0));
        seqs.assign_confirmed(3, 0, MIB, confirm(100, 0));
        assert_eq!(confirmed_candidates(&seqs, vec![plain_candidate(3, 0, MIB)], confirm(100, 50), &HashMap::new()).class_bytes(&[Range { file: 3, offset: 0, length: MIB, grade: 7 }]), (0, 0, 0));
    }

    #[test]
    fn late_candidates_are_read_after_the_others_of_the_same_grade() {
        let mut seqs = SeqMap::default();
        seqs.assign_confirmed(0, 0, MIB, confirm(0, 10));
        seqs.assign_confirmed(1, 0, MIB, confirm(95, 10));
        let output = confirmed_candidates(&seqs, vec![plain_candidate(0, 0, MIB), plain_candidate(1, 0, MIB)], confirm(100, 10), &HashMap::new());
        let ranges = crate::reread_rules::choose_ranges(&output.candidates, 90 * MIB, false, 10 * MIB, 10);
        assert_eq!(ranges.iter().map(|range| range.file).collect::<Vec<_>>(), [1, 0], "목록 크기 이상 재사용된 파일 0 은 같은 등급의 맨 뒤");
    }

    #[test]
    fn hit_ranges_get_a_confirmation_and_missed_ranges_lose_it_but_keep_their_seq() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.seqs.assign_confirmed(0, 0, 2 * MIB, confirm(5, 10));
        play.reread.seqs.assign_confirmed(1, 0, MIB, confirm(5, 10));
        let seq_before = play.reread.seqs.seq_at(1, 0);
        play.reread.round_start_lists = confirm(7, 10);
        play.reread.round_end_lists = confirm(9, 11);
        let outcome = RereadOutcome {
            generation: 1,
            hit_ranges: vec![Range { file: 0, offset: 0, length: MIB, grade: 1 }],
            excluded_ranges: vec![Range { file: 1, offset: 0, length: MIB, grade: 1 }],
            ..RereadOutcome::default()
        };
        play.reread.ticket = ticket(1);
        absorb_reread_outcome(&mut play, &outcome, 0);
        let seqs = &play.reread.seqs;
        assert_eq!(
            seqs.pieces(0, 0, 2 * MIB).iter().map(|piece| piece.confirm).collect::<Vec<_>>(),
            [confirm(7, 10), confirm(5, 10)],
            "회차 중 재사용 누계가 늘었으므로 시작 값을 씀, 나머지 조각은 그대로"
        );
        assert_eq!((seqs.pieces(1, 0, MIB)[0].confirm, seqs.seq_at(1, 0)), (None, seq_before), "미스로 판정된 범위는 확인 기록만 지움");
    }

    #[test]
    fn the_first_round_after_a_resume_is_counted_under_its_own_decision_name() {
        use crate::reread_rules::IssueTrigger;
        assert_eq!(IssueTrigger::FirstRound.decision_name_after(true), "issue_after_resume");
        assert_eq!(IssueTrigger::FirstRound.decision_name_after(false), "issue_first_round");
        assert_eq!(IssueTrigger::Reuse.decision_name_after(true), "issue", "재개 뒤 첫 회차가 아닌 발행 조건은 이름을 바꾸지 않음");
    }

    #[test]
    fn three_resumes_in_a_row_that_read_under_1_mib_and_spend_the_budget_again_lengthen_the_next_wait() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.last_pause_reason = Some("miss_time_budget".to_string());
        let starved = |generation| RereadOutcome { generation, time_budgeted: true, charged_ms: 2_000, cache_hits: 100 * 1024, ..RereadOutcome::default() };
        for generation in 1..=3u64 {
            play.reread.ticket = ticket(generation);
            play.reread.round_after_resume = true;
            absorb_reread_outcome(&mut play, &starved(generation), generation * 100_000);
            assert_eq!(play.reread.starved_resumes, generation as u32);
        }
        assert_eq!(play.reread.resume_rounds, 3);
        assert_eq!(play.reread.begin_budget_pause(300_000), 100_000, "한도가 가득 찰 때까지(100초)");
        // 한 번이라도 1 MiB 이상 읽으면 원래 대기로 돌아감
        play.reread.ticket = ticket(4);
        play.reread.round_after_resume = true;
        absorb_reread_outcome(&mut play, &RereadOutcome { generation: 4, time_budgeted: true, charged_ms: 2_000, cache_hits: MIB, ..RereadOutcome::default() }, 400_000);
        assert_eq!(play.reread.starved_resumes, 0);
        assert_eq!(play.reread.begin_budget_pause(400_000), 10_000, "200 ms 까지 채워질 때까지");
        // 재개 뒤 첫 회차가 아니면 세지 않음
        play.reread.ticket = ticket(5);
        absorb_reread_outcome(&mut play, &starved(5), 500_000);
        assert_eq!((play.reread.starved_resumes, play.reread.resume_rounds), (0, 4));
    }

    #[test]
    fn a_requested_threshold_of_zero_bytes_does_not_let_a_round_through_without_any_reuse() {
        use crate::reread_rules::IssueTrigger;
        let ranges = [plain_candidate(0, 0, MIB)];
        let sample = |at_ms, repurposed| StandbySample { at_ms, standby_pages: 768, repurposed_pages: repurposed };
        // 선택량(1 MiB)이 이전 대기 목록(3 MiB)보다 작지 않은 경우를 만들려고 이전 목록을 작게 잡음: required_bytes = 0
        let small_previous = StandbySample { at_ms: 0, standby_pages: 256, repurposed_pages: 0 };
        assert_eq!(decide_round(Some(small_previous), Some(sample(2_000, 0)), &ranges, false, false, 0, false), RoundDecision::WaitThreshold);
        assert!(matches!(decide_round(Some(small_previous), Some(sample(2_000, 1)), &ranges, false, false, 0, false), RoundDecision::Issue { trigger: IssueTrigger::Reuse, .. }));
    }

    #[test]
    fn a_round_that_reads_1_mib_resets_the_starved_count_in_any_order_and_other_pauses_are_not_counted() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.starved_resumes = 3;
        // 재개 첫 회차가 아니어도 1 MiB 이상 읽은 회차는 횟수를 지움
        play.reread.ticket = ticket(1);
        absorb_reread_outcome(&mut play, &RereadOutcome { generation: 1, time_budgeted: true, charged_ms: 2_000, cache_hits: 2 * MIB, ..RereadOutcome::default() }, 100_000);
        assert_eq!(play.reread.starved_resumes, 0);
        // 다른 사유로 일시 중지했다가 돌아온 첫 회차는 부족 횟수로 세지 않음
        play.reread.last_pause_reason = Some("cancel_completion_over_100ms".to_string());
        play.reread.ticket = ticket(2);
        play.reread.round_after_resume = true;
        absorb_reread_outcome(&mut play, &RereadOutcome { generation: 2, time_budgeted: true, charged_ms: 2_000, ..RereadOutcome::default() }, 200_000);
        assert_eq!((play.reread.starved_resumes, play.reread.resume_rounds), (0, 1));
    }

    #[test]
    fn a_range_whose_zero_reuse_skips_repeat_goes_back_to_the_ordinary_judgment() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.seqs.assign_confirmed(0, 0, MIB, confirm(100, 50));
        let skipped = Range { file: 0, offset: 0, length: MIB, grade: 7 };
        for generation in 1..=REREAD_UNDECIDED_LIMIT as u64 {
            let before = confirmed_candidates(&play.reread.seqs, vec![plain_candidate(0, 0, MIB)], confirm(100, 50), &play.reread.zero_reuse_streak);
            assert!(before.zero.contains(0, 0), "{generation} 번째 전까지는 재사용량 0 으로 봄");
            play.reread.ticket = ticket(generation);
            absorb_reread_outcome(&mut play, &RereadOutcome { generation, zero_reuse_ranges: vec![skipped], ..RereadOutcome::default() }, 0);
        }
        let after = confirmed_candidates(&play.reread.seqs, vec![plain_candidate(0, 0, MIB)], confirm(100, 50), &play.reread.zero_reuse_streak);
        assert!(!after.zero.contains(0, 0) && after.candidates.len() == 1, "되풀이되면 기존 판정으로 돌아가고 후보는 그대로");
        // 적중이 확인되면 횟수를 지움
        play.reread.ticket = ticket(9);
        absorb_reread_outcome(&mut play, &RereadOutcome { generation: 9, confirmed_ranges: vec![(0, 0)], ..RereadOutcome::default() }, 0);
        assert!(play.reread.zero_reuse_streak.is_empty());
    }

    #[test]
    fn a_failed_memory_list_lookup_does_not_erase_the_confirmation_of_a_range_that_hit() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.seqs.assign_confirmed(0, 0, 2 * MIB, confirm(5, 10));
        let seq_before = play.reread.seqs.seq_at(0, 0);
        play.reread.ticket = ticket(1);
        play.reread.round_start_lists = None;
        play.reread.round_end_lists = confirm(9, 11);
        absorb_reread_outcome(&mut play, &RereadOutcome { generation: 1, hit_ranges: vec![Range { file: 0, offset: 0, length: MIB, grade: 1 }], ..RereadOutcome::default() }, 0);
        let pieces = play.reread.seqs.pieces(0, 0, 2 * MIB);
        assert_eq!(pieces.iter().map(|piece| piece.confirm).collect::<Vec<_>>(), [confirm(5, 10), confirm(5, 10)], "기존 확인 기록을 보존함");
        assert!(pieces[0].seq > seq_before, "순번은 새로 받음");
    }

    #[test]
    fn only_the_ranges_a_stopped_prewarm_read_to_the_end_are_collected() {
        let file = |index: u64, in_roots| crate::plan::SetFile { path: format!("f{index}"), file_ref: 40 + index, length: 8 * MIB, mtime_filetime: 0, in_roots, hold: false, change_time: None };
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 16 * MIB,
            bytes: 4 * MIB,
            files: vec![file(0, true), file(1, true), file(2, false)],
            ranges: Vec::new(),
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        };
        let range = |file| Range { file, offset: 0, length: 2 * MIB, grade: 1 };
        let mut report = GuardedReport { completed_ranges: vec![range(0), range(1), range(2)], ..GuardedReport::default() };
        report.skipped.insert(1, SkipReason::IdentityChanged);
        let done = completed_intervals(&set, &report);
        assert_eq!(done.len(), 1, "열기에 실패한 파일과 범위 밖 파일은 뺌");
        assert_eq!(done[&40].get(&0), Some(&(2 * MIB)));
    }
}
