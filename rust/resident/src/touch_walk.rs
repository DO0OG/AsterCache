//! 집합을 1 MiB 이하 묶음으로 물리 위치 순서로 만지는 걸음 (R-2·R-4·R-5, 5.1).
//! 만지기가 운영체제에서 하는 일(열기·매핑·읽기·하드 폴트 수 조회)은 `TouchBackend` 로 받고, 이 모듈은 순서·멈춤·예산 규칙만 가집니다.
//! 시계도 읽지 않습니다: 묶음마다 걸린 시간은 백엔드가 재어 돌려주고, 걸음 전체의 경과 시간은 호출한 쪽이 잽니다.
//!
//! 올리기도 같은 걸음입니다: 메모리에 없는 묶음을 만지면 페이지 폴트로 읽히고, 그 양은 하드 폴트 수로 어림해 예산에 넣습니다.
//! 하드 폴트 조회는 약 수 ms 의 CPU 가 들므로 묶음마다 하지 않고 64 MiB 마다 (느린 조각이 나오면 8 MiB 마다) 합니다 (`StandbyTouch.cs` 와 같은 방식, R-11).

use crate::constants::{BUNDLE_BYTES, FAULT_CHECK_BYTES, FAULT_READ_BYTES, MIB, SUSPECT_CHECK_BYTES, SUSPECT_CHECK_MIN_MS, SUSPECT_MIN_MS, SUSPECT_MS_PER_MIB};
use crate::plan::SetData;
use crate::probe_rules::Sample;
use crate::refresh_rules::bundle_missing_exceeds_limit;
use std::collections::{BTreeMap, HashSet};

/// 창 하나가 덮는 파일 안 구간의 폭 상한 (`StandbyTouch.ViewBytes`): 읽기 오류가 나면 그 창의 나머지를 포기하므로 창을 이만큼으로 제한합니다. 뷰의 시작은 할당 단위의 배수여야 합니다.
pub const VIEW_BYTES: u64 = 64 << 20;
pub const VIEW_GRANULARITY: u64 = 64 << 10;

/// 같은 파일에서 바로 이어지는 범위들을 묶은 것. 섹션(파일 열기·신원 대조)은 창마다 한 번 만들고, 뷰는 묶음마다 만듭니다.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Window {
    pub file: usize,
    /// 할당 단위로 내린 창 시작.
    pub start: u64,
    pub end: u64,
    /// 만질 묶음 (파일 안 오프셋, 길이). 하나가 BUNDLE_BYTES 이하이고 집합의 순서 그대로.
    pub bundles: Vec<(u64, u64)>,
}

/// 집합의 범위를 순서대로 창 단위로 묶습니다. `allowed_roots` 밖 파일은 뺍니다 (건너뜀은 호출한 쪽이 따로 셈).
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

/// 묶음 하나를 덮는 뷰의 (파일 안 시작, 길이): 시작은 할당 단위(64 KiB)의 배수로 내림.
pub fn view_span(offset: u64, len: u64) -> (u64, u64) {
    let start = offset & !(VIEW_GRANULARITY - 1);
    (start, offset + len - start)
}

#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
pub enum SkipReason {
    /// 파일이 없거나 열 수 없음 (오류 번호).
    Open(i32),
    /// 열 때 공유 위반.
    SharingViolation,
    /// 파일 ID·길이·수정 시각이 지시 파일과 다름.
    IdentityChanged,
    /// 열린 핸들의 최종 경로(정션·링크를 따라간 뒤)가 허용 폴더 밖.
    OutsideRoots,
    /// 섹션 만들기나 뷰 매핑 실패 (오류 번호).
    Map(i32),
}

impl SkipReason {
    pub fn label(&self) -> &'static str {
        match self {
            SkipReason::Open(_) => "open_failed",
            SkipReason::SharingViolation => "sharing_violation",
            SkipReason::IdentityChanged => "identity_changed",
            SkipReason::OutsideRoots => "outside_allowed_roots",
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
    /// 걸음 도중 그 게임이 끝남 (20초 유예가 지난 플레이 종료).
    GameEnded,
    /// 완전한 표본에서 그 게임의 프로세스가 하나도 없음 (20초 유예를 기다리지 않음).
    GameAbsent,
    /// 같은 이름의 프로세스가 여럿이라 어느 것이 게임인지 가를 수 없음.
    Ambiguous,
    Overlap,
    DiskBusy,
    ServiceStopping,
    PlanIdle,
    /// 프로세스 표본이 실패하거나 불완전해 게임의 유무를 알 수 없음.
    ProcessSampleUnavailable,
    /// 게임이 뜬 순간의 만지기 중 그 게임의 업데이트 프로세스가 뜸.
    UpdateProcess,
    /// 집합 파일의 변경 알림이 오거나 변경 감시를 세우지 못함.
    FilesChanged,
    /// 지시 파일의 길이·수정 시각이 바뀜: 걸음이 끝난 뒤 바로 다시 읽음.
    PlanChanged,
    /// 새로 고침에서 폴트 조회 구간의 빠진 몫이 10% 를 넘음: 올리기로 넘김.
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
            StopReason::GameAbsent => "game_process_absent",
            StopReason::Ambiguous => "ambiguous_game_process",
            StopReason::Overlap => "overlap",
            StopReason::DiskBusy => "disk_busy",
            StopReason::ServiceStopping => "service_stopping",
            StopReason::PlanIdle => "plan_idle",
            StopReason::ProcessSampleUnavailable => "process_sample_unavailable",
            StopReason::UpdateProcess => "update_process_started",
            StopReason::FilesChanged => "set_file_changed_or_watch_failed",
            StopReason::PlanChanged => "plan_file_changed",
            StopReason::MissLimit => "check_interval_missing_over_10_percent",
            StopReason::BudgetExhausted => "read_budget_exhausted",
            StopReason::FaultCountUnavailable => "fault_count_unavailable",
        }
    }

    /// 걸음이 이 까닭으로 끝났을 때 만진 뷰를 계속 쥘 수 있는가. 기한·메모리 바닥·서비스 멈춤·게임 부재·모호성·업데이트·파일 변경처럼
    /// 곧바로 놓아야 하는 까닭이면 쥐지 않고 바로 풉니다 (쥐었다 놓는 사이의 지연도 없앰).
    pub fn keeps_views(self) -> bool {
        matches!(self, StopReason::Completed | StopReason::GameReadRate | StopReason::BudgetExhausted | StopReason::Overlap)
    }
}

/// 운영체제 쪽이 하는 일 (시험은 가짜로 바꿈).
pub trait TouchBackend {
    /// 파일 하나를 연 섹션. 버려질 때 닫힘.
    type Section;
    /// 뷰 하나. 복사할 수 없는 소유 값이라 버려지면 풀림.
    type View;

    /// 집합의 파일을 열어 신원과 최종 경로를 대조하고 읽기 전용 섹션을 만듭니다. 파일 핸들은 바로 닫습니다.
    fn open_section(&mut self, file: usize) -> Result<Self::Section, SkipReason>;

    /// 파일 안 `[start, start + len)` 를 뷰로 매핑합니다. `start` 는 할당 단위(64 KiB)의 배수.
    fn map_view(&mut self, section: &Self::Section, start: u64, len: u64) -> Result<Self::View, SkipReason>;

    /// 뷰 안 `[offset, offset + len)` (뷰 시작 기준) 를 읽어 작업 집합에 올립니다. 성공하면 걸린 시간(ms), 읽을 수 없거나 범위가 어긋나면 None.
    fn touch(&mut self, view: &Self::View, offset_in_view: u64, len: u64) -> Option<f64>;

    fn unmap(&mut self, view: Self::View);

    /// 이 프로세스의 하드 폴트 수 누계 (조회 실패는 None).
    fn hard_faults(&mut self) -> Option<u32>;
}

/// 묶음을 시작하기 전마다 불러 멈출지 묻습니다 (프로세스 표본·가용 메모리·기한·취소·변경 신호는 호출한 쪽이 봄).
pub trait StopCheck {
    fn should_stop(&mut self, touched_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason>;

    /// 폴트 조회가 끝날 때마다 지금까지 읽은 양의 어림 누계를 알립니다 (호출한 쪽이 읽기 예산을 걸음 도중에도 저장하게 함).
    fn on_read_progress(&mut self, _est_read_bytes: u64) {}
}

#[derive(Debug, Clone, Copy)]
pub struct WalkOptions {
    /// 만진 뷰를 풀지 않고 쥠 (매핑 유지 팔).
    pub keep_views: bool,
    /// 읽기로 어림한 양이 이 값을 넘지 않게 멈춤. 다음 묶음의 최악(전부 디스크 읽기) 비용이 남은 예산을 넘으면 그 묶음을 시작하지 않습니다.
    pub read_budget_bytes: u64,
    /// 폴트 조회 구간의 빠진 몫이 10% 를 넘으면 멈춤 (새로 고침).
    pub stop_on_miss: bool,
}

/// 만진 묶음 하나의 뷰. 쥐는 범위는 이 묶음(과 시작 정렬분)뿐입니다.
#[derive(Debug)]
pub struct HeldView<V> {
    pub view: V,
    pub file: usize,
    /// 뷰 안에서 만진 묶음의 시작과 길이: 작업 집합에 실제로 남은 몫을 이 구간만 셈하려고 둠.
    pub offset_in_view: u64,
    pub bytes: u64,
}

#[derive(Debug)]
pub struct WalkReport<V> {
    pub stop: StopReason,
    pub touched_bytes: u64,
    pub bundles: u64,
    pub hard_faults: u64,
    /// 하드 폴트 수로 어림한 읽은 양 (조회 구간마다 `min(폴트 수 × 64 KiB, 그 구간에서 만진 양)` 을 더함).
    pub est_read_bytes: u64,
    /// 하드 폴트 조회를 한 횟수 (R-11 의 CPU 어림에 씀).
    pub checks: u64,
    /// 1 MiB 당 2 ms 보다 오래 걸린 의심 조각의 수.
    pub suspect_pieces: u64,
    pub read_errors: u32,
    pub skipped: BTreeMap<usize, SkipReason>,
    pub held: Vec<HeldView<V>>,
}

pub fn estimate_read_bytes(fault_delta: u32, touched_bytes: u64) -> u64 {
    (u64::from(fault_delta) * FAULT_READ_BYTES).min(touched_bytes)
}

/// 하드 폴트 조회 구간의 셈: 앞의 조회 뒤 만진 양과 걸린 시간.
struct Meter {
    before: Option<u32>,
    since_bytes: u64,
    since_ms: f64,
}

impl Meter {
    /// 폴트 수를 조회해 앞의 조회 뒤 읽은 양을 어림해 보고에 더합니다. 조회에 실패하면 그 구간을 모두 읽은 것으로 셉니다 (읽은 양을 잴 수 없음).
    fn check<B: TouchBackend>(&mut self, backend: &mut B, report: &mut WalkReport<B::View>, stop_on_miss: bool) -> Option<StopReason> {
        let unmeasured = std::mem::take(&mut self.since_bytes);
        self.since_ms = 0.0;
        report.checks += 1;
        let now = backend.hard_faults();
        let before = std::mem::replace(&mut self.before, now);
        let (Some(now), Some(before)) = (now, before) else {
            report.est_read_bytes += unmeasured;
            return Some(StopReason::FaultCountUnavailable);
        };

        let delta = now.wrapping_sub(before);
        let est = estimate_read_bytes(delta, unmeasured);
        report.hard_faults += u64::from(delta);
        report.est_read_bytes += est;
        (stop_on_miss && bundle_missing_exceeds_limit(est, unmeasured)).then_some(StopReason::MissLimit)
    }
}

/// 창을 순서대로 만집니다. 멈춘 뒤에는 새 묶음을 시작하지 않고, 만지지 못한 나머지는 뷰를 만들지도 쥐지도 않습니다 (5.1).
pub fn walk<B: TouchBackend>(backend: &mut B, windows: &[Window], opts: WalkOptions, stop: &mut dyn StopCheck) -> WalkReport<B::View> {
    let mut report = WalkReport {
        stop: StopReason::Completed,
        touched_bytes: 0,
        bundles: 0,
        hard_faults: 0,
        est_read_bytes: 0,
        checks: 0,
        suspect_pieces: 0,
        read_errors: 0,
        skipped: BTreeMap::new(),
        held: Vec::new(),
    };
    let mut meter = Meter { before: backend.hard_faults(), since_bytes: 0, since_ms: 0.0 };
    if meter.before.is_none() {
        report.stop = StopReason::FaultCountUnavailable;
        return report;
    }

    let mut bad_files: HashSet<usize> = HashSet::new();
    'windows: for w in windows {
        if bad_files.contains(&w.file) {
            continue;
        }

        let section = match backend.open_section(w.file) {
            Ok(s) => s,
            Err(why) => {
                bad_files.insert(w.file);
                report.skipped.entry(w.file).or_insert(why);
                continue;
            }
        };

        for &(offset, len) in &w.bundles {
            if let Some(why) = stop.should_stop(report.touched_bytes, len) {
                report.stop = why;
                break 'windows;
            }

            // 다음 묶음이 전부 디스크 읽기라도 남은 예산 안인지: 아니면 앞 구간의 읽기를 먼저 재서 확정한 뒤 다시 따짐
            if report.est_read_bytes + meter.since_bytes + len > opts.read_budget_bytes {
                if meter.since_bytes > 0 {
                    let outcome = meter.check(backend, &mut report, opts.stop_on_miss);
                    stop.on_read_progress(report.est_read_bytes);
                    if let Some(why) = outcome {
                        report.stop = why;
                        break 'windows;
                    }
                }

                if report.est_read_bytes + len > opts.read_budget_bytes {
                    report.stop = StopReason::BudgetExhausted;
                    break 'windows;
                }
            }

            let (view_start, view_len) = view_span(offset, len);
            let view = match backend.map_view(&section, view_start, view_len) {
                Ok(v) => v,
                Err(why) => {
                    bad_files.insert(w.file);
                    report.skipped.entry(w.file).or_insert(why);
                    break;
                }
            };

            let Some(ms) = backend.touch(&view, offset - view_start, len) else {
                report.read_errors += 1;
                meter.since_bytes += len; // 복사하지 못한 요청도 디스크를 읽으려 했을 수 있으므로 다음 조회 구간에 넣음
                backend.unmap(view);
                break; // 읽기가 실패한 창의 나머지는 포기 (StandbyTouch 와 같음)
            };

            report.touched_bytes += len;
            report.bundles += 1;
            meter.since_bytes += len;
            meter.since_ms += ms;
            let suspect = ms > SUSPECT_MIN_MS.max(SUSPECT_MS_PER_MIB * len as f64 / MIB as f64);
            report.suspect_pieces += u64::from(suspect);
            if opts.keep_views {
                report.held.push(HeldView { view, file: w.file, offset_in_view: offset - view_start, bytes: len });
            } else {
                backend.unmap(view);
            }

            let due = meter.since_bytes >= FAULT_CHECK_BYTES || (suspect && meter.since_bytes >= SUSPECT_CHECK_BYTES && meter.since_ms >= SUSPECT_CHECK_MIN_MS);
            if due {
                let outcome = meter.check(backend, &mut report, opts.stop_on_miss);
                stop.on_read_progress(report.est_read_bytes);
                if let Some(why) = outcome {
                    report.stop = why;
                    break 'windows;
                }
            }
        }
    }

    // 마지막 조회 뒤 만진 몫도 예산에 넣음 (멈춘 까닭이 무엇이든)
    if meter.since_bytes > 0 {
        let outcome = meter.check(backend, &mut report, opts.stop_on_miss);
        stop.on_read_progress(report.est_read_bytes);
        if report.stop == StopReason::Completed {
            report.stop = outcome.unwrap_or(StopReason::Completed);
        }
    }

    report
}

#[derive(Debug)]
pub struct ProbeReport {
    /// 표본마다 만지는 동안 늘어난 하드 폴트 수 (표본과 같은 순서). 열 수 없거나 만지지 못했거나 멈춰서 건너뛴 표본은 None.
    pub faults: Vec<Option<u32>>,
    /// 폴트 하나를 64 KiB 읽기로 센 어림 (4 KiB 표본이라고 자르지 않음).
    pub est_read_bytes: u64,
    pub stop: StopReason,
}

/// 표본마다 만지고 그 사이 늘어난 하드 폴트 수를 돌려줍니다. 표본마다 멈춤을 확인하고, 다음 표본의 최악 비용(폴트 하나 = 64 KiB)이 남은 예산을 넘으면 시작하지 않습니다.
/// 폴트 수를 읽을 수 없으면 거기서 멈춥니다. 첫 조회는 `hard_faults` 구현이 버립니다.
pub fn probe<B: TouchBackend>(backend: &mut B, samples: &[Sample], budget_bytes: u64, stop: &mut dyn StopCheck) -> ProbeReport {
    let mut out = ProbeReport { faults: vec![None; samples.len()], est_read_bytes: 0, stop: StopReason::Completed };
    let Some(mut before) = backend.hard_faults() else {
        out.stop = StopReason::FaultCountUnavailable;
        return out;
    };

    for (slot, s) in out.faults.iter_mut().zip(samples) {
        if let Some(why) = stop.should_stop(0, s.length) {
            out.stop = why;
            break;
        }

        if out.est_read_bytes + FAULT_READ_BYTES > budget_bytes {
            out.stop = StopReason::BudgetExhausted;
            break;
        }

        let Ok(section) = backend.open_section(s.file) else { continue };
        let (start, len) = view_span(s.offset, s.length);
        let Ok(view) = backend.map_view(&section, start, len) else { continue };
        let touched = backend.touch(&view, s.offset - start, s.length).is_some();
        let after = backend.hard_faults();
        backend.unmap(view);
        let Some(after) = after else {
            out.stop = StopReason::FaultCountUnavailable;
            break;
        };

        let delta = after.wrapping_sub(before);
        before = after;
        out.est_read_bytes += u64::from(delta) * FAULT_READ_BYTES;
        stop.on_read_progress(out.est_read_bytes);
        if touched {
            *slot = Some(delta);
        }
    }

    out
}

#[cfg(test)]
mod tests {
    use super::*;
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
    fn consecutive_ranges_of_a_file_share_a_window_up_to_64_mib() {
        let s = set(&[(0, 0, MIB), (0, 10 * MIB, MIB), (0, 100 * MIB, MIB), (0, 101 * MIB, MIB)], vec![file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w.len(), 2);
        assert_eq!((w[0].start, w[0].end, w[0].bundles.len()), (0, 11 * MIB, 2));
        assert_eq!((w[1].start, w[1].end), (100 * MIB, 102 * MIB));
    }

    #[test]
    fn a_window_never_spans_two_files_and_files_outside_the_roots_are_left_out() {
        let s = set(&[(0, 0, MIB), (1, 0, MIB), (0, MIB, MIB)], vec![file(true), file(false)]);
        let w = plan_windows(&s);
        assert_eq!(w.len(), 1); // 파일 1 은 뺌, 파일 0 의 두 범위는 사이에 낀 범위가 없으므로 한 창
        assert_eq!(w[0].bundles.len(), 2);
    }

    #[test]
    fn a_view_starts_at_the_allocation_granularity_and_covers_exactly_the_bundle_after_that() {
        assert_eq!(view_span(0, MIB), (0, MIB));
        assert_eq!(view_span(65_536, MIB), (65_536, MIB));
        // 64 KiB 배수가 아닌 시작: 아래로 내린 만큼만 길어짐
        assert_eq!(view_span(69_632, MIB), (65_536, MIB + 4096));
        assert_eq!(view_span(4096, 100), (0, 4196));
        let s = set(&[(0, 70_000 / 4096 * 4096, 4096)], vec![file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w[0].start % VIEW_GRANULARITY, 0);
        assert!(w[0].start <= w[0].bundles[0].0);
    }

    // ---- 걸음 ----

    #[derive(Default)]
    struct Fake {
        faults: u32,
        /// 만지기 호출 번호(0부터)별로 늘릴 하드 폴트 수.
        fault_plan: Vec<u32>,
        /// 만지기 호출 번호별 걸린 시간(ms). 없으면 0.1.
        piece_ms: Vec<f64>,
        touched: Vec<(u64, u64)>,
        sections: Vec<usize>,
        /// 뷰로 매핑한 (파일 안 시작, 길이): 실제 매핑 길이를 시험함.
        views: Vec<(u64, u64)>,
        unmapped: Vec<usize>,
        refuse_file: Option<(usize, SkipReason)>,
        fail_touch_at: Option<usize>,
        touch_calls: usize,
        fault_queries: usize,
        faults_unavailable: bool,
        /// 이 번째 조회부터 실패 (0부터).
        fail_queries_from: Option<usize>,
    }

    impl TouchBackend for Fake {
        type Section = usize;
        type View = usize;

        fn open_section(&mut self, file: usize) -> Result<usize, SkipReason> {
            if let Some((f, why)) = &self.refuse_file {
                if *f == file {
                    return Err(why.clone());
                }
            }

            self.sections.push(file);
            Ok(file)
        }

        fn map_view(&mut self, _section: &usize, start: u64, len: u64) -> Result<usize, SkipReason> {
            assert_eq!(start % VIEW_GRANULARITY, 0);
            self.views.push((start, len));
            Ok(self.views.len() - 1)
        }

        fn touch(&mut self, _view: &usize, offset: u64, len: u64) -> Option<f64> {
            self.touch_calls += 1;
            if self.fail_touch_at == Some(self.touch_calls - 1) {
                return None;
            }

            let n = self.touched.len();
            self.faults += self.fault_plan.get(n).copied().unwrap_or(0);
            self.touched.push((offset, len));
            Some(self.piece_ms.get(n).copied().unwrap_or(0.1))
        }

        fn unmap(&mut self, view: usize) {
            self.unmapped.push(view);
        }

        fn hard_faults(&mut self) -> Option<u32> {
            self.fault_queries += 1;
            let failing = self.fail_queries_from.is_some_and(|n| self.fault_queries > n);
            (!self.faults_unavailable && !failing).then_some(self.faults)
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

    /// 파일 하나에 `mib` MiB 를 이어 놓은 집합의 창.
    fn one_file(mib: u64) -> Vec<Window> {
        plan_windows(&set(&[(0, 0, mib * MIB)], vec![file(true)]))
    }

    #[test]
    fn r5_touches_every_bundle_in_order_and_unmaps_each_view_when_not_holding() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.stop, r.touched_bytes, r.bundles), (StopReason::Completed, 4 * MIB, 4));
        assert_eq!(b.touched.len(), 4);
        assert_eq!(b.unmapped, [0, 1, 2, 3]);
        assert_eq!(b.sections, [0, 1]); // 섹션은 창마다 한 번
        assert!(r.held.is_empty());
    }

    #[test]
    fn r6_the_hold_arm_keeps_one_view_per_touched_bundle_with_its_real_length() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut Never);
        assert_eq!(r.held.iter().map(|h| (h.file, h.bytes)).collect::<Vec<_>>(), [(0, MIB), (0, MIB), (1, MIB), (1, MIB)]);
        assert_eq!(b.views, [(0, MIB), (MIB, MIB), (0, MIB), (MIB, MIB)]);
        assert!(b.unmapped.is_empty());
    }

    #[test]
    fn r6_the_held_range_is_only_the_touched_bundles_when_the_walk_stops_inside_a_two_mib_window() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(MIB, StopReason::GameReadRate));
        assert_eq!((r.stop, r.touched_bytes, b.touched.len()), (StopReason::GameReadRate, MIB, 1));
        assert_eq!(r.held.iter().map(|h| (h.file, h.bytes)).collect::<Vec<_>>(), [(0, MIB)]);
        // 실제로 매핑한 뷰의 길이: 만진 묶음 하나(1 MiB)뿐, 같은 창의 둘째 묶음과 둘째 파일은 매핑하지도 열지도 않음
        assert_eq!(b.views, [(0, MIB)]);
        assert_eq!(b.sections, [0]);
    }

    #[test]
    fn r6_a_bundle_that_does_not_start_on_the_allocation_granularity_maps_only_its_own_span() {
        let s = set(&[(0, 69_632, 2 * MIB)], vec![file(true)]);
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(MIB, StopReason::GameReadRate));
        assert_eq!(b.views, [(65_536, MIB + 4096)]);
        assert_eq!((r.held[0].offset_in_view, r.held[0].bytes), (4096, MIB));
    }

    #[test]
    fn r5_nothing_is_mapped_or_held_when_the_stop_comes_before_the_first_bundle() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(0, StopReason::LowMemory));
        assert!(r.held.is_empty() && b.touched.is_empty() && b.views.is_empty());
    }

    #[test]
    fn r6_which_stop_reasons_let_the_touched_views_stay_held() {
        for kept in [StopReason::Completed, StopReason::GameReadRate, StopReason::BudgetExhausted, StopReason::Overlap] {
            assert!(kept.keeps_views(), "{kept:?}");
        }

        for released in [
            StopReason::Deadline,
            StopReason::LowMemory,
            StopReason::ServiceStopping,
            StopReason::GameAbsent,
            StopReason::GameEnded,
            StopReason::Ambiguous,
            StopReason::UpdateProcess,
            StopReason::FilesChanged,
            StopReason::PlanChanged,
            StopReason::PlanIdle,
            StopReason::ProcessSampleUnavailable,
            StopReason::FaultCountUnavailable,
        ] {
            assert!(!released.keeps_views(), "{released:?}");
        }
    }

    #[test]
    fn r5_hard_faults_between_checks_become_the_read_estimate_capped_at_what_was_touched() {
        let mut b = Fake { fault_plan: vec![0, 3, 100, 1], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!(r.hard_faults, 104);
        assert_eq!(r.est_read_bytes, 4 * MIB); // 104 × 64 KiB = 6.5 MiB 이지만 만진 양(4 MiB)을 넘을 수 없음
        let mut b = Fake { fault_plan: vec![0, 3, 0, 1], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.hard_faults, r.est_read_bytes), (4, 4 * FAULT_READ_BYTES));
    }

    #[test]
    fn r11_the_fault_count_is_queried_every_64_mib_not_every_bundle() {
        let mut b = Fake::default();
        let r = walk(&mut b, &one_file(130), OPTS, &mut Never);
        // 처음 한 번 + 64 MiB·128 MiB 에서 두 번 + 마지막 2 MiB 몫 한 번
        assert_eq!((b.fault_queries, r.checks), (4, 3));
        let mut b = Fake::default();
        let r = walk(&mut b, &one_file(64), OPTS, &mut Never);
        assert!(b.fault_queries <= 3, "64 MiB 를 만지는 데 조회 {}번", b.fault_queries);
        assert_eq!(r.touched_bytes, 64 * MIB);
        // 집합 상한(2,560 MiB)을 모두 만져도 조회는 40 번 안팎
        let mut b = Fake::default();
        let _ = walk(&mut b, &one_file(2560), OPTS, &mut Never);
        assert!(b.fault_queries <= 2560 / 64 + 2, "{}", b.fault_queries);
    }

    #[test]
    fn r11_a_slow_piece_pulls_the_check_forward_only_after_8_mib_and_100_ms() {
        // 조각마다 30 ms (1 MiB 당 2 ms 보다 느림 = 의심): 8 MiB 에서 (240 ms ≥ 100 ms) 조회 → 20 MiB 에서 8, 16 MiB 와 마지막
        let mut b = Fake { piece_ms: vec![30.0; 20], ..Fake::default() };
        let r = walk(&mut b, &one_file(20), OPTS, &mut Never);
        assert_eq!((r.checks, r.suspect_pieces), (3, 20));
        // 의심이지만 모두 합쳐 100 ms 에 못 미치면 당겨지지 않음 (8 × 2.5 ms = 20 ms)
        let mut b = Fake { piece_ms: vec![2.5; 20], ..Fake::default() };
        assert_eq!(walk(&mut b, &one_file(20), OPTS, &mut Never).checks, 1);
        // 빠른 조각(메모리에 있음)은 의심하지 않음
        let mut b = Fake { piece_ms: vec![0.3; 20], ..Fake::default() };
        let r = walk(&mut b, &one_file(20), OPTS, &mut Never);
        assert_eq!((r.checks, r.suspect_pieces), (1, 0));
    }

    #[test]
    fn r2_the_read_budget_is_checked_against_the_worst_case_of_the_next_bundle() {
        let mut b = Fake { fault_plan: vec![16, 16, 16, 16], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), WalkOptions { read_budget_bytes: MIB + 1, ..OPTS }, &mut Never);
        assert_eq!(r.stop, StopReason::BudgetExhausted);
        assert_eq!(b.touched.len(), 1); // 1 바이트 남았는데 1 MiB 묶음을 더 시작하지 않음
        assert!(r.est_read_bytes <= MIB + 1);
        // 첫 묶음의 최악(전부 디스크 읽기)부터 예산을 넘으면 하나도 만지지 않음
        let mut b = Fake::default();
        assert_eq!(walk(&mut b, &four_mib(), WalkOptions { read_budget_bytes: MIB - 1, ..OPTS }, &mut Never).touched_bytes, 0);
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { read_budget_bytes: 0, ..OPTS }, &mut Never);
        assert_eq!((r.touched_bytes, r.stop), (0, StopReason::BudgetExhausted));
    }

    #[test]
    fn r2_a_budget_of_one_bundle_still_lets_cached_memory_be_touched_to_the_end() {
        // 폴트가 없으면(메모리에 있음) 읽기 추정이 늘지 않으므로 예산이 작아도 끝까지 만짐
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { read_budget_bytes: MIB, ..OPTS }, &mut Never);
        assert_eq!((r.stop, r.touched_bytes), (StopReason::Completed, 4 * MIB));
    }

    #[test]
    fn r2_the_read_estimate_is_reported_during_the_walk_and_at_its_end() {
        struct Progress(Vec<u64>);
        impl StopCheck for Progress {
            fn should_stop(&mut self, _: u64, _: u64) -> Option<StopReason> {
                None
            }

            fn on_read_progress(&mut self, est: u64) {
                self.0.push(est);
            }
        }

        let mut b = Fake { fault_plan: vec![1; 130], ..Fake::default() };
        let mut progress = Progress(Vec::new());
        let r = walk(&mut b, &one_file(130), OPTS, &mut progress);
        assert_eq!(progress.0.len() as u64, r.checks); // 조회마다 알림 (64 MiB, 128 MiB, 마지막)
        assert_eq!(*progress.0.last().unwrap(), r.est_read_bytes);
        assert!(progress.0.windows(2).all(|w| w[0] <= w[1]) && progress.0[0] > 0);
    }

    #[test]
    fn r4_refresh_stops_when_a_check_interval_is_over_10_percent_missing() {
        // 4 MiB 구간에서 폴트 7번 = 448 KiB (10.9%)
        let mut b = Fake { fault_plan: vec![0, 3, 4, 0], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), WalkOptions { stop_on_miss: true, ..OPTS }, &mut Never);
        assert_eq!(r.stop, StopReason::MissLimit);
        let mut b = Fake { fault_plan: vec![0, 3, 4, 0], ..Fake::default() };
        assert_eq!(walk(&mut b, &four_mib(), OPTS, &mut Never).stop, StopReason::Completed);
        // 폴트 3번 = 192 KiB (4.7%) 는 지나감
        let mut b = Fake { fault_plan: vec![0, 1, 2, 0], ..Fake::default() };
        assert_eq!(walk(&mut b, &four_mib(), WalkOptions { stop_on_miss: true, ..OPTS }, &mut Never).stop, StopReason::Completed);
    }

    #[test]
    fn r5_a_file_that_fails_the_identity_check_is_skipped_and_recorded_and_the_rest_continues() {
        let mut b = Fake { refuse_file: Some((0, SkipReason::IdentityChanged)), ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!(r.skipped[&0], SkipReason::IdentityChanged);
        assert_eq!((r.stop, r.touched_bytes), (StopReason::Completed, 2 * MIB));
        let mut b = Fake { refuse_file: Some((1, SkipReason::SharingViolation)), ..Fake::default() };
        assert_eq!(walk(&mut b, &four_mib(), OPTS, &mut Never).skipped[&1].label(), "sharing_violation");
        let mut b = Fake { refuse_file: Some((1, SkipReason::OutsideRoots)), ..Fake::default() };
        assert_eq!(walk(&mut b, &four_mib(), OPTS, &mut Never).skipped[&1].label(), "outside_allowed_roots");
    }

    #[test]
    fn a_failed_file_is_not_opened_again_for_its_later_windows() {
        let s = set(&[(0, 0, MIB), (0, 200 * MIB, MIB)], vec![file(true)]);
        let mut b = Fake { refuse_file: Some((0, SkipReason::Open(2))), ..Fake::default() };
        let r = walk(&mut b, &plan_windows(&s), OPTS, &mut Never);
        assert_eq!(r.skipped.len(), 1);
        assert!(b.sections.is_empty());
    }

    #[test]
    fn a_read_error_abandons_the_rest_of_that_window_only_and_its_view_is_released() {
        let mut b = Fake { fail_touch_at: Some(1), ..Fake::default() };
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut Never);
        assert_eq!((r.read_errors, r.stop), (1, StopReason::Completed));
        assert_eq!(b.touched.len(), 3); // 첫 파일의 둘째 묶음은 실패, 둘째 파일은 모두 만짐
        assert_eq!(b.unmapped, [1]); // 실패한 묶음의 뷰는 바로 풂
        assert_eq!(r.held.len(), 3);
    }

    #[test]
    fn r3_probe_reports_the_fault_increase_per_sample_and_none_for_unopenable_files() {
        let samples = [Sample { file: 0, offset: 0, length: 4096 }, Sample { file: 1, offset: 8192, length: 4096 }, Sample { file: 0, offset: 4096, length: 4096 }];
        let mut b = Fake { fault_plan: vec![0, 3], refuse_file: Some((1, SkipReason::IdentityChanged)), ..Fake::default() };
        let r = probe(&mut b, &samples, u64::MAX, &mut Never);
        assert_eq!(r.faults, [Some(0), None, Some(3)]);
        assert_eq!(r.est_read_bytes, 3 * FAULT_READ_BYTES); // 4 KiB 표본이어도 폴트 하나는 64 KiB 로 셈
        assert_eq!(b.unmapped.len(), 2);
        let mut b = Fake { faults_unavailable: true, ..Fake::default() };
        let r = probe(&mut b, &samples, u64::MAX, &mut Never);
        assert_eq!((r.faults, r.stop), (vec![None, None, None], StopReason::FaultCountUnavailable));
    }

    #[test]
    fn r3_probe_does_not_start_a_sample_whose_worst_case_exceeds_the_budget_and_checks_the_stop_before_each_sample() {
        let samples: Vec<Sample> = (0..64).map(|i| Sample { file: 0, offset: i * 4096, length: 4096 }).collect();
        let mut b = Fake { fault_plan: vec![1; 64], ..Fake::default() };
        let r = probe(&mut b, &samples, 10 * FAULT_READ_BYTES, &mut Never);
        assert_eq!((r.stop, r.est_read_bytes, r.faults.iter().flatten().count()), (StopReason::BudgetExhausted, 10 * FAULT_READ_BYTES, 10));
        let mut b = Fake::default();
        assert_eq!(probe(&mut b, &samples, FAULT_READ_BYTES - 1, &mut Never).faults.iter().flatten().count(), 0);
        let mut b = Fake::default();
        let r = probe(&mut b, &samples, u64::MAX, &mut StopAfter(0, StopReason::GameStarted));
        assert_eq!((r.stop, b.touched.len()), (StopReason::GameStarted, 0));
    }

    #[test]
    fn r5_without_a_fault_count_the_walk_does_not_start() {
        let mut b = Fake { faults_unavailable: true, ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.stop, r.bundles), (StopReason::FaultCountUnavailable, 0));
        assert!(b.touched.is_empty() && b.sections.is_empty());
    }

    #[test]
    fn r5_a_failed_query_midway_counts_everything_since_the_last_check_as_read_and_stops() {
        let mut b = Fake { fail_queries_from: Some(1), ..Fake::default() }; // 처음 조회만 성공
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.stop, r.est_read_bytes), (StopReason::FaultCountUnavailable, 4 * MIB));
    }
}
