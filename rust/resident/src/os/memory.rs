//! 메모리 값 읽기: 가용 물리 메모리와 페이지 파일 쓰기 누계.
//! 모두 프로세스를 열지 않는 시스템 통계입니다.

use super::ntdll::{NtQuerySystemInformation, SYSTEM_PERFORMANCE_INFORMATION};
use crate::constants::MIB;
use std::mem::{size_of, zeroed};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};

const PAGE: u64 = 4096;
// SYSTEM_PERFORMANCE_INFORMATION.DirtyPagesWriteCount: 수정된 페이지를 페이지 파일에 쓴 쪽 수 (SystemPageReads.cs 와 같음)
const PAGEFILE_WRITE_COUNT: usize = 96;

/// 가용 물리 메모리 MiB. 조회 실패는 None.
pub fn available_mib() -> Option<u64> {
    // SAFETY: MEMORYSTATUSEX 는 0 으로 채워도 유효하고 dwLength 를 채워 부름.
    let mut status: MEMORYSTATUSEX = unsafe { zeroed() };
    status.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
    // SAFETY: status 는 위에서 만든 올바른 크기의 구조체.
    (unsafe { GlobalMemoryStatusEx(&mut status) } != 0).then_some(status.ullAvailPhys / MIB)
}
/// 시스템이 지금까지 페이지 파일에 쓴 바이트 (쥐는 동안의 증가분을 기록하는 데 씀).
pub fn pagefile_written_bytes() -> Option<u64> {
    let mut buf = [0u8; 512];
    // SAFETY: 버퍼 길이를 바이트로 정확히 넘김.
    let status = unsafe { NtQuerySystemInformation(SYSTEM_PERFORMANCE_INFORMATION, buf.as_mut_ptr().cast(), buf.len() as u32, std::ptr::null_mut()) };
    (status >= 0).then(|| u64::from(u32::from_le_bytes(buf[PAGEFILE_WRITE_COUNT..PAGEFILE_WRITE_COUNT + 4].try_into().unwrap_or([0; 4]))) * PAGE)
}
