//! `astercache-resident --data-dir <폴더> [--console]` 와 `measure-refresh --dir <폴더> --minutes <N> [--create-mib <M>]`.
//! 배포 이름은 `AsterCache.Resident.exe` 입니다 (cargo 가 대상 이름의 점을 받지 않아 릴리스 작업 흐름에서 이름을 바꿈).

use astercache_resident::constants::SERVICE_NAME;
use astercache_resident::engine::Engine;
use astercache_resident::measure::{self, MeasureArgs};
use astercache_resident::os::service;
use astercache_resident::stop::StopSignal;
use std::path::PathBuf;
use std::sync::OnceLock;

static DATA_DIR: OnceLock<PathBuf> = OnceLock::new();

fn main() {
    std::process::exit(real_main());
}

fn real_main() -> i32 {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.first().map(String::as_str) == Some("measure-refresh") {
        return measure_refresh(&args[1..]);
    }

    let data_dir = flag(&args, "--data-dir").map(PathBuf::from).unwrap_or_else(default_data_dir);
    let _ = DATA_DIR.set(data_dir);
    if args.iter().any(|a| a == "--console") {
        run_engine(service::console_stop_signal(), true);
        return 0;
    }

    match service::run(|stop| run_engine(stop, false)) {
        Ok(()) => 0,
        Err(code) => {
            eprintln!("{SERVICE_NAME}: could not connect to the service control manager (error {code}); use --console to run it from a terminal");
            1
        }
    }
}

fn run_engine(stop: &StopSignal, echo: bool) {
    let Some(dir) = DATA_DIR.get() else { return };
    match Engine::new(dir.clone(), echo, stop) {
        Ok(mut engine) => engine.run(),
        Err(e) => eprintln!("cannot open the data folder {}: {e}", dir.display()),
    }
}

fn measure_refresh(args: &[String]) -> i32 {
    let (Some(dir), Some(minutes)) = (flag(args, "--dir"), flag(args, "--minutes").and_then(|m| m.parse::<u64>().ok())) else {
        eprintln!("usage: measure-refresh --dir <test folder on the game disk> --minutes <N> [--create-mib <M>]");
        return 2;
    };
    let create_mib = flag(args, "--create-mib").and_then(|m| m.parse().ok());
    match measure::run(&MeasureArgs { dir: PathBuf::from(dir), minutes, create_mib }, service::console_stop_signal()) {
        Ok(()) => 0,
        Err(why) => {
            eprintln!("measure-refresh: {why}");
            1
        }
    }
}

fn flag(args: &[String], name: &str) -> Option<String> {
    args.iter().position(|a| a == name).and_then(|i| args.get(i + 1)).cloned()
}

fn default_data_dir() -> PathBuf {
    PathBuf::from(std::env::var_os("ProgramData").unwrap_or_else(|| "C:\\ProgramData".into())).join("AsterCache")
}
