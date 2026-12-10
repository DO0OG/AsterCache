//! 비켜 주는 읽기 실측 도구(제품 명령이 아님, CI 에서 돌지 않음): 실제 읽기 코드(`os::guarded_read`, `guarded_walk`)로 파일을 읽고
//! 결과를 JSON 한 줄(`{"ev":"DONE",...}`)로 냅니다. 다른 프로세스 쪽 연산과 디스크 누계 측정은 Python 쪽이 맡습니다.
//!
//! 사용: `guard_lab --files <경로>|<경로> [--probe] [--budget <바이트>] [--mid-mib <N>] [--wait-go] [--throttle-ms <N>] [--stride <길이MiB>:<간격MiB>]`
//!   `--thread-io low|verylow`: 이 스레드의 I/O 우선순위(스레드 값), `--no-hint`: 파일 핸들의 낮음 힌트를 주지 않음, `--stats`: 읽기마다 적중 판별 근거를 모아 냄,
//!   `--foreign-watch <디스크번호>`: 서비스와 같은 규칙으로 다른 프로그램의 디스크 작업을 알아채 멈춤(멈춘 시각을 epoch ms 로 냄),
//! 표준 입력 한 줄: `go`(읽기 시작, `--wait-go` 일 때), `stop`(멈춤 신호). 표준 출력: `READY`(시작 대기), `MID`(처리량이 N MiB 를 넘은 순간), `DONE`.

use astercache_resident::guarded_walk::{lift, probe, GuardedReadBackend, ReadResult};
use astercache_resident::guarded_walk::{SkipReason, StopCheck, StopReason};
use astercache_resident::os::disk::DiskMonitor;
use astercache_resident::os::guarded_read::file_identity;
use astercache_resident::os::guarded_read::{GuardedFile, GuardedReader};
use astercache_resident::plan::{normalize_path, Range, SetData, SetFile, SetSource};
use astercache_resident::probe_rules::{missing_ratio, pick_samples};
use astercache_resident::warm_rules::ForeignLoadWindow;
use serde_json::json;
use std::io::{BufRead, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const MIB: u64 = 1 << 20;
const THREAD_IO_PRIORITY: i32 = 22;

#[link(name = "ntdll")]
extern "system" {
    fn NtSetInformationThread(thread: isize, class: i32, info: *const std::ffi::c_void, length: u32) -> i32;
}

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
    foreign: Option<Foreign>,
    started: Instant,
}

struct Foreign {
    monitor: DiskMonitor,
    window: ForeignLoadWindow,
    next_ms: u64,
    own_read_bytes: u64,
    max_rate: f64,
    samples: u64,
    stopped_at_epoch_ms: Option<u64>,
    /// (시각 ms, 다른 프로그램의 비율 MiB/초, 우리가 센 바이트 MiB) 표본열 (`--stats`).
    trace: Vec<(u64, f64, f64, f64)>,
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
        if let Some(f) = self.foreign.as_mut() {
            let now = self.started.elapsed().as_millis() as u64;
            if now >= f.next_ms {
                f.next_ms = now + astercache_resident::constants::FOREIGN_SAMPLE_EVERY_MS;
                let rate = f.monitor.foreign_rate(&mut f.window, now, f.own_read_bytes);
                f.samples += 1;
                let disk = f.monitor.byte_totals().map_or(-1.0, |(read, _)| read as f64 / MIB as f64);
                f.trace.push((now, rate.unwrap_or(-1.0) / MIB as f64, f.own_read_bytes as f64 / MIB as f64, disk));
                if let Some(rate) = rate {
                    f.max_rate = f.max_rate.max(rate);
                    if rate >= astercache_resident::constants::FOREIGN_BUSY_BYTES_PER_SEC {
                        f.stopped_at_epoch_ms = Some(SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_millis() as u64);
                        return Some(StopReason::DiskBusy);
                    }
                }
            }
        }
        self.stopped()
    }

    fn on_read_progress(&mut self, read_bytes: u64) {
        if let Some(f) = self.foreign.as_mut() {
            f.own_read_bytes = read_bytes;
        }
    }
}

/// 읽기마다 캐시 적중 판별의 근거(호출 직후 대기 중 여부와 호출에 걸린 시간)를 모읍니다.
struct Recording<'a> {
    inner: GuardedReader<'a>,
    /// 버킷: <0.05, <0.1, <0.2, <0.5, <1, >=1 ms. [대기 중이었음, 대기 중 아니고 캐시 적중으로 셈, 대기 중 아니지만 디스크 읽기로 셈]
    buckets: [[u64; 6]; 3],
}

fn bucket(ms: f64) -> usize {
    [0.05, 0.1, 0.2, 0.5, 1.0].iter().position(|&limit| ms < limit).unwrap_or(5)
}

impl GuardedReadBackend for Recording<'_> {
    type Session = GuardedFile;

    fn open(&mut self, file: usize) -> Result<GuardedFile, SkipReason> {
        self.inner.open(file)
    }

    fn read_at(&mut self, session: &mut GuardedFile, offset: u64, length: u32, processed: u64, stop: &mut dyn StopCheck) -> ReadResult {
        let result = self.inner.read_at(session, offset, length, processed, stop);
        if let ReadResult::Completed(o) | ReadResult::Failed { observation: Some(o), .. } | ReadResult::Stopped { observation: Some(o), .. } = result {
            let row = if o.pending_at_return {
                0
            } else if o.cache_hit {
                1
            } else {
                2
            };
            self.buckets[row][bucket(o.issue_ms)] += 1;
        }
        result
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
        files.push(SetFile { path: path.clone(), file_ref, length, mtime_filetime, in_roots: true, hold: true, change_time: None });
        match value("--stride") {
            // `<길이 MiB>:<간격 MiB>`: 실제 범위 목록처럼 띄엄띄엄 떨어진 범위만 읽습니다.
            Some(spec) => {
                let (len, step) = spec.split_once(':').map(|(a, b)| (a.parse::<u64>().unwrap() * MIB, b.parse::<u64>().unwrap() * MIB)).unwrap();
                ranges.extend((0..).map(|k| k * step).take_while(|o| o + len <= length).map(|offset| Range { file: i, offset, length: len, grade: 0 }));
            }
            None => ranges.push(Range { file: i, offset: 0, length, grade: 0 }),
        }
    }
    let bytes = ranges.iter().map(|r| r.length).sum();
    let set = SetData {
        source: SetSource::LoadPhases,
        built_at_filetime: 0,
        plays: 0,
        cap_bytes: bytes,
        bytes,
        files,
        ranges,
        match_ranges: Vec::new(),
        match_ranges_problem: None,
        idle: Default::default(),
        repeat: Default::default(),
        fingerprint: 0,
    };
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

    // 스레드 I/O 우선순위: low=1, verylow=0 (IO_PRIORITY_HINT 값). 서비스가 읽는 스레드에 줄 수 있는 값을 견주려는 것입니다.
    if let Some(mode) = value("--thread-io") {
        let hint: u32 = if mode == "verylow" { 0 } else { 1 };
        // SAFETY: 현재 스레드 의사 핸들(-2)과 4 바이트 값.
        let status = unsafe { NtSetInformationThread(-2, THREAD_IO_PRIORITY, std::ptr::from_ref(&hint).cast(), 4) };
        assert!(status >= 0, "NtSetInformationThread {status:#x}");
    }
    // `--open-loop <N>`: 읽지 않고 열기(RWH 요청과 초기 조회까지)만 N 번 반복합니다. 다른 프로세스가 그 사이에 여는 경합을 재는 용도입니다.
    if let Some(n) = value("--open-loop") {
        let mut ok = 0u32;
        let mut errors = std::collections::BTreeMap::<String, u32>::new();
        let mut open_ms = Vec::new();
        for _ in 0..n.parse::<u32>().unwrap() {
            let t = Instant::now();
            match GuardedFile::open(&set.files[0], &roots) {
                Ok(file) => {
                    ok += 1;
                    open_ms.push(t.elapsed().as_secs_f64() * 1000.0);
                    drop(file);
                }
                Err(reason) => *errors.entry(format!("{reason:?}")).or_default() += 1,
            }
            std::thread::sleep(Duration::from_micros(300));
        }
        println!("{}", json!({"ev": "DONE", "ok": ok, "errors": errors, "open_ms": open_ms}));
        return;
    }
    let foreign = value("--foreign-watch").map(|n| Foreign {
        monitor: DiskMonitor::open(&[n.parse().unwrap()]).expect("disk monitor"),
        window: ForeignLoadWindow::default(),
        next_ms: 0,
        own_read_bytes: 0,
        max_rate: 0.0,
        samples: 0,
        stopped_at_epoch_ms: None,
        trace: Vec::new(),
    });
    let mut stop = LabStop { signals: Arc::clone(&signals), mid_bytes, mid_sent: false, throttle, next_throttle: 0, foreign, started: Instant::now() };
    let mut plain = GuardedReader::new(&set, roots.clone());
    if flag("--no-hint") {
        plain = plain.without_handle_hint();
    }
    let mut reader = Recording { inner: plain, buckets: [[0; 6]; 3] };
    let handles_before = handle_count();
    let started = Instant::now();
    let out = if flag("--probe") {
        let samples = pick_samples(&set, 64, 0);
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
    let foreign_out = stop
        .foreign
        .as_ref()
        .map(|f| json!({"max_rate_Bps": f.max_rate, "samples": f.samples, "stopped_at_epoch_ms": f.stopped_at_epoch_ms, "trace": if flag("--stats") { Some(f.trace.clone()) } else { None }}));
    println!(
        "{}",
        json!({"ev": "DONE", "result": out, "elapsed_ms": returned.duration_since(started).as_secs_f64() * 1000.0, "stop_to_return_ms": stop_to_return_ms,
               "handles_before": handles_before, "handles_after": handles_after, "exclusive_open_ok": exclusive, "foreign": foreign_out,
               "issue_buckets": if flag("--stats") { Some(reader.buckets) } else { None }})
    );
    std::io::stdout().flush().ok();
}
