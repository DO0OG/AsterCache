//! `%ProgramData%\AsterCache\resident\` 아래의 기록 파일 쓰기: `resident.log`(크기 상한과 하나 돌려 쓰기), `state.json`(원자적 교체), `plays.jsonl`, `reread_rounds.jsonl`(게임 중 회차 진단 기록).
//! 이 폴더에 쓰는 쪽은 상주 서비스 하나뿐입니다 (5.7).

use crate::budget::Ledger;
use crate::constants::{LOG_MAX_BYTES, PLAYS_MAX_BYTES, REREAD_ROUNDS_LOG_MAX_BYTES};
use crate::records::PlayRecord;
use crate::timefmt::utc_string;
use std::collections::VecDeque;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::Mutex;

const ROUNDS_FILE: &str = "reread_rounds.jsonl";

/// 메모리에 모아 둘 진단 기록의 최대 줄 수.
const ROUNDS_BUFFER_LINES: usize = 256;

/// 진단 기록 버퍼: 아직 쓰지 않은 줄, 넘쳐서 버린 줄 수, 파일을 비우라는 요청, 쓰기 실패 횟수.
#[derive(Default)]
struct RoundBuffer {
    lines: VecDeque<String>,
    dropped: u64,
    reset_requested: bool,
    write_failures: u64,
}

pub struct Store {
    dir: PathBuf,
    rounds: Mutex<RoundBuffer>,
}

/// 파일의 마지막 바이트가 개행인가 (읽지 못하면 개행으로 봄).
fn ends_with_newline(path: &Path) -> bool {
    let Ok(mut file) = File::open(path) else { return true };
    let mut last = [b'\n'];
    file.seek(SeekFrom::End(-1)).and_then(|_| file.read_exact(&mut last)).map_or(true, |_| last[0] == b'\n')
}

impl Store {
    /// `<data_dir>\resident` 를 만들어 엽니다.
    pub fn open(data_dir: &Path) -> io::Result<Store> {
        let dir = data_dir.join("resident");
        fs::create_dir_all(&dir)?;
        Ok(Store { dir, rounds: Mutex::default() })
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

    /// 게임 중 회차 진단 기록 한 줄을 메모리에 모읍니다 (최대 `ROUNDS_BUFFER_LINES` 줄, 넘으면 가장 오래된 줄을 버리고 버린 수를 셈). 파일에는 `flush_round_log` 가 쓸 때 한꺼번에 씁니다.
    pub fn queue_round_line(&self, line: String) {
        let Ok(mut rounds) = self.rounds.lock() else { return };
        if rounds.lines.len() >= ROUNDS_BUFFER_LINES {
            rounds.lines.pop_front();
            rounds.dropped += 1;
        }
        rounds.lines.push_back(line);
    }

    /// 다음 `flush_round_log` 에서 진단 파일이 상한에 닿았으면 비우게 합니다 (플레이를 시작할 때). 파일 작업은 여기서 하지 않습니다.
    pub fn request_round_log_reset(&self) {
        if let Ok(mut rounds) = self.rounds.lock() {
            rounds.reset_requested = true;
        }
    }

    /// 모아 둔 진단 기록을 한 번에 씁니다. 개행을 포함한 크기가 상한(4 MiB)을 넘는 줄은 쓰지 않고, 앞선 쓰기가 중간에 끊겨 파일이 개행으로 끝나지 않으면 새 줄로 시작합니다.
    /// 쓰기 실패는 무시하고 실패 횟수만 셉니다. 쓰는 방식은 `resident.log`·`plays.jsonl` 과 같습니다.
    pub fn flush_round_log(&self) {
        let Ok(mut rounds) = self.rounds.lock() else { return };
        let path = self.dir.join(ROUNDS_FILE);
        let mut size = fs::metadata(&path).map_or(0, |m| m.len());
        if std::mem::take(&mut rounds.reset_requested) && size >= REREAD_ROUNDS_LOG_MAX_BYTES {
            if File::create(&path).is_err() {
                rounds.write_failures += 1;
            }
            size = 0;
        }
        if rounds.lines.is_empty() && rounds.dropped == 0 {
            return;
        }
        let mut text = String::new();
        if rounds.dropped > 0 {
            text.push_str(&format!(
                "{{\"kind\":\"dropped\",\"lines\":{}}}
",
                rounds.dropped
            ));
        }
        for line in rounds.lines.drain(..) {
            text.push_str(&line);
            text.push('\n');
        }
        rounds.dropped = 0;
        // 앞선 쓰기가 중간에 끊겨 파일이 개행으로 끝나지 않으면 새 줄로 시작합니다 (그 한 바이트도 상한에 셈).
        let mut batch = String::new();
        if size > 0 && !ends_with_newline(&path) {
            batch.push('\n');
        }
        for line in text.split_inclusive('\n') {
            if size + (batch.len() + line.len()) as u64 > REREAD_ROUNDS_LOG_MAX_BYTES {
                break;
            }
            batch.push_str(line);
        }
        if batch.trim().is_empty() {
            return;
        }
        if OpenOptions::new().create(true).append(true).open(&path).and_then(|mut file| file.write_all(batch.as_bytes())).is_err() {
            rounds.write_failures += 1;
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
    fn the_round_log_is_written_in_batches_never_past_the_cap_and_cleared_at_the_next_play() {
        let dir = temp_dir("rounds");
        let store = Store::open(&dir).unwrap();
        let path = store.dir().join("reread_rounds.jsonl");
        store.queue_round_line("{\"a\":1}".into());
        assert!(!path.exists(), "모으기만 하고 파일은 건드리지 않음");
        store.flush_round_log();
        assert_eq!(
            fs::read_to_string(&path).unwrap(),
            "{\"a\":1}
"
        );
        // 256 줄을 넘으면 가장 오래된 줄을 버리고 버린 수를 한 줄로 남김
        for index in 0..258 {
            store.queue_round_line(format!("{{\"i\":{index}}}"));
        }
        store.flush_round_log();
        let text = fs::read_to_string(&path).unwrap();
        assert!(text.contains("{\"kind\":\"dropped\",\"lines\":2}") && !text.contains("{\"i\":0}") && text.contains("{\"i\":257}"));
        // 상한 직전: 개행을 포함해 상한을 넘는 줄은 쓰지 않음
        fs::write(&path, vec![b'x'; REREAD_ROUNDS_LOG_MAX_BYTES as usize - 5]).unwrap();
        store.queue_round_line("abcd".into());
        store.queue_round_line("e".into());
        store.flush_round_log();
        assert!(fs::metadata(&path).unwrap().len() <= REREAD_ROUNDS_LOG_MAX_BYTES);
        // 개행 없이 끊긴 파일 뒤에는 새 줄로 시작함
        fs::write(&path, b"{\"half").unwrap();
        store.queue_round_line("{\"b\":2}".into());
        store.flush_round_log();
        assert_eq!(
            fs::read_to_string(&path).unwrap(),
            "{\"half
{\"b\":2}
"
        );
        // 플레이를 시작할 때 요청한 비우기는 상한에 닿았을 때만, 다음 쓰기 때 함
        store.request_round_log_reset();
        store.flush_round_log();
        assert!(fs::metadata(&path).unwrap().len() > 0);
        fs::write(&path, vec![b'x'; REREAD_ROUNDS_LOG_MAX_BYTES as usize]).unwrap();
        store.request_round_log_reset();
        store.flush_round_log();
        assert_eq!(fs::metadata(&path).unwrap().len(), 0);
        fs::remove_dir_all(dir).unwrap();
    }
}
