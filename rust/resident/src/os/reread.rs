//! 게임 중 R4 다시 읽기: 한 작업 스레드에서 회차마다 파일을 열고 닫습니다.

use super::guarded_read::GuardedFile;
use crate::constants::{
    GUARDED_READ_BYTES, REREAD_CANCEL_MAX_MS, REREAD_PLAY_OPEN_FAILURE_CAP, REREAD_PLAY_REQUEST_CAP_BYTES, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_CPU_MS, REREAD_ROUND_MAX_OPENS, REREAD_SAMPLE_EVERY_MS,
};
use crate::guarded_walk::ReadResult;
use crate::os::memory::standby_sample;
use crate::plan::{Range, SetFile};
use crate::reread_rules::StandbySample;
use crate::stop::PublishGate;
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
    /// 디스크로 간 것으로 분류한 요청의 바이트: 하루 디스크 읽기 예산에 청구하는 양입니다.
    disk_bytes: Arc<AtomicU64>,
    publish_gate: Arc<PublishGate>,
    round_gate: Arc<PublishGate>,
    daily_disk_budget: u64,
    miss_bytes_used: u64,
    open_failures_used: u32,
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
    pub open_failures: u32,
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
    current_round_gate: Option<Arc<PublishGate>>,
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
    /// 디스크로 간 요청의 바이트 (회차 도중에도 늘어남).
    pub disk_bytes: Arc<AtomicU64>,
    /// 그 가운데 하루 예산에 이미 청구한 바이트.
    pub billed_bytes: Arc<AtomicU64>,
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
        Ok(Self {
            commands,
            outcomes,
            samples,
            generation,
            cancelled: None,
            requested_bytes: None,
            current_round_gate: None,
            sampling,
            sample_generation,
            stop_sampler,
            thread: Some(worker),
            sampler: Some(sampler),
        })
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

    #[allow(clippy::too_many_arguments)] // 회차 입력을 한 구조체로 묶는 것은 이 변경 범위 밖
    pub fn start_round(
        &mut self,
        roots: Vec<String>,
        files: Vec<(usize, SetFile)>,
        ranges: Vec<Range>,
        daily_disk_budget: u64,
        miss_bytes_used: u64,
        open_failures_used: u32,
        publish_gate: Arc<PublishGate>,
    ) -> Option<RereadTicket> {
        if self.cancelled.is_some() || publish_gate.is_blocked() {
            return None;
        }
        let generation = self.generation.fetch_add(1, Ordering::AcqRel).wrapping_add(1);
        let cancelled = Arc::new(AtomicBool::new(false));
        let requested_bytes = Arc::new(AtomicU64::new(0));
        let disk_bytes = Arc::new(AtomicU64::new(0));
        let billed_bytes = Arc::new(AtomicU64::new(0));
        let round_gate = Arc::new(PublishGate::new());
        let job = RereadJob {
            generation,
            generation_now: Arc::clone(&self.generation),
            cancelled: Arc::clone(&cancelled),
            roots,
            files,
            ranges,
            requested_bytes: Arc::clone(&requested_bytes),
            disk_bytes: Arc::clone(&disk_bytes),
            publish_gate,
            round_gate: Arc::clone(&round_gate),
            daily_disk_budget,
            miss_bytes_used,
            open_failures_used,
        };
        match self.commands.try_send(Command::Run(job)) {
            Ok(()) => {
                self.cancelled = Some(cancelled);
                self.requested_bytes = Some(Arc::clone(&requested_bytes));
                self.current_round_gate = Some(round_gate);
                Some(RereadTicket { generation, requested_bytes, disk_bytes, billed_bytes })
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

    /// 진행 중인 회차를 취소합니다. 게임의 파일 감시 게이트(발행 게이트)는 닫지 않습니다: 그 게이트는 같은 게임의 다음 플레이도 쓰며,
    /// 파일 변경 알림과 서비스 멈춤만 닫습니다. 이 회차의 발행은 회차 게이트로 막습니다.
    pub fn invalidate(&mut self) {
        if let Some(gate) = self.current_round_gate.as_ref() {
            gate.block();
        }
        self.generation.fetch_add(1, Ordering::AcqRel);
        if let Some(cancelled) = self.cancelled.as_ref() {
            cancelled.store(true, Ordering::Release);
        }
    }

    /// 압박 증가 같은 일시 조건에서 현재 회차만 취소하고 다음 회차를 허용합니다.
    pub fn cancel_round(&mut self) {
        if let Some(gate) = self.current_round_gate.as_ref() {
            gate.block();
        }
        if let Some(cancelled) = self.cancelled.as_ref() {
            cancelled.store(true, Ordering::Release);
        }
    }

    pub fn try_outcome(&mut self) -> Option<RereadOutcome> {
        match self.outcomes.try_recv() {
            Ok(outcome) => {
                self.cancelled = None;
                self.requested_bytes = None;
                self.current_round_gate = None;
                Some(outcome)
            }
            Err(_) => None,
        }
    }
}

impl Drop for RereadWorker {
    fn drop(&mut self) {
        self.invalidate();
        self.stop_sampler.store(true, Ordering::Release);
        drop(self.sampler.take());
        // Windows 조회나 취소 완료가 오래 걸려도 서비스 종료를 기다리게 하지 않습니다.
        drop(self.thread.take());
    }
}

struct RereadStopCheck<'a> {
    generation: u64,
    generation_now: &'a AtomicU64,
    cancelled: &'a AtomicBool,
    requested_bytes: &'a AtomicU64,
    publish_gate: &'a PublishGate,
    round_gate: &'a PublishGate,
    issued_bytes: u64,
}

impl RereadStopCheck<'_> {
    fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire) || self.generation_now.load(Ordering::Acquire) != self.generation || self.publish_gate.is_blocked() || self.round_gate.is_blocked()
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

    fn with_read_issue(&mut self, bytes: u64, issue: &mut dyn FnMut() -> bool) -> bool {
        let RereadStopCheck { cancelled, generation_now, generation, requested_bytes, publish_gate, round_gate, issued_bytes } = self;
        publish_gate
            .while_open(|| {
                round_gate
                    .while_open(|| {
                        if cancelled.load(Ordering::Acquire) || generation_now.load(Ordering::Acquire) != *generation {
                            false
                        } else if issue() {
                            *issued_bytes = bytes;
                            requested_bytes.fetch_add(bytes, Ordering::AcqRel);
                            true
                        } else {
                            false
                        }
                    })
                    .unwrap_or(false)
            })
            .unwrap_or(false)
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

    let mut daily_remaining = job.daily_disk_budget;
    let mut round_remaining = REREAD_ROUND_CAP_BYTES;
    let mut miss_bytes_used = job.miss_bytes_used;
    let mut open_failures_used = job.open_failures_used;
    for group_index in 0..grouped.len() {
        let (file_index, ranges) = &grouped[group_index];
        let file_index = *file_index;
        if !is_current(&job) {
            outcome.stopped_reason = Some("generation_invalidated");
            break;
        }
        if open_failures_used >= REREAD_PLAY_OPEN_FAILURE_CAP {
            outcome.stopped_reason = Some("play_open_failure_limit");
            outcome.stop_play = true;
            break;
        }
        let next_request = ranges.first().map_or(0, |range| range.length.min(GUARDED_READ_BYTES));
        if miss_bytes_used.saturating_add(next_request) > REREAD_PLAY_REQUEST_CAP_BYTES {
            outcome.stopped_reason = Some("play_miss_budget");
            outcome.stop_play = true;
            break;
        }
        // 열기 요청을 내기 전부터 CPU 상한을 봅니다. oplock 거절만 반복해도 한 회차 시간을 넘기지 않습니다.
        if cpu_limit_reached(cpu_start) {
            outcome.stopped_reason = Some("round_cpu_limit");
            outcome.resume_ranges.extend(grouped.iter().skip(group_index).flat_map(|(_, ranges)| ranges.iter().copied()));
            break;
        }
        if outcome.opened_files as usize >= REREAD_ROUND_MAX_OPENS {
            outcome.stopped_reason = Some("round_open_limit");
            outcome.resume_ranges.extend(grouped.iter().skip(group_index).flat_map(|(_, ranges)| ranges.iter().copied()));
            break;
        }
        let Some(expected) = files.get(&file_index) else {
            outcome.open_errors += 1;
            if record_open_failure(&mut outcome, &mut open_failures_used) {
                outcome.stopped_reason = Some("play_open_failure_limit");
                outcome.stop_play = true;
                break;
            }
            continue;
        };
        outcome.opened_files += 1;
        let mut reader = match GuardedFile::open_reread(expected, &job.roots) {
            Ok(reader) => reader,
            Err(SkipReason::OplockNotGranted(_)) => {
                outcome.oplock_rejected += 1;
                if record_open_failure(&mut outcome, &mut open_failures_used) {
                    outcome.stopped_reason = Some("play_open_failure_limit");
                    outcome.stop_play = true;
                    break;
                }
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
                if record_open_failure(&mut outcome, &mut open_failures_used) {
                    outcome.stopped_reason = Some("play_open_failure_limit");
                    outcome.stop_play = true;
                    break;
                }
                continue;
            }
            Err(SkipReason::IoCompletionUnconfirmed) => {
                outcome.open_errors += 1;
                record_open_failure(&mut outcome, &mut open_failures_used);
                outcome.stopped_reason = Some("unconfirmed_io_completion");
                outcome.stop_play = true;
                break;
            }
            Err(_) => {
                outcome.open_errors += 1;
                if record_open_failure(&mut outcome, &mut open_failures_used) {
                    outcome.stopped_reason = Some("play_open_failure_limit");
                    outcome.stop_play = true;
                    break;
                }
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
                if cpu_limit_reached(cpu_start) {
                    outcome.stopped_reason = Some("round_cpu_limit");
                    outcome.resume_ranges.push(Range { file: file_index, offset, length: end - offset, grade: range.grade });
                    outcome.resume_ranges.extend(ranges.iter().skip(range_index + 1).copied());
                    outcome.resume_ranges.extend(grouped.iter().skip(group_index + 1).flat_map(|(file, ranges)| ranges.iter().map(|range| Range { file: *file, ..*range })));
                    break;
                }
                if round_remaining == 0 {
                    outcome.stopped_reason = Some("round_read_limit");
                    outcome.resume_ranges.push(Range { file: file_index, offset, length: end - offset, grade: range.grade });
                    outcome.resume_ranges.extend(ranges.iter().skip(range_index + 1).copied());
                    outcome.resume_ranges.extend(grouped.iter().skip(group_index + 1).flat_map(|(file, ranges)| ranges.iter().map(|range| Range { file: *file, ..*range })));
                    break;
                }
                let length = GUARDED_READ_BYTES.min(end - offset).min(round_remaining);
                if miss_bytes_used.saturating_add(length) > REREAD_PLAY_REQUEST_CAP_BYTES {
                    outcome.stopped_reason = Some("play_miss_budget");
                    outcome.stop_play = true;
                    break;
                }
                // 발행 요청 바이트를 센 값입니다. 취소 전에 장치가 처리한 읽기와 동기 완료의 실제 장치 I/O 양은 이 수치로 제한할 수 없습니다.
                round_remaining -= length;
                let mut stop = RereadStopCheck {
                    generation: job.generation,
                    generation_now: &job.generation_now,
                    cancelled: &job.cancelled,
                    requested_bytes: &job.requested_bytes,
                    publish_gate: &job.publish_gate,
                    round_gate: &job.round_gate,
                    issued_bytes: 0,
                };
                let result = reader.read_at_reread(offset, length as u32, outcome.requested_bytes, &mut stop);
                outcome.requested_bytes = outcome.requested_bytes.saturating_add(stop.issued_bytes);
                if stop.issued_bytes == 0 {
                    round_remaining = round_remaining.saturating_add(length);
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
                    let miss = !observation.cache_hit;
                    if miss {
                        outcome.misses = outcome.misses.saturating_add(1);
                        outcome.miss_bytes = outcome.miss_bytes.saturating_add(length);
                        miss_bytes_used = miss_bytes_used.saturating_add(length);
                        job.disk_bytes.fetch_add(length, Ordering::AcqRel);
                        // 하루 예산은 디스크로 간 요청에만 청구합니다: 청구할 예산이 없는 요청이 나오면 그때 멈춥니다 (캐시에서 끝난 요청은 예산과 무관).
                        if charge_disk_request(&mut daily_remaining, length) && outcome.stopped_reason.is_none() {
                            outcome.stopped_reason = Some("daily_read_budget");
                        }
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
                if reader.completion_unconfirmed() {
                    outcome.stopped_reason = Some("unconfirmed_io_completion");
                    outcome.stop_play = true;
                    break;
                }
                if skip_range_remainder {
                    break;
                }
                if outcome.stop_play
                    || outcome.stopped_reason == Some("generation_invalidated")
                    || outcome.stopped_reason == Some("round_cpu_limit")
                    || outcome.stopped_reason == Some("round_read_limit")
                {
                    break;
                }
                offset = offset.saturating_add(length);
                if round_remaining == 0 && offset < end {
                    outcome.stopped_reason = Some("round_read_limit");
                    outcome.resume_ranges.push(Range { file: file_index, offset, length: end - offset, grade: range.grade });
                    outcome.resume_ranges.extend(ranges.iter().skip(range_index + 1).copied());
                    outcome.resume_ranges.extend(grouped.iter().skip(group_index + 1).flat_map(|(file, ranges)| ranges.iter().map(|range| Range { file: *file, ..*range })));
                    break;
                }
            }
            if file_broken || outcome.stop_play || outcome.stopped_reason.is_some() {
                break;
            }
        }
        let unconfirmed = reader.close(); // 파일 핸들과 RH oplock 은 회차의 이 파일 읽기가 끝나면 닫습니다.
        if unconfirmed {
            outcome.stopped_reason = Some("unconfirmed_io_completion");
            outcome.stop_play = true;
        }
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

/// 디스크로 간 요청 하나를 하루 예산에서 청구합니다. 남은 예산이 모자라면 true: 그 요청은 이미 디스크를 읽었으므로 예산은 0 까지 내리고 회차를 멈춥니다.
fn charge_disk_request(remaining: &mut u64, length: u64) -> bool {
    let short = length > *remaining;
    *remaining = remaining.saturating_sub(length);
    short
}

fn is_current(job: &RereadJob) -> bool {
    !job.cancelled.load(Ordering::Acquire) && job.generation_now.load(Ordering::Acquire) == job.generation && !job.publish_gate.is_blocked() && !job.round_gate.is_blocked()
}

fn record_open_failure(outcome: &mut RereadOutcome, failures_used: &mut u32) -> bool {
    outcome.open_failures = outcome.open_failures.saturating_add(1);
    *failures_used = (*failures_used).saturating_add(1);
    *failures_used >= REREAD_PLAY_OPEN_FAILURE_CAP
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::stop::StopSignal;

    #[test]
    fn r4_service_stop_after_generation_check_blocks_the_actual_read_issue() {
        let signal = StopSignal::new();
        let publish_gate = Arc::new(PublishGate::new());
        signal.register_publish_gate(&publish_gate);
        let round_gate = PublishGate::new();
        let cancelled = AtomicBool::new(false);
        let generation_now = AtomicU64::new(7);
        let requested_bytes = AtomicU64::new(0);
        let mut stop = RereadStopCheck {
            generation: 7,
            generation_now: &generation_now,
            cancelled: &cancelled,
            requested_bytes: &requested_bytes,
            publish_gate: &publish_gate,
            round_gate: &round_gate,
            issued_bytes: 0,
        };
        assert_eq!(stop.should_stop(0, 4096), None, "the generation precheck passes");

        signal.stop(); // stop lands between the generation check and the real issue
        let mut read_called = false;
        let mut issue = || {
            read_called = true;
            true
        };
        assert!(!stop.with_read_issue(4096, &mut issue));
        assert!(!read_called);
        assert_eq!(requested_bytes.load(Ordering::Acquire), 0);
        assert_eq!(stop.issued_bytes, 0);
    }

    #[test]
    fn r4_only_a_disk_request_without_budget_left_stops_the_round() {
        let mut remaining = 2 * GUARDED_READ_BYTES;
        assert!(!charge_disk_request(&mut remaining, GUARDED_READ_BYTES));
        assert!(!charge_disk_request(&mut remaining, GUARDED_READ_BYTES), "예산을 딱 다 쓰는 요청은 멈추지 않음");
        assert_eq!(remaining, 0);
        assert!(charge_disk_request(&mut remaining, GUARDED_READ_BYTES), "예산이 없는데 디스크로 가는 요청이 나옴");
        assert_eq!(remaining, 0);
        let mut small = 1000;
        assert!(charge_disk_request(&mut small, GUARDED_READ_BYTES), "남은 예산보다 큰 요청");
        assert_eq!(small, 0);
    }

    fn wait_outcome(worker: &mut RereadWorker) -> RereadOutcome {
        let deadline = Instant::now() + Duration::from_secs(20);
        loop {
            if let Some(outcome) = worker.try_outcome() {
                return outcome;
            }
            assert!(Instant::now() < deadline, "회차가 끝나지 않음");
            thread::sleep(Duration::from_millis(5));
        }
    }

    #[test]
    fn r4_a_round_with_no_daily_budget_keeps_going_while_requests_end_in_the_cache() {
        let dir = std::env::temp_dir().join(format!("astercache_reread_budget_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("a.bin");
        let length = 4 * GUARDED_READ_BYTES;
        std::fs::write(&path, vec![3u8; length as usize]).unwrap();
        let (file_ref, file_length, mtime_filetime) = super::super::mapping::file_identity(&std::fs::File::open(&path).unwrap()).unwrap();
        let file = SetFile { path: path.to_string_lossy().into_owned(), file_ref, length: file_length, mtime_filetime, in_roots: true, hold: true };
        let roots = vec![crate::plan::normalize_path(&dir.to_string_lossy())];

        let mut worker = RereadWorker::spawn(Instant::now()).unwrap();
        let ranges = vec![Range { file: 0, offset: 0, length, grade: 0 }];
        let ticket = worker.start_round(roots, vec![(0, file)], ranges, 0, 0, 0, Arc::new(PublishGate::new())).expect("회차를 시작함");
        let outcome = wait_outcome(&mut worker);
        let opened = outcome.opened_files == 1 && outcome.open_failures == 0 && outcome.open_errors == 0; // 볼륨이 RH 를 주지 않으면 건너뜀
        if opened && outcome.misses == 0 {
            // 방금 쓴 파일은 캐시에 있어 요청이 캐시에서 끝납니다: 예산 0 이어도 끝까지 읽고 청구할 것이 없음
            assert_eq!(outcome.cache_hits, length);
            assert_eq!(outcome.stopped_reason, None);
            assert_eq!(ticket.disk_bytes.load(Ordering::Acquire), 0);
            assert_eq!(ticket.requested_bytes.load(Ordering::Acquire), length);
        } else if outcome.misses > 0 {
            // 이 PC 에서 캐시에 없었다면 디스크로 간 요청에서 멈추고 그 바이트만 청구 대상
            assert_eq!(outcome.stopped_reason, Some("daily_read_budget"));
            assert_eq!(ticket.disk_bytes.load(Ordering::Acquire), outcome.miss_bytes);
        }
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn r4_cancelling_a_round_at_play_end_leaves_the_game_file_watch_gate_open_for_the_next_play() {
        let mut worker = RereadWorker::spawn(Instant::now()).unwrap();
        let game_gate = Arc::new(PublishGate::new());
        worker.start_round(Vec::new(), Vec::new(), Vec::new(), 0, 0, 0, Arc::clone(&game_gate)).expect("첫 플레이의 회차");
        worker.invalidate(); // 회차 도중 게임이 끝남
        assert!(!game_gate.is_blocked(), "플레이 취소가 게임의 파일 감시 게이트를 닫으면 같은 게임의 다음 플레이가 막힘");
        wait_outcome(&mut worker);

        // 같은 게임의 다음 플레이: 같은 게이트로 새 회차를 시작할 수 있음
        assert!(worker.start_round(Vec::new(), Vec::new(), Vec::new(), 0, 0, 0, Arc::clone(&game_gate)).is_some());
        wait_outcome(&mut worker);

        // 파일 변경 알림이 닫은 게이트는 여전히 새 회차를 막음
        game_gate.block();
        assert!(worker.start_round(Vec::new(), Vec::new(), Vec::new(), 0, 0, 0, game_gate).is_none());
    }

    #[test]
    fn r4_open_errors_and_oplock_refusals_share_the_play_failure_cap() {
        let mut outcome = RereadOutcome::default();
        let mut failures_used = REREAD_PLAY_OPEN_FAILURE_CAP - 2;
        assert!(!record_open_failure(&mut outcome, &mut failures_used));
        assert!(record_open_failure(&mut outcome, &mut failures_used));
        assert_eq!(outcome.open_failures, 2);
        assert_eq!(failures_used, REREAD_PLAY_OPEN_FAILURE_CAP);
    }
}
