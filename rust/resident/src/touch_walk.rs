//! 집합을 1 MiB 이하 묶음으로 물리 위치 순서로 만지는 걸음 (R-2·R-4·R-5, 5.1).
//! 만지기가 운영체제에서 하는 일(열기·매핑·읽기·하드 폴트 수 조회)은 `TouchBackend` 로 받고, 이 모듈은 순서·멈춤·예산 규칙만 가집니다.
//!
//! 올리기도 같은 걸음입니다: 메모리에 없는 묶음을 만지면 페이지 폴트로 읽히고, 그 양은 하드 폴트 수로 어림해 예산에 넣습니다.

use crate::constants::{BUNDLE_BYTES, FAULT_READ_BYTES};
use crate::plan::SetData;
use crate::probe_rules::Sample;
use crate::refresh_rules::bundle_missing_exceeds_limit;
use std::collections::{BTreeMap, HashSet};
use std::time::Instant;

/// 뷰 하나가 덮는 주소 폭의 상한 (StandbyTouch.ViewBytes) 과 뷰 시작의 할당 단위.
pub const VIEW_BYTES: u64 = 64 << 20;
pub const VIEW_GRANULARITY: u64 = 64 << 10;

/// 같은 파일에서 바로 이어지는 범위들을 뷰 하나(`start..end`)로 묶은 것.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Window {
    pub file: usize,
    /// 할당 단위로 내린 뷰 시작.
    pub start: u64,
    pub end: u64,
    /// 만질 묶음 (파일 안 오프셋, 길이). 하나가 BUNDLE_BYTES 이하이고 집합의 순서 그대로.
    pub bundles: Vec<(u64, u64)>,
}

/// 집합의 범위를 순서대로 뷰 단위로 묶습니다. `allowed_roots` 밖 파일은 뺍니다 (건너뜀은 호출한 쪽이 따로 셈).
pub fn plan_windows(set: &SetData) -> Vec<Window> {
    let mut windows: Vec<Window> = Vec::new();
    for r in set.ranges.iter().filter(|r| set.files[r.file].in_roots) {
        let start = r.offset & !(VIEW_GRANULARITY - 1);
        let end = r.offset + r.length;
        let bundles = split_bundles(r.offset, r.length);
        match windows.last_mut() {
            Some(w) if w.file == r.file && end.max(w.end) - start.min(w.start) <= VIEW_BYTES => {
                w.start = w.start.min(start);
                w.end = w.end.max(end);
                w.bundles.extend(bundles);
            }
            _ => windows.push(Window { file: r.file, start, end, bundles }),
        }
    }

    windows
}

fn split_bundles(offset: u64, length: u64) -> Vec<(u64, u64)> {
    (0..length.div_ceil(BUNDLE_BYTES)).map(|i| (offset + i * BUNDLE_BYTES, BUNDLE_BYTES.min(length - i * BUNDLE_BYTES))).collect()
}

#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
pub enum SkipReason {
    /// 파일이 없거나 열 수 없음 (오류 번호).
    Open(i32),
    /// 열 때 공유 위반.
    SharingViolation,
    /// 파일 ID·길이·수정 시각이 지시 파일과 다름.
    IdentityChanged,
    /// 섹션 만들기나 뷰 매핑 실패 (오류 번호).
    Map(i32),
}

impl SkipReason {
    pub fn label(&self) -> &'static str {
        match self {
            SkipReason::Open(_) => "open_failed",
            SkipReason::SharingViolation => "sharing_violation",
            SkipReason::IdentityChanged => "identity_changed",
            SkipReason::Map(_) => "map_failed",
        }
    }
}

/// 걸음이 멈춘 까닭.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StopReason {
    Completed,
    /// 게임 프로세스 읽기 누계(캐시 적중 포함)가 최근 5초에 80 MiB 를 넘음.
    GameReadRate,
    LowMemory,
    Deadline,
    GameStarted,
    /// 걸음 도중 그 게임이 끝남.
    GameEnded,
    Overlap,
    DiskBusy,
    ServiceStopping,
    PlanIdle,
    /// 새로 고침에서 묶음의 빠진 몫이 10% 를 넘음: 올리기로 넘김.
    MissLimit,
    /// 읽기 예산(하루 상한이나 이번 허용량)을 다 씀.
    BudgetExhausted,
    /// 하드 폴트 수를 읽을 수 없어 읽은 양을 가릴 수 없음.
    FaultCountUnavailable,
}

impl StopReason {
    pub fn label(self) -> &'static str {
        match self {
            StopReason::Completed => "completed",
            StopReason::GameReadRate => "game_process_read_total_over_80MiB_in_5s_(cache_hits_included)",
            StopReason::LowMemory => "low_available_memory",
            StopReason::Deadline => "deadline",
            StopReason::GameStarted => "game_started",
            StopReason::GameEnded => "game_ended",
            StopReason::Overlap => "overlap",
            StopReason::DiskBusy => "disk_busy",
            StopReason::ServiceStopping => "service_stopping",
            StopReason::PlanIdle => "plan_idle",
            StopReason::MissLimit => "bundle_missing_over_10_percent",
            StopReason::BudgetExhausted => "read_budget_exhausted",
            StopReason::FaultCountUnavailable => "fault_count_unavailable",
        }
    }
}

/// 운영체제 쪽이 하는 일 (시험은 가짜로 바꿈).
pub trait TouchBackend {
    /// 뷰의 번호 (`unmap` 에 되돌림).
    type View: Copy;

    /// 파일을 열어 신원을 대조하고 `[start, end)` 를 읽기 전용 뷰로 매핑합니다. 파일 핸들은 바로 닫습니다.
    fn map_window(&mut self, w: &Window) -> Result<Self::View, SkipReason>;

    /// 뷰 안 `[offset, offset + len)` (뷰 시작 기준) 를 읽어 작업 집합에 올립니다. 읽을 수 없으면 false.
    fn touch(&mut self, view: Self::View, offset_in_view: u64, len: u64) -> bool;

    fn unmap(&mut self, view: Self::View);

    /// 이 프로세스의 하드 폴트 수 누계 (조회 실패는 None).
    fn hard_faults(&mut self) -> Option<u32>;
}

/// 묶음을 시작하기 전마다 불러 멈출지 묻습니다 (프로세스 표본·가용 메모리·기한·취소 신호는 호출한 쪽이 봄).
pub trait StopCheck {
    fn should_stop(&mut self, touched_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason>;
}

#[derive(Debug, Clone, Copy)]
pub struct WalkOptions {
    /// 만진 뷰를 풀지 않고 쥠 (매핑 유지 팔).
    pub keep_views: bool,
    /// 읽기로 어림한 양이 이 값을 넘으면 멈춤.
    pub read_budget_bytes: u64,
    /// 묶음의 빠진 몫이 10% 를 넘으면 멈춤 (새로 고침).
    pub stop_on_miss: bool,
}

#[derive(Debug)]
pub struct HeldView<V> {
    pub view: V,
    pub file: usize,
    pub bytes: u64,
    /// 만진 묶음의 (뷰 안 오프셋, 길이): 작업 집합에 실제로 남은 몫을 이 구간만 셈하려고 둠.
    pub spans: Vec<(u64, u64)>,
}

#[derive(Debug)]
pub struct WalkReport<V> {
    pub stop: StopReason,
    pub touched_bytes: u64,
    pub bundles: u64,
    pub hard_faults: u64,
    /// 하드 폴트 수로 어림한 읽은 양 (묶음마다 `min(폴트 수 × 64 KiB, 묶음 크기)` 를 더함).
    pub est_read_bytes: u64,
    pub read_errors: u32,
    pub skipped: BTreeMap<usize, SkipReason>,
    pub held: Vec<HeldView<V>>,
    pub seconds: f64,
}

pub fn estimate_read_bytes(fault_delta: u32, bundle_bytes: u64) -> u64 {
    (u64::from(fault_delta) * FAULT_READ_BYTES).min(bundle_bytes)
}

/// 창을 순서대로 만집니다. 멈춘 뒤에는 새 묶음을 시작하지 않고, 만지지 못한 나머지는 쥐지 않습니다 (5.1).
pub fn walk<B: TouchBackend>(backend: &mut B, windows: &[Window], opts: WalkOptions, stop: &mut dyn StopCheck) -> WalkReport<B::View> {
    let started = Instant::now();
    let mut report =
        WalkReport { stop: StopReason::Completed, touched_bytes: 0, bundles: 0, hard_faults: 0, est_read_bytes: 0, read_errors: 0, skipped: BTreeMap::new(), held: Vec::new(), seconds: 0.0 };
    let mut bad_files: HashSet<usize> = HashSet::new();
    let mut faults_before = backend.hard_faults();
    if faults_before.is_none() {
        report.stop = StopReason::FaultCountUnavailable;
    }

    for w in windows {
        if report.stop != StopReason::Completed {
            break;
        }

        if bad_files.contains(&w.file) {
            continue;
        }

        let view = match backend.map_window(w) {
            Ok(v) => v,
            Err(why) => {
                bad_files.insert(w.file);
                report.skipped.entry(w.file).or_insert(why);
                continue;
            }
        };

        let mut touched_here = 0u64;
        let mut spans: Vec<(u64, u64)> = Vec::new();
        for &(offset, len) in &w.bundles {
            if let Some(why) = stop.should_stop(report.touched_bytes, len) {
                report.stop = why;
                break;
            }

            if report.est_read_bytes >= opts.read_budget_bytes {
                report.stop = StopReason::BudgetExhausted;
                break;
            }

            if !backend.touch(view, offset - w.start, len) {
                report.read_errors += 1;
                break; // 읽기가 실패한 뷰의 나머지는 포기 (StandbyTouch 와 같음)
            }

            if opts.keep_views {
                spans.push((offset - w.start, len));
            }

            let Some(after) = backend.hard_faults() else {
                report.stop = StopReason::FaultCountUnavailable;
                touched_here += len;
                report.touched_bytes += len;
                report.bundles += 1;
                break;
            };

            let delta = after.wrapping_sub(faults_before.unwrap_or(after));
            faults_before = Some(after);
            let est = estimate_read_bytes(delta, len);
            (report.hard_faults, report.est_read_bytes) = (report.hard_faults + u64::from(delta), report.est_read_bytes + est);
            (touched_here, report.touched_bytes, report.bundles) = (touched_here + len, report.touched_bytes + len, report.bundles + 1);
            if opts.stop_on_miss && bundle_missing_exceeds_limit(est, len) {
                report.stop = StopReason::MissLimit;
                break;
            }
        }

        if opts.keep_views && touched_here > 0 {
            report.held.push(HeldView { view, file: w.file, bytes: touched_here, spans });
        } else {
            backend.unmap(view);
        }
    }

    report.seconds = started.elapsed().as_secs_f64();
    report
}

/// 표본마다 만지고 그 사이 늘어난 하드 폴트 수를 돌려줍니다 (표본과 같은 순서). 열 수 없거나 만지지 못한 표본은 None, 폴트 수를 읽을 수 없으면 그 뒤는 모두 None.
/// 첫 조회는 `hard_faults` 구현이 버립니다.
pub fn probe<B: TouchBackend>(backend: &mut B, samples: &[Sample]) -> Vec<Option<u32>> {
    let mut out = vec![None; samples.len()];
    let Some(mut before) = backend.hard_faults() else { return out };
    for (slot, s) in out.iter_mut().zip(samples) {
        let start = s.offset & !(VIEW_GRANULARITY - 1);
        let window = Window { file: s.file, start, end: s.offset + s.length, bundles: vec![(s.offset, s.length)] };
        let Ok(view) = backend.map_window(&window) else { continue };
        let touched = backend.touch(view, s.offset - start, s.length);
        let after = backend.hard_faults();
        backend.unmap(view);
        let Some(after) = after else { break };
        if touched {
            *slot = Some(after.wrapping_sub(before));
        }

        before = after;
    }

    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;
    use crate::plan::{Range, SetFile};

    fn file(in_roots: bool) -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 1 << 40, mtime_filetime: 0, in_roots }
    }

    fn set(ranges: &[(usize, u64, u64)], files: Vec<SetFile>) -> SetData {
        let ranges: Vec<Range> = ranges.iter().map(|&(file, offset, length)| Range { file, offset, length }).collect();
        let bytes = ranges.iter().map(|r| r.length).sum();
        SetData { built_at_filetime: 0, plays: 1, cap_bytes: bytes, bytes, files, ranges, fingerprint: 0 }
    }

    #[test]
    fn bundles_are_at_most_1_mib_in_the_set_order() {
        let s = set(&[(0, 0, 2 * MIB + 4096), (1, 4096, 100)], vec![file(true), file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w.len(), 2);
        assert_eq!(w[0].bundles, [(0, MIB), (MIB, MIB), (2 * MIB, 4096)]);
        assert_eq!(w[1].bundles, [(4096, 100)]);
        assert_eq!((w[1].start, w[1].end), (0, 4196));
    }

    #[test]
    fn consecutive_ranges_of_a_file_share_a_view_up_to_64_mib() {
        let s = set(&[(0, 0, MIB), (0, 10 * MIB, MIB), (0, 100 * MIB, MIB), (0, 101 * MIB, MIB)], vec![file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w.len(), 2);
        assert_eq!((w[0].start, w[0].end, w[0].bundles.len()), (0, 11 * MIB, 2));
        assert_eq!((w[1].start, w[1].end), (100 * MIB, 102 * MIB));
    }

    #[test]
    fn a_view_never_spans_two_files_and_files_outside_the_roots_are_left_out() {
        let s = set(&[(0, 0, MIB), (1, 0, MIB), (0, MIB, MIB)], vec![file(true), file(false)]);
        let w = plan_windows(&s);
        assert_eq!(w.len(), 1); // 파일 1 은 뺌, 파일 0 의 두 범위는 사이에 낀 범위가 없으므로 한 뷰
        assert_eq!(w[0].bundles.len(), 2);
    }

    #[test]
    fn view_start_is_rounded_down_to_the_allocation_granularity() {
        let s = set(&[(0, 70_000 / 4096 * 4096, 4096)], vec![file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w[0].start % VIEW_GRANULARITY, 0);
        assert!(w[0].start <= w[0].bundles[0].0);
    }

    // ---- 걸음 ----

    #[derive(Default)]
    struct Fake {
        faults: u32,
        /// 묶음 번호(0부터)별로 늘릴 하드 폴트 수.
        fault_plan: Vec<u32>,
        touched: Vec<(u64, u64)>,
        mapped: Vec<usize>,
        unmapped: Vec<usize>,
        refuse_file: Option<(usize, SkipReason)>,
        fail_touch_at: Option<usize>,
        touch_calls: usize,
        faults_unavailable: bool,
    }

    impl TouchBackend for Fake {
        type View = usize;

        fn map_window(&mut self, w: &Window) -> Result<usize, SkipReason> {
            if let Some((f, why)) = &self.refuse_file {
                if *f == w.file {
                    return Err(why.clone());
                }
            }

            self.mapped.push(w.file);
            Ok(self.mapped.len() - 1)
        }

        fn touch(&mut self, _view: usize, offset: u64, len: u64) -> bool {
            self.touch_calls += 1;
            if self.fail_touch_at == Some(self.touch_calls - 1) {
                return false;
            }

            let n = self.touched.len();
            self.faults += self.fault_plan.get(n).copied().unwrap_or(0);
            self.touched.push((offset, len));
            true
        }

        fn unmap(&mut self, view: usize) {
            self.unmapped.push(view);
        }

        fn hard_faults(&mut self) -> Option<u32> {
            (!self.faults_unavailable).then_some(self.faults)
        }
    }

    struct Never;
    impl StopCheck for Never {
        fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
            None
        }
    }

    struct StopAfter(u64, StopReason);
    impl StopCheck for StopAfter {
        fn should_stop(&mut self, touched: u64, _: u64) -> Option<StopReason> {
            (touched >= self.0).then_some(self.1)
        }
    }

    const OPTS: WalkOptions = WalkOptions { keep_views: false, read_budget_bytes: u64::MAX, stop_on_miss: false };

    fn four_mib() -> Vec<Window> {
        plan_windows(&set(&[(0, 0, 2 * MIB), (1, 0, 2 * MIB)], vec![file(true), file(true)]))
    }

    #[test]
    fn r5_touches_every_bundle_in_order_and_unmaps_when_not_holding() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.stop, r.touched_bytes, r.bundles), (StopReason::Completed, 4 * MIB, 4));
        assert_eq!(b.touched.len(), 4);
        assert_eq!(b.unmapped, [0, 1]);
        assert!(r.held.is_empty());
    }

    #[test]
    fn r6_the_hold_arm_keeps_the_touched_views() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut Never);
        assert_eq!(r.held.iter().map(|h| (h.file, h.bytes)).collect::<Vec<_>>(), [(0, 2 * MIB), (1, 2 * MIB)]);
        assert!(b.unmapped.is_empty());
    }

    #[test]
    fn r5_no_new_bundle_starts_after_the_stop_and_the_untouched_rest_is_not_held() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(MIB, StopReason::GameReadRate));
        assert_eq!((r.stop, r.touched_bytes, b.touched.len()), (StopReason::GameReadRate, MIB, 1));
        assert_eq!(r.held.iter().map(|h| (h.file, h.bytes)).collect::<Vec<_>>(), [(0, MIB)]); // 만진 몫만, 둘째 파일은 열지도 않음
        assert_eq!(b.mapped, [0]);
    }

    #[test]
    fn r5_a_view_with_nothing_touched_is_unmapped_even_in_the_hold_arm() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(0, StopReason::LowMemory));
        assert!(r.held.is_empty() && b.touched.is_empty());
        assert_eq!(b.unmapped, [0]);
    }

    #[test]
    fn r5_hard_faults_per_bundle_become_the_read_estimate_capped_at_the_bundle() {
        let mut b = Fake { fault_plan: vec![0, 3, 100, 1], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!(r.hard_faults, 104);
        assert_eq!(r.est_read_bytes, 3 * FAULT_READ_BYTES + MIB + FAULT_READ_BYTES);
    }

    #[test]
    fn r2_the_read_budget_stops_the_walk() {
        let mut b = Fake { fault_plan: vec![16, 16, 16, 16], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), WalkOptions { read_budget_bytes: MIB + 1, ..OPTS }, &mut Never);
        assert_eq!(r.stop, StopReason::BudgetExhausted);
        assert_eq!(b.touched.len(), 2); // 둘째 묶음까지 읽고 나서 예산을 넘은 것을 확인
        assert_eq!(walk(&mut Fake::default(), &four_mib(), WalkOptions { read_budget_bytes: 0, ..OPTS }, &mut Never).touched_bytes, 0);
    }

    #[test]
    fn r4_refresh_stops_when_a_bundle_is_over_10_percent_missing() {
        let mut b = Fake { fault_plan: vec![0, 1, 2], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), WalkOptions { stop_on_miss: true, ..OPTS }, &mut Never);
        assert_eq!((r.stop, r.bundles), (StopReason::MissLimit, 3)); // 64 KiB 한 번(6%)은 지나가고 두 번(12.5%)에서 멈춤
        let mut b = Fake { fault_plan: vec![0, 1, 2], ..Fake::default() };
        assert_eq!(walk(&mut b, &four_mib(), OPTS, &mut Never).stop, StopReason::Completed);
    }

    #[test]
    fn r5_a_file_that_fails_the_identity_check_is_skipped_and_recorded_and_the_rest_continues() {
        let mut b = Fake { refuse_file: Some((0, SkipReason::IdentityChanged)), ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!(r.skipped[&0], SkipReason::IdentityChanged);
        assert_eq!((r.stop, r.touched_bytes), (StopReason::Completed, 2 * MIB));
        let mut b = Fake { refuse_file: Some((1, SkipReason::SharingViolation)), ..Fake::default() };
        assert_eq!(walk(&mut b, &four_mib(), OPTS, &mut Never).skipped[&1].label(), "sharing_violation");
    }

    #[test]
    fn a_failed_file_is_not_opened_again_for_its_later_windows() {
        let s = set(&[(0, 0, MIB), (0, 200 * MIB, MIB)], vec![file(true)]);
        let mut b = Fake { refuse_file: Some((0, SkipReason::Open(2))), ..Fake::default() };
        let r = walk(&mut b, &plan_windows(&s), OPTS, &mut Never);
        assert_eq!(r.skipped.len(), 1);
        assert!(b.mapped.is_empty());
    }

    #[test]
    fn a_read_error_abandons_the_rest_of_that_view_only() {
        let mut b = Fake { fail_touch_at: Some(1), ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.read_errors, r.stop), (1, StopReason::Completed));
        assert_eq!(b.touched.len(), 3); // 첫 파일의 둘째 묶음은 실패, 둘째 파일은 모두 만짐
    }

    #[test]
    fn r3_probe_reports_the_fault_increase_per_sample_and_none_for_unopenable_files() {
        let samples = [Sample { file: 0, offset: 0, length: 4096 }, Sample { file: 1, offset: 8192, length: 4096 }, Sample { file: 0, offset: 4096, length: 4096 }];
        let mut b = Fake { fault_plan: vec![0, 3], refuse_file: Some((1, SkipReason::IdentityChanged)), ..Fake::default() };
        assert_eq!(probe(&mut b, &samples), [Some(0), None, Some(3)]);
        assert_eq!(b.unmapped.len(), 2);
        let mut b = Fake { faults_unavailable: true, ..Fake::default() };
        assert_eq!(probe(&mut b, &samples), [None, None, None]);
    }

    #[test]
    fn r5_without_a_fault_count_the_walk_does_not_start() {
        let mut b = Fake { faults_unavailable: true, ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.stop, r.bundles), (StopReason::FaultCountUnavailable, 0));
        assert!(b.touched.is_empty() && b.mapped.is_empty());
    }
}
