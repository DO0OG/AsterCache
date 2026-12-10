//! RWH 를 받은 파일 하나에서 겹친 읽기 하나만 처리하는 Windows 경로입니다.
//!
//! 한 파일에 쓰는 것: 겹친 핸들 하나, 읽기 요청 하나, oplock 요청 하나, 응답 스레드 하나.
//! 핸들은 끊김 즉시 닫습니다. 완료가 늦는 요청의 버퍼·`OVERLAPPED`·이벤트는 제한 시간 뒤에도 `Arc` 로 보존합니다.

use super::wide;
use crate::constants::{CACHE_HIT_MAX_MS, GUARDED_READ_BYTES, REREAD_COPY_BUFFER_BYTES, REREAD_SYNC_MISS_MS};
use crate::guarded_walk::{is_cache_hit, is_undecided, GuardedReadBackend, ReadObservation, ReadResult};
use crate::guarded_walk::{SkipReason, StopCheck};
use crate::plan::{is_under, SetData, SetFile};
use std::cell::UnsafeCell;
use std::fs::File;
use std::mem::{size_of, zeroed};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Instant;
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, GENERIC_READ, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFile2, FileBasicInfo, FileIdInfo, GetFileInformationByHandleEx, GetFileSizeEx, GetFinalPathNameByHandleW, ReadFile, SetFileInformationByHandle, CREATEFILE2_EXTENDED_PARAMETERS,
    FILE_BASIC_INFO, FILE_FLAG_OVERLAPPED, FILE_FLAG_RANDOM_ACCESS, FILE_ID_INFO, FILE_NAME_NORMALIZED, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING, VOLUME_NAME_DOS,
};
use windows_sys::Win32::System::Threading::{CreateEventW, GetCurrentThread, ResetEvent, SetEvent, SetThreadPriority, WaitForMultipleObjects, WaitForSingleObject, THREAD_PRIORITY_ABOVE_NORMAL};
use windows_sys::Win32::System::IO::{CancelIoEx, DeviceIoControl};

// ---- 열린 파일의 신원·최종 경로 대조 (옛 `os::mapping` 에서 옮김) ----

/// 파일 ID(앞 8 바이트)·길이·수정 시각.
pub fn file_identity(file: &File) -> Option<(u64, u64, u64)> {
    // SAFETY: 구조체는 0 으로 채워도 유효한 숫자 구조체이고 핸들은 살아 있는 File 의 것.
    let (mut id, mut basic): (FILE_ID_INFO, FILE_BASIC_INFO) = unsafe { (zeroed(), zeroed()) };
    let h = file.as_raw_handle();
    // SAFETY: 각 호출의 버퍼는 그 클래스의 구조체 크기 그대로.
    let ok = unsafe {
        GetFileInformationByHandleEx(h, FileIdInfo, std::ptr::from_mut(&mut id).cast(), size_of::<FILE_ID_INFO>() as u32) != 0
            && GetFileInformationByHandleEx(h, FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) != 0
    };
    let reference = u64::from_le_bytes(id.FileId.Identifier[..8].try_into().ok()?);
    ok.then_some((reference, file.metadata().ok()?.len(), basic.LastWriteTime as u64))
}

/// 열린 핸들이 가리키는 파일의 (파일 ID 앞 8 바이트, 길이, 수정 시각). 조회 실패는 None.
pub(crate) fn file_identity_handle(handle: HANDLE) -> Option<(u64, u64, u64)> {
    // SAFETY: 구조체는 0 으로 채운 유효한 출력 값이고 핸들은 열린 파일 핸들입니다.
    let (mut id, mut basic): (FILE_ID_INFO, FILE_BASIC_INFO) = unsafe { (zeroed(), zeroed()) };
    // SAFETY: 각 출력 버퍼는 API 가 요구하는 구조체 크기입니다.
    let ok = unsafe {
        GetFileInformationByHandleEx(handle, FileIdInfo, std::ptr::from_mut(&mut id).cast(), size_of::<FILE_ID_INFO>() as u32) != 0
            && GetFileInformationByHandleEx(handle, FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) != 0
    };
    let reference = u64::from_le_bytes(id.FileId.Identifier[..8].try_into().ok()?);
    let mut length = 0i64;
    // SAFETY: length 는 GetFileSizeEx 가 채울 유효한 출력 값입니다.
    let size_ok = unsafe { GetFileSizeEx(handle, &mut length) != 0 };
    (ok && size_ok && length >= 0).then_some((reference, length as u64, basic.LastWriteTime as u64))
}

/// 열린 핸들의 ChangeTime (FILETIME). 조회 실패는 None.
pub(crate) fn file_change_time_handle(handle: HANDLE) -> Option<u64> {
    // SAFETY: 구조체는 0 으로 채운 유효한 출력 값이고 핸들은 열린 파일 핸들입니다.
    let mut basic: FILE_BASIC_INFO = unsafe { zeroed() };
    // SAFETY: 출력 버퍼는 API 가 요구하는 구조체 크기입니다.
    let ok = unsafe { GetFileInformationByHandleEx(handle, FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) != 0 };
    ok.then_some(basic.ChangeTime as u64)
}

/// 열린 핸들이 실제로 가리키는 파일의 최종 경로 (정션·심볼릭 링크를 따라간 뒤). 조회 실패는 None.
pub(crate) fn final_path_handle(handle: HANDLE) -> Option<String> {
    let mut buf = vec![0u16; 1024];
    loop {
        // SAFETY: 핸들은 열린 파일 핸들이고 버퍼 길이를 UTF-16 단위로 전달합니다.
        let n = unsafe { GetFinalPathNameByHandleW(handle, buf.as_mut_ptr(), buf.len() as u32, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS) } as usize;
        if n == 0 {
            return None;
        }
        if n < buf.len() {
            return Some(String::from_utf16_lossy(&buf[..n]));
        }
        buf.resize(n + 1, 0);
    }
}

/// 최종 경로가 정규화한 허용 폴더 가운데 하나 아래인가.
pub fn final_path_allowed(final_path: &str, normalized_roots: &[String]) -> bool {
    normalized_roots.iter().any(|root| is_under(final_path, root))
}

const ERROR_IO_PENDING: i32 = 997;
const ERROR_INVALID_PARAMETER: i32 = 87;
const STATUS_PENDING: usize = 0x103;
const STATUS_SUCCESS: usize = 0;
/// 읽기(1) + 핸들 캐시(2). 1 만 주면 읽기 oplock 뿐이라 공유 없는 열기를 기다리게 하지 못합니다 (테스트로 확인).
const OPLOCK_LEVEL_READ_HANDLE: u32 = 3;
const OPLOCK_LEVEL_READ_WRITE_HANDLE: u32 = 7;
const FSCTL_REQUEST_OPLOCK: u32 = 0x0009_0240;
/// 열기와 oplock 요청을 한 덩어리로 묶는 플래그: 요청을 하기 전에 다른 프로세스가 여는 일이 실패하지 않고 요청이 끝날 때까지 기다림 (W270 실측, `CreateFile2` 로만 듣습니다).
const FILE_FLAG_OPEN_REQUIRING_OPLOCK: u32 = 0x0004_0000;
const FILE_IO_PRIORITY_HINT_INFO: i32 = 12;
const IO_PRIORITY_LOW: i32 = 1;
const WAIT_OBJECT_0: u32 = 0;
const WAIT_TIMEOUT: u32 = 258;
const WAIT_FAILED: u32 = u32::MAX;
/// 핸들을 닫은 뒤 취소 완료를 확인하는 상한. 핸들 닫기는 이 대기를 기다리지 않습니다.
const COMPLETION_WAIT_MS: u32 = 100;
/// 끝내 완료되지 않은 R4 요청은 서비스당 한 건까지만 보존합니다.
const REREAD_UNCONFIRMED_LEAK_LIMIT: u64 = 1;
static REREAD_UNCONFIRMED_LEAKS: AtomicU64 = AtomicU64::new(0);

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

/// 이벤트 번호 (모두 수동 초기화).
const EV_OPLOCK: usize = 0; // oplock 요청의 완료(깨짐 또는 취소)
const EV_ABORT: usize = 1; // 중단 요청
const EV_ARMED: usize = 2; // 초기 조회가 끝나 응답 스레드가 핸들을 닫아도 되는 때
const EV_READ: usize = 3; // 읽기 요청의 완료
const EV_CLOSED: usize = 4; // 응답 스레드가 핸들을 닫고 정리를 마침
const EVENTS: usize = 5;

struct Shared {
    /// 0 이면 아직 열지 못함.
    file: AtomicIsize,
    read_issue: Mutex<()>,
    events: [OwnedHandle; EVENTS],
    oplock_overlapped: UnsafeCell<Overlapped>,
    read_overlapped: UnsafeCell<Overlapped>,
    read_buffer: UnsafeCell<Box<[u8]>>,
    read_bytes_returned: UnsafeCell<u32>,
    oplock_input: UnsafeCell<OplockRequestInput>,
    oplock_output: UnsafeCell<[u8; 24]>,
    aborted: AtomicBool,
    broken: AtomicBool,
    /// 발행했고 완료를 아직 받지 않은 읽기가 있을 수 있음 (발행 직전에 켜고, 완료를 받은 뒤 끔).
    read_issued: AtomicBool,
    /// 발행했고 완료(깨짐 또는 취소)를 아직 받지 않은 oplock 요청이 있을 수 있음.
    oplock_issued: AtomicBool,
    completion_unconfirmed: AtomicBool,
    reread: bool,
}

// SAFETY: 각 OVERLAPPED 와 버퍼는 한 번에 한 스레드 또는 완료된 Windows I/O 만 접근합니다.
unsafe impl Send for Shared {}
// SAFETY: 다른 스레드는 이벤트와 원자 값만 읽고, 읽기 버퍼는 완료 전까지 호출자가 재사용하지 않습니다.
unsafe impl Sync for Shared {}

impl Shared {
    fn new(buffer_bytes: u64, reread: bool) -> Result<Self, SkipReason> {
        let buffer_bytes = usize::try_from(buffer_bytes).map_err(|_| SkipReason::Open(ERROR_INVALID_PARAMETER))?;
        let events = create_events()?;
        // 할당 실패는 프로세스를 죽이지 않고 호출한 쪽이 그 회차를 멈추게 오류로 돌려줍니다.
        let mut buffer = Vec::new();
        buffer.try_reserve_exact(buffer_bytes).map_err(|_| SkipReason::OutOfMemory)?;
        buffer.resize(buffer_bytes, 0);
        let handle = |i: usize| -> HANDLE { events[i].as_raw_handle().cast() };
        let (oplock, read) = (handle(EV_OPLOCK), handle(EV_READ));
        Ok(Self {
            file: AtomicIsize::new(0),
            read_issue: Mutex::new(()),
            oplock_overlapped: UnsafeCell::new(Overlapped { internal: 0, internal_high: 0, offset: 0, offset_high: 0, event: oplock }),
            read_overlapped: UnsafeCell::new(Overlapped { internal: 0, internal_high: 0, offset: 0, offset_high: 0, event: read }),
            events,
            read_buffer: UnsafeCell::new(buffer.into_boxed_slice()),
            read_bytes_returned: UnsafeCell::new(0),
            oplock_input: UnsafeCell::new(OplockRequestInput { structure_version: 1, structure_length: 12, requested_oplock_level: 7, flags: 1 }),
            oplock_output: UnsafeCell::new([0; 24]),
            aborted: AtomicBool::new(false),
            broken: AtomicBool::new(false),
            read_issued: AtomicBool::new(false),
            oplock_issued: AtomicBool::new(false),
            completion_unconfirmed: AtomicBool::new(false),
            reread,
        })
    }

    fn event(&self, index: usize) -> HANDLE {
        self.events[index].as_raw_handle().cast()
    }

    fn file(&self) -> HANDLE {
        self.file.load(Ordering::SeqCst) as HANDLE
    }
}

pub struct GuardedFile {
    shared: Arc<Shared>,
    responder: Option<JoinHandle<()>>,
    buffer_bytes: u64,
}

impl GuardedFile {
    pub fn open(expected: &SetFile, roots: &[String]) -> Result<Self, SkipReason> {
        Self::open_tuned(expected, roots, true)
    }

    /// `handle_hint` 가 false 면 파일 핸들의 I/O 우선순위 힌트를 주지 않습니다 (우선순위 방식 비교 실측용; 서비스는 `open` 을 씁니다).
    pub fn open_tuned(expected: &SetFile, roots: &[String], handle_hint: bool) -> Result<Self, SkipReason> {
        Self::open_with_policy(expected, roots, handle_hint, OPLOCK_LEVEL_READ_WRITE_HANDLE, false, GUARDED_READ_BYTES, false)
    }

    /// 게임 중 R4 용 읽기·핸들 캐시 oplock (RH). 핸들에 낮은 I/O 우선순위 힌트를 설정합니다.
    pub fn open_reread(expected: &SetFile, roots: &[String]) -> Result<Self, SkipReason> {
        if REREAD_UNCONFIRMED_LEAKS.load(Ordering::Acquire) >= REREAD_UNCONFIRMED_LEAK_LIMIT {
            return Err(SkipReason::IoCompletionUnconfirmed);
        }
        Self::open_with_policy(expected, roots, true, OPLOCK_LEVEL_READ_HANDLE, true, REREAD_COPY_BUFFER_BYTES, true)
    }

    fn open_with_policy(expected: &SetFile, roots: &[String], handle_hint: bool, oplock_level: u32, random_access: bool, buffer_bytes: u64, reread: bool) -> Result<Self, SkipReason> {
        // 응답 스레드를 먼저 만듭니다: 열기와 RWH 요청 사이에 스레드 생성 같은 느린 일을 두지 않으려는 것입니다.
        let shared = Arc::new(Shared::new(buffer_bytes, reread)?);
        let thread_shared = Arc::clone(&shared);
        let responder = thread::Builder::new().name("aster-oplock-response".into()).spawn(move || respond_to_break(thread_shared)).map_err(|_| SkipReason::ResponseThreadUnavailable)?;
        // 이 뒤의 모든 실패는 `Drop` 이 같은 중단 경로로 정리합니다.
        let opened = Self { shared, responder: Some(responder), buffer_bytes };

        let path = wide(&expected.path);
        let params = CREATEFILE2_EXTENDED_PARAMETERS {
            dwSize: std::mem::size_of::<CREATEFILE2_EXTENDED_PARAMETERS>() as u32,
            dwFileAttributes: 0,
            dwFileFlags: FILE_FLAG_OVERLAPPED | FILE_FLAG_OPEN_REQUIRING_OPLOCK | if random_access { FILE_FLAG_RANDOM_ACCESS } else { 0 },
            dwSecurityQosFlags: 0,
            lpSecurityAttributes: std::ptr::null_mut(),
            hTemplateFile: std::ptr::null_mut(),
        };
        // SAFETY: path 는 NUL 로 끝나는 UTF-16 이고 params 는 이 호출 동안 살아 있습니다. 읽기 전용, 모든 공유 모드, 겹친 읽기와 oplock 요구.
        let file = unsafe { CreateFile2(path.as_ptr(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, OPEN_EXISTING, &params) };
        if file == INVALID_HANDLE_VALUE {
            // SAFETY: 방금 이 스레드에서 실패한 CreateFile2 의 오류를 바로 읽습니다.
            return Err(open_error(unsafe { GetLastError() } as i32));
        }

        // 열자마자 요청합니다: 이 사이가 다른 프로그램의 공유 없는 열기를 막을 수 있는 유일한 틈입니다 (플래그가 그 열기를 기다리게 함).
        opened.shared.file.store(file as isize, Ordering::SeqCst);
        opened.shared.oplock_issued.store(true, Ordering::SeqCst);
        // SAFETY: 아직 oplock 요청 전이며 입력 구조체는 Shared 안에서 완료까지 살아 있습니다.
        unsafe { (*opened.shared.oplock_input.get()).requested_oplock_level = oplock_level };
        // SAFETY: 입력·출력 버퍼와 OVERLAPPED 는 응답 스레드가 요청의 완료를 확인할 때까지 Shared 안에 살아 있습니다.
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
        // SAFETY: DeviceIoControl 직후 같은 스레드에서 오류 번호를 보존합니다.
        let request_error = if request == 0 { unsafe { GetLastError() as i32 } } else { -1 };
        if request != 0 || request_error != ERROR_IO_PENDING {
            // 요청이 걸려 있지 않으면 취소할 것도 기다릴 것도 없습니다.
            opened.shared.oplock_issued.store(false, Ordering::SeqCst);
            return Err(SkipReason::OplockNotGranted(request_error));
        }

        // 초기 조회 사이마다 깨졌는지 봅니다: 상대가 기다리는 시간을 조회 한 번 이내로 둡니다.
        let mut priority = AlignedHint(IO_PRIORITY_LOW);
        // SAFETY: priority 는 FILE_IO_PRIORITY_HINT_INFO 의 4 바이트 입력 구조체입니다.
        let lowered = !handle_hint || unsafe { SetFileInformationByHandle(file, FILE_IO_PRIORITY_HINT_INFO, std::ptr::from_mut(&mut priority).cast(), 4) != 0 };
        if !lowered {
            // SAFETY: 실패한 SetFileInformationByHandle 직후 오류 번호를 보존합니다.
            return Err(opened.open_failed(SkipReason::Open(unsafe { GetLastError() } as i32)));
        }
        if let Err(reason) = opened.check_not_broken() {
            return Err(opened.open_failed(reason));
        }

        match file_identity_handle(file) {
            Some((file_ref, length, mtime)) if file_ref == expected.file_ref && length == expected.length && mtime == expected.mtime_filetime => {}
            Some(_) => return Err(opened.open_failed(SkipReason::IdentityChanged)),
            None => return Err(opened.open_failed(SkipReason::Open(-1))),
        }
        // 계획 파일이 ChangeTime 을 적었으면 (게임이 실행 중이 아닐 때만 예열하는 파일) 같은 핸들에서 대조합니다: ID·길이·수정 시각이 같은 채 덮어쓴 파일을 걸러 냄.
        if let Some(expected_change) = expected.change_time {
            match file_change_time_handle(file) {
                Some(change) if change == expected_change => {}
                Some(_) => return Err(opened.open_failed(SkipReason::IdentityChanged)),
                None => return Err(opened.open_failed(SkipReason::Open(-1))),
            }
        }
        if let Err(reason) = opened.check_not_broken() {
            return Err(opened.open_failed(reason));
        }

        match final_path_handle(file) {
            Some(path) if final_path_allowed(&path, roots) => {}
            Some(_) => return Err(opened.open_failed(SkipReason::OutsideRoots)),
            None => return Err(opened.open_failed(SkipReason::Open(-1))),
        }
        if let Err(reason) = opened.check_not_broken() {
            return Err(opened.open_failed(reason));
        }

        signal(opened.shared.event(EV_ARMED));
        Ok(opened)
    }

    fn check_not_broken(&self) -> Result<(), SkipReason> {
        if self.break_detected() {
            return Err(SkipReason::OplockBroken);
        }
        Ok(())
    }

    fn open_failed(self, reason: SkipReason) -> SkipReason {
        self.abort_and_wait();
        if self.shared.completion_unconfirmed.load(Ordering::Acquire) {
            SkipReason::IoCompletionUnconfirmed
        } else {
            reason
        }
    }

    pub fn completion_unconfirmed(&self) -> bool {
        self.shared.completion_unconfirmed.load(Ordering::Acquire)
    }

    pub fn close(self) -> bool {
        self.abort_and_wait();
        self.completion_unconfirmed()
    }

    pub fn read_at(&mut self, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck) -> ReadResult {
        self.read_at_with_policy(offset, length, processed_bytes, stop, false)
    }

    /// R4 용 읽기. 대기 중으로 반환되면 즉시 취소하고 완료를 받을 때까지 버퍼를 보존합니다.
    pub fn read_at_reread(&mut self, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck) -> ReadResult {
        self.read_at_with_policy(offset, length, processed_bytes, stop, true)
    }

    fn read_at_with_policy(&mut self, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck, cancel_pending: bool) -> ReadResult {
        // 버퍼 크기를 넘는 요청은 FFI 호출 전에 거부합니다.
        if length == 0 || u64::from(length) > GUARDED_READ_BYTES || u64::from(length) > self.buffer_bytes || offset.checked_add(u64::from(length)).is_none() {
            return ReadResult::Failed { reason: SkipReason::Read(ERROR_INVALID_PARAMETER), observation: None };
        }
        if self.break_detected() {
            self.abort_and_wait();
            return ReadResult::Failed { reason: self.abort_reason(), observation: None };
        }
        if let Some(reason) = stop.should_stop(processed_bytes, u64::from(length)) {
            self.abort_and_wait();
            return ReadResult::Stopped { reason, observation: None };
        }

        let shared = &*self.shared;
        reset(shared.event(EV_READ));
        if self.break_detected() {
            signal(shared.event(EV_READ));
            self.abort_and_wait();
            return ReadResult::Failed { reason: self.abort_reason(), observation: None };
        }

        let overlapped = shared.read_overlapped.get();
        // SAFETY: 이전 읽기는 완료됐고 이번 읽기 전에 OVERLAPPED 를 준비합니다.
        unsafe {
            (*overlapped).internal = 0;
            (*overlapped).internal_high = 0;
            (*overlapped).offset = offset as u32;
            (*overlapped).offset_high = (offset >> 32) as u32;
        }
        // SAFETY: 이전 읽기는 완료됐으므로 버퍼 포인터를 얻어도 겹치는 접근이 없습니다. 길이는 위에서 버퍼 크기 이하로 검증했습니다.
        let buffer_ptr = unsafe { (*shared.read_buffer.get()).as_mut_ptr() };
        let bytes_returned = shared.read_bytes_returned.get();
        // SAFETY: 이전 읽기는 끝났고 이 출력 값은 다음 ReadFile 가 끝날 때까지 재사용하지 않습니다.
        unsafe { *bytes_returned = 0 };
        let (mut ok, mut error, mut status_at_return, mut issue_ms) = (0, 0, STATUS_PENDING, 0.0);
        let mut started = Instant::now();
        let mut issue = || {
            let Ok(_issue_guard) = shared.read_issue.lock() else {
                signal(shared.event(EV_READ));
                return false;
            };
            let abort_requested = unsafe { WaitForSingleObject(shared.event(EV_ABORT), 0) } != WAIT_TIMEOUT;
            if shared.aborted.load(Ordering::SeqCst) || self.break_detected() || abort_requested || shared.file().is_null() {
                signal(shared.event(EV_READ));
                return false;
            }
            shared.read_issued.store(true, Ordering::SeqCst);
            started = Instant::now();
            let file = shared.file();
            // SAFETY: 파일은 겹친 읽기로 열렸고 버퍼·OVERLAPPED·출력 값은 완료될 때까지 살아 있습니다.
            ok = unsafe { ReadFile(file, buffer_ptr.cast(), length, bytes_returned, overlapped.cast()) };
            // SAFETY: ReadFile 의 실패 오류는 같은 스레드에서 다른 API 호출 전에 읽습니다.
            error = if ok == 0 { (unsafe { GetLastError() }) as i32 } else { 0 };
            // SAFETY: ReadFile 가 기록한 OVERLAPPED 상태를 판별용으로 즉시 읽습니다.
            status_at_return = unsafe { std::ptr::read_volatile(std::ptr::addr_of!((*overlapped).internal)) };
            issue_ms = started.elapsed().as_secs_f64() * 1000.0;
            true
        };
        let issued = stop.with_read_issue(u64::from(length), &mut issue);
        if !issued {
            self.abort_and_wait();
            if self.shared.broken.load(Ordering::SeqCst) {
                return ReadResult::Failed { reason: SkipReason::OplockBroken, observation: None };
            }
            let reason = stop.should_stop(processed_bytes, u64::from(length)).unwrap_or(crate::guarded_walk::StopReason::ServiceStopping);
            return ReadResult::Stopped { reason, observation: None };
        }
        let call_failed = ok == 0 && error != ERROR_IO_PENDING;
        if call_failed {
            // 요청이 걸리지 않았으므로 완료를 기다릴 것이 없습니다.
            shared.read_issued.store(false, Ordering::SeqCst);
            signal(shared.event(EV_READ));
        }
        if call_failed {
            return ReadResult::Failed { reason: SkipReason::Read(error), observation: None };
        }

        // 호출 직후 완료돼 있어도 호출이 오래 걸렸으면 디스크 읽기입니다 (읽는 스레드가 밀린 사이에 끝났을 수 있음).
        let pending_at_return = error == ERROR_IO_PENDING || status_at_return == STATUS_PENDING;
        // 캐시에서 완료되는 비동기 읽기는 ReadFile 가 대기 중으로 돌아온 직후에 끝날 수 있습니다.
        // R4 는 반환 당시 판정을 그대로 쓰므로 여기서는 상태만 다시 관측합니다.
        let status_at_check = unsafe { std::ptr::read_volatile(std::ptr::addr_of!((*overlapped).internal)) };
        let completed_at_check = status_at_check != STATUS_PENDING;
        let checked_ms = started.elapsed().as_secs_f64() * 1000.0;
        let cache_hit_max_ms = if shared.reread { REREAD_SYNC_MISS_MS } else { CACHE_HIT_MAX_MS };
        let cache_hit = is_cache_hit(pending_at_return, completed_at_check, issue_ms, checked_ms, cache_hit_max_ms, shared.reread);
        // 판정 보류: 대기 중으로 반환했고 분류 시점에 완료돼 있었지만 적중 기준은 넘은 읽기 (캐시에서 읽었어도 스레드가 밀리면 이 구간에 들 수 있음)
        let undecided = shared.reread && is_undecided(cache_hit, pending_at_return, completed_at_check, checked_ms);
        let mut observation = ReadObservation {
            cache_hit,
            elapsed_ms: checked_ms,
            pending_at_return,
            issue_ms,
            cancel_wait_ms: 0.0,
            undecided,
            recheckable: shared.reread && !cache_hit && !undecided && completed_at_check,
            checked_ms,
        };
        if !cache_hit {
            stop.on_disk_read(u64::from(length)); // 취소 완료를 기다리다 서비스가 끝나도 이 요청은 청구되게 먼저 알립니다.
        }
        let cancel_started = if cancel_pending && pending_at_return && !cache_hit && !completed_at_check {
            let started = Instant::now();
            // SAFETY: 이번 읽기 하나만 그 OVERLAPPED 로 취소하며 완료까지 Shared 의 버퍼를 유지합니다.
            unsafe { CancelIoEx(shared.file(), overlapped.cast()) };
            Some(started)
        } else {
            None
        };
        if ok == 0 || cancel_started.is_some() {
            loop {
                // SAFETY: EV_READ 는 이번 읽기의 OVERLAPPED 에 연결된 수동 초기화 이벤트입니다.
                let waited = unsafe { WaitForSingleObject(shared.event(EV_READ), 50) };
                if waited == WAIT_OBJECT_0 {
                    break;
                }
                observation.elapsed_ms = started.elapsed().as_secs_f64() * 1000.0;
                if waited == WAIT_FAILED {
                    // SAFETY: 실패한 대기 직후 오류 번호를 보존합니다.
                    let error = unsafe { GetLastError() } as i32;
                    self.abort_and_wait();
                    return ReadResult::Failed { reason: SkipReason::Read(error), observation: Some(observation) };
                }
                if cancel_started.as_ref().is_some_and(|cancel_started| cancel_started.elapsed().as_millis() >= u128::from(COMPLETION_WAIT_MS)) {
                    self.abort_and_wait();
                    observation.cancel_wait_ms = cancel_started.map_or(0.0, |started| started.elapsed().as_secs_f64() * 1000.0);
                    let reason = if self.completion_unconfirmed() { SkipReason::IoCompletionUnconfirmed } else { self.abort_reason() };
                    return ReadResult::Failed { reason, observation: Some(observation) };
                }
                if let Some(reason) = stop.should_interrupt(processed_bytes, u64::from(length)) {
                    self.abort_and_wait();
                    return ReadResult::Stopped { reason, observation: Some(observation) };
                }
                if self.break_detected() {
                    self.abort_and_wait();
                    return ReadResult::Failed { reason: self.abort_reason(), observation: Some(observation) };
                }
            }
        }
        shared.read_issued.store(false, Ordering::SeqCst);
        observation.elapsed_ms = started.elapsed().as_secs_f64() * 1000.0;
        observation.cancel_wait_ms = cancel_started.map_or(0.0, |t| t.elapsed().as_secs_f64() * 1000.0);
        if self.break_detected() {
            self.abort_and_wait();
            return ReadResult::Failed { reason: self.abort_reason(), observation: Some(observation) };
        }

        // SAFETY: 읽기가 완료됐으므로 OVERLAPPED 와 출력 값은 다음 요청 전까지 이 스레드만 읽습니다.
        let (status, transferred) = if ok != 0 { (STATUS_SUCCESS, unsafe { *bytes_returned } as usize) } else { unsafe { ((*overlapped).internal, (*overlapped).internal_high) } };
        if status != STATUS_SUCCESS {
            return ReadResult::Failed { reason: SkipReason::Read(status as i32), observation: Some(observation) };
        }
        if transferred != length as usize {
            return ReadResult::Failed { reason: SkipReason::Read(-1), observation: Some(observation) };
        }
        ReadResult::Completed(observation)
    }

    fn abort_reason(&self) -> SkipReason {
        if self.shared.broken.load(Ordering::SeqCst) {
            SkipReason::OplockBroken
        } else {
            SkipReason::Read(-1)
        }
    }

    fn break_detected(&self) -> bool {
        if self.shared.aborted.load(Ordering::SeqCst) {
            return true;
        }

        // SAFETY: EV_OPLOCK 는 이 파일이 살아 있는 동안 소유하는 수동 초기화 이벤트입니다.
        let state = unsafe { WaitForSingleObject(self.shared.event(EV_OPLOCK), 0) };
        state != WAIT_TIMEOUT
    }

    fn abort_and_wait(&self) {
        signal(self.shared.event(EV_ABORT));
        signal(self.shared.event(EV_ARMED));
        self.wait_closed();
    }

    fn wait_closed(&self) {
        // SAFETY: EV_CLOSED 는 응답 스레드가 요청의 완료를 받고 파일 핸들을 닫은 뒤에 신호를 보냅니다.
        unsafe { WaitForSingleObject(self.shared.event(EV_CLOSED), u32::MAX) };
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

/// 열 때부터 `armed` 까지는 초기 조회가 끝나기를, 그 뒤로는 깨짐 통지나 중단 요청을 기다립니다. 로그·잠금·디스크 읽기를 하지 않습니다.
fn respond_to_break(shared: Arc<Shared>) {
    // 충돌하는 열기가 기다리는 시간을 줄이려고 이 응답 스레드만 우선순위를 높입니다 (자기 스레드이며 다른 프로세스는 건드리지 않음). 실패해도 동작은 같습니다.
    // SAFETY: 현재 스레드의 의사 핸들에 우선순위를 설정하는 호출입니다.
    unsafe { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL) };
    let first = [shared.event(EV_OPLOCK), shared.event(EV_ARMED), shared.event(EV_ABORT)];
    // 초기 파일 조회 중에도 oplock 깨짐·중단을 바로 처리합니다.
    let armed = unsafe { WaitForMultipleObjects(3, first.as_ptr(), 0, u32::MAX) };
    if armed == WAIT_OBJECT_0 {
        finish_abort(&shared, true);
        return;
    }
    if armed == WAIT_OBJECT_0 + 2 {
        finish_abort(&shared, false);
        return;
    }
    if armed != WAIT_OBJECT_0 + 1 {
        finish_abort(&shared, false);
        return;
    }

    let watched = [shared.event(EV_OPLOCK), shared.event(EV_ABORT)];
    // SAFETY: oplock 과 중단 이벤트 두 개는 Shared 가 살아 있는 동안 유효합니다.
    let event = unsafe { WaitForMultipleObjects(2, watched.as_ptr(), 0, u32::MAX) };
    finish_abort(&shared, event == WAIT_OBJECT_0);
}

/// 중단 경로 하나: 읽기가 걸렸으면 `CancelIoEx` 하고 핸들을 즉시 닫습니다. 완료 확인은 핸들 닫기 뒤 제한 시간 안에서만 합니다.
fn finish_abort(shared: &Arc<Shared>, broken: bool) {
    let (file, read_issued, oplock_issued) = {
        let _issue_guard = shared.read_issue.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        shared.aborted.store(true, Ordering::SeqCst);
        if broken {
            shared.broken.store(true, Ordering::SeqCst);
        }
        let file = shared.file.swap(0, Ordering::SeqCst) as HANDLE;
        let read_issued = shared.read_issued.load(Ordering::SeqCst);
        let oplock_issued = shared.oplock_issued.load(Ordering::SeqCst);
        if !file.is_null() {
            if read_issued {
                // SAFETY: 걸려 있는 읽기 하나만 그 OVERLAPPED 로 취소하며 버퍼와 OVERLAPPED 는 계속 살아 있습니다.
                unsafe { CancelIoEx(file, shared.read_overlapped.get().cast()) };
            }
            // oplock 해제와 상대 프로세스 열기를 완료 대기보다 먼저 풉니다.
            unsafe { CloseHandle(file) };
        }
        (file, read_issued, oplock_issued)
    };
    if !file.is_null() {
        let read_done = !read_issued || wait_completion(shared.event(EV_READ));
        let oplock_done = !oplock_issued || wait_completion(shared.event(EV_OPLOCK));
        if !read_done || !oplock_done {
            // 완료를 확인하지 못했으므로 버퍼와 이벤트를 놓지 않습니다 (Shared 를 영영 남김).
            shared.completion_unconfirmed.store(true, Ordering::Release);
            if shared.reread {
                REREAD_UNCONFIRMED_LEAKS.fetch_add(1, Ordering::AcqRel);
            }
            std::mem::forget(Arc::clone(shared));
        }
    }
    signal(shared.event(EV_CLOSED));
}

fn wait_completion(event: HANDLE) -> bool {
    // SAFETY: event 는 Shared 가 보유한 수동 초기화 이벤트입니다.
    unsafe { WaitForSingleObject(event, COMPLETION_WAIT_MS) == WAIT_OBJECT_0 }
}

fn create_events() -> Result<[OwnedHandle; EVENTS], SkipReason> {
    let mut events = Vec::with_capacity(EVENTS);
    // 읽기 완료 이벤트는 걸린 요청이 없는 처음에는 신호 상태입니다.
    for initial in [false, false, false, true, false] {
        // SAFETY: 이벤트는 현재 프로세스 전용이고 수동 초기화 상태를 명시합니다.
        let event = unsafe { CreateEventW(std::ptr::null(), 1, i32::from(initial), std::ptr::null()) };
        if event.is_null() {
            // SAFETY: 방금 실패한 CreateEventW 의 오류를 바로 읽습니다.
            return Err(SkipReason::Open(unsafe { GetLastError() } as i32));
        }
        // SAFETY: CreateEventW 가 반환한 새 핸들의 소유권을 OwnedHandle 로 넘깁니다.
        events.push(unsafe { OwnedHandle::from_raw_handle(event.cast()) });
    }
    events.try_into().map_err(|_| SkipReason::Open(-1))
}

fn open_error(error: i32) -> SkipReason {
    match error {
        32 | 33 => SkipReason::SharingViolation,
        _ => SkipReason::Open(error),
    }
}

fn signal(event: HANDLE) {
    // SAFETY: event 는 Shared 가 보유한 유효한 이벤트 핸들입니다.
    unsafe { SetEvent(event) };
}

fn reset(event: HANDLE) {
    // SAFETY: event 는 Shared 가 보유한 유효한 수동 초기화 이벤트 핸들입니다.
    unsafe { ResetEvent(event) };
}

pub struct GuardedReader<'a> {
    set: &'a SetData,
    roots: Vec<String>,
    handle_hint: bool,
}

impl<'a> GuardedReader<'a> {
    pub fn new(set: &'a SetData, roots: Vec<String>) -> Self {
        Self { set, roots, handle_hint: true }
    }

    /// 파일 핸들의 우선순위 힌트를 주지 않는 읽기 (우선순위 방식 비교 실측용).
    pub fn without_handle_hint(mut self) -> Self {
        self.handle_hint = false;
        self
    }
}

impl GuardedReadBackend for GuardedReader<'_> {
    type Session = GuardedFile;

    fn open(&mut self, file: usize) -> Result<Self::Session, SkipReason> {
        GuardedFile::open_tuned(&self.set.files[file], &self.roots, self.handle_hint)
    }

    fn read_at(&mut self, session: &mut Self::Session, offset: u64, length: u32, processed_bytes: u64, stop: &mut dyn StopCheck) -> ReadResult {
        session.read_at(offset, length, processed_bytes, stop)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::guarded_walk::StopReason;
    use crate::plan::{normalize_path, Range, SetSource};
    use std::fs::{self, OpenOptions};
    use std::io::Write;
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::IntoRawHandle;
    use std::path::PathBuf;
    use std::sync::mpsc::channel;
    use std::time::Duration;

    const ERROR_OPLOCK_NOT_GRANTED: i32 = 300;
    /// 테스트가 교착으로 멈추지 않게 모든 기다림에 거는 상한.
    const TEST_TIMEOUT: Duration = Duration::from_secs(20);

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
        SetFile { path: path.to_string_lossy().into_owned(), file_ref, length, mtime_filetime, in_roots: true, hold: true, change_time: None }
    }

    fn set(file: SetFile, length: u64) -> SetData {
        SetData {
            source: SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: length,
            bytes: length,
            files: vec![file],
            ranges: vec![Range { file: 0, offset: 0, length, grade: 0 }],
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        }
    }

    fn write_file(path: &std::path::Path, length: usize) {
        let mut file = fs::File::create(path).unwrap();
        file.write_all(&vec![0x5a; length]).unwrap();
    }

    /// 임시 폴더의 볼륨이 RWH 를 주는지: 못 주면 이 테스트들은 건너뜁니다 (CI 의 볼륨이 달라도 멈추지 않게).
    fn volume_grants_rwh(dir: &TempDir) -> bool {
        let path = dir.0.join("probe.bin");
        write_file(&path, 4096);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        GuardedFile::open(&expected(&path), &roots).is_ok()
    }

    /// 임시 폴더의 볼륨이 R4 에 필요한 RH 를 주는지.
    fn volume_grants_rh(dir: &TempDir) -> bool {
        let path = dir.0.join("probe-rh.bin");
        write_file(&path, 4096);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        GuardedFile::open_reread(&expected(&path), &roots).is_ok()
    }

    fn exclusive_open_within_limit(path: PathBuf) -> std::io::Result<std::fs::File> {
        let (tx, rx) = channel();
        thread::spawn(move || {
            let _ = tx.send(OpenOptions::new().read(true).share_mode(0).open(path));
        });
        rx.recv_timeout(TEST_TIMEOUT).expect("the exclusive open must not wait forever")
    }

    #[test]
    fn a_guarded_read_reaches_the_end_of_the_file() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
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
    fn a_recently_written_temp_file_is_counted_as_a_cache_hit_when_the_volume_grants_rwh() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("cached.bin");
        write_file(&path, GUARDED_READ_BYTES as usize);
        let _ = fs::read(&path).unwrap(); // 파일을 최근 읽은 쪽으로 유지합니다.
        let expected = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let mut guarded = GuardedFile::open(&expected, &roots).unwrap();
        let ReadResult::Completed(observation) = guarded.read_at(0, GUARDED_READ_BYTES as u32, 0, &mut Never) else { panic!("guarded read should complete") };
        assert!(observation.cache_hit, "a resident file read should count as a cache hit: {observation:?}");
    }

    #[test]
    fn a_change_time_that_differs_from_the_one_in_the_plan_skips_the_file_while_a_matching_or_absent_one_opens_it() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("changed.bin");
        write_file(&path, 4096);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let file = std::fs::File::open(&path).unwrap();
        let current = file_change_time_handle(std::os::windows::io::AsRawHandle::as_raw_handle(&file) as HANDLE).expect("change time");
        drop(file);
        assert!(GuardedFile::open(&SetFile { change_time: Some(current), ..expected(&path) }, &roots).is_ok());
        assert!(matches!(GuardedFile::open(&SetFile { change_time: Some(current + 1), ..expected(&path) }, &roots), Err(SkipReason::IdentityChanged)));
        assert!(GuardedFile::open(&expected(&path), &roots).is_ok(), "ChangeTime 을 적지 않은 항목은 ID·길이·수정 시각만 봄");
    }

    #[test]
    fn an_exclusive_open_breaks_the_oplock_and_succeeds_after_the_read_handle_closes() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("sample.bin");
        write_file(&path, 128 * 1024);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open(&file, &roots).unwrap();
        let started = Instant::now();
        let exclusive = exclusive_open_within_limit(path.clone()).unwrap();
        assert!(started.elapsed() < Duration::from_millis(1000), "RWH break handling took {:?}", started.elapsed());
        assert!(guarded.shared.broken.load(Ordering::SeqCst));
        drop(exclusive);
        drop(guarded);
    }

    /// 게임이 실행 중이 아닐 때만 예열하는 파일을 예열하는 중에 다른 프로그램이 쓰기 접근·공유 없음으로 그 파일을 여는 경우: 그 열기가 실패하지 않고 끝나는지와 걸린 시간을 잽니다.
    /// 상한은 느슨하게 둠 (읽기 호출 하나가 도는 동안 응답 쪽이 같은 잠금을 기다리면 열기가 그 호출이 끝날 때까지 늦어질 수 있음: 이슈 #486, 이 테스트는 그 한계의 크기를 보여 줌).
    #[test]
    fn an_exclusive_write_open_during_a_lift_of_an_idle_only_file_succeeds_and_its_wait_is_measured() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("idle-only.bin");
        let length = 64 * 1024 * 1024;
        write_file(&path, length);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let set = set(expected(&path), length as u64);
        let (started_tx, started_rx) = channel();
        let lifting = {
            let (set, roots) = (set.clone(), roots.clone());
            thread::spawn(move || {
                let mut reader = GuardedReader::new(&set, roots);
                let _ = started_tx.send(());
                crate::guarded_walk::lift(&mut reader, &set, u64::MAX, &mut Never)
            })
        };
        started_rx.recv_timeout(TEST_TIMEOUT).expect("the lift thread must start");
        thread::sleep(Duration::from_millis(5));
        let started = Instant::now();
        let (tx, rx) = channel();
        let target = path.clone();
        thread::spawn(move || {
            let _ = tx.send(OpenOptions::new().read(true).write(true).share_mode(0).open(target));
        });
        let opened = rx.recv_timeout(TEST_TIMEOUT).expect("the exclusive write open must not wait forever");
        let waited = started.elapsed();
        eprintln!("exclusive write open during an idle-only lift waited {waited:?}");
        assert!(opened.is_ok(), "the open must not fail: {:?}", opened.as_ref().err());
        assert!(waited < Duration::from_secs(5), "waited {waited:?}");
        drop(opened);
        let report = lifting.join().unwrap();
        assert!(matches!(report.stop, StopReason::Completed | StopReason::BudgetExhausted) || report.skipped.len() <= 1, "{:?}", report.stop);
    }

    #[test]
    fn a_file_already_opened_by_another_handle_is_not_read() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("sample.bin");
        write_file(&path, 128 * 1024);
        let already_open = OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE).open(&path).unwrap();
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        assert!(matches!(GuardedFile::open(&file, &roots), Err(SkipReason::OplockNotGranted(ERROR_OPLOCK_NOT_GRANTED))));
        drop(already_open);
    }

    #[test]
    fn r4_rh_oplock_is_granted_while_another_shared_read_handle_is_open() {
        let dir = TempDir::new();
        if !volume_grants_rh(&dir) {
            return;
        }
        let path = dir.0.join("sample-rh.bin");
        write_file(&path, 128 * 1024);
        let already_open = OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE).open(&path).unwrap();
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open_reread(&expected(&path), &roots).expect("RH should coexist with an existing read handle");
        drop(guarded);
        drop(already_open);
    }

    #[test]
    fn r4_rh_break_closes_the_read_handle_before_a_no_share_open_finishes() {
        let dir = TempDir::new();
        if !volume_grants_rh(&dir) {
            return;
        }
        let path = dir.0.join("sample-rh-break.bin");
        write_file(&path, 128 * 1024);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open_reread(&expected(&path), &roots).unwrap();
        let started = Instant::now();
        let exclusive = exclusive_open_within_limit(path).expect("the no-share open should succeed after the RH break");
        assert!(started.elapsed() < Duration::from_millis(1000), "break handling took {:?}", started.elapsed());
        assert!(guarded.shared.broken.load(Ordering::SeqCst));
        drop(exclusive);
        drop(guarded);
    }

    #[test]
    fn r4_break_during_initial_validation_closes_the_handle_before_armed() {
        let dir = TempDir::new();
        let path = dir.0.join("initial-break.bin");
        write_file(&path, 4096);
        let raw = OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE).open(&path).unwrap().into_raw_handle();
        let shared = Arc::new(Shared::new(REREAD_COPY_BUFFER_BYTES, true).unwrap());
        shared.file.store(raw as isize, Ordering::SeqCst);
        let responder_shared = Arc::clone(&shared);
        let responder = thread::spawn(move || respond_to_break(responder_shared));

        signal(shared.event(EV_OPLOCK));
        assert_eq!(unsafe { WaitForSingleObject(shared.event(EV_CLOSED), 200) }, WAIT_OBJECT_0);
        drop(exclusive_open_within_limit(path).expect("the initial-query break must release the handle"));
        responder.join().unwrap();
    }

    #[test]
    fn r4_break_closes_a_read_handle_before_completion_confirmation() {
        let dir = TempDir::new();
        let path = dir.0.join("pending-read-break.bin");
        write_file(&path, 4096);
        let raw = OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE).open(&path).unwrap().into_raw_handle();
        let shared = Arc::new(Shared::new(REREAD_COPY_BUFFER_BYTES, true).unwrap());
        shared.file.store(raw as isize, Ordering::SeqCst);
        shared.read_issued.store(true, Ordering::SeqCst);
        reset(shared.event(EV_READ));
        let responder_shared = Arc::clone(&shared);
        let responder = thread::spawn(move || respond_to_break(responder_shared));

        let started = Instant::now();
        signal(shared.event(EV_OPLOCK));
        // 이 테스트의 핸들에는 실제 oplock 이 없어 공유 없는 열기가 기다려 주지 않으므로, 응답 스레드가 닫을 때까지 짧게 다시 시도합니다.
        let exclusive = loop {
            match exclusive_open_within_limit(path.clone()) {
                Ok(file) => break file,
                Err(error) if error.raw_os_error() == Some(32) && started.elapsed() < Duration::from_millis(1000) => thread::yield_now(),
                Err(error) => panic!("the read handle must close before completion is confirmed: {error}"),
            }
        };
        assert!(started.elapsed() < Duration::from_millis(1000), "handle close waited for completion: {:?}", started.elapsed());
        signal(shared.event(EV_READ)); // 취소 완료가 뒤늦게 도착한 경우를 흉내 냅니다.
        drop(exclusive);
        responder.join().unwrap();
        assert!(!shared.completion_unconfirmed.load(Ordering::Acquire));
    }

    #[test]
    fn r4_read_in_progress_and_a_no_share_open_finish_without_waiting_for_each_other() {
        let dir = TempDir::new();
        if !volume_grants_rh(&dir) {
            return;
        }
        let path = dir.0.join("r4-read-break.bin");
        write_file(&path, 8 * 1024 * 1024);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open_reread(&expected(&path), &roots).unwrap();
        let shared = Arc::clone(&guarded.shared);
        let (started_tx, started_rx) = channel();
        let reader = thread::spawn(move || {
            let mut guarded = guarded;
            started_tx.send(()).unwrap();
            let result = guarded.read_at_reread(0, REREAD_COPY_BUFFER_BYTES as u32, 0, &mut Never);
            (result, guarded.close())
        });
        started_rx.recv_timeout(TEST_TIMEOUT).expect("the read thread should start");
        let issue_deadline = Instant::now() + Duration::from_millis(200);
        while !shared.read_issued.load(Ordering::SeqCst) && Instant::now() < issue_deadline {
            thread::yield_now();
        }

        let started = Instant::now();
        let exclusive = exclusive_open_within_limit(path).expect("the no-share open must finish while R4 is reading");
        assert!(started.elapsed() < Duration::from_millis(1000), "R4 read break took {:?}", started.elapsed());
        drop(exclusive);
        let (_read, unconfirmed) = reader.join().expect("the read worker should finish");
        assert!(!unconfirmed, "the read completion should be confirmed on the test volume");
    }

    #[test]
    fn abort_closes_the_file_handle() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("sample.bin");
        write_file(&path, 128 * 1024);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let guarded = GuardedFile::open(&file, &roots).unwrap();
        guarded.abort_and_wait();
        drop(guarded);
        drop(exclusive_open_within_limit(path).unwrap());
    }

    #[test]
    fn a_read_longer_than_the_buffer_is_rejected_before_the_call() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("sample.bin");
        write_file(&path, 2 * GUARDED_READ_BYTES as usize);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let mut guarded = GuardedFile::open(&file, &roots).unwrap();
        for length in [0u32, GUARDED_READ_BYTES as u32 + 1, u32::MAX] {
            assert!(matches!(guarded.read_at(0, length, 0, &mut Never), ReadResult::Failed { reason: SkipReason::Read(ERROR_INVALID_PARAMETER), observation: None }));
        }
        assert!(matches!(guarded.read_at(0, GUARDED_READ_BYTES as u32, 0, &mut Never), ReadResult::Completed(_)));
    }

    /// 읽는 도중(발행 직전·대기 중·완료 직후가 섞이게 지연을 바꿔 가며) 다른 프로세스 쪽의 공유 없는 열기가 늘 성공하고, 읽는 쪽은 교착 없이 끝나며, 그 뒤 핸들이 남지 않습니다.
    #[test]
    fn an_exclusive_open_at_any_moment_of_a_read_succeeds_and_the_reader_finishes() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("sample.bin");
        let length = 4 * 1024 * 1024;
        write_file(&path, length);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        for round in 0..60u64 {
            let mut guarded = GuardedFile::open(&file, &roots).unwrap();
            let reader = thread::spawn(move || {
                let mut offset = 0u64;
                let mut outcome = "completed";
                while offset < length as u64 {
                    match guarded.read_at(offset, GUARDED_READ_BYTES as u32, offset, &mut Never) {
                        ReadResult::Completed(_) => offset += GUARDED_READ_BYTES,
                        ReadResult::Failed { reason: SkipReason::OplockBroken, .. } => {
                            outcome = "broken";
                            break;
                        }
                        other => panic!("unexpected {other:?}"),
                    }
                }
                drop(guarded);
                outcome
            });
            thread::sleep(Duration::from_micros(round * 150));
            let exclusive = exclusive_open_within_limit(path.clone()).expect("exclusive open");
            drop(exclusive);
            let (done_tx, done_rx) = channel();
            thread::spawn(move || {
                let _ = done_tx.send(reader.join());
            });
            let outcome = done_rx.recv_timeout(TEST_TIMEOUT).expect("the reader must finish").unwrap();
            assert!(outcome == "completed" || outcome == "broken");
        }
        drop(exclusive_open_within_limit(path).unwrap());
    }

    /// 끝까지 읽고 그냥 닫는 경우에도 걸려 있던 oplock 요청의 완료를 받은 뒤에 정리되고, 곧바로 다른 프로세스의 열기가 성공합니다.
    #[test]
    fn closing_after_a_full_read_waits_for_the_oplock_request_to_complete() {
        let dir = TempDir::new();
        if !volume_grants_rwh(&dir) {
            return;
        }
        let path = dir.0.join("sample.bin");
        write_file(&path, 256 * 1024);
        let file = expected(&path);
        let roots = vec![normalize_path(&dir.0.to_string_lossy())];
        let set = set(file, 256 * 1024);
        for _ in 0..50 {
            let mut reader = GuardedReader::new(&set, roots.clone());
            let report = crate::guarded_walk::lift(&mut reader, &set, u64::MAX, &mut Never);
            assert_eq!(report.stop, StopReason::Completed);
            drop(exclusive_open_within_limit(path.clone()).unwrap());
        }
    }
}
