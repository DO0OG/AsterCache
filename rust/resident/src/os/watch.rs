//! 집합 파일의 변경 알림 (R-9): 게임 폴더를 `ReadDirectoryChangesW` 로 지켜보고, 집합에 든 파일의 크기·수정 시각·이름 바꿈·삭제만 알립니다.
//! 알림에는 바뀐 집합 파일의 경로를 실어, 엔진이 그 파일만 쉬게 합니다. 집합 파일 이름에 접미사가 붙은 꼴(`<집합 파일>.tmp` 처럼 집합 파일 경로로 시작하는 이름)이
//! 바뀌면 그 집합 파일이 바뀐 것으로 봅니다. 알림 버퍼가 넘쳐 어느 파일인지 알 수 없을 때는 경로를 비워 보내, 엔진이 게임 전체를 쉬게 합니다.
//! 감시를 세우지 못하거나 도중에 끊기면 변경을 알 수 없으므로 `Notice::WatchFailed` 로 알려, 호출한 쪽이 그 게임의 올리기·만지기·쥐기를 하지 않게 합니다.
//! 폴더가 만들어지거나 지워지거나 이름이 바뀌어 집합 파일이 든 폴더(집합 파일의 윗 경로)의 이름이 알림에 나오면, 어느 파일이 바뀌었는지 정할 수 없는 변경으로 보아 경로를 비워 보냅니다 (엔진이 게임 전체를 쉬고 뷰를 모두 풂).
//! 감시 뿌리 폴더 자체의 이름 바꿈은 뿌리에 건 감시에서 보고되지 않아 다루지 않습니다.

use super::wide;
use crate::plan::normalize_path;
use crate::stop::PublishGate;
use std::collections::{HashMap, HashSet};
use std::mem::zeroed;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::mpsc::Sender;
use std::sync::Arc;
use std::thread::JoinHandle;
use windows_sys::Win32::Foundation::{GetLastError, ERROR_IO_PENDING, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, ReadDirectoryChangesW, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OVERLAPPED, FILE_LIST_DIRECTORY, FILE_NOTIFY_CHANGE_DIR_NAME, FILE_NOTIFY_CHANGE_FILE_NAME,
    FILE_NOTIFY_CHANGE_LAST_WRITE, FILE_NOTIFY_CHANGE_SIZE, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
};
use windows_sys::Win32::System::Threading::{CreateEventW, SetEvent, WaitForMultipleObjects, INFINITE};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};

/// 감시 스레드가 알리는 것.
#[derive(Debug, PartialEq, Eq)]
pub enum Notice {
    /// 집합 파일이 바뀜: 게임 이름과 바뀐 집합 파일의 정규화한 경로 (비어 있으면 어느 파일인지 모름).
    Changed { game: String, files: Vec<String> },
    /// 감시 요청을 제출하지 못하거나 대기가 실패해 더는 변경을 알 수 없음.
    WatchFailed(String),
}

impl Notice {
    pub fn game(&self) -> &str {
        match self {
            Notice::Changed { game: g, .. } | Notice::WatchFailed(g) => g,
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
    pub fn spawn(game: String, root: &str, files: Arc<HashSet<String>>, tx: Sender<Notice>, publish_gate: Arc<PublishGate>) -> Option<DirWatcher> {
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
        let thread = std::thread::Builder::new().name("dir-watch".into()).spawn(move || watch(game, root, files, tx, dir, io_event, thread_stop, publish_gate)).ok()?;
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

#[allow(clippy::too_many_arguments)] // 스레드 입력 하나를 더하는 변경이라 구조체로 묶지 않음
fn watch(game: String, root: String, files: Arc<HashSet<String>>, tx: Sender<Notice>, dir: OwnedHandle, io_event: OwnedHandle, stop_event: Arc<OwnedHandle>, publish_gate: Arc<PublishGate>) {
    let (dir, io, stop) = (dir.as_raw_handle() as HANDLE, io_event.as_raw_handle() as HANDLE, stop_event.as_raw_handle() as HANDLE);
    let index = SetIndex::new(&files);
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
                FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_LAST_WRITE,
                std::ptr::null_mut(),
                &mut overlapped,
                None,
            )
        } != 0
            || unsafe { GetLastError() } == ERROR_IO_PENDING;
        if !started {
            publish_gate.block();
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
                publish_gate.block();
                let _ = tx.send(Notice::WatchFailed(game)); // 대기 자체가 실패함 (멈춤 사건이 아님)
            }

            return;
        }

        // SAFETY: 완료된 요청의 결과를 읽음.
        let ok = unsafe { GetOverlappedResult(dir, &overlapped, &mut bytes, 0) } != 0;
        // 0 바이트는 알림 버퍼가 넘친 것: 어느 파일이 바뀌었는지 모르므로 경로 없이 알림 (게임 전체가 쉼)
        let changed = if !ok || bytes == 0 {
            Some(Vec::new())
        } else {
            let (files, dir_changed) = changed_files(&buffer, bytes as usize, &root, &index);
            // 집합 파일이 든 폴더가 바뀌면 어느 파일인지 정할 수 없으므로 경로를 비워 게임 전체로 알림
            if dir_changed {
                Some(Vec::new())
            } else {
                (!files.is_empty()).then_some(files)
            }
        };
        if let Some(files) = changed {
            publish_gate.block();
            if tx.send(Notice::Changed { game: game.clone(), files }).is_err() {
                return;
            }
        }
    }
}

/// 집합 파일을 이름으로 빨리 찾는 색인: 정확히 같은 경로와, 같은 폴더 안에서 접미사가 붙은 이름을 가려내기 위한 폴더별 목록.
struct SetIndex {
    exact: HashSet<String>,
    by_dir: HashMap<String, Vec<String>>,
    /// 집합 파일이 들어 있는 폴더 경로 (윗 경로 모두): 이 폴더의 생김·없어짐·이름 바뀜은 그 아래 파일을 가리킴.
    ancestors: HashSet<String>,
}

impl SetIndex {
    fn new(files: &HashSet<String>) -> SetIndex {
        let mut by_dir: HashMap<String, Vec<String>> = HashMap::new();
        for f in files {
            if let Some((dir, _)) = f.rsplit_once('\\') {
                by_dir.entry(dir.to_string()).or_default().push(f.clone());
            }
        }

        let mut ancestors = HashSet::new();
        for f in files {
            let mut dir = f.as_str();
            while let Some((parent, _)) = dir.rsplit_once('\\') {
                if !ancestors.insert(parent.to_string()) {
                    break; // 이 윗 경로는 이미 넣음 (그 위도 모두)
                }

                dir = parent;
            }
        }

        SetIndex { exact: files.clone(), by_dir, ancestors }
    }

    /// 바뀐 경로(정규화)가 가리키는 집합 파일: 같은 경로이거나, 같은 폴더에서 집합 파일 경로로 시작하는 더 긴 이름 (`data.pak.tmp` → `data.pak`).
    fn owners<'a>(&'a self, changed: &str) -> Vec<&'a str> {
        let mut owners: Vec<&str> = Vec::new();
        if let Some(f) = self.exact.get(changed) {
            owners.push(f);
        }

        if let Some(candidates) = changed.rsplit_once('\\').and_then(|(dir, _)| self.by_dir.get(dir)) {
            owners.extend(candidates.iter().filter(|f| changed.len() > f.len() && changed.starts_with(f.as_str())).map(String::as_str));
        }

        owners
    }
}

/// FILE_NOTIFY_INFORMATION 의 동작 값: 만들어짐·지워짐·이전 이름·새 이름 (수정 `3` 은 폴더 안의 변화로도 나와 폴더 변경으로 세지 않음).
const ACTION_ADDED: u32 = 1;
const ACTION_REMOVED: u32 = 2;
const ACTION_RENAMED_OLD: u32 = 4;
const ACTION_RENAMED_NEW: u32 = 5;

/// FILE_NOTIFY_INFORMATION 목록에서 바뀐 집합 파일 (정규화한 경로, 중복 없이 처음 나온 순서)과,
/// 집합 파일이 든 폴더가 만들어지거나 지워지거나 이름이 바뀌었는지 (어느 파일인지 정할 수 없는 변경).
fn changed_files(buffer: &[u32], bytes: usize, root: &str, index: &SetIndex) -> (Vec<String>, bool) {
    let raw: &[u8] = {
        // SAFETY: u32 배열을 바이트로 다시 봄 (길이는 `bytes` 로 자름).
        let all = unsafe { std::slice::from_raw_parts(buffer.as_ptr().cast::<u8>(), buffer.len() * 4) };
        &all[..bytes.min(all.len())]
    };
    let mut found: Vec<String> = Vec::new();
    let mut dir_changed = false;
    let mut at = 0usize;
    while at + 12 <= raw.len() {
        let next = u32::from_le_bytes([raw[at], raw[at + 1], raw[at + 2], raw[at + 3]]) as usize;
        let action = u32::from_le_bytes([raw[at + 4], raw[at + 5], raw[at + 6], raw[at + 7]]);
        let name_bytes = u32::from_le_bytes([raw[at + 8], raw[at + 9], raw[at + 10], raw[at + 11]]) as usize;
        if at + 12 + name_bytes <= raw.len() {
            let units: Vec<u16> = raw[at + 12..at + 12 + name_bytes].chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
            let full = normalize_path(&format!("{root}\\{}", String::from_utf16_lossy(&units)));
            dir_changed |= matches!(action, ACTION_ADDED | ACTION_REMOVED | ACTION_RENAMED_OLD | ACTION_RENAMED_NEW) && index.ancestors.contains(&full);
            for owner in index.owners(&full) {
                if !found.iter().any(|f| f == owner) {
                    found.push(owner.to_string());
                }
            }
        }

        if next == 0 {
            break;
        }

        at += next;
    }

    (found, dir_changed)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc::channel;
    use std::time::Duration;

    /// FILE_NOTIFY_INFORMATION 한 줄 (다음 항목 오프셋, 동작(수정), 이름 길이, UTF-16 이름).
    fn entry(name: &str, last: bool) -> Vec<u8> {
        entry_with(3, name, last)
    }

    fn entry_with(action: u32, name: &str, last: bool) -> Vec<u8> {
        let units: Vec<u8> = name.encode_utf16().flat_map(u16::to_le_bytes).collect();
        let size = (12 + units.len()).next_multiple_of(4);
        let mut out = vec![0u8; size];
        out[..4].copy_from_slice(&(if last { 0u32 } else { size as u32 }).to_le_bytes());
        out[4..8].copy_from_slice(&action.to_le_bytes());
        out[8..12].copy_from_slice(&(units.len() as u32).to_le_bytes());
        out[12..12 + units.len()].copy_from_slice(&units);
        out
    }

    fn words(bytes: &[u8]) -> Vec<u32> {
        let mut padded = bytes.to_vec();
        padded.resize(padded.len().next_multiple_of(4) + 64, 0);
        padded.chunks_exact(4).map(|c| u32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect()
    }

    fn index_of(paths: &[&str]) -> SetIndex {
        SetIndex::new(&paths.iter().map(|p| normalize_path(p)).collect())
    }

    #[test]
    fn r9_only_a_set_file_in_the_notification_list_counts_as_a_change_and_its_path_is_reported() {
        let index = index_of(&[r"D:\Games\X\data\Pak1.bin", r"D:\Games\X\data\Pak2.bin"]);
        let root = normalize_path(r"D:\Games\X");
        let mut list = entry(r"logs\a.txt", false);
        list.extend(entry(r"data\pak1.BIN", true));
        assert_eq!(changed_files(&words(&list), list.len(), &root, &index), (vec![r"d:\games\x\data\pak1.bin".to_string()], false));
        let other = entry(r"logs\a.txt", true);
        assert_eq!(changed_files(&words(&other), other.len(), &root, &index), (vec![], false));
    }

    #[test]
    fn r9_a_name_that_starts_with_a_set_file_path_in_the_same_folder_counts_as_that_set_file_changing() {
        let index = index_of(&[r"D:\Games\X\data\Pak1.bin", r"D:\Games\X\data\Pak2.bin", r"D:\Games\X\Pak1.bin"]);
        let root = normalize_path(r"D:\Games\X");
        let mut list = entry(r"data\Pak1.bin.tmp", false);
        list.extend(entry(r"data\pak1.bin", false)); // 같은 파일이 두 번 나와도 한 번만
        list.extend(entry(r"data\Pak2.bin.old", false));
        list.extend(entry(r"data\Pak3.bin.tmp", false)); // 집합에 없는 파일의 임시 파일
        list.extend(entry(r"other\Pak1.bin.tmp", true)); // 다른 폴더의 같은 이름은 아님
        assert_eq!(changed_files(&words(&list), list.len(), &root, &index).0, [r"d:\games\x\data\pak1.bin", r"d:\games\x\data\pak2.bin"]);
        // 접미사가 아니라 앞이 달라진 이름은 아님
        let before = entry(r"data\old.Pak1.bin", true);
        assert!(changed_files(&words(&before), before.len(), &root, &index).0.is_empty());
    }

    #[test]
    fn r9_a_folder_that_holds_set_files_being_added_removed_or_renamed_is_an_unresolvable_change_but_a_plain_modification_or_other_folder_is_not() {
        let index = index_of(&[r"D:\Games\X\data\sub\Pak1.bin"]);
        let root = normalize_path(r"D:\Games\X");
        for (action, name, expected) in [
            (4, r"data", true),     // 폴더 이름 바뀜 (이전 이름)
            (5, r"DATA\sub", true), // 새 이름으로 나타남
            (2, r"data\sub", true), // 지워짐
            (1, r"data", true),     // 만들어짐
            (3, r"data", false),    // 수정은 폴더 안의 파일을 쓸 때도 나옴
            (4, r"logs", false),    // 집합 파일이 없는 폴더
            (4, r"data\other", false),
            (4, r"data\sub\Pak1.bin.tmp", false), // 파일 이름 바뀜은 파일 단위로 처리됨
        ] {
            let list = entry_with(action, name, true);
            assert_eq!(changed_files(&words(&list), list.len(), &root, &index).1, expected, "{action} {name}");
        }

        // 파일이 같은 알림 목록에 함께 나와도 폴더 변경이 가려지지 않음
        let mut list = entry(r"data\sub\pak1.bin", false);
        list.extend(entry_with(4, "data", true));
        let (files, dir_changed) = changed_files(&words(&list), list.len(), &root, &index);
        assert_eq!((files.len(), dir_changed), (1, true));
    }

    #[test]
    fn r9_a_watch_that_cannot_be_set_up_is_reported_as_none_so_the_game_is_not_acted_on() {
        let (tx, _rx) = channel();
        let missing = std::env::temp_dir().join(format!("astercache_resident_nowatch_{}", std::process::id()));
        assert!(DirWatcher::spawn("g".into(), &missing.to_string_lossy(), Arc::new(HashSet::new()), tx, Arc::new(PublishGate::new())).is_none());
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
        let set_path = normalize_path(&set_file.to_string_lossy());
        let files: Arc<HashSet<String>> = Arc::new([set_path.clone()].into());
        let publish_gate = Arc::new(PublishGate::new());
        let watcher = DirWatcher::spawn("g".into(), &dir.to_string_lossy(), files, tx, Arc::clone(&publish_gate)).expect("watch");
        std::fs::write(&other, b"22").unwrap();
        assert!(rx.recv_timeout(Duration::from_millis(700)).is_err(), "unrelated file must not notify");
        std::fs::write(&set_file, b"333").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![set_path.clone()] });
        assert!(publish_gate.is_blocked(), "a matching set-file change must close the reread publication gate before notification");
        // 임시 파일에 쓰고 바꿔 끼우는 갱신도 그 집합 파일이 바뀐 것으로 알림
        while rx.recv_timeout(Duration::from_millis(700)).is_ok() {}
        let tmp = dir.join("set.bin.tmp");
        std::fs::write(&tmp, b"4444").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![set_path] });
        let started = std::time::Instant::now();
        drop(watcher); // 멈춤 사건으로 스레드가 끝나고 핸들이 닫힘
        assert!(started.elapsed() < Duration::from_secs(5));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r9_renaming_a_folder_above_a_set_file_notifies_the_whole_game_with_no_paths() {
        let dir = std::env::temp_dir().join(format!("astercache_resident_dirrename_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("data")).unwrap();
        let set_file = dir.join("data").join("pak.bin");
        std::fs::write(&set_file, b"1").unwrap();
        let (tx, rx) = channel();
        let files: Arc<HashSet<String>> = Arc::new([normalize_path(&set_file.to_string_lossy())].into());
        let watcher = DirWatcher::spawn("g".into(), &dir.to_string_lossy(), files, tx, Arc::new(PublishGate::new())).expect("watch");
        std::fs::rename(dir.join("data"), dir.join("data2")).unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![] });
        drop(watcher);
        std::fs::remove_dir_all(dir).unwrap();
    }
}
