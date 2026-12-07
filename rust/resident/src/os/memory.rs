//! 메모리 값 읽기: 가용 물리 메모리·커밋 여유, 시스템의 메모리 부족 알림, 페이지 파일 쓰기 누계.
//! 모두 프로세스를 열지 않는 시스템 통계이고 문서화된 호출(`GlobalMemoryStatusEx`, 성능 카운터)만 씁니다.

use super::ntdll::{NtQuerySystemInformation, SYSTEM_MEMORY_LIST_INFORMATION};
use super::pdh::PdhQuery;
use crate::constants::MIB;
use crate::reread_rules::StandbySample;
use std::mem::{size_of, zeroed};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::Mutex;
use windows_sys::Win32::System::Memory::{CreateMemoryResourceNotification, LowMemoryResourceNotification, QueryMemoryResourceNotification};
use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};

const PAGE: u64 = 4096;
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
/// 시스템이 지금까지 디스크로 내보낸 페이지의 바이트 (`\Memory\Pages Output/sec` 의 누계, 다시 읽기의 압박 판정에 증가분을 씀).
pub fn pagefile_written_bytes() -> Option<u64> {
    static QUERY: Mutex<Option<PdhQuery>> = Mutex::new(None);
    let values = raw_values(&QUERY, &[r"\Memory\Pages Output/sec"])?;
    u64::try_from(values[0]).ok()?.checked_mul(PAGE)
}

/// 대기 목록 전체 페이지와 재사용 누계 (`\Memory\Standby Cache *` 세 값의 합, `\Memory\Transition Pages RePurposed/sec` 의 누계).
/// 조회 실패는 None 이며, 새 권한을 켜거나 다른 프로세스를 열지 않습니다.
pub fn standby_sample(at_ms: u64) -> Option<StandbySample> {
    static QUERY: Mutex<Option<PdhQuery>> = Mutex::new(None);
    let values =
        raw_values(&QUERY, &[r"\Memory\Standby Cache Reserve Bytes", r"\Memory\Standby Cache Normal Priority Bytes", r"\Memory\Standby Cache Core Bytes", r"\Memory\Transition Pages RePurposed/sec"])?;
    standby_from_counters(at_ms, &values)
}

/// 시스템 메모리 목록 정보(`SystemMemoryListInformation`, 정보 종류 80)의 대기 목록 우선순위(0~7)별 페이지 수와 재사용 누계. 진단 기록용이고 판정에는 쓰지 않습니다.
/// 권한을 새로 켜지 않으므로 이 호출이 허락되지 않는 환경에서는 None 입니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct MemoryLists {
    pub standby_pages: [u64; 8],
    pub repurposed_pages: [u64; 8],
}

pub fn memory_lists() -> Option<MemoryLists> {
    // 영 페이지, 빈 페이지, 수정, 수정 안 씀, 불량, 우선순위별 대기 8, 우선순위별 재사용 8, 페이지 파일 수정 (모두 포인터 크기 정수)
    let mut raw = [0usize; 22];
    let mut returned = 0u32;
    // SAFETY: 크기에 맞는 버퍼를 넘기는 시스템 정보 조회입니다.
    let status = unsafe { NtQuerySystemInformation(SYSTEM_MEMORY_LIST_INFORMATION, raw.as_mut_ptr().cast(), std::mem::size_of_val(&raw) as u32, &mut returned) };
    // 반환 길이가 넘긴 크기와 다르면 형식을 알 수 없으므로 비웁니다 (짧은 응답의 초기값 0 을 통계로 기록하지 않음).
    (status >= 0 && returned as usize == std::mem::size_of_val(&raw))
        .then(|| MemoryLists { standby_pages: std::array::from_fn(|i| raw[5 + i] as u64), repurposed_pages: std::array::from_fn(|i| raw[13 + i] as u64) })
}

/// 카운터 질의를 처음 쓸 때 만들고 원시 값을 읽습니다 (질의는 한 번에 한 스레드만 씀).
fn raw_values(query: &Mutex<Option<PdhQuery>>, paths: &[&str]) -> Option<Vec<i64>> {
    let mut guard = query.lock().ok()?;
    if guard.is_none() {
        *guard = PdhQuery::open(paths);
    }
    guard.as_ref()?.raw_values()
}

/// 대기 목록 바이트 세 값과 재사용 누계를 페이지 수로 바꿉니다. 음수 값이나 모자란 값이면 None.
fn standby_from_counters(at_ms: u64, values: &[i64]) -> Option<StandbySample> {
    let [reserve, normal, core, repurposed] = <[i64; 4]>::try_from(values).ok()?;
    let bytes = u64::try_from(reserve).ok()?.checked_add(u64::try_from(normal).ok()?)?.checked_add(u64::try_from(core).ok()?)?;
    Some(StandbySample { at_ms, standby_pages: bytes / PAGE, repurposed_pages: u64::try_from(repurposed).ok()? })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn standby_counters_become_pages_and_reject_short_or_negative_values() {
        let sample = standby_from_counters(5, &[4096 * 10, 4096 * 20, 4096 * 30, 7]).unwrap();
        assert_eq!((sample.at_ms, sample.standby_pages, sample.repurposed_pages), (5, 60, 7));
        assert!(standby_from_counters(0, &[1, 2, 3]).is_none());
        assert!(standby_from_counters(0, &[1, -2, 3, 4]).is_none());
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
