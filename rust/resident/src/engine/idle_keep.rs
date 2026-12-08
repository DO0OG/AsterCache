//! 게임이 실행 중이 아닐 때의 캐시 유지: 이번 실행에서 예열을 끝낸 범위를 디스크 읽기 없이 캐시에서만 다시 읽어, 대기 목록에서 늦게 재사용되게 합니다.
//! 회차 발행 규칙(`decide_round_with_limits`)·작업 스레드·읽기 경로는 게임 중 캐시 유지와 같은 것을 쓰고, 여기에는 게임이 없을 때의 상태와
//! 대상 선택·안전 검사·정산·재예열 요청만 둡니다. 게임이 실행되면 진행 중인 회차를 취소하고, 확인한 순번은 그 게임의 게임 중 캐시 유지가 이어받습니다.

use super::*;
use crate::os::memory::standby_sample;
use crate::os::power::on_ac_power;
use crate::reread_rules::{decide_round_with_limits, idle_round_cap_bytes, miss_room_left, power_hold_reason, rewarm_allowed, rewarm_needed, RoundLimits};
use crate::warm_rules::{sampled_disk_state, DiskCounters};

/// 상태가 바뀔 때 로그로 남기는 보류 사유: 디스크로 가는 양과 하루 읽기량의 상한 때문에 발행하지 않는 경우입니다.
const LOGGED_HOLDS: [&str; 2] = ["idle_miss_window_full", "background_read_budget_exhausted"];

/// 예열이 어떤 계획 위에서 끝났는가: 계획 세대가 바뀌어도 설정·허용 경로·범위 목록이 모두 같을 때만 그 예열 기록을 다시 씁니다.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct PrewarmBasis {
    pub(super) fingerprint: u64,
    pub(super) config_stamp: ConfigStamp,
    pub(super) roots: Vec<String>,
}

/// 게임의 디스크 부하를 엔진 주기의 카운터 차이로 판정하는 표본기: 읽기를 멈추고 기다리는 관측 함수를 부르지 않습니다.
struct DiskProbe {
    numbers: Vec<u32>,
    monitor: Option<DiskMonitor>,
    previous: Option<(u64, Vec<DiskCounters>)>,
    state: DiskState,
}

impl DiskProbe {
    fn new() -> Self {
        Self { numbers: Vec::new(), monitor: None, previous: None, state: DiskState::Unknown }
    }

    /// 디스크 누계를 한 번 읽고, 직전 표본과의 차이로 상태를 정합니다. 디스크를 열지 못하거나 조회에 실패하면 모름입니다.
    fn observe(&mut self, numbers: &[u32], now_ms: u64) {
        // 같은 디스크를 쓰는 게임이 표본기를 함께 쓰므로 같은 주기에 두 번 읽지 않습니다.
        if self.previous.as_ref().is_some_and(|(at_ms, _)| *at_ms == now_ms) {
            return;
        }
        if self.numbers != numbers || self.monitor.is_none() {
            self.numbers = numbers.to_vec();
            self.monitor = DiskMonitor::open(numbers);
            self.previous = None;
        }
        let counters = self.monitor.as_ref().and_then(DiskMonitor::read);
        self.state = sampled_disk_state(self.previous.as_ref().map(|(at_ms, before)| (*at_ms, before.as_slice())), now_ms, counters.as_deref(), IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS);
        self.previous = counters.map(|counters| (now_ms, counters));
    }
}

/// 게임이 쓰는 물리 디스크 번호의 정렬된 목록: 디스크 표본기를 나누는 키입니다 (같은 디스크의 게임이 한 표본기를 씀).
fn disk_set(numbers: &[u32]) -> Vec<u32> {
    let mut set = numbers.to_vec();
    set.sort_unstable();
    set.dedup();
    set
}

/// 게임 하나의 유지 상태. 다시 읽기의 공통 상태(`RereadPlayState`)에 한 바퀴 단위의 재예열 판정과 요약용 값을 더한 것입니다.
pub(super) struct IdleGame {
    reread: RereadPlayState,
    /// 이 상태를 만들 때의 범위 목록 지문: 달라지면 버립니다.
    fingerprint: u64,
    /// 대상에서 빠졌지만 진행 중인 회차의 결과를 기다리는 중: 결과를 정산한 뒤 버립니다.
    stale: bool,
    cancel_logged: bool,
    started_logged: bool,
    /// 진행 중인 회차를 발행한 시각(ms).
    round_started_ms: u64,
    /// 지금 한 바퀴의 대상 바이트와, 그동안 판정한 범위: (파일 번호, 시작) → (길이, 미스인가). 같은 범위를 여러 회차가 다시 처리해도 한 번만 셉니다.
    lap_target_bytes: Option<u64>,
    lap_judged: HashMap<(usize, u64), (u64, bool)>,
    /// 한 바퀴의 판정이 재예열 조건에 닿았지만 아직 요청하지 못함 (최소 간격과 하루 횟수 제한).
    rewarm_wanted: bool,
    /// 마지막 주기에 메모리 목록을 읽을 수 있었는가: 읽을 수 있으면 재예열을 확인된 범위의 비율로 판정하고, 읽을 수 없으면 한 바퀴의 표본 판정(`evaluate_lap`)을 씁니다.
    confirm_known: bool,
    /// 예열이 확인 기록(예열 시작·끝의 메모리 목록 값)을 남겼거나 회차가 적중을 확인해 기록을 만든 적이 있는가: 조회 실패로 기록이 처음부터 없는 상태를 캐시에서 밀려난 것으로 보지 않으려는 것입니다.
    /// 거짓이면 이 게임은 확인 기록에 의한 거르기·비율 판정 대신 기존 표본·시간 판정을 씁니다.
    confirm_seeded: bool,
    /// 확인된 비율의 분모(범위 목록 전체 바이트)와 그 값을 구한 입력(범위 목록 지문, 열 수 있는 파일 수): 계획이나 파일 제외 상태가 바뀔 때만 다시 구합니다.
    total_cache: Option<((u64, usize), u64)>,
    /// 확인된 범위가 범위 목록 전체의 75% 아래로 내려가 있는가 (로그와 재예열 표시를 넘어갈 때 한 번만 남기려는 것).
    confirmed_low: bool,
    excluded_bytes: u64,
    /// 직전 요약 이후의 시작 값: 요약 줄에는 그 뒤로 늘어난 양을 적습니다.
    summary_at_ms: u64,
    summary_base: SummaryBase,
    /// 상한 때문에 보류 중인 사유(로그를 상태가 바뀔 때만 남기려는 것).
    logged_hold: Option<&'static str>,
}

#[derive(Debug, Default, Clone, Copy)]
struct SummaryBase {
    rounds: u32,
    cache_hit_bytes: u64,
    miss_request_bytes: u64,
    excluded_bytes: u64,
    thread_cpu_ms: u64,
}

/// 게임이 실행 중이 아닐 때의 캐시 유지 상태 전체.
#[derive(Default)]
pub(super) struct IdleKeep {
    games: HashMap<String, IdleGame>,
    /// 유지 대상 게임 (가장 최근에 플레이한 순서). 이 게임들은 10분 캐시 점검을 받지 않습니다.
    targets: Vec<String>,
    dirty: bool,
    last_refresh_ms: Option<u64>,
    /// 이 시각 전에는 회차를 내지 않습니다: 게임이 끝난 뒤 정산과 종료 뒤 처리가 끝날 시간.
    not_before_ms: u64,
    last_sample_ms: Option<u64>,
    probes: HashMap<Vec<u32>, DiskProbe>,
    /// 게임마다 마지막으로 유지 회차가 정상 종료한 시각 (대상이 된 시각에서 시작): 오래되면 10분 캐시 점검을 다시 허용합니다.
    last_normal_ms: HashMap<String, u64>,
    /// 유지가 대기열에 넣은 재예열 요청의 게임: 실행 직전에 전원 상태를 다시 확인합니다.
    rewarm_pending: HashSet<String>,
    /// 물리 디스크별 최근 600초의 캐시 미스 요청 길이: 게임을 바꾸거나 계획이 바뀌어도 비우지 않습니다.
    miss_windows: HashMap<String, VecDeque<(u64, u64)>>,
    last_rewarm_ms: HashMap<String, u64>,
    /// 이번 실행에서 게임이 끝난 시각 (FILETIME): 계획 파일의 값보다 새로울 수 있어 최근 플레이 순서에 먼저 씁니다.
    ended_ft: HashMap<String, u64>,
    basis: HashMap<String, PrewarmBasis>,
    low_memory: Option<LowMemoryNotice>,
}

impl IdleKeep {
    /// 이 게임이 유지 대상이라 10분 캐시 점검을 받지 않는가. 마지막 정상 회차 뒤 20분이 지났으면 대상이어도 점검을 다시 허용합니다.
    pub(super) fn is_target(&self, game: &str, now_ms: u64) -> bool {
        self.targets.iter().any(|target| target == game) && self.last_normal_ms.get(game).map_or(true, |at| now_ms.saturating_sub(*at) < IDLE_KEEP_PROBE_FALLBACK_MS)
    }

    /// 같은 게임에 자동 재예열을 요청해도 되는가 (유지와 10분 캐시 점검이 같은 시각을 씀: 게임마다 한 시간에 한 번).
    pub(super) fn rewarm_allowed_for(&self, game: &str, now_ms: u64) -> bool {
        rewarm_allowed(self.last_rewarm_ms.get(game).copied(), now_ms)
    }

    /// 자동 재예열 요청을 대기열에 실제로 넣었을 때 시각을 기록합니다.
    pub(super) fn note_rewarm(&mut self, game: &str, now_ms: u64) {
        self.last_rewarm_ms.insert(game.to_string(), now_ms);
    }

    /// 유지가 넣은 재예열 요청을 실행하려는데 배터리 전원이거나 전원 상태를 모르면 true (실행 직전에 전원을 다시 확인함). 대기열에서 사라진 요청의 표시는 지웁니다.
    pub(super) fn rewarm_blocked_by_power(&mut self, queued_games: &[&str], request_game: Option<&str>) -> bool {
        self.rewarm_pending.retain(|game| queued_games.contains(&game.as_str()));
        request_game.is_some_and(|game| self.rewarm_pending.contains(game)) && power_hold_reason(on_ac_power()).is_some()
    }

    /// 진행 중인 유지 회차를 발행한 뒤 지난 시간 (회차가 없으면 None).
    fn round_age_ms(&self, now_ms: u64) -> Option<u64> {
        self.games.values().find(|game| game.reread.ticket.is_some()).map(|game| now_ms.saturating_sub(game.round_started_ms))
    }

    /// 그 게임에서 진행 중인 회차가 있고 같은 범위 목록 위에서 만든 상태인가 (게임 시작과 겹친 회차의 순번을 기다릴지 정함).
    pub(super) fn round_pending_for(&self, game: &str, fingerprint: u64) -> bool {
        self.games.get(game).is_some_and(|state| state.fingerprint == fingerprint && state.reread.ticket.is_some())
    }

    /// 작업 스레드에 진행 중인 유지 회차가 있는가 (취소했지만 결과를 아직 받지 못한 회차도 포함).
    pub(super) fn has_round(&self) -> bool {
        self.games.values().any(|game| game.reread.ticket.is_some())
    }

    /// 게임이 실행될 때 그 게임의 게임 중 캐시 유지가 이어받을 순번: 같은 범위 목록 위에서 만든 상태일 때만 넘깁니다.
    pub(super) fn take_seqs(&mut self, game: &str, fingerprint: u64) -> Option<SeqMap> {
        let state = self.games.get_mut(game).filter(|state| state.fingerprint == fingerprint && !state.stale && state.reread.ticket.is_none())?;
        Some(std::mem::take(&mut state.reread.seqs))
    }

    /// 물리 디스크별 최근 600초의 미스 요청 길이 가운데 가장 큰 값 (게임이 걸친 디스크 모두에서 상한을 지키려는 것).
    fn miss_used(&mut self, disks: &[String], now_ms: u64) -> u64 {
        disks.iter().map(|disk| miss_bytes_in_window(self.miss_windows.entry(disk.clone()).or_default(), now_ms)).max().unwrap_or(0)
    }

    /// 회차 시작 직전의 시각이 게임 종료 뒤 대기를 지났는가.
    fn ready(&self, now_ms: u64) -> bool {
        now_ms >= self.not_before_ms
    }

    /// 대상 목록·표본기·메모리 알림을 비웁니다: 대상이 없으면 디스크 성능 조회와 알림 핸들을 열어 두지 않습니다.
    fn release_resources(&mut self) {
        self.probes.clear();
        self.low_memory = None;
        self.last_sample_ms = None;
        self.last_normal_ms.clear();
    }

    /// 진행 중인 회차의 티켓에 있는 디스크 요청 가운데 아직 청구하지 않은 만큼을 배경 읽기로 청구합니다 (결과가 도착한 뒤에도 한 번만 청구됨).
    pub(super) fn bill_requests(&mut self, ledger: &mut Ledger) -> bool {
        let mut changed = false;
        for game in self.games.values_mut() {
            changed |= bill_ticket_requests(&mut game.reread, ledger, ReadKind::Background);
        }
        changed
    }

    /// 회차가 진행 중이면 결과를 정산한 뒤 버리도록 표시하고, 아니면 바로 버립니다.
    fn drop_game(&mut self, game: &str) {
        match self.games.get_mut(game) {
            Some(state) if state.reread.ticket.is_some() => state.stale = true,
            Some(_) => {
                self.games.remove(game);
            }
            None => {}
        }
    }
}

/// 게임마다 대상 후보의 범위(파일 키, 시작, 끝)가 주어지면, 앞 게임부터 겹치는 바이트를 한 번만 세어 합계가 `cap` 을 넘지 않는 게임을 고릅니다.
/// 합계를 넘기는 게임은 빠지고 뒤의 더 작은 게임이 들어갈 수 있습니다.
fn select_within_cap(ranges_per_game: &[FileSpans], cap: u64) -> Vec<bool> {
    let mut seen: HashMap<FileKey, BTreeMap<u64, u64>> = HashMap::new();
    let mut total = 0u64;
    ranges_per_game
        .iter()
        .map(|ranges| {
            let added: u64 =
                ranges.iter().map(|&(file_ref, start, end)| seen.get(&file_ref).map_or(vec![(start, end)], |spans| unblocked_pieces(spans, start, end)).iter().map(|(s, e)| e - s).sum::<u64>()).sum();
            if total.saturating_add(added) > cap {
                return false;
            }
            total += added;
            for &(file_ref, start, end) in ranges {
                insert_interval(seen.entry(file_ref).or_default(), start, end);
            }
            true
        })
        .collect()
}

/// 한 바퀴의 판정(범위마다 한 번)을 모아 재예열이 필요한지 정합니다. 필요하면 요청 표시를 켜고 로그 줄을 돌려줍니다. 대상 바이트가 없으면(이미 판정함) 아무것도 하지 않습니다.
fn evaluate_lap(state: &mut IdleGame, name: &str) -> Option<String> {
    let target = state.lap_target_bytes.take()?;
    let judged = std::mem::take(&mut state.lap_judged);
    if state.confirm_known {
        return None; // 메모리 목록을 읽을 수 있을 때의 재예열 판정은 확인된 범위의 비율이 합니다 (`step_idle_game`).
    }
    let miss: u64 = judged.values().filter(|(_, missed)| *missed).map(|(length, _)| *length).sum();
    let hit: u64 = judged.values().filter(|(_, missed)| !*missed).map(|(length, _)| *length).sum();
    rewarm_needed(target, hit + miss, miss).then(|| {
        state.rewarm_wanted = true;
        format!("{name}: idle keep finished a lap: {} MiB judged of {} MiB, {} MiB were not in the file cache", (hit + miss) >> 20, target >> 20, miss >> 20)
    })
}

/// 파일을 가리키는 키: (볼륨 번호, 파일 ID). 파일 ID 는 볼륨 안에서만 유일하므로 볼륨을 함께 비교합니다.
type FileKey = (u32, u64);

/// 한 게임의 대상 범위: (파일 키, 시작, 끝) 목록.
type FileSpans = Vec<(FileKey, u64, u64)>;

/// 한 번의 엔진 주기에 모은, 운영체제에서 읽은 입력: 테스트가 값을 직접 넣을 수 있게 판단과 분리합니다.
#[derive(Clone, Copy)]
struct IdleInputs {
    sample: Option<StandbySample>,
    /// 지금의 대기 목록 우선순위 5 값: 확인 기록과 비교해 후보를 거르는 데 씁니다. 메모리 목록을 읽지 못했으면 None (기존 표본·시간 판정).
    confirm: Option<Confirm>,
    /// 모든 게임에 같은 보류 사유 (메모리 압박·전원 상태).
    hold: Option<&'static str>,
    /// 가용 메모리로 정한 한 회차 선택량 상한. 가용 메모리를 모르거나 여유가 없으면 사유.
    round_cap: Result<u64, &'static str>,
}

impl Engine<'_> {
    /// 대상 게임 목록을 다시 계산합니다: 이번 실행에서 예열을 끝낸 범위 가운데 가장 최근에 플레이한 게임부터, 겹치는 범위를 뺀 합계가 5 GiB 에 닿을 때까지.
    /// 바뀐 일이 있으면(예열·세대·파일 변경·게임 종료) 바로, 아니면 `IDLE_KEEP_TARGET_REFRESH_MS` 마다 계산합니다.
    pub(super) fn refresh_idle_targets(&mut self, plan: &Plan, now_ms: u64) {
        let due = self.idle_keep.dirty || self.idle_keep.last_refresh_ms.map_or(true, |at| now_ms.saturating_sub(at) >= IDLE_KEEP_TARGET_REFRESH_MS);
        if !due {
            return;
        }
        self.idle_keep.dirty = false;
        self.idle_keep.last_refresh_ms = Some(now_ms);

        let mut eligible: Vec<(usize, FileSpans)> = Vec::new();
        // 볼륨 이름(`D:` 등)마다 번호를 줍니다. 볼륨을 알 수 없으면 게임마다 따로 번호를 주어 다른 게임과 겹친 것으로 세지 않습니다.
        let mut volumes: HashMap<String, u32> = HashMap::new();
        for (index, game) in plan.games.iter().enumerate() {
            if self.reread_worker.is_none() || !self.idle_keep_may_use(plan, game, now_ms) {
                continue;
            }
            let (Some(full_set), Some(prewarmed)) = (game.warm_set(), self.prewarmed.get(&game.name).filter(|done| !done.is_empty())) else { continue };
            let live = self.live_set(&game.name, full_set, now_ms);
            let probe = RereadPlayState { prewarmed: prewarmed.clone(), ..RereadPlayState::default() };
            let volume = match game.volume.trim().to_ascii_lowercase() {
                name if name.is_empty() => 1_000_000 + index as u32,
                name => {
                    let next = volumes.len() as u32;
                    *volumes.entry(name).or_insert(next)
                }
            };
            let pieces = reread_candidates_of(&probe, &live)
                .iter()
                .filter_map(|candidate| live.files.get(candidate.range.file).map(|file| ((volume, file.file_ref), candidate.range.offset, candidate.range.offset + candidate.range.length)))
                .collect();
            eligible.push((index, pieces));
        }
        let latest = |index: usize| -> Option<u64> { self.idle_keep.ended_ft.get(&plan.games[index].name).copied().max(plan.games[index].last_play_end_filetime) };
        eligible.sort_by_key(|(index, _)| std::cmp::Reverse(latest(*index)));
        let chosen = select_within_cap(&eligible.iter().map(|(_, pieces)| pieces.clone()).collect::<Vec<_>>(), IDLE_KEEP_TARGET_CAP_BYTES);
        let targets: Vec<String> = eligible.iter().zip(chosen).filter(|(_, keep)| *keep).map(|((index, _), _)| plan.games[*index].name.clone()).collect();

        let dropped: Vec<String> = self.idle_keep.games.keys().filter(|name| !targets.contains(name)).cloned().collect();
        for name in dropped {
            self.idle_forget_game(&name, "no_longer_a_target");
        }
        if targets.is_empty() {
            self.idle_keep.release_resources();
        }
        for name in &targets {
            self.idle_keep.last_normal_ms.entry(name.clone()).or_insert(now_ms);
        }
        self.idle_keep.last_normal_ms.retain(|name, _| targets.contains(name));
        self.idle_keep.targets = targets;
        self.idle_keep.dirty = false; // 위에서 빠진 게임을 비우며 켠 표시는 이 계산으로 반영됨
    }

    /// 이 게임에 유지를 쓸 수 있는가: 예열을 이번 실행에서 같은 계획 위에서 끝냈고, 파일 변경 감시가 서 있고, 디스크 번호를 앎. 업데이트 중의 안전은 파일 변경 감시와 열린 파일의 식별 정보 대조, oplock 해제 때의 취소가 맡습니다.
    fn idle_keep_may_use(&self, plan: &Plan, game: &Game, now_ms: u64) -> bool {
        let Some(set) = game.warm_set() else { return false };
        let basis = PrewarmBasis { fingerprint: set.fingerprint, config_stamp: plan.config_stamp, roots: game.allowed_roots.clone() };
        self.usable(game, now_ms) && !game.disk_numbers.is_empty() && self.idle_keep.basis.get(&game.name) == Some(&basis)
    }

    /// 예열이 끝났을 때: 그 예열이 어느 계획 위에서 끝났는지 적고, 그 게임의 유지 상태(제외 목록과 순번)를 새 예열 결과로 다시 잡게 비웁니다.
    pub(super) fn idle_note_prewarmed(&mut self, game: &str, fingerprint: u64, config_stamp: ConfigStamp, roots: Vec<String>) {
        self.idle_keep.basis.insert(game.to_string(), PrewarmBasis { fingerprint, config_stamp, roots });
        self.idle_keep.rewarm_pending.remove(game);
        self.idle_forget_game(game, "prewarm_finished");
    }

    /// 그 게임의 유지 상태를 버리고 진행 중인 회차가 그 게임의 것이면 취소합니다.
    pub(super) fn idle_forget_game(&mut self, game: &str, reason: &str) {
        self.idle_cancel_round_of(Some(game), reason);
        self.idle_keep.drop_game(game);
        self.idle_keep.dirty = true;
    }

    /// 모든 게임의 유지 상태를 버립니다 (새 계획 세대, 게임 종료). 디스크로 가는 양의 창과 재예열 요청 시각은 남깁니다.
    pub(super) fn idle_forget_all(&mut self, reason: &str) {
        self.idle_cancel_round_of(None, reason);
        let names: Vec<String> = self.idle_keep.games.keys().cloned().collect();
        for name in names {
            self.idle_keep.drop_game(&name);
        }
        self.idle_keep.targets.clear();
        self.idle_keep.dirty = true;
    }

    /// 게임이 끝났을 때: 60초 뒤부터 유지를 다시 시작하고, 그 게임을 가장 최근에 플레이한 것으로 기록합니다.
    pub(super) fn idle_on_play_ended(&mut self, game: &str) {
        self.idle_keep.not_before_ms = self.now_ms().saturating_add(PLAY_END_PROBE_DELAY_MS);
        self.idle_keep.ended_ft.insert(game.to_string(), filetime_now());
        self.idle_forget_all("game_exit");
    }

    /// 계획 파일과 설정 파일이 유지 회차를 내거나 계속하기에 맞는지 봅니다: 게임 중 캐시 유지(`reread_stop_gate`)와 같은 검사로, 60초 주기의 계획 확인을 기다리지 않고 지금 파일을 봅니다.
    /// 세대 번호만 바뀐 계획 파일(대상 게임 `game` 의 내용이 같음)로는 멈추지 않습니다.
    fn idle_plan_gate(&mut self, plan: &Plan, game: &str) -> Option<&'static str> {
        self.world.recheck_plan_stamp(&mut self.plan_file, plan, game, PLAN_START_REREAD_MAX_BYTES);
        if !self.plan_active || self.world.plan_dirty {
            return Some("plan_inactive_or_changed");
        }
        if config_stamp(&self.data_dir) != Some(plan.config_stamp) {
            return Some("config_stamp_changed");
        }
        None
    }

    /// 한 엔진 주기마다: 진행 중인 유지 회차를 계속해도 되는지 봅니다. 등록 게임이 실행되었거나 계획·설정·파일·표본·메모리·디스크·전원 상태가 바뀌었으면 취소하고,
    /// 대기 중인 예열 요청이 있는데 회차가 5초를 넘게 진행 중이어도 취소를 요청합니다.
    pub(super) fn guard_idle_round(&mut self) {
        let now_ms = self.now_ms();
        self.guard_idle_round_at(now_ms);
    }

    fn guard_idle_round_at(&mut self, now_ms: u64) {
        let Some(name) = self.idle_keep.games.iter().find(|(_, state)| state.reread.ticket.is_some()).map(|(name, _)| name.clone()) else { return };
        let mut reason = {
            let world = &self.world;
            if world.tracker.game_active() || self.play.is_some() {
                Some("game_detected")
            } else if self.stop.is_stopped() {
                Some("service_stopping")
            } else if world.sample != SampleState::Fresh {
                Some("process_sample_unavailable")
            } else if world.changed.contains_key(&name) || world.unwatched.contains(&name) {
                Some("set_file_changed_or_unwatched")
            } else if self.reread_gates.get(&name).map_or(true, |gate| gate.is_blocked()) {
                Some("file_watch_publish_blocked")
            } else {
                None
            }
        };
        let plan = self.plan.clone();
        if reason.is_none() {
            if let Some(plan) = plan.as_deref() {
                reason = self.idle_plan_gate(plan, &name);
            }
        }
        if reason.is_none() && self.idle_keep.round_age_ms(now_ms).is_some_and(|age| age > IDLE_KEEP_ROUND_MAX_WITH_WAITING_WARM_MS) && self.warm_request_waiting(now_ms) {
            reason = Some("waiting_prewarm_request");
        }
        if let Some(reason) = reason {
            self.idle_cancel_round_of(Some(&name), reason);
        }
    }

    /// 진행 중인 유지 회차가 있으면 메모리·디스크·전원 상태를 봅니다. 회차가 시작된 뒤 다른 프로그램의 할당이나 디스크 쓰기가 늘거나 배터리로 바뀌어도 읽기를 계속하지 않으려는 것입니다.
    pub(super) fn guard_idle_round_resources(&mut self) {
        let Some(name) = self.idle_keep.games.iter().find(|(_, state)| state.reread.ticket.is_some() && !state.cancel_logged).map(|(name, _)| name.clone()) else { return };
        let Some(plan) = self.plan.clone() else { return };
        if self.idle_keep.low_memory.is_none() {
            self.idle_keep.low_memory = LowMemoryNotice::create();
        }
        let now_ms = self.now_ms();
        if let Some(reason) = self.idle_running_hold(&plan, &name, now_ms) {
            self.idle_cancel_round_of(Some(&name), reason);
        }
    }

    /// 실행할 때가 된 예열 요청이 대기열에 있는가.
    fn warm_request_waiting(&self, now_ms: u64) -> bool {
        self.warm_requests.iter().any(|request| request.retry_at_ms <= now_ms)
    }

    /// 진행 중인 회차를 계속해도 되는 메모리·디스크·전원 상태인가 (아니면 사유). 발행 전 검사와 같은 기준입니다.
    fn idle_running_hold(&mut self, plan: &Plan, name: &str, now_ms: u64) -> Option<&'static str> {
        if let Some(reason) = self.reread_pressure(now_ms, self.idle_keep.low_memory.as_ref()) {
            return Some(reason);
        }
        let available = available_mib();
        if idle_round_cap_bytes(available, plan.available_floor_mib()).is_none() {
            return Some(if available.is_some() { "available_memory_low" } else { "available_memory_unknown" });
        }
        if let Some(reason) = power_hold_reason(on_ac_power()) {
            return Some(reason);
        }
        let numbers = plan.game_index(name).map(|i| plan.games[i].disk_numbers.clone()).unwrap_or_default();
        let key = disk_set(&numbers);
        let probe = self.idle_keep.probes.entry(key).or_insert_with(DiskProbe::new);
        probe.observe(&numbers, now_ms);
        (probe.state == DiskState::Busy).then_some("disk_busy")
    }

    /// 진행 중인 유지 회차를 취소하고 취소한 줄을 한 번만 남깁니다 (결과는 나중에 도착해 한 번만 정산됨). `game` 이 있으면 그 게임의 회차만 대상입니다.
    fn idle_cancel_round_of(&mut self, game: Option<&str>, reason: &str) {
        let Some((name, state)) = self.idle_keep.games.iter_mut().find(|(name, state)| state.reread.ticket.is_some() && game.map_or(true, |game| game == name.as_str())) else { return };
        if let Some(worker) = self.reread_worker.as_mut() {
            worker.cancel_round();
        }
        if !std::mem::replace(&mut state.cancel_logged, true) {
            let line = format!("{name}: idle keep round cancelled ({reason})");
            self.log(&line);
        }
    }

    /// 게임이 실행 중이 아닐 때 한 주기: 필요하면 재예열을 요청하고, 표본 간격(2초)마다 입력을 모아 대상 게임을 차례로 보며 회차 하나를 냅니다.
    /// 호출 전제는 `idle_work` 가 확인한 것(계획 활성, 플레이 없음, 완전한 프로세스 표본에 등록 게임 없음)입니다.
    pub(super) fn maintain_idle_keep(&mut self, now_ms: u64, plan: &Arc<Plan>) {
        if self.idle_keep.targets.is_empty() || !self.idle_keep.ready(now_ms) || self.reread_worker.as_ref().map_or(true, RereadWorker::has_round_in_flight) {
            return;
        }
        self.request_idle_rewarms(now_ms);
        if self.idle_keep.last_sample_ms.is_some_and(|at| now_ms.saturating_sub(at) < IDLE_KEEP_SAMPLE_EVERY_MS) {
            return;
        }
        self.idle_keep.last_sample_ms = Some(now_ms);
        if self.idle_keep.low_memory.is_none() {
            self.idle_keep.low_memory = LowMemoryNotice::create();
        }
        let available = available_mib();
        let inputs = IdleInputs {
            sample: standby_sample(now_ms),
            confirm: Confirm::from_lists(crate::os::memory::memory_lists()),
            hold: self.reread_pressure(now_ms, self.idle_keep.low_memory.as_ref()).or_else(|| power_hold_reason(on_ac_power())),
            round_cap: idle_round_cap_bytes(available, plan.available_floor_mib()).ok_or(if available.is_some() { "available_memory_low" } else { "available_memory_unknown" }),
        };
        for name in self.idle_keep.targets.clone() {
            let numbers = plan.game_index(&name).map(|i| plan.games[i].disk_numbers.clone()).unwrap_or_default();
            self.idle_keep.probes.entry(disk_set(&numbers)).or_insert_with(DiskProbe::new).observe(&numbers, now_ms);
        }
        self.run_idle_round(plan, now_ms, inputs);
    }

    /// 대상 게임을 최근 플레이 순서로 보며 첫 번째로 발행 조건을 만족하는 게임의 회차를 냅니다. 회차를 냈으면 true.
    fn run_idle_round(&mut self, plan: &Plan, now_ms: u64, inputs: IdleInputs) -> bool {
        for name in self.idle_keep.targets.clone() {
            let Some(game) = plan.game_index(&name).map(|i| &plan.games[i]) else { continue };
            let Some(full_set) = game.warm_set() else { continue };
            let live = self.live_set(&name, full_set, now_ms);
            let mut state = match self.idle_keep.games.remove(&name) {
                Some(state) if state.fingerprint == full_set.fingerprint && !state.stale && state.reread.disks == game.disk_keys() => state,
                _ => self.new_idle_game(game, full_set, now_ms),
            };
            let issued = self.step_idle_game(&mut state, plan, game, &live, now_ms, inputs);
            self.idle_keep.games.insert(name, state);
            if issued {
                return true;
            }
        }
        false
    }

    fn new_idle_game(&self, game: &Game, full_set: &SetData, now_ms: u64) -> IdleGame {
        // 예열이 같은 범위 목록 위에서 확인 기록을 남겼는지 (`assign_prewarm_seqs` 가 기록을 붙이는 조건과 같음)
        let confirm_seeded =
            self.prewarm_order.get(&game.name).is_some_and(|(fingerprint, _)| *fingerprint == full_set.fingerprint) && self.prewarm_confirm.get(&game.name).copied().flatten().is_some();
        let mut reread = RereadPlayState { disks: game.disk_keys(), prewarmed: self.prewarmed.get(&game.name).cloned().unwrap_or_default(), ..RereadPlayState::default() };
        self.assign_prewarm_seqs(&game.name, full_set, &mut reread.seqs);
        IdleGame {
            reread,
            fingerprint: full_set.fingerprint,
            stale: false,
            cancel_logged: false,
            started_logged: false,
            round_started_ms: 0,
            lap_target_bytes: None,
            lap_judged: HashMap::new(),
            rewarm_wanted: false,
            confirm_known: false,
            confirm_seeded,
            total_cache: None,
            confirmed_low: false,
            excluded_bytes: 0,
            summary_at_ms: now_ms,
            summary_base: SummaryBase::default(),
            logged_hold: None,
        }
    }

    /// 발행 직전 검사: 이 게임의 회차를 내면 안 되게 하는 안전 사유 (없으면 None). 계획·설정·감시 상태는 게임 중 캐시 유지의 `reread_stop_gate` 와 같은 기준이고, 계획 파일과 설정 파일은 지금 다시 봅니다.
    fn idle_safety_gate(&mut self, plan: &Plan, game: &Game) -> Option<&'static str> {
        if self.stop.is_stopped() {
            return Some("service_stopping");
        }
        if plan.generation != self.plan.as_ref().map_or(plan.generation, |current| current.generation) {
            return Some("plan_inactive_or_changed");
        }
        if let Some(reason) = self.idle_plan_gate(plan, &game.name) {
            return Some(reason);
        }
        let world = &self.world;
        if world.sample != SampleState::Fresh || !world.tracker.observed() || world.tracker.game_active() || self.play.is_some() {
            return Some("game_or_sample_unknown");
        }
        if !game.allow.idle_warm {
            return Some("prewarm_permission_revoked");
        }
        if world.changed.contains_key(&game.name) || world.unwatched.contains(&game.name) || self.paused(&game.name, self.now_ms()) {
            return Some("set_file_changed_or_unwatched");
        }
        if self.reread_gates.get(&game.name).map_or(true, |gate| gate.is_blocked()) {
            return Some("file_watch_publish_blocked");
        }
        None
    }

    /// 한 게임의 한 주기: 일시 중지 재개, 보류 사유 확인, 회차 판정, 발행(또는 경계 찾기 시작). 회차를 냈으면 true.
    fn step_idle_game(&mut self, state: &mut IdleGame, plan: &Plan, game: &Game, set: &SetData, now_ms: u64, inputs: IdleInputs) -> bool {
        if state.reread.stopped {
            return false;
        }
        if state.reread.is_paused() {
            if now_ms < state.reread.resume_at_ms {
                return false;
            }
            let paused_s = state.reread.paused_since_ms.map_or(0, |since| now_ms.saturating_sub(since) / 1000);
            state.reread.resume(now_ms);
            self.log(&format!("{}: idle keep resumed after {paused_s} s (last pause reason: {})", game.name, state.reread.last_pause_reason.as_deref().unwrap_or("?")));
        }
        let Some(current) = inputs.sample else {
            state.reread.note_skip("standby_sample_missing");
            state.reread.previous = None;
            return false;
        };
        state.reread.last_sample = Some(current);
        if let Some(reason) = self.idle_safety_gate(plan, game) {
            state.reread.note_skip(reason);
            state.reread.previous = None;
            return false;
        }
        let hold = self.idle_hold_reason(state, game, inputs, now_ms);
        self.note_idle_hold(state, &game.name, hold);
        if let Some(reason) = hold {
            // 보류 중에는 후보를 계산하지 않습니다. 재사용량의 기준 표본만 새로 잡고, 경계 찾기 요청은 그대로 둡니다 (보류가 풀리면 이어서 맡김).
            state.reread.note_decision("pressure_skip");
            state.reread.note_skip(reason);
            if !state.reread.search_pending {
                state.reread.previous = Some(current);
            }
            return false;
        }
        // 캐시에 있다고 확인된 범위만 후보로 삼습니다: 확인 기록이 없는 범위(예열이 끝내지 못했거나, 캐시에 없다고 판정돼 확인 기록이 지워진 범위)는 다음 예열이 끝날 때까지 다시 읽지도 표본을 내지도 않습니다.
        let confirm_now = if state.confirm_seeded { inputs.confirm } else { None };
        let mut confirmed = confirmed_candidates(&state.reread.seqs, reread_candidates_of(&state.reread, set), confirm_now, &state.reread.zero_reuse_streak);
        let candidates = std::mem::take(&mut confirmed.candidates);
        state.confirm_known = confirm_now.is_some();
        // 한 바퀴가 진행 중이면 이어 읽을 후보만 회차 대상으로 삼습니다: 이미 읽은 범위로 빈자리를 채우지 않습니다. 이어 읽을 후보가 하나도 없으면 한 바퀴를 끝냅니다.
        if state.reread.lap_active() && !candidates.iter().any(|candidate| candidate.resume) {
            state.reread.end_lap();
        }
        if let Some(line) = self.judge_confirmed_ratio(state, &game.name, set, &candidates) {
            self.log(&line);
        }
        // 모든 후보의 확인 뒤 재사용량이 0 이면 페이지가 재사용된 적이 없어 다시 읽을 이유가 없으므로 회차를 내지 않습니다 (시간 기준으로 나가던 회차도 마찬가지).
        if state.confirm_known && !candidates.is_empty() && candidates.iter().all(|candidate| confirmed.zero.contains(candidate.range.file, candidate.range.offset)) {
            state.reread.note_decision("no_reuse_since_confirmation");
            if !state.reread.search_pending {
                state.reread.previous = Some(current);
            }
            return false;
        }
        let round_candidates: Cow<[RereadCandidate]> =
            if state.reread.lap_active() { Cow::Owned(candidates.iter().filter(|candidate| candidate.resume).copied().collect()) } else { Cow::Borrowed(&candidates) };

        if state.reread.search_pending {
            // 경계 찾기도 일반 회차처럼 새 표본으로 기준을 잡고 최소 간격이 지난 뒤에 맡깁니다.
            match state.reread.previous {
                None => state.reread.previous = Some(current),
                Some(previous) if current.at_ms.saturating_sub(previous.at_ms) >= REREAD_MIN_ROUND_GAP_MS => {
                    state.reread.search_pending = false;
                    // 확인 뒤 재사용량이 0 인 범위는 밀려났는지 찾을 이유가 없으므로 경계 찾기 후보에서 뺍니다.
                    let search_target: Vec<RereadCandidate> = candidates.iter().filter(|candidate| !confirmed.zero.contains(candidate.range.file, candidate.range.offset)).copied().collect();
                    self.start_idle_search(state, game, set, &search_target, now_ms);
                    if state.reread.ticket.is_none() {
                        // 탐색에 넘길 후보가 없으면 결과가 돌아오지 않으므로, 지금까지 판정한 결과로 한 바퀴의 재예열 판정을 끝냅니다.
                        if let Some(line) = evaluate_lap(state, &game.name) {
                            self.log(&line);
                        }
                    }
                }
                Some(_) => {}
            }
            return state.reread.ticket.is_some();
        }

        let last_issue_ms = *state.reread.last_issue_ms.get_or_insert(current.at_ms);
        let limits = RoundLimits { max_idle_ms: IDLE_KEEP_MAX_IDLE_MS, round_cap_bytes: inputs.round_cap.unwrap_or(0) };
        let decision = decide_round_with_limits(state.reread.previous, Some(current), &round_candidates, false, hold.is_some(), last_issue_ms, state.reread.rounds_since_start == 0, limits);
        match &decision {
            RoundDecision::Reset(_) => state.reread.note_decision("baseline_reset"),
            RoundDecision::SkipPressure(_) => state.reread.note_decision("pressure_skip"),
            RoundDecision::SkipNoRange(_) => state.reread.note_decision("no_range"),
            RoundDecision::WaitMinGap => state.reread.note_decision("min_gap_wait"),
            RoundDecision::WaitThreshold => state.reread.note_decision("threshold_wait"),
            RoundDecision::Issue { .. } => {}
        }
        match decision {
            RoundDecision::Reset(sample) => state.reread.previous = sample,
            RoundDecision::SkipPressure(sample) => {
                if let Some(reason) = hold {
                    state.reread.note_skip(reason);
                }
                state.reread.previous = Some(sample);
            }
            RoundDecision::SkipNoRange(sample) => state.reread.previous = Some(sample),
            RoundDecision::WaitMinGap | RoundDecision::WaitThreshold => {}
            RoundDecision::Issue { ranges, deferred, s0_bytes, reused_bytes, trigger } => {
                let files = round_files(set, ranges.iter().map(|range| range.file));
                let lap_ranges = ranges.clone();
                // 확인 기록의 시작 값은 작업을 넘기기 전에 읽습니다: 작업이 먼저 읽은 페이지가 시작 값을 읽기 전에 재사용되는 일을 막습니다 (이 주기의 입력을 모을 때 읽은 값).
                let start_lists = inputs.confirm;
                let target_bytes: u64 = cohort_bytes(&candidates).iter().sum();
                let (budget, miss_used, open_failures) = self.idle_round_limits(state, now_ms);
                let Some(gate) = self.reread_gates.get(&game.name).cloned() else { return false };
                self.stop.register_publish_gate(&gate);
                let started = self.reread_worker.as_mut().and_then(|worker| {
                    worker.start_round_capped(game.normalized_roots(), files, ranges, Vec::new(), budget, miss_used, IDLE_KEEP_MISS_CAP_BYTES, open_failures, gate, confirmed.zero.clone())
                });
                if let Some(ticket) = started {
                    self.begin_idle_round(state, &game.name, ticket, now_ms);
                    state.reread.round_start_lists = start_lists;
                    // 새 한 바퀴의 대상은 첫 회차가 고른 범위와 상한 때문에 넘긴 범위입니다. 한 바퀴가 끝났는지는 결과를 정산한 뒤에 판단합니다.
                    if !state.reread.lap_active() {
                        state.reread.begin_lap(&lap_ranges, &deferred);
                    }
                    state.reread.round_free = trigger.skips_threshold();
                    state.reread.s0_bytes_last = s0_bytes;
                    state.reread.reused_bytes_last = reused_bytes;
                    state.reread.note_decision(trigger.decision_name());
                    state.reread.last_issue_ms = Some(current.at_ms);
                    state.lap_target_bytes.get_or_insert(target_bytes);
                    return true;
                }
            }
        }
        false
    }

    /// 확인된 범위(캐시에 있다고 확인된 바이트)가 범위 목록 전체 바이트의 75% 아래로 내려가면 재예열이 필요하다고 표시하고 로그 줄을 돌려줍니다.
    /// 메모리 목록을 읽지 못한 주기에는 판정하지 않습니다 (한 바퀴의 표본 판정을 씀). 75% 아래인 동안 한 번만 표시하고, 다시 75% 이상이 되면 표시를 풉니다.
    fn judge_confirmed_ratio(&self, state: &mut IdleGame, name: &str, set: &SetData, candidates: &[RereadCandidate]) -> Option<String> {
        if !state.confirm_known {
            return None;
        }
        let key = (set.fingerprint, set.files.iter().filter(|file| file.in_roots).count());
        let total = match state.total_cache {
            Some((cached_key, total)) if cached_key == key => total,
            _ => {
                let total: u64 =
                    warm_ranges(&set.files, &set.ranges, &set.match_ranges).iter().filter(|range| set.files.get(range.file).is_some_and(|file| file.in_roots)).map(|range| range.length).sum();
                state.total_cache = Some((key, total));
                total
            }
        };
        let confirmed: u64 = candidates.iter().map(|candidate| candidate.range.length).sum();
        let low = total > 0 && confirmed.saturating_mul(100) < total.saturating_mul(IDLE_KEEP_CONFIRMED_MIN_PERCENT);
        if !low {
            state.confirmed_low = false;
            return None;
        }
        if std::mem::replace(&mut state.confirmed_low, true) {
            return None;
        }
        state.rewarm_wanted = true;
        Some(format!("{name}: idle keep: {} MiB of the {} MiB range list are confirmed to be in the file cache (under {IDLE_KEEP_CONFIRMED_MIN_PERCENT}%)", confirmed >> 20, total >> 20))
    }

    /// 이 게임의 회차를 낼 수 없게 하는 보류 사유 (없으면 None): 공통 사유(메모리 압박·전원·가용 메모리), 디스크 부하, 디스크로 가는 양의 상한, 하루 배경 읽기 상한.
    fn idle_hold_reason(&mut self, state: &IdleGame, game: &Game, inputs: IdleInputs, now_ms: u64) -> Option<&'static str> {
        if let Some(reason) = inputs.hold {
            return Some(reason);
        }
        if let Err(reason) = inputs.round_cap {
            return Some(reason);
        }
        match self.idle_keep.probes.get(&disk_set(&game.disk_numbers)).map_or(DiskState::Unknown, |probe| probe.state) {
            DiskState::Idle => {}
            DiskState::Busy => return Some("disk_busy"),
            DiskState::Unknown => return Some("disk_unknown"),
        }
        if !miss_room_left(self.idle_keep.miss_used(&state.reread.disks, now_ms), IDLE_KEEP_MISS_CAP_BYTES) {
            return Some("idle_miss_window_full");
        }
        if self.ledger.read_room_of(&state.reread.disks, ReadKind::Background) == 0 {
            return Some("background_read_budget_exhausted");
        }
        None
    }

    /// 상한 때문에 보류하는 사유가 바뀔 때만 로그 한 줄을 남깁니다 (다른 사유는 건너뜀 횟수로만 셈).
    fn note_idle_hold(&self, state: &mut IdleGame, game: &str, hold: Option<&'static str>) {
        let logged = hold.filter(|reason| LOGGED_HOLDS.contains(reason));
        if state.logged_hold == logged {
            return;
        }
        match logged {
            Some(reason) => self.log(&format!("{game}: idle keep on hold ({reason})")),
            None => self.log(&format!("{game}: idle keep hold released ({})", state.logged_hold.unwrap_or("?"))),
        }
        state.logged_hold = logged;
    }

    /// 회차나 경계 찾기를 맡길 때 넘기는 한도: (배경 읽기 하루 잔여량, 게임이 걸친 물리 디스크 가운데 최근 600초 미스 요청이 가장 큰 값, 재개 뒤 열기 실패 수).
    fn idle_round_limits(&mut self, state: &IdleGame, now_ms: u64) -> (u64, u64, u32) {
        let budget = self.ledger.read_room_of(&state.reread.disks, ReadKind::Background);
        (budget, self.idle_keep.miss_used(&state.reread.disks, now_ms), state.reread.open_failures.saturating_sub(state.reread.open_failures_base))
    }

    /// 회차를 낸 뒤의 기록: 티켓과 회차 수, 시작 줄(처음 발행할 때 한 번).
    fn begin_idle_round(&mut self, state: &mut IdleGame, game: &str, ticket: RereadTicket, now_ms: u64) {
        state.reread.ticket = Some(ticket);
        state.round_started_ms = now_ms;
        state.cancel_logged = false;
        state.reread.rounds = state.reread.rounds.saturating_add(1);
        state.reread.rounds_since_start = state.reread.rounds_since_start.saturating_add(1);
        // 기준은 회차가 끝난 뒤 새 표본으로 다시 잡습니다.
        state.reread.previous = None;
        if !std::mem::replace(&mut state.started_logged, true) {
            let target_mib = state.reread.prewarmed.values().flat_map(|spans| spans.iter().map(|(start, end)| end - start)).sum::<u64>() >> 20;
            self.log(&format!("{game}: idle keep started ({target_mib} MiB of prewarmed ranges are re-read from the file cache only)"));
        }
    }

    /// 연속 미스로 멈춘 회차 뒤에 밀려난 경계를 찾는 작업을 맡깁니다 (게임 중 캐시 유지와 같은 입력과 한도).
    fn start_idle_search(&mut self, state: &mut IdleGame, game: &Game, set: &SetData, candidates: &[RereadCandidate], now_ms: u64) {
        let Some((files, ranges)) = boundary_search_inputs(&state.reread.seqs, set, candidates) else { return };
        let Some(gate) = self.reread_gates.get(&game.name).cloned() else { return };
        self.stop.register_publish_gate(&gate);
        let (budget, miss_used, open_failures) = self.idle_round_limits(state, now_ms);
        let started = self
            .reread_worker
            .as_mut()
            .and_then(|worker| worker.start_round_capped(game.normalized_roots(), files, Vec::new(), ranges, budget, miss_used, IDLE_KEEP_MISS_CAP_BYTES, open_failures, gate, Intervals::default()));
        if let Some(ticket) = started {
            self.begin_idle_round(state, &game.name, ticket, now_ms);
            state.reread.last_search_ms = Some(now_ms);
        }
    }

    /// 재예열이 필요하다고 판정된 게임에 기존 배경 예열 요청을 한 건 넣습니다 (게임마다 한 시간에 한 번까지, 최소 간격과 하루 횟수, 효과 없던 예열 뒤의 일시 중지도 지킴).
    fn request_idle_rewarms(&mut self, now_ms: u64) {
        let wanted: Vec<String> = self.idle_keep.games.iter().filter(|(_, state)| state.rewarm_wanted && !state.stale).map(|(name, _)| name.clone()).collect();
        for name in wanted {
            self.note_evicted(&name); // 재예열이 필요하다는 판정은 예열한 범위가 밀려났다는 뜻이므로 남아 있던 시간을 기록합니다 (같은 예열에는 한 번만).
            if !self.idle_keep.rewarm_allowed_for(&name, now_ms) || !probe_may_request_lift(self.lift_no_gain_until_ms.get(&name).copied(), now_ms) {
                continue;
            }
            // 남아 있던 시간에 따라 늘어나는 최소 간격과 하루 횟수 상한: 막혀 있는 동안 표시는 그대로 두고 간격이 지나면 요청합니다.
            if let Some(why) = self.rewarm_request_blocker(&name) {
                self.log_limited(&name, WaitAction::Lift, why, &format!("{name}: idle keep re-prewarm request waits ({why})"));
                continue;
            }
            // 같은 게임의 요청이 이미 대기 중이면 필요가 충족된 것이므로 표시만 지우고, 시각과 로그는 실제로 대기열에 넣었을 때만 남깁니다.
            let queued = self.enqueue_warm_from_probe(name.clone(), now_ms);
            if let Some(state) = self.idle_keep.games.get_mut(&name) {
                state.rewarm_wanted = false;
            }
            if queued {
                self.idle_keep.note_rewarm(&name, now_ms);
                self.idle_keep.rewarm_pending.insert(name.clone());
                self.log(&format!("{name}: idle keep requested a re-prewarm (a quarter or more of the judged ranges were not in the file cache)"));
            }
        }
    }

    /// 유지 회차의 결과를 정산합니다: 늦게 도착한 결과도 한 번만 정산하고, 판정(일시 중지·중단·경계 찾기)과 한 바퀴의 재예열 판정을 이어서 처리합니다.
    /// 결과가 어느 유지 회차의 것도 아니면 아무것도 하지 않습니다.
    pub(super) fn apply_idle_outcome(&mut self, outcome: &RereadOutcome, now_ms: u64) {
        let Some(name) = self.idle_keep.games.iter().find(|(_, state)| state.reread.ticket.as_ref().is_some_and(|ticket| ticket.generation == outcome.generation)).map(|(name, _)| name.clone()) else {
            return;
        };
        let Some(mut state) = self.idle_keep.games.remove(&name) else { return };
        state.reread.round_end_lists = Confirm::from_lists(crate::os::memory::memory_lists());
        // 시작과 끝의 값이 모두 있는 회차가 적중을 확인하면 그 범위에 확인 기록이 생깁니다.
        state.confirm_seeded |= state.reread.round_start_lists.is_some() && state.reread.round_end_lists.is_some() && !outcome.hit_ranges.is_empty();
        let verdict = absorb_outcome_into(&mut state.reread, outcome, now_ms);
        // 디스크로 간 요청 길이는 게임이 걸친 물리 디스크마다 최근 600초 창에 더합니다 (게임 중 경로의 게임별 창은 쓰지 않음).
        state.reread.miss_window.clear();
        if outcome.miss_bytes > 0 {
            for disk in &state.reread.disks {
                self.idle_keep.miss_windows.entry(disk.clone()).or_default().push_back((now_ms, outcome.miss_bytes));
            }
        }
        let excluded: u64 = outcome.excluded_ranges.iter().chain(&outcome.search_excluded).map(|range| range.length).sum();
        state.excluded_bytes = state.excluded_bytes.saturating_add(excluded);
        // 한 바퀴에서 판정한 범위는 (파일, 시작)마다 한 번만 셉니다: 상한으로 넘긴 범위를 다음 회차가 다시 처리해도 같은 바이트를 두 번 세지 않습니다.
        for range in &outcome.hit_ranges {
            state.lap_judged.insert((range.file, range.offset), (range.length, false));
        }
        for range in outcome.excluded_ranges.iter().chain(&outcome.search_excluded) {
            state.lap_judged.insert((range.file, range.offset), (range.length, true));
        }
        let mut lines: Vec<String> = search_log_line(&name, outcome).into_iter().collect();

        if state.stale {
            self.log_idle_lines(&lines);
            return;
        }
        match verdict {
            OutcomeVerdict::Stop(reason) if reason == REREAD_DAILY_BUDGET_REASON => {
                // 하루 상한은 날이 바뀌면 풀리므로 영구 중단 대신 일시 중지합니다.
                let wait_ms = state.reread.begin_pause("daily_read_budget_exhausted", now_ms);
                lines.push(format!("{name}: idle keep paused (daily_read_budget_exhausted), resumes after {} s at the earliest", wait_ms / 1000));
            }
            OutcomeVerdict::Stop(reason) => {
                state.reread.stopped = true;
                state.reread.stop_reason = Some(reason.to_string());
                lines.push(format!("{name}: idle keep stopped until the next prewarm ({reason})"));
            }
            OutcomeVerdict::Pause(reason) => {
                // 판정 함수는 게임 중 상한(16 MiB)의 이름을 돌려주므로, 게임이 실행 중이 아닐 때의 상한(1 MiB)에 맞는 이름으로 바꿔 기록합니다.
                let reason = if reason == "miss_request_budget_16_mib" { "miss_request_budget_1_mib" } else { reason };
                let wait_ms = state.reread.begin_pause(reason, now_ms);
                lines.push(format!("{name}: idle keep paused ({reason}), resumes after {} s at the earliest", wait_ms / 1000));
            }
            OutcomeVerdict::SearchBoundary => {
                // 경계 찾기는 30초에 한 번까지만 합니다: 그 안에 연속 미스가 또 나오면 일시 중지합니다.
                if state.reread.last_search_ms.is_some_and(|at| now_ms.saturating_sub(at) < REREAD_BOUNDARY_MIN_INTERVAL_MS) {
                    let wait_ms = state.reread.begin_pause("consecutive_miss_ranges_again_within_30_s", now_ms);
                    lines.push(format!("{name}: idle keep paused (consecutive_miss_ranges_again_within_30_s), resumes after {} s at the earliest", wait_ms / 1000));
                } else {
                    state.reread.search_pending = true;
                }
            }
            OutcomeVerdict::Continue => {
                // 취소된 회차가 아니라 정상으로 끝난 회차만 10분 캐시 점검을 대신할 자격을 이어 줍니다.
                if outcome.stopped_reason != Some("generation_invalidated") {
                    self.idle_keep.last_normal_ms.insert(name.clone(), now_ms);
                }
            }
        }
        // 한 바퀴가 끝났을 때(넘긴 범위가 없을 때) 판정한 양과 미스 비율로 재예열이 필요한지 봅니다.
        if !state.reread.is_paused() && !state.reread.stopped && state.reread.resume_ranges.is_empty() && !state.reread.search_pending {
            lines.extend(evaluate_lap(&mut state, &name));
        }
        if now_ms.saturating_sub(state.summary_at_ms) >= IDLE_KEEP_SUMMARY_EVERY_MS {
            let (base, now) = (state.summary_base, &state.reread);
            lines.push(format!(
                "{name}: idle keep summary: {} rounds, cache {} MiB, disk requests {} KiB, excluded {} MiB, cpu {} ms",
                now.rounds - base.rounds,
                (now.cache_hit_bytes - base.cache_hit_bytes) >> 20,
                (now.miss_request_bytes - base.miss_request_bytes) >> 10,
                (state.excluded_bytes - base.excluded_bytes) >> 20,
                now.thread_cpu_ms - base.thread_cpu_ms
            ));
            state.summary_at_ms = now_ms;
            state.summary_base = SummaryBase {
                rounds: now.rounds,
                cache_hit_bytes: now.cache_hit_bytes,
                miss_request_bytes: now.miss_request_bytes,
                excluded_bytes: state.excluded_bytes,
                thread_cpu_ms: now.thread_cpu_ms,
            };
        }
        self.idle_keep.games.insert(name, state);
        self.log_idle_lines(&lines);
    }

    fn log_idle_lines(&self, lines: &[String]) {
        for line in lines {
            self.log(line);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::reread_rules::IssueTrigger;
    use crate::stop::StopSignal;

    const EXAMPLE: &[u8] = include_bytes!("../../tests/data/plan_v3_example.json");
    const GIB: u64 = 1024 * MIB;
    const COD: &str = "Call of Duty";

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("astercache_resident_idle_{}_{}", tag, std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        dir
    }

    fn sample(at_ms: u64, standby_pages: u64, repurposed_pages: u64) -> StandbySample {
        StandbySample { at_ms, standby_pages, repurposed_pages }
    }

    fn ticket(generation: u64) -> RereadTicket {
        RereadTicket {
            generation,
            requested_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            disk_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
            billed_bytes: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        }
    }

    /// 예열을 끝낸 게임 둘이 있는 계획: 두 게임의 범위는 서로 다른 파일의 `range_bytes` 입니다. 첫 게임이 더 최근에 플레이됐습니다.
    fn two_prewarmed_games(dir: &std::path::Path, range_bytes: u64) -> Plan {
        let mut plan = crate::plan::parse(EXAMPLE).unwrap();
        // 설정 파일의 지문이 계획과 같아야 발행 직전 설정 검사를 통과합니다.
        std::fs::create_dir_all(dir).unwrap();
        std::fs::write(dir.join("config.json"), b"{}").unwrap();
        plan.config_stamp = config_stamp(dir).unwrap();
        let mut second = plan.games[0].clone();
        second.name = "Second".into();
        second.exe_names = vec!["second.exe".into()];
        second.launcher_names = vec!["second-launcher.exe".into()];
        second.update_process_names = vec!["second-updater.exe".into()];
        second.last_play_end_filetime = Some(134_090_000_000_000_000);
        let set = second.set.as_mut().unwrap();
        set.fingerprint = 222;
        set.files[0].file_ref = 77;
        set.files[0].length = range_bytes;
        set.ranges = vec![Range { file: 0, offset: 0, length: range_bytes, grade: 7 }];
        plan.games[1] = second;
        let first = plan.games[0].set.as_mut().unwrap();
        first.fingerprint = 111;
        first.files[0].length = range_bytes;
        first.ranges = vec![Range { file: 0, offset: 0, length: range_bytes, grade: 7 }];
        plan
    }

    /// 계획 파일 상태·표본·감시를 갖춘 엔진: 게임이 없고 완전한 표본을 받은 상태에서, 계획의 모든 게임이 예열을 끝낸 것으로 둡니다.
    fn idle_engine<'a>(dir: &std::path::Path, stop: &'a StopSignal, plan: &Plan) -> Engine<'a> {
        std::fs::create_dir_all(dir).unwrap();
        if !dir.join("config.json").exists() {
            std::fs::write(dir.join("config.json"), b"{}").unwrap();
        }
        let mut engine = Engine::new(dir.to_path_buf(), false, stop).unwrap();
        engine.plan_active = true;
        engine.world.sample = SampleState::Fresh;
        engine.world.last_poll_ms = engine.now_ms();
        let proc = |pid: u32, name: &str| crate::tracker::ProcSample { pid, create_time: 1, name: name.to_lowercase(), read_bytes: 0 };
        let _ = engine.world.tracker.observe(0, 0, plan, &[proc(4, "system"), proc(100, "explorer.exe")]);
        for game in &plan.games {
            let Some(set) = game.set.as_ref() else { continue };
            engine.reread_gates.insert(game.name.clone(), Arc::new(PublishGate::new()));
            let mut done: HashMap<u64, BTreeMap<u64, u64>> = HashMap::new();
            for file in &set.files {
                insert_interval(done.entry(file.file_ref).or_default(), 0, file.length);
            }
            engine.prewarmed.insert(game.name.clone(), done);
            engine.prewarm_order.insert(game.name.clone(), (set.fingerprint, set.ranges.clone()));
            engine.idle_keep.basis.insert(game.name.clone(), PrewarmBasis { fingerprint: set.fingerprint, config_stamp: plan.config_stamp, roots: game.allowed_roots.clone() });
        }
        engine
    }

    fn targets(engine: &mut Engine, plan: &Plan) -> Vec<String> {
        engine.idle_keep.dirty = true;
        let now = engine.now_ms();
        engine.refresh_idle_targets(plan, now);
        engine.idle_keep.targets.clone()
    }

    /// 판정·정산 시험용: 대상 게임의 상태를 만들어 두고 돌려줍니다.
    fn put_state(engine: &mut Engine, plan: &Plan, game: &str) {
        let game = plan.game_index(game).map(|i| &plan.games[i]).unwrap();
        let state = engine.new_idle_game(game, game.set.as_ref().unwrap(), 0);
        engine.idle_keep.games.insert(game.name.clone(), state);
    }

    // ---- 대상 선택 ----

    #[test]
    fn targets_are_chosen_by_recent_play_up_to_5_gib_without_counting_overlapping_ranges_twice() {
        let ranges = vec![vec![((0, 1), 0, 3 * GIB)], vec![((0, 2), 0, 3 * GIB)], vec![((0, 1), 0, 2 * GIB), ((0, 3), 0, GIB)]];
        // 첫 게임 3 GiB, 둘째는 합계 6 GiB 가 돼 빠지고, 셋째는 첫 게임과 겹치는 2 GiB 를 뺀 1 GiB 만 더해 들어감
        assert_eq!(select_within_cap(&ranges, 5 * GIB), [true, false, true]);
        assert_eq!(select_within_cap(&ranges[..2], 6 * GIB), [true, true], "합계가 상한과 같으면 들어감");
        assert_eq!(select_within_cap(&[vec![((0, 1), 0, 6 * GIB)]], 5 * GIB), [false], "한 게임이 혼자 상한을 넘으면 빠짐");
        // 같은 파일 ID 와 오프셋이어도 볼륨이 다르면 다른 파일이므로 겹침으로 세지 않음
        assert_eq!(select_within_cap(&[vec![((0, 1), 0, 3 * GIB)], vec![((1, 1), 0, 3 * GIB)]], 5 * GIB), [true, false]);
        assert_eq!(select_within_cap(&[vec![((0, 1), 0, 3 * GIB)], vec![((0, 1), 0, 3 * GIB)]], 5 * GIB), [true, true], "같은 볼륨의 같은 파일은 한 번만 셈");
    }

    #[test]
    fn engine_targets_follow_the_last_play_order_and_leave_out_games_over_the_cap() {
        let dir = temp_dir("targets_cap");
        let stop = StopSignal::new();
        let plan = two_prewarmed_games(&dir, 3 * GIB);
        let mut engine = idle_engine(&dir, &stop, &plan);
        assert_eq!(targets(&mut engine, &plan), [COD], "더 최근에 끝난 게임이 먼저이고 둘째는 합계 6 GiB 라 빠짐");
        assert!(engine.idle_keep.is_target(COD, 0) && !engine.idle_keep.is_target("Second", 0), "빠진 게임은 10분 캐시 점검을 받음");
        // 이번 실행에서 끝난 플레이는 계획 파일의 시각보다 새로우면 먼저 씀
        engine.idle_keep.ended_ft.insert("Second".into(), filetime_now());
        assert_eq!(targets(&mut engine, &plan), ["Second"]);
        let small_dir = temp_dir("targets_small");
        let small = two_prewarmed_games(&small_dir, GIB);
        let mut engine_small = idle_engine(&small_dir, &stop, &small);
        assert_eq!(targets(&mut engine_small, &small), [COD, "Second"], "두 게임의 합이 상한 안이면 둘 다 대상");
        std::fs::remove_dir_all(dir).unwrap();
        let _ = std::fs::remove_dir_all(small_dir);
    }

    #[test]
    fn games_without_a_finished_prewarm_or_with_a_different_basis_are_not_targets() {
        let dir = temp_dir("targets_basis");
        let stop = StopSignal::new();
        let plan = two_prewarmed_games(&dir, GIB);
        let mut engine = idle_engine(&dir, &stop, &plan);
        engine.prewarmed.remove("Second");
        assert_eq!(targets(&mut engine, &plan), [COD], "예열을 끝까지 마치지 않은 게임은 대상이 아님");
        engine.idle_keep.basis.get_mut(COD).unwrap().fingerprint += 1;
        assert!(targets(&mut engine, &plan).is_empty(), "범위 목록 지문이 다른 기록은 쓰지 않음");
        engine.idle_keep.basis.get_mut(COD).unwrap().fingerprint -= 1;
        engine.idle_keep.basis.get_mut(COD).unwrap().roots = vec!["E:\\other".into()];
        assert!(targets(&mut engine, &plan).is_empty(), "허용 경로가 다른 기록은 쓰지 않음");
        engine.idle_keep.basis.get_mut(COD).unwrap().roots = plan.games[0].allowed_roots.clone();
        engine.idle_keep.basis.get_mut(COD).unwrap().config_stamp.length += 1;
        assert!(targets(&mut engine, &plan).is_empty(), "설정 지문이 다른 기록은 쓰지 않음");
        engine.idle_keep.basis.get_mut(COD).unwrap().config_stamp = plan.config_stamp;
        assert_eq!(targets(&mut engine, &plan), [COD], "같은 기록은 계획 세대가 바뀌어도 다시 씀");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_launcher_that_is_always_running_does_not_block_the_keep_but_a_file_change_cancels_and_drops_it() {
        let dir = temp_dir("targets_update");
        let stop = StopSignal::new();
        let plan = two_prewarmed_games(&dir, GIB);
        let mut engine = idle_engine(&dir, &stop, &plan);
        assert_eq!(targets(&mut engine, &plan).len(), 2);
        // Steam 같은 런처가 업데이트 프로세스로 등록돼 평소에 늘 실행 중이어도 유지 대상이고, 회차도 취소하지 않음
        let proc = |pid: u32, name: &str| crate::tracker::ProcSample { pid, create_time: 1, name: name.to_lowercase(), read_bytes: 0 };
        let _ = engine.world.tracker.observe(1_000, 0, &plan, &[proc(4, "system"), proc(100, "explorer.exe"), proc(300, "steam.exe")]);
        assert_eq!(targets(&mut engine, &plan), [COD, "Second"]);
        engine.idle_keep.games.insert(COD.to_string(), engine.new_idle_game(&plan.games[0], plan.games[0].set.as_ref().unwrap(), 0));
        engine.idle_keep.games.get_mut(COD).unwrap().reread.ticket = Some(ticket(3));
        let game = &plan.games[0];
        assert_eq!(engine.idle_safety_gate(&plan, game), None, "런처가 실행 중이어도 발행 검사를 통과함");
        engine.guard_idle_round();
        assert!(!engine.idle_keep.games[COD].cancel_logged, "런처가 실행되어도 진행 중인 회차를 취소하지 않음");
        // 파일 변경이 알려지면 진행 중인 회차를 취소하고, 예열 기록이 지워져 다시 예열할 때까지 대상이 아님
        engine.on_files_may_change(COD, 0, &ChangeScope::Game, "a set file changed");
        assert!(engine.idle_keep.games[COD].cancel_logged && engine.idle_keep.games[COD].stale);
        assert_eq!(targets(&mut engine, &plan), ["Second"]);
        engine.on_files_may_change("Second", 0, &ChangeScope::Game, "a set file changed");
        assert!(targets(&mut engine, &plan).is_empty());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_target_game_whose_keep_has_not_finished_a_round_for_20_minutes_gets_the_ten_minute_check_again() {
        let mut keep = IdleKeep { targets: vec![COD.to_string()], ..IdleKeep::default() };
        assert!(keep.is_target(COD, 0), "기록이 없으면 대상으로 침");
        keep.last_normal_ms.insert(COD.to_string(), 1_000);
        assert!(keep.is_target(COD, 1_000 + IDLE_KEEP_PROBE_FALLBACK_MS - 1));
        assert!(!keep.is_target(COD, 1_000 + IDLE_KEEP_PROBE_FALLBACK_MS), "마지막 정상 회차 뒤 20분이 지나면 점검을 다시 허용");
        keep.last_normal_ms.insert(COD.to_string(), 1_000 + IDLE_KEEP_PROBE_FALLBACK_MS);
        assert!(keep.is_target(COD, 1_000 + IDLE_KEEP_PROBE_FALLBACK_MS + 1), "유지가 정상으로 재개되면 다시 점검 대상에서 뺌");
        assert!(!keep.is_target("Other", 0));
    }

    #[test]
    fn a_target_game_is_left_out_of_the_ten_minute_probe_and_other_games_are_probed() {
        let dir = temp_dir("probe_skip");
        let stop = StopSignal::new();
        let plan = Arc::new(two_prewarmed_games(&dir, GIB));
        let mut engine = idle_engine(&dir, &stop, &plan);
        engine.warm_requests.clear();
        engine.idle_keep.not_before_ms = u64::MAX; // 이 테스트는 회차를 내지 않고 점검 대상만 봄
        engine.idle_keep.dirty = true;
        engine.refresh_idle_targets(&plan, 0);
        engine.idle_keep.targets = vec![COD.to_string()];
        engine.probe_round.restart_now(0);
        engine.idle_work(1, &plan);
        // 점검을 시작하면 디스크를 열지 못하는 이 환경에서도 기다림 기록이 남음: 대상이 아닌 게임만 점검 대상
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        let mentions = |name: &str| {
            engine.wait_logs.keys().any(|key| key.game == name)
                || engine.skip_logs.keys().any(|(game, _, _)| game == name)
                || log.contains(&format!("probe {name} "))
                || log.contains(&format!("{name}: probe"))
        };
        assert!(mentions("Second"), "대상이 아닌 게임은 점검을 시작해 기록이 남아야 함: {log}");
        assert!(!mentions(COD), "대상 게임은 점검하지 않음: {log}");
        std::fs::remove_dir_all(dir).unwrap();
    }

    // ---- 회차 발행 규칙 ----

    #[test]
    fn the_first_round_is_issued_at_once_the_time_basis_is_300_s_and_the_threshold_applies_after_a_lap() {
        let limits = RoundLimits { max_idle_ms: IDLE_KEEP_MAX_IDLE_MS, round_cap_bytes: GIB };
        let candidates = [RereadCandidate { range: Range { file: 0, offset: 0, length: 4 * MIB, grade: 3 }, cohort: crate::reread_rules::CandidateCohort::FirstLoad, resume: false, late: false }];
        let base = sample(0, 262_144, 0); // 대기 목록 1 GiB
        let decide = |current: StandbySample, last_issue: u64, first_round: bool| decide_round_with_limits(Some(base), Some(current), &candidates, false, false, last_issue, first_round, limits);
        assert!(matches!(decide(sample(2_000, 262_144, 0), 0, true), RoundDecision::Issue { trigger: IssueTrigger::FirstRound, .. }), "예열 뒤 첫 회차는 재사용이 없어도 최소 간격 뒤 바로");
        assert_eq!(decide(sample(2_000, 262_144, 0), 0, false), RoundDecision::WaitThreshold, "한 바퀴 뒤에는 재사용량 문턱을 기다림");
        assert_eq!(decide(sample(299_999, 262_144, 0), 0, false), RoundDecision::WaitThreshold, "300초 전에는 시간 기준으로 내지 않음");
        assert!(matches!(decide(sample(300_000, 262_144, 0), 0, false), RoundDecision::Issue { trigger: IssueTrigger::Time, .. }));
        // 대기 메모리의 ¼ 이상이 재사용되면 시간과 관계없이 발행
        let reused = (262_144 - 1_024) / 4 + 1;
        assert!(matches!(decide(sample(2_000, 262_144, reused), 0, false), RoundDecision::Issue { trigger: IssueTrigger::Reuse, .. }));
    }

    #[test]
    fn the_round_size_follows_the_available_memory_room_and_an_unknown_or_missing_room_holds() {
        assert_eq!(idle_round_cap_bytes(Some(4096 + 1024 + 512), 4096), Some(512 * MIB), "가용 − 하한 − 1,024 MiB");
        assert_eq!(idle_round_cap_bytes(Some(40_000), 4096), Some(GIB), "여유가 크면 회차 상한 1 GiB");
        assert_eq!(idle_round_cap_bytes(Some(4096 + 1024), 4096), None, "여유가 없으면 발행하지 않음");
        assert_eq!(idle_round_cap_bytes(Some(1000), 4096), None);
        assert_eq!(idle_round_cap_bytes(None, 4096), None, "조회에 실패하면 발행하지 않음");
        assert_eq!(idle_round_cap_bytes(Some(4096 + 1024 + 512), 1024), Some(512 * MIB), "하한은 최소 4,096 MiB");
        assert_eq!(idle_round_cap_bytes(Some(10_000), 8192), Some(784 * MIB), "계획의 하한이 더 높으면 그 값");
    }

    #[test]
    fn the_battery_a_busy_disk_and_unknown_states_hold_the_round() {
        assert_eq!((power_hold_reason(Some(true)), power_hold_reason(Some(false)), power_hold_reason(None)), (None, Some("on_battery"), Some("power_status_unknown")));
        let mut counters = vec![DiskCounters { disk_number: 1, read_bytes: 0, write_bytes: 0, requests: 0, queue_depth: 0, idle_time: 0, query_time: 0 }];
        let before = counters.clone();
        counters[0].query_time = 20_000_000; // 2초
        counters[0].idle_time = 20_000_000;
        assert_eq!(sampled_disk_state(Some((0, &before)), 2_000, Some(&counters), IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS), DiskState::Idle);
        counters[0].read_bytes = 10 * MIB; // 2초에 10 MiB = 5 MiB/s
        assert_eq!(sampled_disk_state(Some((0, &before)), 2_000, Some(&counters), IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS), DiskState::Busy);
        assert_eq!(sampled_disk_state(None, 2_000, Some(&counters), IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS), DiskState::Unknown, "앞 표본이 없으면 모름");
        assert_eq!(sampled_disk_state(Some((0, &before)), 2_000, None, IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS), DiskState::Unknown, "조회 실패는 보류");
        assert_eq!(sampled_disk_state(Some((0, &before)), 100_000, Some(&counters), IDLE_KEEP_DISK_SAMPLE_MAX_GAP_MS), DiskState::Unknown, "표본 사이가 길면 믿지 않음");
    }

    #[test]
    fn a_round_is_held_by_the_disk_the_battery_memory_and_the_limits_and_issued_when_none_applies() {
        let dir = temp_dir("hold_reasons");
        let stop = StopSignal::new();
        let plan = Arc::new(two_prewarmed_games(&dir, MIB));
        let mut engine = idle_engine(&dir, &stop, &plan);
        engine.plan = Some(Arc::clone(&plan));
        engine.idle_keep.targets = vec![COD.to_string()];
        put_state(&mut engine, &plan, COD);
        let game = &plan.games[0];
        let set_probe = |engine: &mut Engine, state: DiskState| {
            let mut probe = DiskProbe::new();
            probe.state = state;
            engine.idle_keep.probes.insert(vec![1], probe);
        };
        let reason = |engine: &mut Engine, hold: Option<&'static str>, cap: Result<u64, &'static str>| {
            let state = engine.idle_keep.games.remove(COD).unwrap();
            let reason = engine.idle_hold_reason(&state, game, IdleInputs { sample: None, confirm: None, hold, round_cap: cap }, 1_000);
            engine.idle_keep.games.insert(COD.to_string(), state);
            reason
        };
        set_probe(&mut engine, DiskState::Idle);
        assert_eq!(reason(&mut engine, None, Ok(GIB)), None);
        assert_eq!(reason(&mut engine, Some("on_battery"), Ok(GIB)), Some("on_battery"));
        assert_eq!(reason(&mut engine, None, Err("available_memory_low")), Some("available_memory_low"));
        set_probe(&mut engine, DiskState::Busy);
        assert_eq!(reason(&mut engine, None, Ok(GIB)), Some("disk_busy"));
        set_probe(&mut engine, DiskState::Unknown);
        assert_eq!(reason(&mut engine, None, Ok(GIB)), Some("disk_unknown"));
        set_probe(&mut engine, DiskState::Idle);
        // 최근 600초에 디스크로 간 요청이 1 MiB 에 닿으면 창에서 빠질 때까지 보류
        engine.idle_keep.miss_windows.entry("disk 1".into()).or_default().push_back((1_000, MIB));
        assert_eq!(reason(&mut engine, None, Ok(GIB)), Some("idle_miss_window_full"));
        engine.idle_keep.miss_windows.get_mut("disk 1").unwrap().clear();
        // 배경 읽기의 하루 상한이 소진되면 보류
        engine.ledger.add_read_to(&["disk 1".to_string()], BACKGROUND_DAILY_DISK_READ_BYTES, ReadKind::Background);
        assert_eq!(reason(&mut engine, None, Ok(GIB)), Some("background_read_budget_exhausted"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_miss_window_is_per_disk_expires_at_600_s_and_survives_a_game_change() {
        let mut keep = IdleKeep::default();
        let disks = ["disk 1".to_string()];
        assert!(miss_room_left(keep.miss_used(&disks, 0), IDLE_KEEP_MISS_CAP_BYTES));
        keep.miss_windows.entry("disk 1".into()).or_default().push_back((10_000, IDLE_KEEP_MISS_CAP_BYTES - REREAD_SAMPLE_BYTES));
        assert!(miss_room_left(keep.miss_used(&disks, 10_001), IDLE_KEEP_MISS_CAP_BYTES), "표본 하나가 더 들어갈 만큼 남음");
        keep.miss_windows.get_mut("disk 1").unwrap().push_back((20_000, REREAD_SAMPLE_BYTES));
        assert!(!miss_room_left(keep.miss_used(&disks, 20_001), IDLE_KEEP_MISS_CAP_BYTES), "1 MiB 에 닿으면 발행하지 않음");
        assert!(!miss_room_left(keep.miss_used(&disks, 609_999), IDLE_KEEP_MISS_CAP_BYTES), "첫 항목은 600초가 지나기 전까지 창 안");
        assert!(miss_room_left(keep.miss_used(&disks, 610_000), IDLE_KEEP_MISS_CAP_BYTES), "600초가 지나면 그 항목이 창에서 빠짐");
        assert_eq!(keep.miss_used(&["disk 2".to_string()], 20_001), 0, "다른 디스크의 창과 따로 셈");
        assert_eq!(keep.miss_used(&["disk 2".to_string(), "disk 1".to_string()], 20_001), REREAD_SAMPLE_BYTES, "여러 디스크에 걸친 게임은 가장 큰 값");
    }

    #[test]
    fn the_miss_window_is_not_cleared_when_the_game_changes_or_the_plan_is_replaced() {
        let dir = temp_dir("window_kept");
        let stop = StopSignal::new();
        let plan = two_prewarmed_games(&dir, MIB);
        let mut engine = idle_engine(&dir, &stop, &plan);
        engine.idle_keep.miss_windows.entry("disk 1".into()).or_default().push_back((5_000, 4096));
        engine.idle_forget_all("plan_generation_changed");
        engine.idle_on_play_ended(COD);
        engine.idle_note_prewarmed("Second", 1, plan.config_stamp, Vec::new());
        assert_eq!(engine.idle_keep.miss_windows["disk 1"], [(5_000, 4096)]);
        std::fs::remove_dir_all(dir).unwrap();
    }

    // ---- 게임 시작·종료와 정산 ----

    #[test]
    fn a_game_that_starts_cancels_the_round_once_and_the_late_result_is_settled_once() {
        let dir = temp_dir("game_start");
        let stop = StopSignal::new();
        let plan = Arc::new(two_prewarmed_games(&dir, MIB));
        let mut engine = idle_engine(&dir, &stop, &plan);
        engine.idle_keep.targets = vec![COD.to_string()];
        put_state(&mut engine, &plan, COD);
        let issued = ticket(5);
        issued.disk_bytes.store(8192, std::sync::atomic::Ordering::Release);
        engine.idle_keep.games.get_mut(COD).unwrap().reread.ticket = Some(issued);
        engine.guard_idle_round();
        assert!(!engine.idle_keep.games[COD].cancel_logged, "게임이 없고 안전하면 취소하지 않음");
        // 게임 프로세스가 보이면 취소 줄을 한 번만 남김
        let proc = |pid: u32, name: &str| crate::tracker::ProcSample { pid, create_time: 1, name: name.to_lowercase(), read_bytes: 0 };
        let _ = engine.world.tracker.observe(1_000, 0, &plan, &[proc(4, "system"), proc(100, "explorer.exe"), proc(20, "cod.exe")]);
        engine.guard_idle_round();
        engine.guard_idle_round();
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert_eq!(log.matches("idle keep round cancelled (game_detected)").count(), 1, "{log}");
        // 늦게 도착한 결과: 디스크 요청 8 KiB 는 배경 읽기로 한 번만 청구하고 회차 통계만 더함
        assert!(engine.idle_keep.bill_requests(&mut engine.ledger));
        assert!(!engine.idle_keep.bill_requests(&mut engine.ledger), "같은 요청을 두 번 청구하지 않음");
        assert_eq!(engine.ledger.disks["disk 1"].background_bytes_today, 8192);
        let late = RereadOutcome { generation: 5, requested_bytes: 8192, miss_bytes: 8192, stopped_reason: Some("generation_invalidated"), ..RereadOutcome::default() };
        engine.apply_reread_outcome(late, 2_000);
        let state = &engine.idle_keep.games[COD];
        assert!(state.reread.ticket.is_none() && !state.reread.is_paused() && !state.reread.stopped, "취소된 회차의 결과로 일시 중지하지 않음");
        assert_eq!(state.reread.requested_done, 8192);
        assert_eq!(engine.idle_keep.miss_windows["disk 1"], [(2_000, 8192)]);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_sequence_numbers_checked_while_no_game_runs_are_handed_to_the_in_play_keep_without_reinitializing() {
        let dir = temp_dir("seq_handover");
        let stop = StopSignal::new();
        let plan = Arc::new(two_prewarmed_games(&dir, MIB));
        let mut engine = idle_engine(&dir, &stop, &plan);
        put_state(&mut engine, &plan, COD);
        let fingerprint = plan.games[0].set.as_ref().unwrap().fingerprint;
        let before = engine.idle_keep.games[COD].reread.seqs.seq_at(0, 0);
        let hit = engine.idle_keep.games.get_mut(COD).unwrap().reread.seqs.assign_next(0, 0, MIB);
        assert!(hit > before, "적중을 확인한 범위는 예열 순서보다 큰 순번을 받음");
        assert!(engine.idle_keep.take_seqs(COD, fingerprint + 1).is_none(), "범위 목록이 다르면 넘기지 않음");
        let game = &plan.games[0];
        let mut play = PlayState {
            game: COD.into(),
            load: LoadMonitor::default(),
            record: PlayRecord { game: COD.into(), ..PlayRecord::default() },
            set_fingerprint: None,
            plan_config_stamp: None,
            update_started: false,
            files_changed: false,
            low_memory: None,
            start_retry_after_load: false,
            reread: RereadPlayState::default(),
        };
        engine.start_reread(game, &mut play);
        assert_eq!(play.reread.seqs.seq_at(0, 0), hit, "게임 중 캐시 유지가 예열 순서로 다시 초기화하지 않고 확인한 순번을 이어받음");
        assert!(engine.idle_keep.take_seqs(COD, fingerprint).map_or(true, |seqs| seqs.seq_at(0, 0) == 0), "넘긴 뒤 유지 상태에는 순번이 남지 않음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_keep_restarts_60_s_after_a_game_ends_and_drops_the_states() {
        let dir = temp_dir("restart_after_end");
        let stop = StopSignal::new();
        let plan = Arc::new(two_prewarmed_games(&dir, MIB));
        let mut engine = idle_engine(&dir, &stop, &plan);
        put_state(&mut engine, &plan, COD);
        engine.idle_on_play_ended(COD);
        let ended_at = engine.now_ms();
        assert!(engine.idle_keep.games.is_empty() && engine.idle_keep.ended_ft.contains_key(COD));
        assert!(!engine.idle_keep.ready(ended_at + PLAY_END_PROBE_DELAY_MS - 1_000), "종료 뒤 60초 전에는 시작하지 않음");
        assert!(engine.idle_keep.ready(ended_at + PLAY_END_PROBE_DELAY_MS + 5), "60초가 지나면 다시 시작");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_first_round_waits_for_a_baseline_then_is_issued_and_a_hold_reason_prevents_it() {
        let dir = temp_dir("issue_round");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        let mut probe = DiskProbe::new();
        probe.state = DiskState::Idle;
        engine.idle_keep.probes.insert(vec![1], probe);
        let at = |at_ms| IdleInputs { sample: Some(sample(at_ms, 262_144, 0)), confirm: None, hold: None, round_cap: Ok(GIB) };
        assert!(!engine.run_idle_round(&plan, 1_000, at(1_000)), "첫 표본은 기준만 잡음");
        assert!(!engine.run_idle_round(&plan, 2_000, at(2_000)), "최소 간격(2초) 전에는 내지 않음");
        assert!(engine.run_idle_round(&plan, 3_000, at(3_000)), "예열 뒤 첫 회차는 재사용량과 관계없이 최소 간격 뒤 바로");
        let state = &engine.idle_keep.games[COD];
        assert!(state.reread.ticket.is_some() && state.reread.rounds == 1 && state.lap_target_bytes == Some(MIB));
        assert_eq!(state.reread.decisions.get("issue_first_round"), Some(&1));
        assert!(engine.idle_keep.has_round());
        // 회차는 파일을 열지 못해도 끝나므로 취소하고 결과를 받아 정산함
        engine.idle_forget_all("test");
        let deadline = Instant::now() + Duration::from_secs(20);
        let outcome = loop {
            if let Some(outcome) = engine.reread_worker.as_mut().unwrap().try_outcome() {
                break outcome;
            }
            assert!(Instant::now() < deadline, "회차가 끝나지 않음");
            std::thread::sleep(Duration::from_millis(5));
        };
        engine.apply_reread_outcome(outcome, 4_000);
        assert!(!engine.idle_keep.has_round() && engine.idle_keep.games.is_empty());
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert!(log.contains("idle keep started") && log.contains("idle keep round cancelled (test)"), "{log}");

        // 배터리 전원이면 발행하지 않고 건너뜀 횟수에만 남김
        let (mut engine2, plan2) = engine_with_idle_round(&temp_dir("issue_hold"), &stop);
        let mut probe = DiskProbe::new();
        probe.state = DiskState::Idle;
        engine2.idle_keep.probes.insert(vec![1], probe);
        let held = |at_ms| IdleInputs { sample: Some(sample(at_ms, 262_144, 0)), confirm: None, hold: Some("on_battery"), round_cap: Ok(GIB) };
        assert!(!engine2.run_idle_round(&plan2, 1_000, held(1_000)) && !engine2.run_idle_round(&plan2, 3_000, held(3_000)));
        let state = &engine2.idle_keep.games[COD];
        assert!(state.reread.ticket.is_none() && state.reread.skipped_reasons.get("on_battery") == Some(&2), "{:?}", state.reread.skipped_reasons);
        std::fs::remove_dir_all(dir).unwrap();
        let _ = std::fs::remove_dir_all(temp_dir("issue_hold"));
    }

    #[test]
    fn a_file_change_a_watch_failure_or_an_update_process_stops_the_issue() {
        let dir = temp_dir("safety_gate");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        let game = &plan.games[0];
        assert_eq!(engine.idle_safety_gate(&plan, game), None);
        engine.world.changed.insert(COD.to_string(), ChangeScope::Game);
        assert_eq!(engine.idle_safety_gate(&plan, game), Some("set_file_changed_or_unwatched"));
        engine.world.changed.clear();
        engine.world.unwatched.insert(COD.to_string());
        assert_eq!(engine.idle_safety_gate(&plan, game), Some("set_file_changed_or_unwatched"), "감시를 세우지 못했거나 끊긴 게임");
        engine.world.unwatched.clear();
        engine.reread_gates.get(COD).unwrap().block();
        assert_eq!(engine.idle_safety_gate(&plan, game), Some("file_watch_publish_blocked"));
        engine.reread_gates.insert(COD.to_string(), Arc::new(PublishGate::new()));
        engine.plan_active = false;
        assert_eq!(engine.idle_safety_gate(&plan, game), Some("plan_inactive_or_changed"));
        engine.plan_active = true;
        engine.play = Some(PlayState {
            game: COD.into(),
            load: LoadMonitor::default(),
            record: PlayRecord::default(),
            set_fingerprint: None,
            plan_config_stamp: None,
            update_started: false,
            files_changed: false,
            low_memory: None,
            start_retry_after_load: false,
            reread: RereadPlayState::default(),
        });
        assert_eq!(engine.idle_safety_gate(&plan, game), Some("game_or_sample_unknown"), "게임이 실행 중이면 새 회차를 내지 않음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    fn plain_play(game: &str) -> PlayState {
        PlayState {
            game: game.into(),
            load: LoadMonitor::default(),
            record: PlayRecord { game: game.into(), ..PlayRecord::default() },
            set_fingerprint: None,
            plan_config_stamp: None,
            update_started: false,
            files_changed: false,
            low_memory: None,
            start_retry_after_load: false,
            reread: RereadPlayState::default(),
        }
    }

    #[test]
    fn a_round_still_in_flight_at_game_start_hands_over_its_sequence_numbers_after_it_is_settled() {
        let dir = temp_dir("seq_inflight");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        let fingerprint = plan.games[0].set.as_ref().unwrap().fingerprint;
        let hit = engine.idle_keep.games.get_mut(COD).unwrap().reread.seqs.assign_next(0, 0, MIB);
        engine.idle_keep.games.get_mut(COD).unwrap().reread.ticket = Some(ticket(7));
        let mut play = plain_play(COD);
        engine.start_reread(&plan.games[0], &mut play);
        assert_eq!(play.reread.await_idle_seqs, Some(fingerprint), "회차가 끝나지 않았으면 넘겨받을 때까지 기다림");
        assert!(engine.take_pending_idle_seqs(&mut play), "정산 전에는 게임 중 첫 회차를 내지 않음");
        let outcome =
            RereadOutcome { generation: 7, stopped_reason: Some("generation_invalidated"), hit_ranges: vec![Range { file: 0, offset: 0, length: MIB, grade: 1 }], ..RereadOutcome::default() };
        engine.apply_reread_outcome(outcome, 1_000);
        assert!(!engine.take_pending_idle_seqs(&mut play), "정산한 뒤에는 기다리지 않음");
        assert!(play.reread.seqs.seq_at(0, 0) > hit, "취소된 회차가 확인한 순번까지 이어받음");
        assert_eq!(play.reread.await_idle_seqs, None);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_lap_counts_each_range_once_and_still_ends_when_the_boundary_search_has_no_candidates() {
        let dir = temp_dir("lap_judging");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        let range = |offset, length| Range { file: 0, offset, length, grade: 1 };
        // 6 MiB 대상: 첫 회차가 4 MiB 를 적중으로 읽고 넘긴 범위가 남음, 다음 회차가 같은 4 MiB 를 다시 적중시키고 2 MiB 가 미스
        engine.idle_keep.games.get_mut(COD).unwrap().lap_target_bytes = Some(6 * MIB);
        arm(&mut engine, 1);
        engine.apply_reread_outcome(RereadOutcome { generation: 1, hit_ranges: vec![range(0, 4 * MIB)], resume_ranges: vec![range(4 * MIB, 2 * MIB)], ..RereadOutcome::default() }, 1_000);
        assert!(!engine.idle_keep.games[COD].rewarm_wanted, "넘긴 범위가 남아 아직 한 바퀴가 끝나지 않음");
        engine.idle_keep.games.get_mut(COD).unwrap().reread.resume_ranges.clear();
        arm(&mut engine, 2);
        engine.apply_reread_outcome(RereadOutcome { generation: 2, hit_ranges: vec![range(0, 4 * MIB)], excluded_ranges: vec![range(4 * MIB, 2 * MIB)], ..RereadOutcome::default() }, 2_000);
        assert!(engine.idle_keep.games[COD].rewarm_wanted, "고유한 6 MiB 가운데 2 MiB(33%)가 미스: 같은 적중을 두 번 세면 20% 가 돼 요청하지 않게 됨");

        // 경계 찾기를 맡길 후보가 없으면 결과가 돌아오지 않으므로 그 자리에서 판정을 끝냄
        let game = &plan.games[0];
        let set = game.set.as_ref().unwrap();
        let mut state = engine.new_idle_game(game, set, 0);
        state.reread.search_pending = true;
        state.reread.previous = Some(sample(0, 262_144, 0));
        state.reread.excluded_ranges.push(range(0, MIB));
        state.lap_target_bytes = Some(MIB);
        state.lap_judged.insert((0, 0), (MIB, true));
        let mut probe = DiskProbe::new();
        probe.state = DiskState::Idle;
        engine.idle_keep.probes.insert(vec![1], probe);
        let inputs = IdleInputs { sample: Some(sample(3_000, 262_144, 0)), confirm: None, hold: None, round_cap: Ok(GIB) };
        assert!(!engine.step_idle_game(&mut state, &plan, game, set, 3_000, inputs));
        assert!(!state.reread.search_pending && state.rewarm_wanted, "후보가 없어도 누적 결과로 재예열 판정을 마침");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_hold_keeps_the_pending_boundary_search_and_skips_the_candidate_calculation() {
        let dir = temp_dir("hold_search");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        let game = &plan.games[0];
        let set = game.set.as_ref().unwrap();
        let mut state = engine.new_idle_game(game, set, 0);
        state.reread.search_pending = true;
        state.reread.previous = Some(sample(0, 262_144, 0));
        let held = IdleInputs { sample: Some(sample(5_000, 262_144, 0)), confirm: None, hold: Some("disk_busy"), round_cap: Ok(GIB) };
        assert!(!engine.step_idle_game(&mut state, &plan, game, set, 5_000, held));
        assert!(state.reread.search_pending, "보류 중에는 경계 찾기 요청을 지우지 않음");
        assert_eq!(state.reread.previous, Some(sample(0, 262_144, 0)));
        assert_eq!(state.reread.skipped_reasons.get("disk_busy"), Some(&1));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_config_file_change_blocks_the_issue_at_once_and_a_waiting_prewarm_request_cancels_a_slow_round() {
        let dir = temp_dir("config_gate");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        let game = &plan.games[0];
        assert_eq!(engine.idle_safety_gate(&plan, game), None);
        std::fs::write(dir.join("config.json"), b"{\"changed\": true}").unwrap();
        assert_eq!(engine.idle_safety_gate(&plan, game), Some("config_stamp_changed"), "60초 주기의 계획 확인을 기다리지 않고 설정 파일을 봄");
        std::fs::write(dir.join("config.json"), b"{}").unwrap();

        arm(&mut engine, 4);
        let state = engine.idle_keep.games.get_mut(COD).unwrap();
        state.round_started_ms = 0;
        engine.warm_requests.clear();
        engine.guard_idle_round_at(10_000);
        assert!(!engine.idle_keep.games[COD].cancel_logged, "대기 중인 예열 요청이 없으면 취소하지 않음");
        engine.enqueue_warm(Some("Second".to_string()), 0);
        engine.guard_idle_round_at(IDLE_KEEP_ROUND_MAX_WITH_WAITING_WARM_MS);
        assert!(!engine.idle_keep.games[COD].cancel_logged, "5초 안에는 취소하지 않음");
        engine.guard_idle_round_at(IDLE_KEEP_ROUND_MAX_WITH_WAITING_WARM_MS + 1);
        assert!(engine.idle_keep.games[COD].cancel_logged, "대기 중인 예열 요청이 있고 회차가 5초를 넘으면 취소를 요청");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_rewarm_request_that_was_not_queued_leaves_no_time_or_log_and_the_time_is_shared() {
        let dir = temp_dir("rewarm_shared");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        engine.warm_requests.clear();
        engine.enqueue_warm(Some(COD.to_string()), 0); // 같은 게임의 요청이 이미 대기 중
        engine.idle_keep.games.get_mut(COD).unwrap().rewarm_wanted = true;
        engine.request_idle_rewarms(5_000);
        assert!(!engine.idle_keep.games[COD].rewarm_wanted && engine.idle_keep.rewarm_allowed_for(COD, 5_000), "이미 대기 중이면 필요만 충족된 것이고 시각은 기록하지 않음");
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert!(!log.contains("requested a re-prewarm"), "{log}");
        engine.idle_keep.note_rewarm(COD, 5_000);
        assert!(!engine.idle_keep.rewarm_allowed_for(COD, 5_001) && engine.idle_keep.rewarm_allowed_for(COD, 5_000 + IDLE_KEEP_REWARM_MIN_INTERVAL_MS), "10분 점검도 같은 시각을 씀");
        // 대기열에서 사라진 요청의 표시는 지우고, 그 게임의 요청은 전원 때문에 막지 않음
        engine.idle_keep.rewarm_pending.insert("Gone".to_string());
        assert!(!engine.idle_keep.rewarm_blocked_by_power(&[COD], Some(COD)));
        assert!(engine.idle_keep.rewarm_pending.is_empty());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_pause_for_the_one_mib_cap_is_logged_with_its_real_limit_and_a_normal_round_renews_the_fallback_time() {
        let dir = temp_dir("pause_names");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        arm(&mut engine, 1);
        engine.apply_reread_outcome(RereadOutcome { generation: 1, stopped_reason: Some("play_miss_budget"), stop_play: true, ..RereadOutcome::default() }, 1_000);
        assert_eq!(engine.idle_keep.games[COD].reread.last_pause_reason.as_deref(), Some("miss_request_budget_1_mib"));
        assert!(!engine.idle_keep.last_normal_ms.contains_key(COD), "일시 중지한 회차는 정상 종료로 세지 않음");
        engine.idle_keep.games.get_mut(COD).unwrap().reread.end_pause(2_000);
        arm(&mut engine, 2);
        engine.apply_reread_outcome(RereadOutcome { generation: 2, cache_hits: MIB, ..RereadOutcome::default() }, 3_000);
        assert_eq!(engine.idle_keep.last_normal_ms.get(COD), Some(&3_000));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_disk_probe_shared_by_games_on_the_same_disk_reads_once_per_cycle() {
        let mut probe = DiskProbe::new();
        probe.state = DiskState::Idle;
        probe.previous = Some((100, Vec::new()));
        probe.observe(&[1], 100);
        assert!(probe.monitor.is_none() && probe.state == DiskState::Idle, "같은 주기의 두 번째 호출은 아무것도 하지 않음");
        assert_eq!(disk_set(&[2, 1, 2]), [1, 2]);
    }

    // ---- 결과 처리와 재예열 ----

    fn engine_with_idle_round<'a>(dir: &std::path::Path, stop: &'a StopSignal) -> (Engine<'a>, Arc<Plan>) {
        let plan = Arc::new(two_prewarmed_games(dir, MIB));
        let mut engine = idle_engine(dir, stop, &plan);
        engine.idle_keep.targets = vec![COD.to_string()];
        put_state(&mut engine, &plan, COD);
        (engine, plan)
    }

    fn arm(engine: &mut Engine, generation: u64) {
        let state = engine.idle_keep.games.get_mut(COD).unwrap();
        state.reread.ticket = Some(ticket(generation));
    }

    #[test]
    fn a_result_that_needs_a_pause_pauses_the_game_and_a_hit_round_resets_the_wait() {
        let dir = temp_dir("outcome_pause");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        arm(&mut engine, 1);
        let slow = RereadOutcome { generation: 1, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        engine.apply_reread_outcome(slow, 1_000);
        let state = &engine.idle_keep.games[COD];
        assert!(state.reread.is_paused() && state.reread.resume_at_ms == 1_000 + pause_wait_ms(0));
        // 취소 지연과 완료 미확인이 겹치면 완료 미확인이 우선해 그 게임의 유지를 이번 실행에서 멈춤
        engine.idle_keep.games.get_mut(COD).unwrap().reread.end_pause(2_000);
        arm(&mut engine, 2);
        let both =
            RereadOutcome { generation: 2, stopped_reason: Some("unconfirmed_io_completion"), stop_play: true, cancel_wait_max_ms: (REREAD_CANCEL_MAX_MS + 1) as f64, ..RereadOutcome::default() };
        engine.apply_reread_outcome(both, 3_000);
        assert!(engine.idle_keep.games[COD].reread.stopped);
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert!(log.contains("idle keep stopped until the next prewarm (unconfirmed_io_completion)"), "{log}");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_daily_budget_stop_pauses_instead_of_stopping_for_good() {
        let dir = temp_dir("outcome_budget");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        arm(&mut engine, 1);
        engine.apply_reread_outcome(RereadOutcome { generation: 1, budget_exhausted: true, ..RereadOutcome::default() }, 1_000);
        let state = &engine.idle_keep.games[COD];
        assert!(state.reread.is_paused() && !state.reread.stopped);
        assert_eq!(state.reread.last_pause_reason.as_deref(), Some("daily_read_budget_exhausted"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_lap_with_a_quarter_of_the_judged_ranges_missing_asks_for_one_re_prewarm_per_hour() {
        assert!(!rewarm_needed(100 * MIB, 49 * MIB, 40 * MIB), "판정한 양이 대상의 절반에 못 미치면 요청하지 않음");
        assert!(rewarm_needed(100 * MIB, 50 * MIB, 13 * MIB), "절반 이상을 판정하고 미스가 25% 이상");
        assert!(!rewarm_needed(100 * MIB, 100 * MIB, 24 * MIB), "미스가 25% 미만");
        assert!(rewarm_needed(100 * MIB, 100 * MIB, 25 * MIB), "미스가 정확히 25%");
        assert!(!rewarm_needed(100 * MIB, 0, 0));
        assert!(rewarm_allowed(None, 0) && !rewarm_allowed(Some(0), IDLE_KEEP_REWARM_MIN_INTERVAL_MS - 1) && rewarm_allowed(Some(0), IDLE_KEEP_REWARM_MIN_INTERVAL_MS));

        let dir = temp_dir("rewarm");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        engine.warm_requests.clear();
        // 대상 1 MiB 의 3/4 를 판정하고 그중 1/3 이 미스인 한 바퀴
        engine.idle_keep.games.get_mut(COD).unwrap().lap_target_bytes = Some(MIB);
        arm(&mut engine, 1);
        let range = |offset, length| Range { file: 0, offset, length, grade: 1 };
        let lap = RereadOutcome { generation: 1, hit_ranges: vec![range(0, MIB / 2)], excluded_ranges: vec![range(MIB / 2, MIB / 4)], ..RereadOutcome::default() };
        engine.apply_reread_outcome(lap, 1_000);
        assert!(engine.idle_keep.games[COD].rewarm_wanted, "한 바퀴가 끝나 재예열이 필요하다고 판정");
        engine.request_idle_rewarms(2_000);
        assert_eq!(engine.warm_requests.len(), 1);
        assert_eq!(engine.warm_requests[0].game.as_deref(), Some(COD));
        assert!(!engine.warm_requests[0].before_play, "자동 재예열은 배경 읽기");
        assert!(!engine.idle_keep.games[COD].rewarm_wanted);
        // 한 시간 안에 다시 필요해져도 요청하지 않고, 한 시간이 지나면 요청함
        engine.warm_requests.clear();
        engine.idle_keep.games.get_mut(COD).unwrap().rewarm_wanted = true;
        engine.request_idle_rewarms(2_000 + IDLE_KEEP_REWARM_MIN_INTERVAL_MS - 1);
        assert!(engine.warm_requests.is_empty() && engine.idle_keep.games[COD].rewarm_wanted);
        engine.request_idle_rewarms(2_000 + IDLE_KEEP_REWARM_MIN_INTERVAL_MS);
        assert_eq!(engine.warm_requests.len(), 1);
        // 재예열이 끝나면 그 게임의 제외 목록과 순번을 새 예열 결과로 다시 잡음
        engine.idle_keep.games.get_mut(COD).unwrap().reread.excluded_ranges.push(range(0, MIB));
        engine.idle_note_prewarmed(COD, plan.games[0].set.as_ref().unwrap().fingerprint, plan.config_stamp, plan.games[0].allowed_roots.clone());
        assert!(!engine.idle_keep.games.contains_key(COD), "상태를 비워 다음 주기에 새 예열 결과로 다시 만듦");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_range_judged_missing_is_not_sampled_again_until_the_next_prewarm() {
        let dir = temp_dir("excluded_until_prewarm");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        arm(&mut engine, 1);
        let missed = Range { file: 0, offset: 0, length: MIB, grade: 7 };
        engine.apply_reread_outcome(RereadOutcome { generation: 1, excluded_ranges: vec![missed], ..RereadOutcome::default() }, 1_000);
        let set = plan.games[0].set.as_ref().unwrap();
        let state = &engine.idle_keep.games[COD];
        assert!(reread_candidates_of(&state.reread, set).is_empty(), "미스로 확인한 범위는 후보에서 빠짐");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_plan_generation_change_cancels_the_round_and_a_pending_search_waits_for_its_own_result() {
        let dir = temp_dir("generation_cancel");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        arm(&mut engine, 9);
        engine.on_new_generation(&plan);
        let state = &engine.idle_keep.games[COD];
        assert!(state.stale && state.cancel_logged, "회차가 끝나기 전에는 상태를 남겨 결과를 한 번 정산함");
        engine.apply_reread_outcome(RereadOutcome { generation: 9, requested_bytes: 4096, ..RereadOutcome::default() }, 5_000);
        assert!(!engine.idle_keep.games.contains_key(COD), "정산한 뒤 버림");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_surge_result_twice_within_30_s_pauses_and_the_first_one_asks_for_a_boundary_search() {
        let dir = temp_dir("surge");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        arm(&mut engine, 1);
        engine.apply_reread_outcome(RereadOutcome { generation: 1, surge: true, ..RereadOutcome::default() }, 1_000);
        assert!(engine.idle_keep.games[COD].reread.search_pending);
        engine.idle_keep.games.get_mut(COD).unwrap().reread.last_search_ms = Some(1_000);
        engine.idle_keep.games.get_mut(COD).unwrap().reread.search_pending = false;
        arm(&mut engine, 2);
        engine.apply_reread_outcome(RereadOutcome { generation: 2, surge: true, ..RereadOutcome::default() }, 10_000);
        assert!(engine.idle_keep.games[COD].reread.is_paused(), "30초 안의 두 번째 연속 미스는 일시 중지");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_summary_line_is_written_at_most_once_per_ten_minutes_and_the_state_json_gets_no_new_field() {
        let dir = temp_dir("summary");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        for (generation, at_ms) in [(1, 1_000u64), (2, IDLE_KEEP_SUMMARY_EVERY_MS - 1), (3, IDLE_KEEP_SUMMARY_EVERY_MS + 1)] {
            arm(&mut engine, generation);
            engine.apply_reread_outcome(RereadOutcome { generation, cache_hits: 3 * MIB, ..RereadOutcome::default() }, at_ms);
        }
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert_eq!(log.matches("idle keep summary").count(), 1, "{log}");
        assert!(log.contains("cache 9 MiB"), "{log}");
        let state_json = serde_json::to_string(&engine.ledger).unwrap();
        assert!(!state_json.contains("idle"), "state.json 에는 새 항목을 더하지 않음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_background_kind_is_used_for_the_daily_charge_of_idle_requests() {
        let dir = temp_dir("bill_background");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        let issued = ticket(4);
        issued.disk_bytes.store(GUARDED_READ_BYTES, std::sync::atomic::Ordering::Release);
        engine.idle_keep.games.get_mut(COD).unwrap().reread.ticket = Some(issued);
        engine.bill_all_reread_requests();
        let disk = &engine.ledger.disks["disk 1"];
        assert_eq!((disk.read_bytes_today, disk.background_bytes_today), (GUARDED_READ_BYTES, GUARDED_READ_BYTES));
        std::fs::remove_dir_all(dir).unwrap();
    }

    // ---- 확인된 범위만 읽기, 확인된 비율로 재예열 판정 (이슈 #537) ----

    fn confirm_of(reused_pages: u64) -> Option<Confirm> {
        Some(Confirm { reused_pages, standby_pages: 100 })
    }

    /// 1 MiB 범위 가운데 앞 `confirmed_bytes` 만 확인 기록(재사용 누계 `confirmed_at`)과 함께 두고 나머지는 순번만 있는 상태로 만듭니다.
    fn state_with_confirmed(engine: &mut Engine, confirmed_bytes: u64, confirmed_at: u64) {
        let state = engine.idle_keep.games.get_mut(COD).unwrap();
        state.confirm_seeded = true;
        state.reread.seqs = SeqMap::default();
        if confirmed_bytes > 0 {
            state.reread.seqs.assign_confirmed(0, 0, confirmed_bytes, confirm_of(confirmed_at));
        }
        if confirmed_bytes < MIB {
            state.reread.seqs.assign_next(0, confirmed_bytes, MIB - confirmed_bytes);
        }
    }

    /// 디스크가 유휴 상태인 것으로 두고, 그 게임의 상태로 한 주기를 돌립니다 (`confirm` 은 지금의 대기 목록 우선순위 5 값).
    fn step(engine: &mut Engine, plan: &Plan, confirm: Option<Confirm>, at_ms: u64) -> bool {
        let mut probe = DiskProbe::new();
        probe.state = DiskState::Idle;
        engine.idle_keep.probes.insert(vec![1], probe);
        let game = &plan.games[0];
        let set = game.set.as_ref().unwrap();
        let mut state = engine.idle_keep.games.remove(COD).unwrap();
        let inputs = IdleInputs { sample: Some(sample(at_ms, 262_144, 0)), confirm, hold: None, round_cap: Ok(GIB) };
        let issued = engine.step_idle_game(&mut state, plan, game, set, at_ms, inputs);
        engine.idle_keep.games.insert(COD.to_string(), state);
        issued
    }

    #[test]
    fn a_round_is_not_issued_while_no_page_was_reused_since_the_confirmation_even_by_the_time_basis() {
        let dir = temp_dir("zero_reuse");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        // 확인 때 재사용 누계가 10 이고 지금도 10: 확인 뒤 재사용량 0 이라 첫 회차도 시간 기준(300초) 회차도 내지 않음
        state_with_confirmed(&mut engine, MIB, 10);
        assert!(!step(&mut engine, &plan, confirm_of(10), 1_000));
        assert!(!step(&mut engine, &plan, confirm_of(10), 400_000));
        let state = &engine.idle_keep.games[COD];
        assert_eq!(state.reread.decisions.get("no_reuse_since_confirmation"), Some(&2));
        assert!(state.confirm_known && !state.rewarm_wanted && state.reread.ticket.is_none());
        assert_eq!(state.reread.previous, Some(sample(400_000, 262_144, 0)), "기준 표본은 계속 새로 잡음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_round_is_issued_when_pages_were_reused_since_the_confirmation_and_it_starts_from_the_gathered_value() {
        let dir = temp_dir("reuse_issue");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        state_with_confirmed(&mut engine, MIB, 10);
        let now = confirm_of(50); // 확인 뒤 40 페이지가 재사용됨
        assert!(!step(&mut engine, &plan, now, 1_000), "첫 표본은 기준만 잡음");
        assert!(!step(&mut engine, &plan, now, 2_000), "최소 간격(2초) 전에는 내지 않음");
        assert!(step(&mut engine, &plan, now, 3_000));
        let state = &engine.idle_keep.games[COD];
        assert!(state.reread.ticket.is_some() && state.reread.round_start_lists == now);
        // 회차는 파일을 열지 못해도 끝나므로 취소하고 결과를 받아 정산함
        engine.idle_forget_all("test");
        let deadline = Instant::now() + Duration::from_secs(20);
        let outcome = loop {
            if let Some(outcome) = engine.reread_worker.as_mut().unwrap().try_outcome() {
                break outcome;
            }
            assert!(Instant::now() < deadline, "회차가 끝나지 않음");
            std::thread::sleep(Duration::from_millis(5));
        };
        engine.apply_reread_outcome(outcome, 4_000);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_range_without_a_confirmation_is_not_a_candidate_and_a_failed_memory_list_keeps_the_old_rule() {
        let dir = temp_dir("unconfirmed");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        // 확인 기록이 없는 범위만 있으면 후보가 없어 회차도 재사용 판정도 없고, 확인된 비율이 0% 이므로 재예열이 필요하다고 표시함
        state_with_confirmed(&mut engine, 0, 10);
        assert!(!step(&mut engine, &plan, confirm_of(10), 1_000));
        let state = &engine.idle_keep.games[COD];
        assert!(!state.reread.decisions.contains_key("no_reuse_since_confirmation") && state.rewarm_wanted);
        // 메모리 목록을 읽지 못한 주기: 순번이 있는 범위가 모두 후보이고 확인된 비율로 판정하지 않음 (기존 표본·시간 판정)
        let (mut engine2, plan2) = engine_with_idle_round(&temp_dir("unconfirmed_none"), &stop);
        state_with_confirmed(&mut engine2, MIB / 4, 10);
        assert!(!step(&mut engine2, &plan2, None, 1_000));
        let state = &engine2.idle_keep.games[COD];
        assert!(!state.confirm_known && !state.rewarm_wanted, "조회에 실패하면 비율로 재예열을 요청하지 않음");
        assert_eq!(state.reread.decisions.get("baseline_reset"), Some(&1));
        std::fs::remove_dir_all(dir).unwrap();
        let _ = std::fs::remove_dir_all(temp_dir("unconfirmed_none"));
    }

    #[test]
    fn a_re_prewarm_is_wanted_once_when_the_confirmed_share_falls_under_75_percent_and_released_at_75() {
        let dir = temp_dir("confirmed_share");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        state_with_confirmed(&mut engine, MIB / 4, 10); // 확인된 범위 25%
        assert!(!step(&mut engine, &plan, confirm_of(10), 1_000));
        assert!(engine.idle_keep.games[COD].rewarm_wanted && engine.idle_keep.games[COD].confirmed_low);
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert_eq!(log.matches("0 MiB of the 1 MiB range list are confirmed to be in the file cache (under 75%)").count(), 1, "{log}");
        // 요청이 대기열에 들어가 표시를 지운 뒤에도 같은 상태에서는 다시 표시하지 않음
        engine.idle_keep.games.get_mut(COD).unwrap().rewarm_wanted = false;
        assert!(!step(&mut engine, &plan, confirm_of(10), 3_000));
        assert!(!engine.idle_keep.games[COD].rewarm_wanted);
        // 정확히 75% 는 아래가 아니므로 표시를 풀고, 다시 50% 로 내려가면 새로 표시함
        state_with_confirmed(&mut engine, MIB * 3 / 4, 10);
        step(&mut engine, &plan, confirm_of(10), 5_000);
        assert!(!engine.idle_keep.games[COD].rewarm_wanted && !engine.idle_keep.games[COD].confirmed_low);
        state_with_confirmed(&mut engine, MIB / 2, 10);
        step(&mut engine, &plan, confirm_of(10), 7_000);
        assert!(engine.idle_keep.games[COD].rewarm_wanted);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_lap_sample_judgment_is_not_used_when_the_confirmed_share_decides() {
        let dir = temp_dir("lap_not_used");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        let range = |offset, length| Range { file: 0, offset, length, grade: 1 };
        let state = engine.idle_keep.games.get_mut(COD).unwrap();
        state.confirm_known = true;
        state.lap_target_bytes = Some(MIB);
        arm(&mut engine, 1);
        let lap = RereadOutcome { generation: 1, hit_ranges: vec![range(0, MIB / 2)], excluded_ranges: vec![range(MIB / 2, MIB / 4)], ..RereadOutcome::default() };
        engine.apply_reread_outcome(lap, 1_000);
        let state = &engine.idle_keep.games[COD];
        assert!(!state.rewarm_wanted && state.lap_target_bytes.is_none(), "표본 판정(미스 25%)이 아니라 확인된 비율로만 재예열을 요청함");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_re_prewarm_request_waits_for_the_minimum_gap_that_grows_with_a_short_stay() {
        let dir = temp_dir("rewarm_gap");
        let stop = StopSignal::new();
        let (mut engine, _plan) = engine_with_idle_round(&dir, &stop);
        engine.warm_requests.clear();
        engine.note_prewarm_ended(COD, false); // 이번 실행에서 방금 끝난 예열이 바로 밀려난 것으로 판정됨
        engine.idle_keep.games.get_mut(COD).unwrap().rewarm_wanted = true;
        engine.request_idle_rewarms(2_000);
        assert!(engine.warm_requests.is_empty() && engine.idle_keep.games[COD].rewarm_wanted, "간격이 지나기 전에는 요청하지 않고 표시는 그대로 둠");
        assert_eq!(engine.ledger.rewarm(COD).gap_min(), 120, "남아 있던 시간이 60분 미만이라 간격이 두 배로 늘어남");
        let log = std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default();
        assert!(log.contains("idle keep re-prewarm request waits (rewarm_gap_not_elapsed)"), "{log}");
        // 그 예열이 이번 실행 이전의 것이면(재부팅 뒤) 막지 않음
        engine.run_start_ft = filetime_now() + 10_000_000;
        engine.request_idle_rewarms(3_000);
        assert_eq!(engine.warm_requests.len(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_game_with_four_background_prewarms_blocks_general_and_automatic_requests_but_lets_a_launcher_request_reach_the_read() {
        let dir = temp_dir("daily_gate_warm");
        let stop = StopSignal::new();
        let plan = Arc::new(two_prewarmed_games(&dir, MIB));
        let mut engine = idle_engine(&dir, &stop, &plan);
        engine.warm_requests.clear();
        for _ in 0..BACKGROUND_PREWARMS_PER_DAY {
            engine.note_prewarm_ended(COD, false);
        }
        engine.run_start_ft = filetime_now() + 10_000_000; // 간격은 지난 것으로 두고 하루 횟수만 봄
        let blocked = |engine: &Engine| std::fs::read_to_string(engine.store.dir().join("resident.log")).unwrap_or_default().matches("lifting skipped, background_prewarm_daily_limit").count();
        // 일반 요청(서비스 시작·새 세대·날짜 변경)과 캐시 점검·유지가 낸 자동 요청은 읽기 직전에 막힘
        for request in [None, Some(COD.to_string())] {
            engine.enqueue_warm(request.clone(), 0);
            let now = engine.now_ms();
            engine.warm(&plan, 0, request.clone(), now);
            assert!(!engine.warm_requests.iter().any(|queued| queued.game == request), "막힌 요청은 끝남");
        }
        assert_eq!(blocked(&engine), 1, "같은 게임·사유의 줄은 10분에 한 번만 남김");
        // 런처·트레이의 플레이 직전 요청은 이 검사를 지나 읽기 단계(디스크를 열 수 없는 환경에서는 디스크 확인)에 닿음
        engine.enqueue_before_play_warm(COD.to_string(), 0);
        let now = engine.now_ms();
        engine.warm(&plan, 0, Some(COD.to_string()), now);
        assert_eq!(blocked(&engine), 1, "플레이 직전 요청은 하루 횟수로 막지 않음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_game_whose_prewarm_left_no_confirmation_record_keeps_the_sample_rule_instead_of_a_zero_percent_share() {
        let dir = temp_dir("unseeded");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        assert!(!engine.idle_keep.games[COD].confirm_seeded, "예열이 확인 기록을 남기지 못했음(메모리 목록 조회 실패)");
        engine.idle_keep.games.get_mut(COD).unwrap().reread.seqs.assign_next(0, 0, MIB);
        assert!(!step(&mut engine, &plan, confirm_of(10), 1_000));
        let state = &engine.idle_keep.games[COD];
        assert!(!state.confirm_known && !state.rewarm_wanted && !state.confirmed_low, "0% 로 보고 재예열을 요청하지 않음");
        assert_eq!(state.reread.decisions.get("baseline_reset"), Some(&1));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_denominator_of_the_confirmed_share_is_computed_once_per_plan_and_file_state() {
        let dir = temp_dir("total_cache");
        let stop = StopSignal::new();
        let (mut engine, plan) = engine_with_idle_round(&dir, &stop);
        state_with_confirmed(&mut engine, MIB, 10);
        step(&mut engine, &plan, confirm_of(10), 1_000);
        let cached = engine.idle_keep.games[COD].total_cache;
        assert_eq!(cached.map(|(_, total)| total), Some(MIB));
        engine.idle_keep.games.get_mut(COD).unwrap().total_cache = cached.map(|(key, _)| (key, 7 * MIB)); // 같은 입력이면 다시 계산하지 않고 이 값을 씀
        step(&mut engine, &plan, confirm_of(10), 3_000);
        assert_eq!(engine.idle_keep.games[COD].total_cache.map(|(_, total)| total), Some(7 * MIB));
        std::fs::remove_dir_all(dir).unwrap();
    }
}
