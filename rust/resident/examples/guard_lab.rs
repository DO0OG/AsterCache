//! 비켜 주는 읽기 실측 도구(제품 명령이 아님, CI 에서 돌지 않음): 실제 읽기 코드(`os::guarded_read`, `guarded_walk`)로 파일을 읽고
//! 결과를 JSON 한 줄(`{"ev":"DONE",...}`)로 냅니다. 다른 프로세스 쪽 연산과 디스크 누계 측정은 Python 쪽이 맡습니다.
//!
//! 사용: `guard_lab --files <경로>|<경로> [--probe] [--budget <바이트>] [--mid-mib <N>] [--wait-go] [--throttle-ms <N>]`
//! 표준 입력 한 줄: `go`(읽기 시작, `--wait-go` 일 때), `stop`(멈춤 신호). 표준 출력: `READY`(시작 대기), `MID`(처리량이 N MiB 를 넘은 순간), `DONE`.

use astercache_resident::guarded_walk::{lift, probe};
use astercache_resident::os::guarded_read::GuardedReader;
use astercache_resident::os::mapping::file_identity;
use astercache_resident::plan::{normalize_path, Range, SetData, SetFile, SetSource};
use astercache_resident::probe_rules::{missing_ratio, pick_samples};
use astercache_resident::touch_walk::{StopCheck, StopReason};
use serde_json::json;
use std::io::{BufRead, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

const MIB: u64 = 1 << 20;

struct Signals {
    go: AtomicBool,
    stop_at_us: AtomicU64, // 0 이면 신호 없음, 아니면 시작 시각 기준 마이크로초 + 1
}

struct LabStop {
    signals: Arc<Signals>,
    mid_bytes: Option<u64>,
    mid_sent: bool,
    throttle: Duration,
    next_throttle: u64,
}

impl LabStop {
    fn stopped(&self) -> Option<StopReason> {
        (self.signals.stop_at_us.load(Ordering::Acquire) != 0).then_some(StopReason::ServiceStopping)
    }
}

impl StopCheck for LabStop {
    fn should_stop(&mut self, processed_bytes: u64, _next: u64) -> Option<StopReason> {
        if let Some(mid) = self.mid_bytes {
            if !self.mid_sent && processed_bytes >= mid {
                self.mid_sent = true;
                println!("{}", json!({"ev": "MID", "processed": processed_bytes}));
                std::io::stdout().flush().ok();
            }
        }
        if !self.throttle.is_zero() && processed_bytes >= self.next_throttle {
            self.next_throttle = processed_bytes + MIB;
            std::thread::sleep(self.throttle);
        }
        self.stopped()
    }
}

fn handle_count() -> u32 {
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessHandleCount};
    let mut n = 0u32;
    // SAFETY: 현재 프로세스 의사 핸들과 유효한 출력 값.
    unsafe { GetProcessHandleCount(GetCurrentProcess(), &mut n) };
    n
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let value = |key: &str| args.iter().position(|a| a == key).and_then(|i| args.get(i + 1)).cloned();
    let flag = |key: &str| args.iter().any(|a| a == key);
    let paths: Vec<String> = value("--files").expect("--files").split('|').map(str::to_string).collect();
    let budget: u64 = value("--budget").map_or(u64::MAX, |v| v.parse().unwrap());
    let mid_bytes = value("--mid-mib").map(|v| v.parse::<u64>().unwrap() * MIB);
    let throttle = Duration::from_millis(value("--throttle-ms").map_or(0, |v| v.parse().unwrap()));

    let mut files = Vec::new();
    let mut ranges = Vec::new();
    for (i, path) in paths.iter().enumerate() {
        let (file_ref, length, mtime_filetime) = file_identity(&std::fs::File::open(path).unwrap()).unwrap();
        files.push(SetFile { path: path.clone(), file_ref, length, mtime_filetime, in_roots: true });
        match value("--stride") {
            // `<길이 MiB>:<간격 MiB>`: 실제 집합처럼 띄엄띄엄 떨어진 범위만 읽습니다.
            Some(spec) => {
                let (len, step) = spec.split_once(':').map(|(a, b)| (a.parse::<u64>().unwrap() * MIB, b.parse::<u64>().unwrap() * MIB)).unwrap();
                ranges.extend((0..).map(|k| k * step).take_while(|o| o + len <= length).map(|offset| Range { file: i, offset, length: len }));
            }
            None => ranges.push(Range { file: i, offset: 0, length }),
        }
    }
    let bytes = ranges.iter().map(|r| r.length).sum();
    let set = SetData { source: SetSource::LoadPhases, built_at_filetime: 0, plays: 0, cap_bytes: bytes, bytes, files, ranges, fingerprint: 0 };
    let roots: Vec<String> = paths.iter().filter_map(|p| std::path::Path::new(p).parent()).map(|d| normalize_path(&d.to_string_lossy())).collect();

    let start = Instant::now();
    let signals = Arc::new(Signals { go: AtomicBool::new(!flag("--wait-go")), stop_at_us: AtomicU64::new(0) });
    let reader_signals = Arc::clone(&signals);
    std::thread::spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(Result::ok) {
            match line.trim() {
                "go" => reader_signals.go.store(true, Ordering::Release),
                "stop" => reader_signals.stop_at_us.store(start.elapsed().as_micros() as u64 + 1, Ordering::Release),
                _ => {}
            }
        }
    });

    println!("{}", json!({"ev": "READY"}));
    std::io::stdout().flush().ok();
    while !signals.go.load(Ordering::Acquire) {
        std::thread::sleep(Duration::from_millis(1));
    }

    // 서비스가 읽을 때와 같이 이 스레드의 I/O 우선순위를 낮춥니다(`--low-priority`).
    let _low = flag("--low-priority").then(|| astercache_resident::os::io_priority::LowIoPriority::enter().expect("I/O priority"));
    let mut stop = LabStop { signals: Arc::clone(&signals), mid_bytes, mid_sent: false, throttle, next_throttle: 0 };
    let mut reader = GuardedReader::new(&set, roots);
    let handles_before = handle_count();
    let started = Instant::now();
    let out = if flag("--probe") {
        let samples = pick_samples(&set, 64);
        let report = probe(&mut reader, &samples, budget, &mut stop);
        let ratio = missing_ratio(&report.samples);
        json!({"stop": report.stop.label(), "samples": report.samples.iter().flatten().count(), "missing_share": ratio, "read_bytes": report.read_bytes,
               "cache_hits": report.cache_hits, "cache_misses": report.cache_misses, "retries": report.retries,
               "skipped": report.skipped.iter().map(|(f, r)| json!([f, r.label(), format!("{r:?}")])).collect::<Vec<_>>()})
    } else {
        let report = lift(&mut reader, &set, budget, &mut stop);
        json!({"stop": report.stop.label(), "processed": report.processed_bytes, "read_bytes": report.read_bytes, "cache_hits": report.cache_hits,
               "cache_misses": report.cache_misses, "reads": report.reads, "retries": report.retries,
               "skipped": report.skipped.iter().map(|(f, r)| json!([f, r.label(), format!("{r:?}")])).collect::<Vec<_>>()})
    };
    let returned = Instant::now();
    let stop_to_return_ms = match signals.stop_at_us.load(Ordering::Acquire) {
        0 => None,
        us => Some(returned.duration_since(start).as_secs_f64() * 1000.0 - (us - 1) as f64 / 1000.0),
    };

    // 돌아온 뒤 이 프로세스에 그 파일의 핸들이 남았는지: 공유 없는 열기가 되는지와 핸들 수 차이.
    let handles_after = handle_count();
    let exclusive: Vec<bool> = paths.iter().map(|p| std::fs::OpenOptions::new().read(true).share_mode(0).open(p).is_ok()).collect();
    println!(
        "{}",
        json!({"ev": "DONE", "result": out, "elapsed_ms": returned.duration_since(started).as_secs_f64() * 1000.0, "stop_to_return_ms": stop_to_return_ms,
               "handles_before": handles_before, "handles_after": handles_after, "exclusive_open_ok": exclusive})
    );
    std::io::stdout().flush().ok();
}
