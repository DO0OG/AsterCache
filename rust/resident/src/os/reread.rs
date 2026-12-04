//! 게임 중 R4 다시 읽기: 한 작업 스레드에서 회차마다 파일을 열고 닫습니다.

use super::guarded_read::GuardedFile;
use crate::constants::{
    GUARDED_READ_BYTES, REREAD_CANCEL_MAX_MS, REREAD_PLAY_REQUEST_CAP_BYTES, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_CPU_MS, REREAD_ROUND_MAX_OPENS, REREAD_SAMPLE_EVERY_MS, REREAD_SYNC_MISS_MS,
};
use crate::guarded_walk::ReadResult;
use crate::os::memory::standby_sample;
use crate::plan::{Range, SetFile};
use crate::reread_rules::StandbySample;
use crate::touch_walk::{SkipReason, StopCheck, StopReason};
use std::collections::HashMap;
use std::io;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, SyncSender, TryRecvError, TrySendError};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::FILETIME;
use windows_sys::Win32::System::Threading::{GetCurrentThread, GetThreadTimes, SetThreadPriority, THREAD_PRIORITY_BELOW_NORMAL};

enum Command {
    Run(RereadJob),
    Stop,
}

struct RereadJob {
    generation: u64,
    generation_now: Arc<AtomicU64>,
    cancelled: Arc<AtomicBool>,
    roots: Vec<String>,
    files: Vec<(usize, SetFile)>,
    ranges: Vec<Range>,
    requested_bytes: Arc<AtomicU64>,
    daily_request_budget: u64,
    miss_bytes_used: u64,
}

#[derive(Debug, Default)]
pub struct RereadOutcome {
    pub generation: u64,
    pub requested_bytes: u64,
    pub miss_bytes: u64,
    pub misses: u32,
    pub cache_hits: u64,
    pub oplock_rejected: u32,
    pub oplock_broken: u32,
    pub open_errors: u32,
    pub opened_files: u32,
    pub elapsed_ms: u64,
    pub thread_cpu_ms: u64,
    pub cancel_wait_max_ms: f64,
    pub excluded_files: Vec<usize>,
    pub excluded_ranges: Vec<Range>,
    pub resume_ranges: Vec<Range>,
    pub stopped_reason: Option<&'static str>,
    pub stop_play: bool,
    pub had_miss: bool,
}

pub struct RereadWorker {
    commands: SyncSender<Command>,
    outcomes: Receiver<RereadOutcome>,
    samples: Receiver<(u64, Option<StandbySample>)>,
    generation: Arc<AtomicU64>,
    cancelled: Option<Arc<AtomicBool>>,
    requested_bytes: Option<Arc<AtomicU64>>,
    sampling: Arc<AtomicBool>,
    sample_generation: Arc<AtomicU64>,
    stop_sampler: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
    sampler: Option<JoinHandle<()>>,
}

#[derive(Clone)]
pub struct RereadTicket {
    pub generation: u64,
    pub requested_bytes: Arc<AtomicU64>,
}

impl RereadWorker {
    pub fn spawn(started: Instant) -> io::Result<Self> {
        let (commands, command_rx) = mpsc::sync_channel(1);
        let (outcome_tx, outcomes) = mpsc::channel();
        let (sample_tx, samples) = mpsc::channel();
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);
        let generation = Arc::new(AtomicU64::new(0));
        let thread_generation = Arc::clone(&generation);
        let worker = thread::Builder::new().name("aster-reread".into()).spawn(move || {
            // R4 는 CPU 우선순위만 보통 아래로 둡니다. 메모리·I/O 우선순위와 배경 모드는 바꾸지 않습니다.
            // SAFETY: 자기 작업 스레드의 우선순위만 변경합니다.
            if unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL) } == 0 {
                let _ = ready_tx.send(false);
                return;
            }
            let _ = ready_tx.send(true);
            while let Ok(command) = command_rx.recv() {
                match command {
                    Command::Run(job) => {
                        let result = run_round(job);
                        let _ = outcome_tx.send(result);
                    }
                    Command::Stop => break,
                }
            }
            thread_generation.fetch_add(1, Ordering::AcqRel);
        })?;
        if !ready_rx.recv().unwrap_or(false) {
            let _ = worker.join();
            return Err(io::Error::new(io::ErrorKind::Other, "could not lower reread worker CPU priority"));
        }
        let sampling = Arc::new(AtomicBool::new(false));
        let sampler_enabled = Arc::clone(&sampling);
        let sample_generation = Arc::new(AtomicU64::new(0));
        let sampler_generation = Arc::clone(&sample_generation);
        let stop_sampler = Arc::new(AtomicBool::new(false));
        let sampler_stop = Arc::clone(&stop_sampler);
        let sampler = match thread::Builder::new().name("aster-reread-sample".into()).spawn(move || {
            while !sampler_stop.load(Ordering::Acquire) {
                if sampler_enabled.load(Ordering::Acquire) {
                    let generation = sampler_generation.load(Ordering::Acquire);
                    let at_ms = started.elapsed().as_millis().min(u128::from(u64::MAX)) as u64;
                    let sample = standby_sample(at_ms);
                    if sampler_enabled.load(Ordering::Acquire) && sampler_generation.load(Ordering::Acquire) == generation && sample_tx.send((generation, sample)).is_err() {
                        break;
                    }
                }
                thread::sleep(Duration::from_millis(REREAD_SAMPLE_EVERY_MS));
            }
        }) {
            Ok(sampler) => sampler,
            Err(error) => {
                let _ = commands.send(Command::Stop);
                let _ = worker.join();
                return Err(error);
            }
        };
        Ok(Self { commands, outcomes, samples, generation, cancelled: None, requested_bytes: None, sampling, sample_generation, stop_sampler, thread: Some(worker), sampler: Some(sampler) })
    }

    pub fn start_sampling(&self) {
        self.discard_samples();
        self.sample_generation.fetch_add(1, Ordering::AcqRel);
        self.sampling.store(true, Ordering::Release);
    }

    pub fn stop_sampling(&self) {
        self.sampling.store(false, Ordering::Release);
        self.sample_generation.fetch_add(1, Ordering::AcqRel);
        self.discard_samples();
    }

    /// 엔진 틱보다 빠른 R4 표본을 한꺼번에 꺼냅니다.
    pub fn take_samples(&self) -> Vec<Option<StandbySample>> {
        let mut samples = Vec::new();
        let generation = self.sample_generation.load(Ordering::Acquire);
        loop {
            match self.samples.try_recv() {
                Ok((sample_generation, sample)) if sample_generation == generation => samples.push(sample),
                Ok(_) => {}
                Err(TryRecvError::Empty | TryRecvError::Disconnected) => break,
            }
        }
        samples
    }

    pub fn discard_samples(&self) {
        while self.samples.try_recv().is_ok() {}
    }

    pub fn start_round(&mut self, roots: Vec<String>, files: Vec<(usize, SetFile)>, ranges: Vec<Range>, daily_request_budget: u64, miss_bytes_used: u64) -> Option<RereadTicket> {
        if self.cancelled.is_some() {
            return None;
        }
        let generation = self.generation.fetch_add(1, Ordering::AcqRel).wrapping_add(1);
        let cancelled = Arc::new(AtomicBool::new(false));
        let requested_bytes = Arc::new(AtomicU64::new(0));
        let job = RereadJob {
            generation,
            generation_now: Arc::clone(&self.generation),
            cancelled: Arc::clone(&cancelled),
            roots,
            files,
            ranges,
            requested_bytes: Arc::clone(&requested_bytes),
            daily_request_budget: daily_request_budget.min(REREAD_ROUND_CAP_BYTES),
            miss_bytes_used,
        };
        match self.commands.try_send(Command::Run(job)) {
            Ok(()) => {
                self.cancelled = Some(cancelled);
                self.requested_bytes = Some(Arc::clone(&requested_bytes));
                Some(RereadTicket { generation, requested_bytes })
            }
            Err(TrySendError::Full(_)) | Err(TrySendError::Disconnected(_)) => {
                self.generation.fetch_add(1, Ordering::AcqRel);
                None
            }
        }
    }

    pub fn current_requested_bytes(&self) -> Option<u64> {
        self.requested_bytes.as_ref().map(|value| value.load(Ordering::Acquire))
    }

    pub fn has_round_in_flight(&self) -> bool {
        self.cancelled.is_some()
    }

    pub fn invalidate(&mut self) {
        self.generation.fetch_add(1, Ordering::AcqRel);
        if let Some(cancelled) = self.cancelled.as_ref() {
            cancelled.store(true, Ordering::Release);
        }
    }

    pub fn try_outcome(&mut self) -> Option<RereadOutcome> {
        match self.outcomes.try_recv() {
            Ok(outcome) => {
                self.cancelled = None;
                self.requested_bytes = None;
                Some(outcome)
            }
            Err(_) => None,
        }
    }

    pub fn wait_outcome(&mut self) -> Option<RereadOutcome> {
        let outcome = self.outcomes.recv().ok()?;
        self.cancelled = None;
        self.requested_bytes = None;
        Some(outcome)
    }
}

impl Drop for RereadWorker {
    fn drop(&mut self) {
        self.invalidate();
        self.stop_sampler.store(true, Ordering::Release);
        if let Some(sampler) = self.sampler.take() {
            let _ = sampler.join();
        }
        let _ = self.commands.send(Command::Stop);
        if let Some(worker) = self.thread.take() {
            let _ = worker.join();
        }
    }
}

struct RereadStopCheck<'a> {
    generation: u64,
    generation_now: &'a AtomicU64,
    cancelled: &'a AtomicBool,
    requested_bytes: &'a AtomicU64,
    issued_bytes: u64,
}

impl RereadStopCheck<'_> {
    fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire) || self.generation_now.load(Ordering::Acquire) != self.generation
    }
}

impl StopCheck for RereadStopCheck<'_> {
    fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
        self.is_cancelled().then_some(StopReason::ServiceStopping)
    }

    fn on_read_request(&mut self, bytes: u64) {
        self.issued_bytes = bytes;
        self.requested_bytes.fetch_add(bytes, Ordering::AcqRel);
    }
}

fn run_round(mut job: RereadJob) -> RereadOutcome {
    let mut outcome = RereadOutcome { generation: job.generation, ..RereadOutcome::default() };
    let started = Instant::now();
    let Some(cpu_start) = thread_cpu_100ns() else {
        outcome.stopped_reason = Some("thread_cpu_time_unavailable");
        outcome.stop_play = true;
        return finish(outcome, started, None);
    };
    let files: HashMap<usize, SetFile> = std::mem::take(&mut job.files).into_iter().collect();
    let mut grouped: Vec<(usize, Vec<Range>)> = Vec::new();
    let mut group_index = HashMap::new();
    for range in std::mem::take(&mut job.ranges) {
        let index = *group_index.entry(range.file).or_insert_with(|| {
            grouped.push((range.file, Vec::new()));
            grouped.len() - 1
        });
        grouped[index].1.push(range);
    }

    let mut daily_remaining = job.daily_request_budget;
    let mut miss_bytes_used = job.miss_bytes_used;
    for group_index in 0..grouped.len() {
        let (file_index, ranges) = &grouped[group_index];
        let file_index = *file_index;
        if !is_current(&job) {
            outcome.stopped_reason = Some("generation_invalidated");
            break;
        }
        if outcome.opened_files as usize >= REREAD_ROUND_MAX_OPENS {
            outcome.stopped_reason = Some("round_open_limit");
            outcome.resume_ranges.extend(grouped.iter().skip(group_index).flat_map(|(_, ranges)| ranges.iter().copied()));
            break;
        }
        let Some(expected) = files.get(&file_index) else {
            outcome.open_errors += 1;
            continue;
        };
        outcome.opened_files += 1;
        let mut reader = match GuardedFile::open_reread(expected, &job.roots) {
            Ok(reader) => reader,
            Err(SkipReason::OplockNotGranted(_)) => {
                outcome.oplock_rejected += 1;
                continue;
            }
            Err(SkipReason::OplockBroken) => {
                outcome.oplock_broken += 1;
                outcome.excluded_files.push(file_index);
                continue;
            }
            Err(SkipReason::IdentityChanged | SkipReason::OutsideRoots) => {
                outcome.open_errors += 1;
                outcome.excluded_files.push(file_index);
                continue;
            }
            Err(_) => {
                outcome.open_errors += 1;
                continue;
            }
        };

        let mut file_broken = false;
        for (range_index, &range) in ranges.iter().enumerate() {
            let mut offset = range.offset;
            let end = range.offset.saturating_add(range.length);
            while offset < end {
                if !is_current(&job) {
                    outcome.stopped_reason = Some("generation_invalidated");
                    break;
                }
                let length = GUARDED_READ_BYTES.min(end - offset);
                if daily_remaining < length {
                    outcome.stopped_reason = Some("daily_read_budget");
                    break;
                }
                if miss_bytes_used.saturating_add(length) > REREAD_PLAY_REQUEST_CAP_BYTES {
                    outcome.stopped_reason = Some("play_miss_budget");
                    outcome.stop_play = true;
                    break;
                }
                if cpu_limit_reached(cpu_start) {
                    outcome.stopped_reason = Some("round_cpu_limit");
                    if offset < end {
                        outcome.resume_ranges.push(Range { file: file_index, offset, length: end - offset, grade: range.grade });
                    }
                    outcome.resume_ranges.extend(ranges.iter().skip(range_index + 1).copied());
                    outcome.resume_ranges.extend(grouped.iter().skip(group_index + 1).flat_map(|(file, ranges)| ranges.iter().map(|range| Range { file: *file, ..*range })));
                    break;
                }

                // 요청 직전에 플레이·일일 예산을 예약합니다. 일일 예산은 모든 요청 길이로 차감합니다.
                daily_remaining -= length;
                let mut stop = RereadStopCheck { generation: job.generation, generation_now: &job.generation_now, cancelled: &job.cancelled, requested_bytes: &job.requested_bytes, issued_bytes: 0 };
                let result = reader.read_at_reread(offset, length as u32, outcome.requested_bytes, &mut stop);
                outcome.requested_bytes = outcome.requested_bytes.saturating_add(stop.issued_bytes);
                if stop.issued_bytes == 0 {
                    daily_remaining = daily_remaining.saturating_add(length);
                }
                let (observation, broken) = match result {
                    ReadResult::Completed(observation) => (Some(observation), false),
                    ReadResult::Failed { reason: SkipReason::OplockBroken, observation } => (observation, true),
                    ReadResult::Failed { observation, .. } => (observation, false),
                    ReadResult::Stopped { observation, .. } => {
                        outcome.stopped_reason = Some("generation_invalidated");
                        (observation, false)
                    }
                };
                let mut skip_range_remainder = false;
                if let Some(observation) = observation {
                    outcome.cancel_wait_max_ms = outcome.cancel_wait_max_ms.max(observation.cancel_wait_ms);
                    let miss = observation.pending_at_return || observation.issue_ms >= REREAD_SYNC_MISS_MS;
                    if miss {
                        outcome.misses = outcome.misses.saturating_add(1);
                        outcome.miss_bytes = outcome.miss_bytes.saturating_add(length);
                        miss_bytes_used = miss_bytes_used.saturating_add(length);
                        outcome.had_miss = true;
                        outcome.excluded_ranges.push(Range { file: file_index, offset, length: end - offset, grade: range.grade });
                        if observation.cancel_wait_ms > REREAD_CANCEL_MAX_MS as f64 {
                            outcome.stopped_reason = Some("cancel_completion_over_100ms");
                            outcome.stop_play = true;
                        }
                        // 빗나간 조각의 나머지는 이 플레이에서 건너뜁니다.
                        skip_range_remainder = true;
                    } else if matches!(result, ReadResult::Completed(_)) {
                        outcome.cache_hits = outcome.cache_hits.saturating_add(length);
                    }
                } else if !matches!(result, ReadResult::Stopped { .. }) {
                    outcome.open_errors += 1;
                }
                if broken {
                    outcome.oplock_broken += 1;
                    outcome.excluded_files.push(file_index);
                    file_broken = true;
                    break;
                }
                if skip_range_remainder {
                    break;
                }
                if outcome.stop_play
                    || outcome.stopped_reason == Some("generation_invalidated")
                    || outcome.stopped_reason == Some("daily_read_budget")
                    || outcome.stopped_reason == Some("round_cpu_limit")
                {
                    break;
                }
                offset = offset.saturating_add(length);
            }
            if file_broken || outcome.stop_play || outcome.stopped_reason.is_some() {
                break;
            }
        }
        drop(reader); // 파일 핸들과 RH oplock 은 회차의 이 파일 읽기가 끝나면 닫습니다.
        if outcome.stop_play || outcome.stopped_reason.is_some() {
            break;
        }
    }

    let cpu_end = thread_cpu_100ns();
    if cpu_end.is_none() {
        outcome.stopped_reason = Some("thread_cpu_time_unavailable");
        outcome.stop_play = true;
    }
    finish(outcome, started, cpu_end.map(|end| end.saturating_sub(cpu_start)))
}

fn is_current(job: &RereadJob) -> bool {
    !job.cancelled.load(Ordering::Acquire) && job.generation_now.load(Ordering::Acquire) == job.generation
}

fn cpu_limit_reached(start: u64) -> bool {
    thread_cpu_100ns().map_or(true, |now| now.saturating_sub(start) >= REREAD_ROUND_CPU_MS * 10_000)
}

fn finish(mut outcome: RereadOutcome, started: Instant, cpu_100ns: Option<u64>) -> RereadOutcome {
    outcome.elapsed_ms = started.elapsed().as_millis().min(u128::from(u64::MAX)) as u64;
    if let Some(cpu) = cpu_100ns {
        outcome.thread_cpu_ms = cpu / 10_000;
    }
    outcome
}

fn thread_cpu_100ns() -> Option<u64> {
    let blank = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
    let (mut created, mut exited, mut kernel, mut user) = (blank, blank, blank, blank);
    // SAFETY: 출력 구조체들은 유효하고 자기 스레드의 의사 핸들만 조회합니다.
    (unsafe { GetThreadTimes(GetCurrentThread(), &mut created, &mut exited, &mut kernel, &mut user) } != 0).then(|| filetime_value(kernel).saturating_add(filetime_value(user)))
}

fn filetime_value(value: FILETIME) -> u64 {
    u64::from(value.dwLowDateTime) | (u64::from(value.dwHighDateTime) << 32)
}
