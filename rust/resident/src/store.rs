//! `%ProgramData%\AsterCache\resident\` 아래의 기록 파일 쓰기: `resident.log`(크기 상한과 하나 돌려 쓰기), `state.json`(원자적 교체), `plays.jsonl`, `reread_rounds.jsonl`(게임 중 회차 진단 기록).
//! 이 폴더에 쓰는 쪽은 상주 서비스 하나뿐입니다 (5.7).

use crate::budget::Ledger;
use crate::constants::{LOG_MAX_BYTES, PLAYS_MAX_BYTES, REREAD_ROUNDS_LOG_MAX_BYTES};
use crate::records::PlayRecord;
use crate::timefmt::utc_string;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};

const ROUNDS_FILE: &str = "reread_rounds.jsonl";

pub struct Store {
    dir: PathBuf,
}

impl Store {
    /// `<data_dir>\resident` 를 만들어 엽니다.
    pub fn open(data_dir: &Path) -> io::Result<Store> {
        let dir = data_dir.join("resident");
        fs::create_dir_all(&dir)?;
        Ok(Store { dir })
    }

    pub fn dir(&self) -> &Path {
        &self.dir
    }

    /// 한 줄 로그. 쓰지 못해도 서비스를 멈추지 않습니다.
    pub fn log(&self, now_filetime: u64, message: &str) {
        let line = format!("{} {}\n", utc_string(now_filetime), message);
        let _ = self.append("resident.log", line.as_bytes(), LOG_MAX_BYTES);
    }

    pub fn append_play(&self, record: &PlayRecord) {
        let mut line = record.to_line();
        line.push('\n');
        let _ = self.append("plays.jsonl", line.as_bytes(), PLAYS_MAX_BYTES);
    }

    /// 게임 중 회차 진단 기록 한 줄. 파일이 상한에 닿았으면 더 쓰지 않습니다 (다음 플레이를 시작할 때 비움).
    pub fn append_round_line(&self, line: &str) {
        let path = self.dir.join(ROUNDS_FILE);
        if fs::metadata(&path).is_ok_and(|m| m.len() >= REREAD_ROUNDS_LOG_MAX_BYTES) {
            return;
        }
        let _ = OpenOptions::new().create(true).append(true).open(path).and_then(|mut file| file.write_all(format!("{line}\n").as_bytes()));
    }

    /// 플레이를 시작할 때 회차 진단 기록이 상한에 닿았으면 비우고 새로 씁니다.
    pub fn reset_round_log(&self) {
        let path = self.dir.join(ROUNDS_FILE);
        if fs::metadata(&path).is_ok_and(|m| m.len() >= REREAD_ROUNDS_LOG_MAX_BYTES) {
            let _ = File::create(path);
        }
    }

    fn append(&self, name: &str, bytes: &[u8], max: u64) -> io::Result<()> {
        let path = self.dir.join(name);
        if fs::metadata(&path).is_ok_and(|m| m.len() + bytes.len() as u64 > max) {
            let old = self.dir.join(format!("{name}.1"));
            let _ = fs::remove_file(&old);
            fs::rename(&path, &old)?; // 하나만 돌려 씀: 가장 오래된 것부터 사라짐
        }

        OpenOptions::new().create(true).append(true).open(path)?.write_all(bytes)
    }

    /// `state.json` 을 읽습니다. 없거나 깨졌으면 빈 값 (하루 예산이 다시 시작될 뿐).
    pub fn load_ledger(&self) -> Ledger {
        fs::read(self.dir.join("state.json")).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or_default()
    }

    /// 임시 파일에 끝까지 쓰고 디스크에 내린 뒤 바꿔 끼웁니다 (중간에 끊겨도 옛 파일이 남음).
    pub fn save_ledger(&self, ledger: &Ledger) -> io::Result<()> {
        let tmp = self.dir.join("state.json.tmp");
        let mut f = File::create(&tmp)?;
        f.write_all(&serde_json::to_vec_pretty(ledger).map_err(io::Error::other)?)?;
        f.sync_all()?;
        drop(f);
        fs::rename(&tmp, self.dir.join("state.json"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("astercache_resident_test_{}_{}", tag, std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn state_file_round_trips_and_leaves_no_temporary_file() {
        let dir = temp_dir("state");
        let store = Store::open(&dir).unwrap();
        assert_eq!(store.load_ledger(), Ledger::default());
        let mut l = Ledger::default();
        l.roll_day(5);
        l.add_read("g", 1234, crate::budget::ReadKind::Background);
        store.save_ledger(&l).unwrap();
        store.save_ledger(&l).unwrap(); // 이미 있는 파일을 바꿔 끼움
        assert_eq!(store.load_ledger(), l);
        assert!(!store.dir().join("state.json.tmp").exists());
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn a_broken_state_file_reads_as_empty() {
        let dir = temp_dir("broken");
        let store = Store::open(&dir).unwrap();
        fs::write(store.dir().join("state.json"), b"{not json").unwrap();
        assert_eq!(store.load_ledger(), Ledger::default());
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_log_keeps_one_rotated_copy_under_the_size_cap() {
        let dir = temp_dir("log");
        let store = Store::open(&dir).unwrap();
        let big = vec![b'x'; 1 << 20];
        for _ in 0..12 {
            store.append("resident.log", &big, LOG_MAX_BYTES).unwrap();
        }

        let size = |n: &str| fs::metadata(store.dir().join(n)).map(|m| m.len()).unwrap_or(0);
        assert!(size("resident.log") <= LOG_MAX_BYTES && size("resident.log.1") <= LOG_MAX_BYTES);
        assert!(size("resident.log.1") > 0);
        assert!(!store.dir().join("resident.log.2").exists());
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn plays_are_one_json_object_per_line() {
        let dir = temp_dir("plays");
        let store = Store::open(&dir).unwrap();
        store.append_play(&PlayRecord { game: "a".into(), ..PlayRecord::default() });
        store.append_play(&PlayRecord { game: "b".into(), ..PlayRecord::default() });
        let text = fs::read_to_string(store.dir().join("plays.jsonl")).unwrap();
        let games: Vec<String> = text.lines().map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap()["game"].as_str().unwrap().to_string()).collect();
        assert_eq!(games, ["a", "b"]);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn log_lines_start_with_a_utc_time() {
        let dir = temp_dir("logline");
        let store = Store::open(&dir).unwrap();
        store.log(116_444_736_000_000_000, "hello");
        assert_eq!(fs::read_to_string(store.dir().join("resident.log")).unwrap(), "1970-01-01T00:00:00Z hello\n");
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn the_round_log_stops_at_the_size_cap_and_is_cleared_when_the_next_play_starts() {
        let dir = temp_dir("rounds");
        let store = Store::open(&dir).unwrap();
        store.append_round_line("{\"a\":1}");
        assert_eq!(
            fs::read_to_string(store.dir().join("reread_rounds.jsonl")).unwrap(),
            "{\"a\":1}
"
        );
        store.reset_round_log();
        assert!(fs::metadata(store.dir().join("reread_rounds.jsonl")).unwrap().len() > 0, "상한 아래면 비우지 않음");
        let big = vec![b'x'; REREAD_ROUNDS_LOG_MAX_BYTES as usize];
        fs::write(store.dir().join("reread_rounds.jsonl"), &big).unwrap();
        store.append_round_line("more");
        assert_eq!(fs::metadata(store.dir().join("reread_rounds.jsonl")).unwrap().len(), REREAD_ROUNDS_LOG_MAX_BYTES, "상한에 닿으면 더 쓰지 않음");
        store.reset_round_log();
        assert_eq!(fs::metadata(store.dir().join("reread_rounds.jsonl")).unwrap().len(), 0, "다음 플레이를 시작할 때 비움");
        fs::remove_dir_all(dir).unwrap();
    }
}
