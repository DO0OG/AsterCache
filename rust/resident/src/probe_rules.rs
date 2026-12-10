//! 캐시 점검(R-3)의 표본 고르기와 판정. 범위 목록 전체에서 고르게 4 KiB 표본 64 개를 고르고 실제 읽기의 캐시 적중 여부로 판정합니다.

use crate::constants::PROBE_BYTES;
use crate::plan::SetData;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Sample {
    pub file: usize,
    pub offset: u64,
    pub length: u64,
}

/// 칸 번호와 점검 회차 값으로 정하는 64비트 값(SplitMix64): 같은 입력은 같은 값이고, 회차 값이 다르면 칸 안의 위치가 달라집니다.
fn position_mix(round: u64, cell: u64) -> u64 {
    let mut z = round.wrapping_mul(0x9E37_79B9_7F4A_7C15).wrapping_add(cell.wrapping_add(1).wrapping_mul(0xD1B5_4A32_D192_ED03));
    z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    z ^ (z >> 31)
}

/// 범위 목록의 범위(`allowed_roots` 안의 파일만)를 이어 붙인 누적 바이트를 `count` 등분한 칸마다 표본 하나씩.
/// 칸 안의 위치는 점검 회차 값(`round`)과 칸 번호로 정해서 회차마다 달라지게 합니다: 위치가 늘 같으면 한 번 점검으로 캐시에 들어온 자리만 다시 읽어, 범위 목록의 나머지가 캐시에 없어도 캐시 미스 0% 로 나옵니다.
/// 같은 `round` 에는 같은 결과를 냅니다. 표본은 범위 안에서 4 KiB 경계로 내려 잡고 범위 끝을 넘지 않습니다.
pub fn pick_samples(set: &SetData, count: usize, round: u64) -> Vec<Sample> {
    let usable: Vec<_> = set.ranges.iter().filter(|r| set.files[r.file].in_roots).collect();
    let total: u64 = usable.iter().map(|r| r.length).sum();
    if total == 0 || count == 0 {
        return Vec::new();
    }

    let mut picks = Vec::with_capacity(count);
    let (mut before, mut index) = (0u64, 0usize);
    for i in 0..count {
        let cell_start = (i as u128 * total as u128 / count as u128) as u64;
        let cell_end = ((i as u128 + 1) * total as u128 / count as u128) as u64;
        let target = cell_start + position_mix(round, i as u64) % cell_end.saturating_sub(cell_start).max(1);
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

/// 표본마다 실제 읽기의 캐시 미스 여부로 캐시 미스 비율을 셉니다. 실제로 본 표본이 전체의 절반(64개면 32개)에 못 미치면 None(모름):
/// 열지 못한 표본이 많을 때 일부만으로 재예열을 정하지 않으려는 것입니다.
pub fn missing_ratio(samples: &[Option<bool>]) -> Option<f64> {
    let probed = samples.iter().flatten().count();
    let missing = samples.iter().flatten().filter(|missing| **missing).count();
    (probed > 0 && probed * 2 >= samples.len()).then(|| missing as f64 / probed as f64)
}

/// 실제로 본 표본이 충분하고 캐시에 없는 표본이 하나라도 있으면 예열로 넘깁니다 (R-3).
/// 예열은 캐시에 있는 블록을 디스크에서 다시 읽지 않으므로 드는 것은 캐시에 없는 블록의 읽기뿐이고, 비율이 작아도 첫 로딩에서 그 블록이 디스크 읽기가 됩니다.
pub fn needs_rewarm(ratio: Option<f64>) -> bool {
    ratio.is_some_and(|r| r > 0.0)
}

/// 예열이 끝까지 갔는데 디스크에서 읽은 것이 없었는가: 캐시에 없는 표본이 예열이 읽을 수 없는 곳에 있어 반복해도 나아지지 않는 경우입니다.
pub fn lift_gained_nothing(completed: bool, disk_read_bytes: u64) -> bool {
    completed && disk_read_bytes == 0
}

/// 점검이 예열 요청을 내도 되는가: 효과 없이 끝난 예열 뒤의 일시 중지(`pause_until_ms`)이 끝났을 때.
pub fn probe_may_request_lift(pause_until_ms: Option<u64>, now_ms: u64) -> bool {
    pause_until_ms.map_or(true, |until| now_ms >= until)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::plan::{Range, SetFile, SetSource};

    fn file(in_roots: bool) -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 1 << 40, mtime_filetime: 0, in_roots, hold: true, change_time: None }
    }

    fn set(ranges: Vec<Range>, files: Vec<SetFile>) -> SetData {
        let bytes = ranges.iter().map(|r| r.length).sum();
        SetData {
            source: SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 1,
            cap_bytes: bytes,
            bytes,
            files,
            ranges,
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: Default::default(),
            fingerprint: 0,
        }
    }

    #[test]
    fn r3_samples_are_spread_over_the_whole_set() {
        let s = set(vec![Range { file: 0, offset: 0, length: 640 * 4096, grade: 0 }], vec![file(true)]);
        for round in [0, 1, 99] {
            let picks = pick_samples(&s, 64, round);
            assert_eq!(picks.len(), 64);
            for (i, p) in picks.iter().enumerate() {
                // 칸마다 10 블록 중 하나: 칸의 경계를 넘지 않음
                assert!(p.offset >= i as u64 * 10 * 4096 && p.offset < (i as u64 + 1) * 10 * 4096, "round {round} cell {i}: {p:?}");
            }
            assert!(picks.windows(2).all(|w| w[1].offset > w[0].offset));
            assert!(picks.iter().all(|p| p.length == 4096 && p.offset % 4096 == 0));
        }
    }

    #[test]
    fn r3_the_same_round_value_gives_the_same_samples_and_another_value_moves_them() {
        let s = set(vec![Range { file: 0, offset: 0, length: 640 * 4096, grade: 0 }], vec![file(true)]);
        assert_eq!(pick_samples(&s, 64, 7), pick_samples(&s, 64, 7));
        let (a, b) = (pick_samples(&s, 64, 7), pick_samples(&s, 64, 8));
        assert!(a.iter().zip(&b).filter(|(x, y)| x.offset != y.offset).count() >= 32, "다음 회차는 대부분의 칸에서 다른 자리를 봄");
    }

    #[test]
    fn r3_many_rounds_visit_many_different_places_in_a_cell() {
        let s = set(vec![Range { file: 0, offset: 0, length: 640 * 4096, grade: 0 }], vec![file(true)]);
        for cell in [0usize, 31, 63] {
            let places: std::collections::HashSet<u64> = (0..16).map(|round| pick_samples(&s, 64, round)[cell].offset).collect();
            assert!(places.len() >= 6, "칸 {cell}: 16회차에 {}곳", places.len());
        }
    }

    #[test]
    fn r3_a_cell_with_a_single_block_and_a_set_smaller_than_the_sample_count_still_work() {
        let one = set(vec![Range { file: 0, offset: 4096, length: 64 * 4096, grade: 0 }], vec![file(true)]); // 칸마다 4 KiB 하나
        for round in 0..4 {
            let picks = pick_samples(&one, 64, round);
            assert!(picks.iter().enumerate().all(|(i, p)| p.offset == 4096 + i as u64 * 4096 && p.length == 4096));
        }
        let tiny = set(vec![Range { file: 0, offset: 8192, length: 100, grade: 0 }], vec![file(true)]);
        let picks = pick_samples(&tiny, 64, 3);
        assert_eq!(picks.len(), 64);
        assert!(picks.iter().all(|p| p.offset == 8192 && p.length == 100));
    }

    #[test]
    fn r3_samples_stay_inside_their_range_and_across_files() {
        let s = set(vec![Range { file: 0, offset: 8192, length: 100, grade: 0 }, Range { file: 1, offset: 4096, length: 8192, grade: 0 }], vec![file(true), file(true)]);
        for p in pick_samples(&s, 64, 5) {
            let (start, end) = if p.file == 0 { (8192, 8292) } else { (4096, 12_288) };
            assert!(p.offset >= start && p.offset + p.length <= end, "{p:?}");
        }
    }

    #[test]
    fn r3_files_outside_the_allowed_roots_are_not_probed() {
        let s = set(vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }, Range { file: 1, offset: 0, length: 4096, grade: 0 }], vec![file(false), file(true)]);
        assert!(pick_samples(&s, 8, 0).iter().all(|p| p.file == 1));
        let none = set(vec![Range { file: 0, offset: 0, length: 4096, grade: 0 }], vec![file(false)]);
        assert!(pick_samples(&none, 8, 0).is_empty());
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
        // 본 표본이 절반(32개) 미만이면 캐시에 없는 표본이 있어도 요청하지 않음
        let mut few: Vec<Option<bool>> = vec![None; 64];
        few[..31].fill(Some(true));
        assert!(!needs_rewarm(missing_ratio(&few)));
        few[31] = Some(true);
        assert!(needs_rewarm(missing_ratio(&few)));
    }

    #[test]
    fn a_lift_that_read_nothing_pauses_probe_requests_for_an_hour() {
        use crate::constants::NO_GAIN_LIFT_PAUSE_MS;
        assert!(lift_gained_nothing(true, 0));
        assert!(!lift_gained_nothing(true, 1), "디스크에서 읽은 올리기는 쉼을 만들지 않음");
        assert!(!lift_gained_nothing(false, 0), "중간에 멈춘 올리기도 쉼을 만들지 않음");
        let until = 1_000 + NO_GAIN_LIFT_PAUSE_MS;
        assert!(!probe_may_request_lift(Some(until), 1_000));
        assert!(!probe_may_request_lift(Some(until), until - 1));
        assert!(probe_may_request_lift(Some(until), until), "60분 뒤에는 냄");
        assert!(probe_may_request_lift(None, 0), "쉼이 없으면 냄 (새 세대·런처 신호가 쉼을 지운 경우 포함)");
    }
}
