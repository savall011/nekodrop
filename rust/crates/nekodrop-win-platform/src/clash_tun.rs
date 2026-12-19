// SPDX-License-Identifier: GPL-2.0-only
//! Clash/mihomo TUN detection and `nekodrop-flclash-link.exe` watcher lifecycle (`ClashTun.cs`).

use nekodrop_core::networking::ClashTun;
use std::path::Path;
use std::process::{Command, Stdio};

/// True when a live `"Meta Tunnel"` (or `"Meta Tunnel #N"`) network adapter is `Up`.
pub fn is_meta_tunnel_present() -> bool {
    ClashTun::present()
}

#[cfg(windows)]
fn is_autorun_registered() -> bool {
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_READ,
    };

    let subkey: Vec<u16> = ClashTun::RUN_KEY.encode_utf16().chain(Some(0)).collect();
    let val_name: Vec<u16> = ClashTun::RUN_NAME.encode_utf16().chain(Some(0)).collect();
    let mut hkey: HKEY = std::ptr::null_mut();
    let rc = unsafe { RegOpenKeyExW(HKEY_CURRENT_USER, subkey.as_ptr(), 0, KEY_READ, &mut hkey) };
    if rc != ERROR_SUCCESS {
        return false;
    }
    let mut data_type = 0u32;
    let mut size = 0u32;
    let qrc = unsafe {
        RegQueryValueExW(
            hkey,
            val_name.as_ptr(),
            std::ptr::null(),
            &mut data_type,
            std::ptr::null_mut(),
            &mut size,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    qrc == ERROR_SUCCESS && size > 0
}

#[cfg(not(windows))]
fn is_autorun_registered() -> bool {
    false
}

/// Starts `nekodrop-flclash-link.exe` inside `app_dir` (`--enable` if not yet registered in HKCU Run).
pub fn start_watcher(app_dir: &Path) -> bool {
    let watcher = ClashTun::watcher_path(app_dir);
    if !watcher.is_file() {
        return false;
    }
    let registered = is_autorun_registered();
    let mut cmd = Command::new(&watcher);
    if !registered {
        cmd.arg("--enable");
    }
    cmd.stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        cmd.creation_flags(CREATE_NO_WINDOW);
    }
    cmd.spawn().is_ok()
}

/// Stops and disables `nekodrop-flclash-link.exe` (`--disable`, matching `SettingsWindow.Store.cs`).
pub fn stop_watcher(app_dir: &Path) -> bool {
    let watcher = ClashTun::watcher_path(app_dir);
    if !watcher.is_file() {
        return false;
    }
    let mut cmd = Command::new(&watcher);
    cmd.arg("--disable")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        cmd.creation_flags(CREATE_NO_WINDOW);
    }
    match cmd.status() {
        Ok(st) => st.success(),
        Err(_) => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn start_and_stop_return_false_when_binary_absent() {
        let dir = tempfile::tempdir().unwrap();
        assert!(!start_watcher(dir.path()));
        assert!(!stop_watcher(dir.path()));
    }
}
