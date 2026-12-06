//! 서비스 멈춤 신호: 제어 관리자(또는 콘솔의 Ctrl+C)가 켜고, 한 단계 사이의 대기를 바로 끝냅니다.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex, Weak};
use std::time::Duration;

/// R4 요청 발행과 서비스·파일 변경 중단을 한 경계로 직렬화합니다.
#[derive(Default)]
pub struct PublishGate {
    blocked: AtomicBool,
}

impl PublishGate {
    pub fn new() -> Self {
        Self { blocked: AtomicBool::new(false) }
    }

    /// 멈춤 표시만 남기고 바로 돌아옵니다: 진행 중인 읽기 호출이 끝나기를 기다리지 않습니다.
    pub fn block(&self) {
        self.blocked.store(true, Ordering::SeqCst);
    }

    pub fn is_blocked(&self) -> bool {
        self.blocked.load(Ordering::SeqCst)
    }

    /// 중단 표시와 실제 발행 호출 사이에 틈이 생기지 않게 게이트를 잠근 채 호출합니다.
    pub fn while_open<T>(&self, publish: impl FnOnce() -> T) -> Option<T> {
        if self.is_blocked() {
            return None;
        }
        Some(publish())
    }
}

#[derive(Default)]
pub struct StopSignal {
    stopped: Mutex<bool>,
    publish_gates: Mutex<Vec<Weak<PublishGate>>>,
    wake: Condvar,
}

impl StopSignal {
    pub const fn new() -> Self {
        Self { stopped: Mutex::new(false), publish_gates: Mutex::new(Vec::new()), wake: Condvar::new() }
    }

    pub fn stop(&self) {
        if let Ok(mut s) = self.stopped.lock() {
            *s = true;
        }

        let gates = if let Ok(mut gates) = self.publish_gates.lock() {
            let live = gates.iter().filter_map(Weak::upgrade).collect::<Vec<_>>();
            gates.retain(|gate| gate.strong_count() > 0);
            live
        } else {
            Vec::new()
        };
        for gate in gates {
            gate.block();
        }

        self.wake.notify_all();
    }

    pub fn register_publish_gate(&self, gate: &Arc<PublishGate>) {
        let Ok(stopped) = self.stopped.lock() else {
            gate.block();
            return;
        };
        if *stopped {
            gate.block();
            return;
        }
        if let Ok(mut gates) = self.publish_gates.lock() {
            gates.push(Arc::downgrade(gate));
        } else {
            gate.block();
        }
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

    #[test]
    fn service_stop_blocks_a_registered_read_publication_gate() {
        let signal = StopSignal::new();
        let gate = Arc::new(PublishGate::new());
        signal.register_publish_gate(&gate);
        assert!(!gate.is_blocked());
        signal.stop();
        assert!(gate.is_blocked());
        assert!(gate.while_open(|| ()).is_none());
    }

    #[test]
    fn a_gate_registered_after_stop_starts_blocked() {
        let signal = StopSignal::new();
        signal.stop();
        let gate = Arc::new(PublishGate::new());
        signal.register_publish_gate(&gate);
        assert!(gate.is_blocked());
    }

    #[test]
    fn blocking_a_gate_returns_at_once_even_while_a_publication_is_running() {
        let gate = Arc::new(PublishGate::new());
        let inner = Arc::clone(&gate);
        let (started_tx, started_rx) = std::sync::mpsc::channel();
        let (release_tx, release_rx) = std::sync::mpsc::channel::<()>();
        let publisher = std::thread::spawn(move || {
            inner.while_open(|| {
                started_tx.send(()).unwrap();
                release_rx.recv().unwrap(); // 읽기 호출이 아직 돌아오지 않은 상태
            })
        });
        started_rx.recv().unwrap();
        gate.block(); // 발행이 끝나기를 기다리면 여기서 멈춤
        assert!(gate.is_blocked());
        release_tx.send(()).unwrap();
        assert!(publisher.join().unwrap().is_some());
    }
}
