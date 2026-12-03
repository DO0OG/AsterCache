//! RWH 를 받은 파일 하나에서 겹친 읽기 하나만 처리하는 Windows 경로입니다.

use super::mapping::{file_identity_handle, final_path_allowed, final_path_handle};
use super::wide;
use crate::constants::GUARDED_READ_BYTES;
use crate::guarded_walk::{GuardedReadBackend, ReadObservation, ReadResult};
use crate::plan::{SetData, SetFile};
use crate::touch_walk::{SkipReason, StopCheck};
use std::cell::UnsafeCell;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::Instant;
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, GENERIC_READ, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{CreateFileW, SetFileInformationByHandle, FILE_FLAG_OVERLAPPED, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
use windows_sys::Win32::System::Threading::{CreateEventW, ResetEvent, SetEvent, WaitForMultipleObjects, WaitForSingleObject};
use windows_sys::Win32::System::IO::DeviceIoControl;

const ERROR_IO_PENDING: i32 = 997;
const STATUS_PENDING: usize = 0x103;
const STATUS_SUCCESS: usize = 0;
const FSCTL_REQUEST_OPLOCK: u32 = 0x0009_0240;
const FILE_IO_PRIORITY_HINT_INFO: i32 = 12;
const IO_PRIORITY_LOW: i32 = 1;
const WAIT_OBJECT_0: u32 = 0;
const WAIT_TIMEOUT: u32 = 258;
const WAIT_FAILED: u32 = u32::MAX;

#[repr(C)]
struct Overlapped {
    internal: usize,
    internal_high: usize,
    offset: u32,
    offset_high: u32,
    event: HANDLE,
}

// 낮은 쪽 정렬(4 바이트)인 스택 값을 넘기면 커널이 오류 998 로 거부하는 경우가 있어 8 바이트 정렬로 둡니다.
#[repr(C, align(8))]
struct AlignedHint(i32);

#[repr(C)]
struct OplockRequestInput {
    structure_version: u16,
    structure_length: u16,
    requested_oplock_level: u32,
    flags: u32,
}

struct Shared {
    file: isize,
    oplock_event: isize,
    abort_event: isize,
    armed_event: isize,
    issue_done_event: isize,
    read_event: isize,
    closed_event: isize,
    oplock_overlapped: UnsafeCell<Overlapped>,
    read_overlapped: UnsafeCell<Overlapped>,
    read_buffer: UnsafeCell<Box<[u8]>>,
    read_bytes_returned: UnsafeCell<u32>,
    oplock_input: UnsafeCell<OplockRequestInput>,
    oplock_output: UnsafeCell<[u8; 24]>,
    aborted: AtomicBool,
    broken: AtomicBool,
    read_pending: AtomicBool,
}

// SAFETY: 각 OVERLAPPED 와 버퍼는 한 번에 한 스레드 또는 완료된 Windows I/O 만 접근합니다.
unsafe impl Send for Shared {}
// SAFETY: 다른 스레드는 이벤트와 원자 값만 읽고, 읽기 버퍼는 완료 전까지 호출자가 재사용하지 않습니다.
unsafe impl Sync for Shared {}

pub struct GuardedFile {
    shared: Arc<Shared>,
    responder: Option<JoinHandle<()>>,
    _events: [OwnedHandle; 6],
}

impl GuardedFile {
    pub fn open(expected: &SetFile, roots: &[String]) -> Result<Self, SkipReason> {
        let path = wide(&expected.path);
        // SAFETY: path 는 NUL 로 끝나는 UTF-16 이고 공유 전부와 겹친 읽기 플래그를 지정합니다.
        let file =
            unsafe { CreateFileW(path.as_ptr(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, std::ptr::null(), OPEN_EXISTING, FILE_FLAG_OVERLAPPED, std::ptr::null_mut()) };
        if file == INVALID_HANDLE_VALUE {
            // SAFETY: 방금 이 스레드에서 실패한 CreateFileW 의 오류를 바로 읽습니다.
            return Err(open_error(unsafe { GetLastError() } as i32));
        }

        let events = match create_events() {
            Ok(events) => events,
            Err(reason) => {
                // SAFETY: CreateFileW 로 연 파일 핸들을 다른 곳에 넘기지 않았습니다.
                unsafe { CloseHandle(file) };
                return Err(reason);
            }
        };
        let [oplock_event, abort_event, armed_event, issue_done_event, read_event, closed_event] = events;
        let handle_id = |event: &OwnedHandle| event.as_raw_handle() as isize;
        let shared = Arc::new(Shared {
            file: file as isize,
            oplock_event: handle_id(&oplock_event),
            abort_event: handle_id(&abort_event),
            armed_event: handle_id(&armed_event),
            issue_done_event: handle_id(&issue_done_event),
            read_event: handle_id(&read_event),
            closed_event: handle_id(&closed_event),
            oplock_overlapped: UnsafeCell::new(Overlapped { internal: 0, internal_high: 0, offset: 0, offset_high: 0, event: raw(&oplock_event) }),
            read_overlapped: UnsafeCell::new(Overlapped { internal: 0, internal_high: 0, offset: 0, offset_high: 0, event: raw(&read_event) }),
            read_buffer: UnsafeCell::new(vec![0; GUARDED_READ_BYTES as usize].into_boxed_slice()),
            read_bytes_returned: UnsafeCell::new(0),
            oplock_input: UnsafeCell::new(OplockRequestInput { structure_version: 1, structure_length: 12, requested_oplock_level: 7, flags: 1 }),
            oplock_output: UnsafeCell::new([0; 24]),
            aborted: AtomicBool::new(false),
            broken: AtomicBool::new(false),
            read_pending: AtomicBool::new(false),
        });

        let thread_shared = Arc::clone(&shared);
        let responder = match thread::Builder::new().name("aster-oplock-response".into()).spawn(move || respond_to_break(thread_shared)) {
            Ok(thread) => thread,
            Err(_) => {
                // SAFETY: 응답 스레드가 만들어지지 않아 파일 핸들은 이 스레드만 소유합니다.
                unsafe { CloseHandle(file) };
                return Err(SkipReason::ResponseThreadUnavailable);
            }
        };
        let opened = Self { shared, responder: Some(responder), _events: [oplock_event, abort_event, armed_event, issue_done_event, read_event, closed_event] };

        // SAFETY: 이 입력·출력 버퍼와 OVERLAPPED 는 응답 스레드가 닫힐 때까지 Shared 안에 살아 있습니다.
        // 이벤트는 파일별 완료 알림을 직접 기다리므로 별도 포트와 완료 분배 상태가 필요하지 않습니다.
        let request = unsafe {
            DeviceIoControl(
                file,
                FSCTL_REQUEST_OPLOCK,
                opened.shared.oplock_input.get().cast(),
                std::mem::size_of::<OplockRequestInput>() as u32,
                opened.shared.oplock_output.get().cast(),
                24,
                std::ptr::null_mut(),
                opened.shared.oplock_overlapped.get().cast(),
            )
        };
        // SAFETY: DeviceIoControl 실패 직후 같은 스레드에서 오류 번호를 보존합니다.
        let request_error = if request == 0 { (unsafe { GetLastError() }) as i32 } else { -1 };
        if request == 0 && request_error != ERROR_IO_PENDING {
            opened.abort_and_wait();
            return Err(SkipReason::OplockNotGranted(request_error));
        }
        if request != 0 {
            opened.abort_and_wait();
            return Err(SkipReason::OplockNotGranted(-1));
        }

        let mut priority = AlignedHint(IO_PRIORITY_LOW);
        // SAFETY: priority 는 FILE_IO_PRIORITY_HINT_INFO 의 4 바이트 입력 구조체입니다.
        let lowered = unsafe { SetFileInformationByHandle(file, FILE_IO_PRIORITY_HINT_INFO, std::ptr::from_mut(&mut priority).cast(), 4) != 0 };
        if !lowered {
            // SAFETY: 실패한 SetFileInformationByHandle 직후 오류 번호를 보존합니다.
            let error = unsafe { GetLastError() } as i32;
            opened.abort_and_wait();
            return Err(SkipReason::Open(error));
        }

        match file_identity_handle(file) {
            Some((file_ref, length, mtime)) if file_ref == expected.file_ref && length == expected.length && mtime == expected.mtime_filetime => {}
            Some(_) => {
                opened.abort_and_wait();
                return Err(SkipReason::IdentityChanged);
            }
            None => {
                opened.abort_and_wait();
                return Err(SkipReason::Open(-1));
            }
        }

        match final_path_handle(file) {
            Some(path) if final_path_allowed(&path, roots) => {}
            Some(_) => {
                opened.abort_and_wait();
                return Err(SkipReason::OutsideRoots);
            }
            None => {
                opened.abort_and_wait();
                return Err(SkipReason::Open(-1));
            }
        }

        signal(opened.shared.armed_event);
        Ok(opened)
    }

    pub fn read_at(&mut self, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck) -> ReadResult {
        if self.break_detected() {
            self.abort_and_wait();
            return ReadResult::Failed { reason: self.abort_reason(), observation: None };
        }
        if let Some(reason) = stop.should_stop(processed_bytes, u64::from(length)) {
            self.abort_and_wait();
            return ReadResult::Stopped { reason, observation: None };
        }

        reset(self.shared.issue_done_event);
        reset(self.shared.read_event);
        if self.break_detected() {
            signal(self.shared.read_event);
            signal(self.shared.issue_done_event);
            self.abort_and_wait();
            self.wait_closed();
            return ReadResult::Failed { reason: self.abort_reason(), observation: None };
        }

        let overlapped = self.shared.read_overlapped.get();
        let buffer = self.shared.read_buffer.get();
        // SAFETY: 이전 읽기는 완료됐고 이번 읽기 전에 OVERLAPPED 와 64 KiB 이하 버퍼를 준비합니다.
        unsafe {
            (*overlapped).internal = 0;
            (*overlapped).internal_high = 0;
            (*overlapped).offset = offset as u32;
            (*overlapped).offset_high = (offset >> 32) as u32;
        }
        // SAFETY: 얻은 포인터는 이번 ReadFile 완료 전까지 다시 빌리지 않습니다.
        let buffer_ptr = unsafe { (*buffer).as_mut_ptr() };
        let bytes_returned = self.shared.read_bytes_returned.get();
        // SAFETY: 이전 읽기는 끝났고 이 출력 값은 다음 ReadFile 가 끝날 때까지 재사용하지 않습니다.
        unsafe { *bytes_returned = 0 };
        self.shared.read_pending.store(true, Ordering::Release);
        let started = Instant::now();
        // SAFETY: 파일은 겹친 읽기로 열렸고 버퍼·OVERLAPPED·출력 값은 완료될 때까지 살아 있습니다.
        let ok = unsafe { windows_sys::Win32::Storage::FileSystem::ReadFile(raw_file(&self.shared), buffer_ptr.cast(), length, bytes_returned, overlapped.cast()) };
        // SAFETY: ReadFile 가 기록한 OVERLAPPED 상태를 판별용으로 즉시 읽습니다.
        let status_at_return = unsafe { std::ptr::read_volatile(std::ptr::addr_of!((*overlapped).internal)) };
        let cache_hit = status_at_return != STATUS_PENDING;
        // SAFETY: ReadFile 의 실패 오류는 같은 스레드에서 다른 API 호출 전에 읽습니다.
        let error = if ok == 0 { (unsafe { GetLastError() }) as i32 } else { 0 };
        let pending = ok == 0 && error == ERROR_IO_PENDING;
        if !pending {
            self.shared.read_pending.store(false, Ordering::Release);
            signal(self.shared.read_event);
        }
        signal(self.shared.issue_done_event);

        if !pending && ok == 0 {
            return ReadResult::Failed { reason: SkipReason::Read(error), observation: None };
        }

        let observation = ReadObservation { cache_hit, elapsed_ms: started.elapsed().as_secs_f64() * 1000.0 };
        if self.break_detected() {
            self.abort_and_wait();
            self.wait_closed();
            return ReadResult::Failed { reason: self.abort_reason(), observation: Some(observation) };
        }

        if pending {
            loop {
                // SAFETY: read_event 는 이번 읽기의 OVERLAPPED 에 연결된 수동 초기화 이벤트입니다.
                let waited = unsafe { WaitForSingleObject(raw_event(self.shared.read_event), 50) };
                if waited == WAIT_OBJECT_0 {
                    self.shared.read_pending.store(false, Ordering::Release);
                    let observation = ReadObservation { cache_hit, elapsed_ms: started.elapsed().as_secs_f64() * 1000.0 };
                    if self.break_detected() {
                        self.abort_and_wait();
                        self.wait_closed();
                        return ReadResult::Failed { reason: self.abort_reason(), observation: Some(observation) };
                    }
                    return self.read_status(length, observation);
                }
                if waited == WAIT_FAILED {
                    // SAFETY: 실패한 대기 직후 오류 번호를 보존합니다.
                    let error = unsafe { GetLastError() } as i32;
                    self.abort_and_wait();
                    return ReadResult::Failed { reason: SkipReason::Read(error), observation: Some(observation) };
                }
                if let Some(reason) = stop.should_interrupt(processed_bytes, u64::from(length)) {
                    self.abort_and_wait();
                    return ReadResult::Stopped { reason, observation: Some(observation) };
                }
                if self.break_detected() {
                    self.abort_and_wait();
                    self.wait_closed();
                    return ReadResult::Failed { reason: self.abort_reason(), observation: Some(observation) };
                }
            }
        }

        self.read_status(length, observation)
    }

    fn read_status(&self, length: u32, observation: ReadObservation) -> ReadResult {
        let overlapped = self.shared.read_overlapped.get();
        // SAFETY: ReadFile 완료 이벤트 뒤에 OVERLAPPED 를 읽고 다음 요청 전까지 재사용하지 않습니다.
        let (status, transferred) = unsafe { ((*overlapped).internal, (*overlapped).internal_high) };
        if status != STATUS_SUCCESS {
            return ReadResult::Failed { reason: SkipReason::Read(status as i32), observation: Some(observation) };
        }
        if transferred != length as usize {
            return ReadResult::Failed { reason: SkipReason::Read(-1), observation: Some(observation) };
        }
        ReadResult::Completed(observation)
    }

    fn abort_reason(&self) -> SkipReason {
        if self.shared.broken.load(Ordering::Acquire) {
            SkipReason::OplockBroken
        } else {
            SkipReason::Read(-1)
        }
    }

    fn break_detected(&self) -> bool {
        if self.shared.aborted.load(Ordering::Acquire) {
            return true;
        }

        // SAFETY: oplock_event 는 이 파일이 살아 있는 동안 소유하는 수동 초기화 이벤트입니다.
        let state = unsafe { WaitForSingleObject(raw_event(self.shared.oplock_event), 0) };
        state != WAIT_TIMEOUT
    }

    fn abort_and_wait(&self) {
        signal(self.shared.abort_event);
        signal(self.shared.armed_event);
        self.wait_closed();
    }

    fn wait_closed(&self) {
        // SAFETY: closed_event 는 응답 스레드가 파일 핸들을 닫은 뒤에 신호를 보냅니다.
        unsafe { WaitForSingleObject(raw_event(self.shared.closed_event), u32::MAX) };
    }
}

impl Drop for GuardedFile {
    fn drop(&mut self) {
        self.abort_and_wait();
        if let Some(responder) = self.responder.take() {
            let _ = responder.join();
        }
    }
}

fn respond_to_break(shared: Arc<Shared>) {
    let first = [raw_event(shared.armed_event), raw_event(shared.abort_event)];
    // SAFETY: 두 이벤트는 응답 스레드가 끝날 때까지 소유자가 유지합니다.
    let armed = unsafe { WaitForMultipleObjects(2, first.as_ptr(), 0, u32::MAX) };
    if armed == WAIT_OBJECT_0 + 1 {
        finish_abort(&shared, false);
        return;
    }

    let watched = [raw_event(shared.oplock_event), raw_event(shared.abort_event)];
    // SAFETY: oplock 과 중단 이벤트 두 개는 응답 스레드가 끝날 때까지 유효합니다.
    let event = unsafe { WaitForMultipleObjects(2, watched.as_ptr(), 0, u32::MAX) };
    finish_abort(&shared, event == WAIT_OBJECT_0);
}

fn finish_abort(shared: &Shared, broken: bool) {
    shared.aborted.store(true, Ordering::Release);
    if broken {
        shared.broken.store(true, Ordering::Release);
    }
    // SAFETY: issue_done_event 는 ReadFile 호출이 끝난 뒤마다 신호를 받습니다.
    unsafe { WaitForSingleObject(raw_event(shared.issue_done_event), u32::MAX) };
    // SAFETY: 같은 핸들에서 현재 진행 중인 읽기만 취소하며 버퍼와 OVERLAPPED 는 계속 살아 있습니다.
    unsafe { windows_sys::Win32::System::IO::CancelIoEx(raw_file(shared), std::ptr::null()) };
    if shared.read_pending.load(Ordering::Acquire) {
        // SAFETY: pending 읽기의 OVERLAPPED 이벤트가 완료 또는 취소 완료를 알릴 때까지 기다립니다.
        unsafe { WaitForSingleObject(raw_event(shared.read_event), u32::MAX) };
    }
    // SAFETY: 진행 중 읽기가 완료된 뒤 응답 스레드만 파일 핸들을 닫습니다.
    unsafe { CloseHandle(raw_file(shared)) };
    signal(shared.closed_event);
}

fn create_events() -> Result<[OwnedHandle; 6], SkipReason> {
    let mut events = Vec::with_capacity(6);
    for initial in [false, false, false, true, true, false] {
        // SAFETY: 이벤트는 현재 프로세스 전용이고 수동 초기화 상태를 명시합니다.
        let event = unsafe { CreateEventW(std::ptr::null(), 1, i32::from(initial), std::ptr::null()) };
        if event.is_null() {
            // SAFETY: 방금 실패한 CreateEventW 의 오류를 바로 읽습니다.
            return Err(SkipReason::Open(unsafe { GetLastError() } as i32));
        }
        // SAFETY: CreateEventW 가 반환한 새 핸들의 소유권을 OwnedHandle 로 넘깁니다.
        events.push(unsafe { OwnedHandle::from_raw_handle(event.cast()) });
    }
    let events: [OwnedHandle; 6] = events.try_into().map_err(|_| SkipReason::Open(-1))?;
    Ok(events)
}

fn open_error(error: i32) -> SkipReason {
    match error {
        32 | 33 => SkipReason::SharingViolation,
        _ => SkipReason::Open(error),
    }
}

fn raw(event: &OwnedHandle) -> HANDLE {
    event.as_raw_handle().cast()
}

fn raw_event(event: isize) -> HANDLE {
    event as HANDLE
}

fn raw_file(shared: &Shared) -> HANDLE {
    shared.file as HANDLE
}

fn signal(event: isize) {
    // SAFETY: event 는 Shared 가 보유한 유효한 이벤트 핸들입니다.
    unsafe { SetEvent(raw_event(event)) };
}

fn reset(event: isize) {
    // SAFETY: event 는 Shared 가 보유한 유효한 수동 초기화 이벤트 핸들입니다.
    unsafe { ResetEvent(raw_event(event)) };
}

pub struct GuardedReader<'a> {
    set: &'a SetData,
    roots: Vec<String>,
}

impl<'a> GuardedReader<'a> {
    pub fn new(set: &'a SetData, roots: Vec<String>) -> Self {
        Self { set, roots }
    }
}

impl GuardedReadBackend for GuardedReader<'_> {
    type Session = GuardedFile;

    fn open(&mut self, file: usize) -> Result<Self::Session, SkipReason> {
        GuardedFile::open(&self.set.files[file], &self.roots)
    }

    fn read_at(&mut self, session: &mut Self::Session, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck) -> ReadResult {
        session.read_at(offset, length, processed_bytes, stop)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::os::mapping::file_identity;
    use crate::plan::{normalize_path, Range, SetSource};
    use crate::touch_walk::StopReason;
    use std::fs::{self, OpenOptions};
    use std::io::Write;
    use std::os::windows::fs::OpenOptionsExt;
    use std::path::PathBuf;

    const ERROR_OPLOCK_NOT_GRANTED: i32 = 300;

    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    struct TempDir(PathBuf);
    impl TempDir {
        fn new() -> Self {
            static NEXT: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
            loop {
                let path = std::env::temp_dir().join(format!("astercache_guarded_read_{}_{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed)));
                if fs::create_dir(&path).is_ok() {
                    return Self(path);
                }
            }
        }
    }
    impl Drop for TempDir {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn expected(path: &std::path::Path) -> SetFile {
        let file = std::fs::File::open(path).unwrap();
        let (file_ref, length, mtime_filetime) = file_identity(&file).unwrap();
        SetFile { path: path.to_string_lossy().into_owned(), file_ref, length, mtime_filetime, in_roots: true }
    }

    fn set(file: SetFile, length: u64) -> SetData {
        SetData {
            source: SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: length,
            bytes: length,
            files: vec![file],
            ranges: vec![Range { file: 0, offset: 0, length }],
            fingerprint: 0,
        }
    }

    fn write_file(path: &std::path::Path, length: usize) {
        let mut file = fs::File::create(path).unwrap();
        file.write_all(&vec![0x5a; length]).unwrap();
    }

    #[test]
    fn a_guarded_read_reaches_the_end_of_the_file() {
        let dir = TempDir::new();
        let path = dir.0.join("sample.bin");
        write_file(&path, 2 * GUARDED_READ_BYTES as usize + 4096);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let set = set(file, 2 * GUARDED_READ_BYTES + 4096);
        let mut reader = GuardedReader::new(&set, roots);
        let report = crate::guarded_walk::lift(&mut reader, &set, u64::MAX, &mut Never);
        assert_eq!(report.stop, StopReason::Completed);
        assert_eq!(report.processed_bytes, 2 * GUARDED_READ_BYTES + 4096);
        assert_eq!(report.skipped.len(), 0);
    }

    #[test]
    fn an_exclusive_open_breaks_the_oplock_and_succeeds_after_the_read_handle_closes() {
        let dir = TempDir::new();
        let path = dir.0.join("sample.bin");
        write_file(&path, 128 * 1024);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open(&file, &roots).unwrap();
        let exclusive_path = path.clone();
        let opened = thread::spawn(move || OpenOptions::new().read(true).share_mode(0).open(exclusive_path));
        let exclusive = opened.join().unwrap().unwrap();
        assert!(guarded.shared.broken.load(Ordering::Acquire));
        drop(exclusive);
        drop(guarded);
    }

    #[test]
    fn a_file_already_opened_by_another_handle_is_not_read() {
        let dir = TempDir::new();
        let path = dir.0.join("sample.bin");
        write_file(&path, 128 * 1024);
        let already_open = OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE).open(&path).unwrap();
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        assert!(matches!(GuardedFile::open(&file, &roots), Err(SkipReason::OplockNotGranted(ERROR_OPLOCK_NOT_GRANTED))));
        drop(already_open);
    }

    #[test]
    fn abort_closes_the_file_handle() {
        let dir = TempDir::new();
        let path = dir.0.join("sample.bin");
        write_file(&path, 128 * 1024);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open(&file, &roots).unwrap();
        guarded.abort_and_wait();
        drop(guarded);
        let exclusive = OpenOptions::new().read(true).share_mode(0).open(&path).unwrap();
        drop(exclusive);
    }
}
