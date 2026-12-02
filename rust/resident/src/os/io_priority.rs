//! 읽는 스레드의 I/O 우선순위: 자기 스레드만 낮춥니다 (`NtSetInformationThread`, ThreadIoPriority).
//! 스레드 백그라운드 모드는 페이지 우선순위까지 낮추므로 쓰지 않습니다 (설계 2.2). 설정에 실패하면 읽지 않습니다 (5.6).

use super::ntdll::{NtQueryInformationThread, NtSetInformationThread, THREAD_IO_PRIORITY};
use windows_sys::Win32::System::Threading::GetCurrentThread;

/// IO_PRIORITY_HINT 값 그대로.
const VERY_LOW: u32 = 0;
const NORMAL: u32 = 2;

fn set(value: u32) -> bool {
    // SAFETY: 의사 스레드 핸들(자기 스레드)과 4 바이트 값을 넘김.
    unsafe { NtSetInformationThread(GetCurrentThread(), THREAD_IO_PRIORITY, std::ptr::from_ref(&value).cast(), 4) >= 0 }
}

fn get() -> Option<u32> {
    let mut value = 0u32;
    // SAFETY: 의사 스레드 핸들과 4 바이트 출력 버퍼.
    (unsafe { NtQueryInformationThread(GetCurrentThread(), THREAD_IO_PRIORITY, std::ptr::from_mut(&mut value).cast(), 4, std::ptr::null_mut()) } >= 0).then_some(value)
}

/// 살아 있는 동안 이 스레드의 읽기가 낮은 I/O 우선순위로 나갑니다.
pub struct LowIoPriority(());

impl LowIoPriority {
    /// 낮추고 실제로 낮아졌는지 되읽어 확인합니다. 실패하면 None: 호출한 쪽은 읽지 않습니다.
    pub fn enter() -> Option<LowIoPriority> {
        (set(VERY_LOW) && get() == Some(VERY_LOW)).then_some(LowIoPriority(()))
    }
}

impl Drop for LowIoPriority {
    fn drop(&mut self) {
        let _ = set(NORMAL);
    }
}
