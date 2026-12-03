//! 규칙의 수치. 값마다 어느 규칙(R-번호, 설계 5절)에서 왔는지 적습니다.

pub const KIB: u64 = 1 << 10;
pub const MIB: u64 = 1 << 20;

/// 지시 파일 형식 이름과 이 서비스가 아는 판 번호 (형식 문서 4절).
pub const PLAN_FORMAT: &str = "astercache-resident-plan";
pub const PLAN_VERSION: u64 = 2;
/// 지시 파일은 64 MiB 를 넘으면 읽지 않고 형식 오류로 봅니다 (형식 문서 2절).
pub const PLAN_MAX_BYTES: u64 = 64 * MIB;
/// 집합의 상한 (설계 2.2, 형식 문서 8절 검증 실패).
pub const SET_CAP_BYTES: u64 = 2560 * MIB;
/// 범위 오프셋의 배수 (형식 문서 7절).
pub const RANGE_ALIGN: u64 = 4096;

// ---- R-1 지시 파일 ----
/// 지시 파일을 확인하는 주기 (형식 문서 8절).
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
/// 가용 메모리가 이 아래로 내려가면 쥐지 않고 올리지 않습니다.
pub const AVAIL_FLOOR_MIB: u64 = 4096;
/// 쥐기 전과 묶음마다 `가용 >= 바닥 + 묶음 + 이 여유` 를 확인합니다.
pub const AVAIL_MARGIN_MIB: u64 = 1024;
/// 쥐는 동안 가용 메모리를 보는 간격과 놓기까지 허용하는 지연.
pub const HOLD_WATCH_MS: u64 = 1000;

// ---- R-2 올리기, R-3 빠짐 확인 ----
/// 하루 다시 올리기 읽기 상한은 집합 크기의 이 배수 (5.6).
// 판별로 센 캐시 미스 바이트는 실제 디스크 읽기와 같았습니다: 하드디스크 D: 의 디스크 성능 누계 ÷ 센 바이트가 8회 모두 1.0005 이하
// (식은 512 MiB 파일 전체 읽기 5회, 4 MiB 씩 8 MiB 간격으로 읽기 3회). 그래서 예산에 따로 곱하는 값 없이 센 바이트를 그대로 셉니다.
pub const DAILY_READ_MULTIPLE: u64 = 4;
/// 비켜 주는 읽기와 빠짐 확인의 단위.
pub const GUARDED_READ_BYTES: u64 = 64 * KIB;
/// `ReadFile` 호출부터 `OVERLAPPED.Internal` 을 읽은 직후까지 이 시간 이상 걸렸으면, 펜딩이 아니어도 디스크 읽기로 셉니다 (읽는 스레드가 밀린 사이에 끝난 읽기를 적중으로 세지 않음).
pub const CACHE_HIT_MAX_MS: f64 = 1.0;
/// 최근 읽기 가운데 이 지연이 두 번 나오면 디스크가 바쁜 것으로 봅니다.
pub const READ_DELAY_LIMIT_MS: f64 = 250.0;
pub const READ_DELAY_WINDOW: usize = 64;
pub const READ_DELAY_LIMIT: usize = 2;
/// 올리기·만지기의 묶음 크기 (5.1).
pub const BUNDLE_BYTES: u64 = MIB;
/// 한 번의 디스크 읽기가 읽는 양의 상한 (StandbyTouch.FaultReadBytes): 폴트 수로 읽은 양을 어림할 때 씀.
pub const FAULT_READ_BYTES: u64 = 64 * KIB;
/// 게임이 없을 때 빠짐을 확인하는 주기 (R-3).
pub const PROBE_EVERY_MS: u64 = 10 * 60_000;
/// 표본 수와 표본 크기 (R-3).
pub const PROBE_SAMPLES: usize = 64;
pub const PROBE_BYTES: u64 = 4 * KIB;
/// 캐시에 없던 4 KiB 표본 하나는 미리 읽기까지 합쳐 이만큼의 디스크 읽기로 예산에 답니다 (W262: 식은 읽기 하나가 주변 64 KiB 까지 올림).
pub const PROBE_MISS_COST_BYTES: u64 = GUARDED_READ_BYTES;
/// 빠진 몫이 이 비율을 넘으면 올리기로 넘깁니다 (R-3).
pub const MISS_RATIO_LIMIT: f64 = 0.10;

// ---- 디스크 한가함 (Prewarm.DiskGate.cs, SystemProbes.cs DiskActivity 에서 옮김) ----
/// 이보다 많이 읽고 쓰는 중이면 바쁨 (바이트/초).
pub const DISK_BUSY_BYTES_PER_SEC: f64 = 4.0 * MIB as f64;
/// 쉬는 시간 비율이 이 값 미만이면 처리량이 낮아도 바쁨.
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

// ---- R-5 게임이 뜬 순간 ----
pub const BIG_READ_WINDOW_MS: u64 = 5000;
pub const BIG_READ_BYTES: u64 = 80 * MIB;
/// 만지는 동안 프로세스 표본을 다시 뜨는 간격: 한 번에 약 수 ms 의 CPU 가 들므로 묶음마다 뜨지 않습니다.
pub const TOUCH_POLL_MS: u64 = 500;
/// 만지는 동안 지시 파일의 길이·수정 시각을 보는 최소 간격 (가벼운 메타데이터 조회, 1초에 한 번 이하).
pub const PLAN_STAMP_CHECK_MS: u64 = 1000;

// ---- R-11 하드 폴트 조회 주기 (StandbyTouch.cs 38~60행과 같은 값) ----
// 하드 폴트 조회(`NtQuerySystemInformation(SystemProcessInformation)` 한 번)는 약 수 ms 의 CPU 가 들어 묶음마다 하지 않습니다.
/// 이만큼 만질 때마다 한 번 조회합니다 (`StandbyTouch.FaultCheckBytes`).
pub const FAULT_CHECK_BYTES: u64 = 64 * MIB;
/// 의심 조각이 나오면 앞의 조회 뒤 이만큼 이상 만졌을 때 조회합니다 (`SuspectCheckBytes`).
pub const SUSPECT_CHECK_BYTES: u64 = 8 * MIB;
/// 당겨진 조회는 앞의 조회 뒤 만지는 데 이 시간(ms) 이상 걸렸을 때만 합니다 (`SuspectCheckMinMs`).
pub const SUSPECT_CHECK_MIN_MS: f64 = 100.0;
/// 1 MiB 당 이 시간(ms) 보다 오래 걸린 조각은 의심 조각 (`SuspectMsPerMib`), 작은 조각은 아래 하한 아래면 의심하지 않음 (`SuspectMinMs`).
pub const SUSPECT_MS_PER_MIB: f64 = 2.0;
pub const SUSPECT_MIN_MS: f64 = 2.0;
/// 걸음 도중 읽기 예산을 저장하는 간격 (읽은 양이 이만큼 늘 때마다).
pub const PROGRESS_SAVE_BYTES: u64 = 64 * MIB;
/// 쥐는 동안 작업 집합을 재는 간격 (해제를 늦추지 않게 해제 때는 재지 않고 마지막 값을 기록).
pub const WORKING_SET_SAMPLE_MS: u64 = 60_000;

// ---- R-6 쥐기와 놓기 ----
/// 그 플레이의 첫 프로세스가 뜬 때부터 이만큼 지나면 놓습니다 (5.6).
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
/// 쥐지 않는 팔의 무작위 배정을 끝낼 때까지 필요한 플레이 수.
pub const NO_HOLD_PLAY_LIMIT: u32 = 4;

// ---- R-11 자원 ----
/// 프로세스 표본 주기 (한 번에 약 수 ms 의 CPU 가 들어 1 초면 한 코어의 1% 미만이고, 로딩 중 0.16 코어 목표 안에서 게임이 뜬 것을 1 초 안에 알아챔).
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
            // 한 걸음(표본 주기)은 가용 메모리가 바닥 아래로 내려간 뒤 2초 안에 뷰를 풀 수 있는 길이
            assert!(PROCESS_SAMPLE_MS + 500 <= 2000);
            assert!(PROCESS_SAMPLE_MS >= 1000);
            assert!(PLAN_CHECK_MS >= 60_000);
            // 올리기는 가용 메모리가 바닥(4 GiB) 아래로 내려가지 않게 하고 집합은 2560 MiB 를 넘지 않음
            assert!(AVAIL_FLOOR_MIB >= 4096);
            assert!(SET_CAP_BYTES <= 2560 * MIB);
        }
    }
}
