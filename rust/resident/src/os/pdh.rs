//! 성능 카운터(PDH)로 읽는 메모리 통계. 문서화된 Windows 기능이며 프로세스를 열지 않습니다.
//! 카운터 이름은 영어 이름(`PdhAddEnglishCounterW`)으로 추가해 Windows 표시 언어와 무관하게 동작합니다.

use super::wide;
use windows_sys::Win32::System::Performance::{PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData, PdhGetRawCounterValue, PdhOpenQueryW, PDH_RAW_COUNTER};

const PDH_OK: u32 = 0;
/// `PDH_CSTATUS_VALID_DATA` / `PDH_CSTATUS_NEW_DATA`: 이 두 값일 때만 원시 값을 믿습니다.
const VALID_DATA: u32 = 0;
const NEW_DATA: u32 = 1;

/// 카운터 여러 개를 한 번에 수집하는 질의. 같은 질의를 여러 스레드가 동시에 쓰지 않도록 부르는 쪽이 `Mutex` 로 감쌉니다.
pub struct PdhQuery {
    query: isize,
    counters: Vec<isize>,
}

impl PdhQuery {
    /// 영어 카운터 경로 목록으로 질의를 만듭니다. 하나라도 추가하지 못하면 None.
    pub fn open(paths: &[&str]) -> Option<PdhQuery> {
        let mut query = 0isize;
        // SAFETY: 데이터 원본은 null(실시간 데이터), 출력 값은 유효한 isize 입니다.
        if unsafe { PdhOpenQueryW(std::ptr::null(), 0, &mut query) } != PDH_OK {
            return None;
        }
        let mut opened = PdhQuery { query, counters: Vec::with_capacity(paths.len()) };
        for path in paths {
            let name = wide(path);
            let mut counter = 0isize;
            // SAFETY: 경로는 NUL 로 끝나는 UTF-16 이고 질의 핸들은 위에서 연 것입니다.
            if unsafe { PdhAddEnglishCounterW(opened.query, name.as_ptr(), 0, &mut counter) } != PDH_OK {
                return None; // Drop 이 질의를 닫음
            }
            opened.counters.push(counter);
        }
        Some(opened)
    }

    /// 지금 값을 수집해 카운터마다의 원시 값(`FirstValue`)을 돌려줍니다. 하나라도 실패하거나 유효하지 않으면 None.
    pub fn raw_values(&self) -> Option<Vec<i64>> {
        // SAFETY: 질의 핸들은 열려 있습니다.
        if unsafe { PdhCollectQueryData(self.query) } != PDH_OK {
            return None;
        }
        self.counters
            .iter()
            .map(|&counter| {
                let mut value =
                    PDH_RAW_COUNTER { CStatus: 0, TimeStamp: windows_sys::Win32::Foundation::FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 }, FirstValue: 0, SecondValue: 0, MultiCount: 0 };
                // SAFETY: 카운터 핸들은 이 질의의 것이고 출력 구조체는 유효합니다.
                let status = unsafe { PdhGetRawCounterValue(counter, std::ptr::null_mut(), &mut value) };
                (status == PDH_OK && matches!(value.CStatus, VALID_DATA | NEW_DATA)).then_some(value.FirstValue)
            })
            .collect()
    }
}

impl Drop for PdhQuery {
    fn drop(&mut self) {
        // SAFETY: `open` 에서 연 질의를 한 번 닫습니다 (카운터도 함께 정리됨).
        unsafe { PdhCloseQuery(self.query) };
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn memory_counters_can_be_opened_by_their_english_names_and_read() {
        let query = PdhQuery::open(&[r"\Memory\Available MBytes", r"\Memory\Pages Output/sec"]).expect("open counters");
        let values = query.raw_values().expect("raw values");
        assert_eq!(values.len(), 2);
        assert!(values[0] > 0, "가용 메모리(MiB)는 0 보다 큼");
        assert!(PdhQuery::open(&[r"\Memory\No Such Counter"]).is_none());
    }
}
