const PACK: usize = 16 * 1024 * 1024;
const JSON: usize = 256 * 1024;
const ASSET: usize = 4 * 1024 * 1024;
fn safe_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 64
        && id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
        && !theme::builtins()
            .iter()
            .any(|t| t["id"].as_str().is_some_and(|v| v.eq_ignore_ascii_case(id)))
        && !matches!(
            id.to_ascii_uppercase().as_str(),
            "CON" | "NUL" | "AUX" | "PRN" | "SYSTEM"
        )
}
fn read_limit(source: impl Read, max: usize) -> Result<Vec<u8>, String> {
    let mut bytes = Vec::new();
    source
        .take(max as u64 + 1)
        .read_to_end(&mut bytes)
        .map_err(err)?;
    if bytes.len() > max {
        return Err("theme entry exceeds its size limit".into());
    }
    Ok(bytes)
}
fn raster(bytes: &[u8]) -> Result<String, String> {
    let mime = if bytes.starts_with(b"\x89PNG\r\n\x1a\n") {
        "png"
    } else if bytes.starts_with(&[255, 216, 255]) {
        "jpeg"
    } else if bytes.starts_with(b"RIFF") && bytes.get(8..12) == Some(b"WEBP") {
        "webp"
    } else if bytes.starts_with(b"GIF89a") || bytes.starts_with(b"GIF87a") {
        "gif"
    } else {
        return Err("unsupported theme image".into());
    };
    Ok(format!(
        "data:image/{mime};base64,{}",
        STANDARD.encode(bytes)
    ))
}
fn css_value(raw: &str, assets: &HashMap<String, String>) -> Result<String, String> {
    let text = raw.trim();
    if let Some(url) = text.strip_prefix("url(").and_then(|v| v.strip_suffix(')')) {
        let rel = url
            .trim()
            .trim_matches(['\'', '"'])
            .strip_prefix("nd-theme://")
            .ok_or("external CSS URL")?;
        let src = assets.get(rel).ok_or("missing theme image")?;
        return Ok(format!("url(\"{src}\")"));
    }
    if text.is_empty()
        || text.len() > 512
        || !text
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || b" #.,%()+-".contains(&c))
    {
        return Err("unsupported CSS token".into());
    }
    let mut depth = 0;
    for (i, c) in text.char_indices() {
        if c == '(' {
            let name = text[..i]
                .rsplit(|c: char| !c.is_ascii_alphabetic() && c != '-')
                .next()
                .unwrap_or_default();
            if !matches!(
                name,
                "rgb"
                    | "rgba"
                    | "hsl"
                    | "hsla"
                    | "linear-gradient"
                    | "radial-gradient"
                    | "var"
                    | "calc"
                    | "min"
                    | "max"
                    | "clamp"
            ) {
                return Err("unsupported CSS function".into());
            }
            if name == "var" && !text[i + 1..].trim_start().starts_with("--nd-") {
                return Err("foreign CSS property".into());
            }
            depth += 1;
        } else if c == ')' {
            depth -= 1;
            if depth < 0 {
                return Err("invalid CSS syntax".into());
            }
        }
    }
    if depth != 0 {
        return Err("unbalanced CSS".into());
    }
    Ok(text.to_string())
}
fn styles(input: &str, assets: &HashMap<String, String>) -> Result<String, String> {
    // Deliberately small grammar: no escapes, imports, attribute selectors, nesting or positioning.
    let mut stripped = String::new();
    let mut rest = input;
    while let Some((head, comment)) = rest.split_once("/*") {
        stripped.push_str(head);
        stripped.push(' ');
        rest = comment
            .split_once("*/")
            .ok_or("unterminated CSS comment")?
            .1;
    }
    stripped.push_str(rest);
    let mut rest = stripped.trim();
    let mut out = String::new();
    while !rest.is_empty() {
        let (selectors, body) = rest.split_once('{').ok_or("expected CSS rule")?;
        let (declarations, tail) = body.split_once('}').ok_or("unterminated CSS rule")?;
        rest = tail.trim();
        for selector in selectors.split(',') {
            if selector.trim().is_empty() || selector.len() > 240 {
                return Err("invalid selector".into());
            }
            for part in selector.split_whitespace() {
                let mut pieces = part.split(':');
                let class = pieces.next().unwrap_or_default();
                if !class.starts_with(".nd-")
                    || !class[1..]
                        .bytes()
                        .all(|c| c.is_ascii_alphanumeric() || c == b'-')
                    || !pieces.all(|p| {
                        matches!(
                            p,
                            "hover" | "focus" | "focus-visible" | "active" | "disabled" | "checked"
                        )
                    })
                {
                    return Err("unapproved selector".into());
                }
            }
        }
        out.push_str(selectors.trim());
        out.push('{');
        for decl in declarations
            .split(';')
            .map(str::trim)
            .filter(|v| !v.is_empty())
        {
            let (name, value) = decl.split_once(':').ok_or("invalid declaration")?;
            let key = name.trim();
            if !matches!(
                key,
                "color"
                    | "background"
                    | "background-color"
                    | "background-image"
                    | "border"
                    | "border-color"
                    | "border-width"
                    | "border-radius"
                    | "border-style"
                    | "box-shadow"
                    | "text-shadow"
                    | "font-size"
                    | "font-weight"
                    | "letter-spacing"
                    | "padding"
                    | "gap"
                    | "outline-color"
                    | "fill"
                    | "stroke"
                    | "stroke-width"
            ) {
                return Err(format!("unsupported theme property {key}"));
            }
            out.push_str(key);
            out.push(':');
            out.push_str(&css_value(value, assets)?);
            out.push(';');
            if out.len() > PACK * 2 {
                return Err("theme CSS too large".into());
            }
        }
        out.push('}');
    }
    Ok(out)
}
fn parse(bytes: &[u8]) -> Reply {
    if bytes.is_empty() || bytes.len() > PACK {
        return Err("bad theme size".into());
    }
    let mut assets = HashMap::new();
    let mut fonts = HashMap::new();
    let mut css = String::new();
    let mut manifest = Vec::new();
    if bytes.starts_with(b"PK") {
        let mut zip = zip::ZipArchive::new(Cursor::new(bytes)).map_err(err)?;
        if zip.len() > 64 {
            return Err("too many theme entries".into());
        }
        let mut names = HashSet::new();
        let mut total = 0;
        for i in 0..zip.len() {
            let mut file = zip.by_index(i).map_err(err)?;
            let name = file.name().to_owned();
            if file.enclosed_name().is_none()
                || name.contains(['\\', ':'])
                || name.split('/').any(|p| matches!(p, "." | ".."))
                || !names.insert(name.to_lowercase())
            {
                return Err("invalid or duplicate theme path".into());
            }
            if file.is_dir() {
                continue;
            }
            let data = read_limit(
                &mut file,
                if name == "theme.json" || name == "styles.css" {
                    JSON
                } else {
                    ASSET
                },
            )?;
            total += data.len();
            if total > 2 * PACK {
                return Err("expanded theme too large".into());
            }
            match name.as_str() {
                "theme.json" => manifest = data,
                "styles.css" => css = String::from_utf8(data).map_err(err)?,
                // Never interpret legacy WPF markup as HTML or executable code.
                "styles.xaml" => {}
                n if n.starts_with("assets/") => {
                    assets.insert(name, raster(&data)?);
                }
                n if n.starts_with("fonts/") && (n.ends_with(".ttf") || n.ends_with(".otf")) => {
                    if data.starts_with(b"OTTO") || data.starts_with(&[0, 1, 0, 0]) {
                        fonts.insert(n[6..].to_ascii_lowercase(), data);
                    }
                }
                _ => return Err(format!("unknown theme entry: {name}")),
            }
        }
    } else {
        if bytes.len() > JSON {
            return Err("JSON theme exceeds 256 KiB".into());
        }
        manifest = bytes.to_vec();
    }
    let mut t: Value =
        serde_json::from_slice(manifest.strip_prefix(&[239, 187, 191]).unwrap_or(&manifest))
            .map_err(err)?;
    let id = t["id"].as_str().ok_or("theme id required")?;
    if !safe_id(id) || !matches!(t["schemaVersion"].as_u64(), Some(1..=3)) {
        return Err("unsupported theme id or schema".into());
    }
    if !css.is_empty() && t["schemaVersion"] != 3 {
        return Err("styles.css requires schemaVersion 3".into());
    }
    for (key, default) in [
        ("kind", "theme"),
        ("mode", "auto"),
        ("base", "fluent"),
        ("author", ""),
        ("version", "1.0"),
    ] {
        if !t[key].is_string() {
            t[key] = json!(default)
        }
    }
    if t["order"].is_null() {
        t["order"] = json!(100)
    }
    if !matches!(t["base"].as_str(), Some("fluent" | "framed"))
        || !matches!(t["mode"].as_str(), Some("auto" | "light" | "dark"))
    {
        return Err("invalid theme base or mode".into());
    }
    for map in [
        &t["accent"],
        &t["colors"],
        &t["light"]["colors"],
        &t["dark"]["colors"],
        &t["swatch"],
    ] {
        if let Some(obj) = map.as_object() {
            for v in obj.values().filter_map(Value::as_str) {
                css_value(v, &HashMap::new())?;
            }
        }
    }
    if let Some(stops) = t["swatch"]["stops"].as_array() {
        for stop in stops {
            css_value(
                stop["color"].as_str().ok_or("invalid swatch")?,
                &HashMap::new(),
            )?;
        }
    }
    let mut art = json!({"deviceIcons":{}});
    for slot in ["brandMark", "hubIcon", "radarOverlay", "windowBackground"] {
        let spec = &t["art"][slot];
        if let Some(src) = spec.as_str().or_else(|| spec["src"].as_str()) {
            art[slot] = json!(assets.get(src).ok_or("missing theme asset")?);
            for (key, suffix) in [
                ("stretch", "Stretch"),
                ("opacity", "Opacity"),
                ("tile", "Tile"),
            ] {
                if let Some(v) = spec.get(key) {
                    art[format!("{slot}{suffix}")] = v.clone();
                }
            }
        }
    }
    for kind in ["desktop", "tablet", "laptop", "phone"] {
        if let Some(src) = t["art"]["devices"][kind].as_str() {
            art["deviceIcons"][kind] = json!(assets.get(src).ok_or("missing device icon")?);
        }
    }
    t["_art"] = art;
    let mut safe = styles(&css, &assets)?;
    let font = t["metrics"]["uiFont"].as_str().unwrap_or("").trim();
    let mut family = String::new();
    if let Some((name, _)) = font.strip_prefix("font://").and_then(|v| v.split_once('#')) {
        if let Some(bytes) = fonts.get(&name.to_ascii_lowercase()) {
            let kind = if bytes.starts_with(b"OTTO") {
                "otf"
            } else {
                "ttf"
            };
            safe.push_str(&format!("\\n@font-face{{font-family:NDLocalPack;src:url(data:font/{kind};base64,{});font-display:swap}}",STANDARD.encode(bytes)));
            family = "NDLocalPack, 'Segoe UI', sans-serif".to_string();
        }
    } else if !font.is_empty()
        && font.len() <= 160
        && font
            .chars()
            .all(|c| c.is_alphanumeric() || " -_".contains(c))
    {
        family = format!("'{font}', 'Segoe UI', sans-serif");
    }
    t["_font"] = json!(family);
    t["_css"] = json!(safe);
    Ok(t)
}
pub(crate) fn validate(path: &Path) -> Reply {
    parse(&read_limit(fs::File::open(path).map_err(err)?, PACK)?)
}
