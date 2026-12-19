// SPDX-License-Identifier: GPL-2.0-only
use nekodrop_core::l10n::L;
#[cfg(debug_assertions)]
use nekodrop_core::runtime::CoreRuntime;
use nekodrop_win_shell::clipboard;
use serde_json::{Value, json};
use std::time::Duration;
type Reply = Result<Value, String>;
fn err(e: impl std::fmt::Display) -> String {
    e.to_string()
}
#[rustfmt::skip]
#[path="../../nekodrop-desktop/src/desktop/selftests.rs"]
mod selftests;
pub(crate) mod theme {
    use super::Value;
    use std::sync::OnceLock;
    include!("../../nekodrop-desktop/src/desktop/theme_shared.rs");
}
pub(crate) mod packs {
    use super::*;
    use base64::{Engine, engine::general_purpose::STANDARD};
    use std::{
        collections::{HashMap, HashSet},
        fs,
        io::{Cursor, Read},
        path::Path,
    };
    include!("../../nekodrop-desktop/src/desktop/packs_shared.rs");
    pub(crate) fn allowed(id: &str) -> bool {
        safe_id(id)
    }
    pub(crate) fn read_pack(path: &Path) -> Result<(Vec<u8>, Value), String> {
        let bytes = read_limit(fs::File::open(path).map_err(err)?, PACK)?;
        let t = parse(&bytes)?;
        Ok((bytes, t))
    }
}
pub fn handle(args: &mut Vec<String>) -> Result<bool, Box<dyn std::error::Error>> {
    if selftests::run(args)? {
        return Ok(true);
    }
    match args.first().map(String::as_str) {
        Some("--plugin-op") => std::process::exit(super::live::plugin_cli(args)?),
        Some("--validate-theme") => {
            let p = packs::validate(std::path::Path::new(args.get(1).ok_or("missing path")?))?;
            println!("{} v{}", p["id"], p["schemaVersion"]);
            return Ok(true);
        }
        #[cfg(debug_assertions)]
        Some("--rust-desktop-smoke") => {
            tokio::runtime::Runtime::new()?
                .block_on(selftests::desktop_smoke(args.get(1).ok_or("mode")?))?;
            return Ok(true);
        }
        _ => {}
    }
    if let Some(i) = args
        .iter()
        .position(|a| a == "--after")
        .filter(|i| i + 1 < args.len())
    {
        if let Ok(pid) = args[i + 1].parse::<u32>() {
            use windows_sys::Win32::{
                Foundation::CloseHandle,
                System::Threading::{OpenProcess, PROCESS_SYNCHRONIZE, WaitForSingleObject},
            };
            unsafe {
                let handle = OpenProcess(PROCESS_SYNCHRONIZE, 0, pid);
                if !handle.is_null() {
                    WaitForSingleObject(handle, 20_000);
                    CloseHandle(handle);
                }
            }
        }
        args.drain(i..i + 2);
    }

    Ok(false)
}
