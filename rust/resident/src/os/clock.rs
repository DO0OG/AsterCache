//! 시각: UTC FILETIME (계획 파일·기록의 시각 단위)과 난수.

use std::mem::zeroed;
use windows_sys::Win32::Foundation::FILETIME;
use windows_sys::Win32::System::SystemInformation::GetSystemTimePreciseAsFileTime;

/// 지금의 UTC FILETIME (1601-01-01 부터 100 ns).
pub fn filetime_now() -> u64 {
    // SAFETY: FILETIME 은 0 으로 채워도 유효하고 쓸 수 있는 구조체를 넘김.
    let mut ft: FILETIME = unsafe { zeroed() };
    unsafe { GetSystemTimePreciseAsFileTime(&mut ft) };
    (u64::from(ft.dwHighDateTime) << 32) | u64::from(ft.dwLowDateTime)
}

/// `std::fs::Metadata::modified()` 의 값을 FILETIME 으로.
pub fn filetime_from_system_time(t: std::time::SystemTime) -> u64 {
    const UNIX_EPOCH_FILETIME: u64 = 116_444_736_000_000_000;
    t.duration_since(std::time::UNIX_EPOCH).map_or(0, |d| UNIX_EPOCH_FILETIME + (d.as_nanos() / 100) as u64)
}
