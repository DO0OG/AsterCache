//! 서비스 제어 관리자 연결: 시작·정지·종료 제어를 받아 `StopSignal` 로 넘기고 상태를 알립니다.

use super::wide;
use crate::constants::SERVICE_NAME;
use crate::stop::StopSignal;
use std::ffi::c_void;
use std::sync::OnceLock;
use windows_sys::Win32::Foundation::{GetLastError, ERROR_SERVICE_SPECIFIC_ERROR, NO_ERROR};
use windows_sys::Win32::System::Console::{SetConsoleCtrlHandler, CTRL_BREAK_EVENT, CTRL_CLOSE_EVENT, CTRL_C_EVENT};
use windows_sys::Win32::System::Services::{
    RegisterServiceCtrlHandlerExW, SetServiceStatus, StartServiceCtrlDispatcherW, SERVICE_ACCEPT_SHUTDOWN, SERVICE_ACCEPT_STOP, SERVICE_CONTROL_INTERROGATE, SERVICE_CONTROL_SHUTDOWN,
    SERVICE_CONTROL_STOP, SERVICE_RUNNING, SERVICE_START_PENDING, SERVICE_STATUS, SERVICE_STATUS_HANDLE, SERVICE_STOPPED, SERVICE_STOP_PENDING, SERVICE_TABLE_ENTRYW, SERVICE_WIN32_OWN_PROCESS,
};

static STOP: StopSignal = StopSignal::new();
static STATUS_HANDLE: OnceLock<usize> = OnceLock::new();
/// 서비스 본체: 초기화가 끝나면 `ready` 를 불러 `RUNNING` 을 알리게 하고, 멈춤 신호가 오거나 스스로 끝날 때 돌아옵니다. 0 이 아닌 값은 초기화 실패 등의 종료 코드.
pub type ServiceMain = fn(&StopSignal, &dyn Fn()) -> u32;

static MAIN: OnceLock<ServiceMain> = OnceLock::new();

/// 콘솔 개발 모드: Ctrl+C·창 닫기를 멈춤 신호로 바꿉니다. 그 신호를 돌려줍니다.
pub fn console_stop_signal() -> &'static StopSignal {
    // SAFETY: 핸들러는 이 모듈의 정적 함수이고 상태는 정적 StopSignal 뿐.
    unsafe { SetConsoleCtrlHandler(Some(console_handler), 1) };
    &STOP
}

unsafe extern "system" fn console_handler(kind: u32) -> i32 {
    if matches!(kind, CTRL_C_EVENT | CTRL_BREAK_EVENT | CTRL_CLOSE_EVENT) {
        STOP.stop();
        return 1;
    }

    0
}

/// 서비스로 돕니다. 제어 관리자에 연결하지 못하면 오류 번호.
pub fn run(main: ServiceMain) -> Result<(), u32> {
    let _ = MAIN.set(main);
    let mut name = wide(SERVICE_NAME);
    let table = [SERVICE_TABLE_ENTRYW { lpServiceName: name.as_mut_ptr(), lpServiceProc: Some(service_main) }, SERVICE_TABLE_ENTRYW { lpServiceName: std::ptr::null_mut(), lpServiceProc: None }];
    // SAFETY: 표는 NUL 항목으로 끝나고, 서비스 이름 버퍼는 호출이 돌아올 때까지 살아 있음.
    if unsafe { StartServiceCtrlDispatcherW(table.as_ptr()) } == 0 {
        // SAFETY: 직전 호출의 오류 번호 읽기.
        return Err(unsafe { GetLastError() });
    }

    Ok(())
}

unsafe extern "system" fn service_main(_argc: u32, _argv: *mut *mut u16) {
    let name = wide(SERVICE_NAME);
    // SAFETY: 이름은 NUL 로 끝나고, 핸들러는 이 모듈의 정적 함수.
    let handle = unsafe { RegisterServiceCtrlHandlerExW(name.as_ptr(), Some(control_handler), std::ptr::null()) };
    if handle.is_null() {
        return;
    }

    let _ = STATUS_HANDLE.set(handle as usize);
    report(SERVICE_START_PENDING, 0, 3000, 0);
    // 초기화(상태 폴더 열기 등)가 끝난 뒤에야 RUNNING 을 알리고, 실패하면 0 이 아닌 서비스 종료 코드로 STOPPED 를 알립니다.
    let code = MAIN.get().map_or(1, |main| main(&STOP, &|| report(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0, 0)));
    report(SERVICE_STOPPED, 0, 0, code);
}

unsafe extern "system" fn control_handler(control: u32, _event: u32, _data: *mut c_void, _context: *mut c_void) -> u32 {
    match control {
        SERVICE_CONTROL_STOP | SERVICE_CONTROL_SHUTDOWN => {
            report(SERVICE_STOP_PENDING, 0, 10_000, 0);
            STOP.stop();
            NO_ERROR
        }
        SERVICE_CONTROL_INTERROGATE => NO_ERROR,
        _ => windows_sys::Win32::Foundation::ERROR_CALL_NOT_IMPLEMENTED,
    }
}

/// `exit_code` 가 0 이 아니면 서비스 고유 오류(`ERROR_SERVICE_SPECIFIC_ERROR`)와 그 코드를 함께 알립니다.
fn report(state: u32, accepted: u32, wait_hint_ms: u32, exit_code: u32) {
    let Some(&handle) = STATUS_HANDLE.get() else { return };
    let status = SERVICE_STATUS {
        dwServiceType: SERVICE_WIN32_OWN_PROCESS,
        dwCurrentState: state,
        dwControlsAccepted: accepted,
        dwWin32ExitCode: if exit_code == 0 { NO_ERROR } else { ERROR_SERVICE_SPECIFIC_ERROR },
        dwServiceSpecificExitCode: exit_code,
        dwCheckPoint: 0,
        dwWaitHint: wait_hint_ms,
    };
    // SAFETY: 핸들은 등록 때 받은 것이고 구조체는 올바른 크기.
    unsafe { SetServiceStatus(handle as SERVICE_STATUS_HANDLE, &status) };
}
