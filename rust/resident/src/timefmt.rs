//! FILETIME(1601-01-01 부터 100 ns) 을 UTC 날짜 문자열로 바꿉니다. 시각 크레이트를 쓰지 않으려고 직접 셈합니다.

const TICKS_PER_SEC: u64 = 10_000_000;
const SECS_PER_DAY: u64 = 86_400;
/// 1601-01-01 에서 1970-01-01 까지의 날 수.
const DAYS_1601_TO_1970: i64 = 134_774;

/// FILETIME 이 가리키는 UTC 날짜가 1601-01-01 부터 며칠째인지 (하루 읽기 예산의 날 구분).
pub fn day_number(filetime: u64) -> u64 {
    filetime / TICKS_PER_SEC / SECS_PER_DAY
}

/// `2026-12-02T09:08:07Z` 꼴.
pub fn utc_string(filetime: u64) -> String {
    let secs = filetime / TICKS_PER_SEC;
    let days = (secs / SECS_PER_DAY) as i64 - DAYS_1601_TO_1970;
    let rem = secs % SECS_PER_DAY;
    let (y, m, d) = civil_from_days(days);
    format!("{y:04}-{m:02}-{d:02}T{:02}:{:02}:{:02}Z", rem / 3600, rem % 3600 / 60, rem % 60)
}

// Howard Hinnant 의 civil_from_days: 1970-01-01 기준 날 수를 (년, 월, 일) 로.
fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let m = if mp < 10 { mp + 3 } else { mp - 9 } as u32;
    let y = yoe + era * 400 + i64::from(m <= 2);
    (y, m, d)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utc_string_matches_known_instants() {
        // 1970-01-01T00:00:00Z = 116444736000000000
        assert_eq!(utc_string(116_444_736_000_000_000), "1970-01-01T00:00:00Z");
        // 형식 문서 10절 예의 stamped_at_filetime
        assert_eq!(utc_string(134_090_208_000_000_000), "2025-12-01T00:00:00Z");
        assert_eq!(utc_string(0), "1601-01-01T00:00:00Z");
    }

    #[test]
    fn day_number_changes_at_midnight() {
        let midnight = 134_090_208_000_000_000 / 864_000_000_000 * 864_000_000_000;
        assert_eq!(day_number(midnight), day_number(midnight + 1));
        assert_eq!(day_number(midnight - 1) + 1, day_number(midnight));
    }
}
