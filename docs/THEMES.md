# Theme packs on the Rust + GPUI desktop (`.nekotheme`)

**v3.3.4+ (Rust + GPUI Stable):** local and store `.nekotheme` packs use the same validator. GPUI natively reads supported palette tokens (light/dark accents, surfaces, borders, text), window backdrop materials (`mica`, `tabbed` / Mica Alt, `acrylic`, `solid`), and geometry tokens (such as card corner radius, also adjustable live in **Settings → General**, along with the built-in **UI font selector**) from v1/v2/v3 manifests.

GPUI does **not** execute legacy WPF `styles.xaml` or experimental WebView2 `styles.css`. Keep colors, materials, and geometry in `theme.json` for portable themes that work cleanly across releases. The CSS and WPF notes below are kept for reference with legacy `v3.2.x` builds.

> **中文提示（`v3.3.4+` GPUI 正式版）**：GPUI 客户端会直接复用现有 `.nekotheme`（v1/v2/v3）中的配色、窗口材质（Mica / Mica Alt / Acrylic / 纯色）与几何圆角设置，但**不再执行旧版 WPF 的 `styles.xaml` 或早期 WebView 试验版的 `styles.css`**。卡片圆角和界面字体也可以在 **设置 → 常规** 中实时调整。

```json
{"schemaVersion":3,"id":"lagoon","name":{"en":"Lagoon","zh":"海湾"},"accent":{"light":"#10776D","dark":"#75D6C7"}}
```

```powershell
nekodrop.exe --validate-theme lagoon.nekotheme
nekodrop.exe --snapshot preview --theme lagoon.nekotheme --lang zh --light
```

## Experimental WebView CSS reference (retired pre-GPUI branch)

Earlier pre-GPUI experimental builds accepted an optional `styles.css` (`schemaVersion: 3`) with `.nd-` selectors, `url(nd-theme://assets/example.png)`, and document-local `metrics.uiFont` (`font://Display.ttf#Display`) validated by [packs.rs](../rust/crates/nekodrop-desktop/src/desktop/packs.rs). These CSS rules are ignored on GPUI.

## Legacy pack reference (WPF only)

Every theme in nekodrop — **all 9 built-in themes** (`system`, `colourful`, `blue`, `indigo`, `teal`, `rose`, `ink`, `comic`, **`macos`**) and every user-installed theme — runs through the same **Theme Pack v2** engine ([`app/client/Theme.cs`](../app/client/Theme.cs) + [`app/client/ThemeXamlSandbox.cs`](../app/client/ThemeXamlSandbox.cs)).

## Installing a theme

1. **Drag and drop**:
   - Drag any `.nekotheme` file (single JSON or ZIP theme pack) into **Settings → General** — nekodrop validates, installs, and applies it immediately.
   - Or drag it onto the **main panel** or **Finder window** background — nekodrop prompts to confirm before installing. (Dropping onto a peer device still sends the file normally.)
2. **From the store**: **Settings → Store → Themes** lists the themes of the official store with a preview; **Install** downloads the `.nekotheme`, checks its SHA-256 against the signed list and installs it for the current user (no administrator rights); installed themes show **Use**.
3. **Import & manage**:
   - Use **Import theme…** and **Themes folder** (`%LocalAppData%\nekodrop\themes\`) in **Settings → General**, or right-click / click **Remove theme** on any custom swatch.

## What a `.nekotheme` pack can customize

A `.nekotheme` file can be either a **single UTF-8 JSON file** (<= 256 KB) or a **ZIP archive renamed to `.nekotheme`** (<= 16 MB):

```
my-theme.nekotheme (ZIP)
├── theme.json            # Manifest: colors, light/dark modes, chrome, geometry, art slots
├── styles.xaml           # Optional sandboxed WPF ResourceDictionary overriding ANY control or menu
├── assets/               # Optional PNG/JPG/WEBP/GIF/BMP/ICO art (backgrounds, logos, hub, device icons)
└── fonts/                # Optional .ttf / .otf fonts
```

- **Window chrome (`chrome`)**: `titleBar` (`"windows"` | `"macos"` traffic lights), `backdrop` (`"mica"` | `"acrylic"` frosted blur | `"tabbed"` | `"solid"`), `corners` (`"round"` | `"roundSmall"` | `"square"`).
- **Parametric geometry (`geometry`)**: corner radii (`cardRadius`, `buttonRadius`, `dialogRadius`, `popupRadius`, `inputRadius`, `segmentRadius`, `menuItemRadius`) and paddings/borders.
- **Custom art slots (`art`) & image brushes**: replace the brand mark, radar hub icon, per-device icons (`phone`, `tablet`, `laptop`, `desktop`, `default`), window background, and radar artwork via `asset://...`.
- **Sandboxed `styles.xaml`**: override any control or menu style (`WinCard`, `WinButton`, `WinPrimary`, `WinToggle`, `Pivot`, `Segment`, `SegmentBox`, `ModeCard`, `WinTextBox`, `WinCombo`, `WinContextMenu`, `WinMenuItem`, `TrayMenuPanel`, `TrayMenuItem`, `AskBubble`, `ScrollBar`, `MacTrafficDot`). A strict XML AST whitelist blocks XAML RCE gadgets, external URIs, DTDs, and arbitrary CLR namespaces.

## Sharing a theme in the store

Send a pull request to [`nekodrop-store`](https://github.com/zheznanohana/nekodrop-store) adding `themes/<id>/`:

- `<id>.nekotheme` — the id must be the one in its `theme.json`, not a built-in id, and `theme.json` needs an `author`;
- `preview.png` (or `.jpg` / `.webp`, at most 2 MB) — shown on the store card.

Run `nekodrop.exe --validate-theme <id>.nekotheme` before sending it. The store accepts only `theme.json`, `styles.xaml`, images in `assets/` and `.ttf` / `.otf` in `fonts/` — no scripts or programs. After the maintainer merges it, the store's CI lists it in the signed `index.json`.

在 [`nekodrop-store`](https://github.com/zheznanohana/nekodrop-store) 提 PR，新增 `themes/<id>/`：`<id>.nekotheme`（id 与 `theme.json` 一致、不能和内置主题重名，`theme.json` 要写 `author`）和一张 `preview.png`（或 `.jpg` / `.webp`，不超过 2 MB）。提交前先跑 `nekodrop.exe --validate-theme <id>.nekotheme`。包里只能有 `theme.json`、`styles.xaml`、`assets/` 里的图片和 `fonts/` 里的字体，不能带脚本或程序。维护者合并后会出现在「设置 → 商店 → 主题」里。

## Authoring with AI or CLI

Invoke the repo's **`create-theme`** skill (`.agents/skills/create-theme/SKILL.md`), check the full token & template guide in [`.agents/skills/create-theme/references/token-reference.md`](../.agents/skills/create-theme/references/token-reference.md), or inspect the built-in reference packs in [`app/client/Themes/`](../app/client/Themes/) (especially `macos.nekotheme` + `macos.styles.xaml`).

```powershell
# Validate JSON/ZIP structure, assets, XAML sandbox, and all 70+ tokens (light + dark)
nekodrop.exe --validate-theme .\my-theme.nekotheme

# Render off-screen PNG snapshots of all 35 UI states with your theme
nekodrop.exe --snapshot .\preview --theme .\my-theme.nekotheme --lang zh
```
