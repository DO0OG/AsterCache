//! 규칙의 수치. 값마다 어느 규칙(R-번호, 설계 5절)에서 왔는지 적습니다.

pub const KIB: u64 = 1 << 10;
pub const MIB: u64 = 1 << 20;

/// 계획 파일 형식 이름과 이 서비스가 아는 버전 번호 (형식 문서 4절).
pub const PLAN_FORMAT: &str = "astercache-resident-plan";
pub const PLAN_VERSION: u64 = 3;
/// 계획 파일은 64 MiB 를 넘으면 읽지 않고 형식 오류로 봅니다 (형식 문서 2절).
pub const PLAN_MAX_BYTES: u64 = 64 * MIB;
/// 게임이 실행된 순간의 게임 시작 시 접근 도중 바뀐 계획 파일을 다시 읽을 때의 크기 상한: 넘으면 읽지 않고 지금처럼 멈춥니다 (시작을 늦추지 않으려는 것, 실제 계획 파일은 수십 KiB).
pub const PLAN_START_REREAD_MAX_BYTES: u64 = 4 * MIB;
/// 범위 목록 전체의 상한: 매핑을 유지하는 부분에 예열 전용 부분을 더해 메모리의 12.5% 안 (W277 R3 2.1, 형식 문서 8절 검증 실패).
pub const SET_CAP_BYTES: u64 = 4096 * MIB;
/// 그 가운데 매핑을 유지할 수 있는 파일(`hold: true`)의 범위 합 상한 (메모리의 8%, 지금까지의 범위 목록 상한 그대로).
pub const HOLD_SET_CAP_BYTES: u64 = 2560 * MIB;
/// 범위의 등급은 0~7 (7 이 가장 값짐).
pub const MAX_GRADE: u8 = 7;
/// 계획 파일 헤더 `limits.hold_floor_mib` 가 가질 수 있는 값 (MiB).
pub const HOLD_FLOOR_MIN_MIB: u64 = 1024;
pub const HOLD_FLOOR_MAX_MIB: u64 = 16384;
/// 한 게임의 범위 목록이 가질 수 있는 범위 수의 상한 (형식 문서 8절 검증 실패): 넘으면 그 게임의 범위 목록을 버립니다.
pub const SET_MAX_RANGES: usize = 16_384;
/// 경기 중 로딩 구간 전용 범위의 합 상한 (W297f_r4_final_design.md 3절).
pub const MATCH_RANGES_CAP_BYTES: u64 = 512 * MIB;
/// 범위 오프셋의 배수 (형식 문서 7절).
pub const RANGE_ALIGN: u64 = 4096;

// ---- R-1 계획 파일 ----
/// 계획 파일을 확인하는 주기 (형식 문서 8절).
pub const PLAN_CHECK_MS: u64 = 60_000;
/// 새로 찍힘이 이만큼 없으면 오래된 것 (단조 시계).
pub const PLAN_STALE_MS: u64 = 30 * 60_000;
/// 처음 읽을 때 미래로 허용하는 폭 (FILETIME 100 ns).
pub const PLAN_FUTURE_SLACK_FT: u64 = 5 * 60 * 10_000_000;
/// 처음 읽을 때 허용하는 오래됨 (FILETIME 100 ns).
pub const PLAN_FIRST_MAX_AGE_FT: u64 = 30 * 60 * 10_000_000;
/// 오래됨 뒤 다시 확인하는 간격과 끝나기까지의 연속 횟수 (5.7).
pub const STALE_RECHECK_MS: u64 = 10 * 60_000;
pub const STALE_EXIT_CHECKS: u32 = 3;

// ---- 메모리 (5.6) ----
// 하한(가용 메모리가 이 아래로 내려가면 매핑을 유지하지 않고 예열하지 않음)은 계획 파일 헤더의 `limits.hold_floor_mib` 입니다 (1,024~16,384 MiB).
/// 처음 매핑을 유지할 때와 예열 묶음마다 `가용 >= 하한 + 묶음 + 이 여유` 를 확인합니다.
pub const AVAIL_MARGIN_MIB: u64 = 1024;
/// 매핑을 유지하는 동안 가용 메모리를 보는 간격과 해제까지 허용하는 지연.
pub const HOLD_WATCH_MS: u64 = 1000;
/// 단계 해제: 가용 메모리가 하한 아래로 가면 등급이 낮은 뷰부터 이만큼씩 해제하고, 해제한 뒤마다 가용 메모리를 다시 재서 하한 + 이 값 이상이면 멈춥니다.
/// 가용 메모리는 대기 목록 변동만으로 수백 MiB 흔들리므로 하한 바로 위에서 해제와 멈춤을 반복하지 않게 둔 판단값입니다 (실측으로 고른 값이 아님).
pub const RELEASE_HYSTERESIS_MIB: u64 = 256;
/// 단계 해제의 한 묶음 크기.
pub const RELEASE_BATCH_BYTES: u64 = 64 * MIB;
/// 한 단계(1초)에 해제할 묶음 수의 상한: 매핑 해제가 초 단위 점검 단계를 막지 않게 한 단계에 해제할 양을 512 MiB 로 제한합니다. 모자라면 다음 단계에 이어서 해제합니다.
pub const RELEASE_MAX_BATCHES_PER_STEP: u32 = 8;
/// 한 단계(1초)에 해제할 뷰 수의 상한 (긴급 전부 해제에는 적용하지 않음): 작은 뷰가 많아도 `UnmapViewOfFile` 호출이 한 단계를 오래 막지 않게 하고, 모자라면 다음 단계에 이어서 해제합니다. 판단값입니다.
pub const RELEASE_MAX_VIEWS_PER_STEP: usize = 1024;
/// 커밋 여유(커밋 한도 − 커밋 사용)가 이 값 아래면 유지 중인 것을 전부 해제합니다. 읽기 전용 파일 뷰는 커밋을 쓰지 않으므로, 이 값이 모자란 것은
/// 다른 프로그램이 메모리를 할당하지 못할 수 있는 시스템 압박 신호입니다. 1 GiB 는 판단값입니다.
pub const COMMIT_HEADROOM_MIN_MIB: u64 = 1024;

// ---- R-2 예열, R-3 캐시 점검 ----
/// 하루 읽기 상한은 물리 디스크 하나마다 32 GiB: 이 디스크 모델의 연간 사용량 등급 55 TB 의 약 21% (32 GiB × 365 일 = 11.7 TB).
/// 12 GiB 는 게임이 셋이면 게임당 4 GiB 라 1.4 GiB 범위 목록을 하루 두 번밖에 다시 예열하지 못했습니다. 예산은 캐시 미스 읽기만 세므로
/// 이미 메모리에 있는 블록은 들지 않고, 같은 범위 목록을 반복해서 예열하는 데 상한을 두는 것이 역할입니다. 게임마다 따로 두지 않아 게임을 번갈아 해도 서로의 할당량을 깎지 않습니다.
pub const DAILY_DISK_READ_BYTES: u64 = 32 * 1024 * MIB;
/// 게임 시작 시 접근에서 하드 폴트로 어림한 읽기의 상한. 조회 때만 검사하는 어림 값이라 마지막 조회 구간만큼(앞 8 MiB 는 1 MiB, 그 뒤는 64 MiB) 넘길 수 있습니다.
pub const START_TOUCH_READ_CAP_BYTES: u64 = 4 * MIB;
// 판별로 센 캐시 미스 바이트는 실제 디스크 읽기와 같았습니다: 하드디스크 D: 의 디스크 성능 누계 ÷ 센 바이트가 8회 모두 1.0005 이하
// (캐시에 없는 512 MiB 파일 전체 읽기 5회, 4 MiB 씩 8 MiB 간격으로 읽기 3회). 그래서 예산에 따로 곱하는 값 없이 센 바이트를 그대로 셉니다.
/// 비켜 주는 읽기와 캐시 점검의 단위.
pub const GUARDED_READ_BYTES: u64 = 64 * KIB;
// ---- R4 게임 중 다시 읽기 (`w297f_r4_final_design.md` 12절, 실측은 `w293_reread_keep_real_rates.md`) ----
/// 재사용 누계가 기준 목록에서 지킬 양을 뺀 값의 이 비율 이상이면 한 회차를 냅니다.
pub const REREAD_ALPHA: f64 = 0.25;
/// W293 실측에 따른 대기 목록·재사용 누계 확인 간격과 회차 사이 최소 간격.
pub const REREAD_SAMPLE_EVERY_MS: u64 = 500;
pub const REREAD_PROCESS_SAMPLE_MAX_AGE_MS: u64 = 3_000;
pub const REREAD_MIN_ROUND_GAP_MS: u64 = 2000;
/// W293 최종값이 없으므로 설계의 0~7 전체 우선순위 합을 사용합니다.
pub const REREAD_PRIORITY_FIRST: usize = 0;
pub const REREAD_PRIORITY_LAST: usize = 7;
/// 지킬 양이 현재 대기 목록의 1/3 을 넘지 않게 합니다.
pub const REREAD_BETA_NUMERATOR: u64 = 1;
pub const REREAD_BETA_DENOMINATOR: u64 = 3;
/// 한 플레이에서 발행하는 요청 바이트의 상한 (취소 요청도 요청 길이로 셉니다).
pub const REREAD_PLAY_REQUEST_CAP_BYTES: u64 = 16 * MIB;
/// 한 플레이에서 발행하는 다시 읽기 요청 바이트 전체(캐시에서 끝난 것으로 분류한 요청 포함)의 상한: 넘으면 그 플레이의 다시 읽기를 멈춥니다.
/// 회차당 최대 1 GiB, 첫 긴 로딩에 10~13회차, 한 플레이 수십 회차를 포함하는 값입니다. 장치에서 읽혔는데 1 ms 안에 끝나 캐시로 분류된 요청이
/// 하루 예산과 빗나감 한도를 피해 끝없이 반복되는 것을 막습니다.
pub const REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES: u64 = 64 * 1024 * MIB;
/// 서비스 종료 때 취소한 회차의 마지막 결과를 기다리는 최대 시간.
pub const REREAD_SHUTDOWN_SETTLE_MS: u64 = 1000;
/// 회차당 읽기·파일 열기·작업 스레드 CPU 상한.
pub const REREAD_ROUND_CAP_BYTES: u64 = 1024 * MIB;
pub const REREAD_ROUND_MAX_OPENS: usize = 128;
pub const REREAD_ROUND_CPU_MS: u64 = 250;
/// 동기 반환도 이 시간 이상 걸리면 빗나감입니다.
pub const REREAD_SYNC_MISS_MS: f64 = CACHE_HIT_MAX_MS;
/// 취소 완료가 이 시간을 넘으면 그 플레이의 R4 를 멈춥니다.
pub const REREAD_CANCEL_MAX_MS: u64 = 100;
/// 플레이당 열기 실패와 oplock 거절 합계 상한.
pub const REREAD_PLAY_OPEN_FAILURE_CAP: u32 = 64;
/// 최근 페이지 파일 쓰기 창과 그 창에서 쓰인 양의 문턱: 창 안에 이만큼 이상 쓰였으면 회차를 건너뜁니다.
/// 12-03·12-04 세 플레이의 첫 긴 로딩에서 "30초 안에 1바이트라도 쓰임" 규칙은 로딩의 48~101초를 건너뛰었고 그 사이 대기 페이지 1,453~5,650 MiB 가 다시 쓰였습니다.
/// 같은 기록에 5초·16 MiB 규칙을 적용하면 건너뛰는 구간이 12~15초, 그 사이 다시 쓰인 양이 0~1,027 MiB 였습니다.
/// 다시 읽기는 커밋을 쓰지 않으므로(복사 버퍼 1 MiB) 커밋 여유는 이 판정에 넣지 않습니다.
pub const REREAD_PAGEFILE_WINDOW_MS: u64 = 5_000;
pub const REREAD_PAGEFILE_WRITE_MIN_BYTES: u64 = 16 * MIB;
/// 커밋 여유(커밋 한도 − 커밋 사용)가 이 값 아래면 회차를 건너뜁니다. 다시 읽기는 파일을 열 때 1 MiB 복사 버퍼와 응답 스레드 스택만 커밋하므로
/// 3 GiB 하한은 과했습니다. 시스템 전체의 할당이 실패하기 직전인 구간에서만 새 할당을 하지 않으려는 하한입니다.
pub const REREAD_COMMIT_HEADROOM_MIN_MIB: u64 = 512;
/// 한 회차에서 버퍼 복사용으로 하나만 둡니다.
pub const REREAD_COPY_BUFFER_BYTES: u64 = MIB;
/// `ReadFile` 호출부터 `OVERLAPPED.Internal` 을 읽은 직후까지 이 시간 이상 걸렸으면, 대기 중이 아니어도 디스크 읽기로 셉니다 (읽는 스레드가 밀린 사이에 끝난 읽기를 캐시 적중으로 세지 않음).
pub const CACHE_HIT_MAX_MS: f64 = 1.0;
/// 최근 읽기 가운데 이 지연이 두 번 나오면 디스크가 바쁜 것으로 봅니다.
pub const READ_DELAY_LIMIT_MS: f64 = 250.0;
pub const READ_DELAY_WINDOW: usize = 64;
pub const READ_DELAY_LIMIT: usize = 2;
/// 예열·게임 시작 시 접근의 묶음 크기 (5.1).
pub const BUNDLE_BYTES: u64 = MIB;
/// 같은 파일·같은 등급에서 바로 이어지는 묶음을 한 뷰로 묶는 상한: 뷰 수를 줄이되, 단계 해제가 64 MiB 묶음에 맞게 잘게 해제되도록 작게 둡니다.
pub const VIEW_RUN_BYTES: u64 = 16 * MIB;
/// 유지할 수 있는 뷰 수의 상한: 넘으면 등급이 낮은 쪽(나중에 접근하는 쪽)부터 유지하지 않습니다.
pub const MAX_HELD_VIEWS: usize = 8192;
/// 한 번의 디스크 읽기가 읽는 양의 상한 (StandbyTouch.FaultReadBytes): 폴트 수로 읽은 양을 어림할 때 씀.
pub const FAULT_READ_BYTES: u64 = 64 * KIB;
/// 게임이 실행 중이 아닐 때 캐시 점검 회차를 시작하는 주기 (R-3): 한 회차에 예열할 범위 목록이 있는 게임을 모두 차례로 점검합니다.
pub const PROBE_EVERY_MS: u64 = 10 * 60_000;
/// 디스크가 바쁘거나 관측하지 못해 시작하지 못한 캐시 점검을 같은 회차 안에서 다시 시도하는 간격 (예열의 디스크 재시도 간격과 같음).
pub const PROBE_RETRY_MS: u64 = 60_000;
/// 점검에서 캐시 미스가 나와 예열했지만 끝까지 가고도 디스크에서 읽은 것이 없었던 게임은 이 시간 동안 점검이 예열 요청을 내지 않습니다:
/// 캐시에 없는 표본이 예열이 읽을 수 없는 곳에 있는 경우이고, 전부 캐시에 있어도 4 GiB 범위 목록을 한 번 도는 데 64 KiB 읽기 호출이 65,536번 들며
/// 건너뛴 파일의 로그도 돌 때마다 남기 때문입니다. 새 세대와 런처 신호는 이 일시 중지를 해제합니다.
pub const NO_GAIN_LIFT_PAUSE_MS: u64 = 60 * 60_000;
/// 플레이가 끝난 뒤 캐시 점검 회차를 시작하기까지의 기다림: 게임 종료 직후 서비스의 종료 뒤 처리와 다시 읽기 정산(PR #482)이 끝날 시간을 줍니다.
pub const PLAY_END_PROBE_DELAY_MS: u64 = 60_000;
/// 표본 수와 표본 크기 (R-3).
pub const PROBE_SAMPLES: usize = 64;
pub const PROBE_BYTES: u64 = 4 * KIB;
/// 캐시에 없던 4 KiB 표본 하나는 미리 읽기까지 합쳐 이만큼의 디스크 읽기로 예산에 답니다 (W262: 캐시에 없는 읽기 하나가 주변 64 KiB 까지 예열함).
pub const PROBE_MISS_COST_BYTES: u64 = GUARDED_READ_BYTES;
/// 게임 시작 시 접근에서 메모리에 없던 비율이 이 비율을 넘으면 접근을 멈춥니다.
pub const MISS_RATIO_LIMIT: f64 = 0.10;

// ---- 디스크 유휴 상태 (Prewarm.DiskGate.cs, SystemProbes.cs DiskActivity 에서 옮김) ----
/// 이보다 많이 읽고 쓰는 중이면 바쁨 (바이트/초).
pub const DISK_BUSY_BYTES_PER_SEC: f64 = 4.0 * MIB as f64;
/// 유휴 시간 비율이 이 값 미만이면 처리량이 낮아도 바쁨.
pub const DISK_BUSY_IDLE_PERCENT: f64 = 75.0;
/// 읽는 도중 디스크 성능 누계를 이 간격마다 한 번 읽어(읽기를 멈추지 않음) 지난 창에서 다른 프로그램의 읽기·쓰기를 가늠합니다.
pub const FOREIGN_SAMPLE_EVERY_MS: u64 = 100;
/// 그 창의 길이: 가장 오래된 표본이 이 범위에 들어야 판정합니다 (0.5~1초).
pub const FOREIGN_WINDOW_MIN_MS: u64 = 500;
pub const FOREIGN_WINDOW_MAX_MS: u64 = 1000;
/// 창 안에서 (디스크 읽기 − 우리가 센 읽기) + 디스크 쓰기가 초당 이 이상이면 다른 프로그램이 디스크를 쓰는 중으로 보고 멈춥니다.
pub const FOREIGN_BUSY_BYTES_PER_SEC: f64 = 2.0 * MIB as f64;
/// 읽는 도중 이 간격마다 읽기를 멈추고 외부 부하를 잽니다 (DiskObserveEvery).
pub const DISK_OBSERVE_EVERY_MS: u64 = 10_000;
/// 멈춘 관측 구간: 앞 200 ms 는 진행 중 읽기가 빠져나가게 비우고 나머지 800 ms 만 잼.
pub const DISK_OBSERVE_DRAIN_MS: u64 = 200;
pub const DISK_OBSERVE_WINDOW_MS: u64 = 1000;

// ---- R-5 게임이 실행된 순간 ----
pub const BIG_READ_WINDOW_MS: u64 = 5000;
pub const BIG_READ_BYTES: u64 = 80 * MIB;
/// 접근하는 동안 프로세스 표본을 다시 수집하는 간격: 한 번에 약 수 ms 의 CPU 가 들므로 묶음마다 수집하지 않습니다.
pub const TOUCH_POLL_MS: u64 = 500;
/// 접근하는 동안 계획 파일의 길이·수정 시각을 보는 최소 간격 (가벼운 메타데이터 조회, 1초에 한 번 이하).
pub const PLAN_STAMP_CHECK_MS: u64 = 1000;

// ---- R-11 하드 폴트 조회 주기 (StandbyTouch.cs 38~60행과 같은 값) ----
// 하드 폴트 조회(`NtQuerySystemInformation(SystemProcessInformation)` 한 번)는 약 수 ms 의 CPU 가 들어 묶음마다 하지 않습니다.
/// 이만큼 만질 때마다 한 번 조회합니다 (`StandbyTouch.FaultCheckBytes`).
pub const FAULT_CHECK_BYTES: u64 = 64 * MIB;
/// 의심 조각이 나오면 앞의 조회 뒤 이만큼 이상 만졌을 때 조회합니다 (`SuspectCheckBytes`).
pub const SUSPECT_CHECK_BYTES: u64 = 8 * MIB;
/// 당겨진 조회는 앞의 조회 뒤 접근하는 데 이 시간(ms) 이상 걸렸을 때만 합니다 (`SuspectCheckMinMs`).
pub const SUSPECT_CHECK_MIN_MS: f64 = 100.0;
/// 1 MiB 당 이 시간(ms) 보다 오래 걸린 조각은 의심 조각 (`SuspectMsPerMib`), 작은 조각은 아래 하한 아래면 의심하지 않음 (`SuspectMinMs`).
pub const SUSPECT_MS_PER_MIB: f64 = 2.0;
pub const SUSPECT_MIN_MS: f64 = 2.0;
/// 단계 도중 읽기 예산을 저장하는 간격 (읽은 양이 이만큼 늘 때마다).
pub const PROGRESS_SAVE_BYTES: u64 = 64 * MIB;
/// 매핑을 유지하는 동안 작업 집합을 재는 간격 (해제를 늦추지 않게 해제 때는 재지 않고 마지막 값을 기록).
pub const WORKING_SET_SAMPLE_MS: u64 = 60_000;

// ---- R-6 매핑 유지와 해제 ----
/// 그 플레이의 첫 프로세스가 실행된 때부터 이만큼 지나면 해제합니다 (5.6).
pub const HOLD_DEADLINE_MS: u64 = 300_000;
/// 첫 긴 로딩 끝: 게임 읽기가 이만큼 넘게 이어진 뒤 이만큼 조용함.
pub const LOAD_READ_MIN_MS: u64 = 20_000;
pub const LOAD_QUIET_MS: u64 = 15_000;
/// 읽기 속도가 이 값 이상인 초를 "읽는 중" 으로 봅니다 (IdleGameReadBytesPerSecond 와 같은 1 MiB/초).
pub const LOAD_ACTIVE_BYTES_PER_SEC: u64 = MIB;
/// 같은 게임의 실행 파일이 바뀌는 사이의 유예 (5.6).
pub const EXE_GRACE_MS: u64 = 20_000;

// ---- R-7 빠른 종료, R-9 파일 변경 ----
pub const FAST_EXIT_MS: u64 = 60_000;
pub const FAST_EXIT_LIMIT: u32 = 2;
pub const UPDATE_PAUSE_MS: u64 = 30 * 60_000;
/// 매핑을 유지하지 않는 비교용 플레이를 게임마다 이 횟수까지만 하고, 그 뒤에는 항상 매핑을 유지합니다.
pub const NO_HOLD_PLAY_LIMIT: u32 = 2;

// ---- R-11 자원 ----
/// 프로세스 표본 주기 (한 번에 약 수 ms 의 CPU 가 들어 1 초면 한 코어의 1% 미만이고, 로딩 중 0.16 코어 목표 안에서 게임이 실행된 것을 1 초 안에 알아챔).
pub const PROCESS_SAMPLE_MS: u64 = 1000;

// ---- 기록 ----
pub const LOG_MAX_BYTES: u64 = 4 * MIB;
pub const PLAYS_MAX_BYTES: u64 = 8 * MIB;
pub const SERVICE_NAME: &str = "AsterCacheResident";

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn r11_resource_limits_stay_small() {
        // 읽기 한 번은 1 MiB 묶음, 폴트 조회는 64 MiB 마다, 프로세스 표본은 1초에 한 번보다 잦지 않음
        const {
            assert!(BUNDLE_BYTES <= MIB);
            assert!(FAULT_CHECK_BYTES >= 64 * MIB && SUSPECT_CHECK_BYTES >= 8 * MIB);
            assert!(TOUCH_POLL_MS >= 500 && PLAN_STAMP_CHECK_MS >= 1000);
            // 한 단계(표본 주기)는 가용 메모리가 하한 아래로 내려간 뒤 2초 안에 뷰를 해제할 수 있는 길이
            assert!(PROCESS_SAMPLE_MS + 500 <= 2000);
            assert!(PROCESS_SAMPLE_MS >= 1000);
            assert!(PLAN_CHECK_MS >= 60_000);
            // 매핑을 유지하는 부분은 2560 MiB, 예열 전용 부분까지 4096 MiB 를 넘지 않고, 하한의 범위는 1~16 GiB
            assert!(HOLD_SET_CAP_BYTES <= 2560 * MIB && SET_CAP_BYTES <= 4096 * MIB);
            assert!(HOLD_FLOOR_MIN_MIB >= 1024 && HOLD_FLOOR_MAX_MIB <= 16384);
            // 단계 해제는 한 단계에 512 MiB 까지, 하루 읽기는 디스크마다 32 GiB
            assert!(RELEASE_BATCH_BYTES * RELEASE_MAX_BATCHES_PER_STEP as u64 <= 512 * MIB);
            assert!(DAILY_DISK_READ_BYTES == 32 * 1024 * MIB);
        }
    }
}
