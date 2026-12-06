//! 상주 서비스의 한 단계 루프: 판단 규칙 모듈과 운영체제 모듈을 이어, 1초마다 계획 파일·프로세스 표본·유지 중인 뷰를 살피고
//! 게임이 실행 중이 아닐 때의 일(예열·캐시 점검)을 합니다. 판단은 규칙 모듈에 있고 여기는 순서와 기록만 맡습니다.

use crate::budget::{GameShares, Ledger};
use crate::constants::*;
use crate::guarded_walk::{lift_with_budget_stop as guarded_lift, probe_with_budget_stop as guarded_probe, GuardedReport};
use crate::hold_rules::{choose_arm, grab_cap_bytes, may_grab, memory_decision, release_reason, Arm, MemoryDecision, MemoryReading, ReleaseInput, ReleaseReason};
use crate::load_monitor::LoadMonitor;
use crate::os::clock::filetime_now;
use crate::os::disk::DiskMonitor;
use crate::os::guarded_read::GuardedReader;
use crate::os::io_priority::LowIoPriority;
use crate::os::mapping::{HeldViews, Mapper};
use crate::os::memory::{available_mib, memory_status, pagefile_written_bytes, LowMemoryNotice, MemoryStatus};
use crate::os::processes::Sampler;
use crate::os::random::random_byte;
use crate::os::reread::{RereadOutcome, RereadTicket, RereadWorker};
use crate::os::watch::{DirWatcher, Notice};
use crate::plan::{normalize_path, ConfigStamp, Game, Plan, Range, SetData};
use crate::plan_io::{config_stamp, PlanFile, PlanRead};
use crate::plan_watch::{Input, PlanWatch, Verdict};
use crate::probe_rules::{lift_gained_nothing, missing_ratio, needs_rewarm, pick_samples, probe_may_request_lift};
use crate::records::{OpLine, PlayRecord};
use crate::reread_rules::{decide_round, CandidateCohort, RereadCandidate, RoundDecision, StandbySample};
use crate::staged_release::{step_release, StepEnd, StepReport};
use crate::stop::{PublishGate, StopSignal};
use crate::store::Store;
use crate::timefmt::{day_number, utc_string};
use crate::touch_walk::{plan_windows, walk, OpenGate, SkipReason, StopCheck, StopReason, WalkOptions, WalkReport};
use crate::tracker::{Event, Tracker};
use crate::walk_stops::{idle_may_start, start_blocker, stop_label, stop_reason, BusyCause, IdleGate, Kind, SampleState, Signals, StartGate};
use crate::warm_rules::{choose_target, disk_state, observe_due, probe_order, warm_allowance, DiskReadDelayWindow, DiskState, ForeignLoadWindow, ProbeRound};
use std::borrow::Cow;
use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::path::PathBuf;
use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::Arc;
use std::time::{Duration, Instant};

/// 멈춘 뒤 다시 시도하기까지의 대기.
const BUSY_RETRY_MS: u64 = 60_000;
const NO_MEMORY_RETRY_MS: u64 = 5 * 60_000;
const WAIT_LOG_INTERVAL_MS: u64 = 10 * 60_000;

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
    /// 게임별 하루 읽기 할당량의 입력: 새 세대 때 한 번 셉니다.
    shares: GameShares,
    play: Option<PlayState>,
    watchers: Vec<DirWatcher>,
    reread_gates: HashMap<String, Arc<PublishGate>>,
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
    reread_finishing: VecDeque<PlayState>,
    pagefile_samples: VecDeque<(u64, Option<u64>)>,
    bad_match_ranges_logged: HashSet<(String, u64)>,
    bad_idle_only_logged: HashSet<(String, u64)>,
}

/// 진행 중인 플레이 하나의 상태.
struct PlayState {
    game: String,
    started_ms: u64,
    load: LoadMonitor,
    record: PlayRecord,
    held: HeldViews,
    hold_started: Option<Instant>,
    set_fingerprint: Option<u64>,
    hold_set_fingerprint: Option<u64>,
    plan_config_stamp: Option<ConfigStamp>,
    available_min_mib: Option<u64>,
    pagefile_at_hold_start: Option<u64>,
    next_ws_ms: u64,
    update_started: bool,
    files_changed: bool,
    /// 시스템의 메모리 부족 알림 (매핑을 유지하는 동안에만 만듦).
    low_memory: Option<LowMemoryNotice>,
    /// 단계 해제가 이어지는 중: 하한 + 히스테리시스 위로 돌아올 때까지 이어서 해제함.
    stepping: bool,
    /// 이 플레이에서 단계로 푼 묶음 수와 그 매핑 바이트.
    staged_batches: u32,
    staged_released_bytes: u64,
    reread: RereadPlayState,
}

#[derive(Default)]
struct RereadPlayState {
    started: bool,
    stopped: bool,
    stop_reason: Option<String>,
    previous: Option<StandbySample>,
    last_sample: Option<StandbySample>,
    released_ranges: Vec<Range>,
    resume_ranges: Vec<Range>,
    excluded_ranges: Vec<Range>,
    excluded_files: HashSet<usize>,
    ticket: Option<RereadTicket>,
    /// 끝난 회차들이 발행한 요청 바이트의 합 (진행 중인 회차는 티켓에서 더함).
    requested_done: u64,
    disks: Vec<String>,
    /// 게임 시작 시 접근에서 실제로 매핑을 유지한 범위: 매핑을 유지할 수 있는 파일의 첫 로딩 범위 가운데 여기에 없는 것이 "처음에 유지하지 못한" 범위입니다.
    touched_ranges: Vec<Range>,
    /// 게임 시작 시 접근이 끝까지 갔거나 유지 한도로 멈춰, 유지하지 못한 매핑 유지 가능 첫 로딩 범위가 캐시에 있다고 볼 근거가 있는가.
    first_load_holdable: bool,
    /// 지금 도는 회차가 유지하지 못한 매핑 유지 가능 첫 로딩 범위만 고른 것인가: 이 회차의 빗나감은 연속 빗나감으로 세지 않습니다.
    round_soft: bool,
    /// 압박으로 취소한 티켓의 세대: 같은 티켓은 건너뜀 횟수에 한 번만 셉니다.
    cancelled_ticket: Option<u64>,
    /// 플레이 끝 로그 줄의 앞부분: 마지막 회차의 정산이 끝난 뒤 요약을 붙여 남깁니다.
    end_log_prefix: String,
    /// 다시 읽기를 켠 때와, 멈춘 뒤 고정한 켜져 있던 시간(초).
    started_at: Option<Instant>,
    active_seconds: Option<f64>,
    /// 회차를 건너뛰거나 취소한 사유별 횟수.
    skipped_reasons: BTreeMap<String, u32>,
    consecutive_miss_rounds: u32,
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
    miss_request_bytes: u64,
}

impl RereadPlayState {
    /// 압박으로 진행 중인 회차를 취소한 횟수: 같은 티켓은 압박이 이어져도 한 번만 셉니다.
    fn note_round_cancel(&mut self, reason: &str) {
        let generation = self.ticket.as_ref().map(|ticket| ticket.generation);
        if self.cancelled_ticket != generation {
            self.cancelled_ticket = generation;
            self.note_skip(&format!("{reason}_during_round"));
        }
    }

    fn note_skip(&mut self, reason: &str) {
        *self.skipped_reasons.entry(reason.to_string()).or_default() += 1;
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

    /// 직전 표본 뒤 `min_gap_ms` 가 지났으면 표본을 떠 추적기에 반영하고 사건을 쌓습니다. 새 표본을 반영했으면 게임 프로세스의 읽기 증가량과 간격을 돌려줍니다.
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
    /// 바뀌었으면 한 번 `reread_max_bytes` 까지만 다시 읽어, 세대·설정 표시·하한·범위 목록(파일별 `hold`·등급 포함)·허락이 `plan` 과 같은 새로 찍기는 멈추지 않는 변경으로 보지 않습니다
    /// (새로 찍힌 시각은 다음 계획 파일 확인이 캐시에서 받음). 다르거나 읽지 못하거나 상한을 넘으면 멈춥니다.
    /// 게임이 실행된 순간의 게임 시작 시 접근은 시작을 늦추지 않으려고 작은 상한(4 MiB)을, 게임이 실행 중이 아닐 때의 단계는 형식 상한을 씁니다.
    fn watch_plan_stamp(&mut self, file: &mut PlanFile, plan: &Plan, reread_max_bytes: u64) {
        let now_ms = self.now_ms();
        if now_ms.saturating_sub(self.last_stamp_ms) >= PLAN_STAMP_CHECK_MS {
            self.last_stamp_ms = now_ms;
            self.recheck_plan_stamp(file, plan, reread_max_bytes);
        }
    }

    /// `watch_plan_stamp` 의 1초 간격을 기다리지 않고 지금 한 번 봅니다 (게임이 실행된 것을 본 뒤 첫 파일을 열기 전).
    fn recheck_plan_stamp(&mut self, file: &mut PlanFile, plan: &Plan, reread_max_bytes: u64) {
        self.plan_dirty |= file.changed_since_read() && !file.is_restamp_of(plan, reread_max_bytes);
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
            shares: GameShares::default(),
            play: None,
            watchers: Vec::new(),
            reread_gates: HashMap::new(),
            changes_tx,
            pause_until_ms: HashMap::new(),
            pause_files_until_ms: HashMap::new(),
            warm_requests: VecDeque::from([WarmRequest { game: None, requested_at_ms: 0, retry_at_ms: 0, retries: 0, waiting: false }]),
            probe_round: ProbeRound::default(),
            lift_no_gain_until_ms: HashMap::new(),
            next_watch_retry_ms: PROBE_EVERY_MS,
            wait_logs: HashMap::new(),
            skip_logs: HashMap::new(),
            reread_worker: RereadWorker::spawn(started).ok(),
            reread_finishing: VecDeque::new(),
            pagefile_samples: VecDeque::from([(0, initial_pagefile_sample)]),
            bad_match_ranges_logged: HashSet::new(),
            bad_idle_only_logged: HashSet::new(),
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
            finish_hold(&mut play, ReleaseReason::GameExit);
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
        self.collect_reread_outcome(now_ms);
        if let Some(plan) = self.plan.clone() {
            let sample = self.world.poll(&plan, 0);
            self.process_changes(&plan, now_ms);
            self.prune_file_pauses(&plan, now_ms);
            if let Some((delta, elapsed)) = sample {
                if let Some(p) = self.play.as_mut() {
                    p.load.record(now_ms, delta, elapsed);
                }

                self.handle_pending(now_ft, &plan);
            }

            self.maintain_hold(now_ms, &plan);
            self.maintain_reread(now_ms, &plan);
            self.collect_reread_outcome(now_ms);
            self.retry_watchers(now_ms, &plan);
            self.idle_work(now_ms, &plan);
        }

        false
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
        self.shares = plan.game_shares();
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
        self.rebuild_watchers(plan);
    }

    /// 범위 목록이 있는 게임의 허용 폴더마다 변경 감시를 세웁니다. 하나라도 세우지 못한 게임은 변경을 알 수 없으므로 `unwatched` 에 두어 아무것도 하지 않습니다.
    fn rebuild_watchers(&mut self, plan: &Plan) {
        self.watchers.clear();
        self.world.watch_epoch += 1;
        self.reread_gates.clear();
        self.world.unwatched.clear();
        for game in plan.games.iter().filter(|g| g.set.is_some() && (g.allow.idle_warm || g.allow.start_touch || g.allow.hold)) {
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
        if self.enqueue_warm(Some(game.to_string()), now_ms) && logged.insert(game.to_string()) {
            self.log(&format!("{game}: launcher started, queued a first-load set lift if it is not in memory"));
        }
    }

    /// 플레이 중인 게임의 업데이트 프로세스가 실행됨: 유지 중인 뷰가 있으면 바로 해제합니다 (R-9).
    /// 예열·캐시 점검은 일시 중지하지 않습니다: 런처는 실행 중인 동안 아무 때나 업데이트하므로 "런처가 실행된 뒤 30분" 은 업데이트를 가려내지 못하고,
    /// 런처가 실행되는 때는 곧 게임을 할 때라 예열이 가장 필요한 때입니다. 런처의 업데이트로부터는 범위 목록 파일 변경 알림(`on_files_may_change`)이 지킵니다.
    fn on_update_process_started(&mut self, game: &str) {
        let Some(mut p) = self.play.take() else { return };
        if p.game != game {
            self.play = Some(p);
            return;
        }
        p.update_started = true;
        let released = !p.held.is_empty();
        if released {
            finish_hold(&mut p, ReleaseReason::UpdateProcess);
        }
        self.stop_reread(&mut p, "update_process");
        self.play = Some(p);
        if released {
            self.log(&format!("{game}: update process started; held views released"));
        }
    }

    /// 범위 목록 파일이 바뀜 (R-9, 이슈 #456): 바뀐 파일의 열린 뷰만 바로 해제하고 그 파일만 예열·캐시 점검·게임 시작 시 접근에서 30분 뺍니다.
    /// 경로를 알 수 없는 알림과 감시 실패(`ChangeScope::Game`)는 그 게임의 뷰를 모두 해제하고 게임 전체를 30분 일시 중지합니다.
    fn on_files_may_change(&mut self, plan: &Plan, game: &str, now_ms: u64, scope: &ChangeScope, why: &str) {
        let until = now_ms + UPDATE_PAUSE_MS;
        let set = plan.game_index(game).and_then(|i| plan.games[i].set.as_ref());
        let mut released = false;
        if let Some(gate) = self.reread_gates.get(game) {
            gate.block();
        }
        let what = match scope {
            ChangeScope::Game => {
                self.pause_until_ms.insert(game.to_string(), until);
                if let Some(p) = self.play.as_mut().filter(|p| p.game == game) {
                    p.files_changed = true;
                    if !p.held.is_empty() {
                        finish_hold(p, ReleaseReason::FilesChanged);
                        released = true;
                    }
                }

                "the changed files are unknown, whole game".to_string()
            }
            ChangeScope::Files(paths) => {
                let pauses = self.pause_files_until_ms.entry(game.to_string()).or_default();
                for path in paths {
                    pauses.insert(path.clone(), until);
                }

                if let (Some(p), Some(set)) = (self.play.as_mut().filter(|p| p.game == game), set) {
                    if !p.held.is_empty() && p.held.release_files(&set.file_indices(paths)) > 0 {
                        released = true;
                        if p.held.is_empty() {
                            close_hold_record(p, ReleaseReason::FilesChanged, 0);
                        }
                    }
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

        self.log(&format!("{game}: {why}; {what} changed, lifting, probing and touching paused for 30 min{}", if released { ", held views released" } else { "" }));
    }

    /// 감시 스레드의 알림을 처리합니다 (한 단계에 한 번, 사건 처리보다 먼저: 같은 단계에 시작한 플레이가 이 일시 중지를 보게).
    fn process_changes(&mut self, plan: &Plan, now_ms: u64) {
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
            self.on_files_may_change(plan, &game, now_ms, &scope, why);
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
    fn on_play_started(&mut self, plan: &Arc<Plan>, game_name: &str, started_ms: u64, now_ft: u64, ambiguous: bool) {
        let now_ms = self.now_ms();
        let mut play = PlayState {
            game: game_name.to_string(),
            started_ms,
            load: self.world.start_load.take().unwrap_or_default(),
            record: PlayRecord { game: game_name.to_string(), started_at: utc_string(now_ft), started_at_filetime: now_ft, plan_generation: plan.generation, ..PlayRecord::default() },
            held: HeldViews::default(),
            hold_started: None,
            set_fingerprint: None,
            hold_set_fingerprint: None,
            plan_config_stamp: Some(plan.config_stamp),
            available_min_mib: None,
            pagefile_at_hold_start: None,
            next_ws_ms: 0,
            update_started: false,
            files_changed: false,
            low_memory: None,
            stepping: false,
            staged_batches: 0,
            staged_released_bytes: 0,
            reread: RereadPlayState::default(),
        };

        let game = plan.game_index(game_name).map(|i| &plan.games[i]);
        // 게임이 실행된 것을 본 뒤 첫 파일을 열기 전에 계획 파일의 지금 상태를 한 번 봅니다: 허락이 꺼졌거나 내용이 바뀌었으면 이 플레이는 접근하지 않음.
        self.world.recheck_plan_stamp(&mut self.plan_file, plan, PLAN_START_REREAD_MAX_BYTES);
        let gate = StartGate {
            plan_active: self.plan_active,
            game_in_plan: game.is_some(),
            ambiguous,
            actions_paused: self.ledger.actions_paused(game_name),
            overlap: self.world.tracker.overlapping(),
            start_touch_allowed: game.is_some_and(|g| g.allow.start_touch),
            has_set: game.is_some_and(|g| g.set.is_some()),
            unwatched: self.world.unwatched.contains(game_name),
            paused: self.paused(game_name, now_ms),
            // 같은 표본에 업데이트 프로세스가 함께 들어왔거나 변경 알림이 아직 처리되지 않았으면 접근하지 않음
            update_pending: self.world.pending.iter().any(|e| matches!(e, Event::UpdateProcessStarted { game } if game == game_name)) || self.world.changed.contains_key(game_name),
            big_read_already: play.load.big_read_started(),
            plan_changed: self.world.plan_dirty,
            disk_known: game.is_some_and(|g| !g.disk_numbers.is_empty()),
        };

        match (game, start_blocker(&gate)) {
            (Some(g), None) => {
                self.log(&format!("{game_name}: play started; touching the first-load set"));
                self.start_touch(plan, g, &mut play);
            }
            (_, why) => {
                play.record.no_action_reason = why.map(String::from);
                self.log(&format!("{game_name}: play started; nothing done ({})", why.unwrap_or("?")));
            }
        }

        self.play = Some(play);
        // 접근하는 도중 온 변경 알림을 바로 처리해, 바뀐 파일의 뷰는 유지한 채로 두지 않고 해제함
        if !self.world.changed.is_empty() {
            self.process_changes(plan, self.now_ms());
        }
    }

    fn start_touch(&mut self, plan: &Plan, game: &Game, play: &mut PlayState) {
        let Some(full_set) = game.set.as_ref() else { return };
        play.record.set_mib = full_set.bytes >> 20;
        play.set_fingerprint = Some(full_set.fingerprint);
        let roots = game.normalized_roots();
        play.hold_set_fingerprint = Some(full_set.first_load_fingerprint(&roots));
        let no_hold_plays = self.ledger.no_hold_plays(&game.name);
        let random = if game.allow.hold && no_hold_plays < NO_HOLD_PLAY_LIMIT { random_byte() } else { None };
        let arm = choose_arm(game.allow.hold, no_hold_plays, random);
        play.record.arm = arm.map(|a| a.label().to_string());
        if game.allow.hold && arm.is_none() {
            play.record.no_action_reason = Some("hold_arm_random_unavailable".into());
            self.log(&format!("{}: hold arm could not be randomized; not touching", game.name));
            return;
        }

        if arm == Some(Arm::Hold) && game.allow.hold {
            play.reread.started = true;
            play.reread.started_at = Some(Instant::now());
            play.reread.disks = game.disk_keys();
            play.record.reread_started = Some(true);
            self.log(&format!("{}: R4 started (hold arm)", game.name));
            if let Some(worker) = self.reread_worker.as_ref() {
                worker.start_sampling();
            } else {
                self.stop_reread(play, "worker_unavailable");
            }
        } else {
            // 매핑을 유지하지 않는 비교용 플레이에는 경기 중 다시 읽기도 켜지 않습니다.
            play.record.reread_started = Some(false);
        }

        if arm == Some(Arm::NoHold) {
            play.record.touch_stop_reason = Some("no_hold_comparison_arm".into());
            self.log(&format!("{}: no_hold comparison arm; touching skipped", game.name));
            return;
        }

        // R4 는 낮은 I/O 우선순위 힌트를 쓰지 않으며, 매핑을 유지하지 않아도 알림은 압박 문턱에 필요합니다.
        let notice = LowMemoryNotice::create();
        if notice.is_none() && arm == Some(Arm::Hold) {
            self.log("system low-memory notification could not be created; R4 rounds will be skipped while its state is unknown");
        }
        // 낮은 I/O 우선순위 설정에 실패하면 읽기가 날 수 있는 게임 시작 시 접근을 하지 않습니다 (5.6).
        let Some(_low) = LowIoPriority::enter() else {
            play.record.no_action_reason = Some("io_priority_lowering_failed".into());
            self.log(&format!("{}: I/O priority could not be lowered; not touching", game.name));
            play.low_memory = notice;
            return;
        };

        // 일시 중지 중인 파일은 빼고, 매핑을 유지할 수 없는 파일(`hold: false`)은 `plan_windows` 가 뺍니다: 어느 플레이에서도 그 파일들에는 섹션을 만들지 않음.
        let set = self.live_set(&game.name, full_set, self.now_ms());
        let disks = game.disk_keys();
        let (read_room, budget_stop) = self.ledger.game_room(&game.name, &disks, &self.shares);
        let mut mapper = Mapper::new(&set, game.normalized_roots());
        // 처음 매핑을 유지할 때의 한도: 가용 메모리 − 하한 − 여유 (두 종류의 플레이 모두 같은 한도로 비교함). 등급이 높은 쪽부터 이만큼만 접근하고 유지합니다.
        let opts = start_touch_options(arm == Some(Arm::Hold), read_room, budget_stop, grab_cap_bytes(available_mib(), plan.hold_floor_mib));
        let started = Instant::now();
        let mut check = self.walk_check(Kind::Start, plan, &game.name, &disks);
        check.load = Some(&mut play.load);
        check.play_started_ms = play.started_ms;
        check.notice = notice.as_ref();
        let report = walk(&mut mapper, &plan_windows(&set), opts, &mut check);
        // 게임이 실행된 순간의 게임 시작 시 접근은 전처럼 하드 폴트 수로 어림한 읽기량을 예산에 답니다 (게임이 실행 중이 아닐 때 읽기의 직접 센 값과 섞지 않음).
        check.spend.settle(report.est_read_bytes);
        let save_failed = check.spend.save_failed;
        self.finish_touch(game, report, set.source.label(), started.elapsed().as_secs_f64(), save_failed, play);
        if !play.held.is_empty() || play.reread.started {
            play.low_memory = notice; // 매핑을 유지하는 동안에도 같은 알림을 씀
        }
    }

    fn finish_touch(&mut self, game: &Game, report: WalkReport<crate::os::mapping::MappedView>, source: &str, seconds: f64, save_failed: bool, play: &mut PlayState) {
        let r = &mut play.record;
        r.touch_bytes = report.touched_bytes;
        r.touch_hard_faults = report.hard_faults;
        r.touch_seconds = seconds;
        r.touch_stop_reason = Some(report.stop.label().to_string());
        r.gap_read_mib_fault_estimate = report.est_read_bytes as f64 / MIB as f64;
        r.resident_share_by_touch_faults = (report.touched_bytes > 0).then(|| 1.0 - report.est_read_bytes as f64 / report.touched_bytes as f64);
        r.skipped_files = report.skipped.len() as u32;
        for why in report.skipped.values() {
            *r.skipped_reasons.entry(why.label().to_string()).or_default() += 1;
        }

        // 유지하지 못한 매핑 유지 가능 범위가 캐시에 있다고 볼 근거: 끝까지 갔거나 유지 한도(가용 메모리·뷰 상한)에서 멈춤. 캐시에 없는 비율 초과·읽기 한도·예산·디스크 바쁨 등은 캐시에 없다는 뜻입니다.
        play.reread.first_load_holdable = matches!(report.stop, StopReason::Completed | StopReason::TouchCap | StopReason::ViewCap | StopReason::LowMemory);
        // 열기·매핑에 실패한 파일은 다시 읽기 후보에서도 뺍니다 (`hold: false` 로 건너뛴 파일은 첫 로딩 후보이므로 제외).
        play.reread.excluded_files.extend(report.skipped.iter().filter(|(_, why)| !matches!(why, SkipReason::HoldNotAllowed)).map(|(file, _)| *file));
        let held = report.held;
        if !held.is_empty() {
            if report.stop.keeps_views() {
                play.held.extend(held);
                play.reread.touched_ranges = play.held.held_ranges();
                r.mapped_bytes = play.held.mapped_bytes();
                r.held_peak_mib = r.mapped_bytes >> 20;
                r.working_set_bytes_after_touch = play.held.working_set_bytes();
                r.working_set_bytes_last_sampled_while_holding = r.working_set_bytes_after_touch;
                play.hold_started = Some(Instant::now());
                play.available_min_mib = available_mib();
                play.pagefile_at_hold_start = pagefile_written_bytes();
                play.next_ws_ms = self.started.elapsed().as_millis() as u64 + WORKING_SET_SAMPLE_MS;
            } else {
                // 기한·메모리 조회 실패·변경·모호성 등으로 끝난 단계는 유지하지 않고 바로 해제함 (접근한 뷰가 뒤늦게까지 남지 않게)
                r.release_reason = Some(format!("touch_stopped_{}", report.stop.label()));
                drop(held);
            }
        }

        self.log(&format!(
            "start touch {} source={source}: touched {} MiB, {} hard faults, read {} KiB (hard faults x 64 KiB estimate), {:.1} s, stopped: {}, held {} MiB in {} views, arm {}, daily read budget left on {} {} MiB",
            game.name,
            report.touched_bytes >> 20,
            report.hard_faults,
            report.est_read_bytes >> 10,
            seconds,
            report.stop.label(),
            play.held.mapped_bytes() >> 20,
            play.held.view_count(),
            play.record.arm.as_deref().unwrap_or("none"),
            game.disk_keys().join(" + "),
            self.ledger.game_room(&game.name, &game.disk_keys(), &self.shares).0 >> 20
        ));
        if save_failed {
            self.log("state file write failed");
        }
    }

    fn on_play_ended(&mut self, game: &str, ran_ms: u64, fast_exit: bool) {
        let Some(mut play) = self.play.take().filter(|p| p.game == game) else { return };
        // 새 세대가 오지 않는 종료 경로가 있으므로, 종료 뒤 처리와 다시 읽기 정산이 끝날 시간을 두고 점검 회차를 예약합니다 (게임이 실행 중이거나 디스크가 바쁘면 회차는 돌지 않음).
        self.probe_round.schedule_by(self.now_ms().saturating_add(PLAY_END_PROBE_DELAY_MS));
        self.stop_reread(&mut play, "game_exit");
        let held = !play.held.is_empty();
        finish_hold(&mut play, ReleaseReason::GameExit);
        if held {
            self.log(&format!("{game}: released held views ({})", ReleaseReason::GameExit.label()));
        }

        play.record.fast_exit = fast_exit;
        play.record.ran_seconds = ran_ms as f64 / 1000.0;
        // 매핑을 유지하지 않는 플레이의 횟수는 게임 시작 시 접근을 실제로 한 플레이만 셉니다 (우선순위 설정 실패 등으로 건너뛴 플레이는 비교에 쓸 수 없음).
        let no_hold = play.record.arm.as_deref() == Some(Arm::NoHold.label()) && play.record.touch_stop_reason.as_deref() == Some("no_hold_comparison_arm");
        self.ledger.note_play_end(game, fast_exit, no_hold);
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
        let summary = if play.reread.started { format!("{} ({})", play.record.reread_stop_reason.as_deref().unwrap_or("running"), reread_summary(&play.reread)) } else { "not enabled".to_string() };
        self.log(&format!("{}; R4 {summary}", play.reread.end_log_prefix));
    }

    // ---- 매핑을 유지하는 동안 (R-6) ----

    /// 매핑을 유지하는 동안 1초마다: 메모리 → 그 밖의 해제 시점 순으로 봅니다. 가용 메모리 조회 실패·시스템 부족 알림·커밋 여유 부족은 전부 해제하고,
    /// 가용 메모리가 하한 아래면 등급이 낮은 뷰부터 묶음으로 해제하며 묶음마다 다시 재서 하한 위(히스테리시스 포함)로 돌아오면 멈춥니다. 한 번 해제한 것은 다시 유지하지 않습니다.
    fn maintain_hold(&mut self, now_ms: u64, plan: &Plan) {
        let plan_idle = !self.plan_active;
        let floor = plan.hold_floor_mib;
        let Some(play) = self.play.as_mut().filter(|p| !p.held.is_empty()) else { return };
        let game = plan.game_index(&play.game).map(|i| &plan.games[i]);
        let reading = measure_memory(play.low_memory.as_ref());
        play.available_min_mib = match (play.available_min_mib, reading.available_mib) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (a, b) => a.or(b),
        };

        let decision = memory_decision(&reading, floor, play.stepping);
        let input = ReleaseInput {
            now_ms,
            play_started_ms: play.started_ms,
            first_long_load_ended: play.load.first_long_load_ended(),
            game_exited: false,
            plan_idle,
            hold_allowed: game.is_some_and(|g| g.allow.hold && g.set.is_some()),
            set_changed: game.and_then(|g| g.set.as_ref().map(|set| set.first_load_fingerprint(&g.normalized_roots()))) != play.hold_set_fingerprint,
            update_process_started: play.update_started,
            files_changed: play.files_changed || self.world.unwatched.contains(&play.game),
            ambiguous: self.world.tracker.play().is_some_and(|p| p.game == play.game && p.ambiguous),
        };
        let name = play.game.clone();
        let whole = match decision {
            MemoryDecision::All(reason) => Some(reason),
            _ => release_reason(&input),
        };
        if let Some(reason) = whole {
            finish_hold(play, reason);
            self.log(&format!("{name}: released held views ({})", reason.label()));
        } else if decision == MemoryDecision::Step {
            let notice = play.low_memory.as_ref();
            let report = step_release(&mut play.held, reading, &mut || measure_memory(notice), floor, RELEASE_BATCH_BYTES, RELEASE_MAX_BATCHES_PER_STEP, RELEASE_MAX_VIEWS_PER_STEP);
            if play.reread.started && !play.reread.stopped {
                play.reread.released_ranges.extend(report.released_ranges.iter().copied());
            }
            play.staged_batches += report.batches;
            play.staged_released_bytes += report.released_bytes;
            play.stepping = report.end == StepEnd::Limited;
            let (left_mib, end) = (play.held.mapped_bytes() >> 20, report.end);
            let grades_left = play.held.grade_span().map_or("none".to_string(), |(low, high)| format!("{low}..{high}"));
            close_step_record(play, &report);

            self.log(&format!(
                "{name}: available memory {} MiB is below the {floor} MiB floor; released {} batch(es), {} MiB of the lowest grades{}, {left_mib} MiB still held (grades {grades_left}) ({})",
                reading.available_mib.map_or("unknown".to_string(), |a| a.to_string()),
                report.batches,
                report.released_bytes >> 20,
                if report.released_all_bytes > 0 { format!(" and then all the rest, {} MiB", report.released_all_bytes >> 20) } else { String::new() },
                match end {
                    StepEnd::Recovered => "back above the floor".to_string(),
                    StepEnd::Limited => "step limit, continuing next second".to_string(),
                    StepEnd::Exhausted => "nothing left to release".to_string(),
                    StepEnd::All(reason) => reason.label().to_string(),
                }
            ));
        } else if now_ms >= play.next_ws_ms {
            play.stepping = false;
            // 해제할 때는 재지 않으므로 매핑을 유지하는 동안 가끔 재어 둠 (오래 걸릴 수 있는 조회가 해제를 늦추지 않게)
            play.next_ws_ms = now_ms + WORKING_SET_SAMPLE_MS;
            play.record.working_set_bytes_last_sampled_while_holding = play.held.working_set_bytes();
        } else {
            play.stepping = false;
        }
    }

    /// R4 는 매핑 유지 확인 뒤에만 움직입니다. 파일 읽기는 작업 스레드에 맡기고 이 루프는 표본·허락·압박만 살핍니다.
    fn maintain_reread(&mut self, now_ms: u64, plan: &Plan) {
        let Some(mut play) = self.play.take() else { return };
        if !play.reread.started || play.reread.stopped {
            self.play = Some(play);
            return;
        }

        if let Some(reason) = self.reread_stop_gate(&play, plan, now_ms) {
            self.stop_reread(&mut play, reason);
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
        let live = self.live_set(&play.game, set, now_ms);
        let set: &SetData = &live;
        let candidates = reread_candidates(&play, set);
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

        match decide_round(play.reread.previous, Some(current), &candidates, play.load.first_long_load_ended(), pressure.is_some()) {
            RoundDecision::Reset(sample) => play.reread.previous = sample,
            RoundDecision::Skip(sample) => {
                // 압박 판정은 후보 고르기보다 앞이라, 압박이 있을 때의 Skip 은 압박 때문입니다.
                if let Some(reason) = pressure {
                    play.reread.note_skip(reason);
                }
                play.reread.previous = Some(sample);
            }
            RoundDecision::Wait => {}
            RoundDecision::Issue { ranges, deferred, s0_bytes, reused_bytes } => {
                'publish: {
                    if let Some(reason) = self.reread_stop_gate(&play, plan, now_ms) {
                        self.stop_reread(&mut play, reason);
                        break 'publish;
                    }
                    if let Some(reason) = self.reread_pressure(now_ms, play.low_memory.as_ref()) {
                        play.reread.note_skip(reason);
                        play.reread.previous = Some(current);
                        break 'publish;
                    }
                    let Some(publish_gate) = self.reread_gates.get(&play.game).cloned() else {
                        self.stop_reread(&mut play, "file_watch_unavailable");
                        break 'publish;
                    };
                    self.stop.register_publish_gate(&publish_gate);
                    if publish_gate.is_blocked() {
                        self.stop_reread(&mut play, "file_watch_publish_blocked");
                        break 'publish;
                    }
                    let candidate_bytes = cohort_bytes(&candidates);
                    let kept_bytes = selected_cohort_bytes(&candidates, &ranges);
                    let mut remaining_resume = deferred;
                    remaining_resume.extend(unselected_resume_ranges(&play.reread.resume_ranges, &ranges, &set.files));
                    let selected_ranges = ranges.clone();
                    let mut file_indices: Vec<usize> = ranges.iter().map(|r| r.file).collect();
                    file_indices.sort_unstable();
                    file_indices.dedup();
                    let files = file_indices.into_iter().filter_map(|index| set.files.get(index).cloned().map(|file| (index, file))).collect();
                    let budget = self.ledger.read_room_of(&play.reread.disks);
                    let started = self
                        .reread_worker
                        .as_mut()
                        .and_then(|worker| worker.start_round(game.normalized_roots(), files, ranges, budget, play.reread.miss_request_bytes, play.reread.open_failures, publish_gate));
                    if let Some(ticket) = started {
                        play.reread.ticket = Some(ticket);
                        play.reread.resume_ranges = remaining_resume;
                        play.reread.round_soft = round_is_soft(&candidates, &selected_ranges, set);
                        play.reread.candidate_r4a1_bytes = play.reread.candidate_r4a1_bytes.saturating_add(candidate_bytes[0]);
                        play.reread.candidate_r4a2_bytes = play.reread.candidate_r4a2_bytes.saturating_add(candidate_bytes[1]);
                        play.reread.candidate_r4c_bytes = play.reread.candidate_r4c_bytes.saturating_add(candidate_bytes[2]);
                        play.reread.kept_r4a1_bytes = play.reread.kept_r4a1_bytes.saturating_add(kept_bytes[0]);
                        play.reread.kept_r4a2_bytes = play.reread.kept_r4a2_bytes.saturating_add(kept_bytes[1]);
                        play.reread.kept_r4c_bytes = play.reread.kept_r4c_bytes.saturating_add(kept_bytes[2]);
                        play.reread.trimmed_bytes = play.reread.trimmed_bytes.saturating_add(candidate_bytes.iter().sum::<u64>().saturating_sub(kept_bytes.iter().sum()));
                        play.reread.s0_bytes_last = s0_bytes;
                        play.reread.reused_bytes_last = reused_bytes;
                        play.reread.rounds = play.reread.rounds.saturating_add(1);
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

    fn reread_stop_gate(&mut self, play: &PlayState, plan: &Plan, now_ms: u64) -> Option<&'static str> {
        // 캐시에서 끝난 것으로 분류돼 청구되지 않은 요청도 플레이당 누적 상한을 넘으면 멈춥니다.
        if play.reread.requested_done >= REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES {
            return Some("play_request_total_cap_64_gib");
        }
        self.world.recheck_plan_stamp(&mut self.plan_file, plan, PLAN_START_REREAD_MAX_BYTES);
        if self.stop.is_stopped() {
            return Some("service_stopping");
        }
        if !self.plan_active || self.world.plan_dirty {
            return Some("plan_inactive_or_changed");
        }
        if plan.generation != play.record.plan_generation || Some(plan.config_stamp) != play.plan_config_stamp {
            return Some("plan_generation_or_config_changed");
        }
        if config_stamp(&self.data_dir) != Some(plan.config_stamp) {
            return Some("config_stamp_changed");
        }
        if self.world.sample != SampleState::Fresh || now_ms.saturating_sub(self.world.last_poll_ms) > REREAD_PROCESS_SAMPLE_MAX_AGE_MS {
            return Some("process_sample_unavailable_or_stale");
        }
        if play.record.arm.as_deref() != Some(Arm::Hold.label()) {
            return Some("hold_arm_disabled");
        }
        let Some(game) = plan.game_index(&play.game).map(|i| &plan.games[i]) else { return Some("game_removed_from_plan") };
        if !game.allow.hold {
            return Some("hold_permission_revoked");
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
        if play.update_started || self.world.tracker.has_update_process(&play.game) || self.world.pending.iter().any(|e| matches!(e, Event::UpdateProcessStarted { game } if game == &play.game)) {
            return Some("update_process_present");
        }
        if play.files_changed || self.world.changed.contains_key(&play.game) || self.world.unwatched.contains(&play.game) {
            return Some("set_file_changed_or_unwatched");
        }
        if self.reread_gates.get(&play.game).map_or(true, |gate| gate.is_blocked()) {
            return Some("file_watch_publish_blocked");
        }
        // 하루 디스크 읽기 예산이 0 이어도 멈추지 않습니다: 캐시에서 끝나는 회차는 예산을 쓰지 않고, 디스크로 가는 요청이 나올 때 작업 스레드가 멈춥니다.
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
        reread_pressure_reason(notice.and_then(LowMemoryNotice::is_low), memory_status().map(|status| status.commit_headroom_mib), &self.pagefile_samples, now_ms)
    }

    fn stop_reread(&mut self, play: &mut PlayState, reason: &str) {
        if !play.reread.started || play.reread.stopped {
            return;
        }
        play.reread.stopped = true;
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
        if changed {
            self.save_ledger();
        }
    }

    fn collect_reread_outcome(&mut self, now_ms: u64) {
        let outcome = self.reread_worker.as_mut().and_then(RereadWorker::try_outcome);
        // 결과가 도착한 뒤에는 작업 스레드가 더는 요청량을 늘리지 않으므로 마지막 바이트까지 정확히 정산합니다.
        self.bill_all_reread_requests();
        if let Some(outcome) = outcome {
            self.apply_reread_outcome(outcome, now_ms);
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
        if let Some(play) = self.play.as_mut().filter(|play| play.reread.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation)) {
            active_stop = absorb_reread_outcome(play, &outcome, now_ms);
            if let Some(worker) = self.reread_worker.as_ref() {
                worker.discard_samples();
            }
        } else if let Some(play) = self.reread_finishing.iter_mut().find(|play| play.reread.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation)) {
            let _ = absorb_reread_outcome(play, &outcome, now_ms);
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

        let warm_candidate = self.warm_candidate(plan, now_ms);
        if let Some((request_index, target)) = warm_candidate {
            if now_ms >= self.warm_requests[request_index].retry_at_ms && self.can_start_idle(&plan.games[target], now_ms) {
                let request_game = self.warm_requests[request_index].game.clone();
                self.warm(plan, target, request_game, now_ms);
                return;
            }
        }

        // 캐시 점검은 재시도 중인 예열과 따로 돕니다. 한 회차에 쓸 수 있는 게임을 모두 차례로 점검하고, 한 번의 호출에서는 한 게임만 점검합니다.
        // 디스크가 바쁘거나 관측하지 못해 점검을 시작하지 못한 게임은 그 회차의 끝으로 되돌려 60초 뒤에 다시 시도하고, 예산이 없는 등 다른 사유로 못 한 게임은 다음 회차에 봅니다.
        if self.probe_round.due(now_ms) {
            let order = probe_order(plan, &|g| self.usable(g, now_ms));
            self.probe_round.begin(now_ms, order);
        }

        let exclude = warm_candidate.map(|(_, target)| target);
        while let Some(target) = self.probe_round.take_next(now_ms) {
            if Some(target) != exclude && plan.games.get(target).is_some_and(|g| self.usable(g, now_ms) && self.can_start_idle(g, now_ms)) {
                if self.probe_game(plan, target, now_ms) == ProbeStart::DiskBusy {
                    self.probe_round.defer(target, self.world.now_ms()); // 그 회차의 끝으로 되돌려 60초 뒤에 다시 시도
                }
                break;
            }
        }
    }

    /// 예열할 요청과 그 게임: 기한이 된 게임 요청(런처·캐시 점검에서 온 것), 기한이 된 일반 요청, 아직 기다리는 요청 순입니다.
    /// 기다리는 요청의 게임도 돌려주므로 호출한 쪽이 그 게임을 캐시 점검에서 뺄 수 있습니다.
    fn warm_candidate(&self, plan: &Plan, now_ms: u64) -> Option<(usize, usize)> {
        let usable = |game: &Game| self.usable(game, now_ms);
        let resolve = |request: &WarmRequest| match request.game.as_deref() {
            Some(name) => plan.game_index(name).filter(|&target| plan.games[target].warm_set().is_some() && usable(&plan.games[target])),
            None => choose_target(plan, &usable),
        };
        let find = |game_request: bool, due_only: bool| {
            let wanted = self.warm_requests.iter().enumerate().filter(|(_, request)| request.game.is_some() == game_request && (!due_only || request.retry_at_ms <= now_ms));
            wanted.into_iter().find_map(|(index, request)| resolve(request).map(|target| (index, target)))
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

    fn enqueue_warm(&mut self, game: Option<String>, now_ms: u64) -> bool {
        if let Some(request) = self.warm_requests.iter_mut().find(|request| request.game == game) {
            request.retry_at_ms = now_ms;
            return false;
        }
        let request = WarmRequest { game: game.clone(), requested_at_ms: now_ms, retry_at_ms: now_ms, retries: 0, waiting: false };
        if game.is_some() {
            let index = self.warm_requests.iter().position(|request| request.game.is_none()).unwrap_or(self.warm_requests.len());
            self.warm_requests.insert(index, request);
        } else {
            self.warm_requests.push_back(request);
        }
        true
    }

    /// 단계의 멈춤 확인과 읽기 예산 저장을 묶은 점검기. 호출한 쪽이 `load`·`disk` 등을 채웁니다.
    fn walk_check<'s>(&'s mut self, kind: Kind, plan: &'s Plan, game: &'s str, disks: &'s [String]) -> WalkCheck<'s> {
        WalkCheck {
            kind,
            world: &mut self.world,
            plan,
            plan_file: &mut self.plan_file,
            game,
            stop: self.stop,
            spend: Spend { ledger: &mut self.ledger, store: &self.store, game, disks, accounted: 0, saved: 0, save_failed: false },
            load: None,
            play_started_ms: 0,
            notice: None,
            disk: None,
            last_observed_ms: 0,
            read_delay: DiskReadDelayWindow::default(),
            foreign: ForeignLoadWindow::default(),
            next_foreign_ms: 0,
            own_read_bytes: 0,
            busy_cause: None,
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

        // 디스크 번호를 모르거나 디스크를 열지 못하는 게임은 하루 읽기 예산을 매길 수 없고 기다려도 나아지지 않으므로, 예산 확인보다 먼저 요청을 끝냅니다.
        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else {
            self.finish_warm_request(&request_game, &game_name);
            self.log_limited(&game_name, WaitAction::Lift, "disk_unknown", &format!("{game_name}: lifting skipped, the game disk is unknown or cannot be sampled"));
            return;
        };

        let disks = game.disk_keys();
        let (room, budget_stop) = self.ledger.game_room(&game_name, &disks, &self.shares);
        if room == 0 {
            self.finish_warm_request(&request_game, &game_name);
            self.log_limited(&game_name, WaitAction::Lift, budget_stop.label(), &format!("{game_name}: lifting skipped, {}", budget_stop.label()));
            return;
        }

        let available = available_mib();
        let allowance = warm_allowance(set.bytes, available, plan.hold_floor_mib, room);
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
            let reason = if disk_state == DiskState::Busy { WaitReason::DiskBusy(BusyCause::Observation) } else { WaitReason::DiskUnknown };
            self.defer_warm_request(&request_game, &game_name, reason, now_ms, BUSY_RETRY_MS);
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
        let mut check = self.walk_check(Kind::Idle, plan, &game_name, &disks);
        check.disk = Some(&monitor);
        check.last_observed_ms = observed_at;
        // 예열 범위 목록 맨 뒤에 붙은 게임이 실행 중이 아닐 때만 예열하는 파일: 열기 직전마다 프로세스 표본을 새로 수집하고, 순회 중 온 변경 알림을 반영함
        let idle_from = set.files.len().saturating_sub(set.idle.files.len());
        if idle_from < set.files.len() {
            check.idle_from = Some(idle_from);
            check.idle_paths = set.files[idle_from..].iter().map(|f| normalize_path(&f.path)).collect();
        }
        let report = guarded_lift(&mut reader, set, allowance, budget_stop, &mut check);
        check.spend.settle(report.read_bytes);
        let (save_failed, busy_cause) = (check.spend.save_failed, check.busy_cause);
        self.after_idle_walk(&format!("lift source={}", set.source.label()), &game_name, &disks, &report, busy_cause, started.elapsed().as_secs_f64(), save_failed);
        // 재시도 시각은 읽기를 시작한 때가 아니라 멈춘 때부터 셉니다 (긴 순회가 끝난 뒤 이미 만료돼 있지 않게).
        let stopped_at_ms = self.world.now_ms();
        if request_game.is_some() && lift_gained_nothing(report.stop == StopReason::Completed, report.read_bytes) {
            self.lift_no_gain_until_ms.insert(game_name.clone(), stopped_at_ms.saturating_add(NO_GAIN_LIFT_PAUSE_MS));
        } else {
            self.lift_no_gain_until_ms.remove(&game_name);
        }
        match report.stop {
            StopReason::Completed => self.finish_lifted_requests(plan, target, &request_game, stopped_at_ms),
            StopReason::BudgetExhausted | StopReason::GameBudgetExhausted => self.finish_warm_request(&request_game, &game_name),
            StopReason::DiskBusy => self.defer_warm_request(&request_game, &game_name, WaitReason::DiskBusy(busy_cause.unwrap_or(BusyCause::Observation)), stopped_at_ms, BUSY_RETRY_MS),
            StopReason::LowMemory => self.defer_warm_request(&request_game, &game_name, WaitReason::MemoryLow, stopped_at_ms, NO_MEMORY_RETRY_MS),
            StopReason::MemoryUnknown => self.defer_warm_request(&request_game, &game_name, WaitReason::MemoryUnknown, stopped_at_ms, NO_MEMORY_RETRY_MS),
            _ => {} // 게임이 실행되거나 멈춤·변경: 일시 중지가 끝나거나 게임이 끝난 뒤 이어서
        }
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

        let (room, budget_stop) = self.ledger.game_room(&game_name, &disks, &self.shares);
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
        let samples = pick_samples(set, PROBE_SAMPLES);
        let started = Instant::now();
        let mut reader = GuardedReader::new(set, game.normalized_roots());
        let mut check = self.walk_check(Kind::Idle, plan, &game_name, &disks);
        check.disk = Some(&monitor);
        check.last_observed_ms = observed_at;
        let result = guarded_probe(&mut reader, &samples, room, budget_stop, &mut check);
        check.spend.settle(result.read_bytes);
        let (save_failed, busy_cause) = (check.spend.save_failed, check.busy_cause);
        let ratio = missing_ratio(&result.samples);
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
            stop_label(result.stop, busy_cause)
        ));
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
                self.enqueue_warm_from_probe(game_name, now);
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
    fn after_idle_walk(&mut self, operation: &str, game: &str, disks: &[String], report: &GuardedReport, busy_cause: Option<BusyCause>, seconds: f64, save_failed: bool) {
        let stopped_because = stop_label(report.stop, busy_cause);
        let line = OpLine {
            op: operation,
            game,
            read_bytes: report.read_bytes,
            cache_hits: report.cache_hits,
            cache_misses: report.cache_misses,
            seconds,
            stopped_because: &stopped_because,
            budget_left_bytes: self.ledger.game_room(game, disks, &self.shares).0,
        };
        self.log(&format!("{} (processed {} MiB, {} files skipped, {} retries)", line.format(), report.processed_bytes >> 20, report.skipped.len(), report.retries));
        for (file, why) in &report.skipped {
            self.log(&format!("{game}: file #{file} skipped ({})", why.label()));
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

/// 게임 시작 시 접근의 단계 설정: 매핑을 유지하는 플레이든 유지하지 않는 플레이든 같은 두 한도(메모리에 없던 비율 10%, 어림한 읽기 4 MiB)를 둡니다.
fn start_touch_options(keep_views: bool, read_budget_bytes: u64, read_budget_stop_reason: StopReason, touch_cap_bytes: u64) -> WalkOptions {
    WalkOptions {
        keep_views,
        read_budget_bytes,
        touch_cap_bytes,
        max_views: MAX_HELD_VIEWS,
        stop_when_cold_share_exceeds: Some(MISS_RATIO_LIMIT),
        max_est_read_bytes: START_TOUCH_READ_CAP_BYTES,
        read_budget_stop_reason,
    }
}

/// 뷰를 모두 해제하고 그 플레이의 매핑 유지 기록을 마무리합니다 (유지 중인 것이 없으면 아무것도 하지 않음).
/// 해제를 늦추지 않으려고 뷰를 먼저 해제하고, 오래 걸릴 수 있는 작업 집합 조회는 하지 않습니다 (매핑을 유지하는 동안 마지막으로 잰 값이 기록에 남아 있음).
fn finish_hold(play: &mut PlayState, reason: ReleaseReason) {
    if play.held.is_empty() {
        return;
    }

    if play.reread.started && !play.reread.stopped && matches!(reason, ReleaseReason::LoadEnded | ReleaseReason::Deadline) {
        play.reread.released_ranges.extend(play.held.held_ranges());
    }
    let held_at_end_mib = play.held.mapped_bytes() >> 20;
    play.held.release_all();
    let _ = play.held.take_released_ranges();
    close_hold_record(play, reason, held_at_end_mib);
}

/// 유지 중인 뷰가 모두 해제된 뒤의 기록: 유지한 시간, 전부 해제한 사유, 마지막까지 유지한 양, 단계 해제 횟수와 해제한 양, 매핑을 유지하는 동안의 가용 메모리 최소.
fn close_hold_record(play: &mut PlayState, reason: ReleaseReason, held_at_end_mib: u64) {
    let r = &mut play.record;
    r.held_seconds = play.hold_started.map_or(0.0, |t| t.elapsed().as_secs_f64());
    r.release_reason = Some(reason.label().to_string());
    r.held_at_end_mib = held_at_end_mib;
    r.staged_release_batches = play.staged_batches;
    r.staged_released_mib = play.staged_released_bytes >> 20;
    r.available_min_mib_while_holding = play.available_min_mib;
    r.pagefile_written_bytes_while_holding = play.pagefile_at_hold_start.zip(pagefile_written_bytes()).map(|(a, b)| b.saturating_sub(a));
    play.stepping = false;
}

/// 단계 해제가 끝난 뒤의 기록: 유지 중인 뷰가 남지 않았으면 (다 해제했거나, 마지막 뷰를 해제한 직후 메모리가 회복돼 `Recovered` 로 끝나도) 매핑 유지 기록을 한 번 닫습니다.
/// 다음 단계에는 유지 중인 뷰가 없어 유지 함수가 건너뛰므로 여기서 닫지 않으면 해제한 사유·시간·누계가 기록에 빠집니다.
fn close_step_record(play: &mut PlayState, report: &StepReport) {
    match report.end {
        StepEnd::Exhausted => close_hold_record(play, ReleaseReason::LowMemory, 0),
        StepEnd::All(reason) => close_hold_record(play, reason, report.released_all_bytes >> 20),
        StepEnd::Recovered if play.held.is_empty() => close_hold_record(play, ReleaseReason::LowMemory, 0),
        StepEnd::Recovered | StepEnd::Limited => {}
    }
}

/// 가용 메모리·커밋 여유와 시스템의 메모리 부족 알림을 한꺼번에 잽니다 (조회 실패는 `None`).
fn measure_memory(notice: Option<&LowMemoryNotice>) -> MemoryReading {
    memory_reading(memory_status(), notice.map(LowMemoryNotice::is_low))
}

/// 잰 값을 판정 입력으로 바꿉니다. 알림 조회가 실패하면 정상(`Some(false)`)으로 보지 않고 가용 메모리를 모름으로 둬, `memory_decision` 이 전부 놓게 합니다.
fn memory_reading(status: Option<MemoryStatus>, signal: Option<Option<bool>>) -> MemoryReading {
    let lookup_failed = signal == Some(None);
    MemoryReading {
        available_mib: status.map(|s| s.available_mib).filter(|_| !lookup_failed),
        commit_headroom_mib: status.map(|s| s.commit_headroom_mib),
        low_memory_signal: signal == Some(Some(true)),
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
    /// 지금까지 실제 캐시 미스 읽기량과 마지막으로 저장한 때의 값.
    accounted: u64,
    saved: u64,
    save_failed: bool,
}

impl Spend<'_> {
    fn account(&mut self, read_bytes: u64) {
        let add = read_bytes.saturating_sub(self.accounted);
        self.ledger.add_game_read_to(self.game, self.disks, add);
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
    kind: Kind,
    world: &'a mut World,
    plan: &'a Plan,
    plan_file: &'a mut PlanFile,
    game: &'a str,
    stop: &'a StopSignal,
    spend: Spend<'a>,
    /// 게임이 실행된 순간의 게임 시작 시 접근만: 게임 읽기 기록과 플레이 시작 때.
    load: Option<&'a mut LoadMonitor>,
    play_started_ms: u64,
    /// 게임이 실행된 순간의 게임 시작 시 접근만: 시스템의 메모리 부족 알림 (묶음마다 매핑을 유지하는 동안과 같은 긴급 판정).
    notice: Option<&'a LowMemoryNotice>,
    /// 예열·캐시 점검만: 실제 진행량이 1 MiB 늘 때마다 읽기를 멈추고 디스크 부하를 잼.
    disk: Option<&'a DiskMonitor>,
    last_observed_ms: u64,
    read_delay: DiskReadDelayWindow,
    /// 10초 관측 사이의 다른 프로그램 디스크 작업 감지: 표본 창, 다음 표본 시각, 지금까지 우리가 디스크 읽기로 센 바이트.
    foreign: ForeignLoadWindow,
    next_foreign_ms: u64,
    own_read_bytes: u64,
    /// 마지막으로 `disk_busy` 를 돌려준 사유 (로그 줄용).
    busy_cause: Option<BusyCause>,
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
        if let Some((delta, elapsed)) = self.world.poll(self.plan, TOUCH_POLL_MS) {
            let now = self.world.now_ms();
            if let Some(load) = self.load.as_mut() {
                load.record(now, delta, elapsed);
            }
        }

        self.world.drain_notices();
        let reread_cap = if self.kind == Kind::Idle { PLAN_MAX_BYTES } else { PLAN_START_REREAD_MAX_BYTES };
        self.world.watch_plan_stamp(self.plan_file, self.plan, reread_cap);
        let reading = measure_memory(self.notice);
        let available = reading.available_mib;
        let emergency =
            self.kind == Kind::Start && matches!(memory_decision(&reading, self.plan.hold_floor_mib, false), MemoryDecision::All(ReleaseReason::SystemLowMemory | ReleaseReason::CommitLow));
        let (w, game) = (&*self.world, self.game);
        let mine = w.tracker.play().filter(|p| p.game == game);
        let ended_queued = w.pending.iter().any(|e| matches!(e, Event::PlayEnded { game: g, .. } if g == game));
        let signals = Signals {
            service_stopping: self.stop.is_stopped(),
            sample: w.sample,
            game_active: w.tracker.game_active(),
            play_ended: ended_queued || (self.kind == Kind::Start && mine.is_none()),
            game_absent: mine.is_some() && !w.tracker.game_present_now(),
            ambiguous: mine.is_some_and(|p| p.ambiguous),
            overlap: w.tracker.overlapping(),
            big_read: self.load.as_ref().is_some_and(|l| l.big_read_started()),
            files_changed: w.changed.contains_key(game) || w.unwatched.contains(game),
            // 게임이 실행 중이 아닐 때의 단계는 업데이트 프로세스로 멈추지 않음 (런처 목록은 모든 게임에 같고, 그 사건은 플레이 중인 게임에만 나옴)
            update_process: self.kind == Kind::Start && w.pending.iter().any(|e| matches!(e, Event::UpdateProcessStarted { game: g } if g == game)),
            plan_changed: w.plan_dirty,
            deadline: self.kind == Kind::Start && w.now_ms().saturating_sub(self.play_started_ms) >= HOLD_DEADLINE_MS,
            memory_low: include_memory && available.is_some() && !may_grab(available, next_bundle_bytes, self.plan.hold_floor_mib),
            memory_unknown: include_memory && available.is_none(),
            memory_emergency: include_memory && emergency,
        };
        stop_reason(self.kind, &signals)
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
                if monitor.foreign_busy(&mut self.foreign, now, self.own_read_bytes) {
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
    let excluded_file_refs: HashSet<u64> = play.reread.excluded_files.iter().filter_map(|i| set.files.get(*i).map(|f| f.file_ref)).collect();
    let mut blocked: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    let mut match_blocked: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    for range in &play.reread.excluded_ranges {
        let Some(file_ref) = set.files.get(range.file).map(|file| file.file_ref) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        insert_interval(blocked.entry(file_ref).or_default(), range.offset, end);
        insert_interval(match_blocked.entry(file_ref).or_default(), range.offset, end);
    }
    // 매핑을 유지할 수 있는 파일은 처음에 유지한 범위와 지금 유지 중인 범위를 첫 로딩 후보에서 뺍니다 (유지하지 못한 범위만 후보). 매핑을 유지할 수 없는 파일은 범위 전체가 후보입니다.
    let mut touched: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    let held_now = play.held.held_ranges();
    for range in play.reread.touched_ranges.iter().chain(&held_now) {
        let Some(file) = set.files.get(range.file).filter(|file| file.hold) else { continue };
        let Some(end) = range.offset.checked_add(range.length) else { continue };
        insert_interval(touched.entry(file.file_ref).or_default(), range.offset, end);
    }
    let mut first_load_blocked = blocked.clone();
    for (file_ref, spans) in &touched {
        for (&start, &end) in spans {
            insert_interval(first_load_blocked.entry(*file_ref).or_default(), start, end);
        }
    }
    for range in &held_now {
        let Some(file) = set.files.get(range.file).filter(|file| file.hold) else { continue };
        let Some(end) = range.offset.checked_add(range.length) else { continue };
        insert_interval(match_blocked.entry(file.file_ref).or_default(), range.offset, end);
    }
    let mut output = Vec::new();
    let holdable_first_load = play.reread.first_load_holdable;
    append_reread_candidates(&mut output, &mut first_load_blocked, set, &set.ranges, CandidateCohort::FirstLoad, &excluded_file_refs, holdable_first_load);
    append_reread_candidates(&mut output, &mut blocked, set, &play.reread.released_ranges, CandidateCohort::Released, &excluded_file_refs, holdable_first_load);
    // 같은 바이트는 한 부분에만 둡니다: 경기 범위는 첫 로딩·해제된 부분이 이미 가진 구간을 뺍니다.
    for candidate in &output {
        let Some(file) = set.files.get(candidate.range.file) else { continue };
        insert_interval(match_blocked.entry(file.file_ref).or_default(), candidate.range.offset, candidate.range.offset + candidate.range.length);
    }
    append_reread_candidates(&mut output, &mut match_blocked, set, &set.match_ranges, CandidateCohort::Match, &excluded_file_refs, holdable_first_load);
    prioritize_resume_candidates(output, &play.reread.resume_ranges, &set.files)
}

fn append_reread_candidates(
    output: &mut Vec<RereadCandidate>,
    blocked: &mut HashMap<u64, BTreeMap<u64, u64>>,
    set: &SetData,
    ranges: &[Range],
    cohort: CandidateCohort,
    excluded_file_refs: &HashSet<u64>,
    holdable_first_load: bool,
) {
    for range in ranges {
        let eligible = |file: &crate::plan::SetFile| match cohort {
            CandidateCohort::FirstLoad => !file.hold || holdable_first_load,
            CandidateCohort::Match => true,
            CandidateCohort::Released => file.hold,
        };
        let Some(file) = set.files.get(range.file).filter(|file| file.in_roots && eligible(file) && !excluded_file_refs.contains(&file.file_ref)) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        let blocked_file = blocked.entry(file.file_ref).or_default();
        let pieces = unblocked_pieces(blocked_file, range.offset, end);
        insert_interval(blocked_file, range.offset, end);
        for (start, end) in pieces.into_iter().filter(|(start, end)| start < end) {
            let piece = Range { file: range.file, offset: start, length: end - start, grade: range.grade };
            output.push(RereadCandidate { range: piece, cohort, resume: false });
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
        }));
    }
    output
}

fn unselected_resume_ranges(pending: &[Range], selected: &[Range], files: &[crate::plan::SetFile]) -> Vec<Range> {
    let mut selected_by_file: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
    for range in selected {
        let Some(file_ref) = files.get(range.file).map(|file| file.file_ref) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        insert_interval(selected_by_file.entry(file_ref).or_default(), range.offset, end);
    }
    let mut remaining = Vec::new();
    for range in pending {
        let Some(file_ref) = files.get(range.file).map(|file| file.file_ref) else { continue };
        let Some(end) = range.offset.checked_add(range.length).filter(|end| range.length > 0 && *end > range.offset) else { continue };
        let pieces = selected_by_file.get(&file_ref).map_or_else(|| vec![(range.offset, end)], |spans| unblocked_pieces(spans, range.offset, end));
        remaining.extend(pieces.into_iter().filter(|(start, end)| start < end).map(|(start, end)| Range { file: range.file, offset: start, length: end - start, grade: range.grade }));
    }
    remaining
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

/// 회차가 유지하지 못한 매핑 유지 가능 첫 로딩 범위만 골랐는가 (캐시에 있다는 근거가 약한 탐색 회차).
fn round_is_soft(candidates: &[RereadCandidate], selected: &[Range], set: &SetData) -> bool {
    let soft: HashSet<(usize, u64, u8)> = candidates
        .iter()
        .filter(|candidate| candidate.cohort == CandidateCohort::FirstLoad && set.files.get(candidate.range.file).is_some_and(|file| file.hold))
        .map(|candidate| (candidate.range.file, candidate.range.offset, candidate.range.grade))
        .collect();
    !selected.is_empty() && selected.iter().all(|range| soft.contains(&(range.file, range.offset, range.grade)))
}

fn cohort_bytes(candidates: &[RereadCandidate]) -> [u64; 3] {
    let mut bytes = [0u64; 3];
    for candidate in candidates {
        let index = match candidate.cohort {
            CandidateCohort::FirstLoad => 0,
            CandidateCohort::Released => 1,
            CandidateCohort::Match => 2,
        };
        bytes[index] = bytes[index].saturating_add(candidate.range.length);
    }
    bytes
}

fn selected_cohort_bytes(candidates: &[RereadCandidate], selected: &[Range]) -> [u64; 3] {
    let cohort_by_range: HashMap<(usize, u64, u8), CandidateCohort> =
        candidates.iter().map(|candidate| ((candidate.range.file, candidate.range.offset, candidate.range.grade), candidate.cohort)).collect();
    let mut bytes = [0u64; 3];
    for range in selected {
        let Some(cohort) = cohort_by_range.get(&(range.file, range.offset, range.grade)) else {
            continue;
        };
        let index = match cohort {
            CandidateCohort::FirstLoad => 0,
            CandidateCohort::Released => 1,
            CandidateCohort::Match => 2,
        };
        bytes[index] = bytes[index].saturating_add(range.length);
    }
    bytes
}

fn bill_reread_requests(play: &mut PlayState, ledger: &mut Ledger) -> bool {
    let Some(ticket) = play.reread.ticket.as_ref() else { return false };
    // 하루 예산에는 디스크로 간 것으로 분류한 요청만 청구합니다 (캐시에서 끝난 요청은 청구하지 않음).
    let on_disk = ticket.disk_bytes.load(std::sync::atomic::Ordering::Acquire);
    let previously_billed = ticket.billed_bytes.swap(on_disk, std::sync::atomic::Ordering::AcqRel);
    let delta = on_disk.saturating_sub(previously_billed);
    if delta == 0 {
        return false;
    }
    ledger.add_read_to(&play.reread.disks, delta);
    true
}

/// 플레이 끝 로그 줄에 붙이는 다시 읽기 요약: 켜져 있던 시간, 회차 수, 캐시에서 끝난 양, 디스크로 간 요청 양, 건너뛴 사유별 횟수.
fn reread_summary(state: &RereadPlayState) -> String {
    let active = state.active_seconds.or_else(|| state.started_at.map(|at| at.elapsed().as_secs_f64())).unwrap_or(0.0);
    let skipped = if state.skipped_reasons.is_empty() { "none".to_string() } else { state.skipped_reasons.iter().map(|(reason, n)| format!("{reason}={n}")).collect::<Vec<_>>().join(",") };
    format!("active {active:.0} s, {} rounds, cache {} MiB, disk {} KiB, skipped {skipped}", state.rounds, state.cache_hit_bytes >> 20, state.miss_request_bytes >> 10)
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
    record.reread_miss_request_bytes = Some(play.reread.miss_request_bytes);
    let in_flight = play.reread.ticket.as_ref().map_or(0, |ticket| ticket.requested_bytes.load(std::sync::atomic::Ordering::Acquire));
    record.reread_requested_bytes = Some(play.reread.requested_done.saturating_add(in_flight));
    record.reread_active_seconds = play.reread.active_seconds.or_else(|| play.reread.started_at.map(|at| at.elapsed().as_secs_f64()));
    record.reread_skipped_reasons = play.reread.skipped_reasons.clone();
}

fn absorb_reread_outcome(play: &mut PlayState, outcome: &RereadOutcome, _now_ms: u64) -> Option<&'static str> {
    if !play.reread.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation) {
        return None;
    }
    play.reread.ticket = None;
    play.reread.previous = None;
    play.reread.requested_done = play.reread.requested_done.saturating_add(outcome.requested_bytes);
    play.reread.round_elapsed_ms = play.reread.round_elapsed_ms.saturating_add(outcome.elapsed_ms);
    play.reread.thread_cpu_ms = play.reread.thread_cpu_ms.saturating_add(outcome.thread_cpu_ms);
    play.reread.oplock_rejected = play.reread.oplock_rejected.saturating_add(outcome.oplock_rejected);
    play.reread.oplock_broken = play.reread.oplock_broken.saturating_add(outcome.oplock_broken);
    play.reread.open_errors = play.reread.open_errors.saturating_add(outcome.open_errors);
    play.reread.open_failures = play.reread.open_failures.saturating_add(outcome.open_failures);
    play.reread.misses = play.reread.misses.saturating_add(outcome.misses);
    play.reread.cache_hit_bytes = play.reread.cache_hit_bytes.saturating_add(outcome.cache_hits);
    play.reread.miss_request_bytes = play.reread.miss_request_bytes.saturating_add(outcome.miss_bytes);
    // 유지하지 못한 매핑 유지 가능 범위만 고른 탐색 회차의 빗나감은 연속 빗나감으로 세지 않습니다 (그 범위는 후보에서 빠지고 16 MiB 한도는 그대로): 뒤이어 해제되는 단계 해제분을 읽을 수 있게 남깁니다.
    if outcome.had_miss && !play.reread.round_soft {
        play.reread.consecutive_miss_rounds = play.reread.consecutive_miss_rounds.saturating_add(1);
    } else if !outcome.had_miss {
        play.reread.consecutive_miss_rounds = 0;
    }
    play.reread.round_soft = false;
    play.reread.excluded_files.extend(outcome.excluded_files.iter().copied());
    play.reread.excluded_ranges.extend(outcome.excluded_ranges.iter().copied());
    play.reread.resume_ranges.extend(outcome.resume_ranges.iter().copied());

    let stop_reason = if outcome.cancel_wait_max_ms > REREAD_CANCEL_MAX_MS as f64 {
        Some("cancel_completion_over_100ms")
    } else if outcome.opened_files > 0 && u64::from(outcome.oplock_rejected) * 2 > u64::from(outcome.opened_files) {
        Some("oplock_not_granted_for_most_files")
    } else if outcome.stopped_reason == Some("play_miss_budget") {
        Some("miss_request_budget_16_mib")
    } else if outcome.budget_exhausted {
        Some("daily_read_budget_exhausted")
    } else if outcome.stop_play {
        Some(outcome.stopped_reason.unwrap_or("reread_worker_stopped"))
    } else if play.reread.consecutive_miss_rounds >= 2 {
        Some("two_consecutive_missed_rounds")
    } else {
        None
    };
    sync_reread_record(play);
    stop_reason
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::touch_walk::{plan_windows, walk};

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
        let mut spend = Spend { ledger: &mut ledger, store: &store, game: "test", disks: &disks, accounted: 0, saved: 0, save_failed: false };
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
    fn r4_candidates_cover_first_load_and_released_ranges_exclude_misses_and_deduplicate_match_ranges() {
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
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        play.reread.first_load_holdable = true;
        play.reread.released_ranges.push(Range { file: 1, offset: 4 * MIB, length: MIB, grade: 3 });
        play.reread.excluded_ranges.push(Range { file: 0, offset: 0, length: MIB / 2, grade: 4 });

        let candidates = reread_candidates(&play, &set);
        assert_eq!(cohort_bytes(&candidates), [9 * MIB / 2, MIB, MIB], "쥘 수 있는 파일 b 의 첫 로딩 범위 2 MiB 도 후보");
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::FirstLoad && candidate.range.offset == MIB / 2));
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::FirstLoad && candidate.range.file == 1 && candidate.range.length == 2 * MIB));
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::Released && candidate.range.file == 1));
        assert!(candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::Match && candidate.range.file == 2));
        assert!(!candidates.iter().any(|candidate| candidate.cohort == CandidateCohort::Match && candidate.range.file == 0), "ranges 가 match_ranges 와 겹치는 바이트를 소유");
    }

    #[test]
    fn r4_a_range_held_now_is_no_candidate_and_the_rest_of_its_first_load_range_is_not_repeated_as_a_match_range() {
        let dir = temp_dir("r4_match_held_piece");
        std::fs::create_dir_all(&dir).unwrap();
        let mut play = play_holding_views(&dir, "g");
        play.reread.first_load_holdable = true;
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 1,
            cap_bytes: 4 * MIB,
            bytes: 2 * MIB,
            files: vec![crate::plan::SetFile { path: "held.pak".into(), file_ref: 10, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: true, change_time: None }],
            ranges: vec![Range { file: 0, offset: 0, length: 2 * MIB, grade: 7 }],
            match_ranges: vec![Range { file: 0, offset: 0, length: 2 * MIB, grade: 5 }],
            match_ranges_problem: None,
            idle: Default::default(),
            fingerprint: 0,
        };

        let candidates = reread_candidates(&play, &set);
        assert_eq!(candidates.len(), 1);
        assert_eq!(candidates[0].cohort, CandidateCohort::FirstLoad);
        assert_eq!(candidates[0].range, Range { file: 0, offset: MIB, length: MIB, grade: 7 });
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_first_load_ranges_of_holdable_files_that_were_not_touched_at_the_start_are_candidates() {
        let set = SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 16 * MIB,
            bytes: 4 * MIB,
            files: vec![crate::plan::SetFile { path: "h".into(), file_ref: 20, length: 16 * MIB, mtime_filetime: 0, in_roots: true, hold: true, change_time: None }],
            ranges: vec![Range { file: 0, offset: 0, length: 4 * MIB, grade: 5 }],
            match_ranges: vec![Range { file: 0, offset: 2 * MIB, length: 4 * MIB, grade: 3 }],
            match_ranges_problem: None,
            idle: Default::default(),
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        play.reread.first_load_holdable = true;
        // 처음에 [0, 1 MiB) 만 유지했다가 로딩이 끝나 해제됨: 해제된 범위는 해제된 부분, 유지하지 못한 [1, 4 MiB) 는 첫 로딩 부분
        play.reread.touched_ranges.push(Range { file: 0, offset: 0, length: MIB, grade: 5 });
        play.reread.released_ranges.push(Range { file: 0, offset: 0, length: MIB, grade: 5 });
        let candidates = reread_candidates(&play, &set);
        assert_eq!(cohort_bytes(&candidates), [3 * MIB, MIB, 2 * MIB]);
        // 캐시에 있다는 근거가 없으면(캐시에 없는 비율 초과 등으로 게임 시작 시 접근이 멈춤) 유지하지 못한 범위는 후보가 아님
        play.reread.first_load_holdable = false;
        assert_eq!(cohort_bytes(&reread_candidates(&play, &set))[0], 0);
        play.reread.first_load_holdable = true;
        assert!(candidates.iter().any(|c| c.cohort == CandidateCohort::FirstLoad && c.range == Range { file: 0, offset: MIB, length: 3 * MIB, grade: 5 }));

        // 처음에 범위 전체를 유지했다면 첫 로딩 후보는 없음 (해제된 부분에 들지 않은 범위는 경기 범위로만 남음)
        let mut all_touched = bare_play("g");
        all_touched.reread.first_load_holdable = true;
        all_touched.reread.touched_ranges.push(Range { file: 0, offset: 0, length: 4 * MIB, grade: 5 });
        assert_eq!(cohort_bytes(&reread_candidates(&all_touched, &set)), [0, 0, 4 * MIB]);

        // 실패한 범위는 그대로 제외
        let mut failed = bare_play("g");
        failed.reread.first_load_holdable = true;
        failed.reread.excluded_ranges.push(Range { file: 0, offset: 0, length: 4 * MIB, grade: 5 });
        assert_eq!(cohort_bytes(&reread_candidates(&failed, &set))[0], 0);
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
            fingerprint: 0,
        };
        let mut play = bare_play("g");
        play.reread.first_load_holdable = true;
        // 해제된 [0, 1 MiB) 와 경기 [0, 2 MiB) 가 겹침: 겹치는 바이트는 해제된 부분에만 두고 경기 부분은 나머지 [1, 2 MiB)
        play.reread.touched_ranges.push(Range { file: 0, offset: 0, length: MIB, grade: 5 });
        play.reread.released_ranges.push(Range { file: 0, offset: 0, length: MIB, grade: 5 });
        let candidates = reread_candidates(&play, &set);
        assert_eq!(cohort_bytes(&candidates), [2 * MIB, MIB, MIB], "b, c 의 첫 로딩 2 MiB, 풀린 1 MiB, 경기 1 MiB");
        assert!(candidates.iter().any(|c| c.cohort == CandidateCohort::Match && c.range == Range { file: 0, offset: MIB, length: MIB, grade: 3 }));

        // 게임 시작 시 접근에서 열기·매핑에 실패한 파일(c)은 후보에서 빠짐
        play.reread.excluded_files.insert(2);
        assert_eq!(cohort_bytes(&reread_candidates(&play, &set))[0], MIB);

        // 일시 중지 중인 파일(b)은 엔진의 일시 중지 목록으로 뺌
        let dir = temp_dir("candidates_paused");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.pause_files_until_ms.entry("g".into()).or_default().insert(normalize_path("C:/g/b.pak"), 10_000);
        let live = engine.live_set("g", &set, 0);
        assert_eq!(cohort_bytes(&reread_candidates(&play, &live))[0], 0, "b 는 쉬고 c 는 실패");
        let expired = engine.live_set("g", &set, 20_000);
        assert_eq!(cohort_bytes(&reread_candidates(&play, &expired))[0], MIB, "쉼이 끝나면 b 가 돌아옴");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_soft_round_miss_does_not_count_toward_two_consecutive_misses_and_budget_exhaustion_is_kept() {
        let miss = |generation| RereadOutcome { generation, miss_bytes: GUARDED_READ_BYTES, misses: 1, had_miss: true, ..RereadOutcome::default() };
        let ticket = |generation| RereadTicket {
            generation,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        };
        let mut play = bare_play("g");
        play.reread.started = true;
        // 유지하지 못한 범위만 고른 탐색 회차가 두 번 빗나가도 멈추지 않아, 뒤이어 해제되는 단계 해제분을 읽을 수 있음
        for generation in 1..=3 {
            play.reread.ticket = Some(ticket(generation));
            play.reread.round_soft = true;
            assert_eq!(absorb_reread_outcome(&mut play, &miss(generation), 0), None);
        }
        assert_eq!(play.reread.consecutive_miss_rounds, 0);
        // 단계 해제로 해제된 범위가 들어온 뒤에도 같은 플레이가 계속 읽을 수 있고, 해제된 범위가 후보가 됨
        play.reread.released_ranges.push(Range { file: 0, offset: 0, length: MIB, grade: 1 });
        assert!(!play.reread.stopped);
        // 일반 회차의 두 번 연속 빗나감은 그대로 멈춤
        for generation in 4..=5 {
            play.reread.ticket = Some(ticket(generation));
            let stop = absorb_reread_outcome(&mut play, &miss(generation), 0);
            assert_eq!(stop.is_some(), generation == 5);
        }

        // 취소가 멈춤 사유를 가렸어도 예산 초과는 따로 남아 멈춤
        play.reread.ticket = Some(ticket(6));
        let cancelled = RereadOutcome { generation: 6, stopped_reason: Some("generation_invalidated"), budget_exhausted: true, ..RereadOutcome::default() };
        assert_eq!(absorb_reread_outcome(&mut play, &cancelled, 0), Some("daily_read_budget_exhausted"));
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
    fn r4_ending_a_play_with_a_round_in_flight_does_not_block_the_next_play_of_the_same_game() {
        let dir = temp_dir("reread_restart");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let gate = Arc::new(PublishGate::new());
        engine.reread_gates.insert("g".into(), Arc::clone(&gate));
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.disks = vec!["disk 1".into()];
        play.reread.ticket = engine.reread_worker.as_mut().unwrap().start_round(Vec::new(), Vec::new(), Vec::new(), 0, 0, 0, Arc::clone(&gate));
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
        let next = engine.reread_worker.as_mut().unwrap().start_round(Vec::new(), Vec::new(), Vec::new(), 0, 0, 0, gate);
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

    #[test]
    fn r4_a_round_continues_its_unread_suffix_before_normal_candidates() {
        let files = vec![crate::plan::SetFile { path: "a".into(), file_ref: 10, length: 8 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None }];
        let original = RereadCandidate { range: Range { file: 0, offset: 0, length: 3 * MIB, grade: 7 }, cohort: CandidateCohort::FirstLoad, resume: false };
        let pending = [Range { file: 0, offset: MIB, length: MIB, grade: 7 }];
        let prioritized = prioritize_resume_candidates(vec![original], &pending, &files);
        assert_eq!(prioritized.len(), 3);
        assert!(prioritized.iter().any(|candidate| candidate.resume && candidate.range.offset == MIB && candidate.range.length == MIB));

        let not_sent = unselected_resume_ranges(&pending, &[Range { file: 0, offset: MIB, length: MIB / 2, grade: 7 }], &files);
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

        // R4 는 디스크 전체 예산에만 들어가고 그 게임의 게임별 할당량은 줄이지 않음
        let shares = GameShares { games_per_disk: BTreeMap::from([("disk 1".to_string(), 2)]), set_bytes: BTreeMap::new() };
        assert!(ledger.games.get("g").map_or(true, |game| game.read_bytes_today_by_disk.is_empty()));
        assert_eq!(ledger.game_room("g", &play.reread.disks, &shares).0, DAILY_DISK_READ_BYTES / 2);
    }

    #[test]
    fn r4_two_missed_rounds_or_a_slow_cancel_stop_the_play() {
        let miss = |generation| RereadOutcome { generation, miss_bytes: GUARDED_READ_BYTES, misses: 1, had_miss: true, ..RereadOutcome::default() };
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.ticket = Some(RereadTicket {
            generation: 1,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        });
        assert_eq!(absorb_reread_outcome(&mut play, &miss(1), 0), None);
        assert_eq!(play.reread.consecutive_miss_rounds, 1);
        play.reread.ticket = Some(RereadTicket {
            generation: 2,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        });
        assert_eq!(absorb_reread_outcome(&mut play, &miss(2), 0), Some("two_consecutive_missed_rounds"));

        play.reread.ticket = Some(RereadTicket {
            generation: 3,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        });
        let slow = RereadOutcome { generation: 3, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        assert_eq!(absorb_reread_outcome(&mut play, &slow, 0), Some("cancel_completion_over_100ms"));
    }

    #[test]
    fn r4_stops_when_rh_is_rejected_for_most_files_in_a_round() {
        let mut play = bare_play("g");
        play.reread.started = true;
        play.reread.ticket = Some(RereadTicket {
            generation: 9,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        });
        let outcome = RereadOutcome { generation: 9, opened_files: 3, oplock_rejected: 2, ..RereadOutcome::default() };
        assert_eq!(absorb_reread_outcome(&mut play, &outcome, 0), Some("oplock_not_granted_for_most_files"));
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

    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    /// 실제 파일을 매핑해 유지 중인 뷰가 있는 플레이 (그 게임 이름으로).
    fn play_holding_views(dir: &std::path::Path, game: &str) -> PlayState {
        let path = dir.join("a.bin");
        std::fs::write(&path, vec![7u8; MIB as usize]).unwrap();
        let p = std::fs::canonicalize(&path).unwrap().to_string_lossy().into_owned();
        let (file_ref, length, mtime_filetime) = crate::os::mapping::file_identity(&crate::os::mapping::open_shared(&p).unwrap()).unwrap();
        let set = crate::plan::SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: length,
            bytes: length,
            files: vec![crate::plan::SetFile { path: p.clone(), file_ref, length, mtime_filetime, in_roots: true, hold: true, change_time: None }],
            ranges: vec![crate::plan::Range { file: 0, offset: 0, length, grade: 0 }],
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            fingerprint: 0,
        };
        let mut mapper = Mapper::new(&set, vec![normalize_path(&std::fs::canonicalize(dir).unwrap().to_string_lossy())]);
        let report = walk(&mut mapper, &plan_windows(&set), WalkOptions::unlimited(true, u64::MAX), &mut Never);
        let mut held = HeldViews::default();
        held.extend(report.held);
        assert!(!held.is_empty());
        PlayState {
            game: game.into(),
            started_ms: 0,
            load: LoadMonitor::default(),
            record: PlayRecord { game: game.into(), ..PlayRecord::default() },
            held,
            hold_started: None,
            set_fingerprint: None,
            hold_set_fingerprint: None,
            plan_config_stamp: None,
            available_min_mib: None,
            pagefile_at_hold_start: None,
            next_ws_ms: 0,
            update_started: false,
            files_changed: false,
            low_memory: None,
            stepping: false,
            staged_batches: 0,
            staged_released_bytes: 0,
            reread: RereadPlayState::default(),
        }
    }

    #[test]
    fn r4_hold_ranges_join_r4a2_only_when_load_or_deadline_releases_them() {
        let dir = temp_dir("r4_release_reason");
        std::fs::create_dir_all(&dir).unwrap();
        for reason in [ReleaseReason::LoadEnded, ReleaseReason::Deadline] {
            let mut released = play_holding_views(&dir, "g");
            released.reread.started = true;
            finish_hold(&mut released, reason);
            assert_eq!(released.reread.released_ranges, [Range { file: 0, offset: 0, length: MIB, grade: 0 }]);
        }

        let mut pressure = play_holding_views(&dir, "g");
        pressure.reread.started = true;
        finish_hold(&mut pressure, ReleaseReason::LowMemory);
        assert!(pressure.reread.released_ranges.is_empty());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r1_a_restamp_with_the_same_generation_does_not_stop_a_walk_but_a_new_generation_or_a_broken_file_does() {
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
        world.watch_plan_stamp(&mut file, &plan, PLAN_MAX_BYTES);
        assert!(!world.plan_dirty);
        assert!(matches!(file.read(), PlanRead::Ok(p) if p.generation == 7 && p.stamped_at_filetime == 1_340_902_080_000_000_000));
        world.last_stamp_ms = 0;
        world.watch_plan_stamp(&mut file, &plan, PLAN_MAX_BYTES);
        assert!(!world.plan_dirty);

        // 세대가 바뀜 (아래 쓰기들은 바로 앞에 읽은 파일과 길이가 다르게 둠: 수정 시각이 같은 눈금에 찍혀도 변경으로 보이게)
        world.last_stamp_ms = 0;
        std::fs::write(&path, plan_bytes_with("\"generation\": 7", "\"generation\": 800")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_MAX_BYTES);
        assert!(world.plan_dirty);

        // 세대는 같지만 범위 목록이 달라짐 (지문이 바뀜)
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        std::fs::write(&path, plan_bytes_with("134090150000000000", "1340901500000000000")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_MAX_BYTES);
        assert!(world.plan_dirty);

        // 설정 표시가 바뀜
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        std::fs::write(&path, plan_bytes_with("\"length\": 12034", "\"length\": 1203456")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_MAX_BYTES);
        assert!(world.plan_dirty);

        // 읽을 수 없음
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        std::fs::write(&path, b"nope").unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_MAX_BYTES);
        assert!(world.plan_dirty);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r7_a_start_touch_rereads_a_changed_plan_file_once_within_4_mib_and_stops_only_when_it_differs_or_is_too_big() {
        let dir = temp_dir("restamp_start");
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, EXAMPLE).unwrap();
        let mut file = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = file.read() else { panic!("plan should read") };
        let (_tx, rx) = channel();
        let mut world = World::new(Instant::now().checked_sub(Duration::from_secs(5)).unwrap(), rx);

        // 새로 찍기만 한 것: 세대·설정 표시·하한·범위 목록(파일별 hold·등급)·허락이 같으면 멈추지 않음
        std::fs::write(&path, plan_bytes_with("134090208000000000", "1340902080000000000")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_START_REREAD_MAX_BYTES);
        assert!(!world.plan_dirty);
        assert!(!file.changed_since_read(), "다시 읽은 것이 캐시에 남아 다음 지시 파일 확인이 새로 찍힌 시각을 받음");

        // 세 가지 다른 값: 가용 메모리 하한, 파일별 hold, 범위의 등급
        for (from, to) in [("\"hold_floor_mib\": 4096", "\"hold_floor_mib\": 204800"), ("\"hold\": true}", "\"hold\": false}"), ("1048576, 7]", "1048576, 6]")] {
            world.plan_dirty = false;
            world.last_stamp_ms = 0;
            std::fs::write(&path, plan_bytes_with(from, to)).unwrap();
            world.watch_plan_stamp(&mut file, &plan, PLAN_START_REREAD_MAX_BYTES);
            assert!(world.plan_dirty, "{from}");
        }

        // 읽기 상한(4 MiB)을 넘으면 읽지 않고 멈춤: 읽지 않았으므로 파일은 아직 읽지 않은 것으로 남음
        world.plan_dirty = false;
        world.last_stamp_ms = 0;
        let mut padded = plan_bytes_with("134090208000000000", "13409020800000000000");
        padded.resize(padded.len() + 5 * MIB as usize, b' ');
        std::fs::write(&path, padded).unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_START_REREAD_MAX_BYTES);
        assert!(world.plan_dirty && file.changed_since_read());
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
        assert!(play.held.is_empty());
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

    #[test]
    fn r9_an_update_process_during_a_play_releases_that_games_held_views_without_a_pause() {
        let dir = temp_dir("update_release");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.play = Some(play_holding_views(&dir, "Call of Duty"));
        engine.on_update_process_started("VALORANT"); // 다른 게임의 사건은 이 플레이를 건드리지 않음
        assert!(!engine.play.as_ref().unwrap().held.is_empty());
        engine.on_update_process_started("Call of Duty");
        let play = engine.play.as_ref().unwrap();
        assert!(play.held.is_empty() && play.update_started);
        assert_eq!(play.record.release_reason.as_deref(), Some("update_process"));
        assert!(engine.pause_until_ms.is_empty());
        assert!(log_text(&engine).contains("Call of Duty: update process started; held views released"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r9_a_change_with_unknown_files_still_pauses_the_whole_game_for_30_minutes_and_releases_its_held_views() {
        let dir = temp_dir("files_changed");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.play = Some(play_holding_views(&dir, "Call of Duty"));
        engine.on_files_may_change(&example_plan(), "Call of Duty", 1000, &ChangeScope::Game, "a set file changed");
        assert!(engine.paused("Call of Duty", 1000 + UPDATE_PAUSE_MS - 1) && !engine.paused("Call of Duty", 1000 + UPDATE_PAUSE_MS));
        let play = engine.play.as_ref().unwrap();
        assert!(play.held.is_empty() && play.files_changed);
        assert_eq!(play.record.release_reason.as_deref(), Some("files_changed"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 유지 중인 뷰가 없는 플레이 (그 게임 이름으로).
    fn bare_play(game: &str) -> PlayState {
        PlayState {
            game: game.into(),
            started_ms: 0,
            load: LoadMonitor::default(),
            record: PlayRecord { game: game.into(), ..PlayRecord::default() },
            held: HeldViews::default(),
            hold_started: None,
            set_fingerprint: None,
            hold_set_fingerprint: None,
            plan_config_stamp: None,
            available_min_mib: None,
            pagefile_at_hold_start: None,
            next_ws_ms: 0,
            update_started: false,
            files_changed: false,
            low_memory: None,
            stepping: false,
            staged_batches: 0,
            staged_released_bytes: 0,
            reread: RereadPlayState::default(),
        }
    }

    #[test]
    fn no_hold_comparison_plays_are_counted_without_touching_bytes() {
        let dir = temp_dir("no_hold_count");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let mut play = bare_play("Call of Duty");
        play.record.arm = Some(Arm::NoHold.label().into());
        play.record.touch_stop_reason = Some("no_hold_comparison_arm".into());
        engine.play = Some(play);

        engine.on_play_ended("Call of Duty", 120_000, false);

        assert_eq!(engine.ledger.no_hold_plays("Call of Duty"), 1);
        let saved = std::fs::read_to_string(Store::open(&dir).unwrap().dir().join("plays.jsonl")).unwrap();
        assert!(saved.contains("\"touch_bytes\":0") && saved.contains("no_hold_comparison_arm"));
        std::fs::remove_dir_all(dir).unwrap();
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

    /// 실제 파일 둘(a: 등급 7, b: 등급 2)을 매핑해 유지하는 플레이와, 그 파일들을 범위 목록으로 가진 계획.
    fn play_holding_two_files(dir: &std::path::Path, game: &str) -> (PlayState, Plan, std::path::PathBuf) {
        let (a, b) = (dir.join("a.bin"), dir.join("b.bin"));
        for path in [&a, &b] {
            std::fs::write(path, vec![7u8; MIB as usize]).unwrap();
        }

        let identity = |path: &std::path::Path| {
            let p = std::fs::canonicalize(path).unwrap().to_string_lossy().into_owned();
            let (file_ref, length, mtime_filetime) = crate::os::mapping::file_identity(&crate::os::mapping::open_shared(&p).unwrap()).unwrap();
            crate::plan::SetFile { path: p, file_ref, length, mtime_filetime, in_roots: true, hold: true, change_time: None }
        };
        let files = vec![identity(&a), identity(&b)];
        let ranges = vec![crate::plan::Range { file: 0, offset: 0, length: MIB, grade: 7 }, crate::plan::Range { file: 1, offset: 0, length: MIB, grade: 2 }];
        let set = crate::plan::SetData {
            source: crate::plan::SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: 2 * MIB,
            bytes: 2 * MIB,
            files,
            ranges,
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            fingerprint: 0,
        };
        let mut mapper = Mapper::new(&set, vec![normalize_path(&std::fs::canonicalize(dir).unwrap().to_string_lossy())]);
        let report = walk(&mut mapper, &plan_windows(&set), WalkOptions::unlimited(true, u64::MAX), &mut Never);
        let mut play = bare_play(game);
        play.held.extend(report.held);
        assert_eq!(play.held.mapped_bytes(), 2 * MIB);
        let a_path = normalize_path(&set.files[0].path);
        let mut plan = (*example_plan()).clone();
        plan.games[0].set = Some(set);
        (play, plan, std::path::PathBuf::from(a_path))
    }

    #[test]
    fn r8_a_change_to_one_set_file_releases_only_its_views_and_pauses_only_that_file() {
        let dir = temp_dir("one_file_changed");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let (play, plan, a_path) = play_holding_two_files(&dir, "Call of Duty");
        engine.play = Some(play);
        let scope = ChangeScope::Files(HashSet::from([a_path.to_string_lossy().into_owned()]));
        engine.on_files_may_change(&plan, "Call of Duty", 1000, &scope, "a set file changed");
        let play = engine.play.as_ref().unwrap();
        assert_eq!(play.held.mapped_bytes(), MIB, "바뀐 파일 a 의 뷰만 풀리고 b 의 뷰는 남음");
        assert!(!play.files_changed && play.record.release_reason.is_none());
        assert!(!engine.paused("Call of Duty", 1000), "게임 전체는 쉬지 않음");
        let set = plan.games[0].set.as_ref().unwrap();
        assert_eq!(engine.paused_files("Call of Duty", set, 1000), HashSet::from([0]));
        assert!(engine.paused_files("Call of Duty", set, 1000 + UPDATE_PAUSE_MS).is_empty(), "30분 뒤에는 풀림");
        let live = engine.live_set("Call of Duty", set, 1000);
        assert!(!live.files[0].in_roots && live.files[1].in_roots);
        assert_eq!(plan_windows(&live).iter().map(|w| w.file).collect::<Vec<_>>(), [1], "만지기에서 그 파일만 빠짐");
        assert!(matches!(engine.live_set("Call of Duty", set, 1000 + UPDATE_PAUSE_MS), Cow::Borrowed(_)));
        assert!(log_text(&engine).contains("1 set file(s) changed") && log_text(&engine).contains("held views released"));

        // 남은 파일 b 도 바뀌면 유지 중인 것이 모두 해제되고 기록이 마무리됨
        let b_scope = ChangeScope::Files(HashSet::from([normalize_path(&set.files[1].path)]));
        engine.on_files_may_change(&plan, "Call of Duty", 2000, &b_scope, "a set file changed");
        let play = engine.play.as_ref().unwrap();
        assert!(play.held.is_empty());
        assert_eq!((play.record.release_reason.as_deref(), play.record.held_at_end_mib), (Some("files_changed"), 0));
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
        let mut play = play_holding_views(&dir, "Call of Duty");
        play.reread.started = true;
        engine.play = Some(play);
        engine.changes_tx.send(Notice::IdleChanged { game: "Call of Duty".into(), files: vec![idle_path.clone()], epoch: 0 }).unwrap();
        engine.process_changes(&plan, 1000);
        let play = engine.play.as_ref().unwrap();
        assert!(!play.reread.stopped && !play.files_changed && !play.held.is_empty(), "유휴 전용 파일의 변경은 다시 읽기와 쥔 뷰를 건드리지 않음");
        assert!(engine.world.changed.is_empty() && !engine.paused("Call of Duty", 1000));
        let lift = set.lift_set();
        assert_eq!(engine.paused_files("Call of Duty", &lift, 1000), HashSet::from([1]), "올리기 집합에서 그 파일만 쉼");
        assert!(engine.paused_files("Call of Duty", &lift, 1000 + UPDATE_PAUSE_MS).is_empty(), "30분 뒤에는 풀림");
        assert!(!engine.live_set("Call of Duty", &lift, 1000).files[1].in_roots && engine.live_set("Call of Duty", &lift, 1000).files[0].in_roots);
        // 같은 쪽에서 기존 범위 목록 파일이 바뀌면 지금처럼 다시 읽기가 멈춤
        engine.changes_tx.send(Notice::Changed { game: "Call of Duty".into(), files: vec![set_path], epoch: 0 }).unwrap();
        engine.process_changes(&plan, 2000);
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
            let mut check = engine.walk_check(Kind::Idle, &plan, "Call of Duty", &disks);
            check.idle_from = Some(1);
            check.idle_paths = vec![idle_path.clone()];
            assert!(!check.file_interrupted(0) && !check.file_interrupted(1));
            assert_eq!(check.before_open(0), OpenGate::Open, "기존 범위의 파일은 표본을 새로 뜨지 않고 그냥 엶");
        }
        engine.changes_tx.send(Notice::IdleChanged { game: "Call of Duty".into(), files: vec![idle_path], epoch: engine.world.watch_epoch }).unwrap();
        let mut check = engine.walk_check(Kind::Idle, &plan, "Call of Duty", &disks);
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
        let mut check = engine.walk_check(Kind::Idle, &plan, "Call of Duty", &disks);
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
        let mut play = bare_play("Call of Duty");
        play.reread.first_load_holdable = true;
        assert_eq!(reread_candidates(&play, &with_idle), reread_candidates(&play, &without_idle));
        assert_eq!(pick_samples(&with_idle.warm_set(), 64), pick_samples(&without_idle.warm_set(), 64));
        assert!(with_idle.warm_set().files.len() == 1 && with_idle.lift_set().files.len() == 2);
    }

    #[test]
    fn r6_the_end_of_a_play_that_holds_views_leaves_a_released_held_views_line() {
        let dir = temp_dir("exit_log");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.play = Some(play_holding_views(&dir, "Call of Duty"));
        engine.on_play_ended("Call of Duty", 100_000, false);
        assert!(log_text(&engine).contains("Call of Duty: released held views (game_exit)"));
        // 유지 중인 뷰가 없던 플레이는 줄을 더하지 않음
        let before = log_text(&engine).matches("released held views").count();
        engine.play = Some(PlayState { held: HeldViews::default(), ..play_holding_views(&dir, "Call of Duty") });
        engine.on_play_ended("Call of Duty", 100_000, false);
        assert_eq!(log_text(&engine).matches("released held views").count(), before);
        std::fs::remove_dir_all(dir).unwrap();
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
    fn r10_the_hold_record_is_closed_once_when_the_last_view_is_released_and_memory_recovers_in_the_same_step() {
        let dir = temp_dir("last_view");
        std::fs::create_dir_all(&dir).unwrap();
        let mut play = play_holding_views(&dir, "Call of Duty");
        let report = StepReport { batches: 1, released_bytes: MIB, released_all_bytes: 0, released_ranges: Vec::new(), end: StepEnd::Recovered };
        // 아직 유지 중인 뷰가 남아 있으면 닫지 않음
        close_step_record(&mut play, &report);
        assert!(play.record.release_reason.is_none());
        play.held.release_all();
        close_step_record(&mut play, &report);
        assert_eq!((play.record.release_reason.as_deref(), play.record.held_at_end_mib), (Some("low_available_memory"), 0));
        assert_eq!(play.record.staged_release_batches, play.staged_batches);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r1_a_failed_notification_query_is_not_normal_and_makes_the_available_memory_unknown() {
        let status = Some(MemoryStatus { available_mib: 20_000, commit_headroom_mib: 8000 });
        let ok = memory_reading(status, Some(Some(false)));
        assert_eq!((ok.available_mib, ok.commit_headroom_mib, ok.low_memory_signal), (Some(20_000), Some(8000), false));
        assert_eq!(memory_decision(&ok, 4096, false), MemoryDecision::Keep);
        let low = memory_reading(status, Some(Some(true)));
        assert_eq!(memory_decision(&low, 4096, false), MemoryDecision::All(ReleaseReason::SystemLowMemory));
        let failed = memory_reading(status, Some(None));
        assert_eq!(memory_decision(&failed, 4096, false), MemoryDecision::All(ReleaseReason::MemoryUnknown));
        // 알림이 없으면 (만들지 못함) 잰 값만으로 판정함
        assert_eq!(memory_decision(&memory_reading(status, None), 4096, false), MemoryDecision::Keep);
        assert_eq!(memory_decision(&memory_reading(None, None), 4096, false), MemoryDecision::All(ReleaseReason::MemoryUnknown));
        // 커밋 여유가 모자라면 가용 메모리가 넉넉해도 전부 해제함
        let thin = memory_reading(Some(MemoryStatus { available_mib: 20_000, commit_headroom_mib: COMMIT_HEADROOM_MIN_MIB - 1 }), Some(Some(false)));
        assert_eq!(memory_decision(&thin, 4096, false), MemoryDecision::All(ReleaseReason::CommitLow));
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
    fn r7_a_plan_file_that_changed_or_lost_its_start_touch_permission_after_it_was_read_blocks_this_play_before_any_file_is_opened() {
        let dir = temp_dir("start_recheck");
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, EXAMPLE).unwrap();
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let PlanRead::Ok(plan) = engine.plan_file.read() else { panic!("plan should read") };
        engine.plan_active = true;
        // 읽은 뒤 허락이 꺼진 계획이 게시됨 (1초 확인 주기를 기다리지 않고 시작 직전에 봄)
        std::fs::write(&path, plan_bytes_with("\"idle_warm\": true, \"start_touch\": true", "\"idle_warm\": true, \"start_touch\": false")).unwrap();
        engine.on_play_started(&plan, "Call of Duty", 0, 0, false);
        let play = engine.play.as_ref().unwrap();
        assert_eq!(play.record.no_action_reason.as_deref(), Some("plan_file_changed_at_start"));
        assert!(play.held.is_empty() && play.record.touch_stop_reason.is_none());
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
        assert_eq!(engine.shares.games_per_disk, BTreeMap::from([("disk 1".to_string(), 2)]));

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
    fn a_start_touch_without_a_hold_arm_has_the_same_two_limits_as_the_hold_arm() {
        for keep_views in [true, false] {
            let options = start_touch_options(keep_views, 7, StopReason::GameBudgetExhausted, 9);
            assert_eq!((options.keep_views, options.read_budget_bytes, options.touch_cap_bytes), (keep_views, 7, 9));
            assert_eq!(
                (options.stop_when_cold_share_exceeds, options.max_est_read_bytes, options.read_budget_stop_reason),
                (Some(MISS_RATIO_LIMIT), START_TOUCH_READ_CAP_BYTES, StopReason::GameBudgetExhausted)
            );
        }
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
        let mut check = engine.walk_check(Kind::Idle, &plan, "Call of Duty", &disks);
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
}
