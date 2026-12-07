#![cfg_attr(all(windows, not(feature = "console")), windows_subsystem = "windows")]

mod browser;
mod config;
mod instance;
mod logger;
mod process;
mod tray;
mod url;

use anyhow::{bail, Result};
use config::TrayConfig;
use process::ServerProcess;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime};
use url::{UrlResolver, UrlSource};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Command {
    Open,
    ToggleService,
    RestartService,
    ClearCache,
    ReloadConfig,
    About,
    Quit,
}

pub enum UiEvent {
    Status { running: bool },
    Notice { text: String, duration_ms: u64 },
}

#[derive(Default)]
struct Cli {
    config: Option<PathBuf>,
    check: bool,
    no_tray: bool,
    help: bool,
    version: bool,
}

fn main() {
    #[cfg(all(windows, not(feature = "console")))]
    attach_parent_console();

    let code = match run() {
        Ok(()) => 0,
        Err(e) => {
            logger::error(format!("启动失败: {e:#}"));
            eprintln!("错误: {e:#}");
            show_error(&format!("{e:#}"));
            1
        }
    };
    std::process::exit(code);
}

#[cfg(all(windows, not(feature = "console")))]
#[link(name = "kernel32")]
extern "system" {
    fn AttachConsole(process_id: u32) -> i32;
}

/// Best effort: regain the parent console so --help / errors are visible.
#[cfg(all(windows, not(feature = "console")))]
fn attach_parent_console() {
    const ATTACH_PARENT_PROCESS: u32 = 0xFFFF_FFFF;
    unsafe {
        let _ = AttachConsole(ATTACH_PARENT_PROCESS);
    }
}

#[cfg(windows)]
fn show_error(message: &str) {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;

    #[link(name = "user32")]
    extern "system" {
        fn MessageBoxW(
            hwnd: *mut std::ffi::c_void,
            text: *const u16,
            caption: *const u16,
            ty: u32,
        ) -> i32;
    }

    let wide = |s: &str| -> Vec<u16> {
        OsStr::new(s)
            .encode_wide()
            .chain(std::iter::once(0))
            .collect()
    };
    let text = wide(message);
    let caption = wide("RustAnyTray 启动错误");
    unsafe {
        MessageBoxW(ptr::null_mut(), text.as_ptr(), caption.as_ptr(), 0x10);
    }
}

#[cfg(not(windows))]
fn show_error(_message: &str) {}

fn run() -> Result<()> {
    let cli = parse_args()?;
    if cli.help {
        print_help();
        return Ok(());
    }
    if cli.version {
        println!("rustanytray {}", env!("CARGO_PKG_VERSION"));
        return Ok(());
    }

    let (path, explicit) = match cli.config.clone() {
        Some(p) => (p, true),
        None => (TrayConfig::exe_sibling_json(), false),
    };

    if !path.is_file() {
        if explicit {
            // Keep the original AnyTray behaviour for the explicit-path case.
            TrayConfig::create_default(&path)?;
            bail!("未找到配置文件，已生成默认模板：{}（请按实际情况修改后重启）", path.display());
        }
        bail!("未找到配置文件：{}", path.display());
    }

    let cfg = TrayConfig::load(&path)?;
    {
        let lg = &cfg.settings.logging;
        logger::init_ex(
            lg.enabled,
            logger::Level::parse(&lg.level),
            Some(&cfg.log_file()),
            cfg.log_max_bytes(),
            cfg.log_retain(),
        )?;
    }
    logger::info(format!(
        "=== rustanytray {} 启动 ===",
        env!("CARGO_PKG_VERSION")
    ));
    logger::info(format!("配置文件: {}", cfg.config_path.display()));
    if let Some(dir) = cfg.log_file().parent() {
        logger::info(format!("日志目录: {}", dir.display()));
    }

    if cli.check {
        check(&cfg);
        return Ok(());
    }

    let (guard, instance_rx) = match instance::acquire(&cfg)? {
        instance::Outcome::Primary { guard, commands } => (guard, commands),
        instance::Outcome::Secondary { port, message } => {
            logger::info(format!("已通知现有实例 127.0.0.1:{port}: {message}"));
            println!("已通知现有实例: {message}");
            return Ok(());
        }
    };

    let shutdown = Arc::new(AtomicBool::new(false));
    {
        let flag = shutdown.clone();
        let _ = ctrlc::set_handler(move || flag.store(true, Ordering::SeqCst));
    }

    let (cmd_tx, cmd_rx) = channel::<Command>();
    let (ui_tx, ui_rx) = channel::<UiEvent>();
    let (done_tx, done_rx) = channel::<()>();

    if cli.no_tray {
        core_loop(cfg, cmd_rx, instance_rx, ui_tx, shutdown, done_tx)?;
    } else {
        let core_cfg = cfg.clone();
        let quit_tx = cmd_tx.clone();
        let core = std::thread::spawn(move || {
            core_loop(core_cfg, cmd_rx, instance_rx, ui_tx, shutdown, done_tx)
        });
        if let Err(e) = tray::run(&cfg, cmd_tx, ui_rx, done_rx) {
            logger::warn(format!("托盘不可用（{e}），结束核心循环"));
            let _ = quit_tx.send(Command::Quit);
        }
        let _ = core.join();
    }
    drop(guard);
    Ok(())
}

fn parse_args() -> Result<Cli> {
    let mut cli = Cli::default();
    let mut args = std::env::args_os().skip(1);
    while let Some(arg) = args.next() {
        let value = arg.to_string_lossy().into_owned();
        match value.as_str() {
            "--check" => cli.check = true,
            "--no-tray" | "--headless" => cli.no_tray = true,
            "-h" | "--help" => cli.help = true,
            "-V" | "--version" => cli.version = true,
            other if other.starts_with('-') => bail!("未知参数: {other}"),
            _ => {
                if cli.config.is_some() {
                    bail!("只能指定一个配置文件路径");
                }
                cli.config = Some(PathBuf::from(arg));
            }
        }
    }
    Ok(cli)
}

fn check(cfg: &TrayConfig) {
    println!("配置校验通过: {}", cfg.config_path.display());
    println!("应用        : {} ({})", cfg.display_name(), cfg.app.id);
    println!("实例数据    : {}", cfg.data_dir.display());
    println!("服务        : {} {:?}", cfg.app.service.file_name,
        config::split_args(&cfg.app.service.arguments));
    println!("端口        : {}", cfg.app.service.port);
    println!("URL 来源    : {}", cfg.app.service.url_source);
    println!("浏览器模式  : {}", cfg.app.browser.mode);
    println!("PWA 标识    : {}", cfg.app_id());
    println!("Profile     : {}", cfg.profile_dir().display());
    println!("图标        : {}", if cfg.app.icon_file.is_empty() {
        "内置".to_string()
    } else {
        cfg.resolve(&cfg.app.icon_file).display().to_string()
    });
    println!("日志        : {}", cfg.log_file().display());
    println!("日志策略    : {}，单文件 {}MB，最多保留 {} 个",
        if cfg.settings.logging.enabled { "启用" } else { "禁用" },
        cfg.settings.logging.file_size_limit_mb,
        cfg.settings.logging.retained_file_count);
}

fn core_loop(
    cfg: TrayConfig,
    cmd_rx: Receiver<Command>,
    instance_rx: Receiver<String>,
    ui_tx: Sender<UiEvent>,
    shutdown: Arc<AtomicBool>,
    done_tx: Sender<()>,
) -> Result<()> {
    let mut core = Core::new(cfg.clone(), ui_tx, done_tx)?;
    if cfg.app.auto_start {
        core.start_service();
    }

    'running: loop {
        if shutdown.load(Ordering::SeqCst) {
            core.notice("收到退出信号");
            break;
        }

        let mut commands = Vec::new();
        while let Ok(cmd) = cmd_rx.try_recv() {
            commands.push(cmd);
        }
        while let Ok(raw) = instance_rx.try_recv() {
            if raw.trim().eq_ignore_ascii_case("OPEN") {
                commands.push(Command::Open);
            } else {
                logger::warn(format!("未知控制命令: {raw}"));
            }
        }
        for command in commands {
            if command == Command::Quit {
                break 'running;
            }
            core.handle(command);
        }

        core.tick();
        std::thread::sleep(Duration::from_millis(150));
    }

    core.stop_service();
    core.signal_done();
    Ok(())
}

struct Core {
    cfg: TrayConfig,
    config_path: PathBuf,
    server: Option<ServerProcess>,
    resolver: UrlResolver,
    app_url: String,
    ui_tx: Sender<UiEvent>,
    done_tx: Sender<()>,
    hook_started: Option<Instant>,
    hook_warned: bool,
    config_stamp: Option<SystemTime>,
    config_notified: bool,
}

impl Core {
    fn new(cfg: TrayConfig, ui_tx: Sender<UiEvent>, done_tx: Sender<()>) -> Result<Self> {
        let config_path = cfg.config_path.clone();
        let resolver = UrlResolver::new(&cfg)?;
        Ok(Self {
            cfg,
            config_path,
            server: None,
            resolver,
            app_url: String::new(),
            ui_tx,
            done_tx,
            hook_started: None,
            hook_warned: false,
            config_stamp: None,
            config_notified: false,
        })
    }

    fn notice(&self, text: impl Into<String>) {
        let text = text.into();
        let _ = self.ui_tx.send(UiEvent::Notice {
            text,
            duration_ms: self.cfg.settings.balloon_tip_ms,
        });
    }

    fn status(&self) {
        let running = self.server.is_some();
        let _ = self.ui_tx.send(UiEvent::Status { running });
    }

    fn signal_done(&self) {
        let _ = self.done_tx.send(());
    }

    fn start_service(&mut self) {
        if self.server.is_some() {
            self.stop_service();
        }
        self.resolver = match UrlResolver::new(&self.cfg) {
            Ok(r) => r,
            Err(e) => {
                self.notice(format!("URL 解析器初始化失败: {e:#}"));
                return;
            }
        };
        self.app_url.clear();
        match ServerProcess::spawn(&self.cfg) {
            Ok(server) => self.server = server,
            Err(e) => {
                self.notice(format!("服务启动失败: {e:#}"));
                return;
            }
        }
        self.hook_started = None;
        self.hook_warned = false;
        self.status();

        match self.resolver.source() {
            UrlSource::Fixed => {
                self.app_url = self.resolver.immediate_url().unwrap_or_default();
                self.notice(format!("{} 服务已启动", self.cfg.display_name()));
                self.open_window();
            }
            UrlSource::None => {
                self.notice(format!("{} 服务已启动", self.cfg.display_name()));
            }
            UrlSource::Console | UrlSource::Hook => {
                self.hook_started = Some(Instant::now());
                let tip = if self.resolver.source() == UrlSource::Hook {
                    "服务正在启动，等待脚本解析 URL..."
                } else {
                    "服务正在启动，请稍候..."
                };
                self.notice(format!("{} {}", self.cfg.display_name(), tip));
            }
        }
    }

    fn stop_service(&mut self) {
        if let Some(mut server) = self.server.take() {
            server.shutdown(Duration::from_millis(1500));
        }
        let port = self.cfg.app.service.port;
        if process::kill_port_listener(port) {
            logger::info(format!("已按端口 {port} 清理残留监听进程"));
        }
        self.app_url.clear();
        self.hook_started = None;
        self.status();
        self.notice(format!("{} 服务已停止", self.cfg.display_name()));
    }

    fn open_window(&self) {
        let url = self.cfg.open_url(&self.app_url);
        if url.trim().is_empty() {
            self.notice(format!("{} 尚无可用 URL，服务可能仍在启动", self.cfg.display_name()));
            return;
        }
        match browser::open(&self.cfg, &url) {
            Ok(_) => {}
            Err(e) => self.notice(format!("打开界面失败: {e:#}")),
        }
    }

    fn clear_cache(&self) {
        let existed = browser::clear_cache(&self.cfg);
        self.notice(if existed {
            format!("{} 缓存已清除", self.cfg.display_name())
        } else {
            format!("{} 没有可清除的缓存", self.cfg.display_name())
        });
    }

    fn reload_config(&mut self) {
        match TrayConfig::load(&self.config_path) {
            Ok(cfg) => {
                self.stop_service();
                self.cfg = cfg;
                self.resolver = match UrlResolver::new(&self.cfg) {
                    Ok(r) => r,
                    Err(e) => {
                        self.notice(format!("重新加载后 URL 解析器失败: {e:#}"));
                        return;
                    }
                };
                self.config_stamp = std::fs::metadata(&self.config_path)
                    .ok()
                    .and_then(|m| m.modified().ok());
                self.config_notified = false;
                self.notice("配置已重新加载");
            }
            Err(e) => self.notice(format!("重新加载失败: {e:#}")),
        }
    }

    fn handle(&mut self, command: Command) {
        match command {
            Command::Open => self.open_window(),
            Command::ToggleService => {
                if self.server.is_some() {
                    self.stop_service();
                } else {
                    self.start_service();
                }
            }
            Command::RestartService => {
                self.stop_service();
                self.start_service();
            }
            Command::ClearCache => self.clear_cache(),
            Command::ReloadConfig => self.reload_config(),
            Command::About => self.notice(format!(
                "RustAnyTray {} | {} | Id: {} | 配置: {}",
                env!("CARGO_PKG_VERSION"),
                self.cfg.display_name(),
                self.cfg.app.id,
                self.cfg.config_path.display()
            )),
            Command::Quit => {}
        }
    }

    fn tick(&mut self) {
        // Drain service output first; release the mutable borrow of `server`
        // before touching other fields (notice / open_window).
        let mut events = Vec::new();
        let mut exited = None;
        if let Some(server) = self.server.as_mut() {
            while let Ok(event) = server.rx.try_recv() {
                events.push(event);
            }
            if let Ok(Some(status)) = server.try_wait() {
                exited = Some(status);
            }
        }
        for event in events {
            match event {
                process::OutputEvent::Line { stream, text } => {
                    let tag = match stream {
                        process::Stream::Stderr => "err",
                        process::Stream::Stdout => "out",
                    };
                    logger::info(format!("[{tag}] {text}"));
                    if self.app_url.is_empty() {
                        if let Some(url) = self.resolver.feed(&text) {
                            self.app_url = url;
                            self.notice(format!("{} 服务已就绪", self.cfg.display_name()));
                            self.open_window();
                        }
                    }
                }
            }
        }
        if let Some(status) = exited {
            logger::warn(format!("服务进程已退出: {status}"));
            self.server = None;
            self.app_url.clear();
            self.status();
            self.notice(format!("{} 服务进程已退出", self.cfg.display_name()));
        }

        // Hook timeout: notify only, never kill the service.
        if self.resolver.source() == UrlSource::Hook
            && !self.hook_warned
            && self.app_url.is_empty()
        {
            let timeout = self.resolver.hook_timeout_ms();
            if let Some(started) = self.hook_started {
                if timeout > 0 && started.elapsed() >= Duration::from_millis(timeout) {
                    self.hook_warned = true;
                    self.notice(format!("脚本在 {timeout}ms 内未返回 URL"));
                }
            }
        }

        // Config file change watcher (portable polling, no OS-specific API).
        if self.cfg.settings.watch_config_file {
            let stamp = std::fs::metadata(&self.config_path)
                .ok()
                .and_then(|m| m.modified().ok());
            if let Some(stamp) = stamp {
                if let Some(prev) = self.config_stamp {
                    if stamp != prev && !self.config_notified {
                        self.config_notified = true;
                        self.notice("配置文件已变更，点托盘菜单『重新加载配置』生效");
                    }
                }
                self.config_stamp = Some(stamp);
            }
        }
    }
}

fn print_help() {
    println!(
        "rustanytray {} - AnyTray 的跨平台 Rust 移植\n\
         \n\
         用法: rustanytray [配置文件路径] [选项]\n\
         \n\
           不带参数   读取 exe 同目录、与 exe 同名的 json（如 rustanytray.json），找不到报错退出\n\
           配置文件   显式指定配置路径；找不到时生成默认模板再报错（保持 AnyTray 行为）\n\
               --check  仅校验配置并打印摘要\n\
               --no-tray 不创建托盘，纯命令行常驻\n\
           -V, --version 显示版本\n\
           -h, --help    显示帮助",
        env!("CARGO_PKG_VERSION")
    );
}
