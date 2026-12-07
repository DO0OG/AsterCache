//! 프로세스 표본으로 게임의 시작·종료·겹침을 알아챕니다 (R-7, R-8, R-10, 5.6). 프로세스를 열지 않고 표본만 받는 순수 코드입니다.

use crate::constants::{EXE_GRACE_MS, FAST_EXIT_MS};
use crate::plan::{Game, Plan};
use std::collections::{HashMap, HashSet};

/// 프로세스 표본 한 줄 (`NtQuerySystemInformation(SystemProcessInformation)` 에서 얻음). 이름은 소문자.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProcSample {
    pub pid: u32,
    pub create_time: u64,
    pub name: String,
    pub read_bytes: u64,
}

type Key = (u32, u64);

impl ProcSample {
    fn key(&self) -> Key {
        (self.pid, self.create_time)
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Event {
    /// 등록 게임이 실행됐다. `started_ms` 는 그 플레이의 첫 프로세스가 실행된 때를 단조 시계로 어림한 값.
    PlayStarted { game: String, started_ms: u64, ambiguous: bool },
    /// 게임이 끝났다 (실행 파일이 20초 넘게 없음). `ran_ms`: 첫 프로세스부터 마지막으로 본 때까지.
    PlayEnded { game: String, ran_ms: u64, fast_exit: bool },
    /// 그 게임의 런처가 새로 실행됐다 (예열을 고르는 계기).
    LauncherStarted { game: String },
    /// 플레이 중인 그 게임의 업데이트 프로세스가 새로 실행됐다 (R-9): 유지 중인 뷰를 해제하는 계기일 뿐, 예열·캐시 점검을 일시 중지하게 하지 않음.
    UpdateProcessStarted { game: String },
}

#[derive(Debug, Clone)]
pub struct Play {
    pub game: String,
    pub started_ms: u64,
    pub last_seen_ms: u64,
    /// 같은 이름의 게임 프로세스가 여럿이라 어느 것이 게임인지 가를 수 없음 (R-10): 그 플레이의 동작을 하지 않음.
    pub ambiguous: bool,
}

#[derive(Debug, Default)]
pub struct Observation {
    pub events: Vec<Event>,
    /// 이번 표본 사이에 게임 프로세스들의 읽기 누계가 늘어난 양 (새 프로세스는 실행된 뒤 읽은 전체).
    pub game_read_delta: u64,
    /// 직전 표본과의 간격 (처음이면 0).
    pub elapsed_ms: u64,
}

#[derive(Debug, Default)]
pub struct Tracker {
    first_observed: bool,
    /// 시작했을 때 이미 실행 중이던 게임들이 모두 끝날 때까지는 아무것도 하지 않음 (R-8).
    waiting_for_clear: bool,
    known: HashSet<Key>,
    play: Option<Play>,
    overlap: bool,
    /// 진행 중인 플레이의 게임 프로세스가 가장 최근의 완전한 표본에 하나라도 있었는가 (20초 유예와 별개로, 게임 시작 시 접근을 바로 멈추는 데 씀).
    present_now: bool,
    read_last: HashMap<Key, u64>,
    last_sample_ms: Option<u64>,
    /// 가장 최근의 완전한 표본에 업데이트 프로세스가 실행 중이던 게임.
    update_running: HashSet<String>,
}

impl Tracker {
    pub fn play(&self) -> Option<&Play> {
        self.play.as_ref()
    }

    /// 완전한 표본을 한 번이라도 받았는가. 받기 전에는 "게임이 없음" 을 알 수 없으므로 유휴 작업을 시작하지 않습니다 (R-10).
    pub fn observed(&self) -> bool {
        self.first_observed
    }

    /// 진행 중인 플레이의 게임 프로세스가 가장 최근의 완전한 표본에 있었는가 (플레이가 없으면 false).
    pub fn game_present_now(&self) -> bool {
        self.play.is_some() && self.present_now
    }

    /// 지금 등록 게임이 하나라도 실행 중인가 (진행 중인 플레이, 시작 때 이미 실행 중이던 게임, 끝난 뒤 남은 게임).
    pub fn game_active(&self) -> bool {
        self.play.is_some() || self.waiting_for_clear
    }

    /// 가장 최근의 완전한 표본에서 그 게임의 등록된 업데이트 프로세스가 실행 중이었는가 (새로 실행됐는지와 무관하게 실행 중이면 참).
    pub fn update_process_running(&self, game: &str) -> bool {
        self.update_running.contains(game)
    }

    /// 등록 게임 둘이 겹쳐 있는가: 새 읽기를 하지 않습니다 (R-8).
    pub fn overlapping(&self) -> bool {
        self.overlap
    }

    /// `procs` 가 비어 있으면 조회가 온전하지 않은 것이므로 "없음" 을 "끝남" 으로 보지 않고 상태를 그대로 둡니다 (R-10).
    pub fn observe(&mut self, now_ms: u64, now_filetime: u64, plan: &Plan, procs: &[ProcSample]) -> Observation {
        let mut out = Observation::default();
        if procs.is_empty() {
            return out;
        }

        out.elapsed_ms = self.last_sample_ms.map_or(0, |t| now_ms.saturating_sub(t));
        self.last_sample_ms = Some(now_ms);
        self.update_running = plan.games.iter().filter(|g| procs.iter().any(|p| g.update_process_names.contains(&p.name))).map(|g| g.name.clone()).collect();
        let running = running_games(plan, procs);

        let mut new_updates = Vec::new();
        if !self.first_observed {
            self.first_observed = true;
            self.waiting_for_clear = !running.is_empty();
        } else {
            self.emit_new_helpers(plan, procs, &mut out.events);
            new_updates = self.new_update_games(plan, procs);
        }

        self.known = interesting_keys(plan, procs);
        if self.waiting_for_clear {
            self.waiting_for_clear = !running.is_empty();
            self.read_last.clear();
            return out;
        }

        self.update_play(now_ms, now_filetime, procs, &running, &mut out);
        // 플레이 사건 뒤에 둡니다: 같은 표본에서 시작한 플레이가 대기 중인 이 사건을 보고 게임 시작 시 접근을 하지 않게
        if let Some(play) = &self.play {
            out.events.extend(new_updates.into_iter().filter(|g| *g == play.game).map(|game| Event::UpdateProcessStarted { game }));
        }

        out
    }

    fn emit_new_helpers(&self, plan: &Plan, procs: &[ProcSample], events: &mut Vec<Event>) {
        for p in procs.iter().filter(|p| !self.known.contains(&p.key())) {
            for g in &plan.games {
                if g.launcher_names.contains(&p.name) {
                    events.push(Event::LauncherStarted { game: g.name.clone() });
                }
            }
        }
    }

    /// 새로 실행된 업데이트 프로세스마다 그 이름을 목록에 둔 게임 (프로세스가 여럿이면 반복됨). 업데이트 프로세스 이름은 모든 게임에 같은 런처 목록이므로,
    /// 사건은 플레이 중인 게임에만 냅니다 (게임이 실행 중이 아닐 때는 쓸 곳이 없음).
    fn new_update_games(&self, plan: &Plan, procs: &[ProcSample]) -> Vec<String> {
        let new = procs.iter().filter(|p| !self.known.contains(&p.key()));
        new.flat_map(|p| plan.games.iter().filter(|g| g.update_process_names.contains(&p.name)).map(|g| g.name.clone())).collect()
    }

    fn update_play(&mut self, now_ms: u64, now_filetime: u64, procs: &[ProcSample], running: &[RunningGame<'_>], out: &mut Observation) {
        if self.play.is_none() {
            // 먼저 실행된 것만 다룹니다: 동시에 보이면 프로세스 생성 시각이 가장 이른 게임.
            let Some(first) = running.iter().min_by_key(|r| r.oldest_create_time) else {
                self.overlap = false;
                return;
            };

            let age_ms = now_filetime.saturating_sub(first.oldest_create_time) / 10_000;
            let started_ms = now_ms.saturating_sub(age_ms);
            let ambiguous = first.ambiguous;
            self.play = Some(Play { game: first.game.name.clone(), started_ms, last_seen_ms: now_ms, ambiguous });
            self.present_now = true;
            self.read_last.clear();
            out.events.push(Event::PlayStarted { game: first.game.name.clone(), started_ms, ambiguous });
        }

        let Some(play) = self.play.as_mut() else { return };
        let mine = running.iter().find(|r| r.game.name == play.game);
        self.present_now = mine.is_some();
        self.overlap = running.iter().any(|r| r.game.name != play.game);
        if let Some(r) = mine {
            play.last_seen_ms = now_ms;
            play.ambiguous |= r.ambiguous;
            out.game_read_delta = read_delta(&mut self.read_last, procs, &r.game.exe_names);
        } else if now_ms.saturating_sub(play.last_seen_ms) >= EXE_GRACE_MS {
            let ran_ms = play.last_seen_ms.saturating_sub(play.started_ms);
            out.events.push(Event::PlayEnded { game: play.game.clone(), ran_ms, fast_exit: ran_ms < FAST_EXIT_MS });
            self.play = None;
            self.present_now = false;
            self.overlap = false;
            self.read_last.clear();
            // 끝난 뒤에도 남아 있는 다른 게임은 이미 시작을 놓친 것이므로 모두 끝날 때까지 다루지 않음
            self.waiting_for_clear = !running.is_empty();
        }
    }
}

struct RunningGame<'a> {
    game: &'a Game,
    oldest_create_time: u64,
    ambiguous: bool,
}

fn running_games<'a>(plan: &'a Plan, procs: &[ProcSample]) -> Vec<RunningGame<'a>> {
    plan.games
        .iter()
        .filter_map(|game| {
            let mine: Vec<&ProcSample> = procs.iter().filter(|p| game.is_exe(&p.name)).collect();
            let oldest = mine.iter().map(|p| p.create_time).min()?;
            let ambiguous = mine.iter().any(|a| mine.iter().any(|b| a.key() != b.key() && a.name == b.name));
            Some(RunningGame { game, oldest_create_time: oldest, ambiguous })
        })
        .collect()
}

fn interesting_keys(plan: &Plan, procs: &[ProcSample]) -> HashSet<Key> {
    procs.iter().filter(|p| plan.games.iter().any(|g| g.launcher_names.contains(&p.name) || g.update_process_names.contains(&p.name))).map(ProcSample::key).collect()
}

/// 프로세스마다 읽기 누계가 늘어난 양을 더합니다 (번호 재사용은 생성 시각으로 가름, 줄어든 누계는 0 으로 봄).
fn read_delta(last: &mut HashMap<Key, u64>, procs: &[ProcSample], exe_names: &[String]) -> u64 {
    let mut total = 0;
    let mut seen = HashSet::new();
    for p in procs.iter().filter(|p| exe_names.contains(&p.name)) {
        let prev = last.insert(p.key(), p.read_bytes).unwrap_or(0);
        total += p.read_bytes.saturating_sub(prev);
        seen.insert(p.key());
    }

    last.retain(|k, _| seen.contains(k));
    total
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MIB;
    use crate::plan::parse;

    const SEC: u64 = 1000;
    const NOW_FT: u64 = 134_090_208_000_000_000;

    fn plan() -> Plan {
        parse(include_bytes!("../tests/data/plan_v3_example.json")).unwrap()
    }

    fn p(pid: u32, name: &str, create: u64, read: u64) -> ProcSample {
        ProcSample { pid, create_time: create, name: name.to_lowercase(), read_bytes: read }
    }

    fn idle() -> Vec<ProcSample> {
        vec![p(4, "system", 1, 0), p(100, "explorer.exe", 2, 0)]
    }

    fn with(extra: Vec<ProcSample>) -> Vec<ProcSample> {
        let mut v = idle();
        v.extend(extra);
        v
    }

    fn obs(t: &mut Tracker, now_ms: u64, procs: &[ProcSample]) -> Observation {
        t.observe(now_ms, NOW_FT, &plan(), procs)
    }

    #[test]
    fn r7_play_starts_when_the_exe_appears_and_ends_after_the_grace() {
        let mut t = Tracker::default();
        assert!(obs(&mut t, 0, &idle()).events.is_empty());
        let started = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        assert_eq!(started.events, [Event::PlayStarted { game: "Call of Duty".into(), started_ms: SEC, ambiguous: false }]);
        assert!(obs(&mut t, 2 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)])).events.is_empty());
        assert!(obs(&mut t, 65 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)])).events.is_empty());
        assert!(obs(&mut t, 80 * SEC, &idle()).events.is_empty()); // 유예 안
        let ended = obs(&mut t, 90 * SEC, &idle());
        assert!(matches!(ended.events[..], [Event::PlayEnded { fast_exit: false, .. }]), "{:?}", ended.events);
        assert!(t.play().is_none());
    }

    #[test]
    fn r7_exit_within_60_seconds_is_a_fast_exit() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        let _ = obs(&mut t, 30 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        let ended = obs(&mut t, 60 * SEC, &idle());
        assert!(matches!(ended.events[..], [Event::PlayEnded { ran_ms: 29_000, fast_exit: true, .. }]), "{:?}", ended.events);
    }

    #[test]
    fn r6_exe_change_within_20_seconds_is_the_same_play_and_keeps_the_start() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        assert!(obs(&mut t, 11 * SEC, &idle()).events.is_empty());
        let next = obs(&mut t, 15 * SEC, &with(vec![p(501, "sp26-cod.exe", NOW_FT + 140_000_000, 0)]));
        assert!(next.events.is_empty(), "{:?}", next.events);
        assert_eq!(t.play().unwrap().started_ms, SEC); // 뒤따르는 프로세스가 기한을 늘리지 않음
    }

    #[test]
    fn r6_a_gap_over_20_seconds_ends_the_play_and_a_later_exe_is_a_new_play() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        let ended = obs(&mut t, 30 * SEC, &idle());
        assert!(matches!(ended.events[..], [Event::PlayEnded { .. }]));
        let again = obs(&mut t, 40 * SEC, &with(vec![p(502, "cod.exe", NOW_FT, 0)]));
        assert!(matches!(again.events[..], [Event::PlayStarted { .. }]));
    }

    #[test]
    fn r6_start_is_estimated_from_the_process_creation_time() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let created = NOW_FT - 4_000 * 10_000; // 4초 전에 실행된 프로세스
        let e = obs(&mut t, 10 * SEC, &with(vec![p(500, "cod.exe", created, 0)]));
        assert_eq!(e.events, [Event::PlayStarted { game: "Call of Duty".into(), started_ms: 6 * SEC, ambiguous: false }]);
    }

    #[test]
    fn r8_second_game_overlapping_is_not_started_and_sets_the_overlap_flag() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        assert!(!t.overlapping());
        let e = obs(&mut t, 5 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0), p(600, "VALORANT-Win64-Shipping.exe", NOW_FT + 1, 0)]));
        assert!(e.events.is_empty());
        assert!(t.overlapping());
        // 먼저 실행된 게임이 끝나도 남은 게임은 시작을 놓쳤으므로 다루지 않음
        let _ = obs(&mut t, 6 * SEC, &with(vec![p(600, "VALORANT-Win64-Shipping.exe", NOW_FT + 1, 0)]));
        let after = obs(&mut t, 40 * SEC, &with(vec![p(600, "VALORANT-Win64-Shipping.exe", NOW_FT + 1, 0)]));
        assert!(matches!(after.events[..], [Event::PlayEnded { .. }]));
        assert!(obs(&mut t, 50 * SEC, &with(vec![p(600, "VALORANT-Win64-Shipping.exe", NOW_FT + 1, 0)])).events.is_empty());
        assert!(t.play().is_none() && t.game_active());
    }

    #[test]
    fn r8_games_already_running_when_the_service_starts_are_left_alone_until_they_all_end() {
        let mut t = Tracker::default();
        let running = with(vec![p(500, "cod.exe", NOW_FT - 100_000_000, 0)]);
        assert!(obs(&mut t, 0, &running).events.is_empty());
        assert!(obs(&mut t, 5 * SEC, &running).events.is_empty());
        assert!(t.play().is_none() && t.game_active());
        assert!(obs(&mut t, 10 * SEC, &idle()).events.is_empty());
        assert!(!t.game_active());
        let e = obs(&mut t, 15 * SEC, &with(vec![p(700, "cod.exe", NOW_FT, 0)]));
        assert!(matches!(e.events[..], [Event::PlayStarted { .. }]));
    }

    #[test]
    fn r10_two_processes_with_the_same_exe_name_make_the_play_ambiguous() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let e = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0), p(501, "cod.exe", NOW_FT + 5, 0)]));
        assert!(matches!(e.events[..], [Event::PlayStarted { ambiguous: true, .. }]));
        // 다른 이름의 두 실행 파일은 모호하지 않음
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let e = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0), p(501, "sp26-cod.exe", NOW_FT + 5, 0)]));
        assert!(matches!(e.events[..], [Event::PlayStarted { ambiguous: false, .. }]));
    }

    #[test]
    fn r10_ambiguity_found_later_sticks_for_the_play() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        let _ = obs(&mut t, 2 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0), p(501, "cod.exe", NOW_FT + 5, 0)]));
        assert!(t.play().unwrap().ambiguous);
    }

    #[test]
    fn r10_an_empty_or_failed_listing_is_unknown_not_ended() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        for s in [30, 60, 90] {
            assert!(obs(&mut t, s * SEC, &[]).events.is_empty());
        }

        assert!(t.play().is_some());
    }

    #[test]
    fn launcher_processes_are_reported_once_when_they_are_new_and_update_processes_only_while_the_game_plays() {
        let mut t = Tracker::default();
        // 처음 표본에 이미 실행 중이던 것은 새로 실행된 것이 아님
        let _ = obs(&mut t, 0, &with(vec![p(10, "steam.exe", 7, 0)]));
        assert!(obs(&mut t, SEC, &with(vec![p(10, "steam.exe", 7, 0)])).events.is_empty());
        // 게임이 실행 중이 아닐 때의 업데이트 프로세스는 알리지 않음 (예열을 일시 중지하게 하지 않음)
        assert!(obs(&mut t, 2 * SEC, &with(vec![p(10, "steam.exe", 7, 0), p(11, "Battle.net.exe", 8, 0)])).events.is_empty());
        // 번호가 재사용되어도 생성 시각이 다르면 새 프로세스
        let e = obs(&mut t, 4 * SEC, &with(vec![p(10, "steam.exe", 999, 0)]));
        assert_eq!(e.events, [Event::LauncherStarted { game: "Call of Duty".into() }]);
        assert!(obs(&mut t, 5 * SEC, &with(vec![p(10, "steam.exe", 999, 0)])).events.is_empty());
    }

    #[test]
    fn r9_an_update_process_that_starts_during_a_play_is_reported_for_that_game_only() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        let e = obs(&mut t, 2 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0), p(11, "Battle.net.exe", 8, 0)]));
        assert_eq!(e.events, [Event::UpdateProcessStarted { game: "Call of Duty".into() }]);
        // 같은 표본에서 게임이 처음 보여도 알림: 시작 사건 뒤에 나와, 그 플레이가 게임 시작 시 접근을 하지 않게 함
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let e = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0), p(11, "Battle.net.exe", 8, 0)]));
        assert!(matches!(e.events[..], [Event::PlayStarted { .. }, Event::UpdateProcessStarted { .. }]), "{:?}", e.events);
    }

    #[test]
    fn game_read_delta_sums_per_process_and_survives_pid_reuse() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let first = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 10 * MIB)]));
        assert_eq!(first.game_read_delta, 10 * MIB); // 새 프로세스는 실행된 뒤 읽은 전체
        let second = obs(&mut t, 2 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 30 * MIB)]));
        assert_eq!((second.game_read_delta, second.elapsed_ms), (20 * MIB, SEC));
        let swapped = obs(&mut t, 3 * SEC, &with(vec![p(501, "sp26-cod.exe", NOW_FT + 9, 5 * MIB)]));
        assert_eq!(swapped.game_read_delta, 5 * MIB);
        let reused = obs(&mut t, 4 * SEC, &with(vec![p(501, "sp26-cod.exe", NOW_FT + 9, 6 * MIB)]));
        assert_eq!(reused.game_read_delta, MIB);
    }

    #[test]
    fn r10_the_same_pid_with_another_creation_time_is_a_new_process_and_its_reads_do_not_continue_the_old_total() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let first = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 900 * MIB)]));
        assert_eq!(first.game_read_delta, 900 * MIB);
        // 번호 500 이 다른 생성 시각으로 다시 나타남: 누계가 900 MiB 에서 이어지지 않고 새 프로세스의 읽기 전체가 증가분
        let reused = obs(&mut t, 2 * SEC, &with(vec![p(500, "cod.exe", NOW_FT + 5_000_000, 7 * MIB)]));
        assert_eq!(reused.game_read_delta, 7 * MIB);
        // 같은 번호·같은 생성 시각이면 이어지는 누계
        let same = obs(&mut t, 3 * SEC, &with(vec![p(500, "cod.exe", NOW_FT + 5_000_000, 9 * MIB)]));
        assert_eq!(same.game_read_delta, 2 * MIB);
    }

    #[test]
    fn r10_a_reused_pid_after_the_grace_is_a_new_play() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let started = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        assert!(matches!(started.events[..], [Event::PlayStarted { .. }]));
        let ended = obs(&mut t, 30 * SEC, &idle());
        assert!(matches!(ended.events[..], [Event::PlayEnded { .. }]));
        let again = obs(&mut t, 40 * SEC, &with(vec![p(500, "cod.exe", NOW_FT + 300_000_000, 0)]));
        assert!(matches!(again.events[..], [Event::PlayStarted { .. }]), "{:?}", again.events);
        assert!(t.game_present_now());
    }

    #[test]
    fn r10_the_tracker_knows_whether_it_has_seen_a_complete_listing_and_whether_the_game_is_there_right_now() {
        let mut t = Tracker::default();
        assert!(!t.observed() && !t.game_present_now());
        let _ = obs(&mut t, 0, &[]); // 빈 목록은 표본이 아님
        assert!(!t.observed());
        let _ = obs(&mut t, SEC, &idle());
        assert!(t.observed() && !t.game_present_now());
        let _ = obs(&mut t, 2 * SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        assert!(t.game_present_now());
        // 20초 유예 안이라 플레이는 이어지지만 지금 프로세스는 없음: 게임 시작 시 접근을 바로 멈추는 데 씀
        let _ = obs(&mut t, 3 * SEC, &idle());
        assert!(t.play().is_some() && !t.game_present_now());
        let _ = obs(&mut t, 4 * SEC, &with(vec![p(501, "sp26-cod.exe", NOW_FT + 9, 0)]));
        assert!(t.game_present_now());
    }

    #[test]
    fn a_game_dropped_from_the_plan_ends_after_the_grace() {
        let mut t = Tracker::default();
        let _ = obs(&mut t, 0, &idle());
        let _ = obs(&mut t, SEC, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        let mut other = plan();
        other.games.remove(0);
        let e = t.observe(30 * SEC, NOW_FT, &other, &with(vec![p(500, "cod.exe", NOW_FT, 0)]));
        assert!(matches!(e.events[..], [Event::PlayEnded { .. }]));
    }
}
