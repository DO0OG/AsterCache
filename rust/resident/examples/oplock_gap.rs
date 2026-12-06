//! 실측용 예제(제품 명령이 아님, CI 에서 돌지 않음): 파일 열기와 RWH oplock 요청 사이에 일부러 지연을 넣고, 그 사이에 다른 프로세스가 공유 없이 여는 일이
//! 어떻게 되는지 보려고 `FILE_FLAG_OPEN_REQUIRING_OPLOCK` 을 쓴 열기와 쓰지 않은 열기를 견줍니다.
//!
//! 사용: `oplock_gap --file <경로> [--requiring] [--gap-ms <N>] [--hold-ms <N>] [--no-request]`
//! 표준 출력(JSON 한 줄씩): `OPENED`(열기 결과), `REQUESTED`(요청 결과), `DONE`. 다른 프로세스 쪽 테스트는 Python 스크립트가 합니다.

use serde_json::json;
use std::io::Write;
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, GENERIC_READ, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{CreateFile2, CreateFileW, CREATEFILE2_EXTENDED_PARAMETERS, FILE_FLAG_OVERLAPPED, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
use windows_sys::Win32::System::Threading::{CreateEventW, WaitForSingleObject};
use windows_sys::Win32::System::IO::{CancelIoEx, DeviceIoControl, OVERLAPPED};

const FILE_FLAG_OPEN_REQUIRING_OPLOCK: u32 = 0x0004_0000;
const FSCTL_REQUEST_OPLOCK: u32 = 0x0009_0240;

#[repr(C)]
struct Input {
    version: u16,
    length: u16,
    level: u32,
    flags: u32,
}

fn say(value: serde_json::Value) {
    println!("{value}");
    std::io::stdout().flush().ok();
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let value = |key: &str| args.iter().position(|a| a == key).and_then(|i| args.get(i + 1)).cloned();
    let flag = |key: &str| args.iter().any(|a| a == key);
    let path = value("--file").expect("--file");
    let gap = Duration::from_millis(value("--gap-ms").map_or(0, |v| v.parse().unwrap()));
    let hold = Duration::from_millis(value("--hold-ms").map_or(300, |v| v.parse().unwrap()));
    let wide: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
    let flags = FILE_FLAG_OVERLAPPED | if flag("--requiring") { FILE_FLAG_OPEN_REQUIRING_OPLOCK } else { 0 };

    let started = Instant::now();
    // `--createfile2`: CreateFile2 의 dwFileFlags 로 같은 플래그를 줍니다.
    let file: HANDLE = if flag("--createfile2") {
        // SAFETY: 구조체는 0 으로 채운 뒤 크기와 플래그만 채웁니다.
        let mut params: CREATEFILE2_EXTENDED_PARAMETERS = unsafe { std::mem::zeroed() };
        params.dwSize = std::mem::size_of::<CREATEFILE2_EXTENDED_PARAMETERS>() as u32;
        params.dwFileFlags = flags;
        // SAFETY: wide 는 NUL 로 끝나는 UTF-16 경로.
        unsafe { CreateFile2(wide.as_ptr(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, OPEN_EXISTING, &params) }
    } else {
        // SAFETY: wide 는 NUL 로 끝나는 UTF-16 경로.
        unsafe { CreateFileW(wide.as_ptr(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, std::ptr::null(), OPEN_EXISTING, flags, std::ptr::null_mut()) }
    };
    if file == INVALID_HANDLE_VALUE {
        // SAFETY: 실패한 CreateFileW 직후.
        say(json!({"ev": "OPENED", "ok": false, "err": unsafe { GetLastError() }, "ms": started.elapsed().as_secs_f64() * 1000.0}));
        return;
    }
    say(json!({"ev": "OPENED", "ok": true, "ms": started.elapsed().as_secs_f64() * 1000.0}));
    std::thread::sleep(gap);
    if flag("--no-request") {
        std::thread::sleep(hold);
        // SAFETY: 위에서 연 핸들.
        unsafe { CloseHandle(file) };
        say(json!({"ev": "DONE"}));
        return;
    }

    // SAFETY: 이벤트는 이 프로세스 안에서만 쓰고, 입출력 버퍼와 OVERLAPPED 는 이 함수가 끝날 때까지 살아 있으며 끝나기 전에 취소 완료를 기다립니다.
    let event = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
    let mut overlapped: OVERLAPPED = unsafe { std::mem::zeroed() };
    overlapped.hEvent = event;
    let input = Input { version: 1, length: 12, level: 7, flags: 1 };
    let mut output = [0u8; 24];
    let t = Instant::now();
    // SAFETY: 위 설명과 같음.
    let ok = unsafe { DeviceIoControl(file, FSCTL_REQUEST_OPLOCK, std::ptr::from_ref(&input).cast(), 12, output.as_mut_ptr().cast(), 24, std::ptr::null_mut(), &mut overlapped) };
    // SAFETY: 직후.
    let err = if ok == 0 { unsafe { GetLastError() } } else { 0 };
    say(json!({"ev": "REQUESTED", "granted": ok == 0 && err == 997, "err": err, "ms": t.elapsed().as_secs_f64() * 1000.0}));
    if ok == 0 && err == 997 {
        // 깨질 때까지 hold 동안 기다리고, 깨지면 바로 닫습니다.
        let broke = unsafe { WaitForSingleObject(event, hold.as_millis() as u32) } == 0;
        say(json!({"ev": "WAITED", "broke": broke}));
        if !broke {
            // SAFETY: 취소하고 완료를 기다린 뒤에만 버퍼를 놓습니다.
            unsafe {
                CancelIoEx(file, std::ptr::null());
                WaitForSingleObject(event, 10_000);
            }
        }
    }
    // SAFETY: 위에서 연 핸들.
    unsafe { CloseHandle(file) };
    say(json!({"ev": "DONE"}));
}
