#!/usr/bin/env python3
"""Prepare an isolated Apple ID Plus helper; never replaces the installed appleid.exe.

Usage: python scripts/prepare-appleid-plus.py third_party/WirDrop <new-output-dir>
The input must be the pristine WirDrop revision pinned by fetch-deps.ps1.
"""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys


def replace_once(text, old, new):
    if text.count(old) != 1:
        raise ValueError(f"upstream patch anchor changed: {old[:70]!r}")
    return text.replace(old, new, 1)


def prepare(source, destination):
    root = Path(__file__).resolve().parent.parent
    source = source.resolve()
    destination = destination.resolve()
    if destination.exists():
        raise ValueError("output directory already exists; choose a new directory")
    crate = destination / "crates" / "appleid"
    certificate = Path("vendor/owly-airdrop/src/proto/apple_root_ca.der")
    if not (source / certificate).is_file():
        raise ValueError("pinned source is missing the bundled Apple root certificate")
    shutil.copytree(source / "crates" / "appleid", crate)
    anisette = destination / "crates" / "appleid-anisette"
    shutil.copytree(source / "crates" / "appleid-anisette", anisette)
    anisette_manifest = anisette / "Cargo.toml"
    anisette_manifest.write_text(
        anisette_manifest.read_text(encoding="utf-8")
        + "\n# Build independently of WirDrop's other crates.\n[workspace]\n",
        encoding="utf-8",
    )
    (destination / certificate).parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source / certificate, destination / certificate)
    # Apply the same production fixes to the isolated copy, not to third_party.
    subprocess.run([sys.executable, str(root / "scripts" / "patch-appleid.py"), str(destination)], check=True)
    path = crate / "src" / "gsa.rs"
    text = path.read_text(encoding="utf-8")
    start = "    match next {\n        Next::Nothing => return Ok(session),"
    if text.count(start) != 1:
        raise ValueError("sign-in second-factor anchor changed")
    first = text.index(start)
    end_marker = "    // 코드가 확인된 상태로 한 번 더."
    last = text.index(end_marker, first)
    text = text[:first] + '''    let mut fido_verified = false;
    match next {
        Next::Nothing => return Ok(session),
        next => {
            let headers = code_headers(&session, anisette)?;
            match nekodrop_appleid_fido::fetch_web_challenge(
                &headers,
                crate::http::APPLE_ROOT_CA,
                crate::status,
            )
            .await
            {
                Ok(challenge) => {
                    let assertion = crate::webview_fido::run_webview_ceremony(challenge.clone())
                        .map_err(|e| format!("Apple ID Plus second factor failed: {e}"))?;
                    nekodrop_appleid_fido::submit_web_assertion(
                        &headers,
                        crate::http::APPLE_ROOT_CA,
                        &challenge,
                        &assertion,
                        crate::status,
                    )
                    .await
                    .map_err(|e| format!("Apple ID Plus second factor failed: {e:?}"))?;
                    fido_verified = true;
                }
                Err(e) if nekodrop_appleid_fido::is_no_security_key(&e) => {
                    // Non-FIDO account: keep the standard appleid verification flow.
                    match next {
                        Next::DeviceCode => {
                            let sent = push_code(&session, anisette).await;
                            validate_code(&session, anisette, &code(sent)).await?;
                        }
                        Next::TextCode => {
                            match text_code(&session, anisette).await {
                                Ok(phone) => verify_text_code(&session, anisette, phone, &code(true)).await?,
                                Err(e) => {
                                    say!("{e}; asking the account's devices for a code instead");
                                    let sent = push_code(&session, anisette).await;
                                    validate_code(&session, anisette, &code(sent)).await?;
                                }
                            }
                        }
                        Next::Nothing => unreachable!(),
                    }
                }
                Err(e) => return Err(format!("Apple ID Plus second factor failed: {e:?}")),
            }
        }
    }
''' + text[last:]
    text = replace_once(text, "            Ok((session, _)) => return Ok(session),", '''            Ok((session, next)) => {
                if fido_verified && (next != Next::Nothing || session.pet().is_none()) {
                    return Err("Apple ID Plus second factor failed: SRP still requires authentication or returned no PET".into());
                }
                return Ok(session);
            },''')
    # One SMS request at most per sign-in attempt. Retrying another address can
    # send a second message; if this request fails, fall back to a device code.
    text = replace_once(
        text,
        '''    // nekodrop: text code address (#421)
    let mut refused = String::new();
    let mut texted = false;
    for url in [format!("{AUTH}/verify/phone"), format!("{AUTH}/verify/phone/")] {
        let status = request(reqwest::Method::PUT, &url, &headers)
            .header("Accept", "application/json")
            .json(&serde_json::json!({ "phoneNumber": { "id": phone }, "mode": "sms" }))
            .send()
            .await
            .map_err(|e| e.to_string())?
            .status();
        if status.is_success() {
            texted = true;
            break;
        }
        refused = format!("Apple didn't text a verification code (HTTP {status})");
        if !matches!(status.as_u16(), 404 | 405) {
            break;
        }
    }
    if !texted {
        return Err(refused);
    }
''',
        '''    // Apple ID Plus: one SMS request per sign-in attempt.
    let response = request(reqwest::Method::PUT, &format!("{AUTH}/verify/phone"), &headers)
        .header("Accept", "application/json")
        .json(&serde_json::json!({ "phoneNumber": { "id": phone }, "mode": "sms" }))
        .send()
        .await
        .map_err(|e| e.to_string())?;
    let status = response.status();
    crate::log_line(&format!("text code request: HTTP {status}"));
    if !status.is_success() {
        return Err(format!("Apple didn't text a verification code (HTTP {status})"));
    }
''',
    )
    # Match the Windows iCloud 15 client profile captured from the official
    # iCloud client; keep the password round and FIDO verification on it.
    text = replace_once(
        text,
        'pub const AGENT: &str = "akd/1.0 CFNetwork/3860.100.1 Darwin/25.7.0";',
        'pub const AGENT: &str = "akd/1.0 CFNetwork/978.0.7 Darwin/18.7.0";',
    )
    text = replace_once(
        text,
        'pub const CLIENT_INFO: &str = "<PC> <Windows;10.0.26100;> <com.apple.AuthKit/1 (com.apple.iCloud/7.21)>";',
        'pub const CLIENT_INFO: &str = "<PC> <Windows;11 (26100);26100> <com.apple.AuthKitWin/7.3 (com.apple.iCloud/15.11)>";',
    )
    # ipatool sends anisette in BOTH the HTTP headers and the CPD plist. Reuse
    # the same CPD snapshot, never generate a second OTP or forward arbitrary keys.
    text = replace_once(text,
        "async fn call(request: Dictionary) -> Result<Dictionary, Fault> {",
        "async fn call(request: Dictionary) -> Result<Dictionary, Fault> {\n    let cpd_headers = gsa_anisette_headers(&request)?;")
    text = replace_once(text, ".post(SERVICE)\n", ".post(SERVICE)\n        .headers(cpd_headers.clone())\n")
    text += '''
// Apple ID Plus: mirror the current CPD snapshot into bounded HTTP headers.
fn gsa_anisette_headers(request: &Dictionary) -> Result<reqwest::header::HeaderMap, Fault> {
    let cpd = request.get("cpd").and_then(Value::as_dictionary)
        .ok_or_else(|| Fault::Other("missing GSA client data".into()))?;
    let mut headers = reqwest::header::HeaderMap::new();
    for name in ["X-Apple-I-MD", "X-Apple-I-MD-M", "X-Apple-I-MD-RINFO",
        "X-Apple-I-MD-LU", "X-Apple-I-Client-Time", "X-Apple-I-TimeZone",
        "X-Apple-Locale", "X-Mme-Device-Id", "X-Apple-I-SRL-NO"] {
        if let Some(value) = cpd.get(name).and_then(Value::as_string) {
            if value.len() > 8192 || value.bytes().any(|b| matches!(b, 0 | 10 | 13)) {
                return Err(Fault::Other("invalid GSA anisette header".into()));
            }
            headers.insert(reqwest::header::HeaderName::from_bytes(name.as_bytes())
                .map_err(|_| Fault::Other("invalid GSA header name".into()))?,
                reqwest::header::HeaderValue::from_str(value)
                    .map_err(|_| Fault::Other("invalid GSA header value".into()))?);
        }
    }
    Ok(headers)
}
#[cfg(test)]
mod plus_headers_tests {
    use super::*;
    #[test]
    fn copies_only_anisette_without_changing_snapshot() {
        let mut cpd = Dictionary::new();
        cpd.insert("X-Apple-I-MD".into(), "synthetic-otp".into());
        cpd.insert("X-Mme-Device-Id".into(), "synthetic-device".into());
        cpd.insert("password".into(), "not-a-header".into());
        cpd.insert("Authorization".into(), "not-a-header".into());
        let mut request = Dictionary::new();
        request.insert("cpd".into(), Value::Dictionary(cpd));
        let headers = gsa_anisette_headers(&request).unwrap();
        assert_eq!(headers.len(), 2);
        assert_eq!(headers["X-Apple-I-MD"], "synthetic-otp");
        assert_eq!(headers["X-Mme-Device-Id"], "synthetic-device");
    }
    #[test]
    fn rejects_header_injection_and_oversize() {
        for value in ["bad\\r\\nHeader: injected".to_string(), "x".repeat(8193)] {
            let mut cpd = Dictionary::new();
            cpd.insert("X-Apple-I-MD".into(), value.into());
            let mut request = Dictionary::new();
            request.insert("cpd".into(), Value::Dictionary(cpd));
            assert!(gsa_anisette_headers(&request).is_err());
        }
        assert!(gsa_anisette_headers(&Dictionary::new()).is_err());
    }
}
'''
    # Diagnostic observer only: retain the existing check/error semantics.
    shutil.copy2(root / "plugins" / "apple-id-plus" / "helper" / "gsa_diagnostics.rs",
                 crate / "src" / "gsa_diagnostics.rs")
    shutil.copy2(root / "plugins" / "apple-id-plus" / "helper" / "webview_fido.rs",
                 crate / "src" / "webview_fido.rs")
    text = replace_once(text, "    check(&response)?;",
        "    if crate::JSON.load(std::sync::atomic::Ordering::Relaxed) {\n"
        "        crate::event(crate::gsa_diagnostics::summarize(&response, status.as_u16()));\n"
        "    }\n    check(&response)?;")
    path.write_text(text, encoding="utf-8")
    http = crate / "src" / "http.rs"
    http.write_text(replace_once(http.read_text(encoding="utf-8"),
        "const APPLE_ROOT_CA:", "pub(crate) const APPLE_ROOT_CA:"), encoding="utf-8")
    main = crate / "src" / "main.rs"
    text = main.read_text(encoding="utf-8")
    text = replace_once(text, "mod gsa;", "mod gsa;\nmod gsa_diagnostics;\nmod webview_fido;")
    text = replace_once(text, "                    let retryable = e.contains(\"-27952\")", '''                    if e.starts_with("Apple ID Plus second factor failed:") {
                        return Err(e);
                    }
                    let retryable = e.contains("-27952")''')
    main.write_text(text, encoding="utf-8")
    manifest = crate / "Cargo.toml"
    text = manifest.read_text(encoding="utf-8")
    text = replace_once(text, 'name = "wirdrop-appleid"', 'name = "nekodrop-appleid-plus-prototype"')
    text = replace_once(text, 'name = "appleid"', 'name = "appleid-plus"')
    auth_dir = (root / "plugins" / "apple-id-plus" / "auth").resolve()
    if sys.platform.startswith("cygwin"):
        auth_path = subprocess.check_output(["cygpath", "-w", str(auth_dir)], text=True).strip()
    else:
        auth_path = str(auth_dir)
    auth = json.dumps(auth_path.replace("\\", "/"))
    text = replace_once(text, "[dependencies]\n", f"[dependencies]\nnekodrop-appleid-fido = {{ path = {auth} }}\nwry = \"0.55.1\"\ntao = \"0.35.3\"\nhttp = \"1\"\n")
    text += "\n# Build independently of WirDrop's other crates.\n[workspace]\n"
    manifest.write_text(text, encoding="utf-8")
    aidc_path = crate / "src" / "aidc.rs"
    aidc_text = aidc_path.read_text(encoding="utf-8")
    aidc_text = replace_once(aidc_text,
        '.header("User-Agent", AGENT)',
        '.header("User-Agent", crate::gsa::agent())')
    aidc_text = replace_once(aidc_text,
        '.header("X-MMe-Client-Info", CLIENT_INFO)',
        '.header("X-MMe-Client-Info", crate::gsa::client_info())')
    aidc_path.write_text(aidc_text, encoding="utf-8")
    print(f"Prepared isolated FIDO helper: {manifest}")
    print(f"Prepared 32-bit anisette helper: {anisette_manifest}")
    print("Build both, then copy appleid-anisette.exe next to appleid-plus.exe:")
    print("  rustup target add i686-pc-windows-msvc")
    print(f"  cargo build --manifest-path {crate / 'Cargo.toml'} --ignore-rust-version")
    print(f"  cargo build --manifest-path {anisette_manifest} --target i686-pc-windows-msvc --ignore-rust-version")
    print("  copy crates/appleid-anisette/target/i686-pc-windows-msvc/debug/appleid-anisette.exe next to appleid-plus.exe")
    print("Not installed. No account requests have been made.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    try:
        prepare(args.source, args.destination)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(str(error))
