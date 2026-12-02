//! 집합 파일의 변경 알림 (R-9): 게임 폴더를 `ReadDirectoryChangesW` 로 지켜보고, 집합에 든 파일의 크기·수정 시각·이름 바꿈·삭제만 알립니다.
//! 감시를 세우지 못하거나 도중에 끊기면 변경을 알 수 없으므로 `Notice::WatchFailed` 로 알려, 호출한 쪽이 그 게임의 올리기·만지기·쥐기를 하지 않게 합니다.
//! shortcut: 폴더 이름 바꿈은 알리지 않습니다 (그 아래 파일은 다음에 열 때 파일 신원 대조가 걸러 냄). 필요해지면 DIR_NAME 알림과 접두사 대조를 더할 것.

use super::wide;
use crate::plan::normalize_path;
use std::collections::HashSet;
use std::mem::zeroed;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::mpsc::Sender;
use std::sync::Arc;
use std::thread::JoinHandle;
use windows_sys::Win32::Foundation::{GetLastError, ERROR_IO_PENDING, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, ReadDirectoryChangesW, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OVERLAPPED, FILE_LIST_DIRECTORY, FILE_NOTIFY_CHANGE_FILE_NAME, FILE_NOTIFY_CHANGE_LAST_WRITE, FILE_NOTIFY_CHANGE_SIZE,
    FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
};
use windows_sys::Win32::System::Threading::{CreateEventW, SetEvent, WaitForMultipleObjects, INFINITE};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};

/// 감시 스레드가 알리는 것.
#[derive(Debug, PartialEq, Eq)]
pub enum Notice {
    /// 집합 파일이 바뀜 (그 게임의 이름).
    Changed(String),
    /// 감시 요청을 제출하지 못하거나 대기가 실패해 더는 변경을 알 수 없음.
    WatchFailed(String),
}

impl Notice {
    pub fn game(&self) -> &str {
        match self {
            Notice::Changed(g) | Notice::WatchFailed(g) => g,
        }
    }
}

pub struct DirWatcher {
    stop_event: Arc<OwnedHandle>,
    thread: Option<JoinHandle<()>>,
}

impl DirWatcher {
    /// `root` 아래를 지켜봅니다. `files` 는 정규화한 집합 파일 경로 (`plan::normalize_path`). 폴더를 열지 못하거나 사건·스레드를 만들지 못하면 None.
    /// 핸들은 만들자마자 소유 타입에 담아, 어느 단계에서 실패해도 먼저 만든 핸들이 닫힙니다.
    pub fn spawn(game: String, root: &str, files: Arc<HashSet<String>>, tx: Sender<Notice>) -> Option<DirWatcher> {
        let path = wide(root);
        // SAFETY: path 는 NUL 로 끝나는 UTF-16. 폴더를 목록 읽기 권한과 모든 공유 모드로 엶 (게임·런처의 파일 접근을 막지 않음).
        let dir = unsafe {
            CreateFileW(
                path.as_ptr(),
                FILE_LIST_DIRECTORY,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                std::ptr::null(),
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED,
                std::ptr::null_mut(),
            )
        };
        if dir == INVALID_HANDLE_VALUE {
            return None;
        }

        // SAFETY: 방금 연, 아직 아무도 갖지 않은 핸들.
        let dir = unsafe { OwnedHandle::from_raw_handle(dir) };
        let io_event = manual_reset_event()?;
        let stop_event = Arc::new(manual_reset_event()?);
        let root = normalize_path(root);
        let thread_stop = Arc::clone(&stop_event);
        let thread = std::thread::Builder::new().name("dir-watch".into()).spawn(move || watch(game, root, files, tx, dir, io_event, thread_stop)).ok()?;
        Some(DirWatcher { stop_event, thread: Some(thread) })
    }
}

impl Drop for DirWatcher {
    fn drop(&mut self) {
        // SAFETY: stop_event 는 이 구조체가 공유 소유한 살아 있는 핸들.
        unsafe { SetEvent(self.stop_event.as_raw_handle() as HANDLE) };
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

/// 이름 없는 수동 재설정 사건. 만들지 못하면 None.
fn manual_reset_event() -> Option<OwnedHandle> {
    // SAFETY: 이름 없는 수동 재설정 사건.
    let event = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
    // SAFETY: 방금 만든, 아직 아무도 갖지 않은 핸들 (null 은 위에서 걸러 냄).
    (!event.is_null()).then(|| unsafe { OwnedHandle::from_raw_handle(event) })
}

fn watch(game: String, root: String, files: Arc<HashSet<String>>, tx: Sender<Notice>, dir: OwnedHandle, io_event: OwnedHandle, stop_event: Arc<OwnedHandle>) {
    let (dir, io, stop) = (dir.as_raw_handle() as HANDLE, io_event.as_raw_handle() as HANDLE, stop_event.as_raw_handle() as HANDLE);
    let mut buffer = vec![0u32; 16 * 1024]; // 64 KiB, DWORD 정렬
    let waits = [io, stop];
    loop {
        // SAFETY: OVERLAPPED 는 0 으로 채워도 유효. 이 루프가 완료를 기다리는 동안 살아 있음.
        let mut overlapped: OVERLAPPED = unsafe { zeroed() };
        overlapped.hEvent = io;
        let mut bytes = 0u32;
        // SAFETY: 버퍼와 OVERLAPPED 는 완료(또는 취소) 확인 전까지 이동·해제되지 않음.
        let started = unsafe {
            ReadDirectoryChangesW(
                dir,
                buffer.as_mut_ptr().cast(),
                (buffer.len() * 4) as u32,
                1,
                FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_LAST_WRITE,
                std::ptr::null_mut(),
                &mut overlapped,
                None,
            )
        } != 0
            || unsafe { GetLastError() } == ERROR_IO_PENDING;
        if !started {
            let _ = tx.send(Notice::WatchFailed(game));
            return;
        }

        // SAFETY: 두 사건 핸들은 이 스레드가 소유한 핸들이고 이 함수가 끝날 때까지 유효.
        let which = unsafe { WaitForMultipleObjects(2, waits.as_ptr(), 0, INFINITE) };
        if which != WAIT_OBJECT_0 {
            // SAFETY: 걸어 둔 요청을 취소하고 완료를 기다려 버퍼가 더는 쓰이지 않게 함.
            unsafe {
                CancelIoEx(dir, &overlapped);
                GetOverlappedResult(dir, &overlapped, &mut bytes, 1);
            }

            if which != WAIT_OBJECT_0 + 1 {
                let _ = tx.send(Notice::WatchFailed(game)); // 대기 자체가 실패함 (멈춤 사건이 아님)
            }

            return;
        }

        // SAFETY: 완료된 요청의 결과를 읽음.
        let ok = unsafe { GetOverlappedResult(dir, &overlapped, &mut bytes, 0) } != 0;
        if !ok || bytes == 0 || notified(&buffer, bytes as usize, &root, &files) {
            // 0 바이트는 알림 버퍼가 넘친 것: 어느 파일이 바뀌었는지 모르므로 바뀐 것으로 봄
            if tx.send(Notice::Changed(game.clone())).is_err() {
                return;
            }
        }
    }
}

/// FILE_NOTIFY_INFORMATION 목록에 집합 파일이 있는가.
fn notified(buffer: &[u32], bytes: usize, root: &str, files: &HashSet<String>) -> bool {
    let raw: &[u8] = {
        // SAFETY: u32 배열을 바이트로 다시 봄 (길이는 `bytes` 로 자름).
        let all = unsafe { std::slice::from_raw_parts(buffer.as_ptr().cast::<u8>(), buffer.len() * 4) };
        &all[..bytes.min(all.len())]
    };
    let mut at = 0usize;
    while at + 12 <= raw.len() {
        let next = u32::from_le_bytes([raw[at], raw[at + 1], raw[at + 2], raw[at + 3]]) as usize;
        let name_bytes = u32::from_le_bytes([raw[at + 8], raw[at + 9], raw[at + 10], raw[at + 11]]) as usize;
        if at + 12 + name_bytes <= raw.len() {
            let units: Vec<u16> = raw[at + 12..at + 12 + name_bytes].chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
            let full = normalize_path(&format!("{root}\\{}", String::from_utf16_lossy(&units)));
            if files.contains(&full) {
                return true;
            }
        }

        if next == 0 {
            break;
        }

        at += next;
    }

    false
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc::channel;
    use std::time::Duration;

    /// FILE_NOTIFY_INFORMATION 한 줄 (다음 항목 오프셋, 동작, 이름 길이, UTF-16 이름).
    fn entry(name: &str, last: bool) -> Vec<u8> {
        let units: Vec<u8> = name.encode_utf16().flat_map(u16::to_le_bytes).collect();
        let size = (12 + units.len()).next_multiple_of(4);
        let mut out = vec![0u8; size];
        out[..4].copy_from_slice(&(if last { 0u32 } else { size as u32 }).to_le_bytes());
        out[4..8].copy_from_slice(&3u32.to_le_bytes());
        out[8..12].copy_from_slice(&(units.len() as u32).to_le_bytes());
        out[12..12 + units.len()].copy_from_slice(&units);
        out
    }

    fn words(bytes: &[u8]) -> Vec<u32> {
        let mut padded = bytes.to_vec();
        padded.resize(padded.len().next_multiple_of(4) + 64, 0);
        padded.chunks_exact(4).map(|c| u32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect()
    }

    #[test]
    fn r9_only_a_set_file_in_the_notification_list_counts_as_a_change() {
        let files: HashSet<String> = [normalize_path(r"D:\Games\X\data\Pak1.bin")].into();
        let root = normalize_path(r"D:\Games\X");
        let mut list = entry(r"logs\a.txt", false);
        list.extend(entry(r"data\pak1.BIN", true));
        let buffer = words(&list);
        assert!(notified(&buffer, list.len(), &root, &files));
        let other = entry(r"logs\a.txt", true);
        assert!(!notified(&words(&other), other.len(), &root, &files));
    }

    #[test]
    fn r9_a_watch_that_cannot_be_set_up_is_reported_as_none_so_the_game_is_not_acted_on() {
        let (tx, _rx) = channel();
        let missing = std::env::temp_dir().join(format!("astercache_resident_nowatch_{}", std::process::id()));
        assert!(DirWatcher::spawn("g".into(), &missing.to_string_lossy(), Arc::new(HashSet::new()), tx).is_none());
    }

    #[test]
    fn r9_a_real_change_to_a_set_file_is_notified_and_an_unrelated_file_is_not() {
        let dir = std::env::temp_dir().join(format!("astercache_resident_watch_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let (set_file, other) = (dir.join("set.bin"), dir.join("other.txt"));
        std::fs::write(&set_file, b"1").unwrap();
        std::fs::write(&other, b"1").unwrap();
        let (tx, rx) = channel();
        let files: Arc<HashSet<String>> = Arc::new([normalize_path(&set_file.to_string_lossy())].into());
        let watcher = DirWatcher::spawn("g".into(), &dir.to_string_lossy(), files, tx).expect("watch");
        std::fs::write(&other, b"22").unwrap();
        assert!(rx.recv_timeout(Duration::from_millis(700)).is_err(), "unrelated file must not notify");
        std::fs::write(&set_file, b"333").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed("g".into()));
        let started = std::time::Instant::now();
        drop(watcher); // 멈춤 사건으로 스레드가 끝나고 핸들이 닫힘
        assert!(started.elapsed() < Duration::from_secs(5));
        std::fs::remove_dir_all(dir).unwrap();
    }
}
