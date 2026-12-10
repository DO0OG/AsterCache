//! 계획 파일 읽기와 검증 (형식 문서 2·4~8절). 운영체제를 부르지 않는 순수 코드입니다.

use crate::constants::{
    HOLD_FLOOR_MAX_MIB, HOLD_FLOOR_MIN_MIB, HOLD_SET_CAP_BYTES, MATCH_RANGES_CAP_BYTES, MAX_GRADE, PLAN_FORMAT, PLAN_MAX_BYTES, PLAN_VERSION, RANGE_ALIGN, REPEAT_CAP_BYTES, REPEAT_MAX_RANGES,
    SET_CAP_BYTES, SET_MAX_RANGES,
};
use serde::{Deserialize, Deserializer};
use std::collections::{BTreeMap, HashMap, HashSet};

/// 계획 파일을 받아들이지 못한 사유. 어느 쪽이든 모든 게임의 모든 기능을 하지 않습니다.
#[derive(Debug, PartialEq, Eq)]
pub enum PlanError {
    /// 64 MiB 초과 (형식 문서 2절).
    TooLarge,
    /// JSON 이 아니거나 필수 키 누락·형 불일치.
    Malformed(String),
    /// `format` 이나 `version` 이 이 서비스가 아는 것과 다름.
    Unsupported(String),
}

/// 옛 서비스가 내보낼 때 읽은 `config.json` 의 길이와 수정 시각.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
pub struct ConfigStamp {
    pub length: u64,
    pub mtime_filetime: u64,
}

/// 기능별 허락 (5.3). 한 키를 다른 기능의 허락으로 읽지 않습니다.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
pub struct Allow {
    pub idle_warm: bool,
    pub start_touch: bool,
    pub hold: bool,
    pub trace: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetFile {
    pub path: String,
    /// `FILE_ID_INFO` 의 파일 ID 앞 8 바이트.
    pub file_ref: u64,
    pub length: u64,
    pub mtime_filetime: u64,
    /// 경로가 절대 경로이고 `.`·`..` 구성 요소가 없으며 `allowed_roots` 아래인가. 아니면 건너뜁니다 (열린 뒤의 최종 경로 대조는 `os::mapping`).
    pub in_roots: bool,
    /// 매핑을 유지해도 되는 파일인가. 거짓(스파스 파일·작은 파일·손해 판정 파일·`prior_ranges`)은 게임이 실행 중이 아닐 때 예열과 캐시 점검만 하고, 어떤 경로로도 매핑하지 않습니다.
    pub hold: bool,
    /// 열린 핸들의 ChangeTime (FILETIME): 유휴 전용 파일의 선택 확인 값. 있으면 열 때 대조해 다르면 건너뜁니다 (없으면 ID·길이·수정 시각만 봄).
    pub change_time: Option<u64>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Range {
    pub file: usize,
    pub offset: u64,
    pub length: u64,
    /// 0~7, 7 이 가장 값짐. 처음 매핑을 유지할 때는 높은 쪽부터, 단계 해제는 낮은 쪽부터 합니다.
    pub grade: u8,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SetSource {
    LoadPhases,
    PriorRanges,
}

impl SetSource {
    pub fn label(self) -> &'static str {
        match self {
            Self::LoadPhases => "load_phases",
            Self::PriorRanges => "prior_ranges",
        }
    }
}

/// 게임이 실행 중이 아닐 때의 예열에서만 읽는 파일과 범위 (선택 필드 `idle_only`). 게임이 플레이마다 고쳐 쓰는 파일이 들어 있으므로
/// 캐시 점검·게임 시작 때의 접근·매핑 유지·게임 중 다시 읽기에는 쓰지 않습니다.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct IdleOnly {
    pub files: Vec<SetFile>,
    /// 파일 번호는 위 `files` 기준이고 등급은 쓰지 않아 0 입니다.
    pub ranges: Vec<Range>,
    /// 항목을 버렸거나 꼬리를 잘랐을 때의 사유 (한 줄 로그용).
    pub problem: Option<String>,
}

/// 이전 플레이에서 캐시를 거쳐 되풀이해 읽힌 범위 (선택 필드 `repeat_only`): 게임 중 캐시 유지가 서비스가 예열했는지와 무관하게 가장 먼저 지킵니다.
/// 파일 표는 기존 범위 목록과 따로 두며, 같은 파일이 양쪽에 있어도 됩니다 (겹침은 파일 ID 로 가림).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RepeatOnly {
    pub files: Vec<SetFile>,
    pub ranges: Vec<Range>,
    /// 항목을 버렸을 때의 사유 (한 줄 로그용).
    pub problem: Option<String>,
    /// `SetData::with_repeat` 로 파일 표를 기존 범위 목록 뒤에 이은 복사본인가: 그러면 `ranges` 의 파일 번호가 이은 표 기준입니다.
    pub merged: bool,
}

/// 검증을 통과한 첫 로딩 범위 목록. `ranges` 는 물리 위치 순서 그대로입니다.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetData {
    pub source: SetSource,
    pub built_at_filetime: u64,
    pub plays: u64,
    pub cap_bytes: u64,
    pub bytes: u64,
    pub files: Vec<SetFile>,
    pub ranges: Vec<Range>,
    /// 경기 중 로딩 구간 전용 선택 필드. 잘못된 필드는 첫 로딩 범위 목록을 유지한 채 비웁니다.
    pub match_ranges: Vec<Range>,
    /// 잘못된 `match_ranges` 한 줄 로그에 쓸 사유.
    pub match_ranges_problem: Option<String>,
    /// 게임이 실행 중이 아닐 때만 예열하는 선택 항목. 없거나 잘못되면 비어 있고 그 밖의 범위 목록은 그대로입니다.
    pub idle: IdleOnly,
    /// 이전 플레이에서 되풀이해 읽힌 범위. 없거나 잘못되면 비어 있고 그 밖의 범위 목록은 그대로입니다.
    pub repeat: RepeatOnly,
    /// 내용이 바뀌었는지 가리는 지문 (`generation` 이 바뀐 뒤 범위 목록이 같은지 볼 때 씀).
    pub fingerprint: u64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Game {
    pub name: String,
    /// 아래 이름 목록은 모두 소문자.
    pub exe_names: Vec<String>,
    pub launcher_names: Vec<String>,
    pub update_process_names: Vec<String>,
    pub origin_root: String,
    /// 원래 표기 그대로의 허용 폴더 (변경 알림을 걸 때 씀). 대조용 정규형은 `set` 의 `in_roots` 에 이미 반영됨.
    pub allowed_roots: Vec<String>,
    pub volume: String,
    pub disk_numbers: Vec<u32>,
    pub last_play_end_filetime: Option<u64>,
    pub allow: Allow,
    pub allow_reasons: BTreeMap<String, String>,
    pub set: Option<SetData>,
    /// 범위 목록이 있었는데 검증에서 버려졌다면 그 사유 (그 게임은 아무것도 하지 않음).
    pub set_problem: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Plan {
    pub generation: u64,
    pub service_version: String,
    pub stamped_at_filetime: u64,
    pub built_at_filetime: u64,
    pub config_stamp: ConfigStamp,
    /// 매핑 유지의 가용 메모리 하한 (MiB, 헤더의 `limits.hold_floor_mib`).
    pub hold_floor_mib: u64,
    pub games: Vec<Game>,
}

impl Plan {
    /// 실제로 지키는 가용 메모리 하한(MiB): 계획 파일의 하한과 `AVAILABLE_FLOOR_MIB` 가운데 큰 값.
    pub fn available_floor_mib(&self) -> u64 {
        self.hold_floor_mib.max(crate::constants::AVAILABLE_FLOOR_MIB)
    }

    pub fn game_index(&self, name: &str) -> Option<usize> {
        self.games.iter().position(|g| g.name == name)
    }
}

impl SetData {
    /// `excluded` 파일을 건너뛰게 한 복사본: 그 파일들의 `in_roots` 를 거짓으로 둡니다 (게임 시작 시 접근·예열·캐시 점검이 모두 `in_roots` 거짓인 파일을 건너뜀).
    pub fn without_files(&self, excluded: &HashSet<usize>) -> SetData {
        let mut copy = self.clone();
        for &i in excluded {
            if let Some(f) = copy.files.get_mut(i) {
                f.in_roots = false;
            }
        }

        copy
    }

    /// 정규화한 경로 목록에 드는 파일의 번호.
    pub fn file_indices(&self, normalized_paths: &HashSet<String>) -> HashSet<usize> {
        if normalized_paths.is_empty() {
            return HashSet::new(); // 제외할 파일이 없으면 범위 목록의 모든 경로를 정규화하지 않음
        }

        self.files.iter().enumerate().filter(|(_, f)| normalized_paths.contains(&normalize_path(&f.path))).map(|(i, _)| i).collect()
    }

    /// 게임이 실행 중이 아닐 때의 예열과 캐시 점검용 중복 없는 합집합. 같은 바이트는 기존 `ranges` 쪽에 귀속합니다.
    pub fn warm_set(&self) -> SetData {
        let mut copy = self.clone();
        copy.ranges = warm_ranges(&self.files, &self.ranges, &self.match_ranges);
        copy.bytes = copy.ranges.iter().map(|r| r.length).sum();
        copy.match_ranges.clear();
        copy.match_ranges_problem = None;
        copy
    }

    /// 게임이 실행 중이 아닐 때의 예열용 범위 목록: `warm_set` 뒤에 게임이 실행 중이 아닐 때만 예열하는 파일과 범위를 붙입니다 (읽는 순서는 첫 로딩 → 경기 중 로딩 구간 → 게임이 실행 중이 아닐 때만 예열하는 범위).
    pub fn lift_set(&self) -> SetData {
        let mut copy = self.warm_set();
        let base = copy.files.len();
        copy.files.extend(self.idle.files.iter().cloned());
        copy.ranges.extend(self.idle.ranges.iter().map(|r| Range { file: base + r.file, ..*r }));
        copy.bytes = copy.ranges.iter().map(|r| r.length).sum();
        copy
    }

    /// 되풀이 읽기 범위의 파일을 기존 파일 표 뒤에 이어 붙인 복사본 (게임 중 캐시 유지 전용: 파일 번호가 기존 범위 목록과 겹치지 않음). 이미 이은 복사본이면 그대로 돌려줍니다.
    pub fn with_repeat(&self) -> SetData {
        let mut copy = self.clone();
        if copy.repeat.merged || copy.repeat.ranges.is_empty() {
            return copy;
        }

        let base = copy.files.len();
        copy.files.extend(self.repeat.files.iter().cloned());
        for range in &mut copy.repeat.ranges {
            range.file += base;
        }
        copy.repeat.merged = true;
        copy
    }

    /// 첫 로딩 범위가 참조하는 파일과 범위만 지문화해, 경기 전용 데이터가 바뀌어도 유지 중인 뷰를 유지합니다.
    pub fn first_load_fingerprint(&self, roots: &[String]) -> u64 {
        let mut file_indexes: Vec<usize> = self.ranges.iter().map(|range| range.file).collect();
        file_indexes.sort_unstable();
        file_indexes.dedup();
        let files = file_indexes.iter().filter_map(|&index| self.files.get(index));
        let ranges = self.ranges.iter().filter_map(|range| file_indexes.binary_search(&range.file).ok().map(|file| Range { file, ..*range }));
        fingerprint_parts(self.built_at_filetime, self.bytes, roots, files, ranges, std::iter::empty())
    }
}

/// `ranges` 우선으로 `match_ranges` 와 겹치는 바이트를 잘라 게임이 실행 중이 아닐 때의 읽기 합집합을 만듭니다.
pub fn warm_ranges(files: &[SetFile], ranges: &[Range], match_ranges: &[Range]) -> Vec<Range> {
    let mut output = ranges.to_vec();
    for candidate in match_ranges {
        let Some(file) = files.get(candidate.file) else { continue };
        let mut pieces = vec![(candidate.offset, candidate.offset.saturating_add(candidate.length))];
        for existing in ranges.iter().filter(|r| files.get(r.file).is_some_and(|f| f.file_ref == file.file_ref)) {
            let covered_start = existing.offset;
            let covered_end = existing.offset.saturating_add(existing.length);
            pieces = pieces
                .into_iter()
                .flat_map(|(start, end)| {
                    if covered_end <= start || covered_start >= end {
                        vec![(start, end)]
                    } else {
                        let mut remaining = Vec::with_capacity(2);
                        if start < covered_start {
                            remaining.push((start, covered_start));
                        }
                        if covered_end < end {
                            remaining.push((covered_end, end));
                        }
                        remaining
                    }
                })
                .collect();
        }
        output.extend(pieces.into_iter().filter_map(|(start, end)| (start < end).then_some(Range { file: candidate.file, offset: start, length: end - start, grade: candidate.grade })));
    }
    output
}

impl Game {
    /// 하루 읽기 예산을 세는 물리 디스크마다의 이름 (`disk 번호`, 번호 순서·중복 없음). 게임이 디스크 여러 개에 걸치면 그 모두에 읽은 양을 더하고, 하나라도 예산이 없으면 읽지 않습니다.
    /// 디스크 번호를 모르면 빈 목록입니다: 볼륨 이름으로 따로 예산을 열면 같은 물리 디스크가 할당량을 두 번 받으므로, 식별하지 못한 게임에는 예산을 주지 않습니다.
    pub fn disk_keys(&self) -> Vec<String> {
        let mut numbers = self.disk_numbers.clone();
        numbers.sort_unstable();
        numbers.dedup();
        numbers.iter().map(|n| format!("disk {n}")).collect()
    }

    /// 이 게임의 범위 목록과 허락이 모두 있어 예열을 할 수 있는가 (`idle_warm` 만 봄).
    pub fn warm_set(&self) -> Option<&SetData> {
        self.set.as_ref().filter(|_| self.allow.idle_warm)
    }

    pub fn is_exe(&self, lower_name: &str) -> bool {
        self.exe_names.iter().any(|n| n == lower_name)
    }

    /// 대조용으로 정규화한 허용 폴더 (절대 경로가 아니거나 `.`·`..` 가 든 폴더는 뺌).
    pub fn normalized_roots(&self) -> Vec<String> {
        normalized_roots(&self.allowed_roots)
    }
}

/// 허용 폴더를 대조용 정규형으로 바꿉니다. 절대 경로가 아니거나 `.`·`..` 구성 요소가 있는 폴더는 믿을 수 없어 뺍니다.
pub fn normalized_roots(roots: &[String]) -> Vec<String> {
    roots.iter().filter(|r| is_clean_absolute(r)).map(|r| normalize_path(r)).collect()
}

// ---- 원본 JSON 꼴 ----

#[derive(Deserialize)]
struct Header {
    format: String,
    version: u64,
}

#[derive(Deserialize)]
struct RawPlan {
    generation: u64,
    service_version: String,
    stamped_at_filetime: u64,
    built_at_filetime: u64,
    config_stamp: ConfigStamp,
    limits: RawLimits,
    games: Vec<RawGame>,
}

#[derive(Deserialize)]
struct RawLimits {
    hold_floor_mib: u64,
}

#[derive(Deserialize)]
struct RawGame {
    name: String,
    exe_names: Vec<String>,
    launcher_names: Vec<String>,
    update_process_names: Vec<String>,
    origin_root: String,
    allowed_roots: Vec<String>,
    volume: String,
    disk_numbers: Vec<u32>,
    #[serde(deserialize_with = "required")]
    last_play_end_filetime: Option<u64>,
    allow: Allow,
    allow_reasons: BTreeMap<String, serde_json::Value>,
    #[serde(deserialize_with = "required")]
    set: Option<RawSet>,
}

#[derive(Deserialize)]
struct RawSet {
    source: SetSource,
    built_at_filetime: u64,
    plays: u64,
    cap_bytes: u64,
    bytes: u64,
    files: Vec<RawFile>,
    /// [파일 번호, 오프셋, 길이, 등급]
    ranges: Vec<[u64; 4]>,
    /// 선택 필드이므로 타입이 틀려도 범위 목록 전체 파싱을 실패시키지 않습니다.
    #[serde(default)]
    match_ranges: Option<serde_json::Value>,
    /// 선택 필드: 타입이 틀려도 범위 목록 전체 파싱을 실패시키지 않습니다.
    #[serde(default)]
    idle_only: Option<serde_json::Value>,
    /// 선택 필드: 타입이 틀려도 범위 목록 전체 파싱을 실패시키지 않습니다.
    #[serde(default)]
    repeat_only: Option<serde_json::Value>,
}

#[derive(Deserialize)]
struct RawRepeatOnly {
    files: Vec<RawIdleFile>,
    /// [파일 번호, 오프셋, 길이, 등급]
    ranges: Vec<[u64; 4]>,
}

#[derive(Deserialize)]
struct RawIdleFile {
    path: String,
    file_ref: String,
    length: u64,
    mtime_filetime: u64,
    /// 선택: 열린 핸들의 ChangeTime (FILETIME).
    #[serde(default)]
    change_time_filetime: Option<u64>,
}

#[derive(Deserialize)]
struct RawIdleOnly {
    files: Vec<RawIdleFile>,
    /// [파일 번호, 오프셋, 길이]
    ranges: Vec<[u64; 3]>,
}

#[derive(Deserialize)]
struct RawFile {
    path: String,
    file_ref: String,
    length: u64,
    mtime_filetime: u64,
    hold: bool,
}

// serde 는 Option 키가 없으면 None 으로 받으므로, 형식 문서의 "필수(null 허용)" 를 지키려고 사용자 정의 읽기를 씀.
fn required<'de, D: Deserializer<'de>, T: Deserialize<'de>>(d: D) -> Result<Option<T>, D::Error> {
    Option::<T>::deserialize(d)
}

/// `allow_reasons` 의 필수 키 (형식 문서 5절: `allow` 와 같은 키). 모르는 키는 더 있어도 됩니다.
const REQUIRED_REASONS: [&str; 4] = ["idle_warm", "start_touch", "hold", "trace"];

/// 파일 내용을 읽어 검증합니다. 범위 목록 하나가 검증에 실패하면 그 게임의 `set` 만 버립니다 (형식 문서 8절).
pub fn parse(bytes: &[u8]) -> Result<Plan, PlanError> {
    if bytes.len() as u64 > PLAN_MAX_BYTES {
        return Err(PlanError::TooLarge);
    }

    let header: Header = serde_json::from_slice(bytes).map_err(|e| PlanError::Malformed(e.to_string()))?;
    if header.format != PLAN_FORMAT || header.version != PLAN_VERSION {
        return Err(PlanError::Unsupported(format!("format={} version={}", header.format, header.version)));
    }

    let raw: RawPlan = serde_json::from_slice(bytes).map_err(|e| PlanError::Malformed(e.to_string()))?;
    if raw.generation == 0 {
        return Err(PlanError::Malformed("generation must be >= 1".into()));
    }

    if !(HOLD_FLOOR_MIN_MIB..=HOLD_FLOOR_MAX_MIB).contains(&raw.limits.hold_floor_mib) {
        return Err(PlanError::Malformed(format!("limits.hold_floor_mib {} is outside {HOLD_FLOOR_MIN_MIB}..={HOLD_FLOOR_MAX_MIB}", raw.limits.hold_floor_mib)));
    }

    for g in &raw.games {
        if let Some(key) = REQUIRED_REASONS.iter().find(|k| !g.allow_reasons.get(**k).is_some_and(|v| v.is_string())) {
            return Err(PlanError::Malformed(format!("game {}: allow_reasons.{key} is missing or not a string", g.name)));
        }
    }

    let games = raw.games.into_iter().map(convert_game).collect();
    Ok(Plan {
        generation: raw.generation,
        service_version: raw.service_version,
        stamped_at_filetime: raw.stamped_at_filetime,
        built_at_filetime: raw.built_at_filetime,
        config_stamp: raw.config_stamp,
        hold_floor_mib: raw.limits.hold_floor_mib,
        games,
    })
}

fn convert_game(raw: RawGame) -> Game {
    let roots = normalized_roots(&raw.allowed_roots);
    let (set, set_problem) = match raw.set {
        None => (None, None),
        Some(s) => match convert_set(s, &roots) {
            Ok(set) => (Some(set), None),
            Err(why) => (None, Some(why)),
        },
    };
    let lower = |v: Vec<String>| v.into_iter().map(|n| n.to_lowercase()).collect();
    Game {
        name: raw.name,
        exe_names: lower(raw.exe_names),
        launcher_names: lower(raw.launcher_names),
        update_process_names: lower(raw.update_process_names),
        origin_root: raw.origin_root,
        allowed_roots: raw.allowed_roots,
        volume: raw.volume,
        disk_numbers: raw.disk_numbers,
        last_play_end_filetime: raw.last_play_end_filetime,
        allow: raw.allow,
        allow_reasons: raw.allow_reasons.into_iter().filter_map(|(k, v)| Some((k, v.as_str()?.to_string()))).collect(),
        set,
        set_problem,
    }
}

fn convert_set(raw: RawSet, roots: &[String]) -> Result<SetData, String> {
    if raw.cap_bytes > SET_CAP_BYTES {
        return Err(format!("cap_bytes {} is over {}", raw.cap_bytes, SET_CAP_BYTES));
    }

    if raw.bytes > raw.cap_bytes {
        return Err(format!("bytes {} is over cap_bytes {}", raw.bytes, raw.cap_bytes));
    }

    if raw.ranges.len() > SET_MAX_RANGES {
        return Err(format!("{} ranges is over the {SET_MAX_RANGES} range limit", raw.ranges.len()));
    }

    let mut files = Vec::with_capacity(raw.files.len());
    for f in raw.files {
        let file_ref = parse_file_ref(&f.file_ref).ok_or_else(|| format!("bad file_ref {}", f.file_ref))?;
        let in_roots = is_clean_absolute(&f.path) && roots.iter().any(|r| is_under(&f.path, r));
        files.push(SetFile { path: f.path, file_ref, length: f.length, mtime_filetime: f.mtime_filetime, in_roots, hold: f.hold, change_time: None });
    }

    // 예열 전용 범위 목록(`prior_ranges`)은 매핑을 유지할 수 있는 파일을 담을 수 없음: 매핑을 유지하지 않으려는 근거가 없는 범위 목록은 버림
    if raw.source == SetSource::PriorRanges && files.iter().any(|f| f.hold) {
        return Err("prior_ranges set has a file with hold true".into());
    }

    let mut ranges = Vec::with_capacity(raw.ranges.len());
    let mut total: u64 = 0;
    let mut hold_total: u64 = 0;
    for [file, offset, length, grade] in raw.ranges {
        let Some(f) = files.get(file as usize) else {
            return Err(format!("range file index {file} is out of the file list"));
        };
        if offset % RANGE_ALIGN != 0 || length == 0 || offset.checked_add(length).map_or(true, |end| end > f.length) {
            return Err(format!("range [{file}, {offset}, {length}] is outside the file (length {})", f.length));
        }

        if grade > u64::from(MAX_GRADE) {
            return Err(format!("range [{file}, {offset}, {length}, {grade}] has a grade over {MAX_GRADE}"));
        }

        total = total.checked_add(length).ok_or("range total overflows")?;
        if f.hold {
            hold_total += length; // 파일 길이 안의 범위라 총합이 넘칠 수 없음 (위에서 `total` 이 넘치면 먼저 거부)
        }

        ranges.push(Range { file: file as usize, offset, length, grade: grade as u8 });
    }

    if hold_total > HOLD_SET_CAP_BYTES {
        return Err(format!("ranges of holdable files total {hold_total}, over {HOLD_SET_CAP_BYTES}"));
    }

    if total != raw.bytes {
        return Err(format!("bytes {} does not match the range total {}", raw.bytes, total));
    }

    if has_overlap(&ranges) {
        return Err("ranges overlap inside a file".into());
    }

    let (match_ranges, match_ranges_problem) = match raw.match_ranges {
        None | Some(serde_json::Value::Null) => (Vec::new(), None),
        Some(value) => match convert_match_ranges(value, &files, &ranges, raw.cap_bytes) {
            Ok(ranges) => (ranges, None),
            Err(why) => (Vec::new(), Some(why)),
        },
    };

    let idle = match raw.idle_only {
        None | Some(serde_json::Value::Null) => IdleOnly::default(),
        Some(value) => {
            let base_bytes = union_bytes(&files, &ranges, &match_ranges).unwrap_or(raw.cap_bytes);
            let base_count = ranges.len() + match_ranges.len();
            convert_idle_only(value, roots, &files, base_bytes, base_count, raw.cap_bytes)
                .unwrap_or_else(|why| IdleOnly { problem: Some(format!("invalid idle_only ignored ({why})")), ..IdleOnly::default() })
        }
    };

    let repeat = match raw.repeat_only {
        None | Some(serde_json::Value::Null) => RepeatOnly::default(),
        Some(value) => convert_repeat_only(value, roots).unwrap_or_else(|why| RepeatOnly { problem: Some(format!("invalid repeat_only ignored ({why})")), ..RepeatOnly::default() }),
    };

    let fingerprint = fingerprint(raw.built_at_filetime, raw.bytes, roots, &files, &ranges, &match_ranges);
    Ok(SetData {
        source: raw.source,
        built_at_filetime: raw.built_at_filetime,
        plays: raw.plays,
        cap_bytes: raw.cap_bytes,
        bytes: raw.bytes,
        files,
        ranges,
        match_ranges,
        match_ranges_problem,
        idle,
        repeat,
        fingerprint,
    })
}

/// 되풀이 읽기 항목을 기존 범위와 같은 검사 (4 KiB 정렬·파일 길이·등급·허용 루트·겹침) 로 읽습니다. 범위 수와 합계가 상한을 넘으면 항목 전체를 버립니다.
fn convert_repeat_only(value: serde_json::Value, roots: &[String]) -> Result<RepeatOnly, String> {
    let raw: RawRepeatOnly = serde_json::from_value(value).map_err(|e| format!("invalid repeat_only item: {e}"))?;
    if raw.ranges.len() > REPEAT_MAX_RANGES {
        return Err(format!("{} ranges is over the {REPEAT_MAX_RANGES} range limit", raw.ranges.len()));
    }
    let mut files = Vec::with_capacity(raw.files.len());
    for f in raw.files {
        let file_ref = parse_file_ref(&f.file_ref).ok_or_else(|| format!("bad file_ref {}", f.file_ref))?;
        let in_roots = is_clean_absolute(&f.path) && roots.iter().any(|r| is_under(&f.path, r));
        if files.iter().any(|other: &SetFile| other.file_ref == file_ref || normalize_path(&other.path) == normalize_path(&f.path)) {
            return Err(format!("repeat_only file {} is listed twice", f.path));
        }
        files.push(SetFile { path: f.path, file_ref, length: f.length, mtime_filetime: f.mtime_filetime, in_roots, hold: false, change_time: f.change_time_filetime });
    }

    let mut ranges = Vec::with_capacity(raw.ranges.len());
    let mut total = 0u64;
    for [file, offset, length, grade] in raw.ranges {
        let Some(entry) = files.get(file as usize) else {
            return Err(format!("repeat_only range file index {file} is out of the file list"));
        };
        if offset % RANGE_ALIGN != 0 || length == 0 || offset.checked_add(length).map_or(true, |end| end > entry.length) {
            return Err(format!("repeat_only range [{file}, {offset}, {length}] is outside the file (length {})", entry.length));
        }
        if grade > u64::from(MAX_GRADE) {
            return Err(format!("repeat_only range [{file}, {offset}, {length}, {grade}] has a grade over {MAX_GRADE}"));
        }
        total = total.checked_add(length).ok_or("repeat_only total overflows")?;
        ranges.push(Range { file: file as usize, offset, length, grade: grade as u8 });
    }

    if total > REPEAT_CAP_BYTES {
        return Err(format!("repeat_only total {total} is over {REPEAT_CAP_BYTES}"));
    }
    if has_overlap(&ranges) {
        return Err("repeat_only ranges overlap inside a file".into());
    }
    Ok(RepeatOnly { files, ranges, problem: None, merged: false })
}

/// 게임이 실행 중이 아닐 때만 예열하는 항목을 기존 범위와 같은 검사(4 KiB 정렬·파일 길이·허용 루트·겹침)로 읽습니다. 기존 범위 목록의 파일과 같은 파일이 있으면 항목 전체를 버립니다.
/// 기존 범위와 합친 크기·범위 수가 범위 목록 전체 상한을 넘으면 넘는 꼬리를 버립니다.
fn convert_idle_only(value: serde_json::Value, roots: &[String], set_files: &[SetFile], base_bytes: u64, base_count: usize, cap_bytes: u64) -> Result<IdleOnly, String> {
    let raw: RawIdleOnly = serde_json::from_value(value).map_err(|e| format!("invalid idle_only item: {e}"))?;
    let mut files = Vec::with_capacity(raw.files.len());
    for f in raw.files {
        let file_ref = parse_file_ref(&f.file_ref).ok_or_else(|| format!("bad file_ref {}", f.file_ref))?;
        let in_roots = is_clean_absolute(&f.path) && roots.iter().any(|r| is_under(&f.path, r));
        let same = |other: &SetFile| other.file_ref == file_ref || normalize_path(&other.path) == normalize_path(&f.path);
        if set_files.iter().any(same) {
            return Err(format!("idle_only file {} is also a set file", f.path));
        }
        if files.iter().any(same) {
            return Err(format!("idle_only file {} is listed twice", f.path));
        }
        files.push(SetFile { path: f.path, file_ref, length: f.length, mtime_filetime: f.mtime_filetime, in_roots, hold: false, change_time: f.change_time_filetime });
    }

    let mut ranges = Vec::with_capacity(raw.ranges.len());
    for [file, offset, length] in raw.ranges {
        let Some(entry) = files.get(file as usize) else {
            return Err(format!("idle_only range file index {file} is out of the file list"));
        };
        if offset % RANGE_ALIGN != 0 || length == 0 || offset.checked_add(length).map_or(true, |end| end > entry.length) {
            return Err(format!("idle_only range [{file}, {offset}, {length}] is outside the file (length {})", entry.length));
        }
        ranges.push(Range { file: file as usize, offset, length, grade: 0 });
    }

    if has_overlap(&ranges) {
        return Err("idle_only ranges overlap inside a file".into());
    }

    // 넘는 꼬리는 버립니다 (범위 하나를 쪼개지 않고, 처음 넘는 범위부터 뒤를 모두).
    let (mut kept_bytes, mut keep) = (base_bytes, 0usize);
    for r in &ranges {
        match kept_bytes.checked_add(r.length) {
            Some(total) if total <= cap_bytes && base_count + keep < SET_MAX_RANGES => kept_bytes = total,
            _ => break,
        }
        keep += 1;
    }

    let problem = (keep < ranges.len()).then(|| format!("idle_only tail dropped: {} of {} ranges kept to stay under the set cap", keep, ranges.len()));
    ranges.truncate(keep);
    Ok(IdleOnly { files, ranges, problem })
}

fn convert_match_ranges(value: serde_json::Value, files: &[SetFile], ranges: &[Range], cap_bytes: u64) -> Result<Vec<Range>, String> {
    let raw_ranges: Vec<[u64; 4]> = serde_json::from_value(value).map_err(|e| format!("invalid match_ranges array: {e}"))?;
    if ranges.len().checked_add(raw_ranges.len()).map_or(true, |n| n > SET_MAX_RANGES) {
        return Err(format!("ranges and match_ranges exceed the {SET_MAX_RANGES} item limit"));
    }

    let mut result = Vec::with_capacity(raw_ranges.len());
    let mut total = 0u64;
    let mut previous = None;
    let mut file_ref_counts = HashMap::new();
    for file in files {
        *file_ref_counts.entry(file.file_ref).or_insert(0usize) += 1;
    }
    for [file, offset, length, grade] in raw_ranges {
        let file_index = usize::try_from(file).map_err(|_| format!("match_ranges file index {file} is out of range"))?;
        let Some(entry) = files.get(file_index) else {
            return Err(format!("match_ranges file index {file} is out of the file list"));
        };
        if file_ref_counts.get(&entry.file_ref).is_some_and(|count| *count > 1) {
            return Err(format!("match_ranges file_ref 0x{:016x} appears at multiple file numbers", entry.file_ref));
        }
        if offset % RANGE_ALIGN != 0 || length == 0 || offset.checked_add(length).map_or(true, |end| end > entry.length) {
            return Err(format!("match_ranges [{file}, {offset}, {length}] is outside the file (length {})", entry.length));
        }
        if grade > u64::from(MAX_GRADE) {
            return Err(format!("match_ranges [{file}, {offset}, {length}, {grade}] has a grade over {MAX_GRADE}"));
        }
        let key = (file_index, offset);
        if previous.is_some_and(|prev| key <= prev) {
            return Err("match_ranges are not sorted by file number and offset".into());
        }
        previous = Some(key);
        total = total.checked_add(length).ok_or("match_ranges total overflows")?;
        if total > MATCH_RANGES_CAP_BYTES {
            return Err(format!("match_ranges total {total} is over {MATCH_RANGES_CAP_BYTES}"));
        }
        result.push(Range { file: file_index, offset, length, grade: grade as u8 });
    }

    if has_overlap(&result) {
        return Err("match_ranges overlap inside a file".into());
    }
    if union_bytes(files, ranges, &result).map_or(true, |total| total > cap_bytes) {
        return Err("ranges and match_ranges union is over cap_bytes".into());
    }
    Ok(result)
}

fn union_bytes(files: &[SetFile], first: &[Range], second: &[Range]) -> Option<u64> {
    let mut by_file_ref: BTreeMap<u64, Vec<(u64, u64)>> = BTreeMap::new();
    for range in first.iter().chain(second) {
        let file_ref = files.get(range.file)?.file_ref;
        by_file_ref.entry(file_ref).or_default().push((range.offset, range.offset.checked_add(range.length)?));
    }
    let mut total = 0u64;
    for spans in by_file_ref.values_mut() {
        spans.sort_unstable();
        let mut current: Option<(u64, u64)> = None;
        for &(start, end) in spans.iter() {
            current = match current {
                None => Some((start, end)),
                Some((lo, hi)) if start <= hi => Some((lo, hi.max(end))),
                Some((lo, hi)) => {
                    total = total.checked_add(hi - lo)?;
                    Some((start, end))
                }
            };
        }
        if let Some((lo, hi)) = current {
            total = total.checked_add(hi - lo)?;
        }
    }
    Some(total)
}

fn has_overlap(ranges: &[Range]) -> bool {
    let mut by_file: BTreeMap<usize, Vec<(u64, u64)>> = BTreeMap::new();
    for r in ranges {
        by_file.entry(r.file).or_default().push((r.offset, r.offset + r.length));
    }

    by_file.values_mut().any(|v| {
        v.sort_unstable();
        v.windows(2).any(|w| w[0].1 > w[1].0)
    })
}

/// `0x` + 16 자리 16진수.
fn parse_file_ref(text: &str) -> Option<u64> {
    let digits = text.strip_prefix("0x")?;
    if digits.len() == 16 {
        u64::from_str_radix(digits, 16).ok()
    } else {
        None
    }
}

/// 허용 폴더도 지문에 넣어, 새 세대에서 허용 폴더만 바뀌어도 범위 목록이 바뀐 것으로 보고 유지 중인 뷰를 해제하게 합니다.
fn fingerprint(built_at: u64, bytes: u64, roots: &[String], files: &[SetFile], ranges: &[Range], match_ranges: &[Range]) -> u64 {
    fingerprint_parts(built_at, bytes, roots, files.iter(), ranges.iter().copied(), match_ranges.iter().copied())
}

fn fingerprint_parts<'a>(built_at: u64, bytes: u64, roots: &[String], files: impl Iterator<Item = &'a SetFile>, ranges: impl Iterator<Item = Range>, match_ranges: impl Iterator<Item = Range>) -> u64 {
    let mut h: u64 = 0xcbf2_9ce4_8422_2325;
    let mut feed = |data: &[u8]| {
        for b in data {
            h ^= u64::from(*b);
            h = h.wrapping_mul(0x0100_0000_01b3);
        }
    };
    feed(&built_at.to_le_bytes());
    feed(&bytes.to_le_bytes());
    for r in roots {
        feed(r.as_bytes());
        feed(&[0]);
    }

    for f in files {
        feed(f.path.as_bytes());
        feed(&[u8::from(f.in_roots), u8::from(f.hold)]);
        feed(&f.file_ref.to_le_bytes());
        feed(&f.length.to_le_bytes());
        feed(&f.mtime_filetime.to_le_bytes());
    }

    for r in ranges {
        feed(&(r.file as u64).to_le_bytes());
        feed(&r.offset.to_le_bytes());
        feed(&r.length.to_le_bytes());
        feed(&[r.grade]);
    }

    for r in match_ranges {
        feed(&(r.file as u64).to_le_bytes());
        feed(&r.offset.to_le_bytes());
        feed(&r.length.to_le_bytes());
        feed(&[r.grade]);
    }

    h
}

/// 소문자, `/` 를 `\` 로, `\\?\` 접두사(`\\?\UNC\` 는 `\\`)와 끝의 `\` 제거 (경로 대조용).
pub fn normalize_path(path: &str) -> String {
    let lower = path.to_lowercase().replace('/', "\\");
    let trimmed = match lower.strip_prefix("\\\\?\\unc\\") {
        Some(rest) => format!("\\\\{rest}"),
        None => lower.strip_prefix("\\\\?\\").unwrap_or(&lower).to_string(),
    };
    trimmed.trim_end_matches('\\').to_string()
}

/// 절대 경로(드라이브나 UNC)이고 `.`·`..` 구성 요소가 없는가. 문자열만 보는 순수 검사입니다.
pub fn is_clean_absolute(path: &str) -> bool {
    let p = path.replace('/', "\\");
    let (body, device_unc) = match p.get(..8) {
        Some(head) if head.eq_ignore_ascii_case("\\\\?\\UNC\\") => (&p[8..], true),
        _ => (p.strip_prefix("\\\\?\\").unwrap_or(&p), false),
    };
    let drive = body.as_bytes().get(..3).is_some_and(|b| b[0].is_ascii_alphabetic() && b[1] == b':' && b[2] == b'\\');
    let unc = device_unc || (body.starts_with("\\\\") && !body.starts_with("\\\\\\"));
    (drive || unc) && !body.split('\\').any(|part| part == "." || part == "..")
}

/// `path` 가 정규화된 `root` 와 같거나 그 아래인가.
pub fn is_under(path: &str, normalized_root: &str) -> bool {
    let p = normalize_path(path);
    !normalized_root.is_empty() && (p == normalized_root || p.strip_prefix(normalized_root).is_some_and(|rest| rest.starts_with('\\')))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{json, Value};

    const EXAMPLE: &str = include_str!("../tests/data/plan_v3_example.json");

    fn example() -> Value {
        serde_json::from_str(EXAMPLE).unwrap()
    }

    fn parse_value(v: &Value) -> Result<Plan, PlanError> {
        parse(v.to_string().as_bytes())
    }

    #[test]
    fn r1_accepts_the_format_document_example() {
        let plan = parse(EXAMPLE.as_bytes()).unwrap();
        assert_eq!(plan.generation, 7);
        assert_eq!(plan.games.len(), 2);
        let cod = &plan.games[0];
        assert_eq!(cod.exe_names, ["cod.exe", "sp26-cod.exe"]);
        let set = cod.set.as_ref().unwrap();
        assert_eq!(set.bytes, 1_114_112);
        assert_eq!(set.source, SetSource::LoadPhases);
        assert_eq!(set.files[0].file_ref, 0x0005_0000_0001_a2b3);
        assert!(set.files[0].in_roots && set.files[0].hold);
        assert_eq!((set.ranges[0].grade, set.ranges[1].grade), (7, 3));
        assert_eq!(plan.hold_floor_mib, 4096);
        assert!(plan.games[1].set.is_none() && plan.games[1].set_problem.is_none());
    }

    #[test]
    fn r1_rejects_other_version_or_format_without_reading_the_rest() {
        let mut v = example();
        v["version"] = json!(1);
        assert!(matches!(parse_value(&v), Err(PlanError::Unsupported(_))));
        let mut v = example();
        v["format"] = json!("other");
        assert!(matches!(parse_value(&v), Err(PlanError::Unsupported(_))));
        // 모르는 판은 나머지 키가 달라도 형식 오류가 아니라 "모르는 판" 으로 본다.
        assert!(matches!(parse(br#"{"format":"astercache-resident-plan","version":9}"#), Err(PlanError::Unsupported(_))));
    }

    #[test]
    fn r1_rejects_malformed_and_missing_required_keys() {
        assert!(matches!(parse(b"not json"), Err(PlanError::Malformed(_))));
        for key in ["generation", "service_version", "stamped_at_filetime", "built_at_filetime", "config_stamp", "limits", "games"] {
            let mut v = example();
            v.as_object_mut().unwrap().remove(key);
            assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))), "missing {key}");
        }

        for key in ["name", "exe_names", "launcher_names", "update_process_names", "origin_root", "allowed_roots", "volume", "disk_numbers", "last_play_end_filetime", "allow", "allow_reasons", "set"]
        {
            let mut v = example();
            v["games"][0].as_object_mut().unwrap().remove(key);
            assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))), "missing game key {key}");
        }

        let mut v = example();
        v["generation"] = json!(0);
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        let mut v = example();
        v["generation"] = json!("7");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
    }

    #[test]
    fn r1_unknown_optional_keys_in_a_version_3_plan_are_ignored() {
        let base = parse_value(&example()).unwrap();
        let mut v = example();
        v["games"][0]["set"]["range_details"] = json!([{"p": 0.5, "tau": 12, "grade": 1, "cache_share": 1.0, "device_ms": 2.5, "game_shares_read": true, "disk_position": 7}]);
        v["games"][0]["set"]["files"][0]["layout_key"] = json!(123);
        v["games"][0]["unknown_option"] = json!("x");
        v["unknown_header_option"] = json!(1);
        let plan = parse_value(&v).unwrap();
        assert_eq!(plan.generation, base.generation);
        let (a, b) = (plan.games[0].set.as_ref().unwrap(), base.games[0].set.as_ref().unwrap());
        assert_eq!((a.ranges.clone(), a.files.len(), a.fingerprint), (b.ranges.clone(), b.files.len(), b.fingerprint), "모르는 키는 범위·파일·지문에 영향을 주지 않음");
    }

    #[test]
    fn r2_requires_a_known_set_source_and_keeps_it_as_metadata() {
        let mut v = example();
        v["games"][0]["set"]["files"][0]["hold"] = json!(false); // `prior_ranges` 는 매핑을 유지할 수 있는 파일을 담지 않음
        let original = parse_value(&v).unwrap();
        v["games"][0]["set"]["source"] = json!("prior_ranges");
        let changed_source = parse_value(&v).unwrap();
        assert_eq!(changed_source.games[0].set.as_ref().unwrap().source, SetSource::PriorRanges);
        assert_eq!(changed_source.games[0].set.as_ref().unwrap().fingerprint, original.games[0].set.as_ref().unwrap().fingerprint);

        let mut v = example();
        v["games"][0]["set"].as_object_mut().unwrap().remove("source");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));

        let mut v = example();
        v["games"][0]["set"]["source"] = json!("future_source");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
    }

    #[test]
    fn r1_the_service_takes_version_3_only() {
        for version in [1, 2, 4] {
            let mut v = example();
            v["version"] = json!(version);
            assert!(matches!(parse_value(&v), Err(PlanError::Unsupported(_))), "version {version}");
        }
    }

    #[test]
    fn r1_the_hold_floor_is_required_and_must_be_1024_to_16384_mib() {
        for floor in [json!(1024), json!(2048), json!(16384)] {
            let mut v = example();
            v["limits"]["hold_floor_mib"] = floor.clone();
            assert_eq!(parse_value(&v).unwrap().hold_floor_mib, floor.as_u64().unwrap());
        }

        for bad in [json!(0), json!(1023), json!(16385), json!(-1), json!("4096"), json!(4096.5)] {
            let mut v = example();
            v["limits"]["hold_floor_mib"] = bad.clone();
            assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))), "{bad}");
        }

        let mut v = example();
        v["limits"].as_object_mut().unwrap().remove("hold_floor_mib");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        let mut v = example();
        v.as_object_mut().unwrap().remove("limits");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
    }

    #[test]
    fn r1_every_file_needs_a_boolean_hold_and_every_range_a_grade_of_0_to_7() {
        let mut v = example();
        v["games"][0]["set"]["files"][0].as_object_mut().unwrap().remove("hold");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        let mut v = example();
        v["games"][0]["set"]["files"][0]["hold"] = json!("true");
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        // 등급이 없는 버전 2 꼴의 범위는 형식 오류
        let mut v = example();
        v["games"][0]["set"]["ranges"] = json!([[0, 0, 1_048_576], [0, 4_194_304, 65_536]]);
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        // 등급이 정수가 아니거나 음수
        for bad in [json!("7"), json!(-1), json!(1.5)] {
            let mut v = example();
            v["games"][0]["set"]["ranges"][0][3] = bad;
            assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        }

        // 0~7 은 받고 8 부터는 그 범위 목록을 버림
        for grade in 0..=7 {
            assert!(set_problem_of(|s| s["ranges"][0][3] = json!(grade)).is_none(), "grade {grade}");
        }
        assert!(set_problem_of(|s| s["ranges"][0][3] = json!(8)).is_some());
        assert!(set_problem_of(|s| s["ranges"][0][3] = json!(255)).is_some());
    }

    #[test]
    fn r1_the_holdable_share_is_capped_at_2560_mib_and_the_whole_set_at_4096_mib() {
        let big: u64 = (2560 << 20) + 65_536;
        let set_with = |hold: bool, cap: u64| {
            set_problem_of(|s| {
                s["cap_bytes"] = json!(cap);
                s["bytes"] = json!(big);
                s["files"][0]["hold"] = json!(hold);
                s["ranges"] = json!([[0, 0, big, 7]]);
            })
        };
        assert!(set_with(true, SET_CAP_BYTES).is_some(), "쥘 수 있는 파일의 범위 합이 2560 MiB 를 넘음");
        assert!(set_with(false, SET_CAP_BYTES).is_none(), "올리기 전용 몫은 4096 MiB 까지");
        assert!(set_problem_of(|s| s["cap_bytes"] = json!(SET_CAP_BYTES + 1)).is_some());
    }

    #[test]
    fn r1_rejects_files_over_64_mib() {
        let big = vec![b' '; (PLAN_MAX_BYTES + 1) as usize];
        assert_eq!(parse(&big), Err(PlanError::TooLarge));
    }

    #[test]
    fn r1_ignores_unknown_keys() {
        let mut v = example();
        v["future_key"] = json!(1);
        v["games"][0]["future_key"] = json!([1, 2]);
        assert!(parse_value(&v).is_ok());
    }

    fn set_problem_of(mutate: impl FnOnce(&mut Value)) -> Option<String> {
        let mut v = example();
        mutate(&mut v["games"][0]["set"]);
        parse_value(&v).unwrap().games[0].set_problem.clone()
    }

    #[test]
    fn r1_drops_a_set_whose_bytes_do_not_match() {
        assert!(set_problem_of(|s| s["bytes"] = json!(1_114_113)).is_some());
        assert!(set_problem_of(|s| s["bytes"] = json!(1_048_576)).is_some());
    }

    #[test]
    fn r1_drops_a_set_over_the_caps() {
        assert!(set_problem_of(|s| s["cap_bytes"] = json!(SET_CAP_BYTES + 1)).is_some());
        assert!(set_problem_of(|s| s["cap_bytes"] = json!(1_000_000)).is_some());
    }

    #[test]
    fn r1_drops_a_set_with_out_of_range_or_unaligned_or_overlapping_ranges() {
        assert!(set_problem_of(|s| s["ranges"] = json!([[0, 0, 1_048_576, 7], [0, 4_194_304, 65_536, 3], [1, 0, 1, 0]])).is_some());
        assert!(set_problem_of(|s| s["ranges"] = json!([[0, 100, 1_114_112, 7]])).is_some());
        assert!(set_problem_of(|s| s["ranges"] = json!([[0, 3_221_225_472_u64, 1_114_112, 7]])).is_some());
        assert!(set_problem_of(|s| s["ranges"] = json!([[0, 0, 1_048_576, 7], [0, 524_288, 65_536, 3]])).is_some());
        assert!(set_problem_of(|s| s["ranges"] = json!([[0, 0, 0, 7]])).is_some());
        assert!(set_problem_of(|s| s["files"][0]["file_ref"] = json!("5")).is_some());
    }

    #[test]
    fn r1_marks_files_outside_allowed_roots() {
        let mut v = example();
        v["games"][0]["set"]["files"][0]["path"] = json!("D:\\Other\\data.pak");
        let plan = parse_value(&v).unwrap();
        assert!(!plan.games[0].set.as_ref().unwrap().files[0].in_roots);
    }

    #[test]
    fn r1_a_relative_or_dotted_file_path_is_rejected_even_under_an_allowed_root() {
        for bad in ["data\\x.pak", "\\Windows\\x.pak", "D:\\Other\\..\\Games\\X\\x.pak", "D:\\Games\\X\\.\\x.pak", "D:data.pak", "D:\\Games\\X\\..\\..\\Windows\\x.pak"] {
            let mut v = example();
            v["games"][0]["allowed_roots"] = json!(["D:\\Games\\X", "D:\\Other", "D:\\"]);
            v["games"][0]["set"]["files"][0]["path"] = json!(bad);
            let plan = parse_value(&v).unwrap();
            assert!(!plan.games[0].set.as_ref().unwrap().files[0].in_roots, "{bad}");
        }

        let mut v = example();
        v["games"][0]["allowed_roots"] = json!(["D:\\Games\\X"]);
        v["games"][0]["set"]["files"][0]["path"] = json!("D:\\Games\\X\\data.pak");
        assert!(parse_value(&v).unwrap().games[0].set.as_ref().unwrap().files[0].in_roots);
    }

    #[test]
    fn r1_a_relative_or_dotted_allowed_root_is_ignored() {
        assert!(normalized_roots(&["games\\x".into(), "D:\\Games\\..\\X".into(), "D:\\Games\\Y".into()]) == ["d:\\games\\y"]);
        assert!(is_clean_absolute("\\\\server\\share\\a\\b.bin") && is_clean_absolute("\\\\?\\D:\\a\\b.bin") && is_clean_absolute("\\\\?\\UNC\\server\\share\\a"));
        assert!(!is_clean_absolute("\\\\?\\D:\\a\\..\\b.bin") && !is_clean_absolute("") && !is_clean_absolute("\\\\\\x"));
        assert_eq!(normalize_path("\\\\?\\UNC\\Server\\Share\\A\\"), "\\\\server\\share\\a");
    }

    #[test]
    fn r1_a_new_generation_with_other_allowed_roots_changes_the_set_fingerprint() {
        let a = parse(EXAMPLE.as_bytes()).unwrap();
        let mut v = example();
        v["games"][0]["allowed_roots"] = json!(["D:\\SteamLibrary\\steamapps\\common\\Call of Duty\\sp26"]);
        let b = parse_value(&v).unwrap();
        assert_ne!(a.games[0].set.as_ref().unwrap().fingerprint, b.games[0].set.as_ref().unwrap().fingerprint);
    }

    #[test]
    fn r1_all_four_allow_reasons_are_required_and_unknown_ones_are_allowed() {
        for key in ["idle_warm", "start_touch", "hold", "trace"] {
            let mut v = example();
            v["games"][0]["allow_reasons"].as_object_mut().unwrap().remove(key);
            assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))), "missing allow_reasons.{key}");
        }

        let mut v = example();
        v["games"][1]["allow_reasons"] = json!({});
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        let mut v = example();
        v["games"][0]["allow_reasons"]["future_feature"] = json!("later");
        assert!(parse_value(&v).is_ok());
        let mut v = example();
        v["games"][0]["allow_reasons"]["hold"] = json!(1);
        assert!(matches!(parse_value(&v), Err(PlanError::Malformed(_))));
        let mut v = example();
        v["games"][0]["allow_reasons"]["future_feature"] = json!(1);
        assert!(parse_value(&v).is_ok(), "필수 네 키 밖의 키는 값의 형과 무관하게 무시");
    }

    #[test]
    fn root_comparison_does_not_match_a_sibling_prefix() {
        let root = normalize_path("D:\\Games\\Call of Duty");
        assert!(is_under("d:/games/call of duty/sp26/x.pak", &root));
        assert!(!is_under("D:\\Games\\Call of Duty2\\x.pak", &root));
        assert!(is_under("\\\\?\\D:\\Games\\Call of Duty\\x", &root));
    }

    #[test]
    fn fingerprint_changes_with_a_files_hold_and_a_ranges_grade() {
        let base = parse(EXAMPLE.as_bytes()).unwrap().games[0].set.as_ref().unwrap().fingerprint;
        let mut v = example();
        v["games"][0]["set"]["files"][0]["hold"] = json!(false);
        assert_ne!(parse_value(&v).unwrap().games[0].set.as_ref().unwrap().fingerprint, base);
        let mut v = example();
        v["games"][0]["set"]["ranges"][1][3] = json!(4);
        assert_ne!(parse_value(&v).unwrap().games[0].set.as_ref().unwrap().fingerprint, base);
    }

    #[test]
    fn r4_an_absent_match_ranges_field_keeps_the_version_three_set_unchanged() {
        let set = parse(EXAMPLE.as_bytes()).unwrap().games[0].set.clone().unwrap();
        assert!(set.match_ranges.is_empty());
        assert!(set.match_ranges_problem.is_none());
        assert_eq!(set.bytes, set.ranges.iter().map(|range| range.length).sum::<u64>());
    }

    #[test]
    fn r4_match_ranges_are_kept_separately_and_warm_union_gives_overlapping_bytes_to_ranges() {
        let mut v = example();
        v["games"][0]["set"]["files"][0]["hold"] = json!(false);
        v["games"][0]["set"]["match_ranges"] = json!([[0, 4096, 1_048_576, 5]]);
        let plan = parse_value(&v).unwrap();
        let set = plan.games[0].set.as_ref().unwrap();
        assert!(set.match_ranges_problem.is_none());
        assert_eq!(set.bytes, 1_114_112, "set.bytes 는 ranges 합만 셉니다");
        assert_eq!(set.match_ranges.len(), 1);

        let warm = set.warm_set();
        assert!(warm.match_ranges.is_empty());
        assert_eq!(warm.bytes, 1_118_208, "ranges 와 match_ranges 합집합만 올립니다");
        assert!(warm.ranges.iter().any(|range| range.file == 0 && range.offset == 1_048_576 && range.length == 4096 && range.grade == 5));
    }

    #[test]
    fn repeat_only_is_optional_validated_like_ranges_and_dropped_alone_when_invalid() {
        let mut v = example();
        assert!(parse_value(&v).unwrap().games[0].set.as_ref().unwrap().repeat.ranges.is_empty(), "필드가 없으면 비어 있음");
        let root = v["games"][0]["allowed_roots"][0].as_str().unwrap().to_string();
        let path = format!("{root}\\repeat.pak");
        v["games"][0]["set"]["repeat_only"] = json!({
            "files": [{"path": path, "file_ref": "0x00000000000000aa", "length": 4_194_304, "mtime_filetime": 5}],
            "ranges": [[0, 4096, 65536, 7], [0, 131072, 65536, 3]],
        });
        let plan = parse_value(&v).unwrap();
        let set = plan.games[0].set.as_ref().unwrap();
        assert!(set.repeat.problem.is_none());
        assert_eq!(set.repeat.ranges.len(), 2);
        assert!(!set.repeat.merged);
        let merged = set.with_repeat();
        let base = set.files.len();
        assert!(merged.repeat.merged && merged.files.len() == base + 1);
        assert!(merged.repeat.ranges.iter().all(|range| range.file == base), "파일 번호가 이은 표 기준으로 바뀜");
        assert_eq!(merged.with_repeat().files.len(), base + 1, "두 번 이어도 한 번만");
        assert_eq!(merged.fingerprint, set.fingerprint, "지문은 바뀌지 않음");

        v["games"][0]["set"]["repeat_only"]["ranges"] = json!([[0, 4096, 65536, 7], [0, 8192, 65536, 3]]);
        let bad = parse_value(&v).unwrap();
        let bad_set = bad.games[0].set.as_ref().expect("나머지 범위 목록은 그대로");
        assert!(bad_set.repeat.ranges.is_empty() && bad_set.repeat.problem.as_deref().unwrap().contains("overlap"));
        v["games"][0]["set"]["repeat_only"]["ranges"] = json!([[0, 4096, 4_194_304, 7]]);
        assert!(parse_value(&v).unwrap().games[0].set.as_ref().unwrap().repeat.problem.as_deref().unwrap().contains("outside the file"));
        v["games"][0]["set"]["repeat_only"] = json!("not an object");
        assert!(parse_value(&v).unwrap().games[0].set.as_ref().unwrap().repeat.problem.is_some());
    }

    #[test]
    fn r4_match_ranges_accept_held_files_and_the_match_only_file_at_the_end() {
        let plan = parse(include_str!("../../../testdata/resident_plan_v3_match_ranges.json").as_bytes()).expect("shared R4 fixture should parse");
        let game = &plan.games[0];
        let set = game.set.as_ref().expect("fixture set should be accepted");
        assert!(set.match_ranges_problem.is_none());
        assert_eq!(set.match_ranges.iter().map(|range| range.file).collect::<Vec<_>>(), [0, 1]);
        assert!(set.files[0].hold);
        assert!(!set.files[1].hold);
        let mut first_load_only = set.clone();
        first_load_only.files.pop();
        first_load_only.match_ranges.clear();
        assert_eq!(set.first_load_fingerprint(&game.normalized_roots()), first_load_only.first_load_fingerprint(&game.normalized_roots()), "경기 전용 파일은 첫 로딩 지문을 바꾸지 않습니다");
    }

    #[test]
    fn r7_warm_ranges_keep_first_load_order_and_append_only_non_overlapping_match_ranges() {
        let files = [
            SetFile { path: String::new(), file_ref: 1, length: 1 << 20, mtime_filetime: 0, in_roots: true, hold: true, change_time: None },
            SetFile { path: String::new(), file_ref: 2, length: 1 << 20, mtime_filetime: 0, in_roots: true, hold: false, change_time: None },
        ];
        let ranges = [Range { file: 1, offset: 0, length: 4096, grade: 2 }, Range { file: 0, offset: 0, length: 4096, grade: 7 }];
        let matches = [Range { file: 0, offset: 0, length: 8192, grade: 5 }, Range { file: 1, offset: 8192, length: 4096, grade: 1 }];
        assert_eq!(warm_ranges(&files, &ranges, &matches), [ranges[0], ranges[1], Range { file: 0, offset: 4096, length: 4096, grade: 5 }, matches[1],]);
    }

    #[test]
    fn r4_a_set_with_empty_ranges_and_only_match_ranges_is_accepted() {
        let mut v = example();
        v["games"][0]["set"]["files"][0]["hold"] = json!(false);
        v["games"][0]["set"]["ranges"] = json!([]);
        v["games"][0]["set"]["bytes"] = json!(0);
        v["games"][0]["set"]["match_ranges"] = json!([[0, 4096, 1_048_576, 5]]);
        let plan = parse_value(&v).unwrap();
        let set = plan.games[0].set.as_ref().expect("a set with only match_ranges is kept");
        assert!(set.match_ranges_problem.is_none());
        assert!(set.ranges.is_empty() && set.bytes == 0);
        assert_eq!(set.match_ranges.len(), 1);
        assert_eq!(set.warm_set().bytes, 1_048_576, "올리기는 match_ranges 만으로도 합집합을 만듭니다");
    }

    #[test]
    fn r4_invalid_match_ranges_drops_only_the_optional_field() {
        for bad in [
            json!({"not": "an array"}),
            json!([[9, 0, 4096, 1]]),
            json!([[0, 1, 4096, 1]]),
            json!([[0, 0, 0, 1]]),
            json!([[0, 3_221_221_376_u64, 8192, 1]]),
            json!([[0, 8_388_608, 4096, 8]]),
            json!([[0, 8192, 8192, 1], [0, 12_288, 4096, 2]]),
            json!([[0, 8192, 4096, 1], [0, 4096, 4096, 2]]),
        ] {
            let mut v = example();
            v["games"][0]["set"]["files"][0]["hold"] = json!(false);
            v["games"][0]["set"]["match_ranges"] = bad;
            let plan = parse_value(&v).unwrap();
            let set = plan.games[0].set.as_ref().expect("the ordinary ranges remain usable");
            assert!(!set.ranges.is_empty());
            assert!(set.match_ranges.is_empty());
            assert!(set.match_ranges_problem.is_some());
        }
    }

    #[test]
    fn r4_match_ranges_reject_repeated_file_refs_across_indices_and_enforce_both_caps() {
        let mut repeated = example();
        repeated["games"][0]["set"]["files"][0]["hold"] = json!(false);
        let duplicate = repeated["games"][0]["set"]["files"][0].clone();
        repeated["games"][0]["set"]["files"].as_array_mut().unwrap().push(duplicate);
        repeated["games"][0]["set"]["match_ranges"] = json!([[0, 8_388_608, 4096, 1]]);
        let plan = parse_value(&repeated).unwrap();
        assert!(plan.games[0].set.as_ref().unwrap().match_ranges_problem.as_deref().unwrap().contains("file_ref"));

        let mut over_bytes = example();
        over_bytes["games"][0]["set"]["files"][0]["hold"] = json!(false);
        over_bytes["games"][0]["set"]["match_ranges"] = json!([[0, 8_388_608, MATCH_RANGES_CAP_BYTES + RANGE_ALIGN, 1]]);
        let plan = parse_value(&over_bytes).unwrap();
        assert!(plan.games[0].set.as_ref().unwrap().match_ranges_problem.as_deref().unwrap().contains("total"));

        let mut over_union = example();
        over_union["games"][0]["set"]["files"][0]["hold"] = json!(false);
        over_union["games"][0]["set"]["cap_bytes"] = json!(1_114_112);
        over_union["games"][0]["set"]["match_ranges"] = json!([[0, 8_388_608, 4096, 1]]);
        let plan = parse_value(&over_union).unwrap();
        assert!(plan.games[0].set.as_ref().unwrap().match_ranges_problem.as_deref().unwrap().contains("union"));
    }

    #[test]
    fn r4_match_ranges_count_together_with_ranges_toward_the_item_limit() {
        let mut v = example();
        v["games"][0]["set"]["files"][0]["hold"] = json!(false);
        v["games"][0]["set"]["ranges"] = json!([[0, 0, 4096, 0]]);
        v["games"][0]["set"]["bytes"] = json!(4096);
        let at_limit = SET_MAX_RANGES - 1;
        v["games"][0]["set"]["match_ranges"] = Value::Array((0..at_limit).map(|i| json!([0, (i as u64 + 200) * 8192, 4096, 0])).collect());
        let plan = parse_value(&v).unwrap();
        assert_eq!(plan.games[0].set.as_ref().unwrap().match_ranges.len(), at_limit);

        let over_limit = SET_MAX_RANGES;
        v["games"][0]["set"]["match_ranges"] = Value::Array((0..over_limit).map(|i| json!([0, (i as u64 + 200) * 8192, 4096, 0])).collect());
        let plan = parse_value(&v).unwrap();
        assert!(plan.games[0].set.as_ref().unwrap().match_ranges_problem.as_deref().unwrap().contains("item limit"));
    }

    #[test]
    fn r4_match_ranges_change_the_set_fingerprint() {
        let mut base = example();
        let base_plan = parse_value(&base).unwrap();
        let roots = base_plan.games[0].normalized_roots();
        let base_fingerprint = base_plan.games[0].set.as_ref().unwrap().fingerprint;
        let first_load_fingerprint = base_plan.games[0].set.as_ref().unwrap().first_load_fingerprint(&roots);
        base["games"][0]["set"]["match_ranges"] = json!([[0, 8_388_608, 4096, 1]]);
        let changed = parse_value(&base).unwrap();
        let changed_set = changed.games[0].set.as_ref().unwrap();
        assert_ne!(changed_set.fingerprint, base_fingerprint);
        assert_eq!(changed_set.first_load_fingerprint(&roots), first_load_fingerprint, "경기 전용 범위만 바뀌면 첫 로딩 쥐기 지문은 유지됩니다");
    }

    #[test]
    fn r6_the_read_budget_is_counted_on_each_physical_disk_and_a_game_without_disk_numbers_gets_none() {
        let mut game = parse(EXAMPLE.as_bytes()).unwrap().games.remove(0);
        game.disk_numbers = vec![2, 1, 2];
        assert_eq!(game.disk_keys(), ["disk 1", "disk 2"]);
        game.disk_numbers = vec![1];
        assert_eq!(game.disk_keys(), ["disk 1"]);
        game.disk_numbers.clear();
        game.volume = "D:".into();
        assert!(game.disk_keys().is_empty(), "디스크 번호를 모르면 볼륨 이름으로 예산을 열지 않음");
    }

    #[test]
    fn r1_a_set_over_16384_ranges_is_dropped_and_exactly_16384_is_kept() {
        let ranges_of = |n: u64| {
            move |s: &mut Value| {
                s["files"][0]["length"] = json!(n * 8192);
                s["bytes"] = json!(n * 4096);
                s["ranges"] = Value::Array((0..n).map(|i| json!([0, i * 8192, 4096, 0])).collect());
            }
        };
        assert!(set_problem_of(ranges_of(SET_MAX_RANGES as u64)).is_none());
        assert!(set_problem_of(ranges_of(SET_MAX_RANGES as u64 + 1)).unwrap().contains("range limit"));
    }

    #[test]
    fn r1_a_prior_ranges_set_with_a_holdable_file_is_dropped() {
        let source = |source: &'static str, hold: bool| {
            set_problem_of(move |s| {
                s["source"] = json!(source);
                s["files"][0]["hold"] = json!(hold);
            })
        };
        assert!(source("prior_ranges", true).unwrap().contains("hold true"));
        assert!(source("prior_ranges", false).is_none());
        assert!(source("load_phases", true).is_none());
    }

    #[test]
    fn r9_a_copy_without_some_files_marks_them_outside_the_roots_and_keeps_the_rest() {
        let set = parse(EXAMPLE.as_bytes()).unwrap().games.remove(0).set.unwrap();
        let path = normalize_path(&set.files[0].path);
        let excluded = set.file_indices(&HashSet::from([path]));
        assert_eq!(excluded, HashSet::from([0]));
        let copy = set.without_files(&excluded);
        assert!(!copy.files[0].in_roots && set.files[0].in_roots);
        assert_eq!(copy.ranges, set.ranges);
        assert!(set.file_indices(&HashSet::from([r"d:\other".to_string()])).is_empty());
    }

    #[test]
    fn fingerprint_changes_with_content() {
        let a = parse(EXAMPLE.as_bytes()).unwrap();
        let mut v = example();
        v["games"][0]["set"]["ranges"][1] = json!([0, 8_388_608, 65_536, 3]);
        let b = parse_value(&v).unwrap();
        assert_ne!(a.games[0].set.as_ref().unwrap().fingerprint, b.games[0].set.as_ref().unwrap().fingerprint);
    }

    const IDLE_DIR: &str = r"D:\SteamLibrary\steamapps\common\Call of Duty\sp26";

    /// 예제 범위 목록에 게임이 실행 중이 아닐 때만 예열하는 항목 하나를 더한 계획 파일 (파일 하나, 길이 1 GiB).
    fn with_idle(ranges: Value) -> Value {
        let mut v = example();
        v["games"][0]["set"]["idle_only"] = json!({
            "files": [{"path": format!(r"{IDLE_DIR}\cache.bin"), "file_ref": "0x0005000000020001", "length": 1_073_741_824u64, "mtime_filetime": 134080000000000001u64, "hold": false}],
            "ranges": ranges
        });
        v
    }

    fn idle_of(v: &Value) -> IdleOnly {
        parse_value(v).unwrap().games.remove(0).set.unwrap().idle
    }

    #[test]
    fn idle_only_an_absent_item_leaves_the_set_exactly_as_before() {
        let before = parse(EXAMPLE.as_bytes()).unwrap().games.remove(0).set.unwrap();
        assert_eq!(before.idle, IdleOnly::default());
        assert_eq!(before.lift_set(), before.warm_set(), "항목이 없으면 올리기 집합이 기존 합집합 그대로");
        // 항목이 있어도 기존 파일·범위·지문·바이트는 그대로 (지문이 같아야 게임 중 다시 읽기가 '범위 목록 바뀜' 으로 멈추지 않음)
        let after = parse_value(&with_idle(json!([[0, 0, 1_048_576]]))).unwrap().games.remove(0).set.unwrap();
        assert_eq!((&after.files, &after.ranges, &after.match_ranges, after.bytes, after.fingerprint), (&before.files, &before.ranges, &before.match_ranges, before.bytes, before.fingerprint));
        assert_eq!(after.idle.ranges.len(), 1);
    }

    #[test]
    fn idle_only_accepts_files_and_ranges_and_keeps_them_out_of_the_probe_and_reread_inputs() {
        let idle = idle_of(&with_idle(json!([[0, 4096, 1_048_576], [0, 8_388_608, 65_536]])));
        assert!(idle.problem.is_none());
        assert_eq!(idle.files.len(), 1);
        assert!(idle.files[0].in_roots && !idle.files[0].hold);
        assert_eq!(idle.ranges, [Range { file: 0, offset: 4096, length: 1_048_576, grade: 0 }, Range { file: 0, offset: 8_388_608, length: 65_536, grade: 0 }]);
        let set = parse_value(&with_idle(json!([[0, 4096, 1_048_576]]))).unwrap().games.remove(0).set.unwrap();
        // 캐시 점검·다시 읽기 후보가 읽는 `warm_set`·`files`·`ranges`·`match_ranges` 에는 게임이 실행 중이 아닐 때만 예열하는 파일이 없음
        assert_eq!(set.warm_set().files.len(), 1);
        assert!(set.warm_set().ranges.iter().all(|r| r.file == 0 && set.warm_set().files[r.file].file_ref == 0x0005_0000_0001_a2b3));
        assert_eq!((set.files.len(), set.match_ranges.len()), (1, 0));
    }

    #[test]
    fn idle_only_files_carry_an_optional_change_time_that_the_set_files_never_have() {
        let mut v = with_idle(json!([[0, 0, 4096]]));
        assert_eq!(idle_of(&v).files[0].change_time, None);
        v["games"][0]["set"]["idle_only"]["files"][0]["change_time_filetime"] = json!(134090208000000123u64);
        let set = parse_value(&v).unwrap().games.remove(0).set.unwrap();
        assert_eq!(set.idle.files[0].change_time, Some(134090208000000123));
        assert!(set.files.iter().all(|f| f.change_time.is_none()), "기존 files 의 모양은 그대로");
    }

    #[test]
    fn idle_only_the_lift_set_includes_the_idle_only_ranges() {
        let plan = parse_value(&with_idle(json!([[0, 0, 1_048_576]]))).unwrap();
        let set = plan.games[0].set.as_ref().unwrap();
        assert_eq!(set.lift_set().bytes, set.warm_set().bytes + 1_048_576);
        assert_eq!(set.bytes, 1_114_112, "set.bytes 의 뜻은 그대로");
    }

    #[test]
    fn idle_only_lift_set_reads_first_load_then_match_then_idle_ranges() {
        let mut v = with_idle(json!([[0, 0, 4096]]));
        v["games"][0]["set"]["match_ranges"] = json!([[0, 8_388_608, 4096, 1]]);
        let set = parse_value(&v).unwrap().games.remove(0).set.unwrap();
        let lift = set.lift_set();
        assert_eq!(lift.files.len(), 2);
        let order: Vec<(u64, u64)> = lift.ranges.iter().map(|r| (lift.files[r.file].file_ref, r.offset)).collect();
        assert_eq!(order, [(0x0005_0000_0001_a2b3, 0), (0x0005_0000_0001_a2b3, 4_194_304), (0x0005_0000_0001_a2b3, 8_388_608), (0x0005_0000_0002_0001, 0)]);
        assert_eq!(lift.bytes, 1_048_576 + 65_536 + 4096 + 4096);
        assert!(!lift.files[1].hold);
    }

    #[test]
    fn idle_only_a_bad_item_is_dropped_whole_with_a_reason_and_the_set_is_kept() {
        for (name, ranges) in [
            ("misaligned", json!([[0, 100, 4096]])),
            ("outside the file", json!([[0, 1_073_741_824u64, 4096]])),
            ("zero length", json!([[0, 0, 0]])),
            ("bad file number", json!([[3, 0, 4096]])),
            ("overlap", json!([[0, 0, 8192], [0, 4096, 4096]])),
        ] {
            let set = parse_value(&with_idle(ranges)).unwrap().games.remove(0).set.expect(name);
            assert!(set.idle.files.is_empty() && set.idle.ranges.is_empty(), "{name}");
            assert!(set.idle.problem.as_deref().is_some_and(|why| why.starts_with("invalid idle_only ignored")), "{name}");
            assert_eq!(set.ranges.len(), 2, "{name}");
        }

        let mut malformed = example();
        malformed["games"][0]["set"]["idle_only"] = json!("nope");
        let set = parse_value(&malformed).unwrap().games.remove(0).set.unwrap();
        assert!(set.idle.problem.is_some() && set.ranges.len() == 2);
    }

    #[test]
    fn idle_only_an_item_with_a_file_already_in_the_set_is_dropped_whole() {
        for (path, file_ref) in
            [(r"D:\SteamLibrary\steamapps\common\Call of Duty\sp26\DATA.PAK", "0x0005000000020001"), (r"D:\SteamLibrary\steamapps\common\Call of Duty\sp26\other.bin", "0x000500000001a2b3")]
        {
            let mut v = with_idle(json!([[0, 0, 4096]]));
            v["games"][0]["set"]["idle_only"]["files"][0]["path"] = json!(path);
            v["games"][0]["set"]["idle_only"]["files"][0]["file_ref"] = json!(file_ref);
            let set = parse_value(&v).unwrap().games.remove(0).set.unwrap();
            assert!(set.idle.ranges.is_empty() && set.idle.problem.as_deref().is_some_and(|why| why.contains("also a set file")), "{path}");
        }
    }

    #[test]
    fn idle_only_ranges_over_the_set_cap_lose_their_tail() {
        let mut v = with_idle(json!([[0, 0, 1_048_576], [0, 2_097_152, 1_048_576], [0, 4_194_304, 1_048_576]]));
        // 기존 합집합 1,114,112 바이트 + 게임이 실행 중이 아닐 때만 예열하는 범위 2 MiB 까지만 들어가는 상한
        v["games"][0]["set"]["cap_bytes"] = json!(1_114_112 + 2 * 1_048_576);
        let idle = idle_of(&v);
        assert_eq!(idle.ranges.iter().map(|r| r.offset).collect::<Vec<_>>(), [0, 2_097_152]);
        assert!(idle.problem.as_deref().is_some_and(|why| why.contains("tail dropped")));
        assert_eq!(idle.files.len(), 1);
    }
}
