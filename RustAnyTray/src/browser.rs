//! Browser discovery and Chromium --app window / system-default fallback.

use crate::config::{split_args, TrayConfig};
use crate::logger;
#[allow(unused_imports)]
use anyhow::anyhow;
use anyhow::{bail, Result};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Edge,
    Chrome,
    Chromium,
}

impl Kind {
    fn label(self) -> &'static str {
        match self {
            Kind::Edge => "Microsoft Edge",
            Kind::Chrome => "Google Chrome",
            Kind::Chromium => "Chromium",
        }
    }
}

#[derive(Debug, Clone)]
pub struct Browser {
    pub kind: Kind,
    pub path: PathBuf,
    pub label: String,
}

pub fn should_open(cfg: &TrayConfig) -> bool {
    !matches!(cfg.app.browser.mode.trim().to_ascii_lowercase().as_str(), "none")
}

pub fn find(cfg: &TrayConfig) -> Option<Browser> {
    for pref in ["edge", "chrome", "chromium"] {
        let kind = match pref {
            "edge" => Kind::Edge,
            "chrome" => Kind::Chrome,
            _ => Kind::Chromium,
        };
        if let Some(path) = first_existing(kind, cfg) {
            return Some(Browser {
                kind,
                path,
                label: kind.label().into(),
            });
        }
    }
    None
}

fn first_existing(kind: Kind, cfg: &TrayConfig) -> Option<PathBuf> {
    candidates(kind, cfg).into_iter().find(|p| p.is_file())
}

pub fn build_pwa_args(cfg: &TrayConfig, url: &str, kind: Kind, profile: &Path) -> Vec<String> {
    let mut args = vec![format!("--app={url}")];
    args.push(format!("--user-data-dir={}", profile.display()));
    // --app-id is an Edge-specific trick from DshTray; Chrome ignores it.
    if kind == Kind::Edge {
        args.push(format!("--app-id={}", cfg.app_id()));
    }
    args.push("--no-first-run".into());
    args.push("--no-default-browser-check".into());
    args.extend(split_args(&cfg.app.browser.extra_args));
    args
}

/// Open the app window. Returns the launched Chromium process when available.
pub fn open(cfg: &TrayConfig, url: &str) -> Result<Option<Child>> {
    if !should_open(cfg) {
        logger::info("Browser.Mode=None，不打开界面");
        return Ok(None);
    }
    if matches!(cfg.app.browser.mode.trim().to_ascii_lowercase().as_str(), "default") {
        open_default(url)?;
        return Ok(None);
    }

    if let Some(browser) = find(cfg) {
        let profile = cfg.profile_dir();
        if let Err(e) = std::fs::create_dir_all(&profile) {
            logger::warn(format!("创建 profile 目录失败: {e}"));
        }
        let args = build_pwa_args(cfg, url, browser.kind, &profile);
        logger::info(format!(
            "使用 {} 打开应用窗口: {}",
            browser.label,
            browser.path.display()
        ));
        let result = Command::new(&browser.path)
            .args(&args)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn();
        match result {
            Ok(child) => return Ok(Some(child)),
            Err(e) => logger::warn(format!("启动 {} 失败: {e}，回落默认浏览器", browser.label)),
        }
    }
    logger::info("未找到 Edge/Chrome/Chromium，回落系统默认浏览器");
    open_default(url)?;
    Ok(None)
}

pub fn open_default(url: &str) -> Result<()> {
    platform_open(url)
}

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
    // Never use `cmd /C start`: `&` in `?token=...&x=y` would be parsed as a
    // command separator and the URL would be truncated.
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
        .map_err(|e| anyhow!("执行 open 失败: {e}"))?;
    Ok(())
}

#[cfg(all(unix, not(target_os = "macos")))]
fn platform_open(url: &str) -> Result<()> {
    for program in ["xdg-open", "gio", "gnome-open", "kde-open", "wslview"] {
        let mut cmd = Command::new(program);
        if program == "gio" {
            cmd.arg("open");
        }
        cmd.arg(url);
        if cmd.spawn().is_ok() {
            return Ok(());
        }
    }
    bail!("找不到可用的默认浏览器命令 (xdg-open / gio / ...)")
}

fn candidates(kind: Kind, cfg: &TrayConfig) -> Vec<PathBuf> {
    let mut list = Vec::new();
    #[cfg(windows)]
    {
        for base in windows_bases() {
            for rel in windows_rels(kind) {
                list.push(base.join(rel));
            }
        }
    }
    #[cfg(target_os = "macos")]
    {
        let mut roots = vec![PathBuf::from("/Applications")];
        if let Some(home) = dirs::home_dir() {
            roots.push(home.join("Applications"));
        }
        for root in roots {
            for rel in macos_rels(kind) {
                list.push(root.join(rel));
            }
        }
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        for raw in linux_fixed_paths(kind) {
            list.push(PathBuf::from(raw));
        }
    }
    for name in exe_names(kind) {
        if let Some(path) = which(name) {
            list.push(path);
        }
    }
    // Optional: config-relative explicit path via Settings/App extras is not
    // part of the AnyTray schema; AppId/profile are the isolation knobs.
    let _ = cfg;
    list
}

#[cfg(windows)]
fn windows_bases() -> Vec<PathBuf> {
    ["ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA"]
        .iter()
        .filter_map(|key| std::env::var_os(key).map(PathBuf::from))
        .collect()
}

#[cfg(windows)]
fn windows_rels(kind: Kind) -> &'static [&'static str] {
    match kind {
        Kind::Edge => &[
            r"Microsoft\Edge\Application\msedge.exe",
            r"Microsoft\Edge Beta\Application\msedge.exe",
            r"Microsoft\Edge SxS\Application\msedge.exe",
        ],
        Kind::Chrome => &[
            r"Google\Chrome\Application\chrome.exe",
            r"Google\Chrome Beta\Application\chrome.exe",
        ],
        Kind::Chromium => &[r"Chromium\Application\chrome.exe"],
    }
}

#[cfg(target_os = "macos")]
fn macos_rels(kind: Kind) -> &'static [&'static str] {
    match kind {
        Kind::Edge => &["Microsoft Edge.app/Contents/MacOS/Microsoft Edge"],
        Kind::Chrome => &["Google Chrome.app/Contents/MacOS/Google Chrome"],
        Kind::Chromium => &["Chromium.app/Contents/MacOS/Chromium"],
    }
}

#[cfg(all(unix, not(target_os = "macos")))]
fn linux_fixed_paths(kind: Kind) -> &'static [&'static str] {
    match kind {
        Kind::Edge => &[
            "/opt/microsoft/msedge/microsoft-edge",
            "/usr/bin/microsoft-edge-stable",
        ],
        Kind::Chrome => &[
            "/opt/google/chrome/chrome",
            "/usr/bin/google-chrome-stable",
        ],
        Kind::Chromium => &["/usr/bin/chromium", "/snap/bin/chromium"],
    }
}

fn exe_names(kind: Kind) -> &'static [&'static str] {
    match kind {
        Kind::Edge => &[
            "microsoft-edge-stable",
            "microsoft-edge",
            "msedge",
            "msedge.exe",
        ],
        Kind::Chrome => &["google-chrome-stable", "google-chrome", "chrome", "chrome.exe"],
        Kind::Chromium => &["chromium-browser", "chromium", "chrome.exe"],
    }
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

/// Clear the per-app Chromium profile (cache).
pub fn clear_cache(cfg: &TrayConfig) -> bool {
    let dir = cfg.profile_dir();
    match std::fs::remove_dir_all(&dir) {
        Ok(()) => {
            logger::info(format!("已清除缓存目录 {}", dir.display()));
            true
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
        Err(e) => {
            logger::warn(format!("清除缓存失败（窗口可能仍在运行）: {e}"));
            false
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pwa_args_contain_app_url_and_profile() {
        let cfg: TrayConfig = serde_json::from_str(
            r#"{"App":{"Id":"demo","Browser":{"AppId":"anytray-demo"}}}"#,
        )
        .unwrap();
        let args = build_pwa_args(
            &cfg,
            "http://127.0.0.1:53080/?token=a&b=c",
            Kind::Edge,
            Path::new("C:/tmp/profile"),
        );
        assert!(args[0].contains("?token=a&b=c"));
        assert!(args.iter().any(|a| a.starts_with("--user-data-dir=")));
        assert!(args.contains(&"--app-id=anytray-demo".to_string()));
    }
}
