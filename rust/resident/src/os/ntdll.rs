//! `ntdll.dll` 의 함수 선언 (windows-sys 에 없어 직접 선언). 호출은 이 모듈을 쓰는 다른 `os` 모듈에서만 합니다.

use std::ffi::c_void;
use windows_sys::Win32::Foundation::HANDLE;

#[link(name = "ntdll")]
extern "system" {
    pub fn NtQuerySystemInformation(class: i32, buffer: *mut c_void, length: u32, returned: *mut u32) -> i32;
    pub fn NtSetInformationThread(thread: HANDLE, class: i32, info: *const c_void, length: u32) -> i32;
    pub fn NtQueryInformationThread(thread: HANDLE, class: i32, info: *mut c_void, length: u32, returned: *mut u32) -> i32;
}

pub const SYSTEM_PERFORMANCE_INFORMATION: i32 = 2;
pub const SYSTEM_PROCESS_INFORMATION: i32 = 5;
pub const SYSTEM_MEMORY_LIST_INFORMATION: i32 = 80;
pub const THREAD_IO_PRIORITY: i32 = 22;
pub const STATUS_INFO_LENGTH_MISMATCH: i32 = 0xC000_0004_u32 as i32;
