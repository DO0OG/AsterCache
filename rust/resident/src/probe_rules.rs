//! 빠짐 확인(R-3)의 표본 고르기와 판정. 집합 전체에서 고르게 4 KiB 표본 64 개를 고르고 실제 읽기의 캐시 적중 여부로 판정합니다.

use crate::constants::PROBE_BYTES;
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

/// 표본마다 실제 읽기의 캐시 미스 여부로 빠진 몫을 셉니다. 실제로 본 표본이 전체의 절반(64개면 32개)에 못 미치면 None(모름):
/// 열지 못한 표본이 많을 때 일부만으로 다시 올리기를 정하지 않으려는 것입니다.
pub fn missing_ratio(samples: &[Option<bool>]) -> Option<f64> {
    let probed = samples.iter().flatten().count();
    let missing = samples.iter().flatten().filter(|missing| **missing).count();
    (probed > 0 && probed * 2 >= samples.len()).then(|| missing as f64 / probed as f64)
}

/// 실제로 본 표본이 충분하고 빠진 표본이 하나라도 있으면 올리기로 넘깁니다 (R-3).
/// 올리기는 캐시에 있는 블록을 디스크에서 다시 읽지 않으므로 드는 것은 빠진 블록의 읽기뿐이고, 몫이 작아도 첫 로딩에서 그 블록이 디스크 읽기가 됩니다.
pub fn needs_rewarm(ratio: Option<f64>) -> bool {
    ratio.is_some_and(|r| r > 0.0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::{Range, SetFile, SetSource};

    fn file(in_roots: bool) -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 1 << 40, mtime_filetime: 0, in_roots, hold: true }
    }

    fn set(ranges: Vec<Range>, files: Vec<SetFile>) -> SetData {
        let bytes = ranges.iter().map(|r| r.length).sum();
        SetData { source: SetSource::LoadPhases, built_at_filetime: 0, plays: 1, cap_bytes: bytes, bytes, files, ranges, match_ranges: Vec::new(), match_ranges_problem: None, fingerprint: 0 }
    }

    #[test]
    fn r3_samples_are_spread_over_the_whole_set() {
        let s = set(vec![Range { file: 0, offset: 0, length: 640 * 4096, grade: 0 }], vec![file(true)]);
        let picks = pick_samples(&s, 64);
        assert_eq!(picks.len(), 64);
        assert_eq!(picks[0].offset, 5 * 4096); // 첫 칸(10 블록)의 한가운데
        assert!(picks.windows(2).all(|w| w[1].offset > w[0].offset));
        assert!(picks[63].offset >= 630 * 4096);
        assert!(picks.iter().all(|p| p.length == 4096 && p.offset % 4096 == 0));
    }

    #[test]
    fn r3_samples_stay_inside_their_range_and_across_files() {
        let s = set(vec![Range { file: 0, offset: 8192, length: 100, grade: 0 }, Range { file: 1, offset: 4096, length: 8192, grade: 0 }], vec![file(true), file(true)]);
        for p in pick_samples(&s, 64) {
            let (start, end) = if p.file == 0 { (8192, 8292) } else { (4096, 12_288) };
            assert!(p.offset >= start && p.offset + p.length <= end, "{p:?}");
        }
    }

    #[test]
    fn r3_files_outside_the_allowed_roots_are_not_probed() {
        let s = set(vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }], vec![file(false), file(true)]);
        assert!(pick_samples(&s, 8).iter().all(|p| p.file == 1));
        let none = set(vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }], vec![file(false)]);
        assert!(pick_samples(&none, 8).is_empty());
    }

    #[test]
    fn r3_missing_ratio_counts_cache_miss_samples() {
        let mut f: Vec<Option<bool>> = vec![Some(false); 64];
        assert_eq!(missing_ratio(&f), Some(0.0));
        f[3] = Some(true);
        f[4] = Some(true);
        assert_eq!(missing_ratio(&f), Some(2.0 / 64.0));
        f[5] = None; // 열 수 없는 표본은 세지 않음
        assert_eq!(missing_ratio(&f), Some(2.0 / 63.0));
        assert_eq!(missing_ratio(&[None, None]), None);
        assert_eq!(missing_ratio(&[]), None);
        // 실제로 본 표본이 절반(32개)에 못 미치면 모름: 63개를 못 열고 하나만 적중해도 0% 라고 하지 않음
        let mut few: Vec<Option<bool>> = vec![None; 64];
        few[0] = Some(false);
        assert_eq!(missing_ratio(&few), None);
        few[..31].fill(Some(true));
        assert_eq!(missing_ratio(&few), None);
        few[31] = Some(true);
        assert_eq!(missing_ratio(&few), Some(1.0));
    }

    #[test]
    fn r3_rewarm_when_any_seen_sample_is_missing_and_at_least_half_were_seen() {
        assert!(!needs_rewarm(Some(0.0)));
        assert!(!needs_rewarm(None));
        let mut f: Vec<Option<bool>> = vec![Some(false); 64];
        assert!(!needs_rewarm(missing_ratio(&f)));
        f[5] = Some(true);
        assert!(needs_rewarm(missing_ratio(&f)), "빠진 표본 하나로 올리기 요청");
        // 본 표본이 절반(32개) 미만이면 빠진 표본이 있어도 요청하지 않음
        let mut few: Vec<Option<bool>> = vec![None; 64];
        few[..31].fill(Some(true));
        assert!(!needs_rewarm(missing_ratio(&few)));
        few[31] = Some(true);
        assert!(needs_rewarm(missing_ratio(&few)));
    }

    #[test]
    fn r3_a_probe_that_keeps_finding_misses_costs_only_the_missing_blocks_and_one_round_per_ten_minutes() {
        // 올리기가 끝까지 갔는데 다음 확인에서도 빠짐이 나오는 경우(건너뛴 파일 등)의 하루 최대 읽기: 회차마다 빠진 표본 64개 전부가 64 KiB 씩.
        let rounds_per_day = 24 * 60 * 60_000 / crate::constants::PROBE_EVERY_MS;
        let worst_per_game = rounds_per_day * crate::constants::PROBE_SAMPLES as u64 * crate::constants::PROBE_MISS_COST_BYTES;
        assert!(worst_per_game < 1024 * crate::constants::MIB, "하루 {worst_per_game} 바이트");
    }
}
