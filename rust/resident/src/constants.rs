//! 규칙의 수치. 값마다 어느 규칙(R-번호, 설계 5절)에서 왔는지 적습니다.

pub const KIB: u64 = 1 << 10;
pub const MIB: u64 = 1 << 20;

/// 지시 파일 형식 이름과 이 서비스가 아는 판 번호 (형식 문서 4절).
pub const PLAN_FORMAT: &str = "astercache-resident-plan";
pub const PLAN_VERSION: u64 = 1;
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
pub const DAILY_READ_MULTIPLE: u64 = 4;
/// 올리기·만지기의 묶음 크기 (5.1).
pub const BUNDLE_BYTES: u64 = MIB;
/// 한 번의 디스크 읽기가 읽는 양의 상한 (StandbyTouch.FaultReadBytes): 폴트 수로 읽은 양을 어림할 때 씀.
pub const FAULT_READ_BYTES: u64 = 64 * KIB;
/// 게임이 없을 때 빠짐을 확인하는 주기 (R-3).
pub const PROBE_EVERY_MS: u64 = 10 * 60_000;
/// 표본 수와 표본 크기 (R-3).
pub const PROBE_SAMPLES: usize = 64;
pub const PROBE_BYTES: u64 = 4 * KIB;
/// 빠진 몫이 이 비율을 넘으면 올리기로 넘깁니다 (R-3, R-4).
pub const MISS_RATIO_LIMIT: f64 = 0.10;
/// 표본 하나를 만지는 동안 하드 폴트가 이만큼 이상 늘면 빠진 것으로 봅니다.
pub const PROBE_MISS_FAULTS: u32 = 1;

// ---- 디스크 한가함 (Prewarm.DiskGate.cs, SystemProbes.cs DiskActivity 에서 옮김) ----
/// 이보다 많이 읽고 쓰는 중이면 바쁨 (바이트/초).
pub const DISK_BUSY_BYTES_PER_SEC: f64 = 4.0 * MIB as f64;
/// 쉬는 시간 비율이 이 값 미만이면 처리량이 낮아도 바쁨.
pub const DISK_BUSY_IDLE_PERCENT: f64 = 75.0;
/// 읽는 도중 이 간격마다 읽기를 멈추고 외부 부하를 잽니다 (DiskObserveEvery).
pub const DISK_OBSERVE_EVERY_MS: u64 = 10_000;
/// 멈춘 관측 구간: 앞 200 ms 는 진행 중 읽기가 빠져나가게 비우고 나머지 800 ms 만 잼.
pub const DISK_OBSERVE_DRAIN_MS: u64 = 200;
pub const DISK_OBSERVE_WINDOW_MS: u64 = 1000;

// ---- R-4 새로 고침 ----
/// R1 기본값은 꺼짐 (5.5). 측정 명령 `measure-refresh` 가 켜고 끈 결과를 정합니다.
pub const REFRESH_ENABLED: bool = false;
pub const REFRESH_CHECK_MS: u64 = 60_000;
pub const REFRESH_MIN_INTERVAL_MS: u64 = 60_000;
pub const REFRESH_MAX_INTERVAL_MS: u64 = 30 * 60_000;
/// 지난 새로 고침 뒤 우선순위 5~7 재사용 증가분 R 이 대기 양 A 의 이 배수에 닿으면 새로 고칩니다.
pub const REFRESH_REPURPOSE_RATIO: f64 = 0.2;

// ---- R-5 게임이 뜬 순간 ----
pub const BIG_READ_WINDOW_MS: u64 = 5000;
pub const BIG_READ_BYTES: u64 = 80 * MIB;
/// 만지는 동안 프로세스 표본을 다시 뜨는 간격: 한 번에 약 수 ms 의 CPU 가 들므로 묶음마다 뜨지 않습니다.
pub const TOUCH_POLL_MS: u64 = 500;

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
        // 읽기 한 번은 1 MiB 묶음, 뷰 하나는 64 MiB 이하, 프로세스 표본은 1초에 한 번보다 잦지 않음
        const {
            assert!(BUNDLE_BYTES <= MIB);
            assert!(crate::touch_walk::VIEW_BYTES <= 64 * MIB);
            assert!(PROCESS_SAMPLE_MS >= 1000);
            assert!(PLAN_CHECK_MS >= 60_000);
            // 올리기는 가용 메모리가 바닥(4 GiB) 아래로 내려가지 않게 하고 집합은 2560 MiB 를 넘지 않음
            assert!(AVAIL_FLOOR_MIB >= 4096);
            assert!(SET_CAP_BYTES <= 2560 * MIB);
        }
    }
}
