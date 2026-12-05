//! 상주 서비스 실행 파일에 제품 버전 리소스(VS_VERSIONINFO)를 넣습니다. 새 의존성 없이 `.res` 파일을 직접 써서 MSVC 링커에 넘깁니다.
//! 값은 환경 변수 `ASTERCACHE_VERSION` (`버전+커밋`, 예 `1.0.7-dev.24+<커밋>`) 이고, 없으면 `CARGO_PKG_VERSION` 에 `git rev-parse HEAD` 를 붙입니다 (git 이 실패하면 커밋 없이).
//! 환경 변수가 없을 때는 HEAD 파일과 그 ref 파일이 바뀌면 다시 빌드합니다 (묶음 ref 만 바뀐 경우는 제외).
//! `FileVersion` 은 `-`·`+` 앞의 `a.b.c` 에 `.0` 을 붙인 값이고, `ProductVersion` 은 값 그대로입니다 (C# 실행 파일과 같은 꼴).

use std::path::Path;
use std::process::Command;

const NAME: &str = "AsterCache.Resident";

fn main() {
    println!("cargo:rerun-if-env-changed=ASTERCACHE_VERSION");
    // 리소스 파일은 MSVC 링커만 받습니다.
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows") || std::env::var("CARGO_CFG_TARGET_ENV").as_deref() != Ok("msvc") {
        return;
    }

    let product = std::env::var("ASTERCACHE_VERSION").ok().filter(|v| !v.is_empty()).unwrap_or_else(fallback_version);
    let numbers: Vec<u16> = product.split(['-', '+']).next().unwrap_or("").split('.').map(|n| n.parse().unwrap_or_else(|_| panic!("버전 `{product}` 이 a.b.c 로 시작해야 합니다"))).collect();
    assert!(numbers.len() == 3, "버전 `{product}` 이 a.b.c 로 시작해야 합니다");
    let file_version = format!("{}.{}.{}.0", numbers[0], numbers[1], numbers[2]);

    let res = Path::new(&std::env::var("OUT_DIR").expect("OUT_DIR")).join("version.res");
    std::fs::write(&res, resource(&numbers, &file_version, &product)).expect("version.res 를 쓰지 못했습니다");
    println!("cargo:rustc-link-arg-bins={}", res.display());
}

/// 환경 변수가 없을 때의 값: 패키지 버전과 작업 트리의 HEAD 커밋.
fn fallback_version() -> String {
    let version = std::env::var("CARGO_PKG_VERSION").expect("CARGO_PKG_VERSION");
    watch_head();
    let commit = Command::new("git").args(["rev-parse", "HEAD"]).current_dir(std::env::var("CARGO_MANIFEST_DIR").expect("CARGO_MANIFEST_DIR")).output().ok().filter(|o| o.status.success());
    match commit.map(|o| String::from_utf8_lossy(&o.stdout).trim().to_string()) {
        Some(c) if !c.is_empty() => format!("{version}+{c}"),
        _ => version,
    }
}

/// HEAD 파일과 그것이 가리키는 ref 파일이 바뀌면 다시 빌드하게 함 (작업 트리·worktree 모두 `git rev-parse --git-path` 가 알려 주는 경로).
/// 한계: 묶음 ref(`packed-refs`)만 바뀐 경우는 따라가지 않음.
fn watch_head() {
    let dir = std::env::var("CARGO_MANIFEST_DIR").expect("CARGO_MANIFEST_DIR");
    let git_path = |name: &str| {
        let out = Command::new("git").args(["rev-parse", "--git-path", name]).current_dir(&dir).output().ok().filter(|o| o.status.success())?;
        Some(Path::new(&dir).join(String::from_utf8_lossy(&out.stdout).trim()))
    };
    let Some(head) = git_path("HEAD") else { return };
    if let Some(target) = std::fs::read_to_string(&head).ok().and_then(|t| t.trim().strip_prefix("ref: ").map(str::to_string)) {
        if let Some(r) = git_path(&target).filter(|r| r.exists()) {
            println!("cargo:rerun-if-changed={}", r.display());
        }
    }

    if head.exists() {
        println!("cargo:rerun-if-changed={}", head.display());
    }
}

/// `.res` 파일: 빈 항목 하나(형식 표시) 뒤에 RT_VERSION(16) 항목 하나.
fn resource(numbers: &[u16], file_version: &str, product: &str) -> Vec<u8> {
    let fixed = fixed_file_info(numbers);
    let strings: Vec<Vec<u8>> = [("FileDescription", NAME), ("FileVersion", file_version), ("ProductName", NAME), ("ProductVersion", product)]
        .iter()
        .map(|(key, value)| {
            let value = utf16(value);
            node(key, (value.len() / 2) as u16, true, &value, &[])
        })
        .collect();
    let string_table = node("040904B0", 0, true, &[], &strings); // 언어 0x0409, 코드 페이지 1200 (UTF-16)
    let translation = node("Translation", 4, false, &[0x09, 0x04, 0xB0, 0x04], &[]);
    let data = node("VS_VERSION_INFO", fixed.len() as u16, false, &fixed, &[node("StringFileInfo", 0, true, &[], &[string_table]), node("VarFileInfo", 0, true, &[], &[translation])]);

    let mut out = entry_header(0, 0, 0);
    out.extend(entry_header(data.len() as u32, 16, 1));
    out.extend(&data);
    align4(&mut out);
    out
}

/// 리소스 항목 머리 32바이트. 종류·이름은 서수 (`0xFFFF` 뒤에 번호).
fn entry_header(data_size: u32, kind: u16, name: u16) -> Vec<u8> {
    let mut h = Vec::with_capacity(32);
    h.extend(data_size.to_le_bytes());
    h.extend(32u32.to_le_bytes());
    for ordinal in [kind, name] {
        h.extend(0xFFFFu16.to_le_bytes());
        h.extend(ordinal.to_le_bytes());
    }

    h.extend(0u32.to_le_bytes()); // 데이터 버전
    h.extend((if data_size == 0 { 0u16 } else { 0x0030 }).to_le_bytes()); // 메모리 플래그 MOVEABLE | PURE (옮길 수 있고 읽기 전용인 자원)
    h.extend((if data_size == 0 { 0u16 } else { 0x0409 }).to_le_bytes()); // 언어
    h.extend(0u32.to_le_bytes()); // 버전
    h.extend(0u32.to_le_bytes()); // 특성
    h
}

/// VS_FIXEDFILEINFO: 파일·제품 버전은 `a.b.c.0`.
fn fixed_file_info(numbers: &[u16]) -> Vec<u8> {
    let (ms, ls) = ((u32::from(numbers[0]) << 16) | u32::from(numbers[1]), u32::from(numbers[2]) << 16);
    [0xFEEF_04BD, 0x0001_0000, ms, ls, ms, ls, 0x3F, 0, 0x0004_0004, 1, 0, 0, 0].iter().flat_map(|v: &u32| v.to_le_bytes()).collect()
}

/// VS_VERSIONINFO 계열 노드 하나: 길이·값 길이·종류(1 이면 글자)·키·값·자식. 자식과 값은 4바이트 경계에서 시작합니다.
fn node(key: &str, value_len: u16, text: bool, value: &[u8], children: &[Vec<u8>]) -> Vec<u8> {
    let mut v = vec![0, 0];
    v.extend(value_len.to_le_bytes());
    v.extend(u16::from(text).to_le_bytes());
    v.extend(utf16(key));
    align4(&mut v);
    v.extend(value);
    for child in children {
        align4(&mut v);
        v.extend(child);
    }

    let len = v.len() as u16;
    v[..2].copy_from_slice(&len.to_le_bytes());
    v
}

/// 끝에 NUL 이 붙은 UTF-16 바이트열.
fn utf16(s: &str) -> Vec<u8> {
    s.encode_utf16().chain([0]).flat_map(u16::to_le_bytes).collect()
}

fn align4(v: &mut Vec<u8>) {
    while v.len() % 4 != 0 {
        v.push(0);
    }
}
