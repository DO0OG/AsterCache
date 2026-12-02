//! 빠짐 확인(R-3)의 표본 고르기와 판정. `KeepProbe`·`StandbyTouch.Probe` 의 방식(목록 전체에서 고르게 고른 곳을 만져 하드 폴트로 판정)을 옮겼고,
//! 표본은 4 KiB 64 개입니다. 순수 코드입니다.

use crate::constants::{MISS_RATIO_LIMIT, PROBE_BYTES, PROBE_MISS_FAULTS};
use crate::plan::SetData;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Sample {
    pub file: usize,
    pub offset: u64,
    pub length: u64,
}

/// 집합의 범위(`allowed_roots` 안의 파일만)를 이어 붙인 누적 바이트를 `count` 등분한 칸의 한가운데에서 표본 하나씩.
/// 표본은 범위 안에서 4 KiB 경계로 내려 잡고 범위 끝을 넘지 않습니다.
pub fn pick_samples(set: &SetData, count: usize) -> Vec<Sample> {
    let usable: Vec<_> = set.ranges.iter().filter(|r| set.files[r.file].in_roots).collect();
    let total: u64 = usable.iter().map(|r| r.length).sum();
    if total == 0 || count == 0 {
        return Vec::new();
    }

    let mut picks = Vec::with_capacity(count);
    let (mut before, mut index) = (0u64, 0usize);
    for i in 0..count {
        let target = ((i as f64 + 0.5) * total as f64 / count as f64) as u64;
        while index + 1 < usable.len() && before + usable[index].length <= target {
            before += usable[index].length;
            index += 1;
        }

        let r = usable[index];
        let into = target.saturating_sub(before).min(r.length - 1);
        let start = r.offset + (into & !(PROBE_BYTES - 1));
        picks.push(Sample { file: r.file, offset: start, length: PROBE_BYTES.min(r.offset + r.length - start) });
    }

    picks
}

/// 표본마다 만지는 동안 늘어난 하드 폴트 수 (열 수 없거나 조회 실패면 None) 로 빠진 몫을 셈합니다. 판정된 표본이 하나도 없으면 None.
pub fn missing_ratio(faults: &[Option<u32>]) -> Option<f64> {
    let probed = faults.iter().flatten().count();
    let missing = faults.iter().flatten().filter(|f| **f >= PROBE_MISS_FAULTS).count();
    (probed > 0).then(|| missing as f64 / probed as f64)
}

/// 빠진 몫이 10% 를 넘으면 올리기로 넘깁니다 (R-3).
pub fn needs_rewarm(ratio: Option<f64>) -> bool {
    ratio.is_some_and(|r| r > MISS_RATIO_LIMIT)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::{Range, SetFile};

    fn file(in_roots: bool) -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 1 << 40, mtime_filetime: 0, in_roots }
    }

    fn set(ranges: Vec<Range>, files: Vec<SetFile>) -> SetData {
        let bytes = ranges.iter().map(|r| r.length).sum();
        SetData { built_at_filetime: 0, plays: 1, cap_bytes: bytes, bytes, files, ranges, fingerprint: 0 }
    }

    #[test]
    fn r3_samples_are_spread_over_the_whole_set() {
        let s = set(vec![Range { file: 0, offset: 0, length: 640 * 4096 }], vec![file(true)]);
        let picks = pick_samples(&s, 64);
        assert_eq!(picks.len(), 64);
        assert_eq!(picks[0].offset, 5 * 4096); // 첫 칸(10 블록)의 한가운데
        assert!(picks.windows(2).all(|w| w[1].offset > w[0].offset));
        assert!(picks[63].offset >= 630 * 4096);
        assert!(picks.iter().all(|p| p.length == 4096 && p.offset % 4096 == 0));
    }

    #[test]
    fn r3_samples_stay_inside_their_range_and_across_files() {
        let s = set(vec![Range { file: 0, offset: 8192, length: 100 }, Range { file: 1, offset: 4096, length: 8192 }], vec![file(true), file(true)]);
        for p in pick_samples(&s, 64) {
            let (start, end) = if p.file == 0 { (8192, 8292) } else { (4096, 12_288) };
            assert!(p.offset >= start && p.offset + p.length <= end, "{p:?}");
        }
    }

    #[test]
    fn r3_files_outside_the_allowed_roots_are_not_probed() {
        let s = set(vec![Range { file: 0, offset: 0, length: 4096 }, Range { file: 1, offset: 0, length: 4096 }], vec![file(false), file(true)]);
        assert!(pick_samples(&s, 8).iter().all(|p| p.file == 1));
        let none = set(vec![Range { file: 0, offset: 0, length: 4096 }], vec![file(false)]);
        assert!(pick_samples(&none, 8).is_empty());
    }

    #[test]
    fn r3_missing_ratio_counts_samples_with_hard_faults() {
        let mut f: Vec<Option<u32>> = vec![Some(0); 64];
        assert_eq!(missing_ratio(&f), Some(0.0));
        f[3] = Some(1);
        f[4] = Some(5);
        assert_eq!(missing_ratio(&f), Some(2.0 / 64.0));
        f[5] = None; // 열 수 없는 표본은 세지 않음
        assert_eq!(missing_ratio(&f), Some(2.0 / 63.0));
        assert_eq!(missing_ratio(&[None, None]), None);
        assert_eq!(missing_ratio(&[]), None);
    }

    #[test]
    fn r3_rewarm_only_above_10_percent_missing() {
        assert!(!needs_rewarm(Some(0.10)));
        assert!(needs_rewarm(Some(0.11)));
        assert!(!needs_rewarm(None));
        let mut f: Vec<Option<u32>> = vec![Some(0); 64];
        f[..6].fill(Some(2));
        assert!(!needs_rewarm(missing_ratio(&f))); // 6/64 = 9.4%
        f[6] = Some(2);
        assert!(needs_rewarm(missing_ratio(&f))); // 7/64 = 10.9%
    }
}
