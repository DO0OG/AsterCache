//! 게임 중 R4 다시 읽기: 한 작업 스레드에서 회차마다 파일을 열고 닫습니다.

use super::guarded_read::GuardedFile;
use crate::constants::{
    GUARDED_READ_BYTES, REREAD_CANCEL_MAX_MS, REREAD_PLAY_OPEN_FAILURE_CAP, REREAD_ROUND_CAP_BYTES, REREAD_ROUND_CPU_MS, REREAD_ROUND_MAX_OPENS, REREAD_SAMPLE_BYTES, REREAD_SAMPLE_EVERY_MS,
};
use crate::guarded_walk::{ReadObservation, ReadResult};
use crate::guarded_walk::{SkipReason, StopCheck, StopReason};
use crate::os::memory::standby_sample;
use crate::plan::{Range, SetFile};
use crate::reread_rules::{update_miss_streak, BoundarySearch, Intervals, StandbySample};
use crate::stop::PublishGate;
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
    Run(Box<RereadJob>),
    Stop,
}

struct RereadJob {
    generation: u64,
    generation_now: Arc<AtomicU64>,
    cancelled: Arc<AtomicBool>,
    roots: Vec<String>,
    files: Vec<(usize, SetFile)>,
    ranges: Vec<Range>,
    /// 밀려난 경계를 찾는 작업이면 순번 오름차순의 후보 범위(`ranges` 는 비어 있음). 일반 회차에서는 비어 있습니다.
    search_candidates: Vec<Range>,
    requested_bytes: Arc<AtomicU64>,
    /// 디스크로 간 것으로 분류한 요청의 바이트: 하루 디스크 읽기 예산에 청구하는 양입니다.
    disk_bytes: Arc<AtomicU64>,
    publish_gate: Arc<PublishGate>,
    round_gate: Arc<PublishGate>,
    daily_disk_budget: u64,
    miss_bytes_used: u64,
    /// 최근 구간에 적중으로 확인되지 않은 요청 길이의 합이 넘으면 안 되는 상한: 게임이 실행 중이 아닐 때는 1 MiB 입니다. 게임 중에는 시간 한도를 쓰므로 `u64::MAX` 입니다.
    miss_cap_bytes: u64,
    /// 게임 중 캐시 유지의 미스 시간 한도에서 이 회차가 쓸 수 있는 시간(ms). 게임이 실행 중이 아닐 때는 None (바이트 상한을 씀).
    miss_time_ms: Option<u64>,
    /// 연속 미스 범위가 `REREAD_SURGE_MISS_RANGES` 개 나오면 회차를 멈추고 엔진이 경계를 찾게 해도 되는가(엔진이 정함). 거짓이면 미스가 난 범위만 제외하고 계속 읽습니다.
    stop_on_surge: bool,
    open_failures_used: u32,
    /// 확인 뒤 재사용량이 0 인 범위: 이 범위의 느린 완료(판정 보류·미확인)는 미스로 보지 않고 그 범위의 나머지만 이번 회차에서 건너뜁니다.
    zero_reuse: Intervals,
}

/// 요청 하나의 미스 시간 청구량(ms): 요청을 낸 때부터 완료를 확인했거나 확인을 포기한 때까지를 모든 반환 경로에서 한 번 잰 값이며 최소 1 ms 입니다.
/// 읽기 호출이 오류로 늦게 돌아온 경우, 대기 실패, 중단 뒤 취소 완료를 기다린 경우도 호출 전체의 경과 시간이라 빠지지 않고, 정상 완료 경로의 취소 대기도 두 번 세지 않습니다.
fn miss_time_charge_ms(call: Duration) -> u64 {
    (call.as_secs_f64() * 1000.0).ceil().max(1.0) as u64
}

/// 요청 완료 시간 분포의 칸 번호: 0.1 ms 미만, 0.1~1, 1~10, 10~100, 100 ms 이상.
fn completion_bucket(elapsed_ms: f64) -> usize {
    [0.1, 1.0, 10.0, 100.0].iter().position(|limit| elapsed_ms < *limit).unwrap_or(4)
}

/// 읽기 관측 하나를 요청 통계에 셉니다: 완료 시간 분포(반환 때 대기 중이었는지로 나눔)와, 적중으로 확인되지 않은 요청의 표본·본문 수.
fn note_request_stats(outcome: &mut RereadOutcome, observation: &ReadObservation, sample: bool) {
    outcome.completion_buckets[usize::from(observation.pending_at_return)][completion_bucket(observation.elapsed_ms)] += 1;
    if !observation.cache_hit {
        if sample {
            outcome.unconfirmed_samples = outcome.unconfirmed_samples.saturating_add(1);
        } else {
            outcome.unconfirmed_bodies = outcome.unconfirmed_bodies.saturating_add(1);
        }
    }
}

#[derive(Debug, Default)]
pub struct RereadOutcome {
    pub generation: u64,
    pub requested_bytes: u64,
    pub miss_bytes: u64,
    pub misses: u32,
    /// 반환 때 대기 중이거나 오류·짧은 읽기여서 캐시 적중으로 확인되지 않은 요청 수.
    pub unconfirmed_requests: u32,
    /// 그 가운데 판정 보류(캐시 적중 기준은 넘었지만 1 ms 미만에 완료)로 센 표본 수.
    pub undecided_samples: u32,
    /// 미확인이었지만 분류 시점에 완료돼 있어 같은 범위의 다른 위치에서 표본을 한 번 더 읽은 횟수와, 그중 적중이 확인돼 범위를 계속 읽은 횟수.
    pub rechecks: u32,
    pub rechecks_survived: u32,
    /// 판정 보류를 받은 범위의 (파일 번호, 시작 오프셋): 제외하지 않고 엔진이 연속 횟수를 셉니다.
    pub undecided_ranges: Vec<Range>,
    /// 표본이 캐시 적중으로 확인된 범위의 (파일 번호, 시작 오프셋): 연속 판정 보류 횟수를 되돌립니다.
    pub confirmed_ranges: Vec<(usize, u64)>,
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
    /// 이 회차가 실제로 처리한 구간: 끝까지 읽었거나 미스·판정 보류로 나머지를 건너뛴 범위입니다. 한도로 멈춘 범위는 읽은 앞부분만 들어갑니다. 엔진이 한 바퀴의 이어 읽을 구간을 셀 때 씁니다.
    pub processed_ranges: Vec<Range>,
    /// 캐시 적중이 확인돼 읽은 범위(읽은 부분만): 엔진이 마지막으로 캐시에 있다고 확인된 순번을 새로 줍니다.
    pub hit_ranges: Vec<Range>,
    /// 연속으로 `REREAD_SURGE_MISS_RANGES` 개 범위에서 캐시 미스가 나와 이 회차의 나머지 읽기를 멈췄는가.
    pub surge: bool,
    /// 밀려난 경계 찾기 작업이었는가, 읽은 표본 수, 경계보다 오래돼 제외할 후보 범위.
    pub searched: bool,
    pub search_steps: u32,
    pub search_excluded: Vec<Range>,
    pub stopped_reason: Option<&'static str>,
    pub stop_play: bool,
    pub had_miss: bool,
    /// 디스크로 간 요청이 남은 하루 예산을 넘겼는가: 취소 같은 다른 멈춤 사유와 따로 보존해 압박이 풀려도 다시 발행하지 않게 합니다.
    pub budget_exhausted: bool,
    /// 미스 시간 한도로 돈 회차(게임 중)인가: 취소 지연과 요청 길이 합계로는 일시 중지하지 않습니다.
    pub time_budgeted: bool,
    /// 이 회차가 미스 시간 한도에서 청구한 시간(ms).
    pub charged_ms: u64,
    /// 적중으로 확인되지 않은 요청 수를 표본(4 KiB)과 본문 요청으로 나눈 값.
    pub unconfirmed_samples: u32,
    pub unconfirmed_bodies: u32,
    /// 모든 요청의 완료 시간 분포: [반환 때 대기 중이 아니었음, 대기 중이었음][0.1 ms 미만, 0.1~1, 1~10, 10~100, 100 ms 이상].
    pub completion_buckets: [[u32; 5]; 2],
    /// 연속 미스 범위가 나왔지만 경계 찾기를 하지 않는 때라 회차를 멈추지 않고 계속 읽은 횟수.
    pub surge_continued: u32,
    /// 확인 뒤 재사용량이 0 인 범위에서 느리게 끝나 그 범위의 나머지만 건너뛴 횟수와, 그 요청들이 미스 시간 한도에서 청구한 시간(ms).
    pub zero_reuse_skips: u32,
    pub zero_reuse_charged_ms: u64,
    /// 그렇게 건너뛴 범위: 엔진이 같은 범위에서 되풀이되면 기존 판정으로 돌아가는 데 씁니다.
    pub zero_reuse_ranges: Vec<Range>,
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
                        let result = run_round(*job);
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

    /// 엔진 주기보다 빠른 R4 표본을 한꺼번에 꺼냅니다.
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

    /// 게임 중 회차: 미스 요청 길이 합계 대신 미스 시간 한도(`miss_time_ms`, 이 회차가 쓸 수 있는 시간)로 돕니다.
    /// `stop_on_surge`(경계 찾기 허용 여부)가 거짓이면 연속 미스 범위가 나와도 회차를 멈추지 않고 미스가 난 범위만 제외하며 계속 읽습니다.
    #[allow(clippy::too_many_arguments)] // 회차 입력을 한 구조체로 묶는 것은 이 변경 범위 밖
    pub fn start_round(
        &mut self,
        roots: Vec<String>,
        files: Vec<(usize, SetFile)>,
        ranges: Vec<Range>,
        search_candidates: Vec<Range>,
        daily_disk_budget: u64,
        miss_time_ms: u64,
        stop_on_surge: bool,
        open_failures_used: u32,
        publish_gate: Arc<PublishGate>,
    ) -> Option<RereadTicket> {
        self.start_job(roots, files, ranges, search_candidates, daily_disk_budget, (0, u64::MAX, Some(miss_time_ms)), stop_on_surge, open_failures_used, publish_gate, Intervals::default())
    }

    /// `start_round` 와 같고, 확인 뒤 재사용량이 0 인 범위(`zero_reuse`)의 느린 완료를 미스로 보지 않게 합니다.
    #[allow(clippy::too_many_arguments)] // `start_round` 와 같은 입력에 확인 뒤 재사용량이 0 인 범위만 더한 것
    pub fn start_round_with_reuse(
        &mut self,
        roots: Vec<String>,
        files: Vec<(usize, SetFile)>,
        ranges: Vec<Range>,
        search_candidates: Vec<Range>,
        daily_disk_budget: u64,
        miss_time_ms: u64,
        stop_on_surge: bool,
        open_failures_used: u32,
        publish_gate: Arc<PublishGate>,
        zero_reuse: Intervals,
    ) -> Option<RereadTicket> {
        self.start_job(roots, files, ranges, search_candidates, daily_disk_budget, (0, u64::MAX, Some(miss_time_ms)), stop_on_surge, open_failures_used, publish_gate, zero_reuse)
    }

    /// 최근 구간의 캐시 미스 요청 바이트 상한(`miss_cap_bytes`)으로 도는 회차입니다 (게임이 실행 중이 아닐 때의 유지가 씀).
    /// 확인 뒤 재사용량이 0 인 범위(`zero_reuse`)의 느린 완료는 게임 중과 같이 미스로 보지 않습니다.
    #[allow(clippy::too_many_arguments)] // 회차 입력을 한 구조체로 묶는 것은 이 변경 범위 밖
    pub fn start_round_capped(
        &mut self,
        roots: Vec<String>,
        files: Vec<(usize, SetFile)>,
        ranges: Vec<Range>,
        search_candidates: Vec<Range>,
        daily_disk_budget: u64,
        miss_bytes_used: u64,
        miss_cap_bytes: u64,
        open_failures_used: u32,
        publish_gate: Arc<PublishGate>,
        zero_reuse: Intervals,
    ) -> Option<RereadTicket> {
        self.start_job(roots, files, ranges, search_candidates, daily_disk_budget, (miss_bytes_used, miss_cap_bytes, None), true, open_failures_used, publish_gate, zero_reuse)
    }

    /// 회차 작업을 만들어 작업 스레드에 맡깁니다. `miss_limits` 는 (최근 미스 요청 바이트, 그 상한, 이 회차가 쓸 수 있는 미스 시간 한도)입니다.
    #[allow(clippy::too_many_arguments)] // 게임 중과 게임이 없을 때가 함께 쓰는 입력이라 이 변경 범위에서 묶지 않음
    fn start_job(
        &mut self,
        roots: Vec<String>,
        files: Vec<(usize, SetFile)>,
        ranges: Vec<Range>,
        search_candidates: Vec<Range>,
        daily_disk_budget: u64,
        miss_limits: (u64, u64, Option<u64>),
        stop_on_surge: bool,
        open_failures_used: u32,
        publish_gate: Arc<PublishGate>,
        zero_reuse: Intervals,
    ) -> Option<RereadTicket> {
        if self.cancelled.is_some() || publish_gate.is_blocked() {
            return None;
        }
        let (miss_bytes_used, miss_cap_bytes, miss_time_ms) = miss_limits;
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
            search_candidates,
            requested_bytes: Arc::clone(&requested_bytes),
            disk_bytes: Arc::clone(&disk_bytes),
            publish_gate,
            round_gate: Arc::clone(&round_gate),
            daily_disk_budget,
            miss_bytes_used,
            miss_cap_bytes,
            miss_time_ms,
            stop_on_surge,
            open_failures_used,
            zero_reuse,
        };
        match self.commands.try_send(Command::Run(Box::new(job))) {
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
            Err(TryRecvError::Empty) => None,
            Err(TryRecvError::Disconnected) => {
                // 작업 스레드가 결과를 보내기 전에 끝났습니다: 진행 중이던 회차를 중단 결과로 돌려줘 엔진이 티켓과 한 바퀴 상태를 정리하게 합니다.
                let requested = self.requested_bytes.take().map_or(0, |value| value.load(Ordering::Acquire));
                self.cancelled.take()?;
                self.current_round_gate = None;
                Some(RereadOutcome {
                    generation: self.generation.load(Ordering::Acquire),
                    requested_bytes: requested,
                    stopped_reason: Some("worker_thread_ended"),
                    stop_play: true,
                    ..RereadOutcome::default()
                })
            }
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
    disk_bytes: &'a AtomicU64,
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

    fn on_disk_read(&mut self, bytes: u64) {
        self.disk_bytes.fetch_add(bytes, Ordering::AcqRel);
    }

    fn with_read_issue(&mut self, bytes: u64, issue: &mut dyn FnMut() -> bool) -> bool {
        let RereadStopCheck { cancelled, generation_now, generation, requested_bytes, publish_gate, round_gate, issued_bytes, .. } = self;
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

/// 한 회차에서 범위를 읽는 동안 이어지는 값.
struct RoundCtx<'a> {
    job: &'a RereadJob,
    cpu_start: u64,
    daily_remaining: u64,
    round_remaining: u64,
    miss_bytes_used: u64,
    /// 이 회차가 더 쓸 수 있는 미스 시간(ms): 게임 중에만 뜻이 있고, 0 이 되면 회차를 멈춥니다.
    time_remaining_ms: u64,
}

/// 범위 하나를 읽은 결과: 다음 범위로 가거나, 한도에 걸려 (읽지 못한 부분과) 이어 읽기를 남기거나, 파일을 더 읽을 수 없음.
enum RangeEnd {
    Done,
    Limit(Option<Range>),
    FileBroken,
}

/// 다시 읽기 요청을 내는 쪽: 실제로는 `GuardedFile` 이고 테스트에서는 판정 순서를 정해 주는 대역을 씁니다.
trait RereadSource {
    fn read(&mut self, offset: u64, length: u32, processed: u64, stop: &mut RereadStopCheck) -> ReadResult;
    fn completion_unconfirmed(&self) -> bool;
    /// 파일을 닫고, 입출력 완료를 확인하지 못했으면 true.
    fn close(self: Box<Self>) -> bool;
}

/// 파일 하나를 열어 다시 읽기 요청을 내는 쪽을 돌려주는 함수: 실제로는 `GuardedFile::open_reread` 이고 테스트에서는 대역을 돌려줍니다.
type OpenSource<'a> = dyn FnMut(&SetFile, &[String]) -> Result<Box<dyn RereadSource>, SkipReason> + 'a;

fn open_guarded(expected: &SetFile, roots: &[String]) -> Result<Box<dyn RereadSource>, SkipReason> {
    GuardedFile::open_reread(expected, roots).map(|file| Box::new(file) as Box<dyn RereadSource>)
}

impl RereadSource for GuardedFile {
    fn read(&mut self, offset: u64, length: u32, processed: u64, stop: &mut RereadStopCheck) -> ReadResult {
        self.read_at_reread(offset, length, processed, stop)
    }

    fn completion_unconfirmed(&self) -> bool {
        GuardedFile::completion_unconfirmed(self)
    }

    fn close(self: Box<Self>) -> bool {
        GuardedFile::close(*self)
    }
}

/// 범위 하나를 읽습니다. 범위마다 그 회차의 최종 판정(적중이 확인됨, 판정 보류)을 한 번만 `outcome` 에 남깁니다.
fn read_range(ctx: &mut RoundCtx, outcome: &mut RereadOutcome, reader: &mut dyn RereadSource, file_index: usize, range: Range) -> RangeEnd {
    let job = ctx.job;
    let mut offset = range.offset;
    let end = range.offset.saturating_add(range.length);
    // 범위마다 먼저 4 KiB 표본 하나를 읽어 캐시에 있는지 봅니다: 없으면 그 범위는 더 읽지 않아 디스크로 가는 바이트가 표본 하나로 끝납니다.
    let mut sampled = end - offset <= REREAD_SAMPLE_BYTES;
    // 첫 표본이 완료는 됐지만 미확인이면 범위의 마지막 페이지에서 한 번 더 읽어 확인합니다(같은 자리는 방금 읽은 페이지라 구별되지 않음).
    let recheck_offset = recheck_sample_offset(offset, end);
    let mut recheck_pending = false;
    // 재확인을 위해 거둔 첫 표본의 제외: 둘째 표본을 발행하지 못하면 되돌립니다.
    let mut held_exclusion: Option<Range> = None;
    let (mut range_hit, mut range_undecided, mut range_missed) = (false, false, false);
    // 미스·판정 보류·확인 뒤 재사용량 0 의 느린 완료로 이 범위의 나머지를 건너뛰었는가: 건너뛴 범위는 이 한 바퀴에서 처리한 것으로 셉니다.
    let mut range_skipped = false;
    let zero_reuse = job.zero_reuse.contains(file_index, range.offset);
    let mut result_end = RangeEnd::Done;
    while offset < end {
        if !is_current(job) {
            outcome.stopped_reason = Some("generation_invalidated");
            break;
        }
        let remaining_here = Some(Range { file: file_index, offset, length: end - offset, grade: range.grade });
        if cpu_limit_reached(ctx.cpu_start) {
            outcome.stopped_reason = Some("round_cpu_limit");
            result_end = RangeEnd::Limit(remaining_here);
            break;
        }
        if ctx.round_remaining == 0 {
            outcome.stopped_reason = Some("round_read_limit");
            result_end = RangeEnd::Limit(remaining_here);
            break;
        }
        let sampling = !sampled;
        let length = if sampling { REREAD_SAMPLE_BYTES } else { GUARDED_READ_BYTES.min(end - offset).min(ctx.round_remaining) };
        if ctx.miss_bytes_used.saturating_add(length) > job.miss_cap_bytes {
            outcome.stopped_reason = Some("play_miss_budget");
            outcome.stop_play = true;
            break;
        }
        // 하루 상한에 남은 양보다 긴 요청은 내기 전에 막습니다: 디스크 전체 상한을 한 요청 길이만큼 넘기지 않게 하며, 남은 양이 0 이면 어떤 요청도 내지 않습니다.
        if length > ctx.daily_remaining {
            outcome.budget_exhausted = true;
            if outcome.stopped_reason.is_none() {
                outcome.stopped_reason = Some("daily_read_budget");
            }
            break;
        }
        // 요청 전 하루 잔여량 검사 뒤에, 게임 중에는 미스 시간 한도가 0 이 되면 이 회차를 멈춥니다: 다음 요청이 캐시 미스일 수 있어 디스크에 머무는 시간을 더 청구할 수 없습니다.
        if job.miss_time_ms.is_some() && ctx.time_remaining_ms == 0 {
            outcome.stopped_reason = Some("miss_time_budget");
            result_end = RangeEnd::Limit(remaining_here);
            break;
        }
        // 발행 요청 바이트를 센 값입니다. 취소 전에 장치가 처리한 읽기와 동기 완료의 실제 장치 I/O 양은 이 수치로 제한할 수 없습니다.
        ctx.round_remaining -= length;
        let mut stop = RereadStopCheck {
            generation: job.generation,
            generation_now: &job.generation_now,
            cancelled: &job.cancelled,
            requested_bytes: &job.requested_bytes,
            disk_bytes: &job.disk_bytes,
            publish_gate: &job.publish_gate,
            round_gate: &job.round_gate,
            issued_bytes: 0,
        };
        let read_offset = if recheck_pending { recheck_offset.unwrap_or(offset) } else { offset };
        let call_started = Instant::now();
        let result = reader.read(read_offset, length as u32, outcome.requested_bytes, &mut stop);
        let call_elapsed = call_started.elapsed();
        outcome.requested_bytes = outcome.requested_bytes.saturating_add(stop.issued_bytes);
        if stop.issued_bytes == 0 {
            ctx.round_remaining = ctx.round_remaining.saturating_add(length);
        }
        let broken = matches!(result, ReadResult::Failed { reason: SkipReason::OplockBroken, .. });
        if matches!(result, ReadResult::Stopped { .. }) {
            outcome.stopped_reason = Some("generation_invalidated");
        }
        // 재확인은 둘째 표본을 실제로 발행했을 때만 센고, 그 결과로만 제외 여부를 정합니다.
        let second_sample = recheck_pending && stop.issued_bytes > 0;
        if second_sample {
            recheck_pending = false;
            held_exclusion = None;
            outcome.rechecks += 1;
        }
        // 요청한 길이만큼 성공하고 캐시 적중으로 판정된 것만 적중입니다. 오류·짧은 읽기·중단은 관측값이 적중이어도 확인되지 않은 요청으로 셉니다.
        let observation = confirmed_or_unconfirmed(&result, stop.issued_bytes > 0);
        let mut request_charge = 0u64;
        if let Some(observed) = observation.as_ref() {
            note_request_stats(outcome, observed, sampling || length <= REREAD_SAMPLE_BYTES);
            if !observed.cache_hit {
                // 적중으로 확인되지 않은 요청(미확인·판정 보류·경계 찾기 표본 포함)마다 디스크에 머문 시간을 청구합니다.
                let charge = miss_time_charge_ms(call_elapsed);
                request_charge = charge;
                outcome.charged_ms = outcome.charged_ms.saturating_add(charge);
                ctx.time_remaining_ms = ctx.time_remaining_ms.saturating_sub(charge);
            }
        }
        // 적중으로 분류됐다가 오류·짧은 읽기로 확인되지 않은 요청이 된 것은 읽기 도구가 디스크 바이트로 세지 않았으므로, 하루 잔여량에서 빼는 것과 같은 분류로 장부에도 청구되게 여기서 더합니다.
        if observation.as_ref().is_some_and(|o| !o.cache_hit) {
            let counted_as_disk = match &result {
                ReadResult::Completed(o) | ReadResult::Failed { observation: Some(o), .. } | ReadResult::Stopped { observation: Some(o), .. } => !o.cache_hit,
                _ => false,
            };
            if !counted_as_disk {
                stop.on_disk_read(length);
            }
        }
        let mut skip_range_remainder = false;
        let mut start_recheck = false;
        if let Some(observation) = observation {
            let missed_range = Range { file: file_index, offset, length: end - offset, grade: range.grade };
            let (excluded_before, undecided_before) = (outcome.excluded_ranges.len(), outcome.undecided_samples);
            skip_range_remainder = account_observation(outcome, &mut ctx.daily_remaining, &mut ctx.miss_bytes_used, &observation, !sampling, length, missed_range);
            range_hit |= observation.cache_hit;
            if zero_reuse && !observation.cache_hit && (observation.undecided || observation.pending_at_return) {
                // 확인 뒤 재사용량이 0 인 범위의 느린 완료: 캐시에서 밀려났다는 근거가 없으므로 미스로 보지 않고 이 범위의 나머지만 건너뜁니다.
                // 요청 바이트와 시간은 위에서 이미 청구했고, 제외 목록·판정 보류 횟수·재확인에는 반영하지 않으므로 집계를 되돌립니다.
                outcome.excluded_ranges.truncate(excluded_before);
                outcome.undecided_samples = undecided_before;
                outcome.zero_reuse_skips = outcome.zero_reuse_skips.saturating_add(1);
                outcome.zero_reuse_charged_ms = outcome.zero_reuse_charged_ms.saturating_add(request_charge);
                outcome.zero_reuse_ranges.push(Range { file: file_index, offset: range.offset, length: range.length, grade: range.grade });
                skip_range_remainder = true;
            } else {
                range_missed |= skip_range_remainder && !observation.undecided;
                range_undecided |= observation.undecided;
                if second_sample {
                    finish_recheck(outcome, skip_range_remainder);
                } else if sampling && !recheck_pending {
                    held_exclusion = begin_recheck(outcome, &observation, skip_range_remainder, recheck_offset.is_some());
                    start_recheck = held_exclusion.is_some();
                    skip_range_remainder &= !start_recheck;
                }
            }
        } else if !matches!(result, ReadResult::Stopped { .. }) {
            outcome.open_errors += 1;
        }
        if broken {
            outcome.oplock_broken += 1;
            outcome.excluded_files.push(file_index);
            result_end = RangeEnd::FileBroken;
            break;
        }
        if reader.completion_unconfirmed() {
            outcome.stopped_reason = Some("unconfirmed_io_completion");
            outcome.stop_play = true;
            break;
        }
        if skip_range_remainder {
            range_skipped = true;
            break;
        }
        if outcome.stop_play || outcome.stopped_reason == Some("generation_invalidated") || outcome.stopped_reason == Some("round_cpu_limit") || outcome.stopped_reason == Some("round_read_limit") {
            break;
        }
        if start_recheck {
            recheck_pending = true;
            ctx.round_remaining = ctx.round_remaining.saturating_add(length);
            continue;
        }
        if sampling {
            // 표본이 캐시에 있었음: 같은 위치부터 범위를 1 MiB 씩 읽습니다 (표본 바이트는 회차 한도에서 돌려줌).
            sampled = true;
            ctx.round_remaining = ctx.round_remaining.saturating_add(length);
            continue;
        }
        offset = offset.saturating_add(length);
        if ctx.round_remaining == 0 && offset < end {
            outcome.stopped_reason = Some("round_read_limit");
            result_end = RangeEnd::Limit(Some(Range { file: file_index, offset, length: end - offset, grade: range.grade }));
            break;
        }
    }
    // 둘째 표본을 발행하기 전에 멈췄으면 첫 표본의 판정(제외)이 유지됩니다.
    if let Some(held) = held_exclusion {
        outcome.excluded_ranges.push(held);
    }
    // 이 회차가 처리한 구간: 건너뛴 범위는 전체, 그 밖에는 읽은 앞부분입니다 (한도로 멈춘 나머지는 `resume_ranges` 로 돌려줍니다).
    let processed_end = if range_skipped { end } else { offset.min(end) };
    if processed_end > range.offset {
        outcome.processed_ranges.push(Range { file: file_index, offset: range.offset, length: processed_end - range.offset, grade: range.grade });
    }
    // 범위 전체를 적중으로 읽었을 때만 순번을 새로 받습니다: 일부만 읽었거나 재확인 표본만 적중한 범위는 옛 순번을 유지합니다.
    if range_hit && !range_undecided && !range_missed && offset >= end {
        outcome.hit_ranges.push(range);
    }
    settle_range(outcome, range, range_hit, range_undecided);
    result_end
}

/// 범위마다 회차의 최종 판정을 한 번만 남깁니다: 판정 보류가 한 번이라도 있었으면 보류, 아니고 적중이 확인됐으면 연속 보류 횟수를 되돌리는 적중.
fn settle_range(outcome: &mut RereadOutcome, range: Range, hit: bool, undecided: bool) {
    if undecided {
        outcome.undecided_ranges.push(range);
    } else if hit {
        outcome.confirmed_ranges.push((range.file, range.offset));
    }
}

fn run_round(job: RereadJob) -> RereadOutcome {
    run_round_with(job, &mut open_guarded)
}

fn run_round_with(mut job: RereadJob, open: &mut OpenSource) -> RereadOutcome {
    let mut outcome = RereadOutcome { generation: job.generation, time_budgeted: job.miss_time_ms.is_some(), ..RereadOutcome::default() };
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
    let mut time_remaining = job.miss_time_ms.unwrap_or(0);
    let mut open_failures_used = job.open_failures_used;
    if !job.search_candidates.is_empty() {
        search_boundary(&job, &files, &mut outcome, cpu_start, open, [&mut daily_remaining, &mut round_remaining, &mut miss_bytes_used, &mut time_remaining], &mut open_failures_used);
    }
    // 연속으로 캐시 미스가 난 범위의 수: 적중이거나 판정 보류인 범위가 나오면 처음부터 다시 셉니다.
    let mut consecutive_miss_ranges = 0u32;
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
        // 이 파일의 첫 요청 길이: 4 KiB 보다 긴 범위는 4 KiB 표본부터, 그보다 짧은 범위는 범위 전체를 한 번에 읽습니다 (`read_range` 와 같은 계산).
        let next_request = ranges.first().map_or(0, |range| if range.length > REREAD_SAMPLE_BYTES { REREAD_SAMPLE_BYTES } else { range.length.min(GUARDED_READ_BYTES) });
        if miss_bytes_used.saturating_add(next_request) > job.miss_cap_bytes {
            outcome.stopped_reason = Some("play_miss_budget");
            outcome.stop_play = true;
            break;
        }
        if job.miss_time_ms.is_some() && time_remaining == 0 {
            outcome.stopped_reason = Some("miss_time_budget");
            outcome.resume_ranges.extend(grouped.iter().skip(group_index).flat_map(|(_, ranges)| ranges.iter().copied()));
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
            // 열 수 없는 파일의 범위는 이 한 바퀴에서 건너뛴 것으로 셉니다: 같은 파일의 열기 실패만 되풀이돼 한 바퀴가 끝나지 않는 일을 막습니다.
            outcome.processed_ranges.extend(ranges.iter().copied());
            if record_open_failure(&mut outcome, &mut open_failures_used) {
                outcome.stopped_reason = Some("play_open_failure_limit");
                outcome.stop_play = true;
                break;
            }
            continue;
        };
        outcome.opened_files += 1;
        let mut reader = match open(expected, &job.roots) {
            Ok(reader) => reader,
            Err(reason) => {
                // 열기에 실패한 파일의 범위는 이 한 바퀴에서 건너뛴 것으로 셉니다. 메모리 부족이나 입출력 완료 미확인으로 멈추는 경우는 다음에 다시 시도합니다.
                if !matches!(reason, SkipReason::OutOfMemory | SkipReason::IoCompletionUnconfirmed) {
                    outcome.processed_ranges.extend(ranges.iter().copied());
                }
                if handle_open_error(&mut outcome, &mut open_failures_used, &reason, file_index) {
                    break;
                }
                continue;
            }
        };

        for (range_index, &range) in ranges.iter().enumerate() {
            let mut ctx = RoundCtx { job: &job, cpu_start, daily_remaining, round_remaining, miss_bytes_used, time_remaining_ms: time_remaining };
            let excluded_before = outcome.excluded_ranges.len();
            let mut end = read_range(&mut ctx, &mut outcome, reader.as_mut(), file_index, range);
            (daily_remaining, round_remaining, miss_bytes_used, time_remaining) = (ctx.daily_remaining, ctx.round_remaining, ctx.miss_bytes_used, ctx.time_remaining_ms);
            let (streak, surge) = update_miss_streak(consecutive_miss_ranges, outcome.excluded_ranges.len() > excluded_before);
            consecutive_miss_ranges = streak;
            if surge && !job.stop_on_surge {
                // 경계 찾기를 하지 않을 때입니다: 미스가 난 범위만 제외하고 이 회차를 계속 읽습니다.
                outcome.surge_continued = outcome.surge_continued.saturating_add(1);
                consecutive_miss_ranges = 0;
            } else if surge && matches!(end, RangeEnd::Done | RangeEnd::FileBroken) && outcome.stopped_reason.is_none() && !outcome.stop_play {
                // 메모리가 급증해 예열한 범위가 밀려나는 중입니다: 나머지 범위는 다음 회차로 넘기고 엔진이 경계를 찾게 합니다.
                outcome.surge = true;
                outcome.stopped_reason = Some("consecutive_miss_ranges");
                end = RangeEnd::Limit(None);
            }
            if let RangeEnd::Limit(remaining) = &end {
                // 한도에 걸려 읽지 못한 부분과 뒤의 범위는 다음 회차에서 이어 읽습니다.
                outcome.resume_ranges.extend(remaining.iter().copied());
                outcome.resume_ranges.extend(ranges.iter().skip(range_index + 1).copied());
                outcome.resume_ranges.extend(grouped.iter().skip(group_index + 1).flat_map(|(file, ranges)| ranges.iter().map(|range| Range { file: *file, ..*range })));
            }
            let file_broken = matches!(end, RangeEnd::FileBroken);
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

/// 밀려난 경계를 찾습니다: 순번 오름차순 후보를 이분 탐색하며 가운데 후보의 4 KiB 표본이 캐시에 있는지 읽습니다(최대 `REREAD_BOUNDARY_MAX_STEPS` 단계).
/// 표본 읽기는 회차와 같은 경로(`read_range`)라 16 MiB 상한과 하루 상한을 똑같이 셉니다. 경계보다 앞선 후보는 표본을 읽지 않고 모두 제외 대상으로 돌려줍니다.
/// 적중이나 미스로 확인된 표본만 탐색 범위를 좁힙니다. 판정 보류나 읽기 전 중단처럼 확인하지 못한 표본이 나오면 그때까지 확인된 결과로 끝냅니다.
/// `budgets` 는 (하루 잔여량, 회차 잔여량, 최근 미스 요청 바이트, 미스 시간 한도 잔여 ms)입니다.
fn search_boundary(job: &RereadJob, files: &HashMap<usize, SetFile>, outcome: &mut RereadOutcome, cpu_start: u64, open: &mut OpenSource, budgets: [&mut u64; 4], open_failures_used: &mut u32) {
    let [daily_remaining, round_remaining, miss_bytes_used, time_remaining] = budgets;
    outcome.searched = true;
    let candidates = &job.search_candidates;
    let mut search = BoundarySearch::new(candidates.len());
    // 표본을 실제로 읽어 미스로 판정된 후보: 탐색이 끊겨도 이 후보들은 제외할 근거가 있습니다.
    let mut missed_candidates: Vec<Range> = Vec::new();
    while let Some(index) = search.next_probe() {
        // 파일을 열기 전에 취소와 CPU 상한을 봅니다: 일반 회차와 같습니다.
        if !is_current(job) {
            outcome.stopped_reason = Some("generation_invalidated");
            break;
        }
        if cpu_limit_reached(cpu_start) {
            outcome.stopped_reason = Some("round_cpu_limit");
            break;
        }
        let candidate = candidates[index];
        let Some(expected) = files.get(&candidate.file) else {
            outcome.open_errors += 1;
            break;
        };
        outcome.opened_files += 1;
        let mut reader = match open(expected, &job.roots) {
            Ok(reader) => reader,
            Err(reason) => {
                handle_open_error(outcome, open_failures_used, &reason, candidate.file);
                break;
            }
        };
        let probe = Range { length: candidate.length.min(REREAD_SAMPLE_BYTES), ..candidate };
        let mut ctx = RoundCtx { job, cpu_start, daily_remaining: *daily_remaining, round_remaining: *round_remaining, miss_bytes_used: *miss_bytes_used, time_remaining_ms: *time_remaining };
        let (excluded_before, hits_before, hit_ranges_before, processed_before) = (outcome.excluded_ranges.len(), outcome.cache_hits, outcome.hit_ranges.len(), outcome.processed_ranges.len());
        read_range(&mut ctx, outcome, reader.as_mut(), candidate.file, probe);
        outcome.hit_ranges.truncate(hit_ranges_before); // 표본 하나가 적중한 것으로는 범위의 순번을 새로 주지 않습니다.
        outcome.processed_ranges.truncate(processed_before); // 표본 하나를 읽은 것으로는 범위를 처리한 것으로 세지 않습니다.
        (*daily_remaining, *round_remaining, *miss_bytes_used, *time_remaining) = (ctx.daily_remaining, ctx.round_remaining, ctx.miss_bytes_used, ctx.time_remaining_ms);
        if reader.close() {
            outcome.stopped_reason = Some("unconfirmed_io_completion");
            outcome.stop_play = true;
        }
        // 표본을 발행한 뒤 취소된 요청은 적중도 미스도 아니므로, 미스로 세지 않고 제외 목록에서도 되돌리고 거기서 멈춥니다.
        if outcome.stopped_reason == Some("generation_invalidated") {
            outcome.excluded_ranges.truncate(excluded_before);
            break;
        }
        let verdict = if outcome.excluded_ranges.len() > excluded_before { Some(false) } else { (outcome.cache_hits > hits_before).then_some(true) };
        // 판정 보류나 발행 전에 중단된 표본은 적중도 미스도 아니므로 반영하지 않고 거기서 멈춥니다.
        let Some(hit) = verdict else { break };
        if !hit {
            missed_candidates.push(candidate);
        }
        search.record(hit);
        if outcome.stop_play || outcome.stopped_reason.is_some() {
            break;
        }
    }
    outcome.search_steps = search.steps();
    // 경계가 끝까지 좁혀지고 미스 표본이 2건 이상이면 경계 앞의 후보 전체를 제외합니다. 시간 한도·CPU 상한·열기 실패·취소로 끊겼거나 미스 표본이 1건뿐이면 실제로 미스로 판정된 후보만 제외합니다.
    outcome.search_excluded = if search.settled() && missed_candidates.len() >= 2 { candidates[..search.boundary()].to_vec() } else { missed_candidates };
}

/// 파일 열기 실패를 집계하고 분류별 후속 조치를 합니다. 회차를 멈춰야 하면 true.
fn handle_open_error(outcome: &mut RereadOutcome, failures_used: &mut u32, reason: &SkipReason, file_index: usize) -> bool {
    let mut limit_reached = |outcome: &mut RereadOutcome| {
        if record_open_failure(outcome, failures_used) {
            outcome.stopped_reason = Some("play_open_failure_limit");
            outcome.stop_play = true;
            return true;
        }
        false
    };
    match reason {
        SkipReason::OplockNotGranted(_) => {
            outcome.oplock_rejected += 1;
            limit_reached(outcome)
        }
        SkipReason::OplockBroken => {
            outcome.oplock_broken += 1;
            outcome.excluded_files.push(file_index);
            false
        }
        SkipReason::IdentityChanged | SkipReason::OutsideRoots => {
            outcome.open_errors += 1;
            outcome.excluded_files.push(file_index);
            limit_reached(outcome)
        }
        SkipReason::OutOfMemory => {
            // 복사 버퍼를 할당하지 못하면 시스템 전체가 메모리가 모자란 때입니다: 이 회차를 멈춥니다.
            outcome.open_errors += 1;
            outcome.stopped_reason = Some("buffer_allocation_failed");
            true
        }
        SkipReason::IoCompletionUnconfirmed => {
            outcome.open_errors += 1;
            record_open_failure(outcome, failures_used);
            outcome.stopped_reason = Some("unconfirmed_io_completion");
            outcome.stop_play = true;
            true
        }
        _ => {
            outcome.open_errors += 1;
            limit_reached(outcome)
        }
    }
}

/// 첫 표본이 미확인이지만 분류 시점에 완료돼 있었으면 범위의 제외를 거두고 돌려줍니다(재확인 시작). 첫 표본은 미확인 요청으로 이미 셌습니다.
/// 둘째 표본을 발행하지 못하면 호출한 쪽이 이 제외를 되돌립니다.
fn begin_recheck(outcome: &mut RereadOutcome, observation: &ReadObservation, skipped: bool, can_recheck: bool) -> Option<Range> {
    if !(skipped && observation.recheckable && can_recheck) {
        return None;
    }
    outcome.excluded_ranges.pop()
}

/// 재확인한 둘째 표본이 적중이었으면(범위를 계속 읽음) 재확인에서 적중한 횟수를 셉니다. 아니면 판정 보류나 제외가 이미 집계됐습니다.
fn finish_recheck(outcome: &mut RereadOutcome, skipped: bool) {
    if !skipped {
        outcome.rechecks_survived += 1;
    }
}

/// 첫 표본(`offset` 부터 4 KiB)과 겹치지 않는 범위의 마지막 페이지 위치. 겹치지 않는 페이지가 없으면(범위가 한두 페이지) 재확인하지 않습니다.
fn recheck_sample_offset(offset: u64, end: u64) -> Option<u64> {
    let page = REREAD_SAMPLE_BYTES;
    let last = end.checked_sub(page)? / page * page;
    (last / page > (offset + page - 1) / page).then_some(last).filter(|last| *last >= offset)
}

/// 읽기 결과에서 집계에 쓸 관측값을 뽑습니다. 요청이 성공하고 캐시 적중이면 그대로, 오류·짧은 읽기·중단이면 "반환 때 대기 중" 인 확인되지 않은 관측으로 바꿉니다.
/// 요청을 발행하지 않았으면(`issued` 가 거짓) 집계할 것이 없어 None 입니다.
fn confirmed_or_unconfirmed(result: &ReadResult, issued: bool) -> Option<ReadObservation> {
    let unconfirmed = |observation: Option<ReadObservation>| ReadObservation {
        cache_hit: false,
        pending_at_return: true,
        undecided: false,
        recheckable: false,
        ..observation.unwrap_or(ReadObservation {
            cache_hit: false,
            elapsed_ms: 0.0,
            pending_at_return: true,
            issue_ms: 0.0,
            cancel_wait_ms: 0.0,
            undecided: false,
            recheckable: false,
            checked_ms: 0.0,
        })
    };
    match result {
        ReadResult::Completed(observation) => Some(*observation),
        ReadResult::Failed { observation: Some(observation), .. } | ReadResult::Stopped { observation: Some(observation), .. } => {
            // 실패하거나 짧게 읽힌 결과는 판정 보류·재확인 대상이 아니므로 표시를 지웁니다.
            Some(ReadObservation { undecided: false, recheckable: false, ..if observation.cache_hit { unconfirmed(Some(*observation)) } else { *observation } })
        }
        ReadResult::Failed { observation: None, .. } | ReadResult::Stopped { observation: None, .. } => issued.then(|| unconfirmed(None)),
    }
}

/// 읽기 관측 하나를 회차 집계에 반영합니다 (읽기 도구와 분리해 가짜 관측으로 테스트합니다). 빗나감이면 true: 그 범위의 나머지는 이 플레이에서 건너뜁니다.
/// 디스크로 간 요청의 바이트는 읽기 도구가 취소 완료를 기다리기 전에 `on_disk_read` 로 이미 `disk_bytes` 에 더했습니다.
fn account_observation(outcome: &mut RereadOutcome, daily_remaining: &mut u64, miss_bytes_used: &mut u64, observation: &ReadObservation, completed: bool, length: u64, missed_range: Range) -> bool {
    outcome.cancel_wait_max_ms = outcome.cancel_wait_max_ms.max(observation.cancel_wait_ms);
    if observation.cache_hit {
        if completed {
            outcome.cache_hits = outcome.cache_hits.saturating_add(length);
        }
        return false;
    }
    // 반환 때 대기 중이면 캐시에 없는지 알 수 없으므로 확인되지 않은 요청으로 따로 셉니다. 어느 쪽이든 길이는 플레이당 16 MiB 상한에 셉니다.
    if observation.pending_at_return {
        outcome.unconfirmed_requests = outcome.unconfirmed_requests.saturating_add(1);
    } else {
        outcome.misses = outcome.misses.saturating_add(1);
        outcome.had_miss = true;
    }
    outcome.miss_bytes = outcome.miss_bytes.saturating_add(length);
    *miss_bytes_used = miss_bytes_used.saturating_add(length);
    // 하루 예산은 디스크로 간 요청에만 청구합니다: 청구할 예산이 없는 요청이 나오면 그때 멈춥니다 (캐시에서 끝난 요청은 예산과 무관).
    if charge_disk_request(daily_remaining, length) {
        outcome.budget_exhausted = true;
        if outcome.stopped_reason.is_none() {
            outcome.stopped_reason = Some("daily_read_budget");
        }
    }
    if observation.undecided {
        // 판정 보류: 요청 길이는 위에서 16 MiB 상한에 셌고, 이번 회차에서 이 범위의 나머지는 읽지 않지만 제외하지는 않습니다.
        outcome.undecided_samples = outcome.undecided_samples.saturating_add(1);
        return true;
    }
    outcome.excluded_ranges.push(missed_range);
    // 미스 시간 한도로 도는 회차(게임 중)는 취소가 오래 걸려도 멈추지 않습니다: 그 시간만큼 한도에서 빠져 디스크가 바쁠수록 스스로 덜 나갑니다.
    if observation.cancel_wait_ms > REREAD_CANCEL_MAX_MS as f64 && !outcome.time_budgeted {
        outcome.stopped_reason = Some("cancel_completion_over_100ms");
        outcome.stop_play = true;
    }
    true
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
    use crate::constants::{MIB, REREAD_PLAY_REQUEST_CAP_BYTES};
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
            disk_bytes: &AtomicU64::new(0),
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

    fn observation(cache_hit: bool, cancel_wait_ms: f64) -> ReadObservation {
        ReadObservation { cache_hit, elapsed_ms: 0.5, pending_at_return: !cache_hit, issue_ms: 0.1, cancel_wait_ms, undecided: false, recheckable: false, checked_ms: 0.0 }
    }

    fn missed() -> Range {
        Range { file: 0, offset: 0, length: GUARDED_READ_BYTES, grade: 1 }
    }

    #[test]
    fn r4_requests_that_end_in_the_cache_do_not_touch_a_zero_daily_budget() {
        let (mut outcome, mut daily, mut miss_used) = (RereadOutcome::default(), 0u64, 0u64);
        for _ in 0..3 {
            assert!(!account_observation(&mut outcome, &mut daily, &mut miss_used, &observation(true, 0.0), true, GUARDED_READ_BYTES, missed()));
        }
        assert_eq!(outcome.cache_hits, 3 * GUARDED_READ_BYTES);
        assert_eq!((outcome.misses, outcome.stopped_reason, outcome.budget_exhausted, miss_used), (0, None, false, 0));
        // 취소돼 끝나지 않은 적중 분류는 캐시에서 끝난 양으로 세지 않음
        assert!(!account_observation(&mut outcome, &mut daily, &mut miss_used, &observation(true, 0.0), false, GUARDED_READ_BYTES, missed()));
        assert_eq!(outcome.cache_hits, 3 * GUARDED_READ_BYTES);
    }

    #[test]
    fn r4_a_request_that_went_to_disk_stops_the_round_only_when_no_budget_is_left() {
        let (mut outcome, mut daily, mut miss_used) = (RereadOutcome::default(), 2 * GUARDED_READ_BYTES, 0u64);
        assert!(account_observation(&mut outcome, &mut daily, &mut miss_used, &observation(false, 0.0), true, GUARDED_READ_BYTES, missed()), "빗나감은 그 범위의 나머지를 건너뜀");
        assert_eq!(
            (outcome.misses, outcome.miss_bytes, miss_used, daily, outcome.budget_exhausted, outcome.stopped_reason),
            (0, GUARDED_READ_BYTES, GUARDED_READ_BYTES, GUARDED_READ_BYTES, false, None),
            "반환 때 대기 중인 요청은 확인된 빗나감이 아님"
        );
        assert_eq!((outcome.unconfirmed_requests, outcome.had_miss), (1, false));
        assert_eq!(outcome.excluded_ranges, [missed()]);

        daily = 0;
        account_observation(&mut outcome, &mut daily, &mut miss_used, &observation(false, 0.0), true, GUARDED_READ_BYTES, missed());
        assert!(outcome.budget_exhausted);
        assert_eq!(outcome.stopped_reason, Some("daily_read_budget"));
    }

    #[test]
    fn r4_budget_exhaustion_is_kept_even_when_a_cancel_already_named_the_stop_reason() {
        let mut outcome = RereadOutcome { stopped_reason: Some("generation_invalidated"), ..RereadOutcome::default() };
        let (mut daily, mut miss_used) = (0u64, 0u64);
        // 압박 취소로 대기 중인 읽기가 멈춘 뒤에도 예산 초과는 따로 남아, 압박이 풀려도 다시 발행하지 않음
        account_observation(&mut outcome, &mut daily, &mut miss_used, &observation(false, 3.0), false, GUARDED_READ_BYTES, missed());
        assert!(outcome.budget_exhausted);
        assert_eq!(outcome.stopped_reason, Some("generation_invalidated"));
        assert!(!outcome.stop_play);
    }

    #[test]
    fn r4_a_cancel_that_takes_over_100_ms_stops_the_play() {
        let (mut outcome, mut daily, mut miss_used) = (RereadOutcome::default(), u64::MAX, 0u64);
        account_observation(&mut outcome, &mut daily, &mut miss_used, &observation(false, REREAD_CANCEL_MAX_MS as f64 + 1.0), false, GUARDED_READ_BYTES, missed());
        assert!(outcome.stop_play);
        assert_eq!(outcome.stopped_reason, Some("cancel_completion_over_100ms"));
        assert!(outcome.cancel_wait_max_ms > REREAD_CANCEL_MAX_MS as f64);
    }

    #[test]
    fn r4_disk_bytes_are_added_before_the_cancel_wait_through_the_stop_check_hook() {
        let (publish_gate, round_gate) = (PublishGate::new(), PublishGate::new());
        let (cancelled, generation_now, requested, disk) = (AtomicBool::new(false), AtomicU64::new(1), AtomicU64::new(0), AtomicU64::new(0));
        let mut stop = RereadStopCheck {
            generation: 1,
            generation_now: &generation_now,
            cancelled: &cancelled,
            requested_bytes: &requested,
            disk_bytes: &disk,
            publish_gate: &publish_gate,
            round_gate: &round_gate,
            issued_bytes: 0,
        };
        stop.on_disk_read(GUARDED_READ_BYTES);
        stop.on_disk_read(GUARDED_READ_BYTES);
        assert_eq!(disk.load(Ordering::Acquire), 2 * GUARDED_READ_BYTES);
        assert_eq!(requested.load(Ordering::Acquire), 0, "요청 바이트와 디스크 바이트는 따로 셈");
    }

    #[test]
    fn r4_cancelling_a_round_at_play_end_leaves_the_game_file_watch_gate_open_for_the_next_play() {
        let mut worker = RereadWorker::spawn(Instant::now()).unwrap();
        let game_gate = Arc::new(PublishGate::new());
        worker.start_round(Vec::new(), Vec::new(), Vec::new(), Vec::new(), 0, 2000, true, 0, Arc::clone(&game_gate)).expect("첫 플레이의 회차");
        worker.invalidate(); // 회차 도중 게임이 끝남
        assert!(!game_gate.is_blocked(), "플레이 취소가 게임의 파일 감시 게이트를 닫으면 같은 게임의 다음 플레이가 막힘");
        wait_outcome(&mut worker);

        // 같은 게임의 다음 플레이: 같은 게이트로 새 회차를 시작할 수 있음
        assert!(worker.start_round(Vec::new(), Vec::new(), Vec::new(), Vec::new(), 0, 2000, true, 0, Arc::clone(&game_gate)).is_some());
        wait_outcome(&mut worker);

        // 파일 변경 알림이 닫은 게이트는 여전히 새 회차를 막음
        game_gate.block();
        assert!(worker.start_round(Vec::new(), Vec::new(), Vec::new(), Vec::new(), 0, 2000, true, 0, game_gate).is_none());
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

    /// 반환 때 대기 중이 아니고 1 ms 이상 걸려 끝난 읽기: 디스크에서 읽은 것이 확인된 빗나감.
    fn slow_sync_miss() -> ReadObservation {
        ReadObservation { cache_hit: false, elapsed_ms: 3.0, pending_at_return: false, issue_ms: 3.0, cancel_wait_ms: 0.0, undecided: false, recheckable: false, checked_ms: 0.0 }
    }

    #[test]
    fn r4_only_a_fully_read_cache_hit_counts_as_a_hit_and_everything_else_is_unconfirmed_or_a_miss() {
        let hit = observation(true, 0.0);
        assert_eq!(confirmed_or_unconfirmed(&ReadResult::Completed(hit), true), Some(hit));
        // 오류(관측값 없음)와 짧은 읽기(관측값은 적중)는 다음 읽기를 허용하지 않는 확인되지 않은 요청
        let error = confirmed_or_unconfirmed(&ReadResult::Failed { reason: SkipReason::Read(5), observation: None }, true).unwrap();
        let short = confirmed_or_unconfirmed(&ReadResult::Failed { reason: SkipReason::Read(-1), observation: Some(hit) }, true).unwrap();
        for unconfirmed in [error, short] {
            assert!(!unconfirmed.cache_hit && unconfirmed.pending_at_return);
            let (mut outcome, mut daily, mut used) = (RereadOutcome::default(), u64::MAX, 0u64);
            assert!(account_observation(&mut outcome, &mut daily, &mut used, &unconfirmed, false, 4096, missed()), "그 범위의 나머지를 읽지 않음");
            assert_eq!((outcome.unconfirmed_requests, outcome.misses, used), (1, 0, 4096));
        }
        assert_eq!(confirmed_or_unconfirmed(&ReadResult::Failed { reason: SkipReason::Read(5), observation: None }, false), None, "발행하지 않은 요청은 집계하지 않음");
        // 동기로 1 ms 넘게 걸려 끝난 읽기는 확인된 빗나감
        let (mut outcome, mut daily, mut used) = (RereadOutcome::default(), u64::MAX, 0u64);
        assert!(account_observation(&mut outcome, &mut daily, &mut used, &slow_sync_miss(), true, GUARDED_READ_BYTES, missed()));
        assert_eq!((outcome.misses, outcome.unconfirmed_requests, outcome.had_miss), (1, 0, true));
    }

    #[test]
    fn r4_an_undecided_sample_counts_against_the_cap_but_does_not_exclude_the_range_until_the_limit() {
        let undecided = ReadObservation { cache_hit: false, elapsed_ms: 0.5, pending_at_return: true, issue_ms: 0.01, cancel_wait_ms: 0.0, undecided: true, recheckable: false, checked_ms: 0.0 };
        let (mut outcome, mut daily, mut used) = (RereadOutcome::default(), u64::MAX, 0u64);
        assert!(account_observation(&mut outcome, &mut daily, &mut used, &undecided, false, 4096, missed()), "이번 회차에서 그 범위의 나머지를 읽지 않음");
        assert_eq!((outcome.undecided_samples, outcome.unconfirmed_requests, used), (1, 1, 4096), "16 MiB 상한에 셈");
        assert!(outcome.excluded_ranges.is_empty(), "제외하지 않음(보류는 범위별 최종 판정으로 한 번 남김)");
    }

    /// 판정 순서를 정해 주는 대역: 호출마다 미리 정한 관측값을 돌려주고, 정한 번째 호출에서 발행 전에 회차를 취소합니다.
    struct Script {
        observations: std::collections::VecDeque<ReadObservation>,
        calls: Vec<(u64, u32)>,
        cancel_at_call: Option<usize>,
        cancelled: Arc<AtomicBool>,
    }

    impl RereadSource for Script {
        fn read(&mut self, offset: u64, length: u32, _processed: u64, stop: &mut RereadStopCheck) -> ReadResult {
            if self.cancel_at_call == Some(self.calls.len()) {
                self.cancelled.store(true, Ordering::Release);
            }
            if !stop.with_read_issue(u64::from(length), &mut || true) {
                return ReadResult::Stopped { reason: StopReason::ServiceStopping, observation: None };
            }
            self.calls.push((offset, length));
            let observed = self.observations.pop_front().unwrap_or_else(|| observation(true, 0.0));
            if !observed.cache_hit {
                thread::sleep(Duration::from_micros((observed.elapsed_ms * 1000.0) as u64));
                // 미스는 관측값만큼 걸린 것으로 흉내 냄
            }
            ReadResult::Completed(observed)
        }

        fn completion_unconfirmed(&self) -> bool {
            false
        }

        fn close(self: Box<Self>) -> bool {
            false
        }
    }

    fn script(observations: Vec<ReadObservation>, cancel_at_call: Option<usize>) -> Script {
        Script { observations: observations.into(), calls: Vec::new(), cancel_at_call, cancelled: Arc::new(AtomicBool::new(false)) }
    }

    fn test_job(cancelled: &Arc<AtomicBool>) -> RereadJob {
        RereadJob {
            generation: 1,
            generation_now: Arc::new(AtomicU64::new(1)),
            cancelled: Arc::clone(cancelled),
            roots: Vec::new(),
            files: Vec::new(),
            ranges: Vec::new(),
            search_candidates: Vec::new(),
            requested_bytes: Arc::new(AtomicU64::new(0)),
            disk_bytes: Arc::new(AtomicU64::new(0)),
            publish_gate: Arc::new(PublishGate::new()),
            round_gate: Arc::new(PublishGate::new()),
            daily_disk_budget: u64::MAX,
            miss_bytes_used: 0,
            miss_cap_bytes: REREAD_PLAY_REQUEST_CAP_BYTES,
            miss_time_ms: None,
            stop_on_surge: true,
            open_failures_used: 0,
            zero_reuse: Intervals::default(),
        }
    }

    fn slow_but_complete() -> ReadObservation {
        ReadObservation { cache_hit: false, elapsed_ms: 23.0, pending_at_return: true, issue_ms: 23.0, cancel_wait_ms: 0.0, undecided: false, recheckable: true, checked_ms: 0.0 }
    }

    fn undecided() -> ReadObservation {
        ReadObservation { cache_hit: false, elapsed_ms: 0.5, pending_at_return: true, issue_ms: 0.01, cancel_wait_ms: 0.0, undecided: true, recheckable: false, checked_ms: 0.0 }
    }

    /// 범위 하나를 대역으로 읽고 (결과, 호출 목록, 사용한 미확인 요청 바이트)를 돌려줍니다.
    fn run_range(range: Range, source: &mut Script, used: u64) -> (RereadOutcome, u64) {
        let job = test_job(&source.cancelled);
        let mut ctx = RoundCtx { job: &job, cpu_start: thread_cpu_100ns().unwrap(), daily_remaining: u64::MAX, round_remaining: REREAD_ROUND_CAP_BYTES, miss_bytes_used: used, time_remaining_ms: 0 };
        let mut outcome = RereadOutcome::default();
        read_range(&mut ctx, &mut outcome, source, 0, range);
        (outcome, ctx.miss_bytes_used)
    }

    #[test]
    fn r4_a_completed_unconfirmed_sample_is_rechecked_at_the_last_page_and_a_hit_continues_the_range() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let mut source = script(vec![slow_but_complete(), observation(true, 0.0)], None);
        let (outcome, used) = run_range(range, &mut source, 0);
        assert_eq!(source.calls[..3], [(0, 4096), (MIB - 4096, 4096), (0, 65536)], "다른 위치의 둘째 표본 뒤 첫 위치부터 본문을 읽음");
        assert_eq!((outcome.rechecks, outcome.rechecks_survived, used), (1, 1, 4096), "미확인으로 센 것은 첫 표본뿐");
        assert!(outcome.excluded_ranges.is_empty() && outcome.cache_hits == MIB, "범위를 끝까지 읽음");
        assert_eq!(outcome.confirmed_ranges, [(0, 0)]);
    }

    #[test]
    fn r4_a_second_unconfirmed_sample_excludes_the_range_and_both_samples_count_against_the_cap() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let mut source = script(vec![slow_but_complete(), slow_but_complete()], None);
        let (outcome, used) = run_range(range, &mut source, 0);
        assert_eq!((source.calls.len(), outcome.rechecks, outcome.rechecks_survived), (2, 1, 0));
        assert_eq!((outcome.excluded_ranges.clone(), used), (vec![range], 2 * 4096));
    }

    #[test]
    fn r4_a_recheck_that_is_cancelled_before_it_is_issued_keeps_the_first_samples_exclusion() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let mut source = script(vec![slow_but_complete()], Some(1));
        let (outcome, _) = run_range(range, &mut source, 0);
        assert_eq!((source.calls.len(), outcome.rechecks), (1, 0), "둘째 표본을 발행하지 않았으므로 재확인으로 세지 않음");
        assert_eq!(outcome.excluded_ranges, [range]);
        assert_eq!(outcome.stopped_reason, Some("generation_invalidated"));
    }

    #[test]
    fn r4_an_unfinished_read_and_a_one_or_two_page_range_are_not_rechecked() {
        let unfinished = ReadObservation { recheckable: false, ..slow_but_complete() };
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let mut source = script(vec![unfinished], None);
        let (outcome, _) = run_range(range, &mut source, 0);
        assert_eq!((source.calls.len(), outcome.rechecks, outcome.excluded_ranges.len()), (1, 0, 1));
        let small = Range { file: 0, offset: 0, length: 8192, grade: 1 };
        let mut source = script(vec![slow_but_complete()], None);
        let (outcome, _) = run_range(small, &mut source, 0);
        assert_eq!((source.calls.len(), outcome.rechecks, outcome.excluded_ranges.len()), (3, 1, 0), "두 페이지 범위는 둘째 페이지에서 재확인할 수 있음");
        let one_page = Range { file: 0, offset: 0, length: 4096, grade: 1 };
        let mut source = script(vec![slow_but_complete()], None);
        let (outcome, _) = run_range(one_page, &mut source, 0);
        assert_eq!((source.calls.len(), outcome.rechecks, outcome.excluded_ranges.len()), (1, 0, 1));
    }

    #[test]
    fn r4_a_range_reports_one_final_verdict_per_round_so_a_body_hold_after_a_hit_counts_as_undecided() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        // 첫 표본은 적중, 첫 본문 요청이 판정 보류: 적중으로 되돌리지 않고 보류만 한 번 남김
        let mut source = script(vec![observation(true, 0.0), undecided()], None);
        let (outcome, used) = run_range(range, &mut source, 0);
        assert_eq!((outcome.undecided_ranges.clone(), outcome.confirmed_ranges.len(), outcome.excluded_ranges.len()), (vec![range], 0, 0));
        assert_eq!(used, GUARDED_READ_BYTES, "보류 요청 길이는 상한에 셈");
        // 4 KiB 이하 범위가 적중하면 연속 횟수를 되돌리는 적중이 남음
        let tiny = Range { file: 0, offset: 0, length: 4096, grade: 1 };
        let mut source = script(vec![observation(true, 0.0)], None);
        let (outcome, _) = run_range(tiny, &mut source, 0);
        assert_eq!(outcome.confirmed_ranges, [(0, 0)]);
    }

    #[test]
    fn r4_a_request_longer_than_the_daily_room_is_not_issued_and_ends_the_round_as_budget_exhausted() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        for room in [0, REREAD_SAMPLE_BYTES - 1] {
            let mut source = script(vec![], None);
            let job = test_job(&source.cancelled);
            let mut ctx = RoundCtx { job: &job, cpu_start: thread_cpu_100ns().unwrap(), daily_remaining: room, round_remaining: REREAD_ROUND_CAP_BYTES, miss_bytes_used: 0, time_remaining_ms: 0 };
            let mut outcome = RereadOutcome::default();
            read_range(&mut ctx, &mut outcome, &mut source, 0, range);
            assert!(source.calls.is_empty(), "남은 양 {room} 에서는 요청을 내지 않음");
            assert!(outcome.budget_exhausted && outcome.stopped_reason == Some("daily_read_budget"));
        }
        // 남은 양이 첫 표본 길이와 같으면 표본은 냄
        let mut source = script(vec![observation(true, 0.0)], None);
        let job = test_job(&source.cancelled);
        let mut ctx =
            RoundCtx { job: &job, cpu_start: thread_cpu_100ns().unwrap(), daily_remaining: REREAD_SAMPLE_BYTES, round_remaining: REREAD_ROUND_CAP_BYTES, miss_bytes_used: 0, time_remaining_ms: 0 };
        let mut outcome = RereadOutcome::default();
        read_range(&mut ctx, &mut outcome, &mut source, 0, range);
        assert_eq!(source.calls.len(), 1);
    }

    #[test]
    fn r4_issuing_is_blocked_at_the_16_mib_boundary_including_the_recheck_sample() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let mut source = script(vec![], None);
        let (outcome, _) = run_range(range, &mut source, REREAD_PLAY_REQUEST_CAP_BYTES - 4095);
        assert!(source.calls.is_empty() && outcome.stopped_reason == Some("play_miss_budget"), "첫 표본부터 막힘");
        // 첫 표본까지 센 뒤 둘째 표본이 상한을 넘으면 막히고 첫 표본의 제외가 유지됨
        let mut source = script(vec![slow_but_complete()], None);
        let (outcome, _) = run_range(range, &mut source, REREAD_PLAY_REQUEST_CAP_BYTES - 4096);
        assert_eq!((source.calls.len(), outcome.rechecks, outcome.stopped_reason), (1, 0, Some("play_miss_budget")));
        assert_eq!(outcome.excluded_ranges, [range]);
    }

    #[test]
    fn idle_the_miss_cap_of_a_round_comes_from_its_job_and_one_mib_blocks_at_the_boundary() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let cap = crate::constants::IDLE_KEEP_MISS_CAP_BYTES;
        let run = |used: u64| {
            let mut source = script(vec![observation(true, 0.0)], None);
            let mut job = test_job(&source.cancelled);
            job.miss_cap_bytes = cap;
            let mut ctx =
                RoundCtx { job: &job, cpu_start: thread_cpu_100ns().unwrap(), daily_remaining: u64::MAX, round_remaining: REREAD_ROUND_CAP_BYTES, miss_bytes_used: used, time_remaining_ms: 0 };
            let mut outcome = RereadOutcome::default();
            read_range(&mut ctx, &mut outcome, &mut source, 0, range);
            (source.calls.len(), outcome.stopped_reason)
        };
        assert_eq!(run(cap - 4095), (0, Some("play_miss_budget")), "게임이 실행 중이 아닐 때는 1 MiB 에서 첫 표본부터 막힘");
        assert_ne!(run(cap - 4096).0, 0, "남은 양이 표본 하나와 같으면 표본은 냄");
        assert_eq!(REREAD_PLAY_REQUEST_CAP_BYTES, 16 * MIB, "게임 중 상한은 그대로 16 MiB");
    }

    #[test]
    fn idle_the_one_mib_cap_also_blocks_the_recheck_sample_and_the_body_request() {
        let range = Range { file: 0, offset: 0, length: MIB, grade: 1 };
        let cap = crate::constants::IDLE_KEEP_MISS_CAP_BYTES;
        let run = |observations: Vec<ReadObservation>, used: u64| {
            let mut source = script(observations, None);
            let mut job = test_job(&source.cancelled);
            job.miss_cap_bytes = cap;
            let mut ctx =
                RoundCtx { job: &job, cpu_start: thread_cpu_100ns().unwrap(), daily_remaining: u64::MAX, round_remaining: REREAD_ROUND_CAP_BYTES, miss_bytes_used: used, time_remaining_ms: 0 };
            let mut outcome = RereadOutcome::default();
            read_range(&mut ctx, &mut outcome, &mut source, 0, range);
            (source.calls.len(), outcome.stopped_reason, outcome.rechecks)
        };
        // 첫 표본이 확인되지 않은 요청으로 4 KiB 를 채우면 재확인 표본은 상한에 막힘
        assert_eq!(run(vec![slow_but_complete()], cap - 4096), (1, Some("play_miss_budget"), 0));
        // 표본이 적중이어도 남은 양이 본문 요청(최대 64 KiB)보다 적으면 본문 요청은 내지 않음
        assert_eq!(run(vec![observation(true, 0.0)], cap - 4096), (1, Some("play_miss_budget"), 0));
    }

    #[test]
    fn r4_the_recheck_page_is_the_last_page_and_never_the_first_samples_page() {
        assert_eq!(recheck_sample_offset(0, 1 << 20), Some((1 << 20) - 4096));
        assert_eq!(recheck_sample_offset(0, 8192), Some(4096));
        assert_eq!(recheck_sample_offset(0, 4096), None, "한 페이지뿐인 범위");
        assert_eq!(recheck_sample_offset(100, 8192), None, "첫 표본이 걸친 페이지와 겹침");
        assert_eq!(recheck_sample_offset(100, 12288), Some(8192));
    }

    #[test]
    fn r4_a_range_cached_only_in_its_head_costs_one_unconfirmed_request_and_is_skipped() {
        let (mut outcome, mut daily, mut used) = (RereadOutcome::default(), u64::MAX, 0u64);
        // 표본과 앞부분 두 요청은 캐시 적중, 세 번째 요청은 반환 때 대기 중
        for _ in 0..3 {
            assert!(!account_observation(&mut outcome, &mut daily, &mut used, &observation(true, 0.0), true, GUARDED_READ_BYTES, missed()));
        }
        assert!(account_observation(&mut outcome, &mut daily, &mut used, &observation(false, 0.0), true, GUARDED_READ_BYTES, missed()));
        assert_eq!((used, outcome.unconfirmed_requests, outcome.excluded_ranges.len()), (GUARDED_READ_BYTES, 1, 1));
    }

    #[test]
    fn r4_unconfirmed_requests_never_take_the_disk_bytes_of_a_play_past_16_mib_plus_one_request() {
        // 요청마다 발행 전 상한을 확인하고, 모두 확인되지 않은 요청이어도 합이 16 MiB 를 넘지 않음
        let (mut outcome, mut daily, mut used, mut issued) = (RereadOutcome::default(), u64::MAX, 0u64, 0u64);
        while used.saturating_add(GUARDED_READ_BYTES) <= REREAD_PLAY_REQUEST_CAP_BYTES {
            account_observation(&mut outcome, &mut daily, &mut used, &observation(false, 0.0), false, GUARDED_READ_BYTES, missed());
            issued += GUARDED_READ_BYTES;
        }
        assert_eq!(issued, REREAD_PLAY_REQUEST_CAP_BYTES);
        assert!(issued <= REREAD_PLAY_REQUEST_CAP_BYTES + GUARDED_READ_BYTES);
        assert_eq!(outcome.unconfirmed_requests as u64, REREAD_PLAY_REQUEST_CAP_BYTES / GUARDED_READ_BYTES);
    }

    #[test]
    fn r4_a_real_file_round_reads_a_cached_range_whole_or_stops_after_one_sample() {
        let dir = std::env::temp_dir().join(format!("astercache_resident_reread_sample_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("cached.bin");
        std::fs::write(&path, vec![7u8; 4 << 20]).unwrap();
        let _ = std::fs::read(&path).unwrap(); // 방금 쓴 파일을 한 번 읽어 파일 캐시에 둠
        let (file_ref, length, mtime_filetime) = crate::os::guarded_read::file_identity(&std::fs::File::open(&path).unwrap()).unwrap();
        let file = SetFile { path: path.to_string_lossy().into_owned(), file_ref, length, mtime_filetime, in_roots: true, hold: false, change_time: None };
        let roots = vec![crate::plan::normalize_path(&dir.to_string_lossy())];
        let mut worker = RereadWorker::spawn(Instant::now()).unwrap();
        let ranges = vec![Range { file: 0, offset: 0, length: 4 << 20, grade: 1 }];
        worker.start_round(roots, vec![(0, file)], ranges, Vec::new(), 1 << 30, 2000, true, 0, Arc::new(PublishGate::new())).expect("회차 시작");
        let outcome = wait_outcome(&mut worker);
        if outcome.opened_files == 0 || outcome.oplock_rejected > 0 || outcome.open_errors > 0 {
            std::fs::remove_dir_all(dir).unwrap();
            return; // 이 볼륨이 읽기 oplock 을 주지 않으면 건너뜀
        }
        if outcome.miss_bytes == 0 {
            assert_eq!(outcome.cache_hits, 4 << 20, "표본이 적중이면 범위 전체를 읽음");
        } else {
            // 첫 표본·재확인 표본·본문 요청 가운데 일부가 적중으로 확인되지 않음(볼륨과 스레드 스케줄링에 따라 다름): 어느 순서든 허용하되,
            // 미확인 요청은 표본 둘과 본문 요청 하나를 넘지 않고 범위는 제외·보류 가운데 많아야 한 번 남습니다. 판정 순서는 위의 대역 테스트가 봅니다.
            assert!(outcome.miss_bytes <= 2 * REREAD_SAMPLE_BYTES + GUARDED_READ_BYTES && outcome.requested_bytes <= 4 << 20);
            assert!(outcome.excluded_ranges.len() + outcome.undecided_ranges.len() <= 1);
        }
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_a_fully_read_hit_range_reports_the_read_part_and_a_miss_or_undecided_range_reports_nothing() {
        let range = Range { file: 3, offset: 4096, length: MIB, grade: 1 };
        let mut source = script(vec![observation(true, 0.0), observation(true, 0.0)], None);
        let (outcome, _) = run_range(range, &mut source, 0);
        assert_eq!(outcome.hit_ranges, [range], "적중을 확인한 범위 전체");
        let mut source = script(vec![slow_sync_miss()], None);
        let (outcome, _) = run_range(range, &mut source, 0);
        assert!(outcome.hit_ranges.is_empty());
        let mut source = script(vec![undecided()], None);
        let (outcome, _) = run_range(range, &mut source, 0);
        assert!(outcome.hit_ranges.is_empty());
    }

    #[test]
    fn r4_a_real_file_boundary_search_reads_at_most_one_sample_per_step_and_excludes_only_a_prefix() {
        let dir = std::env::temp_dir().join(format!("astercache_resident_reread_search_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let (mut files, mut candidates) = (Vec::new(), Vec::new());
        for index in 0..5 {
            let path = dir.join(format!("c{index}.bin"));
            std::fs::write(&path, vec![7u8; 1 << 20]).unwrap();
            let _ = std::fs::read(&path).unwrap(); // 파일 캐시에 둠
            let (file_ref, length, mtime_filetime) = crate::os::guarded_read::file_identity(&std::fs::File::open(&path).unwrap()).unwrap();
            files.push((index, SetFile { path: path.to_string_lossy().into_owned(), file_ref, length, mtime_filetime, in_roots: true, hold: false, change_time: None }));
            candidates.push(Range { file: index, offset: 0, length: 1 << 20, grade: 1 });
        }
        let roots = vec![crate::plan::normalize_path(&dir.to_string_lossy())];
        let mut worker = RereadWorker::spawn(Instant::now()).unwrap();
        worker.start_round(roots, files, Vec::new(), candidates.clone(), 1 << 30, 2000, true, 0, Arc::new(PublishGate::new())).expect("탐색 시작");
        let outcome = wait_outcome(&mut worker);
        if outcome.oplock_rejected > 0 || outcome.open_errors > 0 {
            std::fs::remove_dir_all(dir).unwrap();
            return; // 이 볼륨이 읽기 oplock 을 주지 않으면 건너뜀
        }
        assert!(outcome.searched && !outcome.surge);
        assert!(outcome.search_steps <= 3, "후보 5개의 이분 탐색은 3단계 이내");
        assert!(outcome.requested_bytes <= u64::from(outcome.search_steps) * REREAD_SAMPLE_BYTES, "단계마다 4 KiB 표본 하나만 읽음");
        assert_eq!(outcome.search_excluded, candidates[..outcome.search_excluded.len()], "제외 대상은 순번이 낮은 앞쪽 후보");
        std::fs::remove_dir_all(dir).unwrap();
    }

    fn dummy_file(index: usize) -> SetFile {
        SetFile { path: format!("f{index}"), file_ref: index as u64, length: MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None }
    }

    #[test]
    fn r4_four_missed_ranges_in_a_row_stop_the_round_before_the_fifth_and_leave_the_rest_to_resume() {
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.files = (0..6).map(|index| (index, dummy_file(index))).collect();
        job.ranges = (0..6).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        let ranges = job.ranges.clone();
        let mut opened = Vec::new();
        let mut open = |expected: &SetFile, _: &[String]| {
            opened.push(expected.file_ref);
            Ok(Box::new(script(vec![slow_sync_miss()], None)) as Box<dyn RereadSource>)
        };
        let outcome = run_round_with(job, &mut open);
        assert_eq!(opened, [0, 1, 2, 3], "다섯 번째 범위는 열지도 읽지도 않음");
        assert!(outcome.surge && outcome.stopped_reason == Some("consecutive_miss_ranges") && !outcome.stop_play);
        assert_eq!(outcome.excluded_ranges.len(), 4);
        assert_eq!(outcome.resume_ranges, ranges[4..], "읽지 않은 나머지 범위는 다음 회차로 넘김");
    }

    /// 후보 8개 가운데 앞 `evicted` 개는 미스, 나머지는 적중으로 읽히는 파일 대역으로 탐색 작업을 돌립니다.
    fn run_search_job(evicted: u64, observation_of: impl Fn(bool) -> ReadObservation) -> RereadOutcome {
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.files = (0..8).map(|index| (index, dummy_file(index))).collect();
        job.search_candidates = (0..8).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        let mut open = |expected: &SetFile, _: &[String]| Ok(Box::new(script(vec![observation_of(expected.file_ref >= evicted)], None)) as Box<dyn RereadSource>);
        run_round_with(job, &mut open)
    }

    #[test]
    fn r4_a_search_job_excludes_exactly_the_older_candidates_and_each_step_reads_one_sample() {
        // 앞 6개가 밀려난 경우: 끝까지 좁혀지고 미스 표본이 2건(후보 4, 5)이라 경계 앞의 후보 전체를 제외함
        let outcome = run_search_job(6, |hit| if hit { observation(true, 0.0) } else { slow_sync_miss() });
        assert!(outcome.searched && !outcome.surge);
        let expected: Vec<Range> = (0..6).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        assert_eq!(outcome.search_excluded, expected);
        assert!(outcome.search_steps <= 4 && outcome.requested_bytes <= u64::from(outcome.search_steps) * REREAD_SAMPLE_BYTES);
        assert!(outcome.hit_ranges.is_empty(), "탐색 표본의 적중으로 순번을 새로 주지 않음");
    }

    #[test]
    fn r4_an_undecided_probe_does_not_narrow_the_search() {
        let outcome = run_search_job(5, |_| undecided());
        assert!(outcome.searched && outcome.search_steps == 0 && outcome.search_excluded.is_empty());
    }

    #[test]
    fn r4_a_search_open_failure_is_counted_like_a_round_open_failure() {
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.files = vec![(0, dummy_file(0))];
        job.search_candidates = vec![Range { file: 0, offset: 0, length: MIB, grade: 1 }];
        job.open_failures_used = REREAD_PLAY_OPEN_FAILURE_CAP - 1;
        let mut open = |_: &SetFile, _: &[String]| Err::<Box<dyn RereadSource>, _>(SkipReason::OplockNotGranted(0));
        let outcome = run_round_with(job, &mut open);
        assert_eq!((outcome.oplock_rejected, outcome.open_failures, outcome.stopped_reason, outcome.stop_play), (1, 1, Some("play_open_failure_limit"), true));
    }

    fn timed_job(time_ms: u64, stop_on_surge: bool) -> RereadJob {
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.miss_cap_bytes = u64::MAX;
        (job.miss_time_ms, job.stop_on_surge) = (Some(time_ms), stop_on_surge);
        job.files = (0..8).map(|index| (index, dummy_file(index))).collect();
        job.ranges = (0..8).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        job
    }

    fn miss_taking(ms: f64) -> ReadObservation {
        ReadObservation { cache_hit: false, elapsed_ms: ms, pending_at_return: false, issue_ms: ms, cancel_wait_ms: 0.0, undecided: false, recheckable: false, checked_ms: ms }
    }

    #[test]
    fn a_miss_is_charged_once_for_the_whole_call_with_a_one_ms_minimum() {
        assert_eq!(miss_time_charge_ms(Duration::from_micros(40_500)), 41);
        assert_eq!(miss_time_charge_ms(Duration::from_secs(3)), 3_000, "호출이 오류로 늦게 돌아온 경우도 그 시간만큼 청구");
        assert_eq!(miss_time_charge_ms(Duration::ZERO), 1);
        assert_eq!([0.05, 0.5, 5.0, 50.0, 500.0].map(completion_bucket), [0, 1, 2, 3, 4]);
    }

    #[test]
    fn a_round_stops_when_the_miss_time_is_spent_and_hands_the_unread_ranges_back_for_the_next_round() {
        let job = timed_job(60, false);
        // 파일마다 확인된 느린 미스(40 ms) 하나: 둘째 요청에서 한도가 0 이 되면 더는 요청하지 않음
        let mut open = |_: &SetFile, _: &[String]| Ok(Box::new(script(vec![miss_taking(40.0), miss_taking(40.0)], None)) as Box<dyn RereadSource>);
        let outcome = run_round_with(job, &mut open);
        assert!(outcome.time_budgeted && outcome.stopped_reason == Some("miss_time_budget") && !outcome.stop_play);
        assert!(outcome.charged_ms >= 80, "한도 60 ms 를 넘긴 마지막 요청도 그 시간만큼 청구");
        assert_eq!(outcome.resume_ranges.len(), 6, "읽지 못한 범위는 다음 회차로 넘김");
        assert_eq!((outcome.unconfirmed_samples, outcome.unconfirmed_bodies), (2, 0));
        assert_eq!(outcome.completion_buckets[0][3], 2, "10~100 ms 칸에 반환 때 대기 중이 아니던 요청 둘");
    }

    #[test]
    fn four_missed_ranges_stop_the_round_only_when_a_boundary_search_is_allowed() {
        let slow = |_: &SetFile, _: &[String]| Ok(Box::new(script(vec![miss_taking(1.5)], None)) as Box<dyn RereadSource>);
        let outcome = run_round_with(timed_job(2_000, true), &mut { slow });
        assert!(outcome.surge && outcome.stopped_reason == Some("consecutive_miss_ranges"));
        let mut opened = 0;
        let mut open = |_: &SetFile, _: &[String]| {
            opened += 1;
            Ok(Box::new(script(vec![miss_taking(1.5)], None)) as Box<dyn RereadSource>)
        };
        let outcome = run_round_with(timed_job(2_000, false), &mut open);
        assert!(!outcome.surge && outcome.stopped_reason.is_none());
        assert_eq!((opened, outcome.excluded_ranges.len(), outcome.surge_continued), (8, 8, 2), "미스가 난 범위만 제외하고 끝까지 읽음");
    }

    #[test]
    fn a_time_budgeted_round_ignores_the_16_mib_cap_and_a_slow_cancel() {
        let mut job = timed_job(2_000, false);
        job.miss_bytes_used = u64::MAX / 2;
        let mut open = |_: &SetFile, _: &[String]| Ok(Box::new(script(vec![ReadObservation { cancel_wait_ms: 500.0, ..miss_taking(1.5) }], None)) as Box<dyn RereadSource>);
        let outcome = run_round_with(job, &mut open);
        assert!(outcome.stopped_reason != Some("play_miss_budget") && outcome.stopped_reason != Some("cancel_completion_over_100ms") && !outcome.stop_play);
    }

    /// 확인 뒤 재사용량이 0 인 구간(`zero_reuse`)을 가진, 파일 하나의 4 MiB 범위를 읽는 작업을 만듭니다.
    fn zero_reuse_job(zero_reuse: bool) -> RereadJob {
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.miss_cap_bytes = u64::MAX;
        job.miss_time_ms = Some(2_000);
        job.files = vec![(0, dummy_file(0))];
        job.ranges = vec![Range { file: 0, offset: 0, length: 4 * MIB, grade: 1 }];
        if zero_reuse {
            job.zero_reuse.insert(0, 0, 4 * MIB);
        }
        job
    }

    #[test]
    fn a_slow_completion_in_a_range_with_zero_reuse_since_the_confirmation_only_skips_the_rest_of_that_range() {
        for observation_of in [slow_but_complete as fn() -> ReadObservation, undecided] {
            let mut open = |_: &SetFile, _: &[String]| Ok(Box::new(script(vec![observation_of()], None)) as Box<dyn RereadSource>);
            let outcome = run_round_with(zero_reuse_job(true), &mut open);
            assert!(outcome.excluded_ranges.is_empty() && outcome.undecided_ranges.is_empty() && outcome.undecided_samples == 0, "제외·판정 보류에 넣지 않음");
            assert!(!outcome.surge && outcome.stopped_reason.is_none() && !outcome.stop_play && outcome.rechecks == 0, "연속 미스·경계 찾기·재확인을 일으키지 않음");
            assert!(outcome.hit_ranges.is_empty() && outcome.confirmed_ranges.is_empty(), "순번을 갱신하지 않음");
            assert_eq!(outcome.zero_reuse_skips, 1);
            assert!(outcome.charged_ms >= 1 && outcome.zero_reuse_charged_ms == outcome.charged_ms, "요청 시간은 지금처럼 청구함");
            assert!(outcome.requested_bytes == REREAD_SAMPLE_BYTES && outcome.miss_bytes == REREAD_SAMPLE_BYTES, "요청 바이트도 지금처럼 셈");
            assert_eq!(outcome.processed_ranges, [Range { file: 0, offset: 0, length: 4 * MIB, grade: 1 }], "나머지를 건너뛴 범위는 처리한 것으로 셈");
            assert!(outcome.resume_ranges.is_empty());
        }
        // 확인 뒤 재사용량이 0 보다 큰 범위(종류 없음)는 기존 판정: 미확인 표본이 같으면 둘째 표본을 읽거나 제외함
        let mut open = |_: &SetFile, _: &[String]| Ok(Box::new(script(vec![slow_but_complete(), slow_but_complete()], None)) as Box<dyn RereadSource>);
        let outcome = run_round_with(zero_reuse_job(false), &mut open);
        assert_eq!((outcome.zero_reuse_skips, outcome.excluded_ranges.len(), outcome.rechecks), (0, 1, 1));
    }

    #[test]
    fn a_range_that_was_read_completely_is_reported_as_processed_and_one_stopped_by_a_limit_only_up_to_what_was_read() {
        let mut job = zero_reuse_job(false);
        job.ranges = vec![Range { file: 0, offset: 0, length: 2 * MIB, grade: 1 }];
        job.miss_time_ms = None;
        let mut open = |_: &SetFile, _: &[String]| Ok(Box::new(script(Vec::new(), None)) as Box<dyn RereadSource>);
        let outcome = run_round_with(job, &mut open);
        assert_eq!(outcome.processed_ranges, [Range { file: 0, offset: 0, length: 2 * MIB, grade: 1 }]);
        assert!(outcome.resume_ranges.is_empty());
    }

    /// 후보 8개 가운데 앞 `evicted` 개는 미스이고, `stop_after_probes` 번째 표본 뒤에는 취소되는 탐색 작업을 돌립니다.
    fn run_cancelled_search(evicted: u64, stop_after_probes: usize) -> RereadOutcome {
        let cancelled = Arc::new(AtomicBool::new(false));
        let mut job = test_job(&cancelled);
        job.files = (0..8).map(|index| (index, dummy_file(index))).collect();
        job.search_candidates = (0..8).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        let mut opened = 0usize;
        let mut open = |expected: &SetFile, _: &[String]| {
            opened += 1;
            let observed = if expected.file_ref >= evicted { observation(true, 0.0) } else { slow_sync_miss() };
            if opened > stop_after_probes {
                cancelled.store(true, Ordering::Release);
            }
            Ok(Box::new(script(vec![observed], None)) as Box<dyn RereadSource>)
        };
        run_round_with(job, &mut open)
    }

    #[test]
    fn an_interrupted_boundary_search_excludes_only_the_candidates_it_read_as_missed() {
        // 가운데 후보(4) 한 건만 미스로 읽고 둘째 표본을 내기 전에 끊김: 앞쪽 후보 5개 전체가 아니라 후보 4 만 제외함
        let outcome = run_cancelled_search(6, 1);
        assert!(outcome.searched && outcome.stopped_reason == Some("generation_invalidated"));
        assert_eq!(outcome.search_excluded, [Range { file: 4, offset: 0, length: MIB, grade: 1 }], "제외 대상은 실제로 읽은 미스 후보뿐");
        // 끝까지 간 탐색도 미스 표본이 1건뿐이면 그 후보만 제외함 (앞 5개가 밀려났어도 읽은 미스는 후보 4 하나)
        let one_miss = run_search_job(5, |hit| if hit { observation(true, 0.0) } else { slow_sync_miss() });
        assert_eq!(one_miss.search_excluded, [Range { file: 4, offset: 0, length: MIB, grade: 1 }]);
    }

    #[test]
    fn a_file_that_cannot_be_opened_is_skipped_for_the_lap_so_the_files_behind_it_are_reached() {
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.files = (0..3).map(|index| (index, dummy_file(index))).collect();
        job.ranges = (0..3).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        let mut open = |expected: &SetFile, _: &[String]| {
            if expected.file_ref == 0 {
                Err(SkipReason::OplockNotGranted(0))
            } else {
                Ok(Box::new(script(Vec::new(), None)) as Box<dyn RereadSource>)
            }
        };
        let outcome = run_round_with(job, &mut open);
        assert_eq!(outcome.oplock_rejected, 1);
        let processed: Vec<usize> = outcome.processed_ranges.iter().map(|range| range.file).collect();
        assert_eq!(processed, [0, 1, 2], "열기에 실패한 파일의 범위도 이 한 바퀴에서 건너뛴 것으로 셈");
        // 열기 실패 상한에 닿아 멈추는 회차도 실패한 파일을 처리한 것으로 보고함
        let mut job = test_job(&Arc::new(AtomicBool::new(false)));
        job.files = vec![(0, dummy_file(0)), (1, dummy_file(1))];
        job.ranges = (0..2).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        job.open_failures_used = REREAD_PLAY_OPEN_FAILURE_CAP - 1;
        let mut always_fail = |_: &SetFile, _: &[String]| Err::<Box<dyn RereadSource>, _>(SkipReason::OplockNotGranted(0));
        let outcome = run_round_with(job, &mut always_fail);
        assert!(outcome.stop_play && outcome.processed_ranges.iter().map(|range| range.file).collect::<Vec<_>>() == [0]);
    }

    /// 표본을 발행한 뒤 읽는 도중 회차를 취소하고 확인되지 않은 관측값을 돌려주는 대역.
    struct CancelWhileReading {
        cancelled: Arc<AtomicBool>,
    }

    impl RereadSource for CancelWhileReading {
        fn read(&mut self, _offset: u64, length: u32, _processed: u64, stop: &mut RereadStopCheck) -> ReadResult {
            assert!(stop.with_read_issue(u64::from(length), &mut || true));
            self.cancelled.store(true, Ordering::Release);
            ReadResult::Stopped { reason: StopReason::ServiceStopping, observation: Some(slow_sync_miss()) }
        }

        fn completion_unconfirmed(&self) -> bool {
            false
        }

        fn close(self: Box<Self>) -> bool {
            false
        }
    }

    #[test]
    fn a_sample_cancelled_after_it_was_issued_does_not_move_the_boundary_or_exclude_unread_candidates() {
        let cancelled = Arc::new(AtomicBool::new(false));
        let mut job = test_job(&cancelled);
        job.files = (0..8).map(|index| (index, dummy_file(index))).collect();
        job.search_candidates = (0..8).map(|file| Range { file, offset: 0, length: MIB, grade: 1 }).collect();
        let flag = Arc::clone(&cancelled);
        // 후보 4 는 미스, 6 은 적중이고, 마지막 후보 5 의 표본은 발행 뒤 취소됨
        let mut open = |expected: &SetFile, _: &[String]| -> Result<Box<dyn RereadSource>, SkipReason> {
            Ok(match expected.file_ref {
                4 => Box::new(script(vec![slow_sync_miss()], None)) as Box<dyn RereadSource>,
                5 => Box::new(CancelWhileReading { cancelled: Arc::clone(&flag) }) as Box<dyn RereadSource>,
                _ => Box::new(script(vec![observation(true, 0.0)], None)) as Box<dyn RereadSource>,
            })
        };
        let outcome = run_round_with(job, &mut open);
        assert_eq!(outcome.stopped_reason, Some("generation_invalidated"));
        assert_eq!(outcome.search_excluded, [Range { file: 4, offset: 0, length: MIB, grade: 1 }], "취소 전에 미스로 읽은 후보만 제외함");
        assert!(outcome.excluded_ranges.iter().all(|range| range.file != 5), "취소된 표본은 미스로 세지 않음");
    }

    #[test]
    fn a_worker_thread_that_ended_before_sending_a_result_hands_back_a_stopped_outcome() {
        let started = Instant::now();
        let mut worker = RereadWorker::spawn(started).expect("작업 스레드");
        worker.cancelled = Some(Arc::new(AtomicBool::new(false)));
        worker.requested_bytes = Some(Arc::new(AtomicU64::new(4096)));
        worker.commands.send(Command::Stop).unwrap();
        worker.thread.take().unwrap().join().unwrap();
        let outcome = worker.try_outcome().expect("끊긴 회차의 결과");
        assert_eq!((outcome.stopped_reason, outcome.stop_play, outcome.requested_bytes), (Some("worker_thread_ended"), true, 4096));
        assert!(!worker.has_round_in_flight(), "진행 중 표시를 지움");
        assert!(worker.try_outcome().is_none(), "같은 결과를 두 번 돌려주지 않음");
    }
}
