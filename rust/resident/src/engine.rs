//! 상주 서비스의 한 걸음 루프: 판단 규칙 모듈과 운영체제 모듈을 이어, 1초마다 지시 파일·프로세스 표본·쥐고 있는 뷰를 살피고
//! 게임이 없을 때의 일(올리기·빠짐 확인)을 합니다. 판단은 규칙 모듈에 있고 여기는 순서와 기록만 맡습니다.

use crate::budget::Ledger;
use crate::constants::*;
use crate::guarded_walk::{lift as guarded_lift, probe as guarded_probe, GuardedReport};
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
use crate::os::watch::{DirWatcher, Notice};
use crate::plan::{normalize_path, Game, Plan, SetData};
use crate::plan_io::{config_stamp, PlanFile, PlanRead};
use crate::plan_watch::{Input, PlanWatch, Verdict};
use crate::probe_rules::{missing_ratio, needs_rewarm, pick_samples};
use crate::records::{OpLine, PlayRecord};
use crate::staged_release::{step_release, StepEnd, StepReport};
use crate::stop::StopSignal;
use crate::store::Store;
use crate::timefmt::{day_number, utc_string};
use crate::touch_walk::{plan_windows, walk, StopCheck, StopReason, WalkOptions, WalkReport};
use crate::tracker::{Event, Tracker};
use crate::walk_stops::{idle_may_start, start_blocker, stop_reason, IdleGate, Kind, SampleState, Signals, StartGate};
use crate::warm_rules::{choose_launcher_target, choose_target, disk_state, observe_due, warm_allowance, DiskReadDelayWindow, DiskState, ForeignLoadWindow};
use std::borrow::Cow;
use std::collections::{HashMap, HashSet, VecDeque};
use std::path::PathBuf;
use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::Arc;
use std::time::{Duration, Instant};

/// 멈춘 뒤 다시 시도하기까지의 쉼.
const BUSY_RETRY_MS: u64 = 60_000;
const NO_MEMORY_RETRY_MS: u64 = 5 * 60_000;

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
    changes_tx: Sender<Notice>,
    pause_until_ms: HashMap<String, u64>,
    /// 게임별로 바뀐 집합 파일(정규화한 경로)만 쉬는 시각: 올리기·빠짐 확인·만지기에서 그 파일만 뺍니다 (이슈 #456).
    pause_files_until_ms: HashMap<String, HashMap<String, u64>>,
    warm_wanted: bool,
    warm_retry_at_ms: u64,
    /// 런처로 고른 게임: 그 올리기 요청 한 번에만 쓰고, 요청이 끝나거나 새 세대가 오면 비웁니다.
    launcher_game: Option<String>,
    /// 빠짐 확인의 10분 주기: 올리기 재시도 대기와 따로 돕니다.
    next_probe_ms: u64,
    next_watch_retry_ms: u64,
    last_op_log: String,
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
    available_min_mib: Option<u64>,
    pagefile_at_hold_start: Option<u64>,
    next_ws_ms: u64,
    update_started: bool,
    files_changed: bool,
    /// 시스템의 메모리 부족 알림 (쥐는 동안에만 만듦).
    low_memory: Option<LowMemoryNotice>,
    /// 단계 해제가 이어지는 중: 바닥 + 히스테리시스 위로 돌아올 때까지 이어서 풂.
    stepping: bool,
    /// 이 플레이에서 단계로 푼 묶음 수와 그 매핑 바이트.
    staged_batches: u32,
    staged_released_bytes: u64,
}

/// 변경 알림이 가리키는 범위: 바뀐 집합 파일만, 아니면 (경로를 알 수 없음·감시 실패) 게임 전체.
#[derive(Debug, Clone, PartialEq, Eq)]
enum ChangeScope {
    Game,
    Files(HashSet<String>),
}

impl ChangeScope {
    /// 같은 게임의 알림을 합칩니다: 게임 전체가 파일 몇 개를 덮습니다.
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

/// 걸음과 한 걸음 루프가 함께 보는 바깥 세계의 상태: 프로세스 표본·추적기·사건 대기열·변경 알림.
struct World {
    started: Instant,
    sampler: Sampler,
    tracker: Tracker,
    pending: VecDeque<Event>,
    notices: Receiver<Notice>,
    /// 집합 파일 변경 알림이 온 게임과 그 범위 (한 걸음 루프가 처리하기 전까지 둠).
    changed: HashMap<String, ChangeScope>,
    /// 변경 감시를 세우지 못했거나 도중에 끊긴 게임: 변경을 알 수 없으므로 그 게임은 올리기·만지기·쥐기를 하지 않습니다.
    unwatched: HashSet<String>,
    last_poll_ms: u64,
    last_stamp_ms: u64,
    /// 걸음 도중 지시 파일의 길이·수정 시각이 바뀐 것을 알았음 (한 걸음 루프가 바로 다시 읽음).
    plan_dirty: bool,
    /// 가장 최근 표본 시도의 결과.
    sample: SampleState,
    /// 게임 시작 사건이 대기열에 있는 동안, 그 플레이의 첫 프로세스를 처음 본 표본부터의 게임 읽기 누계 (유휴 읽기 도중 발견해도 처음 읽기를 놓치지 않게).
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
            if let Notice::WatchFailed(game) = &notice {
                self.unwatched.insert(game.clone());
            }

            let game = notice.game().to_string();
            let scope = match notice {
                Notice::Changed { files, .. } if !files.is_empty() => ChangeScope::Files(files.into_iter().collect()),
                _ => ChangeScope::Game,
            };
            match self.changed.get_mut(&game) {
                Some(seen) => seen.merge(scope),
                None => {
                    self.changed.insert(game, scope);
                }
            }
        }
    }

    /// 지시 파일의 길이·수정 시각이 바뀌었는지 1초에 한 번 이하로 봅니다 (가벼운 메타데이터 조회).
    /// 바뀌었으면 한 번 `reread_max_bytes` 까지만 다시 읽어, 세대·설정 표시·바닥·집합(파일별 `hold`·등급 포함)·허락이 `plan` 과 같은 새로 찍기는 멈추지 않는 변경으로 보지 않습니다
    /// (새로 찍힌 시각은 다음 지시 파일 확인이 캐시에서 받음). 다르거나 읽지 못하거나 상한을 넘으면 멈춥니다.
    /// 게임이 뜬 순간의 만지기는 시작을 늦추지 않으려고 작은 상한(4 MiB)을, 게임이 없을 때의 걸음은 형식 상한을 씁니다.
    fn watch_plan_stamp(&mut self, file: &mut PlanFile, plan: &Plan, reread_max_bytes: u64) {
        let now_ms = self.now_ms();
        if now_ms.saturating_sub(self.last_stamp_ms) >= PLAN_STAMP_CHECK_MS {
            self.last_stamp_ms = now_ms;
            self.recheck_plan_stamp(file, plan, reread_max_bytes);
        }
    }

    /// `watch_plan_stamp` 의 1초 간격을 기다리지 않고 지금 한 번 봅니다 (게임이 뜬 것을 본 뒤 첫 파일을 열기 전).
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
            changes_tx,
            pause_until_ms: HashMap::new(),
            pause_files_until_ms: HashMap::new(),
            warm_wanted: true, // 서비스 시작은 올리기의 계기 (R-2)
            warm_retry_at_ms: 0,
            launcher_game: None,
            next_probe_ms: PROBE_EVERY_MS,
            next_watch_retry_ms: PROBE_EVERY_MS,
            last_op_log: String::new(),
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

    /// 멈춤 신호가 오거나 지시 파일이 오래돼 스스로 끝날 때까지 돕니다.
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
            finish_hold(&mut play, ReleaseReason::GameExit);
            self.store.append_play(&play.record);
        }

        self.watchers.clear();
        self.log("resident service stopped");
    }

    /// 한 걸음. 지시 파일이 오래돼 끝내야 하면 true.
    fn tick(&mut self) -> bool {
        let (now_ms, now_ft) = (self.now_ms(), filetime_now());
        if self.world.plan_dirty {
            self.next_plan_check_ms = 0; // 걸음 도중 지시 파일이 바뀜: 바로 다시 읽어 R-1 판정을 적용
        }

        if now_ms >= self.next_plan_check_ms {
            self.next_plan_check_ms = now_ms + PLAN_CHECK_MS;
            if self.check_plan(now_ms, now_ft) {
                return true;
            }
        }

        self.ledger.roll_day(day_number(now_ft));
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
            self.retry_watchers(now_ms, &plan);
            self.idle_work(now_ms, &plan);
        }

        false
    }

    // ---- 지시 파일 (R-1) ----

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
            let changed_generation = self.plan.as_ref().map(|p| p.generation) != Some(new.generation);
            self.plan = Some(Arc::clone(&new));
            if changed_generation {
                self.on_new_generation(&new);
            }
        }

        self.plan_active = matches!(verdict, Verdict::Active { .. });
        verdict == Verdict::Exit
    }

    /// 새 세대: 진행 중이던 올리기·빠짐 확인은 이미 멈췄고, 새 내용으로 다시 정합니다.
    fn on_new_generation(&mut self, plan: &Plan) {
        self.warm_wanted = true;
        self.warm_retry_at_ms = 0;
        self.launcher_game = None;
        self.rebuild_watchers(plan);
    }

    /// 집합이 있는 게임의 허용 폴더마다 변경 감시를 세웁니다. 하나라도 세우지 못한 게임은 변경을 알 수 없으므로 `unwatched` 에 두어 아무것도 하지 않습니다.
    fn rebuild_watchers(&mut self, plan: &Plan) {
        self.watchers.clear();
        self.world.unwatched.clear();
        for game in plan.games.iter().filter(|g| g.set.is_some() && (g.allow.idle_warm || g.allow.start_touch || g.allow.hold)) {
            let Some(set) = &game.set else { continue };
            let files: Arc<HashSet<String>> = Arc::new(set.files.iter().filter(|f| f.in_roots).map(|f| normalize_path(&f.path)).collect());
            let mut standing = !game.allowed_roots.is_empty();
            for root in &game.allowed_roots {
                match DirWatcher::spawn(game.name.clone(), root, Arc::clone(&files), self.changes_tx.clone()) {
                    Some(w) => self.watchers.push(w),
                    None => standing = false,
                }
            }

            if !standing {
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
        let mut launcher_games = Vec::new();
        while let Some(event) = self.world.pending.pop_front() {
            match event {
                Event::PlayStarted { game, started_ms, ambiguous } => self.on_play_started(plan, &game, started_ms, now_ft, ambiguous),
                Event::PlayEnded { game, ran_ms, fast_exit } => self.on_play_ended(&game, ran_ms, fast_exit),
                Event::LauncherStarted { game } => launcher_games.push(game),
                Event::UpdateProcessStarted { game } => self.on_update_process_started(&game),
            }
        }
        let now_ms = self.now_ms();
        if let Some(target) = choose_launcher_target(plan, &launcher_games, &|game| self.usable(game, now_ms)) {
            self.on_launcher_started(plan, plan.games[target].name.clone(), &mut launcher_logged);
        }
    }

    /// 런처가 뜸: 올릴 집합이 있고 `idle_warm` 이 허락된 게임이면 그 게임의 올리기를 바로 요청합니다 (런처가 뜨는 때는 곧 게임을 할 때).
    /// 같은 게임의 요청이 이미 있거나 이번 묶음(`logged`)에서 이미 남겼으면 (런처 프로세스가 여럿 뜬 경우) 줄은 다시 남기지 않고 재시도 대기만 풉니다.
    fn on_launcher_started(&mut self, plan: &Plan, game: String, logged: &mut HashSet<String>) {
        let can_warm = plan.game_index(&game).is_some_and(|i| plan.games[i].warm_set().is_some());
        if self.world.tracker.game_active() || !can_warm {
            return;
        }

        if self.launcher_game.as_deref() != Some(game.as_str()) && logged.insert(game.clone()) {
            self.log(&format!("{game}: launcher started, will lift the first-load set if it is not in memory"));
        }

        self.launcher_game = Some(game);
        self.warm_wanted = true;
        self.warm_retry_at_ms = 0;
    }

    /// 플레이 중인 게임의 업데이트 프로세스가 뜸: 쥔 뷰가 있으면 바로 놓습니다 (R-9).
    /// 올리기·빠짐 확인은 쉬지 않습니다: 런처는 떠 있는 동안 아무 때나 업데이트하므로 "런처가 뜬 뒤 30분" 은 업데이트를 가려내지 못하고,
    /// 런처가 뜨는 때는 곧 게임을 할 때라 올리기가 가장 필요한 때입니다. 런처의 업데이트로부터는 집합 파일 변경 알림(`on_files_may_change`)이 지킵니다.
    fn on_update_process_started(&mut self, game: &str) {
        let Some(p) = self.play.as_mut().filter(|p| p.game == game) else { return };
        p.update_started = true;
        if !p.held.is_empty() {
            finish_hold(p, ReleaseReason::UpdateProcess);
            self.log(&format!("{game}: update process started; held views released"));
        }
    }

    /// 집합 파일이 바뀜 (R-9, 이슈 #456): 바뀐 파일의 열린 뷰만 바로 풀고 그 파일만 올리기·빠짐 확인·만지기에서 30분 뺍니다.
    /// 경로를 알 수 없는 알림과 감시 실패(`ChangeScope::Game`)는 그 게임의 뷰를 모두 풀고 게임 전체를 30분 쉽니다.
    fn on_files_may_change(&mut self, plan: &Plan, game: &str, now_ms: u64, scope: &ChangeScope, why: &str) {
        let until = now_ms + UPDATE_PAUSE_MS;
        let set = plan.game_index(game).and_then(|i| plan.games[i].set.as_ref());
        let mut released = false;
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

        self.log(&format!("{game}: {why}; {what} changed, lifting, probing and touching paused for 30 min{}", if released { ", held views released" } else { "" }));
    }

    /// 감시 스레드의 알림을 처리합니다 (한 걸음에 한 번, 사건 처리보다 먼저: 같은 걸음에 시작한 플레이가 이 쉼을 보게).
    fn process_changes(&mut self, plan: &Plan, now_ms: u64) {
        self.world.drain_notices();
        let changes: Vec<(String, ChangeScope)> = self.world.changed.drain().collect();
        for (game, scope) in changes {
            // 감시가 끊긴 게임은 어느 파일이 바뀌는지 알 수 없으므로 게임 전체로 봄
            let (scope, why) = if self.world.unwatched.contains(&game) { (ChangeScope::Game, "set file watch failed") } else { (scope, "a set file changed") };
            self.on_files_may_change(plan, &game, now_ms, &scope, why);
        }
    }

    /// 지금 쉬는 중인 집합 파일의 번호 (게임 전체가 쉬는 것과 따로: 그 파일만 올리기·빠짐 확인·만지기에서 뺌).
    fn paused_files(&self, game: &str, set: &SetData, now_ms: u64) -> HashSet<usize> {
        let Some(pauses) = self.pause_files_until_ms.get(game) else { return HashSet::new() };
        let paths: HashSet<String> = pauses.iter().filter(|(_, &until)| now_ms < until).map(|(path, _)| path.clone()).collect();
        set.file_indices(&paths)
    }

    /// 쉬는 파일을 뺀 집합 (뺄 파일이 없으면 그대로 빌려 줌).
    fn live_set<'s>(&self, game: &str, set: &'s SetData, now_ms: u64) -> Cow<'s, SetData> {
        let paused = self.paused_files(game, set, now_ms);
        if paused.is_empty() {
            Cow::Borrowed(set)
        } else {
            Cow::Owned(set.without_files(&paused))
        }
    }

    /// 파일별 쉼 목록에서 만료된 항목과 지시 파일에서 없어진 게임을 지웁니다 (세대마다 다른 파일이 들어와도 경로가 메모리에 쌓이지 않게).
    fn prune_file_pauses(&mut self, plan: &Plan, now_ms: u64) {
        self.pause_files_until_ms.retain(|game, pauses| {
            pauses.retain(|_, &mut until| now_ms < until);
            plan.game_index(game).is_some() && !pauses.is_empty()
        });
    }

    // ---- 게임이 뜬 순간 (R-5, R-6, R-7) ----

    /// 시작을 처음 알아챈 표본부터 모은 게임 읽기 누계를 플레이의 읽기 기록으로 넘겨, 이미 큰 읽기면 만지지 않습니다.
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
            available_min_mib: None,
            pagefile_at_hold_start: None,
            next_ws_ms: 0,
            update_started: false,
            files_changed: false,
            low_memory: None,
            stepping: false,
            staged_batches: 0,
            staged_released_bytes: 0,
        };

        let game = plan.game_index(game_name).map(|i| &plan.games[i]);
        // 게임이 뜬 것을 본 뒤 첫 파일을 열기 전에 지시 파일의 지금 상태를 한 번 봅니다: 허락이 꺼졌거나 내용이 바뀌었으면 이 플레이는 만지지 않음.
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
            // 같은 표본에 업데이트 프로세스가 함께 들어왔거나 변경 알림이 아직 처리되지 않았으면 만지지 않음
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
        // 만지는 도중 온 변경 알림을 바로 처리해, 바뀐 파일의 뷰는 쥔 채로 두지 않고 풂
        if !self.world.changed.is_empty() {
            self.process_changes(plan, self.now_ms());
        }
    }

    fn start_touch(&mut self, plan: &Plan, game: &Game, play: &mut PlayState) {
        let Some(full_set) = game.set.as_ref() else { return };
        play.record.set_mib = full_set.bytes >> 20;
        play.set_fingerprint = Some(full_set.fingerprint);
        let no_hold_plays = self.ledger.no_hold_plays(&game.name);
        let random = if game.allow.hold && no_hold_plays < NO_HOLD_PLAY_LIMIT { random_byte() } else { None };
        let arm = choose_arm(game.allow.hold, no_hold_plays, random);
        play.record.arm = arm.map(|a| a.label().to_string());
        if game.allow.hold && arm.is_none() {
            play.record.no_action_reason = Some("hold_arm_random_unavailable".into());
            self.log(&format!("{}: hold arm could not be randomized; not touching", game.name));
            return;
        }
        // 낮은 I/O 우선순위 설정에 실패하면 읽기가 날 수 있는 만지기를 하지 않습니다 (5.6).
        let Some(_low) = LowIoPriority::enter() else {
            play.record.no_action_reason = Some("io_priority_lowering_failed".into());
            self.log(&format!("{}: I/O priority could not be lowered; not touching", game.name));
            return;
        };

        // 시스템의 메모리 부족 알림은 첫 섹션을 만들기 전에 등록해, 묶음마다 쥐는 동안과 같은 긴급 판정을 합니다. 만들지 못하면 재는 가용 메모리·커밋 여유만으로 지킴.
        let notice = LowMemoryNotice::create();
        if notice.is_none() {
            self.log("system low-memory notification could not be created; the measured available memory still guards the touch");
        }

        // 쉬는 파일은 빼고, 쥘 수 없는 파일(`hold: false`)은 `plan_windows` 가 뺍니다: 어느 팔에서도 그 파일들에는 섹션을 만들지 않음.
        let set = self.live_set(&game.name, full_set, self.now_ms());
        let disks = game.disk_keys();
        let mut mapper = Mapper::new(&set, game.normalized_roots());
        // 처음 쥘 때의 한도: 가용 메모리 − 바닥 − 여유 (두 팔 모두 같은 한도로 비교함). 등급이 높은 쪽부터 이만큼만 만지고 쥡니다.
        let opts = WalkOptions {
            keep_views: arm == Some(Arm::Hold),
            read_budget_bytes: self.ledger.read_room_of(&disks),
            touch_cap_bytes: grab_cap_bytes(available_mib(), plan.hold_floor_mib),
            max_views: MAX_HELD_VIEWS,
        };
        let started = Instant::now();
        let mut check = self.walk_check(Kind::Start, plan, &game.name, &disks);
        check.load = Some(&mut play.load);
        check.play_started_ms = play.started_ms;
        check.notice = notice.as_ref();
        let report = walk(&mut mapper, &plan_windows(&set), opts, &mut check);
        // 게임이 뜬 순간의 만지기는 전처럼 하드 폴트 수로 어림한 읽기량을 예산에 답니다 (유휴 읽기의 직접 센 값과 섞지 않음).
        check.spend.settle(report.est_read_bytes);
        let save_failed = check.spend.save_failed;
        self.finish_touch(game, report, set.source.label(), started.elapsed().as_secs_f64(), save_failed, play);
        if !play.held.is_empty() {
            play.low_memory = notice; // 쥐는 동안에도 같은 알림을 씀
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

        let held = report.held;
        if !held.is_empty() {
            if report.stop.keeps_views() {
                play.held.extend(held);
                r.mapped_bytes = play.held.mapped_bytes();
                r.held_peak_mib = r.mapped_bytes >> 20;
                r.working_set_bytes_after_touch = play.held.working_set_bytes();
                r.working_set_bytes_last_sampled_while_holding = r.working_set_bytes_after_touch;
                play.hold_started = Some(Instant::now());
                play.available_min_mib = available_mib();
                play.pagefile_at_hold_start = pagefile_written_bytes();
                play.next_ws_ms = self.started.elapsed().as_millis() as u64 + WORKING_SET_SAMPLE_MS;
            } else {
                // 기한·메모리 조회 실패·변경·모호성 등으로 끝난 걸음은 쥐지 않고 바로 풂 (만진 뷰가 뒤늦게까지 남지 않게)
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
            self.ledger.read_room_of(&game.disk_keys()) >> 20
        ));
        if save_failed {
            self.log("state file write failed");
        }
    }

    fn on_play_ended(&mut self, game: &str, ran_ms: u64, fast_exit: bool) {
        let Some(mut play) = self.play.take().filter(|p| p.game == game) else { return };
        let held = !play.held.is_empty();
        finish_hold(&mut play, ReleaseReason::GameExit);
        if held {
            self.log(&format!("{game}: released held views ({})", ReleaseReason::GameExit.label()));
        }

        play.record.fast_exit = fast_exit;
        play.record.ran_seconds = ran_ms as f64 / 1000.0;
        // 쥐지 않는 팔의 횟수는 만지기를 실제로 한 플레이만 셉니다 (우선순위 설정 실패 등으로 건너뛴 플레이는 비교에 쓸 수 없음).
        let no_hold = play.record.arm.as_deref() == Some(Arm::NoHold.label()) && play.record.touch_bytes > 0;
        self.ledger.note_play_end(game, fast_exit, no_hold);
        self.store.append_play(&play.record);
        self.save_ledger();
        self.log(&format!("{game}: play ended after {:.0} s{}", play.record.ran_seconds, if fast_exit { " (fast exit)" } else { "" }));
    }

    // ---- 쥐는 동안 (R-6) ----

    /// 쥐는 동안 1초마다: 메모리 → 그 밖의 놓을 때 순으로 봅니다. 가용 메모리 조회 실패·시스템 부족 알림·커밋 여유 부족은 전부 놓고,
    /// 가용 메모리가 바닥 아래면 등급이 낮은 뷰부터 묶음으로 풀며 묶음마다 다시 재서 바닥 위(히스테리시스 포함)로 돌아오면 멈춥니다. 한 번 푼 것은 다시 쥐지 않습니다.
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
            set_changed: game.and_then(|g| g.set.as_ref()).map(|s| s.fingerprint) != play.set_fingerprint,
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
            // 풀 때는 재지 않으므로 쥐는 동안 가끔 재어 둠 (오래 걸릴 수 있는 조회가 풀기를 늦추지 않게)
            play.next_ws_ms = now_ms + WORKING_SET_SAMPLE_MS;
            play.record.working_set_bytes_last_sampled_while_holding = play.held.working_set_bytes();
        } else {
            play.stepping = false;
        }
    }

    // ---- 게임이 없을 때 (R-2, R-3) ----

    fn paused(&self, game: &str, now_ms: u64) -> bool {
        self.pause_until_ms.get(game).is_some_and(|&until| now_ms < until)
    }

    /// 올리기·빠짐 확인의 대상으로 쓸 수 있는 게임: 변경 감시가 서 있고 쉬는 중이 아님.
    fn usable(&self, game: &Game, now_ms: u64) -> bool {
        !self.world.unwatched.contains(&game.name) && !self.paused(&game.name, now_ms)
    }

    /// 이 게임에 유휴 작업을 시작해도 되는가 (R-10): 이번 확인에서 완전한 프로세스 표본으로 게임이 없음을 알아야 합니다.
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

        let warm_target = if self.warm_wanted { choose_target(plan, self.launcher_game.as_deref(), &|g| self.usable(g, now_ms)) } else { None };
        if let Some(target) = warm_target.filter(|_| now_ms >= self.warm_retry_at_ms) {
            self.warm(plan, target, now_ms);
            return;
        }

        // 빠짐 확인은 올리기 재시도 대기와 따로 돕니다: 올리기를 기다리는 게임이 아닌 다른 게임이면 그 게임은 확인함
        if now_ms >= self.next_probe_ms {
            let target = choose_target(plan, None, &|g| self.usable(g, now_ms)).filter(|t| Some(*t) != warm_target);
            if let Some(target) = target.filter(|t| self.can_start_idle(&plan.games[*t], now_ms)) {
                self.next_probe_ms = now_ms + PROBE_EVERY_MS;
                self.probe_game(plan, target);
            }
        }
    }

    /// 걸음의 멈춤 확인과 읽기 예산 저장을 묶은 점검기. 호출한 쪽이 `load`·`disk` 등을 채웁니다.
    fn walk_check<'s>(&'s mut self, kind: Kind, plan: &'s Plan, game: &'s str, disks: &'s [String]) -> WalkCheck<'s> {
        WalkCheck {
            kind,
            world: &mut self.world,
            plan,
            plan_file: &mut self.plan_file,
            game,
            stop: self.stop,
            spend: Spend { ledger: &mut self.ledger, store: &self.store, disks, accounted: 0, saved: 0, save_failed: false },
            load: None,
            play_started_ms: 0,
            notice: None,
            disk: None,
            last_observed_ms: 0,
            read_delay: DiskReadDelayWindow::default(),
            foreign: ForeignLoadWindow::default(),
            next_foreign_ms: 0,
            own_read_bytes: 0,
        }
    }

    /// 올리기: 메모리에 없는 블록을 물리 위치 순서로, 낮은 I/O 우선순위로, 디스크가 한가할 때만 읽습니다.
    fn warm(&mut self, plan: &Arc<Plan>, target: usize, now_ms: u64) {
        let game = &plan.games[target];
        let Some(set) = game.warm_set() else { return };
        if !self.can_start_idle(game, now_ms) {
            return;
        }

        // 디스크 번호를 모르는 게임은 하루 읽기 예산을 매길 수 없으므로 예산 확인보다 먼저 거름
        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else {
            self.finish_warm_request();
            self.log(&format!("{}: lifting skipped, the game disk is unknown or cannot be sampled", game.name));
            return;
        };

        let disks = game.disk_keys();
        let room = self.ledger.read_room_of(&disks);
        if room == 0 {
            self.finish_warm_request();
            self.log(&format!("{}: lifting skipped, today's read budget of {} is used up", game.name, disks.join(" + ")));
            return;
        }

        let allowance = warm_allowance(set.bytes, available_mib(), plan.hold_floor_mib, room);
        if allowance == 0 {
            self.warm_retry_at_ms = now_ms + NO_MEMORY_RETRY_MS;
            self.log_once(&format!("{}: lifting waits, available memory leaves no room above {} MiB", game.name, plan.hold_floor_mib));
            return;
        }

        // 겹친 읽기의 I/O 우선순위는 파일 핸들의 힌트(낮음)로 낮춥니다. 스레드 우선순위를 VERY_LOW 로 낮추면 캐시 경유 ReadFile 이 동기로 끝나
        // 호출 직후 `OVERLAPPED.Internal` 이 펜딩이 아니게 되어 식은 읽기가 모두 캐시 적중으로 세어집니다(W262 실측: 512 MiB 를 읽고도 센 바이트 0).

        // 시작 전에 읽기를 멈춘 구간을 한 번 재서 한가할 때만 읽습니다.
        if observe_disk(&monitor, self.stop) != DiskState::Idle {
            self.warm_retry_at_ms = now_ms + BUSY_RETRY_MS;
            self.log_once(&format!("{}: lifting waits, the game disk is busy or unknown", game.name));
            return;
        }

        // 관측 대기(약 1초) 동안 게임이 떴을 수 있으므로 표본을 바로 다시 떠서 확인합니다.
        self.world.poll(plan, 0);
        if !self.can_start_idle(game, now_ms) {
            return;
        }

        // 변경이 알려진 파일은 30분 뺍니다 (그 파일만).
        let live = self.live_set(&game.name, set, now_ms);
        let set = &*live;
        let mut reader = GuardedReader::new(set, game.normalized_roots());
        let observed_at = self.world.now_ms();
        let started = Instant::now();
        let mut check = self.walk_check(Kind::Idle, plan, &game.name, &disks);
        check.disk = Some(&monitor);
        check.last_observed_ms = observed_at;
        let report = guarded_lift(&mut reader, set, allowance, &mut check);
        check.spend.settle(report.read_bytes);
        let save_failed = check.spend.save_failed;
        self.after_idle_walk(&format!("lift source={}", set.source.label()), &game.name, &disks, &report, started.elapsed().as_secs_f64(), save_failed);
        // 재시도 시각은 읽기를 시작한 때가 아니라 멈춘 때부터 셉니다 (긴 순회가 끝난 뒤 이미 만료돼 있지 않게).
        let stopped_at_ms = self.world.now_ms();
        match report.stop {
            StopReason::Completed | StopReason::BudgetExhausted => self.finish_warm_request(),
            StopReason::DiskBusy => self.warm_retry_at_ms = stopped_at_ms + BUSY_RETRY_MS,
            StopReason::LowMemory | StopReason::MemoryUnknown => self.warm_retry_at_ms = stopped_at_ms + NO_MEMORY_RETRY_MS,
            _ => {} // 게임이 뜨거나 멈춤·변경: 쉬는 게 끝나거나 게임이 끝난 뒤 이어서
        }
    }

    /// 올리기 요청이 끝남: 런처로 고른 게임도 그 요청 한 번에만 쓰므로 비웁니다.
    fn finish_warm_request(&mut self) {
        self.warm_wanted = false;
        self.launcher_game = None;
    }

    /// 빠짐 확인(R-3): 64 개의 4 KiB 조각을 겹친 읽기로 읽고 캐시에 없는 표본이 10% 를 넘으면 올리기로 넘깁니다.
    fn probe_game(&mut self, plan: &Arc<Plan>, target: usize) {
        let game = &plan.games[target];
        let Some(set) = game.warm_set() else { return };
        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else {
            self.log_once(&format!("{}: probe skipped, the game disk is unknown or cannot be sampled", game.name));
            return;
        };

        let disks = game.disk_keys();
        let room = self.ledger.read_room_of(&disks);
        if room < PROBE_MISS_COST_BYTES {
            self.log_once(&format!("{}: probe skipped, today's read budget of {} is used up", game.name, disks.join(" + ")));
            return;
        }

        if observe_disk(&monitor, self.stop) != DiskState::Idle {
            self.log_once(&format!("{}: probe waits, the game disk is busy or unknown", game.name));
            return;
        }
        self.world.poll(plan, 0);
        if !self.can_start_idle(game, self.world.now_ms()) {
            return;
        }

        let live = self.live_set(&game.name, set, self.world.now_ms());
        let set = &*live;
        let samples = pick_samples(set, PROBE_SAMPLES);
        let started = Instant::now();
        let mut reader = GuardedReader::new(set, game.normalized_roots());
        let observed_at = self.world.now_ms();
        let mut check = self.walk_check(Kind::Idle, plan, &game.name, &disks);
        check.disk = Some(&monitor);
        check.last_observed_ms = observed_at;
        let result = guarded_probe(&mut reader, &samples, room, &mut check);
        check.spend.settle(result.read_bytes);
        let save_failed = check.spend.save_failed;
        let ratio = missing_ratio(&result.samples);
        self.log(&format!(
            "probe {} source={}: {} samples, missing share {}, cache hits {}, cache misses {}, read {} KiB, {} files skipped, {:.2} s, stopped: {}",
            game.name,
            set.source.label(),
            result.samples.iter().flatten().count(),
            ratio.map_or("unknown".to_string(), |r| format!("{:.1}%", r * 100.0)),
            result.cache_hits,
            result.cache_misses,
            result.read_bytes >> 10,
            result.skipped.len(),
            started.elapsed().as_secs_f64(),
            result.stop.label()
        ));
        if save_failed {
            self.log("state file write failed");
        }

        // 중간에 멈춘 확인의 일부 표본으로는 올릴지 정하지 않습니다.
        if result.stop == StopReason::Completed && needs_rewarm(ratio) {
            self.warm_wanted = true;
            self.warm_retry_at_ms = 0;
        }
    }

    fn after_idle_walk(&mut self, operation: &str, game: &str, disks: &[String], report: &GuardedReport, seconds: f64, save_failed: bool) {
        let line = OpLine {
            op: operation,
            game,
            read_bytes: report.read_bytes,
            cache_hits: report.cache_hits,
            cache_misses: report.cache_misses,
            seconds,
            stopped_because: report.stop.label(),
            budget_left_bytes: self.ledger.read_room_of(disks),
        };
        self.log(&format!("{} (processed {} MiB, {} files skipped, {} retries)", line.format(), report.processed_bytes >> 20, report.skipped.len(), report.retries));
        for (file, why) in &report.skipped {
            self.log(&format!("{game}: file #{file} skipped ({})", why.label()));
        }

        if save_failed {
            self.log("state file write failed");
        }
    }

    /// 같은 줄이 되풀이되지 않게 (기다림 로그).
    fn log_once(&mut self, message: &str) {
        if self.last_op_log != message {
            self.log(message);
            self.last_op_log = message.to_string();
        }
    }

    fn save_ledger(&self) {
        if let Err(e) = self.store.save_ledger(&self.ledger) {
            self.log(&format!("state file write failed: {e}"));
        }
    }
}

/// 뷰를 모두 풀고 그 플레이의 쥐기 기록을 마무리합니다 (쥔 것이 없으면 아무것도 하지 않음).
/// 놓기를 늦추지 않으려고 뷰를 먼저 풀고, 오래 걸릴 수 있는 작업 집합 조회는 하지 않습니다 (쥐는 동안 마지막으로 잰 값이 기록에 남아 있음).
fn finish_hold(play: &mut PlayState, reason: ReleaseReason) {
    if play.held.is_empty() {
        return;
    }

    let held_at_end_mib = play.held.mapped_bytes() >> 20;
    play.held.release_all();
    close_hold_record(play, reason, held_at_end_mib);
}

/// 쥔 뷰가 모두 풀린 뒤의 기록: 쥔 시간, 전부 놓은 까닭, 마지막까지 쥔 양, 단계 해제 횟수와 푼 양, 쥐는 동안의 가용 메모리 최소.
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

/// 단계 해제가 끝난 뒤의 기록: 쥔 뷰가 남지 않았으면 (다 풀었거나, 마지막 뷰를 푼 직후 메모리가 회복돼 `Recovered` 로 끝나도) 쥐기 기록을 한 번 닫습니다.
/// 다음 걸음에는 쥔 뷰가 없어 유지 함수가 건너뛰므로 여기서 닫지 않으면 놓은 까닭·시간·누계가 기록에 빠집니다.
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

// ---- 걸음 도중 멈춤 확인과 예산 저장 ----

/// 걸음이 일으킨 읽기를 게임이 걸친 물리 디스크 모두의 하루 예산에 더하고 도중에도(64 MiB 마다) 저장합니다. 끝나면 `settle` 로 남은 몫을 더하고 한 번 더 저장합니다.
struct Spend<'a> {
    ledger: &'a mut Ledger,
    store: &'a Store,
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
        self.ledger.add_read_to(self.disks, add);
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

/// 걸음(만지기·올리기·빠짐 확인)의 묶음·표본마다 멈출지 확인합니다: 표본을 500 ms 마다 다시 떠 추적기에 반영하고,
/// 변경 알림·업데이트 프로세스·지시 파일 변경·가용 메모리를 보아 `walk_stops::stop_reason` 이 가르게 합니다.
struct WalkCheck<'a> {
    kind: Kind,
    world: &'a mut World,
    plan: &'a Plan,
    plan_file: &'a mut PlanFile,
    game: &'a str,
    stop: &'a StopSignal,
    spend: Spend<'a>,
    /// 게임이 뜬 순간의 만지기만: 게임 읽기 기록과 플레이 시작 때.
    load: Option<&'a mut LoadMonitor>,
    play_started_ms: u64,
    /// 게임이 뜬 순간의 만지기만: 시스템의 메모리 부족 알림 (묶음마다 쥐는 동안과 같은 긴급 판정).
    notice: Option<&'a LowMemoryNotice>,
    /// 올리기·빠짐 확인만: 실제 진행량이 1 MiB 늘 때마다 읽기를 멈추고 디스크 부하를 잼.
    disk: Option<&'a DiskMonitor>,
    last_observed_ms: u64,
    read_delay: DiskReadDelayWindow,
    /// 10초 관측 사이의 다른 프로그램 디스크 작업 감지: 표본 창, 다음 표본 시각, 지금까지 우리가 디스크 읽기로 센 바이트.
    foreign: ForeignLoadWindow,
    next_foreign_ms: u64,
    own_read_bytes: u64,
}

impl WalkCheck<'_> {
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
            // 게임이 없을 때의 걸음은 업데이트 프로세스로 멈추지 않음 (런처 목록은 모든 게임에 같고, 그 사건은 플레이 중인 게임에만 나옴)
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
                    return Some(StopReason::DiskBusy);
                }
            }
            return None;
        }
        {
            let state = observe_disk(monitor, self.stop);
            self.last_observed_ms = self.world.now_ms();
            // 읽기를 멈춘 구간이 끼어 있으므로 다른 프로그램 감지 창을 새로 쌓습니다.
            self.foreign.clear();
            // 관측 대기 동안 게임이 떴거나 멈춤 신호가 왔을 수 있으므로 표본을 바로 다시 떠서 확인합니다.
            self.world.last_poll_ms = 0;
            if let Some(why) = self.signals_stop(next_bundle_bytes, true) {
                return Some(why);
            }

            if state != DiskState::Idle {
                return Some(StopReason::DiskBusy);
            }
        }

        None
    }

    fn should_interrupt(&mut self, _progress_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason> {
        self.signals_stop(next_bundle_bytes, true)
    }

    fn on_read_progress(&mut self, read_bytes: u64) {
        self.spend.progress(read_bytes);
        self.own_read_bytes = read_bytes;
    }

    fn on_cache_read(&mut self, cache_hit: bool, _bytes: u64, elapsed_ms: f64) {
        self.read_delay.observe(cache_hit, elapsed_ms);
    }

    fn stop_for_read_delay(&mut self) -> Option<StopReason> {
        self.read_delay.disk_busy().then_some(StopReason::DiskBusy)
    }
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
        let mut spend = Spend { ledger: &mut ledger, store: &store, disks: &disks, accounted: 0, saved: 0, save_failed: false };
        spend.progress(10 * MIB);
        assert!(!store.load_ledger().disks.contains_key("g"), "64 MiB 에 못 미치면 아직 저장하지 않음");
        spend.progress(70 * MIB);
        assert_eq!(store.load_ledger().disks["g"].read_bytes_today, 70 * MIB);
        spend.progress(80 * MIB);
        assert_eq!(store.load_ledger().disks["g"].read_bytes_today, 70 * MIB);
        spend.settle(90 * MIB);
        assert_eq!(store.load_ledger().disks["g"].read_bytes_today, 90 * MIB);
        assert!(!spend.save_failed);
        assert_eq!(ledger.disks["g"].read_bytes_today, 90 * MIB); // 걸음 안 누계가 줄거나 두 번 더해지지 않음
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r5_reads_since_the_first_sample_that_saw_the_game_count_even_when_the_start_is_handled_later() {
        let (_tx, rx) = channel();
        let mut world = World::new(Instant::now(), rx);
        let started = [Event::PlayStarted { game: "g".into(), started_ms: 0, ambiguous: false }];
        world.carry_start_load(&[], 500, 100 * MIB, 500); // 시작 사건 전의 표본은 세지 않음
        assert!(world.start_load.is_none());
        world.carry_start_load(&started, 1000, 90 * MIB, 500); // 유휴 읽기 도중 발견: 이미 80 MiB 초과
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

    /// 지시 파일의 한 값만 바꾼 내용 (바꾼 값의 자리수가 달라 길이도 바뀜).
    fn plan_bytes_with(from: &str, to: &str) -> Vec<u8> {
        String::from_utf8(EXAMPLE.to_vec()).unwrap().replacen(from, to, 1).into_bytes()
    }

    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    /// 실제 파일을 매핑해 쥔 뷰가 있는 플레이 (그 게임 이름으로).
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
            files: vec![crate::plan::SetFile { path: p.clone(), file_ref, length, mtime_filetime, in_roots: true, hold: true }],
            ranges: vec![crate::plan::Range { file: 0, offset: 0, length, grade: 0 }],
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
            available_min_mib: None,
            pagefile_at_hold_start: None,
            next_ws_ms: 0,
            update_started: false,
            files_changed: false,
            low_memory: None,
            stepping: false,
            staged_batches: 0,
            staged_released_bytes: 0,
        }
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

        // 옛 서비스가 시각만 새로 찍음: 멈추지 않고, 새로 찍힌 시각은 다음 지시 파일 읽기가 캐시에서 받음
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

        // 세대는 같지만 집합이 달라짐 (지문이 바뀜)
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

        // 새로 찍기만 한 것: 세대·설정 표시·바닥·집합(파일별 hold·등급)·허락이 같으면 멈추지 않음
        std::fs::write(&path, plan_bytes_with("134090208000000000", "1340902080000000000")).unwrap();
        world.watch_plan_stamp(&mut file, &plan, PLAN_START_REREAD_MAX_BYTES);
        assert!(!world.plan_dirty);
        assert!(!file.changed_since_read(), "다시 읽은 것이 캐시에 남아 다음 지시 파일 확인이 새로 찍힌 시각을 받음");

        // 세 가지 다른 값: 가용 메모리 바닥, 파일별 hold, 범위의 등급
        for (from, to) in [("\"hold_floor_mib\": 4096", "\"hold_floor_mib\": 204800"), ("\"hold\": true}\n", "\"hold\": false}\n"), ("1048576, 7]", "1048576, 6]")] {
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
        engine.warm_wanted = false;
        for event in [
            Event::LauncherStarted { game: "Call of Duty".into() },
            Event::LauncherStarted { game: "Call of Duty".into() },
            Event::UpdateProcessStarted { game: "Call of Duty".into() },
            Event::LauncherStarted { game: "Call of Duty".into() },
        ] {
            engine.world.pending.push_back(event);
        }

        engine.handle_pending(0, &plan);
        assert_eq!((engine.launcher_game.as_deref(), engine.warm_wanted), (Some("Call of Duty"), true));
        assert!(engine.pause_until_ms.is_empty() && !engine.paused("Call of Duty", 0));
        assert_eq!(log_text(&engine).matches("launcher started").count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r2_launcher_events_of_two_games_in_one_batch_leave_one_line_for_the_most_recent_game() {
        let dir = temp_dir("launcher_two");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let mut v: serde_json::Value = serde_json::from_slice(EXAMPLE).unwrap();
        v["games"][1]["set"] = v["games"][0]["set"].clone();
        v["games"][1]["allow"]["idle_warm"] = serde_json::json!(true);
        v["games"][1]["last_play_end_filetime"] = serde_json::json!(134090200000000000u64);
        let plan = Arc::new(crate::plan::parse(v.to_string().as_bytes()).unwrap());
        for game in ["Call of Duty", "VALORANT", "Call of Duty", "VALORANT"] {
            engine.world.pending.push_back(Event::LauncherStarted { game: game.into() });
        }

        engine.handle_pending(0, &plan);
        let log = log_text(&engine);
        assert_eq!((log.matches("Call of Duty: launcher started").count(), log.matches("VALORANT: launcher started").count()), (0, 1));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r2_a_launcher_of_a_game_without_a_lift_set_leaves_no_request_and_no_log_line() {
        let dir = temp_dir("launcher_noset");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        let plan = example_plan();
        engine.warm_wanted = false;
        engine.world.pending.push_back(Event::LauncherStarted { game: "VALORANT".into() });
        engine.handle_pending(0, &plan);
        assert_eq!((engine.launcher_game.as_deref(), engine.warm_wanted), (None, false));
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

    /// 쥔 뷰가 없는 플레이 (그 게임 이름으로).
    fn bare_play(game: &str) -> PlayState {
        PlayState {
            game: game.into(),
            started_ms: 0,
            load: LoadMonitor::default(),
            record: PlayRecord { game: game.into(), ..PlayRecord::default() },
            held: HeldViews::default(),
            hold_started: None,
            set_fingerprint: None,
            available_min_mib: None,
            pagefile_at_hold_start: None,
            next_ws_ms: 0,
            update_started: false,
            files_changed: false,
            low_memory: None,
            stepping: false,
            staged_batches: 0,
            staged_released_bytes: 0,
        }
    }

    /// 실제 파일 둘(a: 등급 7, b: 등급 2)을 매핑해 쥔 플레이와, 그 파일들을 집합으로 가진 지시.
    fn play_holding_two_files(dir: &std::path::Path, game: &str) -> (PlayState, Plan, std::path::PathBuf) {
        let (a, b) = (dir.join("a.bin"), dir.join("b.bin"));
        for path in [&a, &b] {
            std::fs::write(path, vec![7u8; MIB as usize]).unwrap();
        }

        let identity = |path: &std::path::Path| {
            let p = std::fs::canonicalize(path).unwrap().to_string_lossy().into_owned();
            let (file_ref, length, mtime_filetime) = crate::os::mapping::file_identity(&crate::os::mapping::open_shared(&p).unwrap()).unwrap();
            crate::plan::SetFile { path: p, file_ref, length, mtime_filetime, in_roots: true, hold: true }
        };
        let files = vec![identity(&a), identity(&b)];
        let ranges = vec![crate::plan::Range { file: 0, offset: 0, length: MIB, grade: 7 }, crate::plan::Range { file: 1, offset: 0, length: MIB, grade: 2 }];
        let set = crate::plan::SetData { source: crate::plan::SetSource::LoadPhases, built_at_filetime: 0, plays: 0, cap_bytes: 2 * MIB, bytes: 2 * MIB, files, ranges, fingerprint: 0 };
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

        // 남은 파일 b 도 바뀌면 쥔 것이 모두 풀리고 기록이 마무리됨
        let b_scope = ChangeScope::Files(HashSet::from([normalize_path(&set.files[1].path)]));
        engine.on_files_may_change(&plan, "Call of Duty", 2000, &b_scope, "a set file changed");
        let play = engine.play.as_ref().unwrap();
        assert!(play.held.is_empty());
        assert_eq!((play.record.release_reason.as_deref(), play.record.held_at_end_mib), (Some("files_changed"), 0));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r6_the_end_of_a_play_that_holds_views_leaves_a_released_held_views_line() {
        let dir = temp_dir("exit_log");
        let stop = StopSignal::new();
        let mut engine = Engine::new(dir.clone(), false, &stop).unwrap();
        engine.play = Some(play_holding_views(&dir, "Call of Duty"));
        engine.on_play_ended("Call of Duty", 100_000, false);
        assert!(log_text(&engine).contains("Call of Duty: released held views (game_exit)"));
        // 쥔 뷰가 없던 플레이는 줄을 더하지 않음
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
        let changed = |game: &str, files: &[&str]| Notice::Changed { game: game.into(), files: files.iter().map(|f| f.to_string()).collect() };
        tx.send(changed("a", &["x"])).unwrap();
        tx.send(changed("a", &["y", "x"])).unwrap();
        tx.send(changed("b", &["x"])).unwrap();
        tx.send(changed("b", &[])).unwrap(); // 경로를 모르는 알림 (버퍼 넘침)
        tx.send(changed("c", &[])).unwrap();
        tx.send(changed("c", &["x"])).unwrap(); // 게임 전체가 파일 몇 개를 덮음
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
        tx.send(Notice::Changed { game: "a".into(), files: vec!["x".into()] }).unwrap();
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
        let report = StepReport { batches: 1, released_bytes: MIB, released_all_bytes: 0, end: StepEnd::Recovered };
        // 아직 쥔 뷰가 남아 있으면 닫지 않음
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
        // 커밋 여유가 모자라면 가용 메모리가 넉넉해도 전부 놓음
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
}
