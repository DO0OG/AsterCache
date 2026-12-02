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

        let result = self.load(meta.len());
        self.cached = Some((stamp, result.clone()));
        to_read(&result)
    }

    fn load(&self, length: u64) -> Result<Arc<Plan>, String> {
        if length > PLAN_MAX_BYTES {
            return Err("plan file is over 64 MiB".into());
        }

        let mut bytes = Vec::with_capacity(length as usize);
        OpenOptions::new().read(true).share_mode(SHARE_ALL).open(&self.path).and_then(|mut f| f.read_to_end(&mut bytes)).map_err(|e| format!("read failed: {e}"))?;
        parse(&bytes).map(Arc::new).map_err(|e| match e {
            PlanError::TooLarge => "plan file is over 64 MiB".to_string(),
            PlanError::Malformed(m) => format!("malformed: {m}"),
            PlanError::Unsupported(m) => format!("unsupported: {m}"),
        })
    }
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
    fn an_unchanged_file_is_not_parsed_again() {
        let dir = temp_dir("cache");
        std::fs::write(dir.join("resident_plan.json"), include_bytes!("../tests/data/plan_v1_example.json")).unwrap();
        let mut f = PlanFile::new(&dir);
        let (PlanRead::Ok(a), PlanRead::Ok(b)) = (f.read(), f.read()) else { panic!("plan should read") };
        assert!(Arc::ptr_eq(&a, &b));
        std::fs::remove_dir_all(dir).unwrap();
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
