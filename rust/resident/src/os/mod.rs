//! 운영체제 쪽: Windows API 호출과 `unsafe` 는 이 모듈 아래에만 있습니다. 블록마다 왜 안전한지 한 줄 주석을 답니다.
//!
//! 이 서비스는 어떤 프로세스도 열지 않고(R-0), 다른 프로세스의 우선순위·작업 집합·선호도를 바꾸지 않습니다.
//! 프로세스 정보는 `NtQuerySystemInformation(SystemProcessInformation)` 한 번에 받아 오는 목록으로만 얻고,
//! 자기 프로세스를 가리키는 값은 호출 없이 쓰는 의사 핸들 상수(`CURRENT_PROCESS`)입니다.

pub mod clock;
pub mod disk;
pub mod guarded_read;
pub mod io_priority;
pub mod mapping;
pub mod memory;
pub mod ntdll;
pub mod processes;
pub mod random;
pub mod reread;
pub mod service;
pub mod watch;

use windows_sys::Win32::Foundation::HANDLE;

/// 자기 프로세스의 의사 핸들 (-1). 프로세스를 여는 호출이 아니라 고정된 값입니다.
pub const CURRENT_PROCESS: HANDLE = -1isize as HANDLE;

/// 이름이 NUL 로 끝나는 UTF-16 문자열.
pub fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}
