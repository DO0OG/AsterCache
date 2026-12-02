//! `measure-refresh`: 게임 없이 새로 고침(R-4)의 효과를 재는 콘솔 명령 (5.5). 서비스 안에서는 돌지 않습니다.
//!
//! 시험용 폴더(게임 파일이 아님)의 파일을 올린 뒤 파일 단위로 반반 나눠 한쪽만 R-4 규칙으로 새로 고치고, N 분 뒤 양쪽의 남은 몫(표본 방식)과 든 읽기를 한 줄씩 냅니다.

use crate::constants::*;
use crate::os::io_priority::LowIoPriority;
use crate::os::mapping::{file_identity, open_shared, Mapper};
use crate::os::memory::memory_lists;
use crate::plan::{Range, SetData, SetFile};
use crate::probe_rules::{missing_ratio, pick_samples};
use crate::refresh_rules::{refresh_due, RefreshMark};
use crate::stop::StopSignal;
use crate::touch_walk::{estimate_read_bytes, plan_windows, probe, walk, StopCheck, StopReason, WalkOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

pub struct MeasureArgs {
    pub dir: PathBuf,
    pub minutes: u64,
    pub create_mib: Option<u64>,
}

struct StopOnly<'a>(&'a StopSignal);

impl StopCheck for StopOnly<'_> {
    fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
        self.0.is_stopped().then_some(StopReason::ServiceStopping)
    }
}

struct Group {
    label: &'static str,
    set: SetData,
    read_bytes: u64,
    refreshes: u32,
    mark: RefreshMark,
}

/// `--create-mib` 로 시험용 파일을 만듭니다: 32 MiB 이하 파일 여러 개, 내용은 무작위 (압축·중복 제거로 줄지 않게).
fn create_files(dir: &Path, mib: u64) -> std::io::Result<()> {
    std::fs::create_dir_all(dir)?;
    let mut state = crate::os::clock::filetime_now() | 1;
    let (mut left, mut index) = (mib, 0);
    while left > 0 {
        let part = left.min(32);
        let mut out = std::io::BufWriter::new(std::fs::File::create(dir.join(format!("refresh_test_{index:03}.bin")))?);
        let mut chunk = vec![0u8; MIB as usize];
        for _ in 0..part {
            for word in chunk.chunks_exact_mut(8) {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                word.copy_from_slice(&state.to_le_bytes());
            }

            out.write_all(&chunk)?;
        }

        out.into_inner().map_err(|e| e.into_error())?.sync_all()?;
        (left, index) = (left - part, index + 1);
    }

    Ok(())
}

fn set_of(paths: &[PathBuf]) -> Result<SetData, String> {
    let mut files = Vec::new();
    let mut ranges = Vec::new();
    for p in paths {
        let path = p.to_string_lossy().into_owned();
        let file = open_shared(&path).map_err(|e| format!("{path}: {}", e.label()))?;
        let (file_ref, length, mtime_filetime) = file_identity(&file).ok_or_else(|| format!("{path}: identity unavailable"))?;
        ranges.push(Range { file: files.len(), offset: 0, length });
        files.push(SetFile { path, file_ref, length, mtime_filetime, in_roots: true });
    }

    let bytes = ranges.iter().map(|r| r.length).sum();
    Ok(SetData { built_at_filetime: 0, plays: 0, cap_bytes: bytes, bytes, files, ranges, fingerprint: 0 })
}

pub fn run(args: &MeasureArgs, stop: &StopSignal) -> Result<(), String> {
    if let Some(mib) = args.create_mib {
        create_files(&args.dir, mib).map_err(|e| format!("create files: {e}"))?;
    }

    let mut paths: Vec<PathBuf> = std::fs::read_dir(&args.dir)
        .map_err(|e| format!("{}: {e}", args.dir.display()))?
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| p.is_file() && std::fs::metadata(p).is_ok_and(|m| m.len() > 0))
        .collect();
    paths.sort();
    if paths.len() < 2 {
        return Err("need at least two non-empty test files in the folder (use --create-mib)".into());
    }

    let (refreshed, control): (Vec<_>, Vec<_>) = paths.iter().enumerate().partition(|(i, _)| i % 2 == 0);
    let build = |label, part: Vec<(usize, &PathBuf)>| -> Result<Group, String> {
        let list: Vec<PathBuf> = part.into_iter().map(|(_, p)| p.clone()).collect();
        Ok(Group { label, set: set_of(&list)?, read_bytes: 0, refreshes: 0, mark: RefreshMark { at_ms: 0, repurposed_bytes: 0 } })
    };
    let mut groups = [build("refreshed", refreshed)?, build("control", control)?];
    if groups.iter().map(|g| g.set.bytes).sum::<u64>() > SET_CAP_BYTES {
        return Err("test files are over 2560 MiB".into());
    }

    let _low = LowIoPriority::enter().ok_or("could not lower the I/O priority")?;
    let started = Instant::now();
    let now_ms = |t: &Instant| t.elapsed().as_millis() as u64;
    for g in &mut groups {
        let report = walk(&mut Mapper::new(&g.set), &plan_windows(&g.set), WalkOptions { keep_views: false, read_budget_bytes: u64::MAX, stop_on_miss: false }, &mut StopOnly(stop));
        g.read_bytes += report.est_read_bytes;
        g.mark = RefreshMark { at_ms: now_ms(&started), repurposed_bytes: memory_lists().map_or(0, |l| l.repurposed_bytes) };
        println!("lifted group={} files={} mib={} read_kib_fault_estimate={}", g.label, g.set.files.len(), g.set.bytes >> 20, report.est_read_bytes >> 10);
    }

    let end_ms = args.minutes * 60_000 + now_ms(&started);
    while now_ms(&started) < end_ms {
        if stop.sleep(Duration::from_millis(REFRESH_CHECK_MS)) {
            break;
        }

        let g = &mut groups[0]; // 새로 고치는 쪽만
        let now = now_ms(&started);
        let lists = memory_lists();
        if refresh_due(&g.mark, now, lists) {
            let opts = WalkOptions { keep_views: false, read_budget_bytes: u64::MAX, stop_on_miss: true };
            let report = walk(&mut Mapper::new(&g.set), &plan_windows(&g.set), opts, &mut StopOnly(stop));
            g.read_bytes += report.est_read_bytes;
            g.refreshes += 1;
            g.mark = RefreshMark { at_ms: now, repurposed_bytes: lists.map_or(0, |l| l.repurposed_bytes) };
            println!("refresh #{} stopped={} read_kib_fault_estimate={}", g.refreshes, report.stop.label(), report.est_read_bytes >> 10);
        }
    }

    for g in &mut groups {
        let samples = pick_samples(&g.set, PROBE_SAMPLES);
        let faults = probe(&mut Mapper::new(&g.set), &samples);
        g.read_bytes += faults.iter().flatten().map(|f| estimate_read_bytes(*f, PROBE_BYTES)).sum::<u64>();
        let remaining = missing_ratio(&faults).map(|m| (1.0 - m) * 100.0);
        println!(
            "group={} files={} mib={} minutes={} refreshes={} remaining_in_memory_pct={} (hard-fault probe, {} samples) read_mib_fault_estimate={:.1}",
            g.label,
            g.set.files.len(),
            g.set.bytes >> 20,
            args.minutes,
            g.refreshes,
            remaining.map_or("unknown".to_string(), |r| format!("{r:.1}")),
            faults.iter().flatten().count(),
            g.read_bytes as f64 / MIB as f64
        );
    }

    Ok(())
}
