//! 상주 서비스의 한 걸음 루프: 판단 규칙 모듈과 운영체제 모듈을 이어, 1초마다 지시 파일·프로세스 표본·쥐고 있는 뷰를 살피고
//! 게임이 없을 때의 일(올리기·빠짐 확인·새로 고침)을 합니다. 판단은 규칙 모듈에 있고 여기는 순서와 기록만 맡습니다.

use crate::budget::Ledger;
use crate::constants::*;
use crate::hold_rules::{below_floor, may_grab, release_reason, Arm, ReleaseInput, ReleaseReason};
use crate::load_monitor::LoadMonitor;
use crate::os::clock::filetime_now;
use crate::os::disk::DiskMonitor;
use crate::os::io_priority::LowIoPriority;
use crate::os::mapping::{HeldViews, Mapper};
use crate::os::memory::{available_mib, memory_lists, pagefile_written_bytes};
use crate::os::processes::Sampler;
use crate::os::random::random_byte;
use crate::os::watch::{Changed, DirWatcher};
use crate::plan::{normalize_path, Plan};
use crate::plan_io::{config_stamp, PlanFile, PlanRead};
use crate::plan_watch::{Input, PlanWatch, Verdict};
use crate::probe_rules::{missing_ratio, needs_rewarm, pick_samples};
use crate::records::{OpLine, PlayRecord};
use crate::refresh_rules::{refresh_due, RefreshMark};
use crate::stop::StopSignal;
use crate::store::Store;
use crate::timefmt::{day_number, utc_string};
use crate::touch_walk::{plan_windows, probe, walk, StopCheck, StopReason, WalkOptions, WalkReport};
use crate::tracker::{Event, Tracker};
use crate::warm_rules::{choose_target, disk_state, observe_due, warm_allowance, DiskState};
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
    sampler: Sampler,
    tracker: Tracker,
    pending: VecDeque<Event>,
    ledger: Ledger,
    play: Option<PlayState>,
    watchers: Vec<DirWatcher>,
    changes_tx: Sender<Changed>,
    changes_rx: Receiver<Changed>,
    pause_until_ms: HashMap<String, u64>,
    warm_wanted: bool,
    warm_retry_at_ms: u64,
    launcher_game: Option<String>,
    next_probe_ms: u64,
    refresh_mark: Option<RefreshMark>,
    next_refresh_check_ms: u64,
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
    update_started: bool,
    files_changed: bool,
}

impl<'a> Engine<'a> {
    /// `echo`: 로그 줄을 표준 출력에도 냅니다 (콘솔 개발 모드).
    pub fn new(data_dir: PathBuf, echo: bool, stop: &'a StopSignal) -> std::io::Result<Engine<'a>> {
        let store = Store::open(&data_dir)?;
        let (changes_tx, changes_rx) = channel();
        let ledger = store.load_ledger();
        Ok(Engine {
            plan_file: PlanFile::new(&data_dir),
            data_dir,
            echo,
            store,
            stop,
            started: Instant::now(),
            plan_watch: PlanWatch::new(0),
            plan: None,
            plan_active: false,
            last_verdict: String::new(),
            next_plan_check_ms: 0,
            sampler: Sampler::default(),
            tracker: Tracker::default(),
            pending: VecDeque::new(),
            ledger,
            play: None,
            watchers: Vec::new(),
            changes_tx,
            changes_rx,
            pause_until_ms: HashMap::new(),
            warm_wanted: true, // 서비스 시작은 올리기의 계기 (R-2)
            warm_retry_at_ms: 0,
            launcher_game: None,
            next_probe_ms: PROBE_EVERY_MS,
            refresh_mark: None,
            next_refresh_check_ms: REFRESH_CHECK_MS,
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
        if now_ms >= self.next_plan_check_ms {
            self.next_plan_check_ms = now_ms + PLAN_CHECK_MS;
            if self.check_plan(now_ms, now_ft) {
                return true;
            }
        }

        self.ledger.roll_day(day_number(now_ft));
        if let Some(plan) = self.plan.clone() {
            if let Some(procs) = self.sampler.processes() {
                let obs = self.tracker.observe(now_ms, now_ft, &plan, &procs);
                self.pending.extend(obs.events);
                self.handle_pending(now_ms, now_ft, &plan);
                if let Some(p) = self.play.as_mut() {
                    p.load.record(now_ms, obs.game_read_delta, obs.elapsed_ms);
                }
            }

            self.drain_changes();
            self.maintain_hold(now_ms, &plan);
            self.idle_work(now_ms, now_ft, &plan);
        }

        false
    }

    // ---- 지시 파일 (R-1) ----

    fn check_plan(&mut self, now_ms: u64, now_ft: u64) -> bool {
        let read = self.plan_file.read();
        let input = match &read {
            PlanRead::Missing => Input::Missing,
            PlanRead::Invalid(_) => Input::Invalid,
            PlanRead::Ok(p) => Input::Plan { generation: p.generation, stamped_at_filetime: p.stamped_at_filetime, config_stamp: p.config_stamp },
        };
        let verdict = self.plan_watch.observe(now_ms, now_ft, input, config_stamp(&self.data_dir));
        let label = match (&verdict, &read) {
            (Verdict::Active { generation }, _) => format!("active (generation {generation})"),
            (Verdict::Idle(reason), PlanRead::Invalid(why)) => format!("idle ({reason:?}: {why})"),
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

    /// 새 세대: 진행 중이던 올리기·새로 고침은 이미 멈췄고, 새 내용으로 다시 정함 (게임 종료 뒤 학습도 이 계기).
    fn on_new_generation(&mut self, plan: &Plan) {
        self.warm_wanted = true;
        self.warm_retry_at_ms = 0;
        self.refresh_mark = None;
        self.rebuild_watchers(plan);
    }

    fn rebuild_watchers(&mut self, plan: &Plan) {
        self.watchers.clear();
        for game in plan.games.iter().filter(|g| g.set.is_some() && (g.allow.idle_warm || g.allow.start_touch)) {
            let Some(set) = &game.set else { continue };
            let files: Arc<HashSet<String>> = Arc::new(set.files.iter().filter(|f| f.in_roots).map(|f| normalize_path(&f.path)).collect());
            for root in &game.allowed_roots {
                if let Some(w) = DirWatcher::spawn(game.name.clone(), root, Arc::clone(&files), self.changes_tx.clone()) {
                    self.watchers.push(w);
                }
            }
        }
    }

    // ---- 사건 처리 ----

    fn handle_pending(&mut self, now_ms: u64, now_ft: u64, plan: &Arc<Plan>) {
        while let Some(event) = self.pending.pop_front() {
            match event {
                Event::PlayStarted { game, started_ms, ambiguous } => self.on_play_started(plan, &game, started_ms, now_ft, ambiguous),
                Event::PlayEnded { game, ran_ms, fast_exit } => self.on_play_ended(&game, ran_ms, fast_exit),
                Event::LauncherStarted { game } => {
                    if !self.tracker.game_active() {
                        self.log(&format!("{game}: launcher started, will lift the first-load set if it is not in memory"));
                        self.launcher_game = Some(game);
                        self.warm_wanted = true;
                        self.warm_retry_at_ms = 0;
                    }
                }
                Event::UpdateProcessStarted { game } => self.on_files_may_change(&game, now_ms, "update process started", false),
            }
        }
    }

    /// 업데이트 프로세스가 뜨거나 집합 파일이 바뀜: 그 게임의 열린 뷰를 풀고 올리기·새로 고침·빠짐 확인을 30분 쉼 (R-9).
    fn on_files_may_change(&mut self, game: &str, now_ms: u64, why: &str, files_changed: bool) {
        self.pause_until_ms.insert(game.to_string(), now_ms + UPDATE_PAUSE_MS);
        if let Some(p) = self.play.as_mut().filter(|p| p.game == game) {
            if files_changed {
                p.files_changed = true;
            } else {
                p.update_started = true;
            }
        }

        self.log(&format!("{game}: {why}; lifting, refreshing and probing paused for 30 min"));
    }

    fn drain_changes(&mut self) {
        let now_ms = self.now_ms();
        let games: HashSet<String> = std::iter::from_fn(|| self.changes_rx.try_recv().ok()).map(|c| c.0).collect();
        for game in games {
            self.on_files_may_change(&game, now_ms, "a set file changed", true);
        }
    }

    // ---- 게임이 뜬 순간 (R-5, R-6, R-7) ----

    fn on_play_started(&mut self, plan: &Arc<Plan>, game_name: &str, started_ms: u64, now_ft: u64, ambiguous: bool) {
        let mut play = PlayState {
            game: game_name.to_string(),
            started_ms,
            load: LoadMonitor::default(),
            record: PlayRecord { game: game_name.to_string(), started_at: utc_string(now_ft), started_at_filetime: now_ft, plan_generation: plan.generation, ..PlayRecord::default() },
            held: HeldViews::default(),
            hold_started: None,
            set_fingerprint: None,
            available_min_mib: None,
            pagefile_at_hold_start: None,
            update_started: false,
            files_changed: false,
        };

        let game = plan.game_index(game_name).map(|i| &plan.games[i]);
        let blocker = if !self.plan_active {
            Some("plan_idle")
        } else if game.is_none() {
            Some("game_not_in_plan")
        } else if ambiguous {
            Some("ambiguous_process")
        } else if self.ledger.actions_paused(game_name) {
            Some("paused_after_two_fast_exits")
        } else if self.tracker.overlapping() {
            Some("overlap")
        } else if !game.is_some_and(|g| g.allow.start_touch) || game.is_some_and(|g| g.set.is_none()) {
            Some("start_touch_not_allowed_or_no_set")
        } else {
            None
        };

        match (game, blocker) {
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
    }

    fn start_touch(&mut self, plan: &Plan, game: &crate::plan::Game, play: &mut PlayState) {
        let Some(set) = game.set.as_ref() else { return };
        play.record.set_mib = set.bytes >> 20;
        play.set_fingerprint = Some(set.fingerprint);
        let arm = if game.allow.hold { random_byte().map(Arm::from_random) } else { None };
        play.record.arm = arm.map(|a| a.label().to_string());
        // 낮은 I/O 우선순위 설정에 실패하면 읽기가 날 수 있는 만지기를 하지 않습니다 (5.6).
        let Some(_low) = LowIoPriority::enter() else {
            play.record.no_action_reason = Some("io_priority_lowering_failed".into());
            self.log(&format!("{}: I/O priority could not be lowered; not touching", game.name));
            return;
        };

        let mut mapper = Mapper::new(set);
        let opts = WalkOptions { keep_views: arm == Some(Arm::Hold), read_budget_bytes: self.ledger.read_room(&game.name, set.bytes), stop_on_miss: false };
        let mut check = StartCheck {
            poll: Poll { sampler: &mut self.sampler, tracker: &mut self.tracker, plan, started: self.started, pending: &mut self.pending, last_ms: 0 },
            load: &mut play.load,
            game: &game.name,
            play_started_ms: play.started_ms,
            stop: self.stop,
        };
        let report = walk(&mut mapper, &plan_windows(set), opts, &mut check);
        self.finish_touch(game, set.bytes, report, play);
    }

    fn finish_touch(&mut self, game: &crate::plan::Game, set_bytes: u64, report: WalkReport<crate::os::mapping::ViewPtr>, play: &mut PlayState) {
        self.ledger.add_read(&game.name, report.est_read_bytes);
        let r = &mut play.record;
        r.touch_bytes = report.touched_bytes;
        r.touch_hard_faults = report.hard_faults;
        r.touch_seconds = report.seconds;
        r.touch_stop_reason = Some(report.stop.label().to_string());
        r.gap_read_mib_fault_estimate = report.est_read_bytes as f64 / MIB as f64;
        r.resident_share_by_touch_faults = (report.touched_bytes > 0).then(|| 1.0 - report.est_read_bytes as f64 / report.touched_bytes as f64);
        r.skipped_files = report.skipped.len() as u32;
        for why in report.skipped.values() {
            *r.skipped_reasons.entry(why.label().to_string()).or_default() += 1;
        }

        if !report.held.is_empty() {
            play.held.extend(report.held);
            r.mapped_bytes = play.held.mapped_bytes();
            r.working_set_bytes_after_touch = play.held.working_set_bytes();
            play.hold_started = Some(Instant::now());
            play.available_min_mib = available_mib();
            play.pagefile_at_hold_start = pagefile_written_bytes();
        }

        let line = OpLine {
            op: "start touch",
            game: &game.name,
            read_bytes_fault_estimate: report.est_read_bytes,
            hard_faults: report.hard_faults,
            seconds: report.seconds,
            stopped_because: report.stop.label(),
            budget_left_bytes: self.ledger.read_room(&game.name, set_bytes),
        };
        self.log(&format!("{} (touched {} MiB, held {} MiB, arm {})", line.format(), report.touched_bytes >> 20, play.held.mapped_bytes() >> 20, play.record.arm.as_deref().unwrap_or("none")));
        self.save_ledger();
    }

    fn on_play_ended(&mut self, game: &str, ran_ms: u64, fast_exit: bool) {
        let Some(mut play) = self.play.take().filter(|p| p.game == game) else { return };
        finish_hold(&mut play, ReleaseReason::GameExit);
        play.record.fast_exit = fast_exit;
        play.record.ran_seconds = ran_ms as f64 / 1000.0;
        self.ledger.note_play_end(game, fast_exit);
        self.store.append_play(&play.record);
        self.save_ledger();
        self.log(&format!("{game}: play ended after {:.0} s{}", play.record.ran_seconds, if fast_exit { " (fast exit)" } else { "" }));
    }

    // ---- 쥐는 동안 (R-6) ----

    fn maintain_hold(&mut self, now_ms: u64, plan: &Plan) {
        let plan_idle = !self.plan_active;
        let Some(play) = self.play.as_mut().filter(|p| !p.held.is_empty()) else { return };
        let game = plan.game_index(&play.game).map(|i| &plan.games[i]);
        let avail = available_mib();
        play.available_min_mib = match (play.available_min_mib, avail) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (a, b) => a.or(b),
        };

        let input = ReleaseInput {
            now_ms,
            play_started_ms: play.started_ms,
            available_mib: avail,
            first_long_load_ended: play.load.first_long_load_ended(),
            game_exited: false,
            plan_idle,
            hold_allowed: game.is_some_and(|g| g.allow.hold && g.set.is_some()),
            set_changed: game.and_then(|g| g.set.as_ref()).map(|s| s.fingerprint) != play.set_fingerprint,
            update_process_started: play.update_started,
            files_changed: play.files_changed,
        };
        if let Some(reason) = release_reason(&input) {
            let name = play.game.clone();
            finish_hold(play, reason);
            self.log(&format!("{name}: released held views ({})", reason.label()));
        }
    }

    // ---- 게임이 없을 때 (R-2, R-3, R-4) ----

    fn idle_work(&mut self, now_ms: u64, now_ft: u64, plan: &Arc<Plan>) {
        if !self.plan_active || self.tracker.game_active() || self.play.is_some() || self.stop.is_stopped() {
            return;
        }

        let Some(target) = choose_target(plan, self.launcher_game.as_deref()) else { return };
        let game = &plan.games[target];
        if self.pause_until_ms.get(&game.name).is_some_and(|&until| now_ms < until) {
            return;
        }

        if self.warm_wanted && now_ms >= self.warm_retry_at_ms {
            self.warm(plan, target, now_ms);
        } else if !self.warm_wanted && now_ms >= self.next_probe_ms {
            self.next_probe_ms = now_ms + PROBE_EVERY_MS;
            self.probe_game(plan, target);
        } else if REFRESH_ENABLED && !self.warm_wanted && now_ms >= self.next_refresh_check_ms {
            self.next_refresh_check_ms = now_ms + REFRESH_CHECK_MS;
            self.refresh(plan, target, now_ms);
        }

        let _ = now_ft;
    }

    /// 올리기: 메모리에 없는 블록을 물리 위치 순서로, 낮은 I/O 우선순위로, 디스크가 한가할 때만 읽습니다.
    fn warm(&mut self, plan: &Arc<Plan>, target: usize, now_ms: u64) {
        let game = &plan.games[target];
        let Some(set) = game.warm_set() else { return };
        let room = self.ledger.read_room(&game.name, set.bytes);
        if room == 0 {
            self.warm_wanted = false;
            self.log(&format!("{}: lifting skipped, today's read budget is used up", game.name));
            return;
        }

        let allowance = warm_allowance(set.bytes, available_mib(), room);
        if allowance == 0 {
            self.warm_retry_at_ms = now_ms + NO_MEMORY_RETRY_MS;
            self.log_once(&format!("{}: lifting waits, available memory leaves no room above {AVAIL_FLOOR_MIB} MiB", game.name));
            return;
        }

        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else {
            self.warm_wanted = false;
            self.log(&format!("{}: lifting skipped, the game disk is unknown or cannot be sampled", game.name));
            return;
        };

        let Some(_low) = LowIoPriority::enter() else {
            self.warm_retry_at_ms = now_ms + NO_MEMORY_RETRY_MS;
            self.log(&format!("{}: lifting skipped, I/O priority could not be lowered", game.name));
            return;
        };

        // 시작 전에 읽기를 멈춘 구간을 한 번 재서 한가할 때만 읽습니다.
        if observe_disk(&monitor, self.stop) != DiskState::Idle {
            self.warm_retry_at_ms = now_ms + BUSY_RETRY_MS;
            self.log_once(&format!("{}: lifting waits, the game disk is busy or unknown", game.name));
            return;
        }

        let mut mapper = Mapper::new(set);
        let opts = WalkOptions { keep_views: false, read_budget_bytes: allowance, stop_on_miss: false };
        let mut check = IdleCheck {
            poll: Poll { sampler: &mut self.sampler, tracker: &mut self.tracker, plan, started: self.started, pending: &mut self.pending, last_ms: now_ms },
            stop: self.stop,
            monitor: &monitor,
            last_observed_ms: now_ms,
            started: self.started,
        };
        let report = walk(&mut mapper, &plan_windows(set), opts, &mut check);
        self.after_idle_walk("lift", &game.name, set.bytes, &report);
        match report.stop {
            StopReason::Completed | StopReason::BudgetExhausted => self.warm_wanted = false,
            StopReason::DiskBusy => self.warm_retry_at_ms = now_ms + BUSY_RETRY_MS,
            StopReason::LowMemory | StopReason::FaultCountUnavailable => self.warm_retry_at_ms = now_ms + NO_MEMORY_RETRY_MS,
            _ => {} // 게임이 뜨거나 멈춤: 게임이 끝난 뒤 이어서
        }
    }

    /// 빠짐 확인(R-3): 표본 64 개를 만져 빠진 몫이 10% 를 넘으면 올리기로 넘깁니다.
    fn probe_game(&mut self, plan: &Arc<Plan>, target: usize) {
        let game = &plan.games[target];
        let Some(set) = game.warm_set() else { return };
        let Some(_low) = LowIoPriority::enter() else { return };
        let samples = pick_samples(set, PROBE_SAMPLES);
        let started = Instant::now();
        let mut mapper = Mapper::new(set);
        let faults = probe(&mut mapper, &samples);
        let ratio = missing_ratio(&faults);
        let hard_faults: u64 = faults.iter().flatten().map(|f| u64::from(*f)).sum();
        let estimate = faults.iter().flatten().map(|f| crate::touch_walk::estimate_read_bytes(*f, PROBE_BYTES)).sum::<u64>();
        self.ledger.add_read(&game.name, estimate);
        self.save_ledger();
        self.log(&format!(
            "probe {}: {} samples, missing share {}, {} hard faults, read {} KiB (hard faults x 64 KiB estimate), {:.2} s",
            game.name,
            faults.iter().flatten().count(),
            ratio.map_or("unknown".to_string(), |r| format!("{:.1}%", r * 100.0)),
            hard_faults,
            estimate >> 10,
            started.elapsed().as_secs_f64()
        ));
        if needs_rewarm(ratio) {
            self.warm_wanted = true;
            self.warm_retry_at_ms = 0;
        }
    }

    /// 새로 고침(R-4, R1 기본 꺼짐): 집합을 파일 하나씩 짧게 만지고 바로 풂. 묶음의 빠진 몫이 10% 를 넘으면 올리기로 넘깁니다.
    fn refresh(&mut self, plan: &Arc<Plan>, target: usize, now_ms: u64) {
        let game = &plan.games[target];
        let Some(set) = game.warm_set() else { return };
        let lists = memory_lists();
        let mark = *self.refresh_mark.get_or_insert(RefreshMark { at_ms: now_ms, repurposed_bytes: lists.map_or(0, |l| l.repurposed_bytes) });
        if !refresh_due(&mark, now_ms, lists) {
            return;
        }

        let Some(monitor) = DiskMonitor::open(&game.disk_numbers) else { return };
        let Some(_low) = LowIoPriority::enter() else { return };
        let mut mapper = Mapper::new(set);
        let opts = WalkOptions { keep_views: false, read_budget_bytes: self.ledger.read_room(&game.name, set.bytes), stop_on_miss: true };
        let mut check = IdleCheck {
            poll: Poll { sampler: &mut self.sampler, tracker: &mut self.tracker, plan, started: self.started, pending: &mut self.pending, last_ms: now_ms },
            stop: self.stop,
            monitor: &monitor,
            last_observed_ms: now_ms,
            started: self.started,
        };
        let report = walk(&mut mapper, &plan_windows(set), opts, &mut check);
        self.after_idle_walk("refresh", &game.name, set.bytes, &report);
        self.refresh_mark = Some(RefreshMark { at_ms: now_ms, repurposed_bytes: memory_lists().map_or(0, |l| l.repurposed_bytes) });
        if report.stop == StopReason::MissLimit {
            self.warm_wanted = true;
            self.warm_retry_at_ms = 0;
        }
    }

    fn after_idle_walk(&mut self, op: &str, game: &str, set_bytes: u64, report: &WalkReport<crate::os::mapping::ViewPtr>) {
        self.ledger.add_read(game, report.est_read_bytes);
        self.save_ledger();
        let line = OpLine {
            op,
            game,
            read_bytes_fault_estimate: report.est_read_bytes,
            hard_faults: report.hard_faults,
            seconds: report.seconds,
            stopped_because: report.stop.label(),
            budget_left_bytes: self.ledger.read_room(game, set_bytes),
        };
        self.log(&format!("{} (touched {} MiB, {} files skipped)", line.format(), report.touched_bytes >> 20, report.skipped.len()));
        for (file, why) in &report.skipped {
            self.log(&format!("{game}: file #{file} skipped ({})", why.label()));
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
fn finish_hold(play: &mut PlayState, reason: ReleaseReason) {
    if play.held.is_empty() {
        return;
    }

    play.record.working_set_bytes_at_release = play.held.working_set_bytes();
    play.record.held_seconds = play.hold_started.map_or(0.0, |t| t.elapsed().as_secs_f64());
    play.record.release_reason = Some(reason.label().to_string());
    play.record.available_min_mib_while_holding = play.available_min_mib;
    play.record.pagefile_written_bytes_while_holding = play.pagefile_at_hold_start.zip(pagefile_written_bytes()).map(|(a, b)| b.saturating_sub(a));
    play.held.release_all();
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

// ---- 걸음 도중 멈춤 확인 ----

/// 걸음 도중 프로세스 표본을 다시 떠서 추적기에 반영합니다 (묶음마다 뜨지 않고 500 ms 마다).
struct Poll<'a> {
    sampler: &'a mut Sampler,
    tracker: &'a mut Tracker,
    plan: &'a Plan,
    started: Instant,
    pending: &'a mut VecDeque<Event>,
    last_ms: u64,
}

impl Poll<'_> {
    /// 때가 됐으면 표본을 떠 사건을 쌓아 두고, 게임 프로세스의 읽기 증가량을 돌려줍니다 (표본을 뜨지 않았으면 None).
    fn poll(&mut self) -> Option<(u64, u64)> {
        let now_ms = self.started.elapsed().as_millis() as u64;
        if now_ms.saturating_sub(self.last_ms) < TOUCH_POLL_MS {
            return None;
        }

        self.last_ms = now_ms;
        let procs = self.sampler.processes()?;
        let obs = self.tracker.observe(now_ms, filetime_now(), self.plan, &procs);
        self.pending.extend(obs.events);
        Some((obs.game_read_delta, obs.elapsed_ms))
    }

    fn now_ms(&self) -> u64 {
        self.started.elapsed().as_millis() as u64
    }
}

/// 게임이 뜬 순간의 만지기가 멈출 때 (R-5): 게임 프로세스 읽기 누계(캐시 적중 포함)가 5초에 80 MiB 를 넘음, 가용 메모리, 기한.
struct StartCheck<'a> {
    poll: Poll<'a>,
    load: &'a mut LoadMonitor,
    game: &'a str,
    play_started_ms: u64,
    stop: &'a StopSignal,
}

impl StopCheck for StartCheck<'_> {
    fn should_stop(&mut self, _touched: u64, next_bundle_bytes: u64) -> Option<StopReason> {
        if self.stop.is_stopped() {
            return Some(StopReason::ServiceStopping);
        }

        if let Some((delta, elapsed)) = self.poll.poll() {
            let now = self.poll.now_ms();
            self.load.record(now, delta, elapsed);
        }

        if self.poll.pending.iter().any(|e| matches!(e, Event::PlayEnded { game, .. } if game == self.game)) {
            return Some(StopReason::GameEnded);
        }

        if self.poll.tracker.overlapping() {
            Some(StopReason::Overlap)
        } else if self.load.big_read_started() {
            Some(StopReason::GameReadRate)
        } else if self.poll.now_ms().saturating_sub(self.play_started_ms) >= HOLD_DEADLINE_MS {
            Some(StopReason::Deadline)
        } else if !may_grab(available_mib(), next_bundle_bytes) {
            Some(StopReason::LowMemory)
        } else {
            None
        }
    }
}

/// 게임이 없을 때의 걸음이 멈출 때: 게임이 뜸, 디스크가 바빠짐(10초마다 읽기를 멈추고 잼), 가용 메모리.
struct IdleCheck<'a> {
    poll: Poll<'a>,
    stop: &'a StopSignal,
    monitor: &'a DiskMonitor,
    last_observed_ms: u64,
    started: Instant,
}

impl StopCheck for IdleCheck<'_> {
    fn should_stop(&mut self, _touched: u64, _next_bundle_bytes: u64) -> Option<StopReason> {
        if self.stop.is_stopped() {
            return Some(StopReason::ServiceStopping);
        }

        let _ = self.poll.poll();
        if self.poll.tracker.game_active() {
            return Some(StopReason::GameStarted);
        }

        if below_floor(available_mib()) {
            return Some(StopReason::LowMemory);
        }

        let now = self.started.elapsed().as_millis() as u64;
        if observe_due(now, self.last_observed_ms) {
            let state = observe_disk(self.monitor, self.stop);
            self.last_observed_ms = self.started.elapsed().as_millis() as u64;
            if state != DiskState::Idle {
                return Some(if self.stop.is_stopped() { StopReason::ServiceStopping } else { StopReason::DiskBusy });
            }
        }

        None
    }
}
