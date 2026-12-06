//! 범위 목록 파일의 변경 알림 (R-9): 게임 폴더를 `ReadDirectoryChangesW` 로 지켜보고, 범위 목록에 든 파일의 크기·수정 시각·이름 바꿈·삭제만 알립니다.
//! 알림에는 바뀐 범위 목록 파일의 경로를 실어, 엔진이 그 파일만 일시 중지하게 합니다. 범위 목록 파일 이름 뒤에 UTF-16 코드 단위 1~8개가 붙은 꼴(`<범위 목록 파일>.tmp` 처럼 같은 폴더에서 범위 목록 파일 경로로 시작하는 이름)이
//! 바뀌면 접미사가 가장 짧은 범위 목록 파일 하나가 바뀐 것으로 봅니다 (이웃 이름이 범위 목록 파일이면 그 파일 자신만, 9개 이상은 추정에서 뺌).
//! 같은 알림 목록에서 `renamed_old` 바로 뒤의 `renamed_new` 가 범위 목록 파일이면 확인된 교체입니다. 알림 버퍼가 넘쳐 어느 파일인지 알 수 없을 때는 경로를 비워 보내, 엔진이 게임 전체를 일시 중지하게 합니다.
//! 감시를 세우지 못하거나 도중에 끊기면 변경을 알 수 없으므로 `Notice::WatchFailed` 로 알려, 호출한 쪽이 그 게임의 예열·게임 시작 시 접근·매핑 유지를 하지 않게 합니다.
//! 게임이 실행 중이 아닐 때만 예열하는 파일(그 예열에서만 읽는 파일)만 바뀐 알림은 `Notice::IdleChanged` 로 따로 보내고 다시 읽기 발행 문을 닫지 않습니다 (게임이 플레이마다 쓰는 파일이라서).
//! 기존 범위 목록 파일에 대한 판정은 게임이 실행 중이 아닐 때만 예열하는 목록과 상관없이 이전과 같습니다: 알림 경로가 기존 범위 목록의 어느 파일에도 (접미사 규칙 포함) 귀속되지 않고 그 목록의 파일로 확정될 때만 해당 변경입니다.
//! 게임이 실행 중이 아닐 때만 예열하는 파일이 든 폴더의 만들어짐·지워짐·이름 바뀜은 기존 범위 목록의 폴더 변경과 같이 어느 파일인지 정할 수 없는 변경 (게임 전체) 으로 봅니다: 보수적인 쪽입니다.
//! 알림에는 감시를 세운 세대 번호 (`epoch`) 를 실어, 엔진이 옛 세대의 알림을 새 세대의 판정에 쓰지 않게 합니다.
//! 폴더가 만들어지거나 지워지거나 이름이 바뀌어 범위 목록 파일이 든 폴더(범위 목록 파일의 윗 경로)의 이름이 알림에 나오면, 어느 파일이 바뀌었는지 정할 수 없는 변경으로 보아 경로를 비워 보냅니다 (엔진이 게임 전체를 일시 중지하고 뷰를 모두 해제함).
//! 감시 뿌리 폴더 자체의 이름 바꿈은 뿌리에 건 감시에서 보고되지 않아 다루지 않습니다.

use super::wide;
use crate::plan::normalize_path;
use crate::stop::PublishGate;
use std::collections::{HashMap, HashSet};
use std::mem::zeroed;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::mpsc::{channel, RecvTimeoutError, Sender};
use std::sync::Arc;
use std::thread::JoinHandle;
use std::time::Duration;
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
    /// 범위 목록 파일이 바뀜: 게임 이름과 바뀐 범위 목록 파일의 정규화한 경로 (비어 있으면 어느 파일인지 모름).
    Changed { game: String, files: Vec<String>, epoch: u64 },
    /// 게임이 실행 중이 아닐 때만 예열하는 파일만 바뀜: 게임 이름과 바뀐 파일의 정규화한 경로 (비어 있지 않음).
    IdleChanged { game: String, files: Vec<String>, epoch: u64 },
    /// 감시 요청을 제출하지 못하거나 대기가 실패해 더는 변경을 알 수 없음.
    WatchFailed(String),
}

impl Notice {
    pub fn game(&self) -> &str {
        match self {
            Notice::Changed { game: g, .. } | Notice::IdleChanged { game: g, .. } | Notice::WatchFailed(g) => g,
        }
    }
}

/// 감시 스레드가 첫 감시 요청을 걸 때까지 `spawn` 이 기다리는 상한. 보통은 1 ms 안팎이고, 상한은 부하가 큰 PC 에서 스레드 시작이 늦어도 놓치지 않을 만큼 넉넉하되
/// 스레드가 아예 돌지 못할 때 엔진 한 단계를 오래 막지 않을 만큼만 잡았습니다.
const READY_TIMEOUT: Duration = Duration::from_secs(2);

pub struct DirWatcher {
    stop_event: Arc<OwnedHandle>,
    thread: Option<JoinHandle<()>>,
}

impl DirWatcher {
    /// `root` 아래를 지켜봅니다. `files` 는 정규화한 범위 목록 파일 경로 (`plan::normalize_path`), `idle_only` 는 정규화한 게임이 실행 중이 아닐 때만 예열하는 파일 경로. 폴더를 열지 못하거나 사건·스레드를 만들지 못하면 None.
    /// 핸들은 만들자마자 소유 타입에 담아, 어느 단계에서 실패해도 먼저 만든 핸들이 닫힙니다.
    /// 감시 스레드가 첫 `ReadDirectoryChangesW` 를 건 뒤에 돌아오므로, 돌아온 다음의 변경은 놓치지 않습니다.
    /// 첫 요청이 실패하면 (감시 실패 알림을 보낸 뒤) None, `READY_TIMEOUT` 안에 걸리지 않으면 스레드를 떼어 멈춤 사건만 켜고 None.
    pub fn spawn(game: String, root: &str, files: Arc<HashSet<String>>, idle_only: Arc<HashSet<String>>, epoch: u64, tx: Sender<Notice>, publish_gate: Arc<PublishGate>) -> Option<DirWatcher> {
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
        let (ready_tx, ready_rx) = channel();
        let thread = std::thread::Builder::new().name("dir-watch".into()).spawn(move || watch(game, root, files, idle_only, epoch, tx, dir, io_event, thread_stop, publish_gate, ready_tx)).ok()?;
        let mut watcher = DirWatcher { stop_event, thread: Some(thread) };
        match ready_rx.recv_timeout(READY_TIMEOUT) {
            Ok(()) => Some(watcher),
            Err(RecvTimeoutError::Timeout) => {
                watcher.thread = None; // 핸들을 떼어 join 하지 않음: 스레드가 모든 핸들을 소유하고 멈춤 사건으로 스스로 끝남
                None
            }
            Err(RecvTimeoutError::Disconnected) => None, // 첫 요청 실패: 스레드가 끝나는 중이라 Drop 의 join 이 짧음
        }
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
fn watch(
    game: String,
    root: String,
    files: Arc<HashSet<String>>,
    idle_only: Arc<HashSet<String>>,
    epoch: u64,
    tx: Sender<Notice>,
    dir: OwnedHandle,
    io_event: OwnedHandle,
    stop_event: Arc<OwnedHandle>,
    publish_gate: Arc<PublishGate>,
    ready: Sender<()>,
) {
    let mut ready = Some(ready);
    let (dir, io, stop) = (dir.as_raw_handle() as HANDLE, io_event.as_raw_handle() as HANDLE, stop_event.as_raw_handle() as HANDLE);
    let mut index: Option<(SetIndex, SetIndex)> = None; // (기존 범위 목록, 게임이 실행 중이 아닐 때만 예열하는 목록) 색인: 첫 감시 요청을 건 뒤에 만듦 (색인 만들기가 `spawn` 의 기다림에 들지 않게)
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
            // 첫 요청이 실패해도 알림을 보냄 (유지 중인 뷰를 해제함). 준비 신호는 스레드가 끝나며 끊겨 `spawn` 이 None 을 돌려줌
            publish_gate.block();
            let _ = tx.send(Notice::WatchFailed(game));
            return;
        }

        if let Some(ready) = ready.take() {
            let _ = ready.send(()); // 이제부터의 변경은 이 요청이 받음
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

        let (set_index, idle_index) = index.get_or_insert_with(|| (SetIndex::new(&files), SetIndex::new(&idle_only)));
        // SAFETY: 완료된 요청의 결과를 읽음.
        let ok = unsafe { GetOverlappedResult(dir, &overlapped, &mut bytes, 0) } != 0;
        // 0 바이트는 알림 버퍼가 넘친 것: 어느 파일이 바뀌었는지 모르므로 경로 없이 알림 (게임 전체가 일시 중지됨)
        if !ok || bytes == 0 {
            publish_gate.block();
            if tx.send(Notice::Changed { game: game.clone(), files: Vec::new(), epoch }).is_err() {
                return;
            }
            continue;
        }

        let found = attribute(&read_records(&buffer, bytes as usize, &root), set_index, idle_index);
        // 범위 목록 파일이 든 폴더가 바뀌면 어느 파일인지 정할 수 없으므로 경로를 비워 게임 전체로 알림
        let notices = if found.game {
            vec![Notice::Changed { game: game.clone(), files: Vec::new(), epoch }]
        } else {
            let mut list = Vec::new();
            if !found.set_files.is_empty() {
                list.push(Notice::Changed { game: game.clone(), files: found.set_files, epoch });
            }
            if !found.idle_files.is_empty() {
                list.push(Notice::IdleChanged { game: game.clone(), files: found.idle_files, epoch });
            }
            list
        };
        for notice in notices {
            // 기존 범위 목록 쪽 알림만 발행 문을 닫음: 게임이 실행 중이 아닐 때만 예열하는 파일의 변경은 다시 읽기를 멈추지 않음
            if matches!(notice, Notice::Changed { .. }) {
                publish_gate.block();
            }
            if tx.send(notice).is_err() {
                return;
            }
        }
    }
}

/// 알림 한 번의 귀속: 기존 범위 목록 파일, 게임이 실행 중이 아닐 때만 예열하는 파일, 또는 어느 파일인지 정할 수 없는 게임 전체.
#[derive(Debug, Default, PartialEq, Eq)]
struct Attribution {
    set_files: Vec<String>,
    idle_files: Vec<String>,
    game: bool,
}

/// 기존 범위 목록 색인으로 이전과 똑같이 판정하고, 그 색인의 어느 파일에도 귀속되지 않는 기록만 게임이 실행 중이 아닐 때만 예열하는 목록의 색인으로 판정합니다.
fn attribute(records: &[(u32, String)], set_index: &SetIndex, idle_index: &SetIndex) -> Attribution {
    let set = judge(records, set_index);
    let rest: Vec<(u32, String)> = records.iter().filter(|(_, path)| set_index.owner(path).is_none()).cloned().collect();
    let idle = judge(&rest, idle_index);
    Attribution { set_files: set.files.into_iter().map(|(file, _)| file).collect(), idle_files: idle.files.into_iter().map(|(file, _)| file).collect(), game: set.game || idle.game }
}

/// 범위 목록 파일을 이름으로 빨리 찾는 색인: 정확히 같은 경로와, 같은 폴더 안에서 접미사가 붙은 이름을 가려내기 위한 폴더별 목록.
struct SetIndex {
    exact: HashSet<String>,
    by_dir: HashMap<String, Vec<String>>,
    /// 범위 목록 파일이 들어 있는 폴더 경로 (윗 경로 모두): 이 폴더의 생김·없어짐·이름 바뀜은 그 아래 파일을 가리킴.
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

    /// 바뀐 경로(정규화)가 가리키는 범위 목록 파일: 같은 경로면 그 파일만, 아니면 같은 폴더에서 범위 목록 파일 경로 뒤에 UTF-16 코드 단위 1~8개가 붙은 이름 중
    /// 접미사가 가장 짧은 범위 목록 파일 하나 (`data.pak.tmp` → `data.pak`). 접미사가 9개 이상이면 추정하지 않음.
    fn owner<'a>(&'a self, changed: &str) -> Option<&'a str> {
        if let Some(f) = self.exact.get(changed) {
            return Some(f);
        }

        let (dir, _) = changed.rsplit_once('\\')?;
        self.by_dir
            .get(dir)?
            .iter()
            .filter(|f| changed.len() > f.len() && changed.starts_with(f.as_str()) && changed[f.len()..].encode_utf16().count() <= MAX_SUFFIX_UNITS)
            .min_by_key(|f| changed.len() - f.len())
            .map(String::as_str)
    }
}

/// 접미사로 이웃 이름을 추정하는 길이 상한 (UTF-16 코드 단위).
const MAX_SUFFIX_UNITS: usize = 8;

/// FILE_NOTIFY_INFORMATION 의 동작 값: 만들어짐·지워짐·이전 이름·새 이름 (수정 `3` 은 폴더 안의 변화로도 나와 폴더 변경으로 세지 않음).
const ACTION_ADDED: u32 = 1;
const ACTION_REMOVED: u32 = 2;
const ACTION_RENAMED_OLD: u32 = 4;
const ACTION_RENAMED_NEW: u32 = 5;
/// 알림 버퍼가 넘쳐 목록을 잃었음을 나타내는 가짜 동작 값 (실제 FILE_NOTIFY_INFORMATION 에는 없는 `0`). 사례 대조용 값이고, 실제 유실 분기는 `bytes == 0`.
const ACTION_OVERFLOW: u32 = 0;

/// 범위 목록 파일이 바뀌었다고 본 근거: 추정(원 경로의 변경이나 접미사 이웃의 알림)과 확인된 교체 (같은 목록에서 `renamed_old` 바로 뒤의 `renamed_new` 가 그 파일).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Kind {
    Inferred,
    ConfirmedReplacement,
}

/// 알림 목록의 판정: `game` 이면 어느 파일인지 정할 수 없어 게임 전체를 일시 중지하고, 아니면 `files` (처음 나온 순서, 근거가 겹치면 센 쪽) 만 일시 중지합니다.
#[derive(Debug, Default, PartialEq, Eq)]
struct Judgement {
    game: bool,
    files: Vec<(String, Kind)>,
}

/// 정규화한 전체 경로로 된 알림 목록(동작 값, 경로)을 범위 목록에 대조하는 순수 함수.
fn judge(records: &[(u32, String)], index: &SetIndex) -> Judgement {
    let mut out = Judgement::default();
    let note = |files: &mut Vec<(String, Kind)>, file: &str, kind: Kind| match files.iter_mut().find(|(f, _)| f == file) {
        Some(seen) => seen.1 = seen.1.max(kind),
        None => files.push((file.to_string(), kind)),
    };
    for (i, (action, path)) in records.iter().enumerate() {
        if *action == ACTION_OVERFLOW {
            out.game = true;
            continue;
        }

        out.game |= matches!(*action, ACTION_ADDED | ACTION_REMOVED | ACTION_RENAMED_OLD | ACTION_RENAMED_NEW) && index.ancestors.contains(path);
        if let Some(owner) = index.owner(path) {
            note(&mut out.files, owner, Kind::Inferred);
        }

        let after_old = i > 0 && records[i - 1].0 == ACTION_RENAMED_OLD && records[i - 1].1 != *path;
        if *action == ACTION_RENAMED_NEW && after_old && index.exact.contains(path) {
            note(&mut out.files, path, Kind::ConfirmedReplacement);
        }
    }

    out
}

/// FILE_NOTIFY_INFORMATION 목록에서 바뀐 범위 목록 파일 (정규화한 경로, 중복 없이 처음 나온 순서)과,
/// 범위 목록 파일이 든 폴더가 만들어지거나 지워지거나 이름이 바뀌었는지 (어느 파일인지 정할 수 없는 변경).
#[cfg(test)]
fn changed_files(buffer: &[u32], bytes: usize, root: &str, index: &SetIndex) -> (Vec<String>, bool) {
    let judged = judge(&read_records(buffer, bytes, root), index);
    (judged.files.into_iter().map(|(file, _)| file).collect(), judged.game)
}

/// FILE_NOTIFY_INFORMATION 목록을 (동작 값, 정규화한 전체 경로) 로 읽습니다.
fn read_records(buffer: &[u32], bytes: usize, root: &str) -> Vec<(u32, String)> {
    let raw: &[u8] = {
        // SAFETY: u32 배열을 바이트로 다시 봄 (길이는 `bytes` 로 자름).
        let all = unsafe { std::slice::from_raw_parts(buffer.as_ptr().cast::<u8>(), buffer.len() * 4) };
        &all[..bytes.min(all.len())]
    };
    let mut records: Vec<(u32, String)> = Vec::new();
    let mut at = 0usize;
    while at + 12 <= raw.len() {
        let next = u32::from_le_bytes([raw[at], raw[at + 1], raw[at + 2], raw[at + 3]]) as usize;
        let action = u32::from_le_bytes([raw[at + 4], raw[at + 5], raw[at + 6], raw[at + 7]]);
        let name_bytes = u32::from_le_bytes([raw[at + 8], raw[at + 9], raw[at + 10], raw[at + 11]]) as usize;
        if at + 12 + name_bytes <= raw.len() {
            let units: Vec<u16> = raw[at + 12..at + 12 + name_bytes].chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
            records.push((action, normalize_path(&format!("{root}\\{}", String::from_utf16_lossy(&units)))));
        }

        if next == 0 {
            break;
        }

        at += next;
    }

    records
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
        list.extend(entry(r"data\Pak3.bin.tmp", false)); // 범위 목록에 없는 파일의 임시 파일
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
            (4, r"logs", false),    // 범위 목록 파일이 없는 폴더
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

    /// 공통 사례 파일(`testdata/volatile_file_cases.json`)의 rust 사례를 모두 읽어 쉬기 범위와 판정 종류를 대조합니다.
    #[test]
    fn r9_judgement_matches_every_rust_case_of_the_shared_volatile_file_cases() {
        let cases: Vec<serde_json::Value> = serde_json::from_str(include_str!("../../../../testdata/volatile_file_cases.json")).expect("shared volatile file cases should parse");
        let root = normalize_path(r"D:\Games\X");
        let full = |name: &str| normalize_path(&format!("{root}\\{name}"));
        let mut checked = 0;
        for case in cases.iter().filter(|c| c["target"] == "rust") {
            let id = case["id"].as_str().unwrap();
            let path = full(case["input"]["path"].as_str().unwrap());
            let known: HashSet<String> = match case.get("known") {
                Some(list) => list.as_array().unwrap().iter().map(|p| full(p.as_str().unwrap())).collect(),
                None => [path.clone()].into(),
            };
            let records: Vec<(u32, String)> = case["input"]["records"]
                .as_array()
                .unwrap()
                .iter()
                .map(|r| {
                    let action = match r["action"].as_str().unwrap() {
                        "added" => ACTION_ADDED,
                        "removed" => ACTION_REMOVED,
                        "modified" => 3,
                        "renamed_old" => ACTION_RENAMED_OLD,
                        "renamed_new" => ACTION_RENAMED_NEW,
                        "overflow" => ACTION_OVERFLOW,
                        other => panic!("{id}: unknown action {other}"),
                    };
                    (action, full(r["name"].as_str().unwrap()))
                })
                .collect();
            let judged = judge(&records, &SetIndex::new(&known));
            if !judged.game && case.get("known").is_none() {
                // 이웃 범위 목록 파일이 없는 사례는 일시 중지되는 파일이 `input.path` 하나뿐이거나 없어야 함 (`known` 사례는 이웃이 일시 중지되는 것이 기대라 제외)
                assert!(judged.files.iter().all(|(f, _)| *f == path), "{id}: {:?}", judged.files);
            }

            let mine = judged.files.iter().find(|(f, _)| *f == path).map(|(_, kind)| *kind);
            let (pause, kind) = match (judged.game, mine) {
                (true, _) => ("game", "none"),
                (false, Some(Kind::ConfirmedReplacement)) => ("file", "confirmed_replacement"),
                (false, Some(Kind::Inferred)) => ("file", "inferred"),
                (false, None) => ("none", "none"),
            };
            assert_eq!((pause, kind), (case["expect"]["rust_pause"].as_str().unwrap(), case["expect"]["kind"].as_str().unwrap()), "{id}");
            checked += 1;
        }

        assert_eq!(checked, 16, "the shared cases must keep all 16 rust cases");
    }

    #[test]
    fn r9_the_shortest_suffix_wins_and_nine_or_more_units_are_not_inferred() {
        let index = index_of(&[r"D:\G\a.bin", r"D:\G\a.bin2"]);
        let owner = |name: &str| index.owner(&format!(r"d:\g\{name}"));
        assert_eq!(owner("a.bin2.tmp"), Some(r"d:\g\a.bin2")); // 접미사 4 대 5
        assert_eq!(owner("a.bin12345678"), Some(r"d:\g\a.bin")); // 8 단위는 추정
        assert_eq!(owner("a.bin123456789"), None); // 9 단위는 추정하지 않음
        assert_eq!(owner("a.bin2"), Some(r"d:\g\a.bin2")); // 범위 목록 파일이면 그 파일 자신만
        assert_eq!(owner("sub\\a.bin.tmp"), None); // 같은 폴더가 아님
    }

    #[test]
    fn r9_a_watch_that_cannot_be_set_up_is_reported_as_none_so_the_game_is_not_acted_on() {
        let (tx, _rx) = channel();
        let missing = std::env::temp_dir().join(format!("astercache_resident_nowatch_{}", std::process::id()));
        assert!(DirWatcher::spawn("g".into(), &missing.to_string_lossy(), Arc::new(HashSet::new()), Arc::new(HashSet::new()), 0, tx, Arc::new(PublishGate::new())).is_none());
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
        let watcher = DirWatcher::spawn("g".into(), &dir.to_string_lossy(), files, Arc::new(HashSet::new()), 0, tx, Arc::clone(&publish_gate)).expect("watch");
        std::fs::write(&other, b"22").unwrap();
        assert!(rx.recv_timeout(Duration::from_millis(700)).is_err(), "unrelated file must not notify");
        std::fs::write(&set_file, b"333").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![set_path.clone()], epoch: 0 });
        assert!(publish_gate.is_blocked(), "a matching set-file change must close the reread publication gate before notification");
        // 임시 파일에 쓰고 바꿔 끼우는 갱신도 그 범위 목록 파일이 바뀐 것으로 알림
        while rx.recv_timeout(Duration::from_millis(700)).is_ok() {}
        let tmp = dir.join("set.bin.tmp");
        std::fs::write(&tmp, b"4444").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![set_path], epoch: 0 });
        let started = std::time::Instant::now();
        drop(watcher); // 멈춤 사건으로 스레드가 끝나고 핸들이 닫힘
        assert!(started.elapsed() < Duration::from_secs(5));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r9_a_change_to_an_idle_only_file_is_notified_apart_without_closing_the_publication_gate_but_a_set_file_still_closes_it() {
        let dir = std::env::temp_dir().join(format!("astercache_resident_idlewatch_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let (set_file, idle_file) = (dir.join("set.bin"), dir.join("idle.cache"));
        std::fs::write(&set_file, b"1").unwrap();
        std::fs::write(&idle_file, b"1").unwrap();
        let (tx, rx) = channel();
        let (set_path, idle_path) = (normalize_path(&set_file.to_string_lossy()), normalize_path(&idle_file.to_string_lossy()));
        let publish_gate = Arc::new(PublishGate::new());
        let watcher =
            DirWatcher::spawn("g".into(), &dir.to_string_lossy(), Arc::new([set_path.clone()].into()), Arc::new([idle_path.clone()].into()), 0, tx, Arc::clone(&publish_gate)).expect("watch");
        std::fs::write(&idle_file, b"222").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::IdleChanged { game: "g".into(), files: vec![idle_path], epoch: 0 });
        assert!(!publish_gate.is_blocked(), "an idle-only file change must not close the reread publication gate");
        while rx.recv_timeout(Duration::from_millis(700)).is_ok() {}
        std::fs::write(&set_file, b"333").unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![set_path], epoch: 0 });
        assert!(publish_gate.is_blocked(), "a set file change must still close the gate");
        drop(watcher);
        std::fs::remove_dir_all(dir).unwrap();
    }

    fn records_of(list: &[(u32, &str)], root: &str) -> Vec<(u32, String)> {
        list.iter().map(|(action, name)| (*action, normalize_path(&format!("{root}\\{name}")))).collect()
    }

    #[test]
    fn idle_only_files_never_change_how_a_set_file_notification_is_judged_and_only_unclaimed_names_go_to_them() {
        let (root, set, idle) = (r"D:\Games\X", index_of(&[r"D:\Games\X\a.bin"]), index_of(&[r"D:\Games\X\a.bin2", r"D:\Games\X\cache\c.dat"]));
        let judged = |list: &[(u32, &str)]| attribute(&records_of(list, root), &set, &idle);
        let only = |set_files: &[&str], idle_files: &[&str]| Attribution {
            set_files: set_files.iter().map(|f| normalize_path(&format!("{root}\\{f}"))).collect(),
            idle_files: idle_files.iter().map(|f| normalize_path(&format!("{root}\\{f}"))).collect(),
            game: false,
        };
        // 이 변경 전에는 a.bin2 와 a.bin2.tmp 가 모두 a.bin 의 접미사 이웃으로 a.bin 의 변경이었음: 게임이 실행 중이 아닐 때만 예열하는 a.bin2 가 가로채지 않음
        assert_eq!(judged(&[(3, "a.bin2.tmp")]), only(&["a.bin"], &[]));
        assert_eq!(judged(&[(3, "a.bin2")]), only(&["a.bin"], &[]));
        assert_eq!(judged(&[(3, "a.bin")]), only(&["a.bin"], &[]));
        // 기존 범위 목록의 어느 파일에도 귀속되지 않는 이름만 게임이 실행 중이 아닐 때만 예열하는 파일로 확정
        assert_eq!(judged(&[(3, r"cache\c.dat")]), only(&[], &[r"cache\c.dat"]));
        assert_eq!(judged(&[(3, r"cache\c.dat.tmp"), (3, "a.bin")]), only(&["a.bin"], &[r"cache\c.dat"]));
        assert_eq!(judged(&[(3, "other.txt")]), Attribution::default());
        // 게임이 실행 중이 아닐 때만 예열하는 파일이 든 폴더의 이름 바뀜은 보수적으로 게임 전체
        assert!(judged(&[(4, "cache")]).game);
        // 알림 한 번에 대한 기존 범위 목록 쪽 판정은 게임이 실행 중이 아닐 때만 예열하는 목록의 색인이 비어 있을 때와 같음
        let none = index_of(&[]);
        for list in [&[(3, "a.bin2.tmp")][..], &[(4, "a.bin.tmp"), (5, "a.bin")], &[(2, "data")]] {
            let with = attribute(&records_of(list, root), &set, &idle);
            let without = attribute(&records_of(list, root), &set, &none);
            assert_eq!((with.set_files, with.game && !without.game), (without.set_files, false), "{list:?}");
        }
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
        let watcher = DirWatcher::spawn("g".into(), &dir.to_string_lossy(), files, Arc::new(HashSet::new()), 0, tx, Arc::new(PublishGate::new())).expect("watch");
        std::fs::rename(dir.join("data"), dir.join("data2")).unwrap();
        assert_eq!(rx.recv_timeout(Duration::from_secs(10)).unwrap(), Notice::Changed { game: "g".into(), files: vec![], epoch: 0 });
        drop(watcher);
        std::fs::remove_dir_all(dir).unwrap();
    }
}
