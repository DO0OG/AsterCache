//! `measure-refresh`: 게임 없이 새로 고침(R-4)의 효과를 재는 콘솔 명령 (5.5). 서비스 안에서는 돌지 않습니다.
//!
//! 시험용 폴더(게임 파일이 아님)의 파일을 올린 뒤 파일 단위로 반반 나눠 한쪽만 R-4 규칙으로 새로 고치고, N 분 뒤 양쪽의 남은 몫(표본 방식)과 든 읽기를 한 줄씩 냅니다.

use crate::constants::*;
use crate::os::io_priority::LowIoPriority;
use crate::os::mapping::{file_identity, open_shared, Mapper};
use crate::os::memory::memory_lists;
use crate::plan::{normalize_path, Range, SetData, SetFile};
use crate::probe_rules::{missing_ratio, pick_samples};
use crate::refresh_rules::{refresh_due, RefreshMark};
use crate::stop::StopSignal;
use crate::touch_walk::{plan_windows, probe, walk, StopCheck, StopReason, WalkOptions};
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

/// 시험용 파일 이름과 크기(MiB): 32 MiB 이하 조각 여러 개. 폴더에 이미 있는 파일과 새로 만들 양의 합이 집합 상한을 넘으면 거절합니다 (쓰기 전에 검사).
fn plan_test_files(existing_bytes: u64, mib: u64) -> Result<Vec<(String, u64)>, String> {
    if mib == 0 {
        return Err("--create-mib must be at least 1".into());
    }

    if existing_bytes.saturating_add(mib.saturating_mul(MIB)) > SET_CAP_BYTES {
        return Err(format!("{} MiB already in the folder plus {mib} MiB to create is over {} MiB; nothing was written", existing_bytes >> 20, SET_CAP_BYTES >> 20));
    }

    let (mut left, mut index, mut out) = (mib, 0, Vec::new());
    while left > 0 {
        let part = left.min(32);
        out.push((format!("refresh_test_{index:03}.bin"), part));
        (left, index) = (left - part, index + 1);
    }

    Ok(out)
}

/// `--create-mib` 로 시험용 파일을 만듭니다: 내용은 무작위 (압축·중복 제거로 줄지 않게). 총량을 먼저 검사하고, 새 파일 전용 열기(`create_new`)로 같은 이름의 파일이 있으면 덮지 않고 멈춥니다.
fn create_files(dir: &Path, mib: u64) -> Result<(), String> {
    let existing: u64 = std::fs::read_dir(dir).map(|d| d.filter_map(|e| e.ok()).filter_map(|e| e.metadata().ok()).filter(|m| m.is_file()).map(|m| m.len()).sum()).unwrap_or(0);
    let plan = plan_test_files(existing, mib)?;
    let exists = |name: &str| format!("{} already exists; not overwriting it (use an empty folder or remove it first)", dir.join(name).display());
    if let Some((name, _)) = plan.iter().find(|(name, _)| dir.join(name).exists()) {
        return Err(exists(name));
    }

    std::fs::create_dir_all(dir).map_err(|e| format!("{}: {e}", dir.display()))?;
    let mut state = crate::os::clock::filetime_now() | 1;
    for (name, part) in plan {
        let file = std::fs::OpenOptions::new().write(true).create_new(true).open(dir.join(&name)).map_err(|e| {
            if e.kind() == std::io::ErrorKind::AlreadyExists {
                exists(&name)
            } else {
                format!("{name}: {e}")
            }
        })?;
        let mut out = std::io::BufWriter::new(file);
        let mut chunk = vec![0u8; MIB as usize];
        for _ in 0..part {
            for word in chunk.chunks_exact_mut(8) {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                word.copy_from_slice(&state.to_le_bytes());
            }

            out.write_all(&chunk).map_err(|e| format!("{name}: {e}"))?;
        }

        out.into_inner().map_err(|e| format!("{name}: {}", e.into_error()))?.sync_all().map_err(|e| format!("{name}: {e}"))?;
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
        create_files(&args.dir, mib)?;
    }

    // 열린 파일의 최종 경로를 이 폴더와 대조합니다 (서비스와 같은 걸음 코드를 쓰므로).
    let roots = vec![normalize_path(&std::fs::canonicalize(&args.dir).map_err(|e| format!("{}: {e}", args.dir.display()))?.to_string_lossy())];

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
        let report = walk(&mut Mapper::new(&g.set, roots.clone()), &plan_windows(&g.set), WalkOptions { keep_views: false, read_budget_bytes: u64::MAX, stop_on_miss: false }, &mut StopOnly(stop));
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
            let report = walk(&mut Mapper::new(&g.set, roots.clone()), &plan_windows(&g.set), opts, &mut StopOnly(stop));
            g.read_bytes += report.est_read_bytes;
            g.refreshes += 1;
            g.mark = RefreshMark { at_ms: now, repurposed_bytes: lists.map_or(0, |l| l.repurposed_bytes) };
            println!("refresh #{} stopped={} read_kib_fault_estimate={}", g.refreshes, report.stop.label(), report.est_read_bytes >> 10);
        }
    }

    for g in &mut groups {
        let samples = pick_samples(&g.set, PROBE_SAMPLES);
        let result = probe(&mut Mapper::new(&g.set, roots.clone()), &samples, u64::MAX, &mut StopOnly(stop));
        g.read_bytes += result.est_read_bytes;
        let faults = result.faults;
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

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        std::env::temp_dir().join(format!("astercache_resident_measure_{}_{}", tag, std::process::id()))
    }

    #[test]
    fn r4_the_total_is_checked_before_anything_is_written() {
        assert!(plan_test_files(0, 0).is_err());
        assert!(plan_test_files(0, 2561).is_err());
        assert!(plan_test_files(1024 * MIB, 1537).is_err()); // 폴더에 이미 있는 양을 더해 넘음
        let ok = plan_test_files(0, 70).unwrap();
        assert_eq!(ok, [("refresh_test_000.bin".to_string(), 32), ("refresh_test_001.bin".to_string(), 32), ("refresh_test_002.bin".to_string(), 6)]);
        assert_eq!(plan_test_files(0, 2560).unwrap().iter().map(|(_, m)| m).sum::<u64>(), 2560);
    }

    #[test]
    fn r4_a_request_over_the_cap_creates_no_file_and_an_existing_file_is_never_overwritten() {
        let dir = temp_dir("create");
        let _ = std::fs::remove_dir_all(&dir);
        assert!(create_files(&dir, 5000).is_err());
        assert!(!dir.exists(), "거절될 요청이 폴더나 파일을 만들면 안 됨");

        create_files(&dir, 2).unwrap();
        let first = dir.join("refresh_test_000.bin");
        assert_eq!(std::fs::metadata(&first).unwrap().len(), 2 * MIB);
        std::fs::write(dir.join("refresh_test_000.bin"), b"keep me").unwrap(); // 같은 이름의 기존 파일

        let err = create_files(&dir, 2).unwrap_err();
        assert!(err.contains("already exists") && err.contains("refresh_test_000.bin"), "{err}");
        assert_eq!(std::fs::read(&first).unwrap(), b"keep me");
        assert_eq!(std::fs::read_dir(&dir).unwrap().count(), 1); // 새 파일을 하나도 더 만들지 않음
        std::fs::remove_dir_all(dir).unwrap();
    }
}
