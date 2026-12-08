//! 게임 디스크의 읽기·쓰기 표본: `\\.\PhysicalDriveN` 의 `IOCTL_DISK_PERFORMANCE` 누계 (DiskPerformanceMonitor 를 옮김).
//! 성공한 조회마다 드라이버 참조 수가 하나 늘므로, 감시를 닫을 때 그 횟수만큼 `IOCTL_DISK_PERFORMANCE_OFF` 로 맞춥니다.
//! 조회마다 바로 끄면 그 사이에는 드라이버가 세지 않아 누계가 거의 움직이지 않습니다 (W270 실측: 150 MiB/초로 읽는 동안 누계가 1초에 2 MiB 만 늚).

use super::wide;
use crate::constants::FOREIGN_BUSY_BYTES_PER_SEC;
use crate::warm_rules::{DiskCounters, ForeignLoadWindow, ForeignRates, LoadSample};
use std::mem::zeroed;
use std::sync::atomic::{AtomicU32, Ordering};
use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
use windows_sys::Win32::System::Ioctl::{DISK_PERFORMANCE, IOCTL_DISK_PERFORMANCE, IOCTL_DISK_PERFORMANCE_OFF};
use windows_sys::Win32::System::IO::DeviceIoControl;

/// 성공한 조회가 이만큼 쌓이면 하나만 남기고 `IOCTL_DISK_PERFORMANCE_OFF` 로 맞춥니다.
const PERFORMANCE_REFS_MAX: u32 = 32;

pub struct DiskMonitor {
    /// 디스크 번호, 장치 핸들, 성공한 조회 수(= 닫을 때 맞출 참조 수).
    devices: Vec<(u32, HANDLE, AtomicU32)>,
}

impl DiskMonitor {
    /// 디스크 번호마다 장치를 엽니다. 하나라도 열지 못하면 None (그 게임은 디스크가 유휴 상태인지 알 수 없으므로 예열을 하지 않음).
    pub fn open(numbers: &[u32]) -> Option<DiskMonitor> {
        if numbers.is_empty() {
            return None;
        }

        let mut monitor = DiskMonitor { devices: Vec::new() };
        for &n in numbers {
            let path = wide(&format!("\\\\.\\PhysicalDrive{n}"));
            // SAFETY: path 는 NUL 로 끝나는 UTF-16. 접근 권한 0 으로 성능 조회만 함.
            let h = unsafe { CreateFileW(path.as_ptr(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, std::ptr::null(), OPEN_EXISTING, 0, std::ptr::null_mut()) };
            if h == INVALID_HANDLE_VALUE {
                return None; // Drop 이 이미 연 것을 닫음
            }

            monitor.devices.push((n, h, AtomicU32::new(0)));
        }

        Some(monitor)
    }

    pub fn read(&self) -> Option<Vec<DiskCounters>> {
        self.devices.iter().map(|(n, h, calls)| query(*n, *h, calls)).collect()
    }

    /// 디스크 전부의 읽은·쓴 바이트 누계. 조회에 실패하면 None.
    pub fn byte_totals(&self) -> Option<(u64, u64)> {
        let counters = self.read()?;
        Some((counters.iter().map(|c| c.read_bytes).sum(), counters.iter().map(|c| c.write_bytes).sum()))
    }

    /// 읽는 도중 부릅니다: 표본을 창에 더하고 다른 프로그램이 디스크를 쓰는 중인지 돌려줍니다 (조회 실패는 모름이라 false).
    pub fn foreign_busy(&self, window: &mut ForeignLoadWindow, at_ms: u64, own_read_bytes: u64) -> bool {
        self.foreign_rate(window, at_ms, own_read_bytes).is_some_and(|rate| rate >= FOREIGN_BUSY_BYTES_PER_SEC)
    }

    /// `foreign_busy` 의 값(바이트/초): 문턱을 정하는 실측에 씁니다.
    pub fn foreign_rate(&self, window: &mut ForeignLoadWindow, at_ms: u64, own_read_bytes: u64) -> Option<f64> {
        let (disk_read_bytes, disk_write_bytes) = self.byte_totals()?;
        window.push_rate(LoadSample { at_ms, disk_read_bytes, disk_write_bytes, own_read_bytes })
    }

    /// `foreign_rate` 와 같고, 읽기·쓰기와 창 길이를 나눠 돌려줍니다 (멈출 때 로그에 판정에 쓴 측정값을 적는 데 씀).
    pub fn foreign_detail(&self, window: &mut ForeignLoadWindow, at_ms: u64, own_read_bytes: u64) -> Option<ForeignRates> {
        let (disk_read_bytes, disk_write_bytes) = self.byte_totals()?;
        window.push_detail(LoadSample { at_ms, disk_read_bytes, disk_write_bytes, own_read_bytes })
    }
}

impl Drop for DiskMonitor {
    fn drop(&mut self) {
        for (_, h, calls) in &self.devices {
            let mut returned = 0u32;
            for _ in 0..calls.load(Ordering::Relaxed) {
                // SAFETY: 성공한 조회마다 한 번씩 끔(드라이버 참조 수를 원래대로).
                unsafe { DeviceIoControl(*h, IOCTL_DISK_PERFORMANCE_OFF, std::ptr::null(), 0, std::ptr::null_mut(), 0, &mut returned, std::ptr::null_mut()) };
            }
            // SAFETY: open 에서 연 핸들을 한 번 닫음.
            unsafe { CloseHandle(*h) };
        }
    }
}

fn query(number: u32, handle: HANDLE, calls: &AtomicU32) -> Option<DiskCounters> {
    // SAFETY: DISK_PERFORMANCE 는 0 으로 채워도 유효한 숫자 구조체.
    let mut perf: DISK_PERFORMANCE = unsafe { zeroed() };
    let mut returned = 0u32;
    // SAFETY: 출력 버퍼는 DISK_PERFORMANCE 크기 그대로.
    let ok = unsafe {
        DeviceIoControl(handle, IOCTL_DISK_PERFORMANCE, std::ptr::null(), 0, std::ptr::from_mut(&mut perf).cast(), size_of::<DISK_PERFORMANCE>() as u32, &mut returned, std::ptr::null_mut())
    } != 0;
    if ok && calls.fetch_add(1, Ordering::Relaxed) + 1 >= PERFORMANCE_REFS_MAX {
        // 켠 횟수만큼 끄는 호출이 쌓이지 않게(오래 열어 두는 감시에서 닫을 때 한꺼번에 끄느라 멈추지 않도록), 하나만 남기고 나머지를 지금 끕니다: 참조가 하나 남아 누계는 계속 셉니다.
        let extra = calls.swap(1, Ordering::Relaxed).saturating_sub(1);
        let mut returned = 0u32;
        for _ in 0..extra {
            // SAFETY: 성공한 조회마다 한 번씩 끔(드라이버 참조 수를 원래대로).
            unsafe { DeviceIoControl(handle, IOCTL_DISK_PERFORMANCE_OFF, std::ptr::null(), 0, std::ptr::null_mut(), 0, &mut returned, std::ptr::null_mut()) };
        }
    }

    (ok && perf.BytesRead >= 0 && perf.BytesWritten >= 0 && perf.IdleTime >= 0 && perf.QueryTime >= 0).then_some(DiskCounters {
        disk_number: number,
        read_bytes: perf.BytesRead as u64,
        write_bytes: perf.BytesWritten as u64,
        requests: u64::from(perf.ReadCount) + u64::from(perf.WriteCount),
        queue_depth: u64::from(perf.QueueDepth),
        idle_time: perf.IdleTime as u64,
        query_time: perf.QueryTime as u64,
    })
}
