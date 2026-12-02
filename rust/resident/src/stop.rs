//! 서비스 멈춤 신호: 제어 관리자(또는 콘솔의 Ctrl+C)가 켜고, 한 걸음 사이의 대기를 바로 깨웁니다.

use std::sync::{Condvar, Mutex};
use std::time::Duration;

#[derive(Default)]
pub struct StopSignal {
    stopped: Mutex<bool>,
    wake: Condvar,
}

impl StopSignal {
    pub const fn new() -> Self {
        Self { stopped: Mutex::new(false), wake: Condvar::new() }
    }

    pub fn stop(&self) {
        if let Ok(mut s) = self.stopped.lock() {
            *s = true;
        }

        self.wake.notify_all();
    }

    pub fn is_stopped(&self) -> bool {
        self.stopped.lock().map(|s| *s).unwrap_or(true)
    }

    /// 멈춤 신호가 오거나 `timeout` 이 지날 때까지 잠듭니다. 멈춤이면 true.
    pub fn sleep(&self, timeout: Duration) -> bool {
        let Ok(guard) = self.stopped.lock() else { return true };
        self.wake.wait_timeout_while(guard, timeout, |stopped| !*stopped).map(|(g, _)| *g).unwrap_or(true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;

    #[test]
    fn sleep_times_out_when_not_stopped_and_wakes_at_once_when_stopped() {
        let s = Arc::new(StopSignal::new());
        assert!(!s.sleep(Duration::from_millis(10)));
        let s2 = Arc::clone(&s);
        let t = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(20));
            s2.stop();
        });
        assert!(s.sleep(Duration::from_secs(30)));
        assert!(s.is_stopped());
        t.join().unwrap();
        assert!(s.sleep(Duration::from_secs(30))); // 이미 멈춘 뒤에는 기다리지 않음
    }
}
