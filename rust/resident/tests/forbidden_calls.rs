//! R-0: 다른 프로세스를 열거나 바꾸는 호출이 소스에 없는지 단어 경계로 검사합니다.
//! `OpenProcessToken` 은 자기 토큰만 여는 호출이라 단어가 달라 걸리지 않습니다.

use std::path::Path;

const BANNED: &[&str] = &[
    "OpenProcess",
    "SetPriorityClass",
    "SetProcessWorkingSetSize",
    "SetProcessWorkingSetSizeEx",
    "EmptyWorkingSet",
    "SetProcessInformation",
    "SetProcessAffinityMask",
    "TerminateProcess",
    "SuspendThread",
    "ResumeThread",
    "OpenThread",
    "VirtualAllocEx",
    "WriteProcessMemory",
    "CreateRemoteThread",
    "DebugActiveProcess",
    "SetWindowsHookExW",
    "NtSuspendProcess",
    "NtResumeProcess",
    "NtSetInformationProcess",
    // 게임 파일 이동·매핑·이미지 적재 호출: 서비스는 파일 캐시만 채웁니다.
    "FSCTL_MOVE_FILE",
    "FSCTL_MARK_HANDLE",
    "CreateFileMappingW",
    "MapViewOfFile",
    "PrefetchVirtualMemory",
    "LoadLibraryExW",
    // 문서화되지 않은 스레드 정보 호출 (입출력 우선순위는 핸들 힌트만 씀).
    "NtSetInformationThread",
    "NtQueryInformationThread",
];

fn sources(dir: &Path, out: &mut Vec<std::path::PathBuf>) {
    for entry in std::fs::read_dir(dir).unwrap().flatten() {
        let path = entry.path();
        if path.is_dir() {
            sources(&path, out);
        } else if path.extension().is_some_and(|e| e == "rs") {
            out.push(path);
        }
    }
}

fn has_word(text: &str, word: &str) -> bool {
    text.match_indices(word).any(|(at, _)| {
        let before = text[..at].chars().next_back();
        let after = text[at + word.len()..].chars().next();
        !before.is_some_and(|c| c.is_alphanumeric() || c == '_') && !after.is_some_and(|c| c.is_alphanumeric() || c == '_')
    })
}

#[test]
fn r0_no_call_that_opens_or_alters_another_process() {
    let mut files = Vec::new();
    sources(&Path::new(env!("CARGO_MANIFEST_DIR")).join("src"), &mut files);
    assert!(files.len() > 10, "source scan found too few files");
    let mut found = Vec::new();
    for f in files {
        let text = std::fs::read_to_string(&f).unwrap();
        for word in BANNED {
            if has_word(&text, word) {
                found.push(format!("{}: {word}", f.display()));
            }
        }
    }

    assert!(found.is_empty(), "banned calls: {found:?}");
}

#[test]
fn the_word_match_does_not_flag_the_own_token_call() {
    assert!(!has_word("OpenProcessToken(CURRENT_PROCESS)", "OpenProcess"));
    assert!(has_word("unsafe { OpenProcess(0, 0, 1) }", "OpenProcess"));
}
