//! 프로세스 표본: `NtQuerySystemInformation(SystemProcessInformation)` 한 번으로 모든 프로세스의 이름·번호·생성 시각·읽기 누계를 받습니다.
//! 프로세스를 열지 않습니다 (R-0). 배치는 `ProcessFaults.cs` 와 같고 x64 만 지원합니다.
//! 해석은 커널이 돌려준 유효 길이 안에서만 하고, 항목 오프셋이나 이미지 이름 버퍼가 그 밖을 가리키면 표본 전체를 "모름"(None)으로 둡니다 (R-10).

use super::ntdll::{NtQuerySystemInformation, STATUS_INFO_LENGTH_MISMATCH, SYSTEM_PROCESS_INFORMATION};
use crate::tracker::ProcSample;

const NEXT_ENTRY_OFFSET: usize = 0;
const HARD_FAULT_COUNT: usize = 16; // SYSTEM_PROCESS_INFORMATION.HardFaultCount
const CREATE_TIME: usize = 32;
const IMAGE_NAME_LENGTH: usize = 56; // UNICODE_STRING.Length (바이트)
const IMAGE_NAME_BUFFER: usize = 64; // UNICODE_STRING.Buffer
const PROCESS_ID: usize = 80;
const READ_TRANSFER_COUNT: usize = 232;
/// 항목의 고정 부분 크기 (그 뒤에 스레드 배열이 붙음).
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
    /// 모든 프로세스 (조회 실패나 어긋난 목록이면 None: 호출한 쪽은 "모름" 으로 두고 상태를 유지함).
    pub fn processes(&mut self) -> Option<Vec<ProcSample>> {
        let (valid, base) = self.fill()?;
        parse_processes(valid, base)
    }

    /// 이 프로세스의 하드 폴트 수 누계 (자기 항목만 찾음).
    pub fn own_hard_faults(&mut self) -> Option<u32> {
        let (valid, _) = self.fill()?;
        find_hard_faults(valid, std::process::id())
    }

    /// 목록을 채우고 커널이 돌려준 유효 길이만큼의 바이트와 그 시작 주소를 돌려줍니다.
    fn fill(&mut self) -> Option<(&[u8], usize)> {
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

            let valid = needed as usize;
            if valid == 0 || valid > self.buffer.len() * 8 {
                return None;
            }

            // SAFETY: 위에서 확인한 대로 valid 는 버퍼 길이(바이트) 이하이고 커널이 채운 부분임.
            let bytes = unsafe { std::slice::from_raw_parts(self.buffer.as_ptr().cast::<u8>(), valid) };
            return Some((bytes, bytes.as_ptr() as usize));
        }

        None
    }
}

fn u16_at(e: &[u8], at: usize) -> u16 {
    u16::from_le_bytes([e[at], e[at + 1]])
}

fn u32_at(e: &[u8], at: usize) -> u32 {
    u32::from_le_bytes([e[at], e[at + 1], e[at + 2], e[at + 3]])
}

fn u64_at(e: &[u8], at: usize) -> u64 {
    u64::from_le_bytes([e[at], e[at + 1], e[at + 2], e[at + 3], e[at + 4], e[at + 5], e[at + 6], e[at + 7]])
}

/// 목록의 항목마다 `visit(항목의 고정 부분, 그 시작 오프셋)` 를 부릅니다. `visit` 가 Some(false) 를 돌려주면 거기서 멈추고, None 이면 어긋난 것으로 봅니다.
/// 항목의 고정 부분이 유효 길이를 넘거나 다음 항목 오프셋이 이상하면 None.
fn walk_entries(buf: &[u8], mut visit: impl FnMut(&[u8], usize) -> Option<bool>) -> Option<()> {
    let mut offset = 0usize;
    loop {
        let entry = buf.get(offset..offset.checked_add(MIN_ENTRY)?)?;
        if !visit(entry, offset)? {
            return Some(());
        }

        let next = u32_at(entry, NEXT_ENTRY_OFFSET) as usize;
        if next == 0 {
            return Some(());
        }

        if next < MIN_ENTRY {
            return None; // 항목이 서로 겹침
        }

        offset = offset.checked_add(next)?;
    }
}

/// 이미지 이름 (경로 없음)을 소문자로. 버퍼 포인터는 같은 조회 버퍼(`buf`, 시작 주소 `base`) 안이어야 합니다.
fn image_name(entry: &[u8], buf: &[u8], base: usize) -> Option<String> {
    let bytes = u16_at(entry, IMAGE_NAME_LENGTH) as usize;
    let pointer = u64_at(entry, IMAGE_NAME_BUFFER) as usize;
    if bytes == 0 || pointer == 0 {
        return Some(String::new());
    }

    if bytes % 2 != 0 {
        return None;
    }

    let start = pointer.checked_sub(base)?;
    let name = buf.get(start..start.checked_add(bytes)?)?;
    let units: Vec<u16> = name.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
    Some(String::from_utf16_lossy(&units).to_lowercase())
}

/// `buf`: 커널이 채운 유효한 바이트, `base`: 그 시작 주소 (이미지 이름 포인터를 오프셋으로 바꾸는 데 씀).
fn parse_processes(buf: &[u8], base: usize) -> Option<Vec<ProcSample>> {
    let mut out = Vec::with_capacity(512);
    walk_entries(buf, |entry, _| {
        let name = image_name(entry, buf, base)?;
        out.push(ProcSample { pid: u64_at(entry, PROCESS_ID) as u32, create_time: u64_at(entry, CREATE_TIME), name, read_bytes: u64_at(entry, READ_TRANSFER_COUNT) });
        Some(true)
    })?;
    Some(out)
}

/// `pid` 항목의 하드 폴트 수 (목록이 어긋났거나 항목이 없으면 None).
fn find_hard_faults(buf: &[u8], pid: u32) -> Option<u32> {
    let mut found = None;
    walk_entries(buf, |entry, _| {
        if u64_at(entry, PROCESS_ID) == u64::from(pid) {
            found = Some(u32_at(entry, HARD_FAULT_COUNT));
            return Some(false);
        }

        Some(true)
    })?;
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    const BASE: usize = 0x1000_0000;

    /// 커널과 같은 배치: 항목 고정 부분을 이어 놓고 이미지 이름 문자열은 그 뒤에 모아 둠.
    fn build(entries: &[(u32, u64, u64, &str)]) -> Vec<u8> {
        let n = entries.len();
        let mut buf = vec![0u8; MIN_ENTRY * n];
        let mut names: Vec<u8> = Vec::new();
        for (i, (pid, create, read, name)) in entries.iter().enumerate() {
            let at = i * MIN_ENTRY;
            let units: Vec<u8> = name.encode_utf16().flat_map(u16::to_le_bytes).collect();
            buf[at..at + 4].copy_from_slice(&(if i + 1 < n { MIN_ENTRY as u32 } else { 0 }).to_le_bytes());
            buf[at + HARD_FAULT_COUNT..at + HARD_FAULT_COUNT + 4].copy_from_slice(&(pid * 10).to_le_bytes());
            buf[at + CREATE_TIME..at + CREATE_TIME + 8].copy_from_slice(&create.to_le_bytes());
            buf[at + IMAGE_NAME_LENGTH..at + IMAGE_NAME_LENGTH + 2].copy_from_slice(&(units.len() as u16).to_le_bytes());
            let pointer = if units.is_empty() { 0 } else { BASE + MIN_ENTRY * n + names.len() };
            buf[at + IMAGE_NAME_BUFFER..at + IMAGE_NAME_BUFFER + 8].copy_from_slice(&(pointer as u64).to_le_bytes());
            buf[at + PROCESS_ID..at + PROCESS_ID + 8].copy_from_slice(&u64::from(*pid).to_le_bytes());
            buf[at + READ_TRANSFER_COUNT..at + READ_TRANSFER_COUNT + 8].copy_from_slice(&read.to_le_bytes());
            names.extend(units);
        }

        buf.extend(names);
        buf
    }

    fn sample_list() -> Vec<u8> {
        build(&[(0, 0, 0, ""), (4, 5, 6, "System"), (500, 777, 123_456, "COD.exe")])
    }

    #[test]
    fn r10_a_whole_list_is_parsed_with_lowercase_names_and_empty_names_allowed() {
        let list = parse_processes(&sample_list(), BASE).unwrap();
        assert_eq!(list.len(), 3);
        assert_eq!((list[0].pid, list[0].name.as_str()), (0, ""));
        assert_eq!((list[2].pid, list[2].create_time, list[2].read_bytes, list[2].name.as_str()), (500, 777, 123_456, "cod.exe"));
        assert_eq!(find_hard_faults(&sample_list(), 500), Some(5000));
        assert_eq!(find_hard_faults(&sample_list(), 501), None);
    }

    #[test]
    fn r10_a_truncated_list_is_unknown_as_a_whole() {
        let full = sample_list();
        // 마지막 항목의 고정 부분이 잘림, 이미지 이름 문자열이 잘림, 첫 항목만 남고 다음 항목 오프셋이 유효 길이 밖
        for cut in [MIN_ENTRY * 3 - 1, full.len() - 1, MIN_ENTRY + 10, 100, 0] {
            assert_eq!(parse_processes(&full[..cut], BASE), None, "cut at {cut}");
        }
        assert!(parse_processes(&full, BASE).is_some());
    }

    #[test]
    fn r10_an_image_name_pointer_or_next_offset_outside_the_valid_bytes_makes_the_list_unknown() {
        let mut list = sample_list();
        list[MIN_ENTRY + IMAGE_NAME_BUFFER..MIN_ENTRY + IMAGE_NAME_BUFFER + 8].copy_from_slice(&1u64.to_le_bytes()); // 버퍼 시작보다 앞
        assert_eq!(parse_processes(&list, BASE), None);
        let mut list = sample_list();
        let past_end = (BASE + list.len()) as u64;
        list[MIN_ENTRY + IMAGE_NAME_BUFFER..MIN_ENTRY + IMAGE_NAME_BUFFER + 8].copy_from_slice(&past_end.to_le_bytes()); // 끝 뒤
        assert_eq!(parse_processes(&list, BASE), None);
        let mut list = sample_list();
        list[0..4].copy_from_slice(&1_000_000u32.to_le_bytes());
        assert_eq!(parse_processes(&list, BASE), None);
        let mut list = sample_list();
        list[0..4].copy_from_slice(&16u32.to_le_bytes()); // 항목이 서로 겹침
        assert_eq!(parse_processes(&list, BASE), None);
        let mut list = sample_list();
        list[MIN_ENTRY + IMAGE_NAME_LENGTH] = 13; // 홀수 바이트 길이
        assert_eq!(parse_processes(&list, BASE), None);
    }

    #[test]
    fn the_real_process_list_is_complete_and_contains_this_process() {
        let mut sampler = Sampler::default();
        let list = sampler.processes().expect("process list");
        let me = list.iter().find(|p| p.pid == std::process::id()).expect("own entry");
        assert!(me.name.ends_with(".exe") && me.create_time > 0);
        assert!(list.len() > 10);
        assert!(sampler.own_hard_faults().is_some());
    }

    /// `cargo test -- --ignored process_query_cost --nocapture`: 조회 한 번의 CPU 시간과 걸린 시간을 100번 평균으로 냅니다 (R-11 보고용).
    #[test]
    #[ignore = "측정용: CPU 시간을 표준 출력으로 냄"]
    fn process_query_cost() {
        use std::time::Instant;
        use windows_sys::Win32::Foundation::FILETIME;
        use windows_sys::Win32::System::Threading::{GetCurrentThread, GetThreadTimes};

        fn thread_cpu_100ns() -> u64 {
            let (mut create, mut exit, mut kernel, mut user) = (
                FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 },
                FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 },
                FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 },
                FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 },
            );
            // SAFETY: 자기 스레드의 의사 핸들과 쓸 수 있는 FILETIME 네 개.
            unsafe { GetThreadTimes(GetCurrentThread(), &mut create, &mut exit, &mut kernel, &mut user) };
            let ft = |f: FILETIME| (u64::from(f.dwHighDateTime) << 32) | u64::from(f.dwLowDateTime);
            ft(kernel) + ft(user)
        }

        let mut sampler = Sampler::default();
        let _ = sampler.own_hard_faults();
        for (label, runs) in [("own_hard_faults", 100usize), ("processes (all entries, names)", 100)] {
            let (cpu0, wall0) = (thread_cpu_100ns(), Instant::now());
            for _ in 0..runs {
                if label == "own_hard_faults" {
                    assert!(sampler.own_hard_faults().is_some());
                } else {
                    assert!(sampler.processes().is_some());
                }
            }

            let (cpu, wall) = (thread_cpu_100ns() - cpu0, wall0.elapsed());
            println!("{label}: {runs} calls, mean CPU {:.2} ms, mean wall {:.2} ms", cpu as f64 / 1e4 / runs as f64, wall.as_secs_f64() * 1000.0 / runs as f64);
        }
    }
}
