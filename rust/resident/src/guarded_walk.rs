//! 겹친 읽기로 게임이 실행 중이 아닐 때의 범위 목록을 예열하고 캐시 점검을 하는 순수한 순회 규칙입니다.

use crate::constants::{CACHE_HIT_MAX_MS, GUARDED_READ_BYTES, MIB, PROBE_MISS_COST_BYTES, REREAD_PENDING_HIT_MAX_MS};
use crate::plan::{Range, SetData};
use crate::probe_rules::Sample;
use std::collections::{BTreeMap, HashSet};

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ReadObservation {
    pub cache_hit: bool,
    /// 읽기를 발행한 때부터 완료(또는 마지막으로 본 때)까지의 시간.
    pub elapsed_ms: f64,
    /// 호출 직후 `OVERLAPPED.Internal` 이 대기 중이었는가, 그리고 호출부터 그 값을 읽은 직후까지 걸린 시간 (적중 판별의 근거, 실측용).
    pub pending_at_return: bool,
    pub issue_ms: f64,
    /// R4 에서 대기 중인 요청을 취소한 뒤 완료까지 기다린 시간.
    pub cancel_wait_ms: f64,
    /// R4 전용 판정 보류: 반환 때 대기 중이었고 분류 시점에는 완료돼 있었지만 캐시 적중 기준(`REREAD_PENDING_HIT_MAX_MS`)은 넘고 1 ms 미만인 읽기. 적중으로 세지 않되 그 범위를 제외하지는 않습니다.
    pub undecided: bool,
    /// R4 전용: 캐시 적중도 판정 보류도 아니지만 분류 시점에 읽기가 이미 완료돼 있었는가(스레드가 밀려 늦었을 수 있음). 같은 범위의 다른 위치에서 표본을 한 번 더 읽어 확인합니다.
    pub recheckable: bool,
    /// 분류에 쓴 값: 호출 직전부터 완료 여부를 다시 읽은 직후까지의 시간(실측용). `elapsed_ms` 는 완료를 기다린 뒤 갱신됩니다.
    pub checked_ms: f64,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub enum ReadResult {
    Completed(ReadObservation),
    Failed { reason: SkipReason, observation: Option<ReadObservation> },
    Stopped { reason: StopReason, observation: Option<ReadObservation> },
}

pub trait GuardedReadBackend {
    type Session;

    fn open(&mut self, file: usize) -> Result<Self::Session, SkipReason>;
    fn read_at(&mut self, session: &mut Self::Session, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck) -> ReadResult;
}

/// 게임이 실행 중이 아닐 때의 읽기는 분류 시점에 완료됐고 호출부터 그 시점까지 짧으면 캐시 적중입니다.
/// R4 는 분류 시점에 완료돼 있어야 하고, 반환 때 대기 중이 아니었으면 호출이 짧아야(`max_ms`), 대기 중이었으면 분류 시점까지 `REREAD_PENDING_HIT_MAX_MS` 미만이어야 합니다.
/// 비동기 핸들의 캐시 읽기는 반환 때 대기 중으로 보이는데, 실측에서 수 마이크로초 안에 끝났고 캐시에 없는 읽기는 100 마이크로초 이상 걸렸습니다.
pub fn is_cache_hit(pending_at_return: bool, completed_at_check: bool, issue_ms: f64, elapsed_ms: f64, max_ms: f64, reread: bool) -> bool {
    if reread {
        completed_at_check && if pending_at_return { elapsed_ms < REREAD_PENDING_HIT_MAX_MS } else { issue_ms < max_ms }
    } else {
        completed_at_check && elapsed_ms < max_ms
    }
}

/// R4 판정 보류: 캐시 적중은 아니지만 대기 중으로 반환한 뒤 분류 시점에 완료돼 있었고 `CACHE_HIT_MAX_MS`(1 ms) 미만인 읽기.
/// 캐시에서 읽었어도 스레드가 밀리면 이 구간에 들 수 있고, 하드디스크에서 디스크로 간 읽기는 보통 이 구간을 넘습니다.
pub fn is_undecided(cache_hit: bool, pending_at_return: bool, completed_at_check: bool, elapsed_ms: f64) -> bool {
    !cache_hit && pending_at_return && completed_at_check && elapsed_ms < CACHE_HIT_MAX_MS
}

#[derive(Debug)]
pub struct GuardedReport {
    pub stop: StopReason,
    pub processed_bytes: u64,
    /// 캐시에 없던 읽기로 판별한 요청 바이트입니다.
    pub read_bytes: u64,
    pub cache_hits: u64,
    pub cache_misses: u64,
    pub reads: u64,
    pub retries: u64,
    pub skipped: BTreeMap<usize, SkipReason>,
    /// 끝까지 읽은 범위를 읽은 순서대로 적습니다. 열기 실패로 다시 시도한 파일의 범위는 다시 읽은 때 한 번 더 나옵니다.
    pub completed_ranges: Vec<Range>,
}

impl Default for GuardedReport {
    fn default() -> Self {
        Self { stop: StopReason::Completed, processed_bytes: 0, read_bytes: 0, cache_hits: 0, cache_misses: 0, reads: 0, retries: 0, skipped: BTreeMap::new(), completed_ranges: Vec::new() }
    }
}

#[derive(Debug)]
pub struct GuardedProbeReport {
    pub stop: StopReason,
    /// 표본마다 첫 관측: 캐시에 없었으면 `Some(true)`. 읽지 못했으면 `None`. 한 번 정해진 값은 재시도에서도 바꾸지 않습니다.
    pub samples: Vec<Option<bool>>,
    /// 예산에 단 읽기 바이트: 캐시에 없는 표본 하나를 `PROBE_MISS_COST_BYTES` 로 셉니다.
    pub read_bytes: u64,
    pub cache_hits: u64,
    pub cache_misses: u64,
    pub retries: u64,
    pub skipped: BTreeMap<usize, SkipReason>,
}

enum FileOutcome {
    Complete,
    Skipped(SkipReason),
    Stopped(StopReason),
}

/// 계획 파일의 순서에서 연달아 나오는 같은 파일의 범위 묶음. 떨어져 다시 나오는 파일은 다른 묶음이라 그때 다시 엽니다.
struct Segment<T> {
    file: usize,
    items: Vec<T>,
}

fn push_segment<T>(segments: &mut Vec<Segment<T>>, file: usize, item: T) {
    match segments.last_mut() {
        Some(last) if last.file == file => last.items.push(item),
        _ => segments.push(Segment { file, items: vec![item] }),
    }
}

fn range_segments(set: &SetData) -> Vec<Segment<Range>> {
    let mut segments = Vec::new();
    for range in set.ranges.iter().filter(|r| set.files[r.file].in_roots) {
        push_segment(&mut segments, range.file, *range);
    }
    segments
}

fn count_observation(report: &mut GuardedReport, length: u64, observation: ReadObservation, record_latency: bool, stop: &mut dyn StopCheck) {
    report.reads += 1;
    if observation.cache_hit {
        report.cache_hits += 1;
    } else {
        report.cache_misses += 1;
        report.read_bytes = report.read_bytes.saturating_add(length);
    }
    if record_latency {
        stop.on_cache_read(observation.cache_hit, length, observation.elapsed_ms);
    }
    stop.on_read_progress(report.read_bytes);
}

fn count_probe_observation(report: &mut GuardedProbeReport, observation: ReadObservation, record_latency: bool, length: u64, stop: &mut dyn StopCheck) {
    if observation.cache_hit {
        report.cache_hits += 1;
    } else {
        report.cache_misses += 1;
        report.read_bytes = report.read_bytes.saturating_add(PROBE_MISS_COST_BYTES);
    }
    if record_latency {
        stop.on_cache_read(observation.cache_hit, length, observation.elapsed_ms);
    }
    stop.on_read_progress(report.read_bytes);
}

fn read_ranges<B: GuardedReadBackend>(
    backend: &mut B,
    file: usize,
    ranges: &[Range],
    budget_bytes: u64,
    budget_stop_reason: StopReason,
    report: &mut GuardedReport,
    stop: &mut dyn StopCheck,
) -> FileOutcome {
    // 파일을 열기 직전에 멈춤 조건(게임 시작·서비스 정지·계획 파일 변경)을 봅니다.
    if let Some(reason) = stop.should_stop(report.processed_bytes, GUARDED_READ_BYTES) {
        return FileOutcome::Stopped(reason);
    }
    match stop.before_open(file) {
        OpenGate::Open => {}
        OpenGate::Skip(reason) => return FileOutcome::Skipped(reason),
        OpenGate::Stop(reason) => return FileOutcome::Stopped(reason),
    }
    let mut session = match backend.open(file) {
        Ok(session) => session,
        Err(reason) => return FileOutcome::Skipped(reason),
    };

    let mut next_check = report.processed_bytes;
    for range in ranges {
        let mut offset = range.offset;
        let mut remaining = range.length;
        while remaining > 0 {
            let length = remaining.min(GUARDED_READ_BYTES);
            if report.processed_bytes >= next_check {
                if let Some(reason) = stop.should_stop(report.processed_bytes, length) {
                    return FileOutcome::Stopped(reason);
                }
                if stop.file_interrupted(file) {
                    return FileOutcome::Skipped(SkipReason::FileChanged);
                }
                next_check = report.processed_bytes.saturating_add(MIB);
            }
            if report.read_bytes.saturating_add(length) > budget_bytes {
                return FileOutcome::Stopped(budget_stop_reason);
            }

            match backend.read_at(&mut session, offset, length as u32, report.processed_bytes, stop) {
                ReadResult::Completed(observation) => {
                    count_observation(report, length, observation, true, stop);
                    report.processed_bytes = report.processed_bytes.saturating_add(length);
                    offset += length;
                    remaining -= length;
                    if let Some(reason) = stop.stop_for_read_delay() {
                        return FileOutcome::Stopped(reason);
                    }
                }
                ReadResult::Failed { reason, observation } => {
                    if let Some(observation) = observation {
                        count_observation(report, length, observation, false, stop);
                    }
                    return FileOutcome::Skipped(reason);
                }
                ReadResult::Stopped { reason, observation } => {
                    if let Some(observation) = observation {
                        count_observation(report, length, observation, false, stop);
                    }
                    return FileOutcome::Stopped(reason);
                }
            }
        }
        report.completed_ranges.push(*range);
    }

    FileOutcome::Complete
}

/// 계획 파일의 순서대로 읽습니다: 연달아 나오는 같은 파일의 범위만 한 번 연 핸들로 읽고, 열지 못한 파일은 그 순회에서 다시 열지 않고 끝에서 한 번 다시 시도합니다.
pub fn lift<B: GuardedReadBackend>(backend: &mut B, set: &SetData, budget_bytes: u64, stop: &mut dyn StopCheck) -> GuardedReport {
    lift_with_budget_stop(backend, set, budget_bytes, StopReason::BudgetExhausted, stop)
}

pub fn lift_with_budget_stop<B: GuardedReadBackend>(backend: &mut B, set: &SetData, budget_bytes: u64, budget_stop_reason: StopReason, stop: &mut dyn StopCheck) -> GuardedReport {
    let mut report = GuardedReport { stop: StopReason::Completed, ..GuardedReport::default() };
    // 예열할 범위 목록 (`SetData::lift_set`) 은 게임이 실행 중이 아닐 때만 예열하는 파일을 맨 뒤에 붙입니다. 기존 범위의 재시도가 그 범위보다 먼저 오도록 두 묶음을 따로 돌립니다.
    let idle_from = set.files.len().saturating_sub(set.idle.files.len());
    let (base, idle): (Vec<_>, Vec<_>) = range_segments(set).into_iter().partition(|segment| segment.file < idle_from);
    for group in [&base, &idle] {
        if !lift_group(backend, group, budget_bytes, budget_stop_reason, &mut report, stop) {
            break;
        }
    }

    report
}

/// 한 묶음을 읽고 (열지 못한 파일은 묶음 끝에서 한 번 다시 시도) 계속해도 되는지 돌려줍니다: 멈춤이 정해지면 `report.stop` 에 남기고 false.
fn lift_group<B: GuardedReadBackend>(backend: &mut B, segments: &[Segment<Range>], budget_bytes: u64, budget_stop_reason: StopReason, report: &mut GuardedReport, stop: &mut dyn StopCheck) -> bool {
    let mut retry: Vec<&Segment<Range>> = Vec::new();
    for segment in segments {
        if report.skipped.contains_key(&segment.file) {
            retry.push(segment);
            continue;
        }
        match read_ranges(backend, segment.file, &segment.items, budget_bytes, budget_stop_reason, report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(segment.file, reason);
                retry.push(segment);
                // 열기·RWH 실패 직후에도 멈춤을 확인합니다 (실패가 이어져도 멈춤 확인 없이 다음 파일로 넘어가지 않게).
                if let Some(reason) = stop.should_stop(report.processed_bytes, GUARDED_READ_BYTES) {
                    report.stop = reason;
                    return false;
                }
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                return false;
            }
        }
    }

    let mut retried: HashSet<usize> = HashSet::new();
    let mut failed_again: HashSet<usize> = HashSet::new();
    for segment in retry {
        if failed_again.contains(&segment.file) {
            continue;
        }
        if retried.insert(segment.file) {
            report.retries += 1;
            report.skipped.remove(&segment.file);
        }
        match read_ranges(backend, segment.file, &segment.items, budget_bytes, budget_stop_reason, report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(segment.file, reason);
                failed_again.insert(segment.file);
                if let Some(reason) = stop.should_stop(report.processed_bytes, GUARDED_READ_BYTES) {
                    report.stop = reason;
                    return false;
                }
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                return false;
            }
        }
    }

    true
}

#[allow(clippy::too_many_arguments)] // 멈춘 사유 인자 하나를 더하는 변경이라 구조체로 묶지 않음
fn read_samples<B: GuardedReadBackend>(
    backend: &mut B,
    file: usize,
    indices: &[usize],
    samples: &[Sample],
    budget_bytes: u64,
    budget_stop_reason: StopReason,
    report: &mut GuardedProbeReport,
    stop: &mut dyn StopCheck,
) -> FileOutcome {
    // 이미 첫 관측이 있는 표본은 다시 읽지 않습니다 (재시도에서 이미 캐시에 올라온 표본이 캐시 적중으로 바뀌지 않게).
    let todo: Vec<usize> = indices.iter().copied().filter(|&i| report.samples[i].is_none()).collect();
    if todo.is_empty() {
        return FileOutcome::Complete;
    }
    if let Some(reason) = stop.should_stop(report.read_bytes, GUARDED_READ_BYTES) {
        return FileOutcome::Stopped(reason);
    }
    let mut session = match backend.open(file) {
        Ok(session) => session,
        Err(reason) => return FileOutcome::Skipped(reason),
    };

    for index in todo {
        let sample = samples[index];
        if let Some(reason) = stop.should_stop(report.read_bytes, sample.length) {
            return FileOutcome::Stopped(reason);
        }
        // 캐시에 없는 표본이면 미리 읽기까지 64 KiB 가 든다고 보고, 그만큼이 남아 있을 때만 읽습니다.
        if report.read_bytes.saturating_add(PROBE_MISS_COST_BYTES) > budget_bytes {
            return FileOutcome::Stopped(budget_stop_reason);
        }

        match backend.read_at(&mut session, sample.offset, sample.length as u32, report.read_bytes, stop) {
            ReadResult::Completed(observation) => {
                count_probe_observation(report, observation, true, sample.length, stop);
                report.samples[index] = Some(!observation.cache_hit);
                if let Some(reason) = stop.stop_for_read_delay() {
                    return FileOutcome::Stopped(reason);
                }
            }
            ReadResult::Failed { reason, observation } => {
                if let Some(observation) = observation {
                    count_probe_observation(report, observation, false, sample.length, stop);
                }
                return FileOutcome::Skipped(reason);
            }
            ReadResult::Stopped { reason, observation } => {
                if let Some(observation) = observation {
                    count_probe_observation(report, observation, false, sample.length, stop);
                }
                return FileOutcome::Stopped(reason);
            }
        }
    }

    FileOutcome::Complete
}

/// 64개의 4 KiB 표본을 읽어 캐시에 없던 표본을 캐시 미스로 셉니다. 순서는 표본 순서(물리 순서)를 지킵니다.
pub fn probe<B: GuardedReadBackend>(backend: &mut B, samples: &[Sample], budget_bytes: u64, stop: &mut dyn StopCheck) -> GuardedProbeReport {
    probe_with_budget_stop(backend, samples, budget_bytes, StopReason::BudgetExhausted, stop)
}

pub fn probe_with_budget_stop<B: GuardedReadBackend>(backend: &mut B, samples: &[Sample], budget_bytes: u64, budget_stop_reason: StopReason, stop: &mut dyn StopCheck) -> GuardedProbeReport {
    let mut report = GuardedProbeReport { stop: StopReason::Completed, samples: vec![None; samples.len()], read_bytes: 0, cache_hits: 0, cache_misses: 0, retries: 0, skipped: BTreeMap::new() };
    let mut segments: Vec<Segment<usize>> = Vec::new();
    for (index, sample) in samples.iter().enumerate() {
        push_segment(&mut segments, sample.file, index);
    }
    let mut retry: Vec<&Segment<usize>> = Vec::new();

    for segment in &segments {
        if report.skipped.contains_key(&segment.file) {
            retry.push(segment);
            continue;
        }
        match read_samples(backend, segment.file, &segment.items, samples, budget_bytes, budget_stop_reason, &mut report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(segment.file, reason);
                retry.push(segment);
                if let Some(reason) = stop.should_stop(report.read_bytes, GUARDED_READ_BYTES) {
                    report.stop = reason;
                    return report;
                }
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                return report;
            }
        }
    }

    let mut retried: HashSet<usize> = HashSet::new();
    let mut failed_again: HashSet<usize> = HashSet::new();
    for segment in retry {
        if failed_again.contains(&segment.file) {
            continue;
        }
        if retried.insert(segment.file) {
            report.retries += 1;
            report.skipped.remove(&segment.file);
        }
        match read_samples(backend, segment.file, &segment.items, samples, budget_bytes, budget_stop_reason, &mut report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(segment.file, reason);
                failed_again.insert(segment.file);
                if let Some(reason) = stop.should_stop(report.read_bytes, GUARDED_READ_BYTES) {
                    report.stop = reason;
                    break;
                }
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                break;
            }
        }
    }

    report
}

// ---- 단계가 함께 쓰는 공용 타입 (옛 `touch_walk` 에서 옮김) ----

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum SkipReason {
    /// 파일이 없거나 열 수 없음 (오류 번호).
    Open(i32),
    /// 열 때 공유 위반.
    SharingViolation,
    /// 파일 ID·길이·수정 시각이 계획 파일과 다름.
    IdentityChanged,
    /// 열린 핸들의 최종 경로(정션·링크를 따라간 뒤)가 허용 폴더 밖.
    OutsideRoots,
    OplockNotGranted(i32),
    OplockBroken,
    Read(i32),
    ResponseThreadUnavailable,
    /// CancelIoEx·핸들 닫기 뒤에도 완료가 확인되지 않아 I/O 버퍼를 보존했습니다.
    IoCompletionUnconfirmed,
    /// 읽기 복사 버퍼를 할당하지 못함 (R4 회차를 멈춥니다).
    OutOfMemory,
    /// 열 때 프로세스 표본을 완전하게 수집하지 못해 게임이 실행 중인지 알 수 없음 (게임이 실행 중이 아닐 때만 예열하는 파일): 그 파일은 건너뜁니다.
    ProcessSampleUnavailable,
    /// 이 순회 중에 변경 알림이 온 유휴 전용 파일: 읽던 것을 멈추고 이 순회에서는 다시 열지 않습니다.
    FileChanged,
}

impl SkipReason {
    pub fn label(&self) -> &'static str {
        match self {
            SkipReason::Open(_) => "open_failed",
            SkipReason::SharingViolation => "sharing_violation",
            SkipReason::IdentityChanged => "identity_changed",
            SkipReason::OutsideRoots => "outside_allowed_roots",
            SkipReason::OplockNotGranted(_) => "oplock_not_granted",
            SkipReason::OplockBroken => "oplock_broken",
            SkipReason::Read(_) => "read_failed",
            SkipReason::ResponseThreadUnavailable => "response_thread_unavailable",
            SkipReason::IoCompletionUnconfirmed => "io_completion_unconfirmed",
            SkipReason::OutOfMemory => "out_of_memory",
            SkipReason::ProcessSampleUnavailable => "process_sample_unavailable",
            SkipReason::FileChanged => "file_changed",
        }
    }
}

/// 단계가 멈춘 사유.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StopReason {
    Completed,
    /// 가용 메모리가 하한에 닿음: 유지 중인 것은 두고, 매핑을 유지하는 동안의 단계 해제가 이어받습니다.
    LowMemory,
    /// 가용 메모리를 조회하지 못함.
    MemoryUnknown,
    GameStarted,
    Overlap,
    DiskBusy,
    ServiceStopping,
    PlanIdle,
    /// 프로세스 표본이 실패하거나 불완전해 게임의 유무를 알 수 없음.
    ProcessSampleUnavailable,
    /// 게임이 실행된 순간의 게임 시작 시 접근 중 그 게임의 업데이트 프로세스가 실행됨.
    UpdateProcess,
    /// 범위 목록 파일의 변경 알림이 오거나 변경 감시를 세우지 못함.
    FilesChanged,
    /// 계획 파일의 길이·수정 시각이 바뀜: 단계가 끝난 뒤 바로 다시 읽음.
    PlanChanged,
    /// 읽기 예산(디스크 하루 상한이나 이번 허용량)을 다 씀.
    BudgetExhausted,
    /// 배경 읽기의 하루 상한(디스크 하루 상한의 절반)을 다 씀.
    BackgroundBudgetExhausted,
}

impl StopReason {
    pub fn label(self) -> &'static str {
        match self {
            StopReason::Completed => "completed",
            StopReason::LowMemory => "low_available_memory",
            StopReason::MemoryUnknown => "available_memory_unknown",
            StopReason::GameStarted => "game_started",
            StopReason::Overlap => "overlap",
            StopReason::DiskBusy => "disk_busy",
            StopReason::ServiceStopping => "service_stopping",
            StopReason::PlanIdle => "plan_idle",
            StopReason::ProcessSampleUnavailable => "process_sample_unavailable",
            StopReason::UpdateProcess => "update_process_started",
            StopReason::FilesChanged => "set_file_changed_or_watch_failed",
            StopReason::PlanChanged => "plan_file_changed",
            StopReason::BudgetExhausted => "read_budget_exhausted",
            StopReason::BackgroundBudgetExhausted => "background_daily_read_budget_exhausted",
        }
    }
}

/// 파일을 열기 직전의 관문 결과: 열거나, 그 파일만 건너뛰거나, 순회를 멈춥니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OpenGate {
    Open,
    Skip(SkipReason),
    Stop(StopReason),
}

/// 묶음을 시작하기 전마다 불러 멈출지 묻습니다 (프로세스 표본·가용 메모리·기한·취소·변경 신호는 호출한 쪽이 봄).
pub trait StopCheck {
    fn should_stop(&mut self, touched_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason>;

    /// 파일을 열기 직전마다 부릅니다 (`should_stop` 다음). 기본은 그냥 엶: 유휴 전용 파일처럼 열기 직전에 따로 확인할 것이 있는 호출자만 바꿉니다.
    fn before_open(&mut self, _file: usize) -> OpenGate {
        OpenGate::Open
    }

    /// 읽는 도중 (묶음 진행 1 MiB 마다) 그 파일을 더 읽지 말아야 하는가: 그 파일에만 해당하는 변경 알림용입니다.
    fn file_interrupted(&mut self, _file: usize) -> bool {
        false
    }

    /// ReadFile 을 실제로 호출하기 직전에 요청 길이를 예산 진행량에 반영합니다.
    fn on_read_request(&mut self, _bytes: u64) {}

    /// 기본 구현은 바로 발행합니다. R4 는 중단 표시와 ReadFile 발행을 잠금으로 직렬화합니다.
    fn with_read_issue(&mut self, bytes: u64, issue: &mut dyn FnMut() -> bool) -> bool {
        if issue() {
            self.on_read_request(bytes);
            true
        } else {
            false
        }
    }

    fn should_interrupt(&mut self, touched_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason> {
        self.should_stop(touched_bytes, next_bundle_bytes)
    }

    /// 겹친 읽기의 실제 캐시 미스 바이트 누계를 알립니다 (호출한 쪽이 예산을 단계 도중에도 저장하게 함).
    fn on_read_progress(&mut self, _read_bytes: u64) {}

    fn on_cache_read(&mut self, _cache_hit: bool, _bytes: u64, _elapsed_ms: f64) {}

    /// R4: 캐시 밖(디스크)으로 간 것으로 분류한 요청을 취소 완료를 기다리기 전에 알립니다.
    fn on_disk_read(&mut self, _bytes: u64) {}

    fn stop_for_read_delay(&mut self) -> Option<StopReason> {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::{SetFile, SetSource};
    use std::collections::HashMap;

    #[derive(Default)]
    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    /// `from` 번째 `should_stop` 호출부터 멈춥니다.
    struct StopFromCall {
        calls: usize,
        from: usize,
    }
    impl StopCheck for StopFromCall {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            self.calls += 1;
            (self.calls >= self.from).then_some(StopReason::GameStarted)
        }
    }

    #[derive(Default)]
    struct Fake {
        opens: Vec<usize>,
        attempts: HashMap<usize, usize>,
        hits: Vec<bool>,
        fail_first: HashMap<usize, SkipReason>,
        stop_after: Option<StopReason>,
        /// 이 번호(0부터)의 읽기가 깨짐으로 실패합니다 (한 번만).
        fail_read_number: Option<usize>,
        reads_done: usize,
        read_offsets: Vec<(usize, u64)>,
    }

    impl GuardedReadBackend for Fake {
        type Session = usize;

        fn open(&mut self, file: usize) -> Result<usize, SkipReason> {
            self.opens.push(file);
            let attempt = self.attempts.entry(file).or_default();
            *attempt += 1;
            if *attempt == 1 {
                if let Some(reason) = self.fail_first.get(&file) {
                    return Err(*reason);
                }
            }
            Ok(file)
        }

        fn read_at(&mut self, session: &mut usize, offset: u64, _length: u32, _processed: u64, _stop: &mut dyn StopCheck) -> ReadResult {
            if let Some(reason) = self.stop_after.take() {
                return ReadResult::Stopped { reason, observation: None };
            }
            let number = self.reads_done;
            self.reads_done += 1;
            if self.fail_read_number == Some(number) {
                self.fail_read_number = None;
                return ReadResult::Failed { reason: SkipReason::OplockBroken, observation: None };
            }
            self.read_offsets.push((*session, offset));
            let cache_hit = self.hits.pop().unwrap_or(false);
            ReadResult::Completed(ReadObservation {
                cache_hit,
                elapsed_ms: if cache_hit { 1.0 } else { 250.0 },
                pending_at_return: !cache_hit,
                issue_ms: 0.0,
                cancel_wait_ms: 0.0,
                undecided: false,
                recheckable: false,
                checked_ms: 0.0,
            })
        }
    }

    fn file() -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 4 * MIB, mtime_filetime: 0, in_roots: true, hold: true, change_time: None }
    }

    fn set(ranges: Vec<Range>, files: Vec<SetFile>) -> SetData {
        let bytes = ranges.iter().map(|range| range.length).sum();
        SetData {
            source: SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 1,
            cap_bytes: bytes,
            bytes,
            files,
            ranges,
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        }
    }

    #[test]
    fn idle_reads_that_complete_before_classification_count_as_hits_but_reread_counts_a_pending_return_as_a_hit_only_when_it_finishes_quickly() {
        assert!(is_cache_hit(false, true, 0.05, 0.05, 1.0, false));
        assert!(is_cache_hit(true, true, 0.05, 0.2, 1.0, false), "펜딩 반환 뒤 확인 전에 완료된 짧은 유휴 읽기");
        assert!(!is_cache_hit(true, false, 0.05, 0.05, 1.0, false));
        assert!(!is_cache_hit(true, true, 0.05, 1.0, 1.0, false)); // 확인까지 문턱 이상 걸렸으면 디스크 읽기
        assert!(is_cache_hit(false, true, 0.05, 0.05, 1.0, true));
        assert!(is_cache_hit(true, true, 0.01, 0.02, 1.0, true), "R4: 반환 때 대기 중이어도 분류 시점까지 짧게 끝났으면 캐시 적중");
        assert!(!is_cache_hit(true, true, 0.01, 0.2, 1.0, true), "R4: 대기 중이었고 분류 시점까지 0.1 ms 이상 걸렸으면 디스크 읽기일 수 있음");
        assert!(!is_cache_hit(true, false, 0.01, 0.02, 1.0, true), "R4: 분류 시점에 완료되지 않았으면 빗나감");
        // 세 구간: 0.1 ms 미만은 적중, 0.1 ms 이상 1 ms 미만에 완료가 확인되면 판정 보류, 1 ms 이상이거나 완료 미확인은 미확인
        assert!(is_cache_hit(true, true, 0.01, 0.099, 1.0, true) && !is_undecided(true, true, true, 0.099));
        assert!(!is_cache_hit(true, true, 0.01, 0.5, 1.0, true) && is_undecided(false, true, true, 0.5));
        assert!(!is_undecided(false, true, true, 1.0), "1 ms 이상은 미확인");
        assert!(!is_undecided(false, true, false, 0.5), "완료가 확인되지 않았으면 미확인");
        assert!(!is_undecided(false, false, true, 0.5), "대기 중으로 반환하지 않은 느린 읽기는 디스크 읽기");
        assert!(!is_cache_hit(false, true, 1.0, 1.0, 1.0, true));
    }

    #[test]
    fn lift_counts_only_cache_misses_and_reads_in_64k_units() {
        let set = set(vec![Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES, grade: 0 }], vec![file()]);
        let mut backend = Fake { hits: vec![false, true], ..Fake::default() };
        let report = lift(&mut backend, &set, GUARDED_READ_BYTES, &mut Never);
        assert_eq!(report.stop, StopReason::Completed);
        assert_eq!((report.reads, report.cache_hits, report.cache_misses, report.read_bytes), (2, 1, 1, GUARDED_READ_BYTES));
        assert_eq!(backend.opens, [0]);
    }

    #[test]
    fn r5_files_that_may_not_be_held_are_still_lifted_in_the_plan_order_whatever_their_grade() {
        let sparse = SetFile { hold: false, ..file() };
        let set = set(vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 7 }], vec![sparse, file()]);
        let mut backend = Fake::default();
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!((report.stop, backend.opens.clone()), (StopReason::Completed, vec![0, 1]));
    }

    #[test]
    fn the_retry_of_a_skipped_set_file_comes_before_the_idle_only_ranges() {
        let ranges = vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }, Range { file: 2, offset: 0, length: 4096, grade: 0 }];
        let mut set = set(ranges, vec![file(), file(), file()]);
        set.idle.files = vec![file()]; // 예열할 범위 목록의 맨 뒤 파일 하나가 게임이 실행 중이 아닐 때만 예열하는 파일
        let mut backend = Fake { fail_first: HashMap::from([(0, SkipReason::OplockNotGranted(300))]), ..Fake::default() };
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!((report.stop, report.retries), (StopReason::Completed, 1));
        assert_eq!(backend.opens, [0, 1, 0, 2]);
    }

    /// 파일을 열기 직전의 관문과 읽는 도중의 파일별 중단만 정해진 대로 답하는 점검기.
    struct Gate {
        before_open: HashMap<usize, OpenGate>,
        interrupted: Option<usize>,
    }
    impl StopCheck for Gate {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
        fn before_open(&mut self, file: usize) -> OpenGate {
            self.before_open.get(&file).copied().unwrap_or(OpenGate::Open)
        }
        fn file_interrupted(&mut self, file: usize) -> bool {
            self.interrupted == Some(file)
        }
    }

    #[test]
    fn the_open_gate_skips_one_file_or_stops_the_walk_before_the_file_is_opened() {
        let ranges = vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }];
        let set = set(ranges, vec![file(), file()]);
        let mut backend = Fake::default();
        let mut gate = Gate { before_open: HashMap::from([(0, OpenGate::Skip(SkipReason::ProcessSampleUnavailable))]), interrupted: None };
        let report = lift(&mut backend, &set, u64::MAX, &mut gate);
        // 건너뛴 파일은 열지 않고, 끝에서 한 번 다시 시도해도 같은 답이라 다시 건너뜀
        assert_eq!((report.stop, backend.opens.clone()), (StopReason::Completed, vec![1]));
        assert_eq!(report.skipped.get(&0), Some(&SkipReason::ProcessSampleUnavailable));

        let mut backend = Fake::default();
        let mut gate = Gate { before_open: HashMap::from([(1, OpenGate::Stop(StopReason::GameStarted))]), interrupted: None };
        let report = lift(&mut backend, &set, u64::MAX, &mut gate);
        assert_eq!((report.stop, backend.opens.clone()), (StopReason::GameStarted, vec![0]));
    }

    #[test]
    fn a_file_interrupted_by_its_own_change_stops_being_read_and_is_not_reopened_in_the_same_walk() {
        let set = set(vec![Range { file: 0, offset: 0, length: 3 * MIB, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }], vec![file(), file()]);
        let mut backend = Fake::default();
        let mut gate = Gate { before_open: HashMap::new(), interrupted: Some(0) };
        let report = lift(&mut backend, &set, u64::MAX, &mut gate);
        assert_eq!(report.stop, StopReason::Completed);
        assert_eq!(report.skipped.get(&0), Some(&SkipReason::FileChanged));
        assert!(!backend.read_offsets.iter().any(|(f, _)| *f == 0), "읽기 전 점검에서 멈춤");
        assert!(backend.read_offsets.iter().any(|(f, _)| *f == 1), "다른 파일은 계속 읽음");
    }

    #[test]
    fn a_skipped_file_is_retried_once_after_the_first_pass() {
        let set = set(vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }], vec![file(), file()]);
        let mut backend = Fake { fail_first: HashMap::from([(0, SkipReason::OplockNotGranted(300))]), ..Fake::default() };
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!(report.stop, StopReason::Completed);
        assert!(report.skipped.is_empty());
        assert_eq!(report.retries, 1);
        assert_eq!(backend.opens, [0, 1, 0]);
    }

    #[test]
    fn ranges_are_read_in_the_order_of_the_plan_and_only_adjacent_ranges_of_a_file_share_one_open() {
        // A 의 앞 구간 → B → A 의 먼 구간: 순서를 바꾸지 않고, 떨어져 나온 A 는 다시 엽니다.
        let ranges = vec![
            Range { file: 0, offset: 0, length: 4096, grade: 0 },
            Range { file: 0, offset: 8192, length: 4096, grade: 0 },
            Range { file: 1, offset: 0, length: 4096, grade: 0 },
            Range { file: 0, offset: 1 << 20, length: 4096, grade: 0 },
        ];
        let set = set(ranges, vec![file(), file()]);
        let mut backend = Fake::default();
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!(report.stop, StopReason::Completed);
        assert_eq!(backend.opens, [0, 1, 0]);
        assert_eq!(backend.read_offsets, [(0, 0), (0, 8192), (1, 0), (0, 1 << 20)]);
    }

    #[test]
    fn a_budget_stop_leaves_the_files_after_it_unread_in_plan_order() {
        let ranges = vec![Range { file: 1, offset: 0, length: 2 * GUARDED_READ_BYTES, grade: 0 }, Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES, grade: 0 }];
        let set = set(ranges, vec![file(), file()]);
        let mut backend = Fake::default();
        let report = lift(&mut backend, &set, 2 * GUARDED_READ_BYTES, &mut Never);
        assert_eq!(report.stop, StopReason::BudgetExhausted);
        assert_eq!(backend.read_offsets.iter().map(|(f, _)| *f).collect::<Vec<_>>(), [1, 1]);
        // 먼저 예열하기로 한 파일이 먼저
    }

    #[test]
    fn the_stop_is_checked_before_each_open_and_right_after_a_failed_open() {
        let ranges = vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }, Range { file: 2, offset: 0, length: 4096, grade: 0 }];
        let set = set(ranges, vec![file(), file(), file()]);
        // 첫 호출(첫 파일 열기 직전)에서 멈추면 하나도 열지 않음
        let mut backend = Fake::default();
        let report = lift(&mut backend, &set, u64::MAX, &mut StopFromCall { calls: 0, from: 1 });
        assert_eq!((report.stop, backend.opens.len()), (StopReason::GameStarted, 0));
        // 첫 파일을 열지 못한 직후에 멈추면 다음 파일을 열지 않음
        let mut backend = Fake { fail_first: HashMap::from([(0, SkipReason::OplockNotGranted(300))]), ..Fake::default() };
        let report = lift(&mut backend, &set, u64::MAX, &mut StopFromCall { calls: 0, from: 2 });
        assert_eq!((report.stop, backend.opens.clone()), (StopReason::GameStarted, vec![0]));
    }

    #[test]
    fn probe_uses_4k_cache_misses_as_missing_samples_and_charges_64k_for_each() {
        let samples = [Sample { file: 0, offset: 0, length: 4096 }, Sample { file: 0, offset: 1 << 20, length: 4096 }];
        let mut backend = Fake { hits: vec![true, false], ..Fake::default() }; // 뒤에서부터 꺼냄: 첫 표본은 캐시 미스, 둘째는 캐시 적중
        let report = probe(&mut backend, &samples, 2 * GUARDED_READ_BYTES, &mut Never);
        assert_eq!(report.samples, [Some(true), Some(false)]);
        assert_eq!((report.read_bytes, report.cache_hits, report.cache_misses), (PROBE_MISS_COST_BYTES, 1, 1));
        // 캐시에 없는 표본 하나의 비용(64 KiB)이 남지 않으면 읽지 않음
        let mut backend = Fake::default();
        let report = probe(&mut backend, &samples, PROBE_MISS_COST_BYTES - 1, &mut Never);
        assert_eq!((report.stop, report.samples.iter().flatten().count()), (StopReason::BudgetExhausted, 0));
    }

    #[test]
    fn a_probe_retry_keeps_the_first_observation_of_samples_already_read() {
        let samples: Vec<Sample> = (0..4).map(|i| Sample { file: 0, offset: i * (1 << 20), length: 4096 }).collect();
        // 앞 두 표본은 캐시에 없는 채로 읽히고, 셋째 읽기에서 깨짐: 재시도에서 남은 표본은 이미 캐시에 올라온 것으로 캐시 적중
        let mut backend = Fake { fail_read_number: Some(2), hits: vec![true, true, false, false], ..Fake::default() };
        let report = probe(&mut backend, &samples, u64::MAX, &mut Never);
        assert_eq!(report.samples, [Some(true), Some(true), Some(false), Some(false)]);
        assert_eq!((report.retries, backend.opens.as_slice()), (1, [0, 0].as_slice()));
        assert_eq!(backend.read_offsets.len(), 4); // 첫 관측 두 개는 다시 읽지 않음
    }

    #[test]
    // 동작 고정 테스트: 캐시 적중을 캐시 적중으로 세는 판정 자체(원인)는 `is_cache_hit` 와 `os/guarded_read.rs` 의 테스트가 봅니다.
    fn a_probe_that_counts_its_samples_as_hits_asks_for_no_lift_and_spends_no_budget() {
        let set = set(vec![Range { file: 0, offset: 0, length: MIB, grade: 0 }], vec![file()]);
        let samples = [Sample { file: 0, offset: 0, length: 4096 }];
        let mut backend = Fake { hits: vec![true], ..Fake::default() };
        let mut ledger = crate::budget::Ledger::default();
        let probe = probe(&mut backend, &samples, u64::MAX, &mut Never);
        let rewarm = crate::probe_rules::needs_rewarm(crate::probe_rules::missing_ratio(&probe.samples));
        if rewarm {
            let lift = lift(&mut backend, &set, u64::MAX, &mut Never);
            ledger.add_game_read_to("g", &["disk 0".into()], lift.read_bytes, crate::budget::ReadKind::Background);
        }

        assert!(!rewarm);
        assert_eq!((probe.cache_hits, probe.cache_misses, probe.read_bytes), (1, 0, 0));
        assert_eq!(backend.reads_done, 1, "적중 프로브 뒤 같은 집합을 다시 올리지 않음");
        assert_eq!(ledger.disks.get("disk 0").map_or(0, |disk| disk.read_bytes_today), 0);
    }

    #[test]
    fn a_stop_does_not_retry_a_file_or_start_another_read() {
        let set = set(vec![Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES, grade: 0 }], vec![file()]);
        let mut backend = Fake { stop_after: Some(StopReason::GameStarted), ..Fake::default() };
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!(report.stop, StopReason::GameStarted);
        assert_eq!(report.reads, 0);
        assert_eq!(backend.opens, [0]);
    }

    #[test]
    fn the_read_budget_stops_before_another_cold_chunk() {
        let set = set(vec![Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES, grade: 0 }], vec![file()]);
        let mut backend = Fake::default();
        let report = lift(&mut backend, &set, GUARDED_READ_BYTES, &mut Never);
        assert_eq!(report.stop, StopReason::BudgetExhausted);
        assert_eq!((report.reads, report.read_bytes), (1, GUARDED_READ_BYTES));
    }
}
