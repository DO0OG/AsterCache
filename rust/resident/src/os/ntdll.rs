//! `ntdll.dll` 의 함수 선언 (windows-sys 에 없어 직접 선언). 호출은 이 모듈을 쓰는 다른 `os` 모듈에서만 합니다.

use std::ffi::c_void;

#[link(name = "ntdll")]
extern "system" {
    pub fn NtQuerySystemInformation(class: i32, buffer: *mut c_void, length: u32, returned: *mut u32) -> i32;
}

pub const SYSTEM_PROCESS_INFORMATION: i32 = 5;
pub const STATUS_INFO_LENGTH_MISMATCH: i32 = 0xC000_0004_u32 as i32;
/// 시스템 메모리 목록 정보: 대기 목록의 우선순위별 페이지 수와 재사용 누계.
pub const SYSTEM_MEMORY_LIST_INFORMATION: i32 = 80;
