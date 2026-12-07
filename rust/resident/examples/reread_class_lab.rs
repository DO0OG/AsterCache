//! 실측용 예제(제품 명령이 아님, CI 에서 돌지 않음): 게임 중 다시 읽기의 표본 읽기(4 KiB)가 파일 캐시에 있는 페이지에서도
//! "캐시 적중으로 확인됨"으로 분류되는지 조건별로 잽니다. 다시 읽기 경로의 실제 함수(`GuardedFile::open_reread`, `read_at_reread`)를 부릅니다.
//!
//! `--hdd <큰 읽기 전용 파일>` 은 그 파일 전체에 고르게 흩은 4 KiB 표본 200개를 두 번 읽어 판정에 쓰인 시간(`issue_ms`, `checked_ms`)과 세 구간 건수를 찍습니다(다른 조건은 실행하지 않음).
//! 사용: `reread_class_lab --dir <임시 폴더> [--mib <크기>] [--samples <N>] [--cold <파일 캐시에 없을 큰 읽기 전용 파일>] [--busy]`
//! `--busy` 는 코어 수만큼 계산 스레드를 돌려 CPU 를 모두 바쁘게 한 상태에서 표본 200개를 잽니다(약 수 초).
//! `--cold` 파일은 읽기만 하며(시스템 설치 캐시 같은 게임 파일이 아닌 것), 캐시에 없는 읽기의 시간 분포를 얻는 데 씁니다.
//! 표준 출력(JSON 한 줄씩): 조건마다 표본별 분류·걸린 시간과 요약. 끝나면 만든 임시 파일을 지웁니다.

use astercache_resident::guarded_walk::{ReadResult, StopCheck, StopReason};
use astercache_resident::os::guarded_read::{file_identity, GuardedFile};
use astercache_resident::plan::{normalize_path, SetFile};
use serde_json::json;
use std::fs::File;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use windows_sys::Win32::System::Threading::{GetCurrentThread, SetThreadPriority, THREAD_MODE_BACKGROUND_BEGIN, THREAD_PRIORITY_BELOW_NORMAL};

struct Never;
impl StopCheck for Never {
    fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
        None
    }
}

fn say(value: serde_json::Value) {
    println!("{value}");
    std::io::stdout().flush().ok();
}

/// 파일 전체를 일반 읽기로 읽어 파일 캐시에 올립니다.
fn warm(path: &Path) {
    let mut file = File::open(path).unwrap();
    let mut buffer = vec![0u8; 1 << 20];
    while file.read(&mut buffer).unwrap() > 0 {}
}

fn expected(path: &Path) -> SetFile {
    let file = File::open(path).unwrap();
    let (file_ref, length, mtime_filetime) = file_identity(&file).unwrap();
    SetFile { path: path.to_string_lossy().into_owned(), file_ref, length, mtime_filetime, in_roots: true, hold: true, change_time: None }
}

/// 새로 연 핸들로 표본 `samples` 개를 읽고 조건 이름과 함께 분류를 찍습니다.
fn run(condition: &str, path: &Path, roots: &[String], samples: u64, length: u64, mode: &str) {
    run_with_stride(condition, path, roots, samples, length, mode, 4096 * 7);
}

/// `stride` 바이트 간격으로 표본을 읽습니다 (파일 캐시에 없는 파일을 잴 때는 선읽기가 겹치지 않게 크게 줍니다).
fn run_with_stride(condition: &str, path: &Path, roots: &[String], samples: u64, length: u64, mode: &str, stride: u64) {
    let mut guarded = match GuardedFile::open_reread(&expected(path), roots) {
        Ok(file) => file,
        Err(reason) => return say(json!({"condition": condition, "open_error": format!("{reason:?}")})),
    };
    let (mut hits, mut undecided, mut times, mut elapsed) = (0u32, 0u32, Vec::new(), Vec::new());
    // 재확인: 미확인이지만 완료돼 있던 표본은 다른 위치에서 한 번 더 읽고, 그것도 적중이 아니거나 판정 보류가 아니면 최종 제외로 셉니다.
    let (mut rechecks, mut survived, mut final_excluded) = (0u32, 0u32, 0u32);
    for i in 0..samples {
        // 서로 다른 4 KiB 조각을 읽습니다 (같은 곳을 되풀이해 읽지 않음).
        let offset = (i * stride) % (length - 4096) / 4096 * 4096;
        let result = if mode == "idle64" { guarded.read_at(offset, 64 * 1024, 0, &mut Never) } else { guarded.read_at_reread(offset, 4096, 0, &mut Never) };
        let observation = match &result {
            ReadResult::Completed(o) => Some(o),
            ReadResult::Failed { observation, .. } | ReadResult::Stopped { observation, .. } => observation.as_ref(),
        };
        if let Some(o) = observation {
            hits += u32::from(o.cache_hit && matches!(result, ReadResult::Completed(_)));
            times.push(o.issue_ms);
            elapsed.push(o.elapsed_ms);
            undecided += u32::from(o.undecided);
            if !o.cache_hit && !o.undecided {
                if o.recheckable {
                    rechecks += 1;
                    let second = guarded.read_at_reread((offset + (1 << 20)) % (length - 4096) / 4096 * 4096, 4096, 0, &mut Never);
                    match &second {
                        ReadResult::Completed(o2) if o2.cache_hit || o2.undecided => survived += 1,
                        _ => final_excluded += 1,
                    }
                } else {
                    final_excluded += 1;
                }
            }
            if condition.starts_with('F') {
                say(json!({"condition": condition, "sample": i, "cache_hit": o.cache_hit, "pending_at_return": o.pending_at_return, "issue_ms": o.issue_ms, "elapsed_ms": o.elapsed_ms}));
            }
            if i < 3 {
                say(
                    json!({"condition": condition, "sample": i, "cache_hit": o.cache_hit, "pending_at_return": o.pending_at_return, "issue_ms": o.issue_ms, "elapsed_ms": o.elapsed_ms, "completed": matches!(result, ReadResult::Completed(_))}),
                );
            }
        }
    }
    times.sort_by(|a, b| a.total_cmp(b));
    let at = |p: f64| times.get(((times.len() as f64 - 1.0) * p) as usize).copied().unwrap_or(0.0);
    elapsed.sort_by(|a, b| a.total_cmp(b));
    let end = |p: f64| elapsed.get(((elapsed.len() as f64 - 1.0) * p) as usize).copied().unwrap_or(0.0);
    let unconfirmed = samples as u32 - hits - undecided;
    say(
        json!({"condition": condition, "samples": samples, "confirmed_hits": hits, "undecided": undecided, "unconfirmed": unconfirmed, "rechecks": rechecks, "recheck_survived": survived, "final_excluded": final_excluded, "issue_ms_p50": at(0.5), "issue_ms_p90": at(0.9), "issue_ms_max": at(1.0), "elapsed_ms_p50": end(0.5), "elapsed_ms_p99": end(0.99), "elapsed_ms_max": end(1.0)}),
    );
    guarded.close();
}

/// 하드디스크의 큰 파일에서 파일 전체에 고르게 흩은 4 KiB 표본 200개를 두 번 읽어(둘째는 파일 캐시에 있음) 판정에 쓰인 시간과 세 구간 건수를 찍습니다.
/// 읽기 전용이고 내용은 버립니다(해석하지 않음). 읽은 양은 200 × 4 KiB 입니다.
fn run_hdd(path: &Path) {
    let roots = vec![normalize_path(&path.parent().unwrap().to_string_lossy())];
    let length = std::fs::metadata(path).unwrap().len();
    let mut guarded = match GuardedFile::open_reread(&expected(path), &roots) {
        Ok(file) => file,
        Err(reason) => return say(json!({"hdd_open_error": format!("{reason:?}")})),
    };
    let samples = 200u64;
    for pass in ["first_read", "second_read_cached"] {
        let (mut hit, mut undecided, mut unconfirmed_done, mut unconfirmed_pending) = (0, 0, 0, 0);
        let (mut issue, mut checked, mut elapsed) = (Vec::new(), Vec::new(), Vec::new());
        for i in 0..samples {
            let offset = (i * (length / samples)) / 4096 * 4096;
            let result = guarded.read_at_reread(offset, 4096, 0, &mut Never);
            let observation = match &result {
                ReadResult::Completed(o) => Some(*o),
                ReadResult::Failed { observation, .. } | ReadResult::Stopped { observation, .. } => *observation,
            };
            let Some(o) = observation else { continue };
            if o.cache_hit {
                hit += 1;
            } else if o.undecided {
                undecided += 1;
            } else if o.recheckable {
                unconfirmed_done += 1;
            } else {
                unconfirmed_pending += 1;
            }
            issue.push(o.issue_ms);
            checked.push(o.checked_ms);
            elapsed.push(o.elapsed_ms);
        }
        let dist = |mut values: Vec<f64>| {
            values.sort_by(|a, b| a.total_cmp(b));
            let at = |p: f64| values.get(((values.len() as f64 - 1.0) * p) as usize).copied().unwrap_or(0.0);
            json!({"min": at(0.0), "p50": at(0.5), "p99": at(0.99), "max": at(1.0)})
        };
        say(
            json!({"hdd_pass": pass, "samples": samples, "hit": hit, "undecided": undecided, "unconfirmed_completed_at_check": unconfirmed_done, "unconfirmed_not_completed_at_check": unconfirmed_pending,
            "issue_ms": dist(issue), "checked_ms": dist(checked), "completion_elapsed_ms": dist(elapsed)}),
        );
    }
    guarded.close();
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let value = |key: &str| args.iter().position(|a| a == key).and_then(|i| args.get(i + 1)).cloned();
    if let Some(hdd) = value("--hdd") {
        return run_hdd(Path::new(&hdd));
    }
    let dir = std::path::PathBuf::from(value("--dir").expect("--dir"));
    let mib: u64 = value("--mib").map_or(64, |v| v.parse().unwrap());
    let samples: u64 = value("--samples").map_or(50, |v| v.parse().unwrap());
    std::fs::create_dir_all(&dir).unwrap();
    let path = dir.join("reread_class_lab.bin");
    let length = mib << 20;
    {
        let mut file = File::create(&path).unwrap();
        let chunk = vec![0x5au8; 1 << 20];
        for _ in 0..mib {
            file.write_all(&chunk).unwrap();
        }
    }
    let roots = vec![normalize_path(&dir.to_string_lossy())];
    warm(&path);

    run("A_fresh_handle_alone", &path, &roots, samples, length, "reread");
    run("A2_second_fresh_handle", &path, &roots, samples, length, "reread");
    run("A3_idle_path_64k_read_at", &path, &roots, samples, length, "idle64");

    // 다른 핸들이 열려만 있음
    {
        let mut other = File::open(&path).unwrap();
        other.seek(SeekFrom::Start(0)).unwrap();
        run("B_other_handle_open_idle", &path, &roots, samples, length, "reread");
    }
    // 다른 스레드가 별도 핸들로 계속 읽는 중
    {
        let stop = Arc::new(AtomicBool::new(false));
        let reader = {
            let (stop, path) = (Arc::clone(&stop), path.clone());
            std::thread::spawn(move || {
                let mut file = File::open(&path).unwrap();
                let mut buffer = vec![0u8; 1 << 20];
                while !stop.load(Ordering::Relaxed) {
                    if file.read(&mut buffer).unwrap() == 0 {
                        file.seek(SeekFrom::Start(0)).unwrap();
                    }
                }
            })
        };
        run("C_other_handle_reading", &path, &roots, samples, length, "reread");
        stop.store(true, Ordering::Relaxed);
        reader.join().unwrap();
    }
    // 낮은 우선순위 스레드(서비스의 작업 스레드와 같은 조건)와 배경 모드
    {
        let (path, roots) = (path.clone(), roots.clone());
        std::thread::spawn(move || {
            // SAFETY: 현재 스레드의 우선순위만 바꿉니다.
            unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL) };
            run("D_below_normal_thread", &path, &roots, samples, length, "reread");
            // SAFETY: 현재 스레드를 배경 모드로 바꿉니다(이 스레드는 곧 끝남).
            unsafe { SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN) };
            run("E_background_mode_thread", &path, &roots, samples, length, "reread");
        })
        .join()
        .unwrap();
    }
    // CPU 를 모두 바쁘게 한 상태: 코어 수만큼 계산 스레드를 돌리고 낮은 우선순위(서비스의 작업 스레드와 같은 조건)와 보통 우선순위로 잽니다.
    if args.iter().any(|a| a == "--busy") {
        let stop = Arc::new(AtomicBool::new(false));
        let cores = std::thread::available_parallelism().map_or(4, |n| n.get());
        let burners: Vec<_> = (0..cores)
            .map(|_| {
                let stop = Arc::clone(&stop);
                std::thread::spawn(move || {
                    let mut x = 1u64;
                    while !stop.load(Ordering::Relaxed) {
                        x = x.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
                        std::hint::black_box(x);
                    }
                })
            })
            .collect();
        let (path2, roots2) = (path.clone(), roots.clone());
        std::thread::spawn(move || {
            run("G_all_cores_busy_normal_priority", &path2, &roots2, 200, length, "reread");
            // SAFETY: 현재 스레드의 우선순위만 바꿉니다.
            unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL) };
            run("H_all_cores_busy_below_normal_priority", &path2, &roots2, 200, length, "reread");
        })
        .join()
        .unwrap();
        stop.store(true, Ordering::Relaxed);
        for burner in burners {
            burner.join().unwrap();
        }
    }
    if let Some(cold) = value("--cold") {
        let cold = std::path::PathBuf::from(cold);
        let cold_length = std::fs::metadata(&cold).unwrap().len();
        let cold_roots = vec![normalize_path(&cold.parent().unwrap().to_string_lossy())];
        run_with_stride("F_cold_file", &cold, &cold_roots, samples, cold_length, "reread", 3 * 1024 * 1024 + 4096 * 13);
    }
    std::fs::remove_file(&path).unwrap();
    say(json!({"done": true}));
}
