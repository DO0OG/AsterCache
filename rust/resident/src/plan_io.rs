//! 계획 파일과 `config.json` 읽기 (파일 입출력만, 해석은 `plan`). 계획 파일은 모든 공유 모드로 열어 한 번에 읽고 바로 닫아
//! 옛 서비스의 바꿔 끼우기를 막지 않습니다 (형식 문서 2절). `config.json` 은 내용을 해석하지 않고 길이·수정 시각만 읽습니다.

use crate::constants::PLAN_MAX_BYTES;
use crate::os::clock::filetime_from_system_time;
use crate::plan::{parse, ConfigStamp, Plan, PlanError};
use std::fs::OpenOptions;
use std::io::Read;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::sync::Arc;

const SHARE_ALL: u32 = 7;

/// 길이와 수정 시각.
type Stamp = (u64, u64);

pub enum PlanRead {
    Missing,
    Invalid(String),
    /// 이 서비스가 받지 않는 형식 이름이나 버전 (예: 버전 2): 받을 수 있는 버전이 올 때까지 기다림.
    Unsupported(String),
    Ok(Arc<Plan>),
}

/// 읽지 못한 사유의 종류 (캐시에 같이 둠).
#[derive(Clone)]
enum Failure {
    Invalid(String),
    Unsupported(String),
}

/// 길이·수정 시각이 같으면 다시 읽지 않는 계획 파일 읽기 (형식 문서 8절).
pub struct PlanFile {
    path: PathBuf,
    cached: Option<(Stamp, Result<Arc<Plan>, Failure>)>,
}

impl PlanFile {
    pub fn new(data_dir: &Path) -> Self {
        Self { path: data_dir.join("resident_plan.json"), cached: None }
    }

    pub fn read(&mut self) -> PlanRead {
        // 형식 상한(64 MiB)까지 읽으므로 `None` 은 나오지 않습니다 (상한을 넘는 파일은 형식 오류로 돌려줌).
        self.read_within(PLAN_MAX_BYTES).unwrap_or(PlanRead::Missing)
    }

    /// `read` 와 같되, 파일이 `max_bytes` 를 넘으면 읽지도 캐시하지도 않고 None 을 돌려줍니다 (`max_bytes` 가 형식 상한보다 작을 때만 나옴).
    /// 게임이 실행된 순간의 게임 시작 시 접근이 시작을 늦추지 않으려고 작은 상한으로 다시 읽을 때 씁니다. 이미 읽어 둔 같은 길이·시각이면 캐시를 그대로 돌려줍니다.
    fn read_within(&mut self, max_bytes: u64) -> Option<PlanRead> {
        let Ok(meta) = std::fs::metadata(&self.path) else {
            self.cached = None;
            return Some(PlanRead::Missing);
        };

        let stamp = (meta.len(), meta.modified().map_or(0, filetime_from_system_time));
        if let Some((seen, result)) = &self.cached {
            if *seen == stamp {
                return Some(to_read(result));
            }
        }

        let result = self.load(max_bytes)?;
        self.cached = Some((stamp, result.clone()));
        Some(to_read(&result))
    }

    /// 마지막으로 읽은 뒤 길이·수정 시각이 바뀌었는가 (가벼운 메타데이터 조회만). 단계 도중 계획 파일의 변경을 알아채는 데 씀.
    pub fn changed_since_read(&self) -> bool {
        let now = std::fs::metadata(&self.path).ok().map(|m| (m.len(), m.modified().map_or(0, filetime_from_system_time)));
        now != self.cached.as_ref().map(|(stamp, _)| *stamp)
    }

    /// 길이·수정 시각이 바뀐 파일을 `max_bytes` 까지만 다시 읽어, 대상 게임 `game` 에 대해 `plan` 과 같은 내용인지 봅니다: 설정 표시·가용 메모리 하한과 그 게임의 모든 항목
    /// (실행 파일 이름, 업데이트 프로세스 목록, 허락, 범위 목록: 지문에 파일별 `hold`·등급·허용 폴더가 듦)이 같으면 세대 번호나 찍은 시각, 다른 게임의 항목이 달라도 같은 내용으로 봅니다
    /// (서비스가 내용이 같은 계획 파일을 세대만 올려 다시 쓰는 일이 있음). 다시 읽은 것은 캐시에 남으므로 다음 `read` 가 새 세대를 그대로 받습니다.
    /// 하나라도 다르거나, 읽지 못하거나, 파일이 `max_bytes` 를 넘으면 false (넘은 파일은 읽지도 캐시하지도 않음).
    pub fn is_restamp_of(&mut self, plan: &Plan, game: &str, max_bytes: u64) -> bool {
        matches!(self.read_within(max_bytes), Some(PlanRead::Ok(p)) if same_plan_for(&p, plan, game))
    }

    /// 마지막으로 읽은(캐시한) 계획이 엔진이 적용한 `plan` 과 대상 게임에서 다른가: 길이·수정 시각이 바뀌었으면 `max_bytes` 까지 다시 읽어 비교하고(읽지 못하거나 상한을 넘으면 다름),
    /// 바뀌지 않았어도 이미 읽어 둔 계획이 적용한 계획과 다르면 다릅니다. 다른 게임을 점검하던 중 읽어 둔 새 계획이 이 게임의 허락·설정 변경을 가리지 않게 하려는 것입니다.
    /// 아직 읽은 적이 없고 파일도 없으면 다르지 않습니다.
    pub fn differs_from(&mut self, plan: &Plan, game: &str, max_bytes: u64) -> bool {
        if self.changed_since_read() {
            return !self.is_restamp_of(plan, game, max_bytes);
        }
        match &self.cached {
            Some((_, Ok(latest))) => !same_plan_for(latest, plan, game),
            _ => false,
        }
    }

    /// 열린 핸들에서 크기를 보고 읽기 자체도 `max_bytes + 1` 바이트까지만 합니다 (경로의 크기를 본 뒤 파일이 바뀌어도 상한을 넘겨 읽지 않음).
    /// 형식 상한보다 작은 `max_bytes` 를 넘는 파일은 None (형식 오류로 보지 않음).
    fn load(&self, max_bytes: u64) -> Option<Result<Arc<Plan>, Failure>> {
        let file = match OpenOptions::new().read(true).share_mode(SHARE_ALL).open(&self.path) {
            Ok(f) => f,
            Err(e) => return Some(Err(Failure::Invalid(format!("open failed: {e}")))),
        };
        let length = match file.metadata() {
            Ok(m) => m.len(),
            Err(e) => return Some(Err(Failure::Invalid(format!("read failed: {e}")))),
        };
        let bytes = match read_capped(file, length, max_bytes) {
            Ok(b) => b,
            Err(e) if e.kind() == std::io::ErrorKind::InvalidData && max_bytes < PLAN_MAX_BYTES => return None,
            Err(e) => return Some(Err(Failure::Invalid(e.to_string()))),
        };
        Some(parse(&bytes).map(Arc::new).map_err(|e| match e {
            PlanError::TooLarge => Failure::Invalid("plan file is over 64 MiB".to_string()),
            PlanError::Malformed(m) => Failure::Invalid(format!("malformed: {m}")),
            PlanError::Unsupported(m) => Failure::Unsupported(format!("unsupported: {m}")),
        }))
    }
}

/// `reader` 에서 `max` 바이트까지만 읽습니다. `length` 가 이미 `max` 를 넘거나 읽다 보니 `max` 를 넘으면 형식 오류 (넘친 1 바이트까지만 읽고 멈춤).
fn read_capped(reader: impl Read, length: u64, max: u64) -> Result<Vec<u8>, std::io::Error> {
    let too_large = || std::io::Error::new(std::io::ErrorKind::InvalidData, "plan file is over 64 MiB");
    if length > max {
        return Err(too_large());
    }

    let mut bytes = Vec::with_capacity(length as usize);
    reader.take(max + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > max {
        return Err(too_large());
    }

    Ok(bytes)
}

/// 대상 게임 `game` 에 대해 같은 내용인가: 설정 표시·가용 메모리 하한이 같고, 두 계획에 모두 있는 그 게임의 항목(범위 목록 지문·허락·실행 파일 이름 등 전부)이 같음. 세대와 찍은 시각은 보지 않습니다.
fn same_plan_for(a: &Plan, b: &Plan, game: &str) -> bool {
    let (Some(x), Some(y)) = (a.game_index(game), b.game_index(game)) else { return false };
    a.config_stamp == b.config_stamp && a.hold_floor_mib == b.hold_floor_mib && a.games[x] == b.games[y]
}

fn to_read(result: &Result<Arc<Plan>, Failure>) -> PlanRead {
    match result {
        Ok(p) => PlanRead::Ok(Arc::clone(p)),
        Err(Failure::Invalid(why)) => PlanRead::Invalid(why.clone()),
        Err(Failure::Unsupported(why)) => PlanRead::Unsupported(why.clone()),
    }
}

/// 지금 `config.json` 의 길이와 수정 시각 (없으면 None).
pub fn config_stamp(data_dir: &Path) -> Option<ConfigStamp> {
    let meta = std::fs::metadata(data_dir.join("config.json")).ok()?;
    Some(ConfigStamp { length: meta.len(), mtime_filetime: filetime_from_system_time(meta.modified().ok()?) })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("astercache_resident_planio_{}_{}", tag, std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn missing_invalid_and_valid_files_are_told_apart() {
        let dir = temp_dir("read");
        let mut f = PlanFile::new(&dir);
        assert!(matches!(f.read(), PlanRead::Missing));
        std::fs::write(dir.join("resident_plan.json"), b"nope").unwrap();
        assert!(matches!(f.read(), PlanRead::Invalid(_)));
        std::fs::write(dir.join("resident_plan.json"), include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        assert!(matches!(f.read(), PlanRead::Ok(p) if p.generation == 7));
        std::fs::remove_dir_all(dir).unwrap();
    }

    /// 예제 계획 파일의 한 값만 바꾼 내용 (바꾼 값의 길이가 달라 수정 시각이 같은 눈금이어도 변경으로 보임).
    /// 예제 계획의 첫 게임.
    const GAME: &str = "Call of Duty";

    fn example_with(from: &str, to: &str) -> Vec<u8> {
        String::from_utf8(include_bytes!("../tests/data/plan_v3_example.json").to_vec()).unwrap().replacen(from, to, 1).into_bytes()
    }

    #[test]
    fn r7_a_restamp_is_recognized_but_a_changed_floor_allow_hold_or_grade_of_the_game_is_not() {
        let dir = temp_dir("restamp");
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        let mut f = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = f.read() else { panic!("plan should read") };
        let cap = crate::constants::PLAN_START_REREAD_MAX_BYTES;
        // 시각만 새로 찍힘 (값은 같고 길이만 다름). 아래 바꿈들은 앞의 것과 길이가 겹치지 않게 둠: 수정 시각이 같은 눈금이어도 변경으로 보이게
        std::fs::write(&path, example_with("134090208000000000", "1340902080000000000")).unwrap();
        assert!(f.is_restamp_of(&plan, GAME, cap));
        assert!(!f.changed_since_read(), "다시 읽은 것이 캐시에 남음");
        for (from, to) in [
            ("\"hold_floor_mib\": 4096", "\"hold_floor_mib\": 204800"),
            ("\"hold\": true}", "\"hold\": false}"),
            ("1048576, 7]", "1048576, 6]"),
            ("\"idle_warm\": true, \"start_touch\"", "\"idle_warm\": false, \"start_touch\""),
        ] {
            let bytes = example_with(from, to);
            assert_ne!(bytes, include_bytes!("../tests/data/plan_v3_example.json"), "{from}");
            std::fs::write(&path, bytes).unwrap();
            assert!(!f.is_restamp_of(&plan, GAME, cap), "{from}");
        }

        std::fs::write(&path, b"nope").unwrap();
        assert!(!f.is_restamp_of(&plan, GAME, cap));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_new_generation_with_the_same_content_for_the_game_is_a_restamp_but_a_change_of_that_games_content_is_not() {
        let dir = temp_dir("generation_only");
        let path = dir.join("resident_plan.json");
        let mut base: serde_json::Value = serde_json::from_slice(include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        let mut f = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = f.read() else { panic!("plan should read") };
        let cap = crate::constants::PLAN_START_REREAD_MAX_BYTES;
        // 세대와 찍은 시각만 바뀜
        base["generation"] = serde_json::json!(7000);
        base["stamped_at_filetime"] = serde_json::json!(134_090_208_000_000_001u64);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        assert!(f.is_restamp_of(&plan, GAME, cap), "세대만 바뀐 같은 내용은 멈추지 않음");
        assert!(!f.changed_since_read() && matches!(f.read(), PlanRead::Ok(p) if p.generation == 7000), "다시 읽은 새 세대가 캐시에 남음");
        // 다른 게임의 항목이 바뀌어도 대상 게임에는 같은 내용이지만, 그 게임에는 아님
        base["generation"] = serde_json::json!(7001);
        base["games"][1]["exe_names"] = serde_json::json!(["valorant.exe", "other.exe"]);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        assert!(f.is_restamp_of(&plan, GAME, cap), "다른 게임의 변경은 대상 게임을 멈추지 않음");
        let other = &plan.games[1].name;
        assert!(!f.is_restamp_of(&plan, other, cap), "바뀐 게임 자신은 멈춤");
        // 대상 게임의 범위 목록·설정 표시가 바뀌면 세대가 같아도 멈춤
        base["games"][0]["set"]["files"][0]["hold"] = serde_json::json!(false);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        assert!(!f.is_restamp_of(&plan, GAME, cap));
        base["config_stamp"]["length"] = serde_json::json!(999_999);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        assert!(!f.is_restamp_of(&plan, "VALORANT", cap), "설정 표시가 바뀌면 어느 게임이든 멈춤");
        assert!(!f.is_restamp_of(&plan, "Unknown", cap), "계획에 없는 게임은 같은 내용으로 보지 않음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_new_plan_read_for_one_game_still_differs_for_the_game_whose_content_it_changed() {
        let dir = temp_dir("differs_cached");
        let path = dir.join("resident_plan.json");
        let mut base: serde_json::Value = serde_json::from_slice(include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        let mut f = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = f.read() else { panic!("plan should read") };
        let cap = crate::constants::PLAN_START_REREAD_MAX_BYTES;
        assert!(!f.differs_from(&plan, GAME, cap), "바뀐 것이 없으면 다르지 않음");
        base["generation"] = serde_json::json!(7000);
        base["games"][1]["allow"]["idle_warm"] = serde_json::json!(true);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        assert!(!f.differs_from(&plan, GAME, cap), "다른 게임의 변경은 이 게임을 멈추지 않음");
        // 위 검사가 새 파일을 이미 캐시에 읽어 두었어도, 바뀐 게임의 검사는 적용된 계획과 달라서 멈춤
        assert!(!f.changed_since_read());
        assert!(f.differs_from(&plan, "VALORANT", cap));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r4_adding_match_ranges_in_the_same_generation_is_not_a_restamp() {
        let dir = temp_dir("match_ranges_restamp");
        let path = dir.join("resident_plan.json");
        let mut base: serde_json::Value = serde_json::from_slice(include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        base["games"][0]["set"]["files"][0]["hold"] = serde_json::json!(false);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        let mut file = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = file.read() else { panic!("plan should read") };

        base["games"][0]["set"]["match_ranges"] = serde_json::json!([[0, 8_388_608, 4096, 1]]);
        std::fs::write(&path, serde_json::to_vec(&base).unwrap()).unwrap();
        assert!(!file.is_restamp_of(&plan, GAME, crate::constants::PLAN_START_REREAD_MAX_BYTES));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r7_a_changed_executable_or_update_process_list_in_the_same_generation_is_not_a_restamp() {
        let dir = temp_dir("restamp_fields");
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        let mut f = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = f.read() else { panic!("plan should read") };
        let cap = crate::constants::PLAN_START_REREAD_MAX_BYTES;
        for (from, to) in [
            ("\"exe_names\": [\"cod.exe\", \"sp26-cod.exe\"]", "\"exe_names\": [\"cod.exe\", \"sp26-cod.exe\", \"x.exe\"]"),
            ("\"update_process_names\": [\"steam.exe\", \"Battle.net.exe\"]", "\"update_process_names\": [\"steam.exe\"]"),
            ("\"launcher_names\": [\"steam.exe\"]", "\"launcher_names\": [\"steam.exe\", \"a.exe\"]"),
            ("\"disk_numbers\": [1]", "\"disk_numbers\": [1, 2]"),
        ] {
            let bytes = example_with(from, to);
            assert_ne!(bytes, include_bytes!("../tests/data/plan_v3_example.json"), "{from}");
            std::fs::write(&path, bytes).unwrap();
            assert!(!f.is_restamp_of(&plan, GAME, cap), "{from}");
        }
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r10_a_plan_of_an_unaccepted_version_is_told_apart_from_a_broken_file() {
        let dir = temp_dir("unsupported");
        let path = dir.join("resident_plan.json");
        let mut f = PlanFile::new(&dir);
        std::fs::write(&path, example_with("\"version\": 3", "\"version\": 2")).unwrap();
        assert!(matches!(f.read(), PlanRead::Unsupported(why) if why.contains("version=2")));
        std::fs::write(&path, br#"{"format":"other","version":3}"#).unwrap();
        assert!(matches!(f.read(), PlanRead::Unsupported(_)));
        std::fs::write(&path, b"nope").unwrap();
        assert!(matches!(f.read(), PlanRead::Invalid(_)));
        std::fs::write(&path, include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        assert!(matches!(f.read(), PlanRead::Ok(_)));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r7_a_file_over_the_reread_cap_is_neither_read_nor_cached_so_the_normal_read_still_works() {
        let dir = temp_dir("rereadcap");
        let path = dir.join("resident_plan.json");
        std::fs::write(&path, include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        let mut f = PlanFile::new(&dir);
        let PlanRead::Ok(plan) = f.read() else { panic!("plan should read") };
        let mut padded = example_with("134090208000000000", "1340902080000000000");
        padded.resize(padded.len() + 5 * 1024 * 1024, b' '); // 같은 내용이지만 4 MiB 를 넘음
        std::fs::write(&path, padded).unwrap();
        assert!(!f.is_restamp_of(&plan, GAME, crate::constants::PLAN_START_REREAD_MAX_BYTES));
        assert!(f.changed_since_read(), "상한을 넘어 읽지 않았으므로 캐시는 그대로");
        assert!(matches!(f.read(), PlanRead::Ok(p) if p.stamped_at_filetime == 1_340_902_080_000_000_000), "형식 상한 안이므로 보통 읽기는 받음");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r1_a_changed_length_or_time_is_noticed_without_reading_the_file() {
        let dir = temp_dir("changed");
        let path = dir.join("resident_plan.json");
        let mut f = PlanFile::new(&dir);
        assert!(!f.changed_since_read()); // 파일이 없고 읽은 적도 없음
        std::fs::write(&path, include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        assert!(f.changed_since_read());
        assert!(matches!(f.read(), PlanRead::Ok(_)));
        assert!(!f.changed_since_read());
        let mut longer = include_bytes!("../tests/data/plan_v3_example.json").to_vec();
        longer.push(b'\n');
        std::fs::write(&path, longer).unwrap();
        assert!(f.changed_since_read());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn an_unchanged_file_is_not_parsed_again() {
        let dir = temp_dir("cache");
        std::fs::write(dir.join("resident_plan.json"), include_bytes!("../tests/data/plan_v3_example.json")).unwrap();
        let mut f = PlanFile::new(&dir);
        let (PlanRead::Ok(a), PlanRead::Ok(b)) = (f.read(), f.read()) else { panic!("plan should read") };
        assert!(Arc::ptr_eq(&a, &b));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r1_reading_stops_at_the_cap_plus_one_byte_even_when_the_file_grows_after_the_size_check() {
        // 크기를 본 뒤 파일이 끝없이 커지는 경우: 읽기가 상한 + 1 바이트에서 멈추고 형식 오류가 됨
        let mut endless = std::io::repeat(b' ').take(u64::MAX);
        let err = read_capped(&mut endless, 10, 1000).unwrap_err();
        assert!(err.to_string().contains("64 MiB"));
        assert_eq!(endless.limit(), u64::MAX - 1001);
        // 상한 이하이거나 정확히 상한이면 그대로 받음
        assert_eq!(read_capped(&b"abc"[..], 3, 3).unwrap(), b"abc");
        assert!(read_capped(&b"abcd"[..], 3, 3).is_err());
        assert!(read_capped(&b"abc"[..], 4, 3).is_err()); // 크기부터 넘음: 읽지 않음
    }

    #[test]
    fn the_config_stamp_is_length_and_modified_time() {
        let dir = temp_dir("cfg");
        assert_eq!(config_stamp(&dir), None);
        std::fs::write(dir.join("config.json"), b"12345").unwrap();
        let s = config_stamp(&dir).unwrap();
        assert_eq!(s.length, 5);
        assert!(s.mtime_filetime > 116_444_736_000_000_000);
        std::fs::remove_dir_all(dir).unwrap();
    }
}
