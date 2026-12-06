//! 난수 (`BCryptGenRandom`): 매핑 유지 플레이 배정에만 씁니다.

use windows_sys::Win32::Security::Cryptography::{BCryptGenRandom, BCRYPT_USE_SYSTEM_PREFERRED_RNG};

/// 난수 한 바이트. 생성에 실패하면 None (그때는 팔을 정하지 않고 유지하지 않음).
pub fn random_byte() -> Option<u8> {
    let mut b = [0u8; 1];
    // SAFETY: 버퍼 길이를 정확히 넘기고, 알고리즘 핸들 없이 시스템 기본 난수기를 씀.
    let status = unsafe { BCryptGenRandom(std::ptr::null_mut(), b.as_mut_ptr(), 1, BCRYPT_USE_SYSTEM_PREFERRED_RNG) };
    (status >= 0).then_some(b[0])
}
