//! 범위 목록을 1 MiB 이하 묶음으로 등급이 높은 쪽부터(같은 등급 안에서는 물리 위치 순서로) 접근하는 단계 (R-5, 5.1).
//! 게임 시작 시 접근이 운영체제에서 하는 일(열기·매핑·읽기·하드 폴트 수 조회)은 `TouchBackend` 로 받고, 이 모듈은 순서·멈춤·예산 규칙만 가집니다.
//! 시계도 읽지 않습니다: 묶음마다 걸린 시간은 백엔드가 재어 돌려주고, 단계 전체의 경과 시간은 호출한 쪽이 잽니다.
//!
//! 게임이 실행 중이 아닐 때의 예열과 캐시 점검은 `guarded_walk` 에서 실제 파일 읽기로 처리하고, 이 모듈은 게임이 실행된 순간의 게임 시작 시 접근만 맡습니다.
//! 매핑을 유지할 수 없는 파일(`hold: false`)은 어떤 플레이에서도 섹션을 만들지 않도록 입력에서 먼저 뺍니다 (섹션을 만들면 그 파일의 캐시가 버려짐).
//! 게임 시작 시 접근이 일으킨 읽기는 하드 폴트 수로 어림해 예산에 넣습니다: 메모리에 있던 묶음은 예산을 쓰지 않고, 캐시에 없는 파일에 접근하면 하루 누계에 반영합니다.
//! 하드 폴트 조회는 약 수 ms 의 CPU 가 들므로 묶음마다 하지 않고 64 MiB 마다 (느린 조각이 나오면 8 MiB 마다) 합니다 (`StandbyTouch.cs` 와 같은 방식, R-11).
//! 게임 시작 시 접근처럼 한도(메모리에 없던 비율·어림한 읽기 상한)를 둔 단계는 처음 8 MiB 동안만 1 MiB 를 접근할 때마다 조회해 한도를 일찍 봅니다.

use crate::constants::{BUNDLE_BYTES, FAULT_CHECK_BYTES, FAULT_READ_BYTES, MAX_GRADE, MIB, SUSPECT_CHECK_BYTES, SUSPECT_CHECK_MIN_MS, SUSPECT_MIN_MS, SUSPECT_MS_PER_MIB, VIEW_RUN_BYTES};
use crate::plan::SetData;
use std::collections::{BTreeMap, HashSet};

/// 창 하나가 포함하는 파일 안 구간의 폭 상한 (`StandbyTouch.ViewBytes`): 읽기 오류가 나면 그 창의 나머지를 포기하므로 창을 이만큼으로 제한합니다. 뷰의 시작은 할당 단위의 배수여야 합니다.
pub const VIEW_BYTES: u64 = 64 << 20;
pub const VIEW_GRANULARITY: u64 = 64 << 10;

/// 같은 파일에서 같은 등급으로 바로 이어지는 범위들을 묶은 것. 섹션(파일 열기·신원 대조)은 창마다 한 번 만들고, 뷰는 `runs` 마다 만듭니다.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Window {
    pub file: usize,
    pub grade: u8,
    /// 할당 단위로 내린 창 시작.
    pub start: u64,
    pub end: u64,
    /// 접근할 묶음 (파일 안 오프셋, 길이). 하나가 BUNDLE_BYTES 이하이고 범위 목록의 순서 그대로.
    pub bundles: Vec<(u64, u64)>,
}

impl Window {
    /// 한 뷰에 포함되는 묶음들: 파일 안에서 빈틈 없이 이어지고 합이 `VIEW_RUN_BYTES` 이하입니다 (뷰 수를 줄이되 단계 해제가 잘게 해제되게).
    pub fn runs(&self) -> Vec<&[(u64, u64)]> {
        let mut runs = Vec::new();
        let (mut from, mut bytes) = (0usize, 0u64);
        for (i, &(offset, len)) in self.bundles.iter().enumerate() {
            let contiguous = i > from && self.bundles[i - 1].0 + self.bundles[i - 1].1 == offset;
            if i > from && (!contiguous || bytes + len > VIEW_RUN_BYTES) {
                runs.push(&self.bundles[from..i]);
                (from, bytes) = (i, 0);
            }

            bytes += len;
        }

        if from < self.bundles.len() {
            runs.push(&self.bundles[from..]);
        }

        runs
    }
}

/// 범위 목록의 범위를 등급이 높은 쪽부터, 같은 등급 안에서는 범위 목록의 순서(물리 위치 순서) 그대로 창 단위로 묶습니다.
/// `allowed_roots` 밖 파일과 매핑을 유지할 수 없는 파일(`hold: false`)은 뺍니다 (건너뜀은 호출한 쪽이 따로 셈).
pub fn plan_windows(set: &SetData) -> Vec<Window> {
    let mut windows: Vec<Window> = Vec::new();
    for grade in (0..=MAX_GRADE).rev() {
        for r in set.ranges.iter().filter(|r| r.grade == grade && set.files[r.file].in_roots && set.files[r.file].hold) {
            let start = r.offset & !(VIEW_GRANULARITY - 1);
            let end = r.offset + r.length;
            let bundles = split_bundles(r.offset, r.length);
            match windows.last_mut() {
                Some(w) if w.grade == grade && w.file == r.file && end.max(w.end) - start.min(w.start) <= VIEW_BYTES => {
                    w.start = w.start.min(start);
                    w.end = w.end.max(end);
                    w.bundles.extend(bundles);
                }
                _ => windows.push(Window { file: r.file, grade, start, end, bundles }),
            }
        }
    }

    windows
}

fn split_bundles(offset: u64, length: u64) -> Vec<(u64, u64)> {
    (0..length.div_ceil(BUNDLE_BYTES)).map(|i| (offset + i * BUNDLE_BYTES, BUNDLE_BYTES.min(length - i * BUNDLE_BYTES))).collect()
}

/// 묶음 하나를 포함하는 뷰의 (파일 안 시작, 길이): 시작은 할당 단위(64 KiB)의 배수로 내림.
pub fn view_span(offset: u64, len: u64) -> (u64, u64) {
    let start = offset & !(VIEW_GRANULARITY - 1);
    (start, offset + len - start)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum SkipReason {
    /// 파일이 없거나 열 수 없음 (오류 번호).
    Open(i32),
    /// 열 때 공유 위반.
    SharingViolation,
    /// 파일 ID·길이·수정 시각이 계획 파일과 다름.
    IdentityChanged,
    /// 열린 핸들의 최종 경로(정션·링크를 따라간 뒤)가 허용 폴더 밖.
    OutsideRoots,
    /// 열린 핸들의 속성에 스파스 표시가 있음: 섹션을 만들면 그 파일의 캐시가 버려지므로 매핑하지 않습니다.
    Sparse,
    /// 열린 핸들의 속성을 조회하지 못해 스파스인지 알 수 없음: 건너뜁니다.
    AttributesUnknown,
    /// 계획 파일에서 `hold: false` 인 파일: 섹션을 만들지 않습니다.
    HoldNotAllowed,
    /// 섹션 만들기나 뷰 매핑 실패 (오류 번호).
    Map(i32),
    OplockNotGranted(i32),
    OplockBroken,
    Read(i32),
    ResponseThreadUnavailable,
    /// CancelIoEx·핸들 닫기 뒤에도 완료가 확인되지 않아 I/O 버퍼를 보존했습니다.
    IoCompletionUnconfirmed,
    /// 읽기 복사 버퍼를 할당하지 못함 (R4 회차를 멈춥니다).
    OutOfMemory,
    /// 열 때 프로세스 표본을 완전하게 수집하지 못해 게임이 실행 중인지 알 수 없음 (게임이 실행 중이 아닐 때만 예열하는 파일): 그 파일은 건너뜁니다.
    ProcessSampleUnavailable,
    /// 이 순회 중에 변경 알림이 온 유휴 전용 파일: 읽던 것을 멈추고 이 순회에서는 다시 열지 않습니다.
    FileChanged,
}

impl SkipReason {
    pub fn label(&self) -> &'static str {
        match self {
            SkipReason::Open(_) => "open_failed",
            SkipReason::SharingViolation => "sharing_violation",
            SkipReason::IdentityChanged => "identity_changed",
            SkipReason::OutsideRoots => "outside_allowed_roots",
            SkipReason::Sparse => "sparse_file",
            SkipReason::AttributesUnknown => "attributes_unknown",
            SkipReason::HoldNotAllowed => "hold_not_allowed",
            SkipReason::Map(_) => "map_failed",
            SkipReason::OplockNotGranted(_) => "oplock_not_granted",
            SkipReason::OplockBroken => "oplock_broken",
            SkipReason::Read(_) => "read_failed",
            SkipReason::ResponseThreadUnavailable => "response_thread_unavailable",
            SkipReason::IoCompletionUnconfirmed => "io_completion_unconfirmed",
            SkipReason::OutOfMemory => "out_of_memory",
            SkipReason::ProcessSampleUnavailable => "process_sample_unavailable",
            SkipReason::FileChanged => "file_changed",
        }
    }
}

/// 단계가 멈춘 사유.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StopReason {
    Completed,
    /// 게임 프로세스 읽기 누계(캐시 적중 포함)가 최근 5초에 80 MiB 를 넘음.
    GameReadRate,
    /// 가용 메모리가 하한에 닿음: 유지 중인 것은 두고, 매핑을 유지하는 동안의 단계 해제가 이어받습니다.
    LowMemory,
    /// 가용 메모리를 조회하지 못함.
    MemoryUnknown,
    /// 시스템의 메모리 부족 알림이 켜졌거나 커밋 여유가 모자람: 만든 뷰를 유지하지 않고 모두 해제함.
    MemoryEmergency,
    /// 처음 매핑을 유지할 때의 한도(가용 − 하한 − 여유)만큼 접근함.
    TouchCap,
    /// 유지 중인 뷰 수가 상한에 닿음: 등급이 낮은 쪽은 유지하지 않습니다.
    ViewCap,
    Deadline,
    GameStarted,
    /// 단계 도중 그 게임이 끝남 (20초 유예가 지난 플레이 종료).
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
    /// 게임이 실행된 순간의 게임 시작 시 접근 중 그 게임의 업데이트 프로세스가 실행됨.
    UpdateProcess,
    /// 범위 목록 파일의 변경 알림이 오거나 변경 감시를 세우지 못함.
    FilesChanged,
    /// 계획 파일의 길이·수정 시각이 바뀜: 단계가 끝난 뒤 바로 다시 읽음.
    PlanChanged,
    /// 읽기 예산(하루 상한이나 이번 허용량)을 다 씀.
    BudgetExhausted,
    /// 게임별 하루 읽기 할당량을 다 씀.
    GameBudgetExhausted,
    /// 접근한 범위에서 메모리에 없던 비율이 10% 를 넘음.
    ColdPageShareExceeded,
    /// 게임 시작 시 접근의 하드 폴트 읽기 어림 상한에 닿음.
    ColdReadCap,
    /// 하드 폴트 수를 읽을 수 없어 읽은 양을 가릴 수 없음.
    FaultCountUnavailable,
}

impl StopReason {
    pub fn label(self) -> &'static str {
        match self {
            StopReason::Completed => "completed",
            StopReason::GameReadRate => "game_process_read_total_over_80MiB_in_5s_(cache_hits_included)",
            StopReason::LowMemory => "low_available_memory",
            StopReason::MemoryUnknown => "available_memory_unknown",
            StopReason::MemoryEmergency => "system_low_memory_or_commit_low",
            StopReason::TouchCap => "first_grab_cap_reached",
            StopReason::ViewCap => "held_view_cap_reached",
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
            StopReason::BudgetExhausted => "read_budget_exhausted",
            StopReason::GameBudgetExhausted => "game_daily_read_budget_exhausted",
            StopReason::ColdPageShareExceeded => "cold_page_share_over_10_percent",
            StopReason::ColdReadCap => "start_touch_read_cap_reached",
            StopReason::FaultCountUnavailable => "fault_count_unavailable",
        }
    }

    /// 단계가 이 사유로 끝났을 때 접근한 뷰를 계속 유지할 수 있는가. 기한·서비스 멈춤·게임 부재·모호성·업데이트·계획 파일 변경·메모리 조회 실패처럼
    /// 곧바로 해제해야 하는 사유이면 유지하지 않고 바로 해제합니다 (유지했다 해제하는 사이의 지연도 없앰).
    /// 가용 메모리가 하한에 닿은 경우(`LowMemory`)는 이미 유지 중인 것을 전부 해제하지 않고 매핑을 유지하는 동안의 단계 해제가 이어받습니다.
    /// 범위 목록 파일 변경(`FilesChanged`)은 바뀐 파일의 뷰만 해제하면 되므로 일단 유지하고, 호출한 쪽이 알림을 처리하며 그 파일의 뷰를 바로 해제합니다
    /// (변경 감시 실패나 경로를 알 수 없는 알림이면 그 게임의 뷰를 전부 해제함).
    pub fn keeps_views(self) -> bool {
        matches!(
            self,
            StopReason::Completed
                | StopReason::GameReadRate
                | StopReason::BudgetExhausted
                | StopReason::GameBudgetExhausted
                | StopReason::ColdPageShareExceeded
                | StopReason::ColdReadCap
                | StopReason::Overlap
                | StopReason::LowMemory
                | StopReason::TouchCap
                | StopReason::ViewCap
                | StopReason::FilesChanged
        )
    }
}

/// 운영체제 쪽이 하는 일 (테스트는 가짜로 바꿈).
pub trait TouchBackend {
    /// 파일 하나를 연 섹션. 버려질 때 닫힘.
    type Section;
    /// 뷰 하나. 복사할 수 없는 소유 값이라 버려지면 해제됨.
    type View;

    /// 범위 목록의 파일을 열어 신원과 최종 경로를 대조하고 스파스가 아닌지 확인한 뒤 읽기 전용 섹션을 만듭니다. 파일 핸들은 바로 닫습니다.
    fn open_section(&mut self, file: usize) -> Result<Self::Section, SkipReason>;

    /// 파일 안 `[start, start + len)` 를 뷰로 매핑합니다. `start` 는 할당 단위(64 KiB)의 배수.
    fn map_view(&mut self, section: &Self::Section, start: u64, len: u64) -> Result<Self::View, SkipReason>;

    /// 뷰 안 `[offset, offset + len)` (뷰 시작 기준) 를 읽어 작업 집합에 올립니다. 성공하면 걸린 시간(ms), 읽을 수 없거나 범위가 어긋나면 None.
    fn touch(&mut self, view: &Self::View, offset_in_view: u64, len: u64) -> Option<f64>;

    fn unmap(&mut self, view: Self::View);

    /// 이 프로세스의 하드 폴트 수 누계 (조회 실패는 None).
    fn hard_faults(&mut self) -> Option<u32>;
}

/// 파일을 열기 직전의 관문 결과: 열거나, 그 파일만 건너뛰거나, 순회를 멈춥니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OpenGate {
    Open,
    Skip(SkipReason),
    Stop(StopReason),
}

/// 묶음을 시작하기 전마다 불러 멈출지 묻습니다 (프로세스 표본·가용 메모리·기한·취소·변경 신호는 호출한 쪽이 봄).
pub trait StopCheck {
    fn should_stop(&mut self, touched_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason>;

    /// 파일을 열기 직전마다 부릅니다 (`should_stop` 다음). 기본은 그냥 엶: 유휴 전용 파일처럼 열기 직전에 따로 확인할 것이 있는 호출자만 바꿉니다.
    fn before_open(&mut self, _file: usize) -> OpenGate {
        OpenGate::Open
    }

    /// 읽는 도중 (묶음 진행 1 MiB 마다) 그 파일을 더 읽지 말아야 하는가: 그 파일에만 해당하는 변경 알림용입니다.
    fn file_interrupted(&mut self, _file: usize) -> bool {
        false
    }

    /// ReadFile 을 실제로 호출하기 직전에 요청 길이를 예산 진행량에 반영합니다.
    fn on_read_request(&mut self, _bytes: u64) {}

    /// 기본 구현은 바로 발행합니다. R4 는 중단 표시와 ReadFile 발행을 잠금으로 직렬화합니다.
    fn with_read_issue(&mut self, bytes: u64, issue: &mut dyn FnMut() -> bool) -> bool {
        if issue() {
            self.on_read_request(bytes);
            true
        } else {
            false
        }
    }

    fn should_interrupt(&mut self, touched_bytes: u64, next_bundle_bytes: u64) -> Option<StopReason> {
        self.should_stop(touched_bytes, next_bundle_bytes)
    }

    /// 겹친 읽기의 실제 캐시 미스 바이트 누계를 알립니다 (호출한 쪽이 예산을 단계 도중에도 저장하게 함).
    fn on_read_progress(&mut self, _read_bytes: u64) {}

    fn on_cache_read(&mut self, _cache_hit: bool, _bytes: u64, _elapsed_ms: f64) {}

    /// R4: 캐시 밖(디스크)으로 간 것으로 분류한 요청을 취소 완료를 기다리기 전에 알립니다.
    fn on_disk_read(&mut self, _bytes: u64) {}

    fn stop_for_read_delay(&mut self) -> Option<StopReason> {
        None
    }
}

#[derive(Debug, Clone, Copy)]
pub struct WalkOptions {
    /// 접근한 뷰를 해제하지 않고 유지함 (매핑을 유지하는 플레이).
    pub keep_views: bool,
    /// 읽기로 어림한 양이 이 값을 넘지 않게 멈춤. 다음 묶음의 최악(전부 디스크 읽기) 비용이 남은 예산을 넘으면 그 묶음을 시작하지 않습니다.
    pub read_budget_bytes: u64,
    /// 접근하는 양의 상한 (처음 매핑을 유지할 때의 한도: 가용 메모리 − 하한 − 여유). 다음 묶음을 더하면 넘는 순간 멈춥니다.
    pub touch_cap_bytes: u64,
    /// 유지할 뷰 수의 상한: 매핑을 유지하는 플레이에서 이 수만큼 유지했으면 새 뷰를 만들지 않고 멈춥니다.
    pub max_views: usize,
    /// 일부 게임 시작 시 접근에서 묶음마다 폴트를 재고, 읽은 비율이 이 비율을 넘으면 멈춥니다.
    pub stop_when_cold_share_exceeds: Option<f64>,
    /// 하드 폴트 수로 어림한 읽기의 추가 상한.
    pub max_est_read_bytes: u64,
    /// 이 단계에 적용한 읽기 예산을 다 썼을 때 기록할 사유.
    pub read_budget_stop_reason: StopReason,
}

impl WalkOptions {
    /// 메모리 한도와 뷰 수 상한이 없는 설정 (테스트와 실측 도구용).
    pub const fn unlimited(keep_views: bool, read_budget_bytes: u64) -> Self {
        Self {
            keep_views,
            read_budget_bytes,
            touch_cap_bytes: u64::MAX,
            max_views: usize::MAX,
            stop_when_cold_share_exceeds: None,
            max_est_read_bytes: u64::MAX,
            read_budget_stop_reason: StopReason::BudgetExhausted,
        }
    }
}

/// 접근한 뷰 하나. 매핑을 유지하는 범위는 이 뷰 안에서 실제로 접근한 앞부분뿐입니다.
#[derive(Debug)]
pub struct HeldView<V> {
    pub view: V,
    pub file: usize,
    pub grade: u8,
    /// 파일 안에서 뷰가 시작한 오프셋.
    pub file_offset: u64,
    /// 뷰 안에서 접근한 구간의 시작과 길이: 작업 집합에 실제로 남은 양을 이 구간만 셈하려고 둠.
    pub offset_in_view: u64,
    pub bytes: u64,
}

#[derive(Debug)]
pub struct WalkReport<V> {
    pub stop: StopReason,
    pub touched_bytes: u64,
    pub bundles: u64,
    pub hard_faults: u64,
    /// 하드 폴트 수로 어림한 읽은 양 (조회 구간마다 `min(폴트 수 × 64 KiB, 그 구간에서 접근한 양)` 을 더함).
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

pub fn read_share_exceeds(read_bytes: u64, touched_bytes: u64, limit: f64) -> bool {
    touched_bytes > 0 && read_bytes as f64 / touched_bytes as f64 > limit
}

/// 하드 폴트 조회 구간의 셈: 앞의 조회 뒤 접근한 양과 걸린 시간.
struct Meter {
    before: Option<u32>,
    since_bytes: u64,
    since_ms: f64,
}

impl Meter {
    /// 폴트 수를 조회해 앞의 조회 뒤 읽은 양을 어림해 보고에 더합니다. 조회에 실패하면 그 구간을 모두 읽은 것으로 셉니다 (읽은 양을 잴 수 없음).
    fn check<B: TouchBackend>(&mut self, backend: &mut B, report: &mut WalkReport<B::View>) -> Option<StopReason> {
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
        None
    }
}

/// 한 단계 동안 바뀌는 상태 (`walk` 와 `touch_run` 이 함께 씀).
struct Walk<'a, B: TouchBackend> {
    backend: &'a mut B,
    report: WalkReport<B::View>,
    meter: Meter,
    opts: WalkOptions,
    stop: &'a mut dyn StopCheck,
    bad_files: HashSet<usize>,
}

/// 한 뷰(`run`)를 만든 뒤의 처리.
enum RunEnd {
    /// 모두 만졌거나 멈춤 (이 창의 나머지는 `Walk.report.stop` 으로 가름).
    Done,
    /// 매핑·읽기 실패: 이 창의 나머지는 포기.
    WindowAbandoned,
}

impl<B: TouchBackend> Walk<'_, B> {
    /// 다음 묶음(`len` 바이트)을 시작해도 되는가: 멈춤 신호 → 처음 매핑을 유지할 때의 한도 → 뷰 수 상한 → 읽기 예산 순으로 보고, 안 되면 사유를 `report.stop` 에 둡니다.
    /// 파일을 열고 섹션을 만들기 전에도 같은 판정을 하려고 `touch_run` 에서 떼어 냈습니다.
    fn admit(&mut self, len: u64, new_view: bool) -> bool {
        if let Some(why) = self.stop.should_stop(self.report.touched_bytes, len) {
            self.report.stop = why;
            return false;
        }

        if self.report.touched_bytes + len > self.opts.touch_cap_bytes {
            self.report.stop = StopReason::TouchCap;
            return false;
        }

        if new_view && self.opts.keep_views && self.report.held.len() >= self.opts.max_views {
            self.report.stop = StopReason::ViewCap;
            return false;
        }

        // 다음 묶음이 전부 디스크 읽기라도 남은 예산 안인지: 아니면 앞 구간의 읽기를 먼저 재서 확정한 뒤 다시 따짐
        if self.report.est_read_bytes + self.meter.since_bytes + len > self.opts.read_budget_bytes {
            if self.meter.since_bytes > 0 {
                let outcome = self.meter.check(self.backend, &mut self.report);
                self.stop.on_read_progress(self.report.est_read_bytes);
                if let Some(why) = outcome {
                    self.report.stop = why;
                    return false;
                }
            }

            if self.report.est_read_bytes + len > self.opts.read_budget_bytes {
                self.report.stop = self.opts.read_budget_stop_reason;
                return false;
            }
        }

        true
    }

    /// 이어지는 묶음 하나의 뷰를 한 번 매핑하고 묶음마다 접근합니다 (멈춘 뒤에는 새 묶음을 시작하지 않고, 접근하지 못한 나머지는 유지하지 않음).
    /// 매핑을 유지하는 플레이이면 접근한 앞부분만 유지 중인 뷰로 남기고, 아니면 해제합니다.
    fn touch_run(&mut self, w: &Window, section: &B::Section, run: &[(u64, u64)]) -> RunEnd {
        let run_start = run[0].0;
        let run_end = run[run.len() - 1].0 + run[run.len() - 1].1;
        let (view_start, view_len) = view_span(run_start, run_end - run_start);
        let mut view: Option<B::View> = None;
        let mut touched = 0u64;
        let mut end = RunEnd::Done;
        for &(offset, len) in run {
            if !self.admit(len, view.is_none()) {
                break;
            }

            if view.is_none() {
                match self.backend.map_view(section, view_start, view_len) {
                    Ok(v) => view = Some(v),
                    Err(why) => {
                        self.bad_files.insert(w.file);
                        self.report.skipped.entry(w.file).or_insert(why);
                        end = RunEnd::WindowAbandoned;
                        break;
                    }
                }
            }

            let Some(ms) = view.as_ref().and_then(|v| self.backend.touch(v, offset - view_start, len)) else {
                self.report.read_errors += 1;
                self.meter.since_bytes += len; // 복사하지 못한 요청도 디스크를 읽으려 했을 수 있으므로 다음 조회 구간에 넣음
                touched = 0; // 읽기가 실패한 뷰는 앞서 접근한 묶음까지 모두 해제함 (StandbyTouch 와 같이 그 창의 나머지는 포기)
                end = RunEnd::WindowAbandoned;
                break;
            };

            touched += len;
            self.report.touched_bytes += len;
            self.report.bundles += 1;
            self.meter.since_bytes += len;
            self.meter.since_ms += ms;
            let suspect = ms > SUSPECT_MIN_MS.max(SUSPECT_MS_PER_MIB * len as f64 / MIB as f64);
            self.report.suspect_pieces += u64::from(suspect);
            // 한도를 둔 단계는 처음 SUSPECT_CHECK_BYTES 까지만 1 MiB 를 접근할 때마다 조회하고(조회마다 수 ms 의 CPU, 작은 범위가 많아도 조회 수는 접근한 양에 비례), 그 뒤는 기존 주기로 돌아갑니다.
            let limited = self.opts.stop_when_cold_share_exceeds.is_some() || self.opts.max_est_read_bytes != u64::MAX;
            let due = (limited && self.report.touched_bytes <= SUSPECT_CHECK_BYTES && self.meter.since_bytes >= MIB)
                || self.meter.since_bytes >= FAULT_CHECK_BYTES
                || (suspect && self.meter.since_bytes >= SUSPECT_CHECK_BYTES && self.meter.since_ms >= SUSPECT_CHECK_MIN_MS);
            if due {
                let outcome = self.meter.check(self.backend, &mut self.report);
                self.stop.on_read_progress(self.report.est_read_bytes);
                if let Some(why) = outcome {
                    self.report.stop = why;
                    break;
                }
                if self.opts.stop_when_cold_share_exceeds.is_some_and(|limit| read_share_exceeds(self.report.est_read_bytes, self.report.touched_bytes, limit)) {
                    self.report.stop = StopReason::ColdPageShareExceeded;
                    break;
                }
                if self.report.est_read_bytes >= self.opts.max_est_read_bytes {
                    self.report.stop = StopReason::ColdReadCap;
                    break;
                }
            }
        }

        if let Some(v) = view {
            if self.opts.keep_views && touched > 0 {
                self.report.held.push(HeldView { view: v, file: w.file, grade: w.grade, file_offset: view_start, offset_in_view: run_start - view_start, bytes: touched });
            } else {
                self.backend.unmap(v);
            }
        }

        end
    }
}

/// 창을 순서대로 접근합니다. 멈춘 뒤에는 새 묶음을 시작하지 않고, 접근하지 못한 나머지는 뷰를 만들지도 유지하지도 않습니다 (5.1).
pub fn walk<B: TouchBackend>(backend: &mut B, windows: &[Window], opts: WalkOptions, stop: &mut dyn StopCheck) -> WalkReport<B::View> {
    let report = WalkReport {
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
    let meter = Meter { before: backend.hard_faults(), since_bytes: 0, since_ms: 0.0 };
    let mut state = Walk { backend, report, meter, opts, stop, bad_files: HashSet::new() };
    if state.meter.before.is_none() {
        state.report.stop = StopReason::FaultCountUnavailable;
        return state.report;
    }

    'windows: for w in windows {
        if state.bad_files.contains(&w.file) {
            continue;
        }

        // 허락·멈춤·한도·예산 판정은 파일을 열고 섹션을 만들기 전에 (이 창의 첫 묶음 기준)
        if !state.admit(w.bundles.first().map_or(0, |b| b.1), true) {
            break;
        }

        let section = match state.backend.open_section(w.file) {
            Ok(s) => s,
            Err(why) => {
                state.bad_files.insert(w.file);
                state.report.skipped.entry(w.file).or_insert(why);
                continue;
            }
        };

        for run in w.runs() {
            let end = state.touch_run(w, &section, run);
            if state.report.stop != StopReason::Completed {
                break 'windows;
            }

            if matches!(end, RunEnd::WindowAbandoned) {
                break;
            }
        }
    }

    // 마지막 조회 뒤 접근한 양도 예산에 넣음 (멈춘 사유가 무엇이든)
    if state.meter.since_bytes > 0 {
        let outcome = state.meter.check(state.backend, &mut state.report);
        state.stop.on_read_progress(state.report.est_read_bytes);
        if state.report.stop == StopReason::Completed {
            state.report.stop = outcome.unwrap_or(StopReason::Completed);
        }
    }

    state.report
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::KIB;
    use crate::plan::{Range, SetFile, SetSource};

    fn file(in_roots: bool) -> SetFile {
        SetFile { path: "x".into(), file_ref: 1, length: 1 << 40, mtime_filetime: 0, in_roots, hold: true, change_time: None }
    }

    fn set(ranges: &[(usize, u64, u64)], files: Vec<SetFile>) -> SetData {
        let graded: Vec<_> = ranges.iter().map(|&(file, offset, length)| (file, offset, length, 0)).collect();
        set_graded(&graded, files)
    }

    fn set_graded(ranges: &[(usize, u64, u64, u8)], files: Vec<SetFile>) -> SetData {
        let ranges: Vec<Range> = ranges.iter().map(|&(file, offset, length, grade)| Range { file, offset, length, grade }).collect();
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
            fingerprint: 0,
        }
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

    // ---- 단계 ----

    #[derive(Default)]
    struct Fake {
        faults: u32,
        /// 접근 호출 번호(0부터)별로 늘릴 하드 폴트 수.
        fault_plan: Vec<u32>,
        /// 접근 호출 번호별 걸린 시간(ms). 없으면 0.1.
        piece_ms: Vec<f64>,
        touched: Vec<(u64, u64)>,
        sections: Vec<usize>,
        /// 뷰로 매핑한 (파일 안 시작, 길이): 실제 매핑 길이를 테스트함.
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
                    return Err(*why);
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

    const OPTS: WalkOptions = WalkOptions::unlimited(false, u64::MAX);

    fn four_mib() -> Vec<Window> {
        plan_windows(&set(&[(0, 0, 2 * MIB), (1, 0, 2 * MIB)], vec![file(true), file(true)]))
    }

    /// 파일 하나에 `mib` MiB 를 이어 놓은 범위 목록의 창.
    fn one_file(mib: u64) -> Vec<Window> {
        plan_windows(&set(&[(0, 0, mib * MIB)], vec![file(true)]))
    }

    #[test]
    fn r5_touches_every_bundle_in_order_and_unmaps_each_view_when_not_holding() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.stop, r.touched_bytes, r.bundles), (StopReason::Completed, 4 * MIB, 4));
        assert_eq!(b.touched.len(), 4);
        assert_eq!(b.unmapped, [0, 1]); // 파일마다 이어진 두 묶음이 뷰 하나
        assert_eq!(b.views, [(0, 2 * MIB), (0, 2 * MIB)]);
        assert_eq!(b.sections, [0, 1]); // 섹션은 창마다 한 번
        assert!(r.held.is_empty());
    }

    #[test]
    fn r6_the_hold_arm_keeps_one_view_per_run_of_touched_bundles_with_its_real_length() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut Never);
        assert_eq!(r.held.iter().map(|h| (h.file, h.bytes)).collect::<Vec<_>>(), [(0, 2 * MIB), (1, 2 * MIB)]);
        assert_eq!(b.views, [(0, 2 * MIB), (0, 2 * MIB)]);
        assert!(b.unmapped.is_empty());
    }

    #[test]
    fn r6_the_held_range_is_only_the_touched_bundles_when_the_walk_stops_inside_a_two_mib_run() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(MIB, StopReason::GameReadRate));
        assert_eq!((r.stop, r.touched_bytes, b.touched.len()), (StopReason::GameReadRate, MIB, 1));
        assert_eq!(r.held.iter().map(|h| (h.file, h.bytes)).collect::<Vec<_>>(), [(0, MIB)]); // 유지 중인 범위는 접근한 앞부분뿐
                                                                                              // 이어진 두 묶음이 뷰 하나라 뷰는 2 MiB 로 매핑되지만, 둘째 파일은 열지도 않음
        assert_eq!(b.views, [(0, 2 * MIB)]);
        assert_eq!(b.sections, [0]);
    }

    #[test]
    fn r6_a_run_that_does_not_start_on_the_allocation_granularity_maps_from_the_rounded_down_start() {
        let s = set(&[(0, 69_632, 2 * MIB)], vec![file(true)]);
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(MIB, StopReason::GameReadRate));
        assert_eq!(b.views, [(65_536, 2 * MIB + 4096)]);
        assert_eq!((r.held[0].offset_in_view, r.held[0].bytes), (4096, MIB));
    }

    #[test]
    fn r5_nothing_is_mapped_or_held_when_the_stop_comes_before_the_first_bundle() {
        let mut b = Fake::default();
        let r = walk(&mut b, &four_mib(), WalkOptions { keep_views: true, ..OPTS }, &mut StopAfter(0, StopReason::LowMemory));
        assert!(r.held.is_empty() && b.touched.is_empty() && b.views.is_empty());
        assert!(b.sections.is_empty(), "멈춤 판정은 파일을 열고 섹션을 만들기 전에 함");
    }

    #[test]
    fn r6_which_stop_reasons_let_the_touched_views_stay_held() {
        for kept in [
            StopReason::Completed,
            StopReason::GameReadRate,
            StopReason::BudgetExhausted,
            StopReason::GameBudgetExhausted,
            StopReason::ColdPageShareExceeded,
            StopReason::ColdReadCap,
            StopReason::Overlap,
            StopReason::LowMemory,
            StopReason::TouchCap,
            StopReason::ViewCap,
            StopReason::FilesChanged,
        ] {
            assert!(kept.keeps_views(), "{kept:?}");
        }

        for released in [
            StopReason::Deadline,
            StopReason::MemoryUnknown,
            StopReason::MemoryEmergency,
            StopReason::ServiceStopping,
            StopReason::GameAbsent,
            StopReason::GameEnded,
            StopReason::Ambiguous,
            StopReason::UpdateProcess,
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
        assert_eq!(r.est_read_bytes, 4 * MIB); // 104 × 64 KiB = 6.5 MiB 이지만 접근한 양(4 MiB)을 넘을 수 없음
        let mut b = Fake { fault_plan: vec![0, 3, 0, 1], ..Fake::default() };
        let r = walk(&mut b, &four_mib(), OPTS, &mut Never);
        assert_eq!((r.hard_faults, r.est_read_bytes), (4, 4 * FAULT_READ_BYTES));
    }

    #[test]
    fn hold_arm_stops_after_a_cold_bundle_pushes_the_missing_share_over_ten_percent() {
        let mut mapper = Fake { fault_plan: vec![0, 4, 0, 0], ..Fake::default() };
        let options = WalkOptions { keep_views: true, stop_when_cold_share_exceeds: Some(0.10), max_est_read_bytes: 4 * MIB, ..OPTS };
        let report = walk(&mut mapper, &four_mib(), options, &mut Never);
        assert_eq!(report.stop, StopReason::ColdPageShareExceeded);
        assert_eq!((report.touched_bytes, report.est_read_bytes), (2 * MIB, 256 * KIB));
        assert_eq!(mapper.touched.len(), 2, "새 묶음을 더 시작하지 않음");
        assert_eq!(report.held.iter().map(|view| view.bytes).sum::<u64>(), 2 * MIB);
    }

    #[test]
    fn hold_arm_keeps_touching_a_fully_cached_set_and_the_estimated_read_cap_stays_available() {
        let mut mapper = Fake::default();
        let set = set(&[(0, 0, 4 * MIB)], vec![file(true)]);
        let options = WalkOptions { keep_views: true, stop_when_cold_share_exceeds: Some(0.10), max_est_read_bytes: 4 * MIB, ..OPTS };
        let report = walk(&mut mapper, &plan_windows(&set), options, &mut Never);
        assert_eq!((report.stop, report.touched_bytes, report.est_read_bytes), (StopReason::Completed, 4 * MIB, 0));
        assert_eq!(report.held.iter().map(|view| view.bytes).sum::<u64>(), 4 * MIB);
    }

    #[test]
    fn hold_arm_stops_at_the_estimated_read_cap() {
        let mut mapper = Fake { fault_plan: vec![16, 16, 16, 16], ..Fake::default() };
        let options = WalkOptions { keep_views: true, max_est_read_bytes: 2 * MIB, ..OPTS };
        let report = walk(&mut mapper, &four_mib(), options, &mut Never);
        assert_eq!((report.stop, report.est_read_bytes, report.touched_bytes), (StopReason::ColdReadCap, 2 * MIB, 2 * MIB));
        assert_eq!(mapper.touched.len(), 2);
    }

    #[test]
    fn r11_the_fault_count_is_queried_every_64_mib_not_every_bundle() {
        let mut b = Fake::default();
        let r = walk(&mut b, &one_file(130), OPTS, &mut Never);
        // 처음 한 번 + 64 MiB·128 MiB 에서 두 번 + 마지막 2 MiB 분량 한 번
        assert_eq!((b.fault_queries, r.checks), (4, 3));
        let mut b = Fake::default();
        let r = walk(&mut b, &one_file(64), OPTS, &mut Never);
        assert!(b.fault_queries <= 3, "64 MiB 를 만지는 데 조회 {}번", b.fault_queries);
        assert_eq!(r.touched_bytes, 64 * MIB);
        // 범위 목록 상한(2,560 MiB)을 모두 접근해도 조회는 40 번 안팎
        let mut b = Fake::default();
        let _ = walk(&mut b, &one_file(2560), OPTS, &mut Never);
        assert!(b.fault_queries <= 2560 / 64 + 2, "{}", b.fault_queries);
    }

    #[test]
    fn the_limited_arm_queries_faults_once_per_mib_only_for_the_first_8_mib() {
        let options = WalkOptions { keep_views: true, stop_when_cold_share_exceeds: Some(0.10), max_est_read_bytes: 4 * MIB, ..OPTS };
        let mut b = Fake::default();
        let r = walk(&mut b, &one_file(256), options, &mut Never);
        assert_eq!(r.touched_bytes, 256 * MIB);
        assert!(b.fault_queries <= 8 + 256 / 64 + 1, "256 MiB 를 만지는 데 조회 {}번", b.fault_queries);

        // 128 KiB 범위 64개(묶음 64개, 모두 8 MiB 안): 조회 수는 묶음 수가 아니라 접근한 양(1 MiB 마다)에 비례
        let small: Vec<_> = (0..64).map(|i| (0, i * MIB, 128 * KIB)).collect();
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&set(&small, vec![file(true)])), options, &mut Never);
        assert_eq!(r.bundles, 64);
        assert!(b.fault_queries <= 8 + 2, "작은 범위 64개를 만지는 데 조회 {}번", b.fault_queries);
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
        // 첫 묶음의 최악(전부 디스크 읽기)부터 예산을 넘으면 하나도 접근하지 않음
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
        assert_eq!(b.unmapped, [0]); // 실패한 묶음이 든 뷰는 바로 해제함 (그 뷰에서 앞서 접근한 묶음도 함께)
        assert_eq!(r.held.len(), 1); // 둘째 파일의 뷰만 쥠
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

    #[test]
    fn r5_windows_are_planned_from_the_highest_grade_down_and_keep_the_set_order_inside_a_grade() {
        let s = set_graded(&[(0, 0, MIB, 2), (0, 10 * MIB, MIB, 7), (1, 0, MIB, 7), (0, 20 * MIB, MIB, 5), (0, 30 * MIB, MIB, 7)], vec![file(true), file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w.iter().map(|w| (w.grade, w.file, w.start)).collect::<Vec<_>>(), [(7, 0, 10 * MIB), (7, 1, 0), (7, 0, 30 * MIB), (5, 0, 20 * MIB), (2, 0, 0)]);
        let mut b = Fake::default();
        let r = walk(&mut b, &w, WalkOptions { keep_views: true, ..OPTS }, &mut Never);
        assert_eq!(r.held.iter().map(|h| h.grade).collect::<Vec<_>>(), [7, 7, 7, 5, 2]);
    }

    #[test]
    fn r5_ranges_of_different_grades_never_share_a_window_even_when_they_touch() {
        let s = set_graded(&[(0, 0, MIB, 7), (0, MIB, MIB, 6)], vec![file(true)]);
        let w = plan_windows(&s);
        assert_eq!(w.iter().map(|w| w.grade).collect::<Vec<_>>(), [7, 6]);
    }

    #[test]
    fn r5_files_that_may_not_be_held_get_no_window_so_no_section_is_ever_made_for_them() {
        let mut not_holdable = file(true);
        not_holdable.hold = false;
        let s = set(&[(0, 0, MIB), (1, 0, MIB)], vec![not_holdable, file(true)]);
        assert_eq!(plan_windows(&s).iter().map(|w| w.file).collect::<Vec<_>>(), [1]);
        for keep_views in [true, false] {
            let mut b = Fake::default();
            let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views, ..OPTS }, &mut Never);
            assert_eq!(b.sections, [1], "keep_views {keep_views}");
            assert!(r.skipped.is_empty());
        }
    }

    #[test]
    fn r5_a_view_covers_contiguous_bundles_up_to_16_mib_and_a_gap_or_the_limit_starts_a_new_view() {
        let w = &plan_windows(&set(&[(0, 0, 20 * MIB)], vec![file(true)]))[0];
        assert_eq!(w.runs().iter().map(|r| r.len()).collect::<Vec<_>>(), [16, 4]);
        let w = &plan_windows(&set(&[(0, 0, 2 * MIB), (0, 3 * MIB, 2 * MIB)], vec![file(true)]))[0];
        assert_eq!(w.runs().iter().map(|r| r.len()).collect::<Vec<_>>(), [2, 2]);
        // 64 KiB 짜리 작은 범위가 이어지면 1 MiB 묶음 하나로 합쳐지지 않고 각자 묶음 (이어지면 한 뷰)
        let w = &plan_windows(&set(&[(0, 0, 65_536), (0, 65_536, 65_536)], vec![file(true)]))[0];
        assert_eq!(w.runs().len(), 1);
    }

    #[test]
    fn r5_the_first_grab_cap_stops_before_the_bundle_that_would_pass_it_and_the_highest_grades_are_the_ones_kept() {
        let s = set_graded(&[(0, 0, 2 * MIB, 1), (1, 0, 2 * MIB, 6)], vec![file(true), file(true)]);
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views: true, touch_cap_bytes: 3 * MIB, ..OPTS }, &mut Never);
        assert_eq!((r.stop, r.touched_bytes), (StopReason::TouchCap, 3 * MIB));
        assert_eq!(r.held.iter().map(|h| (h.file, h.grade, h.bytes)).collect::<Vec<_>>(), [(1, 6, 2 * MIB), (0, 1, MIB)]);
        // 한도가 0 이면 하나도 접근하지 않음
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views: true, touch_cap_bytes: 0, ..OPTS }, &mut Never);
        assert_eq!((r.stop, r.touched_bytes, b.views.len()), (StopReason::TouchCap, 0, 0));
        assert!(b.sections.is_empty(), "한도가 0 이면 파일도 열지 않음");
        // 읽기 예산이 0 이어도 섹션을 만들지 않음
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { read_budget_bytes: 0, ..OPTS }, &mut Never);
        assert_eq!((r.stop, b.sections.len()), (StopReason::BudgetExhausted, 0));
    }

    #[test]
    fn r5_the_view_cap_leaves_the_lower_grades_unheld_only_for_the_arm_that_keeps_views() {
        let s = set_graded(&[(0, 0, 2 * MIB, 6), (1, 0, 2 * MIB, 1)], vec![file(true), file(true)]);
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views: true, max_views: 1, ..OPTS }, &mut Never);
        assert_eq!((r.stop, r.touched_bytes, r.held.len()), (StopReason::ViewCap, 2 * MIB, 1));
        assert_eq!(r.held[0].grade, 6);
        // 접근하고 바로 해제하는 플레이는 뷰를 쌓지 않으므로 상한에 걸리지 않음
        let mut b = Fake::default();
        let r = walk(&mut b, &plan_windows(&s), WalkOptions { keep_views: false, max_views: 1, ..OPTS }, &mut Never);
        assert_eq!((r.stop, r.touched_bytes), (StopReason::Completed, 4 * MIB));
    }
}
