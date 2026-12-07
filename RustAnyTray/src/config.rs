//! AnyTray-compatible JSON configuration.
//!
//! The schema intentionally mirrors the C# AnyTray config (PascalCase keys) so
//! an existing `AnyTray.json` works unchanged on Windows/Linux/macOS.

use anyhow::{bail, Context, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::path::{Path, PathBuf};

pub const DEFAULT_URL_REGEX: &str = r"http://127\.0\.0\.1:[^\s]+";

fn default_id() -> String {
    "app".into()
}
fn default_edge_prefix() -> String {
    "anytray-".into()
}
fn default_balloon_ms() -> u64 {
    3000
}
fn default_true() -> bool {
    true
}
fn default_cmd() -> String {
    "cmd".into()
}
fn default_url_source() -> String {
    "Console".into()
}
fn default_url_regex() -> String {
    DEFAULT_URL_REGEX.into()
}
fn default_hook_timeout() -> u64 {
    15000
}
fn default_browser_mode() -> String {
    "App".into()
}
fn default_ready_mode() -> String {
    "Console".into()
}
fn default_ready_timeout() -> u64 {
    30000
}
fn default_poll_interval() -> u64 {
    250
}
fn default_delay() -> u64 {
    3000
}
fn default_on_timeout() -> String {
    "Open".into()
}
fn default_log_level() -> String {
    "Information".into()
}
fn default_log_dir() -> String {
    "logs".into()
}
fn default_log_size_mb() -> u64 {
    3
}
fn default_log_retain() -> usize {
    3
}

/// Root config. One config file == one instance == one WebApp.
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default, deny_unknown_fields)]
pub struct TrayConfig {
    pub settings: Settings,
    pub app: AppConfig,
    #[serde(skip)]
    pub config_path: PathBuf,
    #[serde(skip)]
    pub base_dir: PathBuf,
    #[serde(skip)]
    pub data_dir: PathBuf,
}

impl Default for TrayConfig {
    fn default() -> Self {
        Self {
            settings: Settings::default(),
            app: AppConfig::default(),
            config_path: PathBuf::new(),
            base_dir: PathBuf::new(),
            data_dir: PathBuf::new(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct Settings {
    /// Legacy mutex name. Used as the instance lock filename when set.
    pub mutex_name: String,
    /// Legacy pipe name. Used as the control-file name when set.
    pub pipe_name: String,
    pub edge_app_id_prefix: String,
    pub balloon_tip_ms: u64,
    pub watch_config_file: bool,
    /// File log settings; defaults match the C# AnyTray (3 MB x 3 files).
    pub logging: LogConfig,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            mutex_name: String::new(),
            pipe_name: String::new(),
            edge_app_id_prefix: default_edge_prefix(),
            balloon_tip_ms: default_balloon_ms(),
            watch_config_file: default_true(),
            logging: LogConfig::default(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct LogConfig {
    pub enabled: bool,
    /// Verbose / Debug / Information / Warning / Error / Fatal
    pub level: String,
    /// Log directory, relative to the config file or absolute.
    pub directory: String,
    /// Log file name; empty means `<App.Id>.log`.
    pub file_name: String,
    /// Size cap of a single file in MB; when reached the file is rolled.
    // C# AnyTray writes `FileSizeLimitMB`, which serde's PascalCase would spell
    // `FileSizeLimitMb`, so the key needs an explicit rename.
    #[serde(rename = "FileSizeLimitMB")]
    pub file_size_limit_mb: u64,
    /// How many files to keep (including the current one).
    pub retained_file_count: usize,
}

impl Default for LogConfig {
    fn default() -> Self {
        Self {
            enabled: default_true(),
            level: default_log_level(),
            directory: default_log_dir(),
            file_name: String::new(),
            file_size_limit_mb: default_log_size_mb(),
            retained_file_count: default_log_retain(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct AppConfig {
    pub id: String,
    pub name: String,
    pub icon_file: String,
    pub auto_start: bool,
    pub service: ServiceConfig,
    pub browser: BrowserConfig,
}

impl Default for AppConfig {
    fn default() -> Self {
        Self {
            id: default_id(),
            name: String::new(),
            icon_file: String::new(),
            auto_start: false,
            service: ServiceConfig::default(),
            browser: BrowserConfig::default(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct ServiceConfig {
    pub file_name: String,
    pub arguments: String,
    pub working_directory: String,
    pub create_no_window: bool,
    pub port: u16,
    /// Console | Hook | Fixed | None
    pub url_source: String,
    pub url_regex: String,
    pub url_fixed: String,
    pub url_hook: HookConfig,
    /// Service readiness gate: decides *when* the window may be opened.
    pub ready: ReadyConfig,
    /// Optional cross-platform enhancement: run through cmd /C or sh -c.
    pub shell: bool,
}

impl Default for ServiceConfig {
    fn default() -> Self {
        Self {
            file_name: default_cmd(),
            arguments: String::new(),
            working_directory: String::new(),
            create_no_window: default_true(),
            port: 0,
            url_source: default_url_source(),
            url_regex: default_url_regex(),
            url_fixed: String::new(),
            url_hook: HookConfig::default(),
            ready: ReadyConfig::default(),
            shell: false,
        }
    }
}

/// 服务就绪判定（与 C# AnyTray 同名字段、同语义）。
///
/// URL 发现解决「打开哪个地址」，这里解决「什么时候可以打开」：进程刚起来、
/// socket 还没 bind 时开窗，应用窗口没有地址栏可刷新，用户只能看到错误页。
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct ReadyConfig {
    /// Console | Port | Http | Delay | None
    pub mode: String,
    /// 就绪标记正则，任一命中即就绪；JSON 里可写字符串或字符串数组。
    #[serde(default)]
    pub regex: StringOrArray,
    /// Http 模式的探测地址，可含 {Port}；留空用它 http://127.0.0.1:{Port}/
    pub http_url: String,
    pub timeout_ms: u64,
    pub poll_interval_ms: u64,
    pub delay_ms: u64,
    /// Open | Warn | Stop
    pub on_timeout: String,
}

impl Default for ReadyConfig {
    fn default() -> Self {
        Self {
            mode: default_ready_mode(),
            regex: StringOrArray::default(),
            http_url: String::new(),
            timeout_ms: default_ready_timeout(),
            poll_interval_ms: default_poll_interval(),
            delay_ms: default_delay(),
            on_timeout: default_on_timeout(),
        }
    }
}

impl ReadyConfig {
    pub fn patterns(&self) -> Vec<String> {
        self.regex
            .list()
            .into_iter()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect()
    }
}

/// 让 `Regex` 字段既能写 `"Regex": "Application started"` 也能写数组，
/// 与 C# 的 StringOrArrayConverter 行为一致。
#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(untagged)]
pub enum StringOrArray {
    One(String),
    Many(Vec<String>),
}

impl Default for StringOrArray {
    fn default() -> Self {
        StringOrArray::Many(Vec::new())
    }
}

impl StringOrArray {
    pub fn list(&self) -> Vec<String> {
        match self {
            StringOrArray::One(s) => {
                if s.trim().is_empty() {
                    Vec::new()
                } else {
                    vec![s.clone()]
                }
            }
            StringOrArray::Many(items) => items.clone(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct HookConfig {
    pub script_file: String,
    pub script: String,
    pub timeout_ms: u64,
}

impl Default for HookConfig {
    fn default() -> Self {
        Self {
            script_file: String::new(),
            script: String::new(),
            timeout_ms: default_hook_timeout(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, PartialEq)]
#[serde(rename_all = "PascalCase", default)]
pub struct BrowserConfig {
    /// App | Default | None（兼容旧值 EdgePwa，等价于 App + Kind=Edge）
    pub mode: String,
    /// Edge | Chrome | Chromium | Brave | Vivaldi | Opera | Firefox | System | Custom，留空自动探测
    pub kind: String,
    /// Kind=Custom 时的浏览器 exe 完整路径
    pub exe_path: String,
    /// 独立 profile 的根目录，留空用 %LOCALAPPDATA%\rustanytray\Profiles
    pub profile_dir: String,
    pub app_id: String,
    pub start_url: String,
    pub extra_args: String,
}

impl Default for BrowserConfig {
    fn default() -> Self {
        Self {
            mode: default_browser_mode(),
            kind: String::new(),
            exe_path: String::new(),
            profile_dir: String::new(),
            app_id: String::new(),
            start_url: String::new(),
            extra_args: String::new(),
        }
    }
}

impl BrowserConfig {
    /// 旧配置里的 EdgePwa / ChromePwa / ChromiumPwa 都视为「应用窗口 + 对应浏览器」。
    pub fn legacy_kind(&self) -> Option<&'static str> {
        match self.mode.trim().to_ascii_lowercase().as_str() {
            "edgepwa" => Some("Edge"),
            "chromepwa" => Some("Chrome"),
            "chromiumpwa" => Some("Chromium"),
            _ => None,
        }
    }
}

impl TrayConfig {
    pub fn load(path: &Path) -> Result<Self> {
        let text = std::fs::read_to_string(path)
            .with_context(|| format!("读取配置文件失败: {}", path.display()))?;
        let mut value: Value = serde_json::from_str(&text)
            .with_context(|| format!("JSON 解析失败: {}", path.display()))?;
        strip_comment_keys(&mut value);
        let mut cfg: TrayConfig = serde_json::from_value(value)
            .with_context(|| format!("配置字段校验失败: {}", path.display()))?;
        let canonical = path.canonicalize().unwrap_or_else(|_| path.to_path_buf());
        cfg.config_path = canonical.clone();
        cfg.base_dir = canonical
            .parent()
            .map(|p| p.to_path_buf())
            .unwrap_or_else(|| PathBuf::from("."));
        cfg.data_dir = dirs::data_local_dir()
            .unwrap_or_else(std::env::temp_dir)
            .join("rustanytray")
            .join(sanitize(&cfg.app.id));
        cfg.validate()?;
        Ok(cfg)
    }

    fn validate(&self) -> Result<()> {
        if self.app.id.trim().is_empty() {
            bail!("App.Id 不能为空");
        }
        if !self
            .app
            .id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.'))
        {
            bail!("App.Id 只能包含 A-Z a-z 0-9 . _ -，当前为 {:?}", self.app.id);
        }
        // A missing/broken icon is tolerated: the tray falls back to a built-in
        // icon instead of blocking startup (same behaviour as AnyTray).
        let source = self.app.service.url_source.trim().to_ascii_lowercase();
        if !matches!(source.as_str(), "console" | "hook" | "fixed" | "none") {
            bail!("Service.UrlSource 必须是 Console / Hook / Fixed / None，当前为 {:?}", self.app.service.url_source);
        }
        if source == "hook" {
            let hook = &self.app.service.url_hook;
            if hook.script.trim().is_empty() && hook.script_file.trim().is_empty() {
                bail!("UrlSource=Hook 时必须配置 UrlHook.Script 或 UrlHook.ScriptFile");
            }
            if !hook.script_file.trim().is_empty() && !self.resolve(&hook.script_file).is_file() {
                bail!("UrlHook.ScriptFile 不存在: {}", self.resolve(&hook.script_file).display());
            }
        }
        let mode = self.app.browser.mode.trim().to_ascii_lowercase();
        if !matches!(
            mode.as_str(),
            "app"
                | "edgepwa"
                | "chromepwa"
                | "chromiumpwa"
                | "pwa"
                | "edge"
                | "default"
                | "none"
        ) {
            bail!(
                "Browser.Mode 必须是 App / Default / None（兼容 EdgePwa 等旧值），当前为 {:?}",
                self.app.browser.mode
            );
        }
        let ready = self.app.service.ready.mode.trim().to_ascii_lowercase();
        if !matches!(ready.as_str(), "console" | "port" | "http" | "delay" | "none") {
            bail!(
                "Service.Ready.Mode 必须是 Console / Port / Http / Delay / None，当前为 {:?}",
                self.app.service.ready.mode
            );
        }
        let policy = self.app.service.ready.on_timeout.trim().to_ascii_lowercase();
        if !matches!(policy.as_str(), "open" | "warn" | "stop") {
            bail!(
                "Service.Ready.OnTimeout 必须是 Open / Warn / Stop，当前为 {:?}",
                self.app.service.ready.on_timeout
            );
        }
        Ok(())
    }

    /// Resolve a config-relative path. `~` expands to the user home directory.
    pub fn resolve(&self, s: &str) -> PathBuf {
        let p = PathBuf::from(expand_home(s));
        if p.is_absolute() {
            p
        } else {
            self.base_dir.join(p)
        }
    }

    pub fn display_name(&self) -> &str {
        if self.app.name.trim().is_empty() {
            &self.app.id
        } else {
            &self.app.name
        }
    }

    pub fn app_id(&self) -> String {
        if !self.app.browser.app_id.trim().is_empty() {
            return self.app.browser.app_id.clone();
        }
        format!("{}{}", self.settings.edge_app_id_prefix, self.app.id)
    }

    /// Root of per-browser profiles: `Browser.ProfileDir`, or
    /// `%LOCALAPPDATA%\rustanytray\Profiles` (Linux/macOS: data dir) by default.
    pub fn profile_root(&self) -> PathBuf {
        let root = self.app.browser.profile_dir.trim();
        if root.is_empty() {
            dirs::data_local_dir()
                .unwrap_or_else(std::env::temp_dir)
                .join("rustanytray")
                .join("Profiles")
        } else {
            self.resolve(root)
        }
    }

    /// 每个浏览器一个独立 profile：`<root>/<AppId>-<浏览器名小写>`。
    pub fn profile_dir_for(&self, browser: &str) -> PathBuf {
        let dir = self
            .profile_root()
            .join(format!("{}-{}", sanitize(&self.app_id()), sanitize(browser).to_ascii_lowercase()));
        // 配置里常用正斜杠；规整成平台原生分隔符，命令行里不出现混合分隔符
        native_path(&dir)
    }

    pub fn log_dir(&self) -> PathBuf {
        let dir = self.settings.logging.directory.trim();
        if dir.is_empty() {
            self.base_dir.join("logs")
        } else {
            self.resolve(dir)
        }
    }

    /// Current log file: `<log_dir>/<App.Id>.log`, rolled files get a `_NNN` suffix.
    pub fn log_file(&self) -> PathBuf {
        let name = self.settings.logging.file_name.trim();
        let file = if name.is_empty() {
            format!("{}.log", sanitize(&self.app.id))
        } else {
            name.to_string()
        };
        let p = PathBuf::from(expand_home(&file));
        if p.is_absolute() {
            p
        } else {
            self.log_dir().join(p)
        }
    }

    /// Single-file size cap in bytes; 0 disables rolling.
    pub fn log_max_bytes(&self) -> u64 {
        self.settings.logging.file_size_limit_mb.max(1) * 1024 * 1024
    }

    /// Files to keep, including the current one.
    pub fn log_retain(&self) -> usize {
        self.settings.logging.retained_file_count.max(1)
    }

    pub fn replace_port(&self, s: &str) -> String {
        s.replace("{Port}", &self.app.service.port.to_string())
            .replace("{port}", &self.app.service.port.to_string())
    }

    pub fn open_url(&self, discovered: &str) -> String {
        if !self.app.browser.start_url.trim().is_empty() {
            return self.replace_port(&self.app.browser.start_url);
        }
        discovered.to_string()
    }

    /// The path used when no argument is supplied: exe-name.json next to the exe.
    pub fn exe_sibling_json() -> PathBuf {
        let exe = std::env::current_exe().unwrap_or_else(|_| PathBuf::from("rustanytray"));
        let dir = exe.parent().unwrap_or_else(|| Path::new("."));
        let stem = exe
            .file_stem()
            .map(|s| s.to_string_lossy().into_owned())
            .unwrap_or_else(|| "rustanytray".into());
        dir.join(format!("{stem}.json"))
    }

    /// Write a usable default template (used only for explicit config paths).
    pub fn create_default(path: &Path) -> Result<()> {
        if let Some(dir) = path.parent() {
            if !dir.as_os_str().is_empty() {
                std::fs::create_dir_all(dir)?;
            }
        }
        let sample = r#"{
  "Settings": {
    "MutexName": "",
    "PipeName": "",
    "EdgeAppIdPrefix": "anytray-",
    "BalloonTipMs": 3000,
    "WatchConfigFile": true,
    "Logging": {
      "Enabled": true,
      "Level": "Information",
      "Directory": "logs",
      "FileName": "",
      "FileSizeLimitMB": 3,
      "RetainedFileCount": 3
    }
  },
  "App": {
    "Id": "dsh",
    "Name": "DeepSeek Harness",
    "IconFile": "",
    "AutoStart": true,
    "Service": {
      "FileName": "cmd",
      "Arguments": "/c dsh web --no-open --port {Port}",
      "WorkingDirectory": "",
      "CreateNoWindow": true,
      "Port": 53080,
      "UrlSource": "Console",
      "UrlRegex": "http://127\\.0\\.0\\.1:[^\\s]+\\?token=[^\\s]+",
      "UrlFixed": "",
      "UrlHook": {
        "ScriptFile": "hooks/dsh_url.js",
        "Script": "",
        "TimeoutMs": 15000
      },
      "Ready": {
        "Mode": "Console",
        "Regex": [
          "Now listening on:",
          "Application started\\. Press Ctrl\\+C to shut down"
        ],
        "HttpUrl": "",
        "TimeoutMs": 30000,
        "PollIntervalMs": 250,
        "DelayMs": 3000,
        "OnTimeout": "Open"
      }
    },
    "Browser": {
      "Mode": "App",
      "Kind": "",
      "ExePath": "",
      "ProfileDir": "",
      "AppId": "",
      "StartUrl": "",
      "ExtraArgs": ""
    }
  }
}
"#;
        std::fs::write(path, sample)
            .with_context(|| format!("写入默认配置模板失败: {}", path.display()))?;
        Ok(())
    }
}

/// Windows 上把路径里的 `/` 统一成 `\`，让命令行和日志里不出现混合分隔符。
pub fn native_path(p: &std::path::Path) -> PathBuf {
    #[cfg(windows)]
    {
        let text = p.to_string_lossy().replace('/', "\\");
        return PathBuf::from(text);
    }
    #[cfg(not(windows))]
    {
        p.to_path_buf()
    }
}

pub fn sanitize(s: &str) -> String {    let mut out = String::new();
    for c in s.chars() {
        if c.is_ascii_alphanumeric() || c == '-' || c == '_' {
            out.push(c);
        } else {
            out.push('_');
        }
    }
    if out.is_empty() {
        "app".into()
    } else {
        out
    }
}

fn expand_home(s: &str) -> String {
    if s == "~" {
        return dirs::home_dir()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned();
    }
    if let Some(rest) = s.strip_prefix("~/").or_else(|| s.strip_prefix("~\\")) {
        if let Some(home) = dirs::home_dir() {
            return home.join(rest).to_string_lossy().into_owned();
        }
    }
    s.to_string()
}

/// Remove every object key starting with `_` so JSON configs can carry comments.
fn strip_comment_keys(v: &mut Value) {
    match v {
        Value::Object(map) => {
            let keys: Vec<String> = map
                .keys()
                .filter(|k| k.starts_with('_'))
                .cloned()
                .collect();
            for key in keys {
                map.remove(&key);
            }
            for child in map.values_mut() {
                strip_comment_keys(child);
            }
        }
        Value::Array(items) => {
            for child in items {
                strip_comment_keys(child);
            }
        }
        _ => {}
    }
}

/// Split a command line into arguments, honouring double quotes.
pub fn split_args(s: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut quoted = false;
    let mut started = false;
    for c in s.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                started = true;
            }
            c if c.is_whitespace() && !quoted => {
                if started {
                    out.push(std::mem::take(&mut cur));
                    started = false;
                }
            }
            _ => {
                cur.push(c);
                started = true;
            }
        }
    }
    if started {
        out.push(cur);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pascal_case_roundtrip_and_defaults() {
        let cfg: TrayConfig = serde_json::from_str(
            r#"{"App":{"Id":"demo","Service":{"Port":53080}}}"#,
        )
        .unwrap();
        assert_eq!(cfg.app.id, "demo");
        assert_eq!(cfg.app.service.port, 53080);
        assert_eq!(cfg.settings.edge_app_id_prefix, "anytray-");
        assert_eq!(cfg.app.browser.mode, "App");
        assert!(cfg.settings.watch_config_file);
        let json = serde_json::to_string(&cfg).unwrap();
        assert!(json.contains("\"App\""));
        assert!(json.contains("\"Id\""));
    }

    #[test]
    fn split_args_handles_quotes() {
        assert_eq!(split_args(r#"a "b c" d"#), vec!["a", "b c", "d"]);
    }

    #[test]
    fn logging_section_matches_csharp_keys() {
        let cfg: TrayConfig = serde_json::from_str(
            r#"{"Settings":{"Logging":{"Enabled":false,"Level":"Warning","Directory":"logs","FileName":"",
                "FileSizeLimitMB":1,"RetainedFileCount":2}}}"#,
        )
        .unwrap();
        assert!(!cfg.settings.logging.enabled);
        assert_eq!(cfg.settings.logging.level, "Warning");
        assert_eq!(cfg.settings.logging.file_size_limit_mb, 1);
        assert_eq!(cfg.settings.logging.retained_file_count, 2);
        // Round-trip keeps the C# spelling so both implementations can share a file.
        let json = serde_json::to_string(&cfg).unwrap();
        assert!(json.contains("\"FileSizeLimitMB\":1"), "{json}");
        assert!(json.contains("\"RetainedFileCount\":2"), "{json}");
    }

    #[test]
    fn exe_sibling_json_uses_exe_stem() {
        let p = TrayConfig::exe_sibling_json();
        assert!(p.file_name().unwrap().to_string_lossy().ends_with(".json"));
    }
}
