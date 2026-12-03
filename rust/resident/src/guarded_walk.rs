//! 겹친 읽기로 유휴 집합을 올리고 빠짐을 확인하는 순수한 순회 규칙입니다.

use crate::constants::{GUARDED_READ_BYTES, MIB};
use crate::plan::{Range, SetData};
use crate::probe_rules::Sample;
use crate::touch_walk::{SkipReason, StopCheck, StopReason};
use std::collections::BTreeMap;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ReadObservation {
    pub cache_hit: bool,
    pub elapsed_ms: f64,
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
}

impl Default for GuardedReport {
    fn default() -> Self {
        Self { stop: StopReason::Completed, processed_bytes: 0, read_bytes: 0, cache_hits: 0, cache_misses: 0, reads: 0, retries: 0, skipped: BTreeMap::new() }
    }
}

#[derive(Debug)]
pub struct GuardedProbeReport {
    pub stop: StopReason,
    pub samples: Vec<Option<bool>>,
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

fn ranges_by_file(set: &SetData) -> Vec<(usize, Vec<Range>)> {
    let mut grouped: BTreeMap<usize, Vec<Range>> = BTreeMap::new();
    for range in &set.ranges {
        if set.files[range.file].in_roots {
            grouped.entry(range.file).or_default().push(*range);
        }
    }
    grouped.into_iter().collect()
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

fn count_probe_observation(report: &mut GuardedProbeReport, length: u64, observation: ReadObservation, record_latency: bool, stop: &mut dyn StopCheck) {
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

fn read_ranges<B: GuardedReadBackend>(backend: &mut B, file: usize, ranges: &[Range], budget_bytes: u64, report: &mut GuardedReport, stop: &mut dyn StopCheck) -> FileOutcome {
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
                next_check = report.processed_bytes.saturating_add(MIB);
            }
            if report.read_bytes.saturating_add(length) > budget_bytes {
                return FileOutcome::Stopped(StopReason::BudgetExhausted);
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
    }

    FileOutcome::Complete
}

/// 파일마다 한 번만 열어 64 KiB씩 읽고, 실패 파일은 끝에서 한 번 다시 시도합니다.
pub fn lift<B: GuardedReadBackend>(backend: &mut B, set: &SetData, budget_bytes: u64, stop: &mut dyn StopCheck) -> GuardedReport {
    let mut report = GuardedReport { stop: StopReason::Completed, ..GuardedReport::default() };
    let groups = ranges_by_file(set);
    let mut retry = Vec::new();

    for (file, ranges) in &groups {
        match read_ranges(backend, *file, ranges, budget_bytes, &mut report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(*file, reason);
                retry.push((*file, ranges.as_slice()));
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                return report;
            }
        }
    }

    for (file, ranges) in retry {
        report.retries += 1;
        report.skipped.remove(&file);
        match read_ranges(backend, file, ranges, budget_bytes, &mut report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(file, reason);
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                break;
            }
        }
    }

    report
}

fn read_samples<B: GuardedReadBackend>(
    backend: &mut B,
    file: usize,
    indices: &[usize],
    samples: &[Sample],
    budget_bytes: u64,
    report: &mut GuardedProbeReport,
    stop: &mut dyn StopCheck,
) -> FileOutcome {
    let mut session = match backend.open(file) {
        Ok(session) => session,
        Err(reason) => return FileOutcome::Skipped(reason),
    };
    let mut results = Vec::with_capacity(indices.len());

    for &index in indices {
        let sample = samples[index];
        if let Some(reason) = stop.should_stop(report.read_bytes, sample.length) {
            return FileOutcome::Stopped(reason);
        }
        if report.read_bytes.saturating_add(sample.length) > budget_bytes {
            return FileOutcome::Stopped(StopReason::BudgetExhausted);
        }

        match backend.read_at(&mut session, sample.offset, sample.length as u32, report.read_bytes, stop) {
            ReadResult::Completed(observation) => {
                count_probe_observation(report, sample.length, observation, true, stop);
                results.push((index, !observation.cache_hit));
                if let Some(reason) = stop.stop_for_read_delay() {
                    return FileOutcome::Stopped(reason);
                }
            }
            ReadResult::Failed { reason, observation } => {
                if let Some(observation) = observation {
                    count_probe_observation(report, sample.length, observation, false, stop);
                }
                return FileOutcome::Skipped(reason);
            }
            ReadResult::Stopped { reason, observation } => {
                if let Some(observation) = observation {
                    count_probe_observation(report, sample.length, observation, false, stop);
                }
                return FileOutcome::Stopped(reason);
            }
        }
    }

    for (index, missing) in results {
        report.samples[index] = Some(missing);
    }
    FileOutcome::Complete
}

/// 64개의 4 KiB 표본을 읽어 캐시에 없던 표본을 빠진 것으로 셉니다.
pub fn probe<B: GuardedReadBackend>(backend: &mut B, samples: &[Sample], budget_bytes: u64, stop: &mut dyn StopCheck) -> GuardedProbeReport {
    let mut report = GuardedProbeReport { stop: StopReason::Completed, samples: vec![None; samples.len()], read_bytes: 0, cache_hits: 0, cache_misses: 0, retries: 0, skipped: BTreeMap::new() };
    let mut groups: BTreeMap<usize, Vec<usize>> = BTreeMap::new();
    for (index, sample) in samples.iter().enumerate() {
        groups.entry(sample.file).or_default().push(index);
    }
    let mut retry = Vec::new();

    for (&file, indices) in &groups {
        match read_samples(backend, file, indices, samples, budget_bytes, &mut report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(file, reason);
                retry.push((file, indices.as_slice()));
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                return report;
            }
        }
    }

    for (file, indices) in retry {
        report.retries += 1;
        report.skipped.remove(&file);
        for &index in indices {
            report.samples[index] = None;
        }
        match read_samples(backend, file, indices, samples, budget_bytes, &mut report, stop) {
            FileOutcome::Complete => {}
            FileOutcome::Skipped(reason) => {
                report.skipped.insert(file, reason);
            }
            FileOutcome::Stopped(reason) => {
                report.stop = reason;
                break;
            }
        }
    }

    report
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::{SetFile, SetSource};
    use crate::touch_walk::StopCheck;
    use std::collections::HashMap;

    #[derive(Default)]
    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    #[derive(Default)]
    struct Fake {
        opens: Vec<usize>,
        attempts: HashMap<usize, usize>,
        hits: Vec<bool>,
        fail_first: HashMap<usize, SkipReason>,
        stop_after: Option<StopReason>,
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

        fn read_at(&mut self, session: &mut usize, _offset: u64, _length: u32, _processed: u64, _stop: &mut dyn StopCheck) -> ReadResult {
            if let Some(reason) = self.stop_after.take() {
                return ReadResult::Stopped { reason, observation: None };
            }
            let _ = session;
            let cache_hit = self.hits.pop().unwrap_or(false);
            ReadResult::Completed(ReadObservation { cache_hit, elapsed_ms: if cache_hit { 1.0 } else { 250.0 } })
        }
    }

    fn file() -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 4 * MIB, mtime_filetime: 0, in_roots: true }
    }

    fn set(ranges: Vec<Range>, files: Vec<SetFile>) -> SetData {
        let bytes = ranges.iter().map(|range| range.length).sum();
        SetData { source: SetSource::LoadPhases, built_at_filetime: 0, plays: 1, cap_bytes: bytes, bytes, files, ranges, fingerprint: 0 }
    }

    #[test]
    fn lift_counts_only_cache_misses_and_reads_in_64k_units() {
        let set = set(vec![Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES }], vec![file()]);
        let mut backend = Fake { hits: vec![false, true], ..Fake::default() };
        let report = lift(&mut backend, &set, GUARDED_READ_BYTES, &mut Never);
        assert_eq!(report.stop, StopReason::Completed);
        assert_eq!((report.reads, report.cache_hits, report.cache_misses, report.read_bytes), (2, 1, 1, GUARDED_READ_BYTES));
        assert_eq!(backend.opens, [0]);
    }

    #[test]
    fn a_skipped_file_is_retried_once_after_the_first_pass() {
        let set = set(vec![Range { file: 0, offset: 0, length: 4096 }, Range { file: 1, offset: 0, length: 4096 }], vec![file(), file()]);
        let mut backend = Fake { fail_first: HashMap::from([(0, SkipReason::OplockNotGranted(300))]), ..Fake::default() };
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!(report.stop, StopReason::Completed);
        assert!(report.skipped.is_empty());
        assert_eq!(report.retries, 1);
        assert_eq!(backend.opens, [0, 1, 0]);
    }

    #[test]
    fn probe_uses_4k_cache_misses_as_missing_samples() {
        let samples = [Sample { file: 0, offset: 0, length: 4096 }, Sample { file: 0, offset: 4096, length: 4096 }];
        let mut backend = Fake { hits: vec![false, true], ..Fake::default() };
        let report = probe(&mut backend, &samples, 4096, &mut Never);
        assert_eq!(report.samples, [Some(false), Some(true)]);
        assert_eq!((report.read_bytes, report.cache_hits, report.cache_misses), (4096, 1, 1));
    }

    #[test]
    fn a_stop_does_not_retry_a_file_or_start_another_read() {
        let set = set(vec![Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES }], vec![file()]);
        let mut backend = Fake { stop_after: Some(StopReason::GameStarted), ..Fake::default() };
        let report = lift(&mut backend, &set, u64::MAX, &mut Never);
        assert_eq!(report.stop, StopReason::GameStarted);
        assert_eq!(report.reads, 0);
        assert_eq!(backend.opens, [0]);
    }

    #[test]
    fn the_read_budget_stops_before_another_cold_chunk() {
        let set = set(vec![Range { file: 0, offset: 0, length: 2 * GUARDED_READ_BYTES }], vec![file()]);
        let mut backend = Fake::default();
        let report = lift(&mut backend, &set, GUARDED_READ_BYTES, &mut Never);
        assert_eq!(report.stop, StopReason::BudgetExhausted);
        assert_eq!((report.reads, report.read_bytes), (1, GUARDED_READ_BYTES));
    }
}
