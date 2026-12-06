//! 메모리 값 읽기: 가용 물리 메모리·커밋 여유, 시스템의 메모리 부족 알림, 페이지 파일 쓰기 누계.
//! 모두 프로세스를 열지 않는 시스템 통계입니다.

use super::ntdll::{NtQuerySystemInformation, SYSTEM_PERFORMANCE_INFORMATION};
use crate::constants::{MIB, REREAD_PRIORITY_FIRST, REREAD_PRIORITY_LAST};
use crate::reread_rules::StandbySample;
use std::mem::{size_of, zeroed};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use windows_sys::Win32::System::Memory::{CreateMemoryResourceNotification, LowMemoryResourceNotification, QueryMemoryResourceNotification};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};

const PAGE: u64 = 4096;
// SYSTEM_PERFORMANCE_INFORMATION.DirtyPagesWriteCount: 수정된 페이지를 페이지 파일에 쓴 쪽 수 (SystemPageReads.cs 와 같음)
const PAGEFILE_WRITE_COUNT: usize = 96;
const SYSTEM_MEMORY_LIST_INFORMATION: i32 = 80;
const MEMORY_LIST_VALUE_COUNT: usize = 22;
const PAGE_COUNT_BY_PRIORITY: usize = 5;
const REPURPOSED_BY_PRIORITY: usize = 13;

/// 가용 물리 메모리와 커밋 여유 (MiB).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct MemoryStatus {
    pub available_mib: u64,
    /// 커밋 한도 − 커밋 사용 (`ullAvailPageFile`).
    pub commit_headroom_mib: u64,
}

/// 한 번의 호출로 가용 물리 메모리와 커밋 여유를 잽니다. 조회 실패는 None.
pub fn memory_status() -> Option<MemoryStatus> {
    // SAFETY: MEMORYSTATUSEX 는 0 으로 채워도 유효하고 dwLength 를 채워 부름.
    let mut status: MEMORYSTATUSEX = unsafe { zeroed() };
    status.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
    // SAFETY: status 는 위에서 만든 올바른 크기의 구조체.
    (unsafe { GlobalMemoryStatusEx(&mut status) } != 0).then_some(MemoryStatus { available_mib: status.ullAvailPhys / MIB, commit_headroom_mib: status.ullAvailPageFile / MIB })
}

/// 가용 물리 메모리 MiB. 조회 실패는 None.
pub fn available_mib() -> Option<u64> {
    memory_status().map(|s| s.available_mib)
}

/// 시스템의 메모리 부족 알림 (`CreateMemoryResourceNotification(LowMemoryResourceNotification)`): 시스템이 정한 기준 아래로 가용 메모리가 내려가면 켜집니다.
/// 매핑을 유지하는 동안에만 만들어 두고 유휴 상태일 때는 만들지 않습니다.
pub struct LowMemoryNotice(OwnedHandle);

impl LowMemoryNotice {
    /// 만들지 못하면 None.
    pub fn create() -> Option<LowMemoryNotice> {
        // SAFETY: 알림 종류만 넘기는 호출이고, 실패는 null 로 옴.
        let handle = unsafe { CreateMemoryResourceNotification(LowMemoryResourceNotification) };
        // SAFETY: 방금 만든, 아직 아무도 갖지 않은 핸들 (null 은 걸러 냄).
        (!handle.is_null()).then(|| LowMemoryNotice(unsafe { OwnedHandle::from_raw_handle(handle) }))
    }

    /// 지금 부족 상태인가. 조회에 실패하면 None (정상 `Some(false)` 와 구별해, 부르는 쪽이 모름으로 다룸).
    pub fn is_low(&self) -> Option<bool> {
        let mut state = 0;
        // SAFETY: 핸들은 살아 있는 알림 핸들이고 state 는 유효한 출력 값.
        let ok = unsafe { QueryMemoryResourceNotification(self.0.as_raw_handle(), &mut state) } != 0;
        ok.then_some(state != 0)
    }
}
/// 시스템이 지금까지 페이지 파일에 쓴 바이트 (매핑을 유지하는 동안의 증가분을 기록하는 데 씀).
pub fn pagefile_written_bytes() -> Option<u64> {
    let mut buf = [0u8; 512];
    // SAFETY: 버퍼 길이를 바이트로 정확히 넘김.
    let status = unsafe { NtQuerySystemInformation(SYSTEM_PERFORMANCE_INFORMATION, buf.as_mut_ptr().cast(), buf.len() as u32, std::ptr::null_mut()) };
    (status >= 0).then(|| u64::from(u32::from_le_bytes(buf[PAGEFILE_WRITE_COUNT..PAGEFILE_WRITE_COUNT + 4].try_into().unwrap_or([0; 4]))) * PAGE)
}

/// 우선순위 0~7 대기 페이지와 재사용 누계의 합 (C# `MemoryListInfo` 와 같은 22 SIZE_T 해석).
/// 조회 실패는 None 이며, 새 권한을 켜거나 다른 프로세스를 열지 않습니다.
pub fn standby_sample(at_ms: u64) -> Option<StandbySample> {
    let mut values = [0usize; MEMORY_LIST_VALUE_COUNT];
    // SAFETY: 클래스 80 은 22 SIZE_T 를 채우며 버퍼는 정확히 그 크기입니다.
    let status = unsafe { NtQuerySystemInformation(SYSTEM_MEMORY_LIST_INFORMATION, values.as_mut_ptr().cast(), std::mem::size_of_val(&values) as u32, std::ptr::null_mut()) };
    if status < 0 {
        return None;
    }
    Some(StandbySample { at_ms, standby_pages: sum_priority_pages(&values, PAGE_COUNT_BY_PRIORITY)?, repurposed_pages: sum_priority_pages(&values, REPURPOSED_BY_PRIORITY)? })
}

fn sum_priority_pages(values: &[usize], start: usize) -> Option<u64> {
    let end = start.checked_add(REREAD_PRIORITY_LAST + 1)?;
    let counts = values.get(start + REREAD_PRIORITY_FIRST..end)?;
    counts.iter().try_fold(0u64, |total, pages| total.checked_add(*pages as u64))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn priority_lists_sum_priorities_zero_through_seven_and_reject_short_results() {
        let mut values = [0usize; MEMORY_LIST_VALUE_COUNT];
        for priority in 0..8 {
            values[PAGE_COUNT_BY_PRIORITY + priority] = priority + 1;
            values[REPURPOSED_BY_PRIORITY + priority] = (priority + 1) * 2;
        }
        assert_eq!(sum_priority_pages(&values, PAGE_COUNT_BY_PRIORITY), Some(36));
        assert_eq!(sum_priority_pages(&values, REPURPOSED_BY_PRIORITY), Some(72));
        assert_eq!(sum_priority_pages(&values[..20], REPURPOSED_BY_PRIORITY), None);
    }

    #[test]
    fn the_status_reports_available_memory_and_commit_headroom_and_the_notice_can_be_queried() {
        let s = memory_status().expect("memory status");
        assert!(s.available_mib > 0 && s.commit_headroom_mib > 0);
        assert!(available_mib().is_some());
        let notice = LowMemoryNotice::create().expect("notification");
        assert!(notice.is_low().is_some()); // 이 PC 의 상태에 따라 값이 달라 값은 보지 않음: 조회가 성공하는지만 봄
    }
}
