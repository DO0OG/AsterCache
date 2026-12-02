//! 게임 디스크의 읽기·쓰기 표본: `\\.\PhysicalDriveN` 의 `IOCTL_DISK_PERFORMANCE` 누계 (DiskPerformanceMonitor 를 옮김).
//! 성공한 조회마다 `IOCTL_DISK_PERFORMANCE_OFF` 로 드라이버 참조 수를 맞춥니다.

use super::wide;
use crate::warm_rules::DiskCounters;
use std::mem::zeroed;
use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
use windows_sys::Win32::System::Ioctl::{DISK_PERFORMANCE, IOCTL_DISK_PERFORMANCE, IOCTL_DISK_PERFORMANCE_OFF};
use windows_sys::Win32::System::IO::DeviceIoControl;

pub struct DiskMonitor {
    devices: Vec<(u32, HANDLE)>,
}

impl DiskMonitor {
    /// 디스크 번호마다 장치를 엽니다. 하나라도 열지 못하면 None (그 게임은 한가함을 알 수 없으므로 올리기를 하지 않음).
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

            monitor.devices.push((n, h));
        }

        Some(monitor)
    }

    pub fn read(&self) -> Option<Vec<DiskCounters>> {
        self.devices.iter().map(|&(n, h)| query(n, h)).collect()
    }
}

impl Drop for DiskMonitor {
    fn drop(&mut self) {
        for &(_, h) in &self.devices {
            // SAFETY: open 에서 연 핸들을 한 번 닫음.
            unsafe { CloseHandle(h) };
        }
    }
}

fn query(number: u32, handle: HANDLE) -> Option<DiskCounters> {
    // SAFETY: DISK_PERFORMANCE 는 0 으로 채워도 유효한 숫자 구조체.
    let mut perf: DISK_PERFORMANCE = unsafe { zeroed() };
    let mut returned = 0u32;
    // SAFETY: 출력 버퍼는 DISK_PERFORMANCE 크기 그대로.
    let ok = unsafe {
        DeviceIoControl(handle, IOCTL_DISK_PERFORMANCE, std::ptr::null(), 0, std::ptr::from_mut(&mut perf).cast(), size_of::<DISK_PERFORMANCE>() as u32, &mut returned, std::ptr::null_mut())
    } != 0;
    if ok {
        // SAFETY: 성공한 조회마다 한 번씩 끔.
        unsafe { DeviceIoControl(handle, IOCTL_DISK_PERFORMANCE_OFF, std::ptr::null(), 0, std::ptr::null_mut(), 0, &mut returned, std::ptr::null_mut()) };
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
