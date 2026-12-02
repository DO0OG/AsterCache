//! 프로세스 표본: `NtQuerySystemInformation(SystemProcessInformation)` 한 번으로 모든 프로세스의 이름·번호·생성 시각·읽기 누계를 받습니다.
//! 프로세스를 열지 않습니다 (R-0). 배치는 `ProcessFaults.cs` 와 같고 x64 만 지원합니다.

use super::ntdll::{NtQuerySystemInformation, STATUS_INFO_LENGTH_MISMATCH, SYSTEM_PROCESS_INFORMATION};
use crate::tracker::ProcSample;

const HARD_FAULT_COUNT: usize = 16; // SYSTEM_PROCESS_INFORMATION.HardFaultCount
const CREATE_TIME: usize = 32;
const IMAGE_NAME_LENGTH: usize = 56; // UNICODE_STRING.Length (바이트)
const IMAGE_NAME_BUFFER: usize = 64; // UNICODE_STRING.Buffer
const PROCESS_ID: usize = 80;
const READ_TRANSFER_COUNT: usize = 232;
const MIN_ENTRY: usize = 256;

/// 조회 버퍼를 재사용하는 표본기. 한 번에 약 수 ms 의 CPU 가 듭니다.
pub struct Sampler {
    buffer: Vec<u64>,
}

impl Default for Sampler {
    fn default() -> Self {
        Self { buffer: vec![0; (1 << 20) / 8] }
    }
}

impl Sampler {
    /// 모든 프로세스 (조회 실패면 None: 호출한 쪽은 "모름" 으로 두고 상태를 유지함).
    pub fn processes(&mut self) -> Option<Vec<ProcSample>> {
        let mut out = Vec::with_capacity(512);
        self.walk(|entry| {
            // SAFETY: walk 가 항목 시작 주소와 이어지는 256 바이트 이상이 버퍼 안임을 확인한 뒤 부름.
            let (pid, create, read, name) = unsafe { (read_u64(entry, PROCESS_ID), read_u64(entry, CREATE_TIME), read_u64(entry, READ_TRANSFER_COUNT), image_name(entry)) };
            out.push(ProcSample { pid: pid as u32, create_time: create, name, read_bytes: read });
            true
        })?;
        Some(out)
    }

    /// 이 프로세스의 하드 폴트 수 누계 (자기 항목만 찾음).
    pub fn own_hard_faults(&mut self) -> Option<u32> {
        let me = u64::from(std::process::id());
        let mut found = None;
        self.walk(|entry| {
            // SAFETY: walk 의 보장과 같음.
            if unsafe { read_u64(entry, PROCESS_ID) } == me {
                found = Some(unsafe { read_u32(entry, HARD_FAULT_COUNT) });
                return false;
            }

            true
        })?;
        found
    }

    // 목록을 채우고 항목마다 `visit` 를 부릅니다 (false 를 돌려주면 멈춤). 채우지 못하면 None.
    fn walk(&mut self, mut visit: impl FnMut(*const u8) -> bool) -> Option<()> {
        for _ in 0..4 {
            let mut needed = 0u32;
            // SAFETY: 버퍼는 이 구조체가 가진 Vec 이고 길이를 바이트로 정확히 넘김.
            let status = unsafe { NtQuerySystemInformation(SYSTEM_PROCESS_INFORMATION, self.buffer.as_mut_ptr().cast(), (self.buffer.len() * 8) as u32, &mut needed) };
            if status == STATUS_INFO_LENGTH_MISMATCH {
                self.buffer = vec![0; (needed as usize + (512 << 10)) / 8 + 1]; // 그 사이 프로세스가 늘 수 있어 여유를 둠
                continue;
            }

            if status < 0 {
                return None;
            }

            let base = self.buffer.as_ptr().cast::<u8>();
            let len = self.buffer.len() * 8;
            let mut offset = 0usize;
            loop {
                if offset + MIN_ENTRY > len {
                    return None;
                }

                // SAFETY: offset + 256 <= len 를 위에서 확인했고 커널이 채운 항목은 8 바이트 정렬임.
                let entry = unsafe { base.add(offset) };
                if !visit(entry) {
                    return Some(());
                }

                // SAFETY: 같은 항목의 첫 4 바이트(NextEntryOffset).
                let next = unsafe { read_u32(entry, 0) } as usize;
                if next == 0 {
                    return Some(());
                }

                offset += next;
            }
        }

        None
    }
}

/// # Safety
/// `entry + at + 8` 이 읽을 수 있는 메모리 안이어야 합니다.
unsafe fn read_u64(entry: *const u8, at: usize) -> u64 {
    entry.add(at).cast::<u64>().read_unaligned()
}

/// # Safety
/// `entry + at + 4` 이 읽을 수 있는 메모리 안이어야 합니다.
unsafe fn read_u32(entry: *const u8, at: usize) -> u32 {
    entry.add(at).cast::<u32>().read_unaligned()
}

/// 이미지 이름 (경로 없음)을 소문자로.
///
/// # Safety
/// `entry` 가 256 바이트 이상의 항목을 가리키고 `Buffer` 가 같은 조회 버퍼 안을 가리켜야 합니다.
unsafe fn image_name(entry: *const u8) -> String {
    let bytes = entry.add(IMAGE_NAME_LENGTH).cast::<u16>().read_unaligned() as usize;
    let buffer = entry.add(IMAGE_NAME_BUFFER).cast::<*const u16>().read_unaligned();
    if buffer.is_null() || bytes == 0 {
        return String::new();
    }

    String::from_utf16_lossy(std::slice::from_raw_parts(buffer, bytes / 2)).to_lowercase()
}
