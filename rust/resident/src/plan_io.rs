//! 지시 파일과 `config.json` 읽기 (파일 입출력만, 해석은 `plan`). 지시 파일은 모든 공유 모드로 열어 한 번에 읽고 바로 닫아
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
    Ok(Arc<Plan>),
}

/// 길이·수정 시각이 같으면 다시 읽지 않는 지시 파일 읽기 (형식 문서 8절).
pub struct PlanFile {
    path: PathBuf,
    cached: Option<(Stamp, Result<Arc<Plan>, String>)>,
}

impl PlanFile {
    pub fn new(data_dir: &Path) -> Self {
        Self { path: data_dir.join("resident_plan.json"), cached: None }
    }

    pub fn read(&mut self) -> PlanRead {
        let Ok(meta) = std::fs::metadata(&self.path) else {
            self.cached = None;
            return PlanRead::Missing;
        };

        let stamp = (meta.len(), meta.modified().map_or(0, filetime_from_system_time));
        if let Some((seen, result)) = &self.cached {
            if *seen == stamp {
                return to_read(result);
            }
        }

        let result = self.load();
        self.cached = Some((stamp, result.clone()));
        to_read(&result)
    }

    /// 마지막으로 읽은 뒤 길이·수정 시각이 바뀌었는가 (가벼운 메타데이터 조회만). 걸음 도중 지시 파일의 변경을 알아채는 데 씀.
    pub fn changed_since_read(&self) -> bool {
        let now = std::fs::metadata(&self.path).ok().map(|m| (m.len(), m.modified().map_or(0, filetime_from_system_time)));
        now != self.cached.as_ref().map(|(stamp, _)| *stamp)
    }

    /// 길이·수정 시각이 바뀐 파일을 다시 읽어, `plan` 과 세대·설정 표시·게임마다의 집합(있는지와 지문, 버려진 까닭)이 같은 새로 찍기인지 봅니다 (옛 서비스가 10분마다 시각만 새로 찍음).
    /// 다시 읽은 것은 캐시에 남으므로 다음 `read` 가 새로 찍힌 시각을 그대로 받습니다. 하나라도 다르거나 읽지 못하면 false.
    pub fn is_restamp_of(&mut self, plan: &Plan) -> bool {
        matches!(self.read(), PlanRead::Ok(p) if p.generation == plan.generation && p.config_stamp == plan.config_stamp && same_sets(&p, plan))
    }

    /// 열린 핸들에서 크기를 보고 읽기 자체도 64 MiB + 1 바이트까지만 합니다 (경로의 크기를 본 뒤 파일이 바뀌어도 상한을 넘겨 읽지 않음).
    fn load(&self) -> Result<Arc<Plan>, String> {
        let file = OpenOptions::new().read(true).share_mode(SHARE_ALL).open(&self.path).map_err(|e| format!("open failed: {e}"))?;
        let length = file.metadata().map_err(|e| format!("read failed: {e}"))?.len();
        let bytes = read_capped(file, length, PLAN_MAX_BYTES).map_err(|e| e.to_string())?;
        parse(&bytes).map(Arc::new).map_err(|e| match e {
            PlanError::TooLarge => "plan file is over 64 MiB".to_string(),
            PlanError::Malformed(m) => format!("malformed: {m}"),
            PlanError::Unsupported(m) => format!("unsupported: {m}"),
        })
    }
}

/// `reader` 에서 `max` 바이트까지만 읽습니다. `length` 가 이미 `max` 를 넘거나 읽다 보니 `max` 를 넘으면 형식 오류 (넘친 1 바이트까지만 읽고 멈춤).
fn read_capped(reader: impl Read, length: u64, max: u64) -> Result<Vec<u8>, std::io::Error> {
    let too_large = || std::io::Error::other("plan file is over 64 MiB");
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

fn same_sets(a: &Plan, b: &Plan) -> bool {
    let key = |g: &crate::plan::Game| (g.name.clone(), g.set.as_ref().map(|s| s.fingerprint), g.set_problem.clone());
    a.games.len() == b.games.len() && a.games.iter().zip(&b.games).all(|(x, y)| key(x) == key(y))
}

fn to_read(result: &Result<Arc<Plan>, String>) -> PlanRead {
    match result {
        Ok(p) => PlanRead::Ok(Arc::clone(p)),
        Err(why) => PlanRead::Invalid(why.clone()),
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
        std::fs::write(dir.join("resident_plan.json"), include_bytes!("../tests/data/plan_v1_example.json")).unwrap();
        assert!(matches!(f.read(), PlanRead::Ok(p) if p.generation == 7));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn r1_a_changed_length_or_time_is_noticed_without_reading_the_file() {
        let dir = temp_dir("changed");
        let path = dir.join("resident_plan.json");
        let mut f = PlanFile::new(&dir);
        assert!(!f.changed_since_read()); // 파일이 없고 읽은 적도 없음
        std::fs::write(&path, include_bytes!("../tests/data/plan_v1_example.json")).unwrap();
        assert!(f.changed_since_read());
        assert!(matches!(f.read(), PlanRead::Ok(_)));
        assert!(!f.changed_since_read());
        let mut longer = include_bytes!("../tests/data/plan_v1_example.json").to_vec();
        longer.push(b'\n');
        std::fs::write(&path, longer).unwrap();
        assert!(f.changed_since_read());
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn an_unchanged_file_is_not_parsed_again() {
        let dir = temp_dir("cache");
        std::fs::write(dir.join("resident_plan.json"), include_bytes!("../tests/data/plan_v1_example.json")).unwrap();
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
