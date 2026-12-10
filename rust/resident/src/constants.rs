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
/// 계획 파일 `set.repeat_only` (이전 플레이에서 캐시를 거쳐 되풀이해 읽힌 범위) 의 범위 수와 합계 상한.
pub const REPEAT_MAX_RANGES: usize = 16_384;
pub const REPEAT_CAP_BYTES: u64 = 1024 * MIB;
/// 되풀이 읽기 범위·밀려난 범위가 캐시에 올라왔는지 다시 확인하는 간격, 한 번에 확인하는 범위 수, 범위마다 확인하는 최대 횟수,
/// 확인 회차의 범위 바이트 상한, 확인 때마다 앞으로 옮기는 표본 위치 단위, 확인할 가치가 있는 가장 작은 남은 조각.
/// 확인 한 번은 범위마다 4 KiB 표본 하나(캐시에 없으면 그만큼만 디스크로 감)이고, 표본이 캐시에 있으면 범위 나머지를 캐시에서 읽다가 없는 조각에서 멈춥니다. 그리고 기존 미스 시간 한도·하루 예산·플레이 요청 총량 상한을 그대로 거칩니다.
pub const REPEAT_CHECK_INTERVAL_MS: u64 = 45_000;
pub const REPEAT_CHECK_MAX_RANGES: usize = 16;
pub const REPEAT_CHECK_MAX_ATTEMPTS: u32 = 3;
pub const REPEAT_CHECK_ROUND_BYTES: u64 = 256 * MIB;
/// 확인 때문에 디스크로 간 요청 바이트의 플레이당 합계 상한 (미스 요청 16 MiB 상한보다 훨씬 작게): 닿으면 확인만 멈추고 게임 중 캐시 유지는 이어집니다.
pub const REPEAT_CHECK_DISK_CAP_BYTES: u64 = 4 * MIB;
pub const REPEAT_PROBE_STEP_BYTES: u64 = 4096;
pub const REPEAT_MIN_PIECE_BYTES: u64 = 64 * KIB;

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
// 하한(가용 메모리가 이 아래로 내려가면 예열하지 않음)은 계획 파일 헤더의 `limits.hold_floor_mib` 입니다 (1,024~16,384 MiB).
/// 제어 코드 128 로 같은 게임의 예열을 다시 받아들이기까지의 최소 간격.
pub const PREWARM_REQUEST_MIN_GAP_MS: u64 = 60_000;
/// 가용 메모리 하한의 최저값(MiB): 계획 파일의 하한이 더 낮아도 서비스는 가용 메모리를 이 값 아래로 낮추지 않습니다.
pub const AVAILABLE_FLOOR_MIB: u64 = 4096;
/// 예열 묶음마다 `가용 >= 하한 + 묶음 + 이 여유` 를 확인합니다.
pub const AVAIL_MARGIN_MIB: u64 = 1024;

// ---- R-2 예열, R-3 캐시 점검 ----
/// 하루 읽기 상한은 물리 디스크 하나마다 64 GiB 입니다. 같은 범위를 반복해서 읽는 결함이 났을 때 멈추는 장치이고, 평소 사용은 이보다 훨씬 적습니다.
/// 예산은 캐시 미스 읽기만 세므로 이미 메모리에 있는 블록은 들지 않습니다. 게임별 할당량은 두지 않아 게임을 번갈아 해도 서로의 읽기를 막지 않습니다.
pub const DAILY_DISK_READ_BYTES: u64 = 64 * 1024 * MIB;
/// 배경 읽기(플레이 직전 예열이 아닌 모든 디스크 읽기)가 하루에 쓸 수 있는 양은 디스크 하루 상한의 절반입니다. 두 종류는 같은 디스크 합계에 세므로, 배경 읽기가 절반을 다 써도 플레이 직전 예열에는 절반이 남습니다.
pub const BACKGROUND_DAILY_DISK_READ_BYTES: u64 = DAILY_DISK_READ_BYTES / 2;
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
/// 마지막 발행(발행이 없었으면 첫 유효 대기 목록 표본, 그 뒤로는 발행을 결정한 표본의 시각) 뒤 이 시간이 지나면 재사용 문턱에 닿지 않아도 회차를 냅니다.
/// 근거는 캐시 유지 간격 실험(`w278_sparse_hold_lab.md`)입니다: 메모리 압박에서 5~45초 간격으로 캐시를 거쳐 다시 읽은 범위는 남았고, 120초 간격이면 거의 다 대기 목록에서 밀려났습니다.
/// 30초는 그 안에서 45초 한도보다 짧게 잡은 값입니다.
pub const REREAD_MAX_IDLE_MS: u64 = 30_000;
/// 지킬 양이 현재 대기 목록의 1/3 을 넘지 않게 합니다.
pub const REREAD_BETA_NUMERATOR: u64 = 1;
pub const REREAD_BETA_DENOMINATOR: u64 = 3;
/// 한 플레이에서 발행하는 요청 바이트의 상한 (취소 요청도 요청 길이로 셉니다).
/// 다시 읽기가 범위마다 먼저 읽는 표본의 크기: 캐시에 없으면 이 바이트만 디스크로 갑니다.
pub const REREAD_SAMPLE_BYTES: u64 = 4096;
/// 최근 `REREAD_MISS_WINDOW_MS` 동안 적중으로 확인되지 않은 요청 길이의 합이 넘으면 안 되는 바이트 상한 (작업 스레드의 바이트 상한 경로를 테스트가 쓰는 값).
/// 게임 중 캐시 유지는 이 상한 대신 아래의 미스 시간 한도를 쓰고, 이 상한을 쓰는 쪽은 게임이 실행 중이 아닐 때의 유지(`IDLE_KEEP_MISS_CAP_BYTES`)입니다.
pub const REREAD_PLAY_REQUEST_CAP_BYTES: u64 = 16 * MIB;
/// 위 상한을 세는 최근 구간(600초). 일시 중지의 최대 대기 시간과 같게 두어, 한 번 일시 중지하면 오래된 요청이 구간에서 빠질 시간이 생깁니다.
pub const REREAD_MISS_WINDOW_MS: u64 = 600_000;
/// 일시 중지 뒤 재개까지의 대기 시간: 처음 60초, 연속으로 일시 중지될 때마다 두 배, 최대 600초.
/// 사유(취소 지연, 30초 안의 연속 캐시 미스 재발, oplock 거절, 열기 실패, 미스 요청 상한)가 대개 게임의 로딩 같은 일시적인 디스크 경쟁이어서, 한 번에 멈추면 플레이 전체를 잃기 때문입니다.
/// 길어지는 대기와 위 600초 상한이 같은 사유가 반복될 때 디스크로 가는 양을 묶습니다. 캐시 적중이 있는 정상 회차가 나오면 60초로 되돌립니다.
pub const REREAD_PAUSE_INITIAL_MS: u64 = 60_000;
pub const REREAD_PAUSE_MAX_MS: u64 = 600_000;
/// 한 회차에서 캐시 미스가 이만큼의 범위에서 연속으로 나오면 그 회차의 나머지 읽기를 멈추고 밀려난 경계를 찾습니다.
pub const REREAD_SURGE_MISS_RANGES: u32 = 4;
/// 밀려난 경계를 찾는 이분 탐색의 최대 단계 수: 한 번의 탐색이 디스크로 요청하는 양은 4 KiB x 16 = 64 KiB 이하입니다.
pub const REREAD_BOUNDARY_MAX_STEPS: u32 = 16;
/// 경계 찾기를 다시 하기까지의 최소 간격: 이 안에 연속 미스가 또 나오면 일시 중지합니다. 게임이 실행 중이 아닐 때의 유지만 씁니다 (게임 중에는 이 제한이 없음).
pub const REREAD_BOUNDARY_MIN_INTERVAL_MS: u64 = 30_000;
/// 게임 중 캐시 유지의 미스 시간 한도: 적중으로 확인되지 않은 요청이 디스크에 머문 시간(ms)을 청구하는 연속 채움 방식입니다.
/// 최대 2,000 ms 를 담을 수 있고 1초에 20 ms(전체 시간의 2%)씩 채워지며, 플레이를 시작할 때는 가득 차 있습니다.
/// 0 이 되면 작업 스레드가 그 회차를 멈추고, 엔진은 200 ms 이상 채워질 때까지 기다린 뒤 다음 회차를 냅니다.
pub const REREAD_MISS_TIME_CAP_MS: u64 = 2_000;
pub const REREAD_MISS_TIME_REFILL_MS_PER_S: u64 = 20;
pub const REREAD_MISS_TIME_RESUME_MS: u64 = 200;
/// 한도 대기에서 재개한 뒤의 첫 회차가 캐시에서 이 양(1 MiB) 미만을 읽고 다시 한도를 다 쓰는 일이 이 횟수만큼 연속으로 나오면, 다음 한도 대기는 한도가 가득 찰 때까지(100초)로 늘립니다.
/// 한 번이라도 이 양 이상을 읽으면 원래 대기(200 ms 까지)로 돌아갑니다.
pub const REREAD_STARVED_RESUME_LIMIT: u32 = 3;
pub const REREAD_STARVED_HIT_BYTES: u64 = MIB;
/// 게임 중 경계 찾기는 이 플레이에서 한 적이 없거나, 마지막 경계 찾기 뒤 시스템 전체 재사용량이 그때 대기 목록 크기의 이 비율(분자/분모) 이상 늘었을 때만 합니다.
/// 아니면 연속 4개 범위가 미스여도 회차를 멈추지 않고 미스가 난 범위만 제외하며 계속 읽습니다.
pub const REREAD_SEARCH_REUSE_NUMERATOR: u64 = 1;
pub const REREAD_SEARCH_REUSE_DENOMINATOR: u64 = 4;
/// 회차 진단 기록 파일(`reread_rounds.jsonl`)의 크기 상한: 이 크기에 닿으면 더 쓰지 않고, 다음 플레이를 시작할 때 비우고 새로 씁니다.
pub const REREAD_ROUNDS_LOG_MAX_BYTES: u64 = 4 * MIB;
/// 한 플레이에서 발행하는 다시 읽기 요청 바이트 전체(캐시에서 끝난 것으로 분류한 요청 포함)의 상한: 넘으면 그 플레이의 다시 읽기를 멈춥니다.
/// 회차당 최대 1 GiB, 첫 긴 로딩에 10~13회차, 한 플레이 수십 회차를 포함하는 값입니다. 장치에서 읽혔는데 1 ms 안에 끝나 캐시로 분류된 요청이
/// 하루 예산과 빗나감 한도를 피해 끝없이 반복되는 것을 막습니다.
pub const REREAD_PLAY_TOTAL_REQUEST_CAP_BYTES: u64 = 64 * 1024 * MIB;
/// 한 플레이의 요청 총량 상한은 범위 목록 크기의 이 배수(최소 `REREAD_PLAY_LIST_CAP_MIN_BYTES`)이고, 64 GiB 는 그 위의 안전장치입니다.
pub const REREAD_PLAY_LIST_CAP_MULTIPLE: u64 = 8;
pub const REREAD_PLAY_LIST_CAP_MIN_BYTES: u64 = 4 * 1024 * MIB;
/// 서비스 종료 때 취소한 회차의 마지막 결과를 기다리는 최대 시간.
pub const REREAD_SHUTDOWN_SETTLE_MS: u64 = 1000;
/// 회차당 읽기·파일 열기·작업 스레드 CPU 상한.
pub const REREAD_ROUND_CAP_BYTES: u64 = 1024 * MIB;
pub const REREAD_ROUND_MAX_OPENS: usize = 128;
pub const REREAD_ROUND_CPU_MS: u64 = 250;
/// 다시 읽기의 4 KiB 표본이 반환 때 대기 중이었어도 호출부터 분류 시점까지 이 시간 미만에 완료돼 있으면 캐시 적중입니다.
/// 비동기 핸들의 캐시 읽기는 반환 때 대기 중으로 보이지만 수 마이크로초 안에 끝납니다(`examples/reread_class_lab.rs` 실측: 7개 조건에서 최대 0.034 ms).
/// 같은 장치의 캐시에 없는 4 KiB 읽기는 0.108 ms 이상 걸렸고 분류 시점(반환 직후)에 완료돼 있지 않았습니다. 그 사이의 0.1 ms 로 정했습니다.
/// 한계: 호출 안에서 1 ms 미만에, 또는 대기 중으로 반환한 뒤 이 시간 안에 끝난 디스크 읽기(지연이 짧은 장치나 하드디스크 내장 캐시가 답한 경우)는 적중으로 셉니다.
/// 최근 600초 16 MiB 상한은 적중으로 확인되지 않은 요청의 길이를 센 것이며, 이렇게 적중으로 센 읽기는 상한과 하루 읽기 예산에 들어가지 않습니다.
pub const REREAD_PENDING_HIT_MAX_MS: f64 = 0.1;
/// 같은 범위가 판정 보류(적중 기준 0.1 ms 이상, 1 ms 미만에 완료)를 이 횟수만큼 연달아 받으면 그 범위를 플레이 끝까지 제외합니다.
/// 스레드가 밀려서 캐시 읽기가 한 번 느려지는 일은 흔하지만 같은 범위가 연달아 세 번(회차 간격 30초 이상) 느려지는 일은 드물고,
/// 하드디스크 캐시나 빠른 장치에서 실제로 디스크로 간 읽기일 수도 있습니다. 보류는 요청 길이를 최근 600초 16 MiB 상한에 세므로 이 횟수까지의 비용은 표본 4 KiB 의 세 배입니다.
pub const REREAD_UNDECIDED_LIMIT: u32 = 3;
/// 동기 반환도 이 시간 이상 걸리면 빗나감입니다.
pub const REREAD_SYNC_MISS_MS: f64 = CACHE_HIT_MAX_MS;
/// 취소 완료가 이 시간을 넘으면 그 플레이의 R4 를 일시 중지합니다.
pub const REREAD_CANCEL_MAX_MS: u64 = 100;
/// 마지막 재개(또는 플레이 시작) 뒤 열기 실패와 oplock 거절 합계 상한. 닿으면 그 플레이를 끝내지 않고 일시 중지합니다.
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
/// 게임이 실행 중이 아닐 때 캐시 점검 회차를 시작하는 주기 (R-3): 한 회차에 예열할 범위 목록이 있는 게임을 모두 차례로 점검합니다.
pub const PROBE_EVERY_MS: u64 = 10 * 60_000;
/// 디스크가 바쁘거나 관측하지 못해 시작하지 못한 캐시 점검을 같은 회차 안에서 다시 시도하는 간격의 최대값 (예열의 디스크 재시도 간격 최대값과 같음). 실제 대기는 `BUSY_RETRY_FIRST_MS` 에서 시작해 이 값까지 늘어납니다.
pub const PROBE_RETRY_MS: u64 = 60_000;
/// 점검에서 캐시 미스가 나와 예열했지만 끝까지 가고도 디스크에서 읽은 것이 없었던 게임은 이 시간 동안 점검이 예열 요청을 내지 않습니다:
/// 캐시에 없는 표본이 예열이 읽을 수 없는 곳에 있는 경우이고, 전부 캐시에 있어도 4 GiB 범위 목록을 한 번 도는 데 64 KiB 읽기 호출이 65,536번 들며
/// 건너뛴 파일의 로그도 돌 때마다 남기 때문입니다. 새 세대와 런처 신호는 이 일시 중지를 해제합니다.
pub const NO_GAIN_LIFT_PAUSE_MS: u64 = 60 * 60_000;
/// 플레이가 끝난 뒤 캐시 점검 회차를 시작하기까지의 기다림: 게임 종료 직후 서비스의 종료 뒤 처리와 다시 읽기 정산(PR #482)이 끝날 시간을 줍니다.
pub const PLAY_END_PROBE_DELAY_MS: u64 = 60_000;
/// 디스크가 바빠 멈춘 예열·캐시 점검의 재시도 간격: 5초에서 시작해 연속으로 멈출 때마다 두 배로 늘려 `BUSY_RETRY_MAX_MS`(60초)까지입니다.
/// 멈추기 전에 `BUSY_RETRY_PROGRESS_BYTES` 이상 읽었으면 다음 재시도는 다시 5초입니다. 멈춤 판정 기준(다른 입출력 초당 2 MiB)은 그대로입니다.
pub const BUSY_RETRY_FIRST_MS: u64 = 5_000;
pub const BUSY_RETRY_MAX_MS: u64 = 60_000;
pub const BUSY_RETRY_PROGRESS_BYTES: u64 = 16 * MIB;
/// 같은 게임·같은 작업이 같은 사유로 이만큼 연속으로 멈추면 개별 줄 대신 요약 줄만 남깁니다.
pub const BUSY_STOP_LOG_STREAK: u32 = 10;
/// 표본 수와 표본 크기 (R-3).
pub const PROBE_SAMPLES: usize = 64;
pub const PROBE_BYTES: u64 = 4 * KIB;
/// 캐시에 없던 4 KiB 표본 하나는 미리 읽기까지 합쳐 이만큼의 디스크 읽기로 예산에 답니다 (W262: 캐시에 없는 읽기 하나가 주변 64 KiB 까지 예열함).
pub const PROBE_MISS_COST_BYTES: u64 = GUARDED_READ_BYTES;

// ---- 배경 재예열 횟수 (같은 범위를 밀려날 때마다 다시 읽어 하루 읽기 상한을 쓰는 일을 막음) ----
/// 게임마다 하루에 할 수 있는 배경 예열 횟수(그날의 첫 예열 포함). 플레이 직전 예열은 세지 않습니다.
pub const BACKGROUND_PREWARMS_PER_DAY: u32 = 4;
/// 배경 예열 요청 하나가 디스크가 바빠 멈추는 재시도로 읽을 수 있는 누적량의 상한: 그 요청 범위 크기의 이 배수입니다.
pub const REWARM_REQUEST_READ_LIMIT_FACTOR: u64 = 2;
/// 캐시 점검에서 캐시에 없는 표본의 비율이 이 값(%) 이상이면 예열한 범위가 밀려난 것으로 봅니다.
pub const REWARM_EVICTED_MISS_PERCENT: u64 = 25;

// ---- 게임이 실행 중이 아닐 때의 캐시 유지 (예열한 범위를 캐시에서만 다시 읽어 대기 목록에서 늦게 재사용되게 함) ----
/// 대상으로 삼는 범위의 합 상한: 가장 최근에 플레이한 게임부터 겹치는 범위를 뺀 합계가 이 값에 닿을 때까지 고릅니다. 넘는 게임은 대상에서 빠지고 10분 캐시 점검을 받습니다.
pub const IDLE_KEEP_TARGET_CAP_BYTES: u64 = 5 * 1024 * MIB;
/// 게임이 실행 중이 아닐 때의 시간 기준 발행 간격: 재사용이 없으면 페이지가 밀려나지 않으므로 게임 중(30초)보다 훨씬 길게 둡니다.
pub const IDLE_KEEP_MAX_IDLE_MS: u64 = 300_000;
/// 대기 목록·디스크 표본을 수집하는 최소 간격(회차 최소 간격과 같음): 엔진 주기마다 성능 카운터를 읽지 않으려는 값입니다.
pub const IDLE_KEEP_SAMPLE_EVERY_MS: u64 = REREAD_MIN_ROUND_GAP_MS;
/// 디스크 표본 둘 사이가 이 시간을 넘으면 구간을 믿지 않고 모름으로 둡니다 (표본을 수집하지 않은 사이의 부하를 놓치지 않으려는 것).
pub const IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS: u64 = 3 * IDLE_KEEP_SAMPLE_EVERY_MS;
/// 게임이 실행 중이 아닐 때 물리 디스크마다 최근 `REREAD_MISS_WINDOW_MS` 동안 디스크로 갈 수 있는 캐시 미스 요청 길이의 합.
pub const IDLE_KEEP_MISS_CAP_BYTES: u64 = MIB;
/// 한 바퀴에서 판정한 바이트 가운데 미스가 이 비율(%) 이상이면 재예열을 요청합니다. 판정한 양이 대상의 절반 이상일 때만 봅니다.
pub const IDLE_KEEP_REWARM_MISS_PERCENT: u64 = 25;
/// 같은 게임에 자동 재예열을 요청하는 최소 간격.
pub const IDLE_KEEP_REWARM_MIN_INTERVAL_MS: u64 = 60 * 60_000;
/// 정상 회차를 게임마다 묶어 로그로 남기는 간격.
pub const IDLE_KEEP_SUMMARY_EVERY_MS: u64 = 10 * 60_000;
/// 확인된 범위(캐시에 있다고 확인된 바이트)가 범위 목록 전체의 이 비율(%) 아래로 내려가면 재예열을 요청합니다.
pub const IDLE_KEEP_CONFIRMED_MIN_PERCENT: u64 = 75;
/// 대상 게임 목록을 다시 계산하는 최소 간격(바뀐 일이 있으면 바로 다시 계산).
pub const IDLE_KEEP_TARGET_REFRESH_MS: u64 = 10_000;
/// 마지막으로 유지 회차가 정상 종료한 뒤 이 시간이 지나면 그 게임에 10분 캐시 점검을 다시 허용합니다 (유지가 계속 보류되거나 실패하는 게임이 점검도 못 받는 일을 막음).
pub const IDLE_KEEP_PROBE_FALLBACK_MS: u64 = 20 * 60_000;
/// 대기 중인 예열 요청이 있을 때 유지 회차가 이 시간을 넘게 진행 중이면 취소를 요청합니다.
pub const IDLE_KEEP_ROUND_MAX_WITH_WAITING_WARM_MS: u64 = 5_000;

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
/// 단계 도중 읽기 예산을 저장하는 간격 (읽은 양이 이만큼 늘 때마다).
pub const PROGRESS_SAVE_BYTES: u64 = 64 * MIB;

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
        // 프로세스 표본은 1초에 한 번보다 잦지 않음
        const {
            assert!(TOUCH_POLL_MS >= 500 && PLAN_STAMP_CHECK_MS >= 1000);
            // 한 단계(표본 주기)는 가용 메모리가 하한 아래로 내려간 뒤 2초 안에 뷰를 해제할 수 있는 길이
            assert!(PROCESS_SAMPLE_MS + 500 <= 2000);
            assert!(PROCESS_SAMPLE_MS >= 1000);
            assert!(PLAN_CHECK_MS >= 60_000);
            // 매핑을 유지하는 부분은 2560 MiB, 예열 전용 부분까지 4096 MiB 를 넘지 않고, 하한의 범위는 1~16 GiB
            assert!(HOLD_SET_CAP_BYTES <= 2560 * MIB && SET_CAP_BYTES <= 4096 * MIB);
            assert!(HOLD_FLOOR_MIN_MIB >= 1024 && HOLD_FLOOR_MAX_MIB <= 16384);
            // 하루 읽기는 디스크마다 64 GiB, 그중 배경 읽기는 절반
            assert!(DAILY_DISK_READ_BYTES == 64 * 1024 * MIB && BACKGROUND_DAILY_DISK_READ_BYTES * 2 == DAILY_DISK_READ_BYTES);
        }
    }
}
