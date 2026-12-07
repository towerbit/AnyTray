//! 浏览器探测与「应用窗口」启动。
//!
//! - Chromium 系（Edge / Chrome / Chromium / Brave / Vivaldi / Opera）：`--app` 开无地址栏窗口，
//!   带 `--app-id` 作为本实例的识别标记，配独立 `--user-data-dir`。
//! - Firefox：没有 `--app`，改用 Taskbar Tab —— 先把 `taskbartabs.json` 等文件写进独立
//!   profile，再以 `-taskbar-tab <uuid>` 启动，效果同样是「标题栏 + 页面」。
//! - System：退回系统默认浏览器（带地址栏，但至少能打开）。
//!
//! 同一实例的窗口都跑在本程序独占的 profile 里：不串用户的日常登录态，
//! 也让「清除缓存」能精确命中，不会误伤用户自己的浏览器。

use crate::config::{split_args, TrayConfig};
use crate::logger;
#[cfg(windows)]
use crate::process::configure_background;
use anyhow::{anyhow, bail, Context, Result};
#[cfg(windows)]
use serde_json::json;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Family {
    Chromium,
    Firefox,
    System,
}

#[allow(dead_code)] // mac / linux 路径在对应平台之外用不到
struct Spec {
    name: &'static str,
    exe: &'static str,
    family: Family,
    win: &'static [&'static str],
    mac: &'static [&'static str],
    linux: &'static [&'static str],
}

/// 探测顺序：Edge 优先（Windows 自带、命中率最高），Firefox 最后。
static KNOWN: &[Spec] = &[
    Spec {
        name: "Edge",
        exe: "msedge.exe",
        family: Family::Chromium,
        win: &[
            r"Microsoft\Edge\Application\msedge.exe",
            r"Microsoft\Edge Beta\Application\msedge.exe",
            r"Microsoft\Edge SxS\Application\msedge.exe",
        ],
        mac: &["Microsoft Edge.app/Contents/MacOS/Microsoft Edge"],
        linux: &[
            "/opt/microsoft/msedge/microsoft-edge",
            "/usr/bin/microsoft-edge-stable",
            "/usr/bin/microsoft-edge",
        ],
    },
    Spec {
        name: "Chrome",
        exe: "chrome.exe",
        family: Family::Chromium,
        win: &[
            r"Google\Chrome\Application\chrome.exe",
            r"Google\Chrome Beta\Application\chrome.exe",
        ],
        mac: &["Google Chrome.app/Contents/MacOS/Google Chrome"],
        linux: &["/opt/google/chrome/chrome", "/usr/bin/google-chrome-stable"],
    },
    Spec {
        name: "Chromium",
        exe: "chromium.exe",
        family: Family::Chromium,
        win: &[r"Chromium\Application\chrome.exe"],
        mac: &["Chromium.app/Contents/MacOS/Chromium"],
        linux: &[
            "/usr/bin/chromium",
            "/usr/bin/chromium-browser",
            "/snap/bin/chromium",
        ],
    },
    Spec {
        name: "Brave",
        exe: "brave.exe",
        family: Family::Chromium,
        win: &[r"BraveSoftware\Brave-Browser\Application\brave.exe"],
        mac: &["Brave Browser.app/Contents/MacOS/Brave Browser"],
        linux: &["/usr/bin/brave-browser", "/opt/brave.com/brave/brave"],
    },
    Spec {
        name: "Vivaldi",
        exe: "vivaldi.exe",
        family: Family::Chromium,
        win: &[r"Vivaldi\Application\vivaldi.exe"],
        mac: &["Vivaldi.app/Contents/MacOS/Vivaldi"],
        linux: &["/usr/bin/vivaldi", "/opt/vivaldi/vivaldi"],
    },
    Spec {
        name: "Opera",
        exe: "opera.exe",
        family: Family::Chromium,
        win: &[r"Programs\Opera\opera.exe", r"Opera\opera.exe"],
        mac: &["Opera.app/Contents/MacOS/Opera"],
        linux: &["/usr/bin/opera", "/usr/lib/x86_64-linux-gnu/opera/opera"],
    },
    Spec {
        name: "Firefox",
        exe: "firefox.exe",
        family: Family::Firefox,
        win: &[r"Mozilla Firefox\firefox.exe"],
        mac: &["Firefox.app/Contents/MacOS/firefox"],
        linux: &[
            "/usr/bin/firefox",
            "/snap/bin/firefox",
            "/usr/lib/firefox/firefox",
        ],
    },
];

/// 解析出来的启动目标：用哪个可执行文件、哪个 profile、用什么命令行标记识别自己。
#[derive(Debug, Clone)]
pub struct Target {
    pub family: Family,
    pub name: String,
    pub path: PathBuf,
    pub profile_dir: PathBuf,
    pub marker: String,
    pub taskbar_tab_id: String,
}

impl Target {
    fn system() -> Self {
        Self {
            family: Family::System,
            name: "系统默认浏览器".into(),
            path: PathBuf::new(),
            profile_dir: PathBuf::new(),
            marker: String::new(),
            taskbar_tab_id: String::new(),
        }
    }
}

pub fn should_open(cfg: &TrayConfig) -> bool {
    !cfg.app.browser.mode.trim().eq_ignore_ascii_case("none")
}

fn wants_default(cfg: &TrayConfig) -> bool {
    cfg.app.browser.mode.trim().eq_ignore_ascii_case("default")
}

/// 决定这次用哪个浏览器。Kind 留空时自动探测；指定了但找不到则回退到自动探测，
/// 全都没有就退回系统默认浏览器——绝不因为找不到浏览器而不启动服务。
pub fn resolve(cfg: &TrayConfig) -> Target {
    let configured = cfg.app.browser.kind.trim();
    let kind: &str = if configured.is_empty() {
        cfg.app.browser.legacy_kind().unwrap_or("Auto")
    } else {
        configured
    };

    if kind.eq_ignore_ascii_case("system") {
        return Target::system();
    }

    if kind.eq_ignore_ascii_case("custom") {
        let exe = cfg.app.browser.exe_path.trim();
        if exe.is_empty() || !Path::new(exe).is_file() {
            logger::warn(format!(
                "Browser.Kind=Custom 但 ExePath 无效：{exe:?}，改用自动探测"
            ));
            return auto_target(cfg);
        }
        let path = PathBuf::from(exe);
        let family = if exe.to_ascii_lowercase().contains("firefox") {
            Family::Firefox
        } else {
            Family::Chromium
        };
        let name = path
            .file_stem()
            .map(|s| s.to_string_lossy().into_owned())
            .unwrap_or_else(|| "Custom".into());
        return build_target(cfg, family, name, path);
    }

    if kind.eq_ignore_ascii_case("auto") {
        return auto_target(cfg);
    }

    match KNOWN.iter().find(|s| s.name.eq_ignore_ascii_case(kind)) {
        Some(spec) => match find_exe(spec) {
            Some(path) => build_target(cfg, spec.family, spec.name.to_string(), path),
            None => {
                logger::warn(format!("找不到配置指定的浏览器 {}，改为自动探测", spec.name));
                auto_target(cfg)
            }
        },
        None => {
            logger::warn(format!("未知的 Browser.Kind：{kind:?}，改为自动探测"));
            auto_target(cfg)
        }
    }
}

fn auto_target(cfg: &TrayConfig) -> Target {
    for spec in KNOWN {
        if let Some(path) = find_exe(spec) {
            logger::info(format!(
                "自动探测到浏览器：{}（{}）",
                spec.name,
                path.display()
            ));
            return build_target(cfg, spec.family, spec.name.to_string(), path);
        }
    }
    logger::warn("没有探测到可用的 Chromium 系或 Firefox 浏览器，改用系统默认浏览器");
    Target::system()
}

fn build_target(cfg: &TrayConfig, family: Family, name: String, path: PathBuf) -> Target {
    let profile_dir = cfg.profile_dir_for(&name);
    // Firefox 的 Taskbar Tab 目前只有 Windows 版（Firefox 143+ 的 taskbar tabs），
    // 其他平台退化成「带独立 profile 的普通窗口」。
    let taskbar_tab = family == Family::Firefox && cfg!(windows);
    let taskbar_tab_id = if taskbar_tab {
        stable_uuid(&format!("RustAnyTray/taskbartab/{}", cfg.app_id()))
    } else {
        String::new()
    };
    let marker = match family {
        Family::Firefox if taskbar_tab => format!("-taskbar-tab {taskbar_tab_id}"),
        Family::Firefox => format!("-profile {}", profile_dir.display()),
        Family::Chromium => format!("--app-id={}", cfg.app_id()),
        Family::System => String::new(),
    };
    Target {
        family,
        name,
        path,
        profile_dir,
        marker,
        taskbar_tab_id,
    }
}

fn find_exe(spec: &Spec) -> Option<PathBuf> {
    #[cfg(windows)]
    {
        for base in windows_bases() {
            for rel in spec.win {
                let p = base.join(rel);
                if p.is_file() {
                    return Some(p);
                }
            }
        }
        if let Some(p) = find_via_app_paths(spec.exe) {
            return Some(p);
        }
    }
    #[cfg(target_os = "macos")]
    {
        for root in mac_roots() {
            for rel in spec.mac {
                let p = root.join(rel);
                if p.is_file() {
                    return Some(p);
                }
            }
        }
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        for raw in spec.linux {
            let p = PathBuf::from(raw);
            if p.is_file() {
                return Some(p);
            }
        }
    }
    for name in exe_names(spec) {
        if let Some(path) = which(name) {
            return Some(path);
        }
    }
    None
}

#[cfg(windows)]
fn windows_bases() -> Vec<PathBuf> {
    ["ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA"]
        .iter()
        .filter_map(|key| std::env::var_os(key).map(PathBuf::from))
        .collect()
}

#[cfg(target_os = "macos")]
fn mac_roots() -> Vec<PathBuf> {
    let mut roots = vec![PathBuf::from("/Applications")];
    if let Some(home) = dirs::home_dir() {
        roots.push(home.join("Applications"));
    }
    roots
}

fn exe_names(spec: &Spec) -> &'static [&'static str] {
    match spec.name {
        "Edge" => &["msedge.exe", "msedge", "microsoft-edge-stable"],
        "Chrome" => &[
            "chrome.exe",
            "chrome",
            "google-chrome-stable",
            "google-chrome",
        ],
        "Chromium" => &["chromium.exe", "chromium", "chromium-browser"],
        "Brave" => &["brave.exe", "brave-browser", "brave"],
        "Vivaldi" => &["vivaldi.exe", "vivaldi"],
        "Opera" => &["opera.exe", "opera"],
        _ => &["firefox.exe", "firefox"],
    }
}

/// 注册表 App Paths 回落：有些机器只在注册表里登记了浏览器位置。
#[cfg(windows)]
fn find_via_app_paths(exe_name: &str) -> Option<PathBuf> {
    #[link(name = "advapi32")]
    extern "system" {
        fn RegGetValueW(
            hkey: isize,
            subkey: *const u16,
            value: *const u16,
            flags: u32,
            out_type: *mut u32,
            data: *mut u8,
            size: *mut u32,
        ) -> i32;
    }

    const HKEY_LOCAL_MACHINE: isize = -0x7fff_fffe; // 0x80000002
    const HKEY_CURRENT_USER: isize = -0x7fff_ffff; // 0x80000001
    const RRF_RT_REG_SZ: u32 = 0x0000_0002;
    const ERROR_SUCCESS: i32 = 0;

    fn wide(s: &str) -> Vec<u16> {
        use std::os::windows::ffi::OsStrExt;
        std::ffi::OsStr::new(s)
            .encode_wide()
            .chain(std::iter::once(0))
            .collect()
    }

    let subkey = wide(&format!(
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe_name}"
    ));
    for hive in [HKEY_LOCAL_MACHINE, HKEY_CURRENT_USER] {
        let mut size: u32 = 0;
        let rc = unsafe {
            RegGetValueW(
                hive,
                subkey.as_ptr(),
                std::ptr::null(),
                RRF_RT_REG_SZ,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut size,
            )
        };
        if rc != ERROR_SUCCESS || size == 0 {
            continue;
        }
        let mut buf: Vec<u16> = vec![0; size as usize / 2 + 1];
        let rc = unsafe {
            RegGetValueW(
                hive,
                subkey.as_ptr(),
                std::ptr::null(),
                RRF_RT_REG_SZ,
                std::ptr::null_mut(),
                buf.as_mut_ptr() as *mut u8,
                &mut size,
            )
        };
        if rc != ERROR_SUCCESS {
            continue;
        }
        let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        if end == 0 {
            continue;
        }
        let path = PathBuf::from(String::from_utf16_lossy(&buf[..end]).trim());
        if path.is_file() {
            return Some(path);
        }
    }
    None
}

fn which(name: &str) -> Option<PathBuf> {
    let candidate = Path::new(name);
    if candidate.is_absolute() || candidate.components().count() > 1 {
        return if candidate.is_file() {
            Some(candidate.to_path_buf())
        } else {
            None
        };
    }
    let extensions: &[&str] = if cfg!(windows) {
        &[".exe", ".cmd", ".bat", ""]
    } else {
        &[""]
    };
    let paths = std::env::var_os("PATH")?;
    for dir in std::env::split_paths(&paths) {
        for ext in extensions {
            let file = if ext.is_empty() {
                dir.join(name)
            } else {
                dir.join(format!("{name}{ext}"))
            };
            if file.is_file() {
                return Some(file);
            }
        }
    }
    None
}

/// 打开（或复用）应用窗口。Chromium 与 Firefox 在同一 profile / 同一
/// app-id（taskbar tab）下再次启动时，会自己聚焦已有窗口，这里无需额外处理。
pub fn open(cfg: &TrayConfig, url: &str) -> Result<()> {
    if url.trim().is_empty() {
        bail!("URL 为空");
    }
    if !should_open(cfg) {
        logger::info("Browser.Mode=None，不打开界面");
        return Ok(());
    }
    if wants_default(cfg) {
        logger::info(format!("用系统默认浏览器打开：{url}"));
        return platform_open(url);
    }

    let target = resolve(cfg);
    if target.family == Family::System {
        return platform_open(url);
    }

    if let Err(e) = std::fs::create_dir_all(&target.profile_dir) {
        logger::warn(format!("创建 profile 目录失败：{e}"));
    }

    let args = match target.family {
        Family::Firefox => {
            #[cfg(windows)]
            if let Err(e) = prepare_taskbar_tab(cfg, &target, url) {
                // 落盘失败也照样启动，浏览器会用默认外观打开
                logger::warn(format!("写入 Firefox Taskbar Tab 配置失败：{e:#}"));
            }
            firefox_args(cfg, &target, url)
        }
        _ => chromium_args(cfg, &target, url),
    };

    logger::info(format!(
        "用 {} 打开应用窗口：{url}（profile {}）",
        target.name,
        target.profile_dir.display()
    ));

    let result = Command::new(&target.path)
        .args(&args)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn();

    match result {
        Ok(_) => Ok(()),
        Err(e) => {
            logger::warn(format!(
                "启动 {} 失败：{e}，回落到系统默认浏览器",
                target.name
            ));
            platform_open(url)
        }
    }
}

fn chromium_args(cfg: &TrayConfig, target: &Target, url: &str) -> Vec<String> {
    let mut args = vec![
        format!("--app={url}"),
        format!("--app-id={}", cfg.app_id()),
        format!("--user-data-dir={}", target.profile_dir.display()),
        "--no-first-run".into(),
        "--no-default-browser-check".into(),
    ];
    args.extend(split_args(&cfg.app.browser.extra_args));
    args
}

fn firefox_args(cfg: &TrayConfig, target: &Target, url: &str) -> Vec<String> {
    let profile = target.profile_dir.display().to_string();
    #[cfg(windows)]
    let mut args = vec![
        "-taskbar-tab".into(),
        target.taskbar_tab_id.clone(),
        "-new-window".into(),
        url.to_string(),
        "-profile".into(),
        profile,
        "-container".into(),
        "0".into(),
    ];
    // Taskbar Tab 目前只有 Windows 版；其他平台退化成独立 profile 的普通窗口
    #[cfg(not(windows))]
    let mut args = vec![
        "--new-instance".into(),
        "-new-window".into(),
        url.to_string(),
        "-profile".into(),
        profile,
    ];
    args.extend(split_args(&cfg.app.browser.extra_args));
    args
}

// ===== Firefox Taskbar Tab 落地文件 =====

/// Firefox 的 `-taskbar-tab` 只能打开「已注册」的条目：未注册时它会走重建流程并失败退出。
/// 因此在启动前，把该 profile 下的 `taskbartabs.json` 写全（这个 profile 是本程序独占的，
/// 整份覆盖不会影响用户自己的 Firefox）。
///
/// 另外补两个文件，把 Taskbar Tab 自带的地址栏藏掉：
///   chrome/userChrome.css — 隐藏 `:root[taskbartab] #nav-bar`
///   user.js               — 打开 legacy stylesheets；inTitlebar=0 让标题显示在原生标题栏
#[cfg(windows)]
fn prepare_taskbar_tab(cfg: &TrayConfig, target: &Target, url: &str) -> Result<()> {
    let profile = &target.profile_dir;
    std::fs::create_dir_all(profile)
        .with_context(|| format!("创建 profile 失败：{}", profile.display()))?;

    let host = host_of(url).unwrap_or_else(|| "127.0.0.1".into());
    let tab_dir = profile.join("taskbartabs");
    std::fs::create_dir_all(&tab_dir)?;

    let payload = json!({
        "version": 1,
        "taskbarTabs": [{
            "id": target.taskbar_tab_id,
            "scopes": [{ "hostname": host }],
            "userContextId": 0,
            "startUrl": url,
            "name": cfg.display_name(),
        }]
    });
    write_file(
        &tab_dir.join("taskbartabs.json"),
        serde_json::to_string_pretty(&payload)?.as_bytes(),
    )?;

    let chrome_dir = profile.join("chrome");
    std::fs::create_dir_all(&chrome_dir)?;
    write_file(
        &chrome_dir.join("userChrome.css"),
        ":root[taskbartab] #nav-bar {\n  display: none !important;\n}\n".as_bytes(),
    )?;
    write_file(
        &profile.join("user.js"),
        "user_pref(\"toolkit.legacyUserProfileCustomizations.stylesheets\", true);\n\
         user_pref(\"browser.tabs.inTitlebar\", 0);\n"
            .as_bytes(),
    )?;

    ensure_taskbar_icon(cfg, &tab_dir, &target.taskbar_tab_id);
    Ok(())
}

#[cfg(windows)]
fn write_file(path: &Path, bytes: &[u8]) -> Result<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    std::fs::write(path, bytes).with_context(|| format!("写入失败：{}", path.display()))
}

/// Firefox 打开 Taskbar Tab 时读 `<profile>/taskbartabs/icons/<id>.ico` 作窗口图标。
#[cfg(windows)]
fn ensure_taskbar_icon(cfg: &TrayConfig, tab_dir: &Path, id: &str) {
    let icons = tab_dir.join("icons");
    let target = icons.join(format!("{id}.ico"));
    if std::fs::metadata(&target).map(|m| m.len()).unwrap_or(0) > 0 {
        return;
    }
    if let Err(e) = std::fs::create_dir_all(&icons) {
        logger::debug(format!("创建图标目录失败：{e}"));
        return;
    }

    for src in icon_candidates(cfg) {
        match ico_bytes(&src) {
            Ok(bytes) => match std::fs::write(&target, bytes) {
                Ok(()) => {
                    logger::info(format!("Taskbar Tab 图标：{}", src.display()));
                    return;
                }
                Err(e) => logger::debug(format!("写入图标失败：{e}")),
            },
            Err(e) => logger::debug(format!("图标不可用（{}）：{e}", src.display())),
        }
    }
    logger::debug("没有可用图标，Taskbar Tab 使用默认窗口图标");
}

#[cfg(windows)]
fn icon_candidates(cfg: &TrayConfig) -> Vec<PathBuf> {
    let mut list = Vec::new();
    if !cfg.app.icon_file.trim().is_empty() {
        let icon = cfg.resolve(&cfg.app.icon_file);
        list.push(icon.with_extension("ico"));
        list.push(icon);
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            list.push(dir.join("assets").join("icon.ico"));
            list.push(dir.join("icon.ico"));
        }
    }
    list.push(cfg.base_dir.join("assets").join("icon.ico"));
    list
}

#[cfg(windows)]
fn ico_bytes(path: &Path) -> Result<Vec<u8>> {
    let ext = path
        .extension()
        .map(|e| e.to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default();
    match ext.as_str() {
        "ico" => std::fs::read(path).with_context(|| format!("读取图标失败：{}", path.display())),
        "png" => png_to_ico(path),
        _ => bail!("不支持的图标格式 .{ext}"),
    }
}

/// PNG → 单张 256×256 PNG 压缩的 ICO（Windows Vista 起支持 PNG 条目）。
#[cfg(windows)]
fn png_to_ico(path: &Path) -> Result<Vec<u8>> {
    let file = std::io::BufReader::new(std::fs::File::open(path)?);
    let mut decoder = png::Decoder::new(file);
    decoder.set_transformations(png::Transformations::normalize_to_color8());
    let mut reader = decoder.read_info()?;
    let buf_size = reader
        .output_buffer_size()
        .ok_or_else(|| anyhow!("PNG 尺寸过大"))?;
    let mut buf = vec![0u8; buf_size];
    let info = reader.next_frame(&mut buf)?;
    let (w, h) = (info.width, info.height);
    if w == 0 || h == 0 {
        bail!("PNG 尺寸为 0");
    }
    let pixels = &buf[..info.buffer_size()];

    let rgba: Vec<u8> = match info.color_type {
        png::ColorType::Rgba => pixels.to_vec(),
        png::ColorType::Rgb => pixels
            .chunks_exact(3)
            .flat_map(|c| [c[0], c[1], c[2], 255])
            .collect(),
        png::ColorType::Grayscale => pixels.iter().flat_map(|&g| [g, g, g, 255]).collect(),
        png::ColorType::GrayscaleAlpha => pixels
            .chunks_exact(2)
            .flat_map(|c| [c[0], c[0], c[0], c[1]])
            .collect(),
        png::ColorType::Indexed => bail!("调色板 PNG 未被展开"),
    };

    // 最近邻缩放到 256×256（ICO 单条目的尺寸上限）
    const SIZE: u32 = 256;
    let mut scaled = vec![0u8; (SIZE * SIZE * 4) as usize];
    for y in 0..SIZE {
        for x in 0..SIZE {
            let sx = (x as u64 * w as u64 / SIZE as u64) as u32;
            let sy = (y as u64 * h as u64 / SIZE as u64) as u32;
            let src = ((sy.min(h - 1) * w + sx.min(w - 1)) * 4) as usize;
            let dst = ((y * SIZE + x) * 4) as usize;
            scaled[dst..dst + 4].copy_from_slice(&rgba[src..src + 4]);
        }
    }

    let mut png_bytes = Vec::new();
    {
        let mut encoder = png::Encoder::new(&mut png_bytes, SIZE, SIZE);
        encoder.set_color(png::ColorType::Rgba);
        encoder.set_depth(png::BitDepth::Eight);
        let mut writer = encoder.write_header()?;
        writer.write_image_data(&scaled)?;
    }

    let mut out = Vec::with_capacity(png_bytes.len() + 22);
    out.extend_from_slice(&[0, 0, 1, 0, 1, 0]); // 保留位、类型=1（图标）、条目数=1
    out.push(0); // 宽 0 表示 256
    out.push(0); // 高 0 表示 256
    out.push(0); // 调色板色数
    out.push(0); // 保留
    out.extend_from_slice(&1u16.to_le_bytes()); // color planes
    out.extend_from_slice(&32u16.to_le_bytes()); // bits per pixel
    out.extend_from_slice(&(png_bytes.len() as u32).to_le_bytes());
    out.extend_from_slice(&22u32.to_le_bytes()); // 图像数据偏移
    out.extend_from_slice(&png_bytes);
    Ok(out)
}

#[cfg_attr(not(windows), allow(dead_code))]
fn host_of(url: &str) -> Option<String> {
    let rest = url
        .strip_prefix("http://")
        .or_else(|| url.strip_prefix("https://"))
        .or_else(|| url.strip_prefix("HTTP://"))
        .or_else(|| url.strip_prefix("HTTPS://"))?;
    let authority = rest.split('/').next()?;
    let host = authority.split(':').next()?;
    if host.is_empty() {
        None
    } else {
        Some(host.to_string())
    }
}

/// 由种子稳定派生 UUID v4。
///
/// Firefox 会校验 UUID 的版本位和 variant 位，不合规直接判为无效标识：
/// 版本位必须是 4，第四段首位必须是 8/9/a/b。这里用两轮 FNV-1a 取 16 字节，
/// 再改写版本与 variant 位——同一 App.Id 每次得到同一个 id，不同实例互不冲突。
#[cfg_attr(not(windows), allow(dead_code))]
fn stable_uuid(seed: &str) -> String {
    fn fnv1a(bytes: &[u8]) -> u64 {
        let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
        for &b in bytes {
            hash ^= b as u64;
            hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
        }
        hash
    }

    let mut b = [0u8; 16];
    b[..8].copy_from_slice(&fnv1a(seed.as_bytes()).to_le_bytes());
    let salted = format!("{seed}\u{1}");
    b[8..].copy_from_slice(&fnv1a(salted.as_bytes()).to_le_bytes());
    b[6] = (b[6] & 0x0F) | 0x40;
    b[8] = (b[8] & 0x3F) | 0x80;

    let hex: String = b.iter().map(|x| format!("{x:02x}")).collect();
    format!(
        "{}-{}-{}-{}-{}",
        &hex[0..8],
        &hex[8..12],
        &hex[12..16],
        &hex[16..20],
        &hex[20..32]
    )
}

// ===== 缓存清理 =====

/// 清缓存的结果，决定给用户什么提示。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CacheOutcome {
    /// 删掉了本实例的独占 profile 目录
    Removed,
    /// 目录本来就不存在（或删不掉），没有可清的东西
    Nothing,
    /// 本次走系统默认浏览器：数据归用户自己的浏览器，程序不碰，只提示手动清理
    SystemBrowser,
}

/// 关闭本实例的浏览器进程（尽力而为）并删除独占 profile。
/// Mode=Default 时直接跳过：默认浏览器没有本程序创建的 profile，缓存也不该由程序删。
pub fn clear_cache(cfg: &TrayConfig) -> CacheOutcome {
    if wants_default(cfg) {
        logger::info("当前用系统默认浏览器打开，跳过清除缓存");
        return CacheOutcome::SystemBrowser;
    }
    let target = resolve(cfg);
    if target.family == Family::System || target.marker.is_empty() {
        logger::info("系统默认浏览器没有独立 profile，无需清缓存");
        return CacheOutcome::SystemBrowser;
    }
    if !target.profile_dir.exists() {
        return CacheOutcome::Nothing;
    }
    kill_matching(&target.marker);
    if remove_dir_retry(&target.profile_dir, 6) {
        CacheOutcome::Removed
    } else {
        CacheOutcome::Nothing
    }
}

fn remove_dir_retry(dir: &Path, attempts: usize) -> bool {
    for i in 0..attempts {
        match std::fs::remove_dir_all(dir) {
            Ok(()) => {
                logger::info(format!("已清除缓存目录 {}", dir.display()));
                return true;
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return false,
            Err(e) => {
                if i + 1 == attempts {
                    logger::warn(format!("清除缓存失败（窗口可能仍在运行）：{e}"));
                } else {
                    std::thread::sleep(std::time::Duration::from_millis(300));
                }
            }
        }
    }
    false
}

/// 只结束命令行里带着本实例标记的浏览器进程，不碰用户自己的浏览器。
#[cfg(windows)]
fn kill_matching(marker: &str) {
    let escaped = marker.replace('\'', "''");
    let script = format!(
        "Get-CimInstance Win32_Process | Where-Object {{ $_.CommandLine -like '*{escaped}*' }} | ForEach-Object {{ $_.ProcessId }}"
    );
    let mut cmd = Command::new("powershell");
    cmd.args(["-NoProfile", "-NonInteractive", "-Command", &script])
        .stdin(Stdio::null());
    configure_background(&mut cmd);
    let out = match cmd.output() {
        Ok(o) => o,
        Err(e) => {
            logger::warn(format!(
                "无法查询进程命令行（{e}），正在使用的 profile 可能删不掉"
            ));
            return;
        }
    };
    let mut killed = 0;
    for token in String::from_utf8_lossy(&out.stdout).split_whitespace() {
        if !token.chars().all(|c| c.is_ascii_digit()) {
            continue;
        }
        let mut kill = Command::new("taskkill");
        kill.args(["/PID", token, "/F"]).stdin(Stdio::null());
        configure_background(&mut kill);
        if kill.output().map(|o| o.status.success()).unwrap_or(false) {
            killed += 1;
        }
    }
    if killed > 0 {
        logger::info(format!("已关闭 {killed} 个本实例的浏览器进程"));
    }
}

#[cfg(unix)]
fn kill_matching(marker: &str) {
    let out = Command::new("pgrep").args(["-f", marker]).output();
    let Ok(out) = out else { return };
    let mut killed = 0;
    for token in String::from_utf8_lossy(&out.stdout).split_whitespace() {
        if !token.chars().all(|c| c.is_ascii_digit()) {
            continue;
        }
        if Command::new("kill")
            .args(["-TERM", token])
            .output()
            .map(|o| o.status.success())
            .unwrap_or(false)
        {
            killed += 1;
        }
    }
    if killed > 0 {
        logger::info(format!("已关闭 {killed} 个本实例的浏览器进程"));
    }
}

#[cfg(not(any(windows, unix)))]
fn kill_matching(_marker: &str) {}

// ===== 系统默认浏览器 =====

#[cfg(windows)]
#[link(name = "shell32")]
extern "system" {
    fn ShellExecuteW(
        hwnd: *mut std::ffi::c_void,
        operation: *const u16,
        file: *const u16,
        parameters: *const u16,
        directory: *const u16,
        show_cmd: i32,
    ) -> isize;
}

#[cfg(windows)]
fn platform_open(url: &str) -> Result<()> {
    use std::os::windows::ffi::OsStrExt;
    // 不用 `cmd /C start`：URL 里的 `&` 会被当成命令分隔符截断。
    let file: Vec<u16> = std::ffi::OsStr::new(url)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    const SW_SHOW: i32 = 5;
    let ret = unsafe {
        ShellExecuteW(
            std::ptr::null_mut(),
            std::ptr::null(),
            file.as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            SW_SHOW,
        )
    };
    if ret > 32 {
        Ok(())
    } else {
        bail!("ShellExecuteW 打开默认浏览器失败 (code={ret})")
    }
}

#[cfg(target_os = "macos")]
fn platform_open(url: &str) -> Result<()> {
    Command::new("open")
        .arg(url)
        .spawn()
        .map(|_| ())
        .map_err(|e| anyhow!("执行 open 失败：{e}"))
}

#[cfg(all(unix, not(target_os = "macos")))]
fn platform_open(url: &str) -> Result<()> {
    for program in ["xdg-open", "gio", "gnome-open", "kde-open", "wslview"] {
        let mut cmd = Command::new(program);
        if program == "gio" {
            cmd.arg("open");
        }
        cmd.arg(url)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null());
        if cmd.spawn().is_ok() {
            return Ok(());
        }
    }
    bail!("找不到可用的默认浏览器命令 (xdg-open / gio / ...)")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pwa_args_contain_app_url_and_profile() {
        let cfg: TrayConfig =
            serde_json::from_str(r#"{"App":{"Id":"demo","Browser":{"AppId":"anytray-demo"}}}"#)
                .unwrap();
        let target = build_target(
            &cfg,
            Family::Chromium,
            "Edge".into(),
            PathBuf::from("C:/edge/msedge.exe"),
        );
        let args = chromium_args(&cfg, &target, "http://127.0.0.1:53080/?token=a&b=c");
        assert!(args[0].contains("?token=a&b=c"));
        assert!(args.contains(&"--app-id=anytray-demo".to_string()));
        assert!(args.iter().any(|a| a.starts_with("--user-data-dir=")));
        assert_eq!(target.marker, "--app-id=anytray-demo");
    }

    #[test]
    fn firefox_args_use_taskbar_tab_and_profile() {
        let cfg: TrayConfig = serde_json::from_str(r#"{"App":{"Id":"demo"}}"#).unwrap();
        let target = build_target(
            &cfg,
            Family::Firefox,
            "Firefox".into(),
            PathBuf::from("C:/ff/firefox.exe"),
        );
        let args = firefox_args(&cfg, &target, "http://127.0.0.1:53080/");
        assert_eq!(args[0], "-taskbar-tab");
        assert_eq!(args[1], target.taskbar_tab_id);
        assert_eq!(args[2], "-new-window");
        assert!(args.contains(&"-profile".to_string()));
        assert!(target.marker.starts_with("-taskbar-tab "));
        assert!(target
            .profile_dir
            .to_string_lossy()
            .contains("demo-firefox"));
    }

    #[test]
    fn taskbar_tab_id_is_valid_uuid_v4() {
        let id = stable_uuid("RustAnyTray/taskbartab/anytray-demo");
        assert_eq!(id.len(), 36);
        assert_eq!(&id[14..15], "4", "版本位必须是 4：{id}");
        let variant = &id[19..20];
        assert!(
            matches!(variant, "8" | "9" | "a" | "b"),
            "variant 位必须是 8/9/a/b：{id}"
        );
        assert_eq!(id, stable_uuid("RustAnyTray/taskbartab/anytray-demo"));
        assert_ne!(id, stable_uuid("RustAnyTray/taskbartab/other"));
    }

    #[test]
    fn mode_none_keeps_browser_closed() {
        let cfg: TrayConfig =
            serde_json::from_str(r#"{"App":{"Id":"demo","Browser":{"Mode":"None"}}}"#).unwrap();
        assert!(!should_open(&cfg));
        let cfg: TrayConfig =
            serde_json::from_str(r#"{"App":{"Id":"demo","Browser":{"Mode":"Default"}}}"#)
                .unwrap();
        assert!(should_open(&cfg));
        assert!(wants_default(&cfg));
    }

    #[test]
    fn host_extraction() {
        assert_eq!(
            host_of("http://127.0.0.1:53080/x?y=1"),
            Some("127.0.0.1".into())
        );
        assert_eq!(host_of("https://example.com"), Some("example.com".into()));
    }
}
