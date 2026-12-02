//! 파일 열기·신원 대조·매핑·만지기·뷰 풀기 (`TouchBackend` 의 Windows 쪽) 와 자기 뷰의 `QueryWorkingSetEx`.
//! 열 때는 모든 공유 모드로 열어 게임이나 런처의 파일 접근을 막지 않고, 섹션을 만든 직후 파일 핸들을 닫습니다 (뷰만 남음).

use super::processes::Sampler;
use super::CURRENT_PROCESS;
use crate::plan::SetData;
use crate::touch_walk::{HeldView, SkipReason, TouchBackend, Window};
use std::fs::{File, OpenOptions};
use std::mem::{size_of, zeroed};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use windows_sys::Win32::Foundation::{CloseHandle, GetLastError};
use windows_sys::Win32::Storage::FileSystem::{FileBasicInfo, FileIdInfo, GetFileInformationByHandleEx, FILE_BASIC_INFO, FILE_ID_INFO};
use windows_sys::Win32::System::Diagnostics::Debug::ReadProcessMemory;
use windows_sys::Win32::System::Memory::{CreateFileMappingW, MapViewOfFile, UnmapViewOfFile, FILE_MAP_READ, MEMORY_MAPPED_VIEW_ADDRESS, PAGE_READONLY};
use windows_sys::Win32::System::ProcessStatus::K32QueryWorkingSetEx;

const SHARE_ALL: u32 = 7;
const ERROR_SHARING_VIOLATION: i32 = 32;
const ERROR_LOCK_VIOLATION: i32 = 33;
const PAGE: u64 = 4096;

/// 매핑한 뷰 하나의 시작 주소와 길이.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ViewPtr {
    addr: usize,
    len: usize,
}

/// 파일 ID(앞 8 바이트)·길이·수정 시각.
pub fn file_identity(file: &File) -> Option<(u64, u64, u64)> {
    // SAFETY: 구조체는 0 으로 채워도 유효한 숫자 구조체이고 핸들은 살아 있는 File 의 것.
    let (mut id, mut basic): (FILE_ID_INFO, FILE_BASIC_INFO) = unsafe { (zeroed(), zeroed()) };
    let h = file.as_raw_handle();
    // SAFETY: 각 호출의 버퍼는 그 클래스의 구조체 크기 그대로.
    let ok = unsafe {
        GetFileInformationByHandleEx(h, FileIdInfo, std::ptr::from_mut(&mut id).cast(), size_of::<FILE_ID_INFO>() as u32) != 0
            && GetFileInformationByHandleEx(h, FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) != 0
    };
    let reference = u64::from_le_bytes(id.FileId.Identifier[..8].try_into().ok()?);
    ok.then_some((reference, file.metadata().ok()?.len(), basic.LastWriteTime as u64))
}

/// 모든 공유 모드로 읽기 전용으로 엽니다.
pub fn open_shared(path: &str) -> Result<File, SkipReason> {
    OpenOptions::new().read(true).share_mode(SHARE_ALL).open(path).map_err(|e| match e.raw_os_error() {
        Some(ERROR_SHARING_VIOLATION | ERROR_LOCK_VIOLATION) => SkipReason::SharingViolation,
        code => SkipReason::Open(code.unwrap_or(-1)),
    })
}

/// 지시 파일의 집합을 만지는 Windows 쪽.
pub struct Mapper<'a> {
    set: &'a SetData,
    sampler: Sampler,
    buffer: Vec<u8>,
    primed: bool,
}

impl<'a> Mapper<'a> {
    pub fn new(set: &'a SetData) -> Self {
        Self { set, sampler: Sampler::default(), buffer: vec![0; crate::constants::BUNDLE_BYTES as usize], primed: false }
    }
}

impl TouchBackend for Mapper<'_> {
    type View = ViewPtr;

    fn map_window(&mut self, w: &Window) -> Result<ViewPtr, SkipReason> {
        let expect = &self.set.files[w.file];
        let file = open_shared(&expect.path)?;
        match file_identity(&file) {
            Some((reference, length, mtime)) if reference == expect.file_ref && length == expect.length && mtime == expect.mtime_filetime => {}
            Some(_) => return Err(SkipReason::IdentityChanged),
            None => return Err(SkipReason::Open(-1)),
        }

        let len = w.end.min(expect.length) - w.start;
        // SAFETY: 핸들은 살아 있는 File 의 것이고 이름 없는 읽기 전용 섹션을 만듦.
        let section = unsafe { CreateFileMappingW(file.as_raw_handle(), std::ptr::null(), PAGE_READONLY, 0, 0, std::ptr::null()) };
        if section.is_null() {
            return Err(SkipReason::Map(unsafe { GetLastError() } as i32));
        }

        // SAFETY: 섹션은 위에서 만든 것. 시작은 할당 단위의 배수.
        let base = unsafe { MapViewOfFile(section, FILE_MAP_READ, (w.start >> 32) as u32, w.start as u32, len as usize) };
        let code = unsafe { GetLastError() } as i32;
        // SAFETY: 뷰는 섹션을 따로 붙들므로 핸들은 바로 닫아도 됨.
        unsafe { CloseHandle(section) };
        if base.Value.is_null() {
            return Err(SkipReason::Map(code));
        }

        Ok(ViewPtr { addr: base.Value as usize, len: len as usize })
    }

    fn touch(&mut self, view: ViewPtr, offset_in_view: u64, len: u64) -> bool {
        if offset_in_view + len > view.len as u64 {
            return false;
        }

        let mut got = 0usize;
        // SAFETY: 자기 프로세스의 의사 핸들로, 매핑된 뷰 안의 범위를 버퍼(1 MiB 이상)로 복사함. 디스크 오류는 예외 대신 반환값으로 옴.
        let ok = unsafe { ReadProcessMemory(CURRENT_PROCESS, (view.addr + offset_in_view as usize) as *const _, self.buffer.as_mut_ptr().cast(), len as usize, &mut got) };
        ok != 0 && got as u64 == len
    }

    fn unmap(&mut self, view: ViewPtr) {
        unmap_view(view);
    }

    fn hard_faults(&mut self) -> Option<u32> {
        if !self.primed {
            self.primed = true;
            let _ = self.sampler.own_hard_faults(); // 첫 조회는 버림: 조회 버퍼와 코드가 다시 올라오며 나는 읽기가 기준값 뒤 증가분에 들어가지 않게
        }

        self.sampler.own_hard_faults()
    }
}

fn unmap_view(view: ViewPtr) {
    // SAFETY: 이 서비스가 매핑한 뷰의 시작 주소를 한 번만 풂 (쥔 뷰 목록과 걸음 쪽이 소유를 나눠 가지지 않음).
    unsafe { UnmapViewOfFile(MEMORY_MAPPED_VIEW_ADDRESS { Value: view.addr as *mut _ }) };
}

/// 쥐고 있는 뷰들. 버려질 때 남은 뷰를 모두 풉니다 (서비스가 끝나도 뷰는 운영체제가 거두지만 먼저 풂).
#[derive(Default)]
pub struct HeldViews {
    views: Vec<HeldView<ViewPtr>>,
}

impl HeldViews {
    pub fn extend(&mut self, held: Vec<HeldView<ViewPtr>>) {
        self.views.extend(held);
    }

    pub fn is_empty(&self) -> bool {
        self.views.is_empty()
    }

    /// 쥔 뷰가 매핑한 바이트 합 (작업 집합에 실제로 있는 양은 `working_set_bytes`).
    pub fn mapped_bytes(&self) -> u64 {
        self.views.iter().map(|v| v.bytes).sum()
    }

    pub fn release_all(&mut self) {
        for v in self.views.drain(..) {
            unmap_view(v.view);
        }
    }

    /// 쥔 구간(만진 묶음)의 페이지 가운데 지금 작업 집합에 있는 바이트. 뷰를 열어 둔 페이지도 메모리 압박에서 작업 집합에서 잘릴 수 있어 매핑한 양과 따로 잼 (5.5).
    pub fn working_set_bytes(&self) -> Option<u64> {
        #[repr(C)]
        #[derive(Clone, Copy)]
        struct Entry {
            address: usize,
            attributes: usize,
        }

        const CHUNK: usize = 16_384;
        let mut total = 0u64;
        let mut batch: Vec<Entry> = Vec::with_capacity(CHUNK);
        let mut flush = |batch: &mut Vec<Entry>| -> Option<()> {
            if batch.is_empty() {
                return Some(());
            }

            // SAFETY: 배열 크기를 바이트로 정확히 넘김. 자기 프로세스의 의사 핸들.
            let ok = unsafe { K32QueryWorkingSetEx(CURRENT_PROCESS, batch.as_mut_ptr().cast(), (batch.len() * size_of::<Entry>()) as u32) } != 0;
            total += batch.iter().filter(|e| e.attributes & 1 == 1).count() as u64 * PAGE; // 비트 0: Valid (작업 집합에 있음)
            batch.clear();
            ok.then_some(())
        };

        for v in &self.views {
            for &(offset, len) in &v.spans {
                let first = (v.view.addr as u64 + offset) & !(PAGE - 1);
                let last = v.view.addr as u64 + offset + len;
                let mut page = first;
                while page < last {
                    batch.push(Entry { address: page as usize, attributes: 0 });
                    if batch.len() == CHUNK {
                        flush(&mut batch)?;
                    }

                    page += PAGE;
                }
            }
        }

        flush(&mut batch)?;
        Some(total)
    }
}

impl Drop for HeldViews {
    fn drop(&mut self) {
        self.release_all();
    }
}
