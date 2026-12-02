//! 메모리 값 읽기: 가용 물리 메모리, 메모리 목록 누계(`SystemMemoryListInformation`), 페이지 파일 쓰기 누계, 자기 작업 집합.
//! 모두 프로세스를 열지 않는 시스템 통계입니다.

use super::ntdll::{NtQuerySystemInformation, SYSTEM_MEMORY_LIST_INFORMATION, SYSTEM_PERFORMANCE_INFORMATION};
use super::{wide, CURRENT_PROCESS};
use crate::constants::MIB;
use crate::refresh_rules::MemoryLists;
use std::mem::{size_of, zeroed};
use std::sync::OnceLock;
use windows_sys::Win32::Foundation::{GetLastError, HANDLE, LUID};
use windows_sys::Win32::Security::{AdjustTokenPrivileges, LookupPrivilegeValueW, LUID_AND_ATTRIBUTES, SE_PRIVILEGE_ENABLED, TOKEN_ADJUST_PRIVILEGES, TOKEN_PRIVILEGES, TOKEN_QUERY};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
use windows_sys::Win32::System::Threading::OpenProcessToken;

const PAGE: u64 = 4096;
// SystemMemoryListInformation 의 SIZE_T 배열 칸 (MemoryListInfo.cs 와 같음)
const LIST_COUNT: usize = 22;
const BY_PRIORITY: usize = 5;
const REPURPOSED: usize = 13;
// SYSTEM_PERFORMANCE_INFORMATION.DirtyPagesWriteCount: 수정된 페이지를 페이지 파일에 쓴 쪽 수 (SystemPageReads.cs 와 같음)
const PAGEFILE_WRITE_COUNT: usize = 96;

/// 가용 물리 메모리(여유 + 대기 목록 포함) MiB. 조회 실패는 None.
pub fn available_mib() -> Option<u64> {
    // SAFETY: MEMORYSTATUSEX 는 0 으로 채워도 유효하고 dwLength 를 채워 부름.
    let mut status: MEMORYSTATUSEX = unsafe { zeroed() };
    status.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
    // SAFETY: status 는 위에서 만든 올바른 크기의 구조체.
    (unsafe { GlobalMemoryStatusEx(&mut status) } != 0).then_some(status.ullAvailPhys / MIB)
}

/// 우선순위 5~7 대기 목록의 재사용 누계와 크기. 권한(SeProfileSingleProcessPrivilege)을 처음 한 번 켭니다.
pub fn memory_lists() -> Option<MemoryLists> {
    static PRIVILEGE: OnceLock<bool> = OnceLock::new();
    let _ = PRIVILEGE.get_or_init(|| enable_privilege("SeProfileSingleProcessPrivilege")); // 못 켜도 이미 켜져 있을 수 있어 조회는 시도
    let mut v = [0usize; LIST_COUNT];
    // SAFETY: 버퍼 길이를 바이트로 정확히 넘김.
    let status = unsafe { NtQuerySystemInformation(SYSTEM_MEMORY_LIST_INFORMATION, v.as_mut_ptr().cast(), (LIST_COUNT * size_of::<usize>()) as u32, std::ptr::null_mut()) };
    if status < 0 {
        return None;
    }

    let standby: u64 = (5..8).map(|p| v[BY_PRIORITY + p] as u64).sum();
    let repurposed: u64 = (5..8).map(|p| v[REPURPOSED + p] as u64).sum();
    Some(MemoryLists { repurposed_bytes: repurposed * PAGE, cache_standby_bytes: standby * PAGE })
}

/// 시스템이 지금까지 페이지 파일에 쓴 바이트 (쥐는 동안의 증가분을 기록하는 데 씀).
pub fn pagefile_written_bytes() -> Option<u64> {
    let mut buf = [0u8; 512];
    // SAFETY: 버퍼 길이를 바이트로 정확히 넘김.
    let status = unsafe { NtQuerySystemInformation(SYSTEM_PERFORMANCE_INFORMATION, buf.as_mut_ptr().cast(), buf.len() as u32, std::ptr::null_mut()) };
    (status >= 0).then(|| u64::from(u32::from_le_bytes(buf[PAGEFILE_WRITE_COUNT..PAGEFILE_WRITE_COUNT + 4].try_into().unwrap_or([0; 4]))) * PAGE)
}

fn enable_privilege(name: &str) -> bool {
    let mut token: HANDLE = std::ptr::null_mut();
    // SAFETY: 자기 프로세스의 토큰만 연다 (다른 프로세스를 여는 호출이 아님).
    if unsafe { OpenProcessToken(CURRENT_PROCESS, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &mut token) } == 0 {
        return false;
    }

    let name = wide(name);
    let mut luid = LUID { LowPart: 0, HighPart: 0 };
    // SAFETY: name 은 NUL 로 끝나는 UTF-16, luid 는 쓸 수 있는 구조체.
    let ok = unsafe { LookupPrivilegeValueW(std::ptr::null(), name.as_ptr(), &mut luid) } != 0;
    let mut enabled = false;
    if ok {
        let privileges = TOKEN_PRIVILEGES { PrivilegeCount: 1, Privileges: [LUID_AND_ATTRIBUTES { Luid: luid, Attributes: SE_PRIVILEGE_ENABLED }] };
        // SAFETY: token 은 위에서 연 토큰, privileges 는 올바른 크기의 구조체. 일부만 부여돼도 TRUE 라 마지막 오류가 0 인지 봄.
        enabled = unsafe { AdjustTokenPrivileges(token, 0, &privileges, 0, std::ptr::null_mut(), std::ptr::null_mut()) } != 0 && unsafe { GetLastError() } == 0;
    }

    // SAFETY: 위에서 연 토큰 핸들을 한 번 닫음.
    unsafe { windows_sys::Win32::Foundation::CloseHandle(token) };
    enabled
}
