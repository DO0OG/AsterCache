//! 게임 중 캐시 유지에서 이전 플레이에 되풀이해 읽힌 범위와, 시작 때 캐시에 없어 제외된 범위가 나중에 캐시에 올라왔는지 다시 확인하는 규칙.
//!
//! 확인 한 번은 범위마다 4 KiB 표본 하나를 캐시에서만 읽는 것입니다 (캐시에 없으면 그 표본만 디스크로 감). 표본이 캐시에 있으면 범위 나머지를 64 KiB 씩 캐시에서 읽고,
//! 그러다 캐시에 없는 조각을 만나면 그 범위는 거기서 멈추고 다시 제외로 돌아갑니다 (그 조각 하나가 디스크로 감).
//! 확인 횟수는 제외 목록 항목이 아니라 확인을 시작한 원래 범위 (파일 번호, 시작 오프셋) 마다 세고, 미스는 표본 위치가 옮겨진 범위가 아니라 원래 범위로 제외 목록에 돌아가므로 횟수가 이어집니다.
//! 확인 때문에 디스크로 간 바이트의 플레이당 합계에도 상한 (`REPEAT_CHECK_DISK_CAP_BYTES`) 이 있고, 닿으면 확인만 멈춥니다 (게임 중 캐시 유지 전체는 멈추지 않음). 확인 회차는 다른 회차와 같은 작업 스레드·미스 시간 한도·하루 예산·플레이 요청 총량 상한을 거칩니다.
//! 표본이 읽는 쪽이 캐시에 올리므로 같은 위치를 다시 확인하면 거짓 적중이 납니다. 그래서 확인할 때마다 범위의 시작을 4 KiB 씩 앞으로 옮겨 아직 읽은 적 없는 쪽에서 표본을 잡습니다.

use crate::constants::{
    REPEAT_CHECK_DISK_CAP_BYTES, REPEAT_CHECK_INTERVAL_MS, REPEAT_CHECK_MAX_ATTEMPTS, REPEAT_CHECK_MAX_RANGES, REPEAT_CHECK_ROUND_BYTES, REPEAT_MIN_PIECE_BYTES, REPEAT_PROBE_STEP_BYTES,
};
use crate::plan::{Range, SetData};
use crate::reread_rules::SeqMap;
use std::collections::{BTreeMap, HashMap, HashSet};

/// 한 플레이의 확인 상태: 범위(파일 번호, 시작 오프셋)마다 확인한 횟수와 마지막 확인 회차의 시각, 진단 누계.
#[derive(Debug, Default)]
pub struct RepeatChecks {
    attempts: HashMap<(usize, u64), u32>,
    last_check_ms: Option<u64>,
    /// 확인 회차 수, 확인한 범위 수, 확인에서 적중해 후보로 돌아온 바이트.
    pub rounds: u32,
    pub ranges: u32,
    pub returned_bytes: u64,
    /// 되풀이 읽기 범위에서 고른 바이트의 합 (후보였던 바이트의 합은 따로 셈).
    pub kept_bytes: u64,
    pub candidate_bytes: u64,
    /// 진행 중인 확인 회차의 세대: 그 결과는 이어 읽을 구간 계산에 넣지 않습니다.
    pub in_flight_generation: Option<u64>,
    /// 진행 중인 확인 회차가 낸 (표본 위치를 옮긴 범위, 원래 범위): 결과의 미스를 원래 범위로 되돌리는 데 씁니다.
    issued: Vec<(Range, Range)>,
    /// 확인 회차들이 디스크로 요청한 바이트의 합 (플레이 누계).
    pub disk_bytes: u64,
}

impl RepeatChecks {
    /// 플레이를 시작할 때 간격의 기준 시각을 잡습니다 (이미 잡았으면 그대로).
    pub fn arm(&mut self, now_ms: u64) {
        self.last_check_ms.get_or_insert(now_ms);
    }

    /// 마지막 확인 회차에서 확인 간격이 지났는가.
    pub fn due(&self, now_ms: u64) -> bool {
        self.last_check_ms.is_some_and(|last| now_ms.saturating_sub(last) >= REPEAT_CHECK_INTERVAL_MS)
    }

    /// 확인할 범위를 고르고 (없으면 빈 목록, 간격 기준 시각은 그대로) 고른 범위의 확인 횟수를 올립니다.
    /// 순서: 아직 확인한 적 없는 되풀이 읽기 범위, 그다음 제외된 범위 (확인 횟수가 적은 것, 등급이 높은 것, 파일·오프셋 순).
    /// 확인 횟수가 상한에 닿았거나 표본 위치를 옮기고 남는 조각이 너무 작은 범위는 더 확인하지 않습니다.
    pub fn select(&mut self, set: &SetData, seqs: &SeqMap, excluded: &[Range], excluded_files: &HashSet<usize>, now_ms: u64) -> Vec<Range> {
        if self.disk_bytes >= REPEAT_CHECK_DISK_CAP_BYTES {
            return Vec::new(); // 확인이 디스크로 보낸 양이 상한에 닿음: 확인만 멈춤
        }
        self.issued.clear();
        let mut pool: Vec<(bool, u32, Range)> = Vec::new();
        for range in untried_repeat_pieces(set, seqs, excluded, excluded_files) {
            pool.push((false, self.attempts_of(&range), range));
        }
        let mut seen: HashSet<(usize, u64)> = HashSet::new();
        for range in excluded {
            let usable_file = set.files.get(range.file).is_some_and(|file| file.in_roots) && !excluded_files.contains(&range.file);
            if usable_file && seen.insert((range.file, range.offset)) {
                pool.push((true, self.attempts_of(range), *range));
            }
        }
        pool.retain(|(_, attempts, range)| *attempts < REPEAT_CHECK_MAX_ATTEMPTS && probe_of(range, *attempts).is_some());
        pool.sort_by_key(|(was_excluded, attempts, range)| (*was_excluded, *attempts, std::cmp::Reverse(range.grade), range.file, range.offset));

        let mut chosen = Vec::new();
        let mut bytes = 0u64;
        for (_, attempts, range) in pool {
            if chosen.len() >= REPEAT_CHECK_MAX_RANGES {
                break;
            }
            let Some(probe) = probe_of(&range, attempts) else { continue };
            if bytes.saturating_add(probe.length) > REPEAT_CHECK_ROUND_BYTES {
                continue;
            }
            bytes += probe.length;
            *self.attempts.entry((range.file, range.offset)).or_default() += 1;
            self.issued.push((probe, range));
            chosen.push(probe);
        }
        if !chosen.is_empty() {
            self.last_check_ms = Some(now_ms);
            self.rounds = self.rounds.saturating_add(1);
            self.ranges = self.ranges.saturating_add(chosen.len() as u32);
        }
        chosen
    }

    /// 확인 회차 결과의 미스·판정 보류 범위 (표본 위치를 옮긴 범위의 일부) 를 그것을 낸 원래 범위로 되돌립니다. 모르는 범위는 그대로 돌려줍니다.
    pub fn original_of(&self, missed: &Range) -> Range {
        self.issued.iter().find(|(probe, _)| probe.file == missed.file && probe.offset <= missed.offset && missed.offset < probe.offset + probe.length).map_or(*missed, |(_, original)| *original)
    }

    /// 확인 회차 결과를 정산합니다: 디스크로 요청한 바이트를 더하고 낸 범위 기록을 비웁니다.
    pub fn settle(&mut self, disk_bytes: u64) {
        self.disk_bytes = self.disk_bytes.saturating_add(disk_bytes);
        self.issued.clear();
    }

    fn attempts_of(&self, range: &Range) -> u32 {
        self.attempts.get(&(range.file, range.offset)).copied().unwrap_or(0)
    }
}

/// 확인 횟수 `attempts` 번째의 확인 범위: 시작을 `attempts` × 4 KiB 앞으로 옮긴 나머지 (남는 조각이 `REPEAT_MIN_PIECE_BYTES` 미만이면 None).
fn probe_of(range: &Range, attempts: u32) -> Option<Range> {
    let shift = REPEAT_PROBE_STEP_BYTES.checked_mul(u64::from(attempts))?;
    // 한 회차의 바이트 상한보다 긴 범위는 앞부분만 확인합니다 (적중하면 그 부분이 후보로 돌아오고 나머지는 새 제외 항목으로 남아 다음 확인 때 이어서 확인됨).
    let length = range.length.checked_sub(shift).filter(|length| *length >= REPEAT_MIN_PIECE_BYTES)?.min(REPEAT_CHECK_ROUND_BYTES);
    Some(Range { offset: range.offset + shift, length, ..*range })
}

/// 되풀이 읽기 범위 가운데 읽혀 순번을 받은 적 없고 제외되지도 않은 조각 (순번을 받은 적 없는 조각). 파일 표를 이은 복사본 (`SetData::with_repeat`) 에서만 나옵니다.
pub fn untried_repeat_pieces(set: &SetData, seqs: &SeqMap, excluded: &[Range], excluded_files: &HashSet<usize>) -> Vec<Range> {
    if !set.repeat.merged {
        return Vec::new();
    }
    let blocked = merged_by_file(excluded);
    let mut output = Vec::new();
    for range in &set.repeat.ranges {
        if excluded_files.contains(&range.file) || !set.files.get(range.file).is_some_and(|file| file.in_roots) {
            continue;
        }
        for piece in seqs.pieces(range.file, range.offset, range.length).into_iter().filter(|piece| piece.seq == 0) {
            if !overlaps(blocked.get(&range.file), piece.start, piece.end) && piece.end - piece.start >= REPEAT_MIN_PIECE_BYTES {
                output.push(Range { file: range.file, offset: piece.start, length: piece.end - piece.start, grade: range.grade });
            }
        }
    }
    output
}

/// 제외 목록에서 `hit` 와 겹치는 부분을 뺍니다 (캐시에 올라왔다고 확인된 범위가 후보로 돌아옴). 겹친 범위의 앞뒤 남는 부분은 제외된 채로 둡니다.
pub fn forget_hit(excluded: &mut Vec<Range>, hit: &Range) {
    let hit_end = hit.offset.saturating_add(hit.length);
    let mut kept = Vec::with_capacity(excluded.len() + 1);
    for range in excluded.drain(..) {
        let end = range.offset.saturating_add(range.length);
        if range.file != hit.file || end <= hit.offset || range.offset >= hit_end {
            kept.push(range);
            continue;
        }
        if range.offset < hit.offset {
            kept.push(Range { length: hit.offset - range.offset, ..range });
        }
        if end > hit_end {
            kept.push(Range { offset: hit_end, length: end - hit_end, ..range });
        }
    }
    *excluded = kept;
}

fn merged_by_file(ranges: &[Range]) -> HashMap<usize, Vec<(u64, u64)>> {
    let mut by_file: BTreeMap<usize, Vec<(u64, u64)>> = BTreeMap::new();
    for range in ranges {
        by_file.entry(range.file).or_default().push((range.offset, range.offset.saturating_add(range.length)));
    }
    by_file
        .into_iter()
        .map(|(file, mut spans)| {
            spans.sort_unstable();
            let mut merged: Vec<(u64, u64)> = Vec::new();
            for (start, end) in spans {
                match merged.last_mut() {
                    Some(last) if start <= last.1 => last.1 = last.1.max(end),
                    _ => merged.push((start, end)),
                }
            }
            (file, merged)
        })
        .collect()
}

fn overlaps(spans: Option<&Vec<(u64, u64)>>, start: u64, end: u64) -> bool {
    spans.is_some_and(|spans| {
        let after = spans.partition_point(|(span_start, _)| *span_start < end);
        after > 0 && spans[after - 1].1 > start
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;
    use crate::plan::{RepeatOnly, SetFile, SetSource};

    fn file() -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 64 * MIB, mtime_filetime: 0, in_roots: true, hold: false, change_time: None }
    }

    fn set(repeat: Vec<Range>) -> SetData {
        SetData {
            source: SetSource::LoadPhases,
            built_at_filetime: 0,
            plays: 1,
            cap_bytes: 0,
            bytes: 0,
            files: vec![file()],
            ranges: Vec::new(),
            match_ranges: Vec::new(),
            match_ranges_problem: None,
            idle: Default::default(),
            repeat: RepeatOnly { files: Vec::new(), ranges: repeat, problem: None, merged: true },
            fingerprint: 0,
        }
    }

    fn range(offset: u64, length: u64, grade: u8) -> Range {
        Range { file: 0, offset, length, grade }
    }

    #[test]
    fn forgetting_a_hit_removes_only_the_overlap_and_keeps_the_ends_excluded() {
        let mut excluded = vec![range(0, 4 * MIB, 7), Range { file: 1, ..range(0, MIB, 7) }];
        forget_hit(&mut excluded, &range(MIB, MIB, 7));
        assert_eq!(excluded, [range(0, MIB, 7), range(2 * MIB, 2 * MIB, 7), Range { file: 1, ..range(0, MIB, 7) }]);
        forget_hit(&mut excluded, &range(0, 8 * MIB, 7));
        assert_eq!(excluded, [Range { file: 1, ..range(0, MIB, 7) }], "다른 파일은 그대로");
    }

    #[test]
    fn a_check_moves_the_probe_forward_each_time_and_gives_up_after_the_attempt_limit() {
        let set = set(vec![]);
        let mut checks = RepeatChecks::default();
        let excluded = [range(0, MIB, 7)];
        let seqs = SeqMap::default();
        let mut starts = Vec::new();
        for turn in 0..5 {
            let chosen = checks.select(&set, &seqs, &excluded, &HashSet::new(), turn * REPEAT_CHECK_INTERVAL_MS);
            starts.extend(chosen.iter().map(|r| r.offset));
        }
        assert_eq!(starts, [0, 4096, 8192], "표본 위치를 4 KiB 씩 옮기고 3번까지만");
    }

    #[test]
    fn untried_repeat_pieces_come_first_and_excluded_or_tiny_ones_are_left_out() {
        let set = set(vec![range(0, MIB, 3), range(2 * MIB, MIB, 7), range(8 * MIB, 4096, 7)]);
        let mut checks = RepeatChecks::default();
        let seqs = SeqMap::default();
        let excluded = [range(0, MIB, 7), range(16 * MIB, MIB, 7)];
        let chosen = checks.select(&set, &seqs, &excluded, &HashSet::new(), 0);
        let starts: Vec<u64> = chosen.iter().map(|r| r.offset).collect();
        assert_eq!(starts, [2 * MIB, 0, 16 * MIB], "확인한 적 없는 되풀이 조각 (제외·작은 조각 빼고), 그다음 제외된 범위");
    }

    #[test]
    fn confirmed_pieces_are_not_checked_again_and_the_number_of_ranges_per_check_is_capped() {
        let mut seqs = SeqMap::default();
        seqs.assign_confirmed(0, 0, MIB, Some(crate::reread_rules::Confirm { reused_pages: 1, standby_pages: 1 }));
        let repeat: Vec<Range> = (0..40u64).map(|i| range(i * MIB, MIB, 7)).collect();
        let set = set(repeat);
        let mut checks = RepeatChecks::default();
        let chosen = checks.select(&set, &seqs, &[], &HashSet::new(), 0);
        assert!(chosen.iter().all(|r| r.offset >= MIB), "이미 확인된 조각은 다시 확인하지 않음");
        assert_eq!(chosen.len(), REPEAT_CHECK_MAX_RANGES);
        assert!(checks.due(REPEAT_CHECK_INTERVAL_MS) && !checks.due(REPEAT_CHECK_INTERVAL_MS - 1));
    }

    #[test]
    fn nothing_is_checked_for_a_set_without_the_merged_repeat_item_and_never_for_excluded_files() {
        let mut unmerged = set(vec![range(0, MIB, 7)]);
        unmerged.repeat.merged = false;
        assert!(untried_repeat_pieces(&unmerged, &SeqMap::default(), &[], &HashSet::new()).is_empty());
        let merged = set(vec![range(0, MIB, 7)]);
        assert!(untried_repeat_pieces(&merged, &SeqMap::default(), &[], &HashSet::from([0])).is_empty());
    }
}
