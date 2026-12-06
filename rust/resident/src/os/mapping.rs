//! 파일 열기·신원 대조·최종 경로 대조·매핑·게임 시작 시 접근·뷰 해제 (`TouchBackend` 의 Windows 쪽) 와 자기 뷰의 `QueryWorkingSetEx`.
//! 열 때는 모든 공유 모드로 열어 게임이나 런처의 파일 접근을 막지 않고, 섹션을 만든 직후 파일 핸들을 닫습니다 (뷰만 남음).
//! 뷰는 같은 파일에서 바로 이어지는 묶음들(16 MiB 이하 + 시작 정렬분)을 포함하게 만들고, 매핑을 유지하는 범위는 그 앞의 실제로 접근한 묶음입니다.
//! 스파스 파일에는 섹션을 만들지 않습니다 (섹션을 만들면 그 파일의 캐시가 버려짐): 섹션을 만들기 직전에 열린 핸들의 속성을 조회해 스파스이거나 조회에 실패하면 건너뜁니다.

use super::processes::Sampler;
use super::CURRENT_PROCESS;
use crate::constants::BUNDLE_BYTES;
use crate::plan::{is_under, Range, SetData};
use crate::staged_release::Releasable;
use crate::touch_walk::{HeldView, SkipReason, TouchBackend, VIEW_GRANULARITY};
use std::cmp::Reverse;
use std::collections::HashSet;
use std::fs::{File, OpenOptions};
use std::mem::{size_of, zeroed};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::time::Instant;
use windows_sys::Win32::Foundation::{GetLastError, HANDLE};
use windows_sys::Win32::Storage::FileSystem::{
    FileBasicInfo, FileIdInfo, GetFileInformationByHandleEx, GetFileSizeEx, GetFinalPathNameByHandleW, FILE_ATTRIBUTE_SPARSE_FILE, FILE_BASIC_INFO, FILE_ID_INFO, FILE_NAME_NORMALIZED, VOLUME_NAME_DOS,
};
use windows_sys::Win32::System::Diagnostics::Debug::ReadProcessMemory;
use windows_sys::Win32::System::Memory::{CreateFileMappingW, MapViewOfFile, UnmapViewOfFile, FILE_MAP_READ, MEMORY_MAPPED_VIEW_ADDRESS, PAGE_READONLY};
use windows_sys::Win32::System::ProcessStatus::K32QueryWorkingSetEx;

const SHARE_ALL: u32 = 7;
const ERROR_SHARING_VIOLATION: i32 = 32;
const ERROR_LOCK_VIOLATION: i32 = 33;
const ERROR_INVALID_PARAMETER: i32 = 87;
const PAGE: u64 = 4096;

/// 매핑한 뷰 하나. 복사할 수 없는 소유 타입이라 풀 권한은 이 값 하나에만 있고, 버려질 때 한 번만 풀립니다.
#[derive(Debug)]
pub struct MappedView {
    addr: usize,
    len: usize,
}

impl MappedView {
    pub fn addr(&self) -> usize {
        self.addr
    }

    /// 매핑한 바이트 수.
    pub fn byte_len(&self) -> usize {
        self.len
    }
}

impl Drop for MappedView {
    fn drop(&mut self) {
        // SAFETY: 이 서비스가 매핑한 뷰의 시작 주소이고, 소유 값이 하나뿐이라 풀기는 한 번만 일어남.
        unsafe { UnmapViewOfFile(MEMORY_MAPPED_VIEW_ADDRESS { Value: self.addr as *mut _ }) };
    }
}

/// 파일 섹션 핸들. 버려질 때 닫습니다 (뷰는 섹션을 따로 참조하므로 먼저 닫아도 됨).
pub struct SectionHandle(OwnedHandle);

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

/// 열린 파일의 속성 비트. 조회 실패는 None.
fn file_attributes(file: &File) -> Option<u32> {
    // SAFETY: 구조체는 0 으로 채워도 유효한 숫자 구조체이고 핸들은 살아 있는 File 의 것.
    let mut basic: FILE_BASIC_INFO = unsafe { zeroed() };
    // SAFETY: 출력 버퍼는 FileBasicInfo 구조체 크기 그대로.
    let ok = unsafe { GetFileInformationByHandleEx(file.as_raw_handle(), FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) } != 0;
    ok.then_some(basic.FileAttributes)
}

/// 섹션을 만들어도 되는 속성인가: 스파스면 안 되고, 속성을 모르면(조회 실패) 안 됩니다.
fn mapping_allowed(attributes: Option<u32>) -> Result<(), SkipReason> {
    match attributes {
        None => Err(SkipReason::AttributesUnknown),
        Some(a) if a & FILE_ATTRIBUTE_SPARSE_FILE != 0 => Err(SkipReason::Sparse),
        Some(_) => Ok(()),
    }
}

/// 열린 핸들이 가리키는 파일의 (파일 ID 앞 8 바이트, 길이, 수정 시각). 조회 실패는 None.
pub(crate) fn file_identity_handle(handle: HANDLE) -> Option<(u64, u64, u64)> {
    // SAFETY: 구조체는 0 으로 채운 유효한 출력 값이고 핸들은 열린 파일 핸들입니다.
    let (mut id, mut basic): (FILE_ID_INFO, FILE_BASIC_INFO) = unsafe { (zeroed(), zeroed()) };
    // SAFETY: 각 출력 버퍼는 API 가 요구하는 구조체 크기입니다.
    let ok = unsafe {
        GetFileInformationByHandleEx(handle, FileIdInfo, std::ptr::from_mut(&mut id).cast(), size_of::<FILE_ID_INFO>() as u32) != 0
            && GetFileInformationByHandleEx(handle, FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) != 0
    };
    let reference = u64::from_le_bytes(id.FileId.Identifier[..8].try_into().ok()?);
    let mut length = 0i64;
    // SAFETY: length 는 GetFileSizeEx 가 채울 유효한 출력 값입니다.
    let size_ok = unsafe { GetFileSizeEx(handle, &mut length) != 0 };
    (ok && size_ok && length >= 0).then_some((reference, length as u64, basic.LastWriteTime as u64))
}

/// 열린 핸들의 ChangeTime (FILETIME). 조회 실패는 None.
pub(crate) fn file_change_time_handle(handle: HANDLE) -> Option<u64> {
    // SAFETY: 구조체는 0 으로 채운 유효한 출력 값이고 핸들은 열린 파일 핸들입니다.
    let mut basic: FILE_BASIC_INFO = unsafe { zeroed() };
    // SAFETY: 출력 버퍼는 API 가 요구하는 구조체 크기입니다.
    let ok = unsafe { GetFileInformationByHandleEx(handle, FileBasicInfo, std::ptr::from_mut(&mut basic).cast(), size_of::<FILE_BASIC_INFO>() as u32) != 0 };
    ok.then_some(basic.ChangeTime as u64)
}

/// 열린 핸들이 실제로 가리키는 파일의 최종 경로 (정션·심볼릭 링크를 따라간 뒤). 조회 실패는 None.
pub(crate) fn final_path_handle(handle: HANDLE) -> Option<String> {
    let mut buf = vec![0u16; 1024];
    loop {
        // SAFETY: 핸들은 열린 파일 핸들이고 버퍼 길이를 UTF-16 단위로 전달합니다.
        let n = unsafe { GetFinalPathNameByHandleW(handle, buf.as_mut_ptr(), buf.len() as u32, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS) } as usize;
        if n == 0 {
            return None;
        }
        if n < buf.len() {
            return Some(String::from_utf16_lossy(&buf[..n]));
        }
        buf.resize(n + 1, 0);
    }
}

pub fn final_path(file: &File) -> Option<String> {
    let mut buf = vec![0u16; 1024];
    loop {
        // SAFETY: 핸들은 살아 있는 File 의 것이고 버퍼 길이를 UTF-16 단위로 정확히 넘김.
        let n = unsafe { GetFinalPathNameByHandleW(file.as_raw_handle(), buf.as_mut_ptr(), buf.len() as u32, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS) } as usize;
        if n == 0 {
            return None;
        }

        if n < buf.len() {
            return Some(String::from_utf16_lossy(&buf[..n]));
        }

        buf.resize(n + 1, 0); // 모자라면 반환값이 NUL 을 포함한 필요한 길이
    }
}

/// 최종 경로가 정규화한 허용 폴더 가운데 하나 아래인가.
pub fn final_path_allowed(final_path: &str, normalized_roots: &[String]) -> bool {
    normalized_roots.iter().any(|root| is_under(final_path, root))
}

/// 모든 공유 모드로 읽기 전용으로 엽니다.
pub fn open_shared(path: &str) -> Result<File, SkipReason> {
    OpenOptions::new().read(true).share_mode(SHARE_ALL).open(path).map_err(|e| match e.raw_os_error() {
        Some(ERROR_SHARING_VIOLATION | ERROR_LOCK_VIOLATION) => SkipReason::SharingViolation,
        code => SkipReason::Open(code.unwrap_or(-1)),
    })
}

/// 복사 요청이 버퍼와 뷰 안에 드는지 FFI 호출 전에 확인합니다 (주소·길이 계산의 넘침 포함). 통과하면 (뷰 안 오프셋, 길이).
fn checked_touch_span(view_len: usize, buffer_len: usize, offset: u64, len: u64) -> Option<(usize, usize)> {
    let (offset, len) = (usize::try_from(offset).ok()?, usize::try_from(len).ok()?);
    let end = offset.checked_add(len)?;
    (len > 0 && len <= buffer_len && end <= view_len).then_some((offset, len))
}

/// 계획 파일의 범위 목록에 접근하는 Windows 쪽.
pub struct Mapper<'a> {
    set: &'a SetData,
    /// 정규화한 허용 폴더: 열린 핸들의 최종 경로를 이것과 대조합니다.
    roots: Vec<String>,
    sampler: Sampler,
    buffer: Vec<u8>,
    primed: bool,
}

impl<'a> Mapper<'a> {
    pub fn new(set: &'a SetData, normalized_roots: Vec<String>) -> Self {
        Self { set, roots: normalized_roots, sampler: Sampler::default(), buffer: vec![0; BUNDLE_BYTES as usize], primed: false }
    }
}

impl TouchBackend for Mapper<'_> {
    type Section = SectionHandle;
    type View = MappedView;

    fn open_section(&mut self, file_index: usize) -> Result<SectionHandle, SkipReason> {
        let expect = &self.set.files[file_index];
        // 호출한 쪽이 `plan_windows` 를 거치지 않아도 매핑을 유지할 수 없는 파일(`hold: false`)에는 섹션을 만들지 않음 (만들면 그 파일의 캐시가 버려짐).
        if !expect.hold {
            return Err(SkipReason::HoldNotAllowed);
        }

        let file = open_shared(&expect.path)?;
        match file_identity(&file) {
            Some((reference, length, mtime)) if reference == expect.file_ref && length == expect.length && mtime == expect.mtime_filetime => {}
            Some(_) => return Err(SkipReason::IdentityChanged),
            None => return Err(SkipReason::Open(-1)),
        }

        // 문자열 접두사만으로는 `..` 나 정션을 거쳐 허용 폴더 밖을 가리키는 파일을 거르지 못하므로, 열린 핸들의 최종 경로를 대조합니다.
        match final_path(&file) {
            Some(path) if final_path_allowed(&path, &self.roots) => {}
            Some(_) => return Err(SkipReason::OutsideRoots),
            None => return Err(SkipReason::Open(-1)),
        }

        // 섹션을 만들기 직전에 속성을 봅니다: 계획 파일의 `hold` 가 참이어도 파일이 그 뒤 스파스로 바뀌었을 수 있음.
        mapping_allowed(file_attributes(&file))?;

        // SAFETY: 핸들은 살아 있는 File 의 것이고 이름 없는 읽기 전용 섹션을 만듦.
        let section = unsafe { CreateFileMappingW(file.as_raw_handle(), std::ptr::null(), PAGE_READONLY, 0, 0, std::ptr::null()) };
        if section.is_null() {
            // SAFETY: 직전 호출의 오류 번호 읽기.
            return Err(SkipReason::Map(unsafe { GetLastError() } as i32));
        }

        // SAFETY: 방금 만든, 아직 아무도 갖지 않은 핸들을 소유 타입에 담음 (파일 핸들은 이 함수가 끝나며 닫힘).
        Ok(SectionHandle(unsafe { OwnedHandle::from_raw_handle(section) }))
    }

    fn map_view(&mut self, section: &SectionHandle, start: u64, len: u64) -> Result<MappedView, SkipReason> {
        if start % VIEW_GRANULARITY != 0 || len == 0 || usize::try_from(len).is_err() {
            return Err(SkipReason::Map(ERROR_INVALID_PARAMETER));
        }

        // SAFETY: 섹션은 살아 있는 소유 핸들이고 시작은 할당 단위의 배수.
        let base = unsafe { MapViewOfFile(section.0.as_raw_handle(), FILE_MAP_READ, (start >> 32) as u32, start as u32, len as usize) };
        if base.Value.is_null() {
            // SAFETY: 직전 호출의 오류 번호 읽기.
            return Err(SkipReason::Map(unsafe { GetLastError() } as i32));
        }

        Ok(MappedView { addr: base.Value as usize, len: len as usize })
    }

    fn touch(&mut self, view: &MappedView, offset_in_view: u64, len: u64) -> Option<f64> {
        let (offset, n) = checked_touch_span(view.len, self.buffer.len(), offset_in_view, len)?;
        let source = view.addr.checked_add(offset)?;
        let started = Instant::now();
        let mut got = 0usize;
        // SAFETY: 자기 프로세스의 의사 핸들로, 위에서 확인한 대로 뷰 안의 n 바이트를 n 바이트 이상인 버퍼로 복사함. 디스크 오류는 예외 대신 반환값으로 옴.
        let ok = unsafe { ReadProcessMemory(CURRENT_PROCESS, source as *const _, self.buffer.as_mut_ptr().cast(), n, &mut got) };
        (ok != 0 && got == n).then(|| started.elapsed().as_secs_f64() * 1000.0)
    }

    fn unmap(&mut self, view: MappedView) {
        drop(view);
    }

    fn hard_faults(&mut self) -> Option<u32> {
        if !self.primed {
            self.primed = true;
            let _ = self.sampler.own_hard_faults(); // 첫 조회는 버림: 조회 버퍼와 코드가 다시 올라오며 나는 읽기가 기준값 뒤 증가분에 들어가지 않게
        }

        self.sampler.own_hard_faults()
    }
}

/// 유지하고 있는 뷰들. 버려질 때 남은 뷰를 모두 해제합니다 (서비스가 끝나도 뷰는 운영체제가 거두지만 먼저 해제함).
#[derive(Default)]
pub struct HeldViews {
    views: Vec<HeldView<MappedView>>,
    released_ranges: Vec<Range>,
}

impl HeldViews {
    /// 등급이 높은 뷰가 앞, 낮은 뷰가 뒤에 오게 (같은 등급은 들어온 순서 그대로) 둡니다: 단계 해제는 뒤에서부터 풉니다.
    pub fn extend(&mut self, held: Vec<HeldView<MappedView>>) {
        self.views.extend(held);
        self.views.sort_by_key(|v| Reverse(v.grade));
    }

    /// 지정한 파일(범위 목록의 파일 번호)의 뷰만 해제하고, 해제한 매핑 바이트를 돌려줍니다.
    pub fn release_files(&mut self, files: &HashSet<usize>) -> u64 {
        let mut released = 0u64;
        self.views.retain(|v| {
            let drop_it = files.contains(&v.file);
            if drop_it {
                released += v.view.byte_len() as u64;
            }

            !drop_it
        });
        released
    }

    pub fn is_empty(&self) -> bool {
        self.views.is_empty()
    }

    pub fn view_count(&self) -> usize {
        self.views.len()
    }

    /// 유지 중인 뷰의 등급 범위 (낮은 쪽, 높은 쪽). 유지 중인 것이 없으면 None. 뷰는 등급이 높은 것부터 놓여 있음.
    pub fn grade_span(&self) -> Option<(u8, u8)> {
        Some((self.views.last()?.grade, self.views.first()?.grade))
    }

    /// 유지 중인 뷰가 실제로 매핑한 바이트 합 (작업 집합에 실제로 있는 양은 `working_set_bytes`).
    pub fn mapped_bytes(&self) -> u64 {
        self.views.iter().map(|v| v.view.byte_len() as u64).sum()
    }

    /// 유지 중인 뷰마다 접근한 묶음의 바이트 합.
    pub fn touched_bytes(&self) -> u64 {
        self.views.iter().map(|v| v.bytes).sum()
    }

    /// 지금 유지 중인 뷰가 실제로 접근한 파일 범위입니다.
    pub fn held_ranges(&self) -> Vec<Range> {
        self.views.iter().map(|v| Range { file: v.file, offset: v.file_offset.saturating_add(v.offset_in_view), length: v.bytes, grade: v.grade }).collect()
    }

    /// 뷰를 모두 풉니다 (뷰마다 소유 값이 버려지며 풀림).
    pub fn release_all(&mut self) {
        self.released_ranges.extend(self.views.drain(..).map(released_range));
    }

    pub fn take_released_ranges(&mut self) -> Vec<Range> {
        std::mem::take(&mut self.released_ranges)
    }

    /// 유지 중인 구간(접근한 묶음)의 페이지 가운데 지금 작업 집합에 있는 바이트. 뷰를 열어 둔 페이지도 메모리 압박에서 작업 집합에서 잘릴 수 있어 매핑한 양과 따로 잼 (5.5).
    /// 오래 걸릴 수 있으므로 뷰를 푸는 길에서는 부르지 않습니다.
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
            let first = (v.view.addr() as u64 + v.offset_in_view) & !(PAGE - 1);
            let last = v.view.addr() as u64 + v.offset_in_view + v.bytes;
            let mut page = first;
            while page < last {
                batch.push(Entry { address: page as usize, attributes: 0 });
                if batch.len() == CHUNK {
                    flush(&mut batch)?;
                }

                page += PAGE;
            }
        }

        flush(&mut batch)?;
        Some(total)
    }
}

impl Releasable for HeldViews {
    fn release_lowest(&mut self, bytes: u64, max_views: usize) -> u64 {
        let (mut released, mut count) = (0u64, 0usize);
        while released < bytes && count < max_views {
            let Some(v) = self.views.pop() else { break };
            released += v.view.byte_len() as u64;
            count += 1;
            self.released_ranges.push(released_range(v));
        }

        released
    }

    fn view_count(&self) -> usize {
        HeldViews::view_count(self)
    }

    fn is_empty(&self) -> bool {
        HeldViews::is_empty(self)
    }

    fn take_released_ranges(&mut self) -> Vec<Range> {
        HeldViews::take_released_ranges(self)
    }
}

fn released_range(view: HeldView<MappedView>) -> Range {
    Range { file: view.file, offset: view.file_offset.saturating_add(view.offset_in_view), length: view.bytes, grade: view.grade }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;
    use crate::plan::{normalize_path, Range, SetFile, SetSource};
    use crate::touch_walk::{plan_windows, walk, StopCheck, StopReason, WalkOptions};
    use std::io::Write;
    use std::path::PathBuf;
    use std::time::Duration;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("astercache_resident_map_{}_{}", tag, std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::canonicalize(&dir).unwrap() // 실행기의 임시 폴더는 8.3 짧은 경로일 수 있어 최종 경로와 맞춤
    }

    fn write_file(path: &std::path::Path, mib: u64) {
        let mut f = std::fs::File::create(path).unwrap();
        let chunk: Vec<u8> = (0..MIB as usize).map(|i| (i % 251) as u8).collect();
        for _ in 0..mib {
            f.write_all(&chunk).unwrap();
        }
    }

    fn set_for(path: &std::path::Path) -> SetData {
        let p = path.to_string_lossy().into_owned();
        let file = open_shared(&p).unwrap();
        let (file_ref, length, mtime_filetime) = file_identity(&file).unwrap();
        SetData {
            source: SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 0,
            cap_bytes: length,
            bytes: length,
            files: vec![SetFile { path: p, file_ref, length, mtime_filetime, in_roots: true, hold: true, change_time: None }],
            ranges: vec![Range { file: 0, offset: 0, length, grade: 0 }],
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            fingerprint: 0,
        }
    }

    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    #[test]
    fn r5_a_touch_request_is_checked_against_the_buffer_and_the_view_before_the_call() {
        assert_eq!(checked_touch_span(2 << 20, 1 << 20, 0, 1 << 20), Some((0, 1 << 20)));
        assert_eq!(checked_touch_span(2 << 20, 1 << 20, 1 << 20, 1 << 20), Some((1 << 20, 1 << 20)));
        assert_eq!(checked_touch_span(2 << 20, 1 << 20, 0, (1 << 20) + 1), None); // 뷰 안이어도 버퍼보다 큼
        assert_eq!(checked_touch_span(2 << 20, 1 << 20, (1 << 20) + 1, 1 << 20), None); // 뷰 밖으로 나감
        assert_eq!(checked_touch_span(2 << 20, 1 << 20, u64::MAX, 2), None); // 오프셋 + 길이가 넘침
        assert_eq!(checked_touch_span(2 << 20, 1 << 20, 0, 0), None);
        assert_eq!(checked_touch_span(0, 1 << 20, 0, 1), None);
    }

    #[test]
    fn r5_the_real_mapper_touches_a_real_file_and_the_held_views_cover_only_the_touched_bundles() {
        let dir = temp_dir("walk");
        let path = dir.join("a.bin");
        write_file(&path, 3);
        let set = set_for(&path);
        let mut mapper = Mapper::new(&set, vec![normalize_path(&dir.to_string_lossy())]);
        let opts = WalkOptions::unlimited(true, u64::MAX);
        let report = walk(&mut mapper, &plan_windows(&set), opts, &mut Never);
        assert_eq!((report.stop, report.touched_bytes, report.bundles), (StopReason::Completed, 3 * MIB, 3));
        let mut held = HeldViews::default();
        held.extend(report.held);
        assert_eq!(held.touched_bytes(), 3 * MIB);
        assert_eq!(held.mapped_bytes(), 3 * MIB); // 이어진 세 묶음이 뷰 하나, 1 MiB 단위가 64 KiB 정렬이라 덧붙은 영역이 없음
        assert!(held.working_set_bytes().is_some());
        drop(held);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r6_a_mapped_file_cannot_be_shrunk_until_the_views_are_released_and_the_release_is_prompt() {
        let dir = temp_dir("shrink");
        let path = dir.join("a.bin");
        write_file(&path, 2);
        let set = set_for(&path);
        let mut mapper = Mapper::new(&set, vec![normalize_path(&dir.to_string_lossy())]);
        let opts = WalkOptions::unlimited(true, u64::MAX);
        let mut held = HeldViews::default();
        held.extend(walk(&mut mapper, &plan_windows(&set), opts, &mut Never).held);
        let writer = OpenOptions::new().write(true).share_mode(SHARE_ALL).open(&path).unwrap();
        assert_eq!(writer.set_len(MIB).unwrap_err().raw_os_error(), Some(1224)); // ERROR_USER_MAPPED_FILE
        let started = Instant::now();
        held.release_all();
        assert!(started.elapsed() < Duration::from_secs(2));
        writer.set_len(MIB).unwrap();
        drop(writer);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r5_a_view_larger_than_the_copy_buffer_rejects_an_oversized_touch_instead_of_overflowing() {
        let dir = temp_dir("oversize");
        let path = dir.join("a.bin");
        write_file(&path, 3);
        let set = set_for(&path);
        let mut mapper = Mapper::new(&set, vec![normalize_path(&dir.to_string_lossy())]);
        let section = mapper.open_section(0).unwrap();
        let view = mapper.map_view(&section, 0, 2 * MIB).unwrap();
        assert!(mapper.touch(&view, 0, MIB).is_some());
        assert!(mapper.touch(&view, 0, 2 * MIB).is_none()); // 뷰 안이지만 1 MiB 버퍼보다 큼
        assert!(mapper.touch(&view, MIB + 1, MIB).is_none()); // 뷰 밖으로 나감
        assert!(matches!(mapper.map_view(&section, 4096, MIB), Err(SkipReason::Map(ERROR_INVALID_PARAMETER)))); // 64 KiB 정렬이 아님
        drop(view);
        drop(section);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r1_a_file_whose_final_path_leaves_the_allowed_folder_through_a_junction_is_skipped() {
        let base = temp_dir("junction");
        let (allowed, outside) = (base.join("allowed"), base.join("outside"));
        std::fs::create_dir_all(&allowed).unwrap();
        std::fs::create_dir_all(&outside).unwrap();
        write_file(&outside.join("real.bin"), 1);
        let link = allowed.join("link");
        let made = std::process::Command::new("cmd").args(["/C", "mklink", "/J"]).arg(&link).arg(&outside).output().unwrap();
        assert!(made.status.success(), "mklink /J failed: {}", String::from_utf8_lossy(&made.stdout));
        let through_link = link.join("real.bin");
        let set = set_for(&through_link);
        assert!(set.files[0].in_roots); // 문자열로는 허용 폴더 아래
        let roots = vec![normalize_path(&allowed.to_string_lossy())];
        let mut mapper = Mapper::new(&set, roots.clone());
        assert!(matches!(mapper.open_section(0), Err(SkipReason::OutsideRoots)));
        // 같은 파일을 정션 없이 허용 폴더 안에 두면 열림
        write_file(&allowed.join("inside.bin"), 1);
        let inside = set_for(&allowed.join("inside.bin"));
        assert!(Mapper::new(&inside, roots).open_section(0).is_ok());
        std::fs::remove_dir_all(base).unwrap();
    }

    #[test]
    fn r1_final_path_matching_accepts_only_paths_under_a_root() {
        let roots = vec![normalize_path("D:\\Games\\X")];
        assert!(final_path_allowed("\\\\?\\D:\\Games\\X\\data\\a.pak", &roots));
        assert!(!final_path_allowed("\\\\?\\D:\\Games\\X2\\a.pak", &roots));
        assert!(!final_path_allowed("\\\\?\\C:\\Windows\\a.pak", &roots));
        assert!(!final_path_allowed("\\\\?\\D:\\Games\\X\\a.pak", &[]));
    }

    /// 파일에 스파스 속성을 켭니다 (`FSCTL_SET_SPARSE`, 관리자 권한이 필요 없음).
    fn make_sparse(path: &std::path::Path) {
        use windows_sys::Win32::System::Ioctl::FSCTL_SET_SPARSE;
        use windows_sys::Win32::System::IO::DeviceIoControl;
        let file = OpenOptions::new().read(true).write(true).share_mode(SHARE_ALL).open(path).unwrap();
        let mut returned = 0u32;
        // SAFETY: 열린 파일 핸들과 유효한 출력 값. 입력 버퍼 없이 부르면 스파스 표시를 켬.
        let ok = unsafe { DeviceIoControl(file.as_raw_handle(), FSCTL_SET_SPARSE, std::ptr::null(), 0, std::ptr::null_mut(), 0, &mut returned, std::ptr::null_mut()) };
        assert!(ok != 0, "FSCTL_SET_SPARSE failed");
    }

    #[test]
    fn r5_open_section_itself_refuses_a_file_that_may_not_be_held_even_without_plan_windows() {
        let dir = temp_dir("holdflag");
        write_file(&dir.join("a.bin"), 1);
        let mut set = set_for(&dir.join("a.bin"));
        let roots = vec![normalize_path(&dir.to_string_lossy())];
        assert!(Mapper::new(&set, roots.clone()).open_section(0).is_ok());
        set.files[0].hold = false;
        assert_eq!(Mapper::new(&set, roots).open_section(0).err(), Some(SkipReason::HoldNotAllowed));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r5_only_a_known_non_sparse_attribute_set_allows_a_section() {
        assert_eq!(mapping_allowed(Some(0x20)), Ok(())); // ARCHIVE
        assert_eq!(mapping_allowed(Some(0x20 | FILE_ATTRIBUTE_SPARSE_FILE)), Err(SkipReason::Sparse));
        assert_eq!(mapping_allowed(None), Err(SkipReason::AttributesUnknown));
    }

    #[test]
    fn r5_a_sparse_file_gets_no_section_in_either_arm_and_a_regular_file_beside_it_still_does() {
        let dir = temp_dir("sparse");
        write_file(&dir.join("sparse.bin"), 2);
        write_file(&dir.join("plain.bin"), 2);
        make_sparse(&dir.join("sparse.bin"));
        let mut set = set_for(&dir.join("sparse.bin"));
        let plain = set_for(&dir.join("plain.bin"));
        set.files.push(plain.files[0].clone());
        set.ranges.push(Range { file: 1, offset: 0, length: 2 * MIB, grade: 0 });
        let roots = vec![normalize_path(&dir.to_string_lossy())];
        assert_eq!(Mapper::new(&set, roots.clone()).open_section(0).err(), Some(SkipReason::Sparse));
        for keep_views in [true, false] {
            let mut mapper = Mapper::new(&set, roots.clone());
            let report = walk(&mut mapper, &plan_windows(&set), WalkOptions::unlimited(keep_views, u64::MAX), &mut Never);
            assert_eq!(report.skipped.get(&0).copied(), Some(SkipReason::Sparse), "keep_views {keep_views}");
            assert_eq!(report.touched_bytes, 2 * MIB); // 일반 파일은 그대로 만짐
        }
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r6_staged_release_drops_the_lowest_grade_views_first_and_a_changed_file_drops_only_its_views() {
        let dir = temp_dir("staged");
        for name in ["a.bin", "b.bin", "c.bin"] {
            write_file(&dir.join(name), 2);
        }
        let mut set = set_for(&dir.join("a.bin"));
        for (i, name) in ["b.bin", "c.bin"].iter().enumerate() {
            set.files.push(set_for(&dir.join(name)).files[0].clone());
            set.ranges.push(Range { file: i + 1, offset: 0, length: 2 * MIB, grade: 0 });
        }
        set.ranges[0].grade = 7;
        set.ranges[1].grade = 3;
        set.ranges[2].grade = 5;
        let roots = vec![normalize_path(&dir.to_string_lossy())];
        let mut mapper = Mapper::new(&set, roots);
        let mut held = HeldViews::default();
        held.extend(walk(&mut mapper, &plan_windows(&set), WalkOptions::unlimited(true, u64::MAX), &mut Never).held);
        assert_eq!(held.mapped_bytes(), 6 * MIB);
        assert_eq!(held.grade_span(), Some((3, 7)));
        assert_eq!(held.release_lowest(MIB, usize::MAX), 2 * MIB); // 등급 3 (파일 b) 한 뷰가 먼저 풀림
        assert_eq!(held.take_released_ranges(), [Range { file: 1, offset: 0, length: 2 * MIB, grade: 3 }]);
        assert_eq!(held.grade_span(), Some((5, 7)));
        assert_eq!(held.mapped_bytes(), 4 * MIB);
        assert_eq!(held.release_files(&HashSet::from([0])), 2 * MIB); // 파일 a (등급 7) 만 풀림
        assert_eq!(held.mapped_bytes(), 2 * MIB);
        assert_eq!(Releasable::release_lowest(&mut held, u64::MAX, usize::MAX), 2 * MIB);
        assert!(held.is_empty());
        std::fs::remove_dir_all(dir).unwrap();
    }
}
