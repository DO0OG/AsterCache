//! 전원 상태: 교류 전원에 연결돼 있는지 (`GetSystemPowerStatus`). 프로세스나 장치를 열지 않는 시스템 조회입니다.

use std::mem::zeroed;
use windows_sys::Win32::System::Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS};

/// 교류 전원이면 `Some(true)`, 배터리면 `Some(false)`, 조회에 실패했거나 상태를 알 수 없으면 None.
pub fn on_ac_power() -> Option<bool> {
    // SAFETY: SYSTEM_POWER_STATUS 는 0 으로 채워도 유효한 숫자 구조체이고 출력 버퍼로만 씀.
    let mut status: SYSTEM_POWER_STATUS = unsafe { zeroed() };
    // SAFETY: status 는 위에서 만든 올바른 크기의 구조체.
    (unsafe { GetSystemPowerStatus(&mut status) } != 0).then_some(status.ACLineStatus).and_then(ac_state)
}

/// `ACLineStatus` 값을 해석합니다: 0 배터리, 1 교류, 255 알 수 없음.
fn ac_state(line_status: u8) -> Option<bool> {
    match line_status {
        0 => Some(false),
        1 => Some(true),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_line_status_maps_to_battery_ac_or_unknown() {
        assert_eq!((ac_state(0), ac_state(1), ac_state(255), ac_state(2)), (Some(false), Some(true), None, None));
    }

    #[test]
    fn the_power_status_can_be_queried() {
        // 이 PC 의 전원 상태에 따라 값이 달라 값은 보지 않음: 호출이 죽지 않는지만 봄
        let _ = on_ac_power();
    }
}
