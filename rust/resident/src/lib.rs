//! AsterCache 상주 서비스.
//!
//! 판단 규칙 모듈(`plan`, `plan_watch`, `tracker`, `load_monitor`, `hold_rules`, `budget`, `warm_rules`, `reread_rules`,
//! `probe_rules`, `guarded_walk`, `touch_walk`, `walk_stops`, `staged_release`, `records`)은 운영체제를 부르지 않는 순수 코드이고,
//! `unsafe` 와 Windows API 호출은 `os` 모듈에만 있습니다. `engine` 이 둘을 이어 한 단계씩 돌립니다.

pub mod budget;
pub mod constants;
pub mod engine;
pub mod guarded_walk;
pub mod hold_rules;
pub mod load_monitor;
pub mod os;
pub mod plan;
pub mod plan_io;
pub mod plan_watch;
pub mod probe_rules;
pub mod records;
pub mod reread_rules;
pub mod staged_release;
pub mod stop;
pub mod store;
pub mod timefmt;
pub mod touch_walk;
pub mod tracker;
pub mod walk_stops;
pub mod warm_rules;
