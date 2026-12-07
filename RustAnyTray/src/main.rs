#![cfg_attr(all(windows, not(feature = "console")), windows_subsystem = "windows")]

mod browser;
mod config;
mod instance;
mod logger;
mod process;
mod ready;
mod tray;
mod url;

use anyhow::{bail, Result};
use config::TrayConfig;
use process::ServerProcess;
use ready::{OnTimeout, Outcome, ReadyGate};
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
    let gate = ReadyGate::new(&cfg.app.service);
    println!(
        "就绪判定    : {} 模式，上限 {}ms，{} 条标记，超时 {}",
        gate.mode().label(),
        cfg.app.service.ready.timeout_ms.max(1),
        cfg.app.service.ready.patterns().len(),
        cfg.app.service.ready.on_timeout
    );
    println!("浏览器模式  : {}", cfg.app.browser.mode);
    let target = browser::resolve(cfg);
    println!(
        "浏览器      : {}{}",
        target.name,
        if target.path.as_os_str().is_empty() {
            String::new()
        } else {
            format!("（{}）", target.path.display())
        }
    );
    println!("识别标记    : {}", if target.marker.is_empty() { "无" } else { target.marker.as_str() });
    println!(
        "Profile     : {}",
        if target.profile_dir.as_os_str().is_empty() {
            "无（系统默认浏览器）".to_string()
        } else {
            target.profile_dir.display().to_string()
        }
    );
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
    /// 就绪闸门；UrlSource=None（不开界面）时不建
    gate: Option<ReadyGate>,
    ready: bool,
    opened: bool,
    failed: bool,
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
            gate: None,
            ready: false,
            opened: false,
            failed: false,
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
        // 每一轮启动都要重置开窗状态并重建闸门：重启时不能复用上一轮的结论
        self.ready = false;
        self.opened = false;
        self.failed = false;

        // UrlSource=None 表示本实例不打开界面，就绪判定没有意义
        let source = self.resolver.source();
        self.gate = if source == UrlSource::None {
            None
        } else {
            Some(ReadyGate::new(&self.cfg.app.service))
        };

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

        // Service.FileName 为空：没有后台服务可等，别让闸门干等到超时
        if self.server.is_none() {
            self.gate = None;
            self.ready = true;
            if source != UrlSource::None {
                if let Some(url) = self.resolver.immediate_url() {
                    self.app_url = url;
                }
                self.try_open(false);
            }
            logger::info("未配置后台服务（Service.FileName 为空）");
            self.notice(format!("{} 未配置后台服务", self.cfg.display_name()));
            return;
        }

        // UrlSource=Fixed：地址一开始就已知，交给闸门 —— Console 模式（未配标记）可据此直接放行
        if source == UrlSource::Fixed {
            if let Some(url) = self.resolver.immediate_url() {
                logger::info(format!(
                    "使用固定 URL：{url}（等服务就绪后再打开）"
                ));
                self.app_url = url.clone();
                let outcome = self.gate.as_mut().and_then(|g| g.signal_url_found(&url));
                if let Some(outcome) = outcome {
                    self.handle_gate(outcome);
                }
            }
        }

        // 闸门在读取线程之后启动：两条读取线程已经在跑，不会漏掉启动初期的输出
        let outcome = self.gate.as_mut().and_then(|g| g.start());
        match outcome {
            Some(outcome) => self.handle_gate(outcome),
            None => {
                let tip = self.starting_tip();
                self.notice(tip);
            }
        }

        if source == UrlSource::Hook {
            self.hook_started = Some(Instant::now());
        }
    }

    fn starting_tip(&self) -> String {
        if self.gate.is_none() {
            return format!("{} 服务已启动", self.cfg.display_name());
        }
        let tip = if self.resolver.source() == UrlSource::Hook {
            "服务正在启动，等待脚本解析 URL..."
        } else {
            "服务正在启动，等待就绪..."
        };
        format!("{} {}", self.cfg.display_name(), tip)
    }

    fn stop_service(&mut self) {
        // 停服务后闸门不能再放行开窗
        self.failed = true;
        self.gate = None;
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

    /// 手动打开（托盘菜单 / 二次实例通知）：不看闸门，URL 缺失就用端口兜底。
    fn open_window(&self) {
        let url = self.manual_url();
        if url.trim().is_empty() {
            self.notice(format!(
                "{} 尚无可用 URL，服务可能仍在启动",
                self.cfg.display_name()
            ));
            return;
        }
        match browser::open(&self.cfg, &url) {
            Ok(_) => {}
            Err(e) => self.notice(format!("打开界面失败: {e:#}")),
        }
    }

    fn manual_url(&self) -> String {
        let url = self.cfg.open_url(&self.app_url);
        if !url.trim().is_empty() {
            url
        } else {
            self.fallback_url()
        }
    }

    /// URL 都不知道时的兜底：本机端口根路径
    fn fallback_url(&self) -> String {
        let port = self.cfg.app.service.port;
        if port > 0 {
            format!("http://127.0.0.1:{port}/")
        } else {
            String::new()
        }
    }

    /// 就绪 + 拿到 URL 同时满足才开窗；只满足一半就等另一半。
    fn try_open(&mut self, allow_fallback: bool) {
        if self.opened || self.failed || !self.ready {
            return;
        }
        let mut url = self.cfg.open_url(&self.app_url);
        if url.trim().is_empty() && allow_fallback {
            url = self.fallback_url();
        }
        if url.trim().is_empty() {
            return;
        }
        self.opened = true;
        logger::info(format!("打开界面：{url}"));
        match browser::open(&self.cfg, &url) {
            Ok(_) => {}
            Err(e) => {
                logger::warn(format!("打开界面失败：{e:#}"));
                self.notice(format!("打开界面失败: {e:#}"));
            }
        }
    }

    fn handle_gate(&mut self, outcome: Outcome) {
        match outcome {
            Outcome::Ready(reason) => {
                self.ready = true;
                logger::info(format!("服务就绪：{reason}"));
                self.notice(format!(
                    "{} 服务已就绪（{reason}）",
                    self.cfg.display_name()
                ));
                self.try_open(false);
            }
            Outcome::Timeout(reason) => {
                logger::warn(reason.clone());
                let policy = self
                    .gate
                    .as_ref()
                    .map(|g| g.on_timeout())
                    .unwrap_or(OnTimeout::Open);
                match policy {
                    OnTimeout::Stop => {
                        self.failed = true;
                        self.notice(format!("{} 启动失败，已停止服务：{reason}", self.cfg.display_name()));
                        self.stop_service();
                    }
                    OnTimeout::Warn => {
                        self.notice(format!("{}：{reason}", self.cfg.display_name()));
                    }
                    OnTimeout::Open => {
                        logger::warn(format!("{} 超时仍按配置打开界面", self.cfg.display_name()));
                        self.ready = true;
                        self.notice(format!(
                            "{} 等待就绪超时，仍尝试打开界面：{reason}",
                            self.cfg.display_name()
                        ));
                        self.try_open(true);
                    }
                }
            }
            Outcome::Died(reason) => {
                self.failed = true;
                self.opened = true;
                logger::error(format!("服务启动失败：{reason}"));
                self.notice(format!("{} 服务启动失败：{reason}", self.cfg.display_name()));
            }
        }
    }

    fn clear_cache(&self) {
        let text = match browser::clear_cache(&self.cfg) {
            browser::CacheOutcome::Removed => {
                format!("{} 缓存已清除", self.cfg.display_name())
            }
            browser::CacheOutcome::Nothing => {
                format!("{} 没有可清除的缓存", self.cfg.display_name())
            }
            browser::CacheOutcome::SystemBrowser => format!(
                "{} 当前用系统默认浏览器打开，缓存请在浏览器里手动清除",
                self.cfg.display_name()
            ),
        };
        self.notice(text);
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
        // None = 仍在运行；Some(None) = 已退出但拿不到退出码
        let mut exit_code: Option<Option<i32>> = None;
        if let Some(server) = self.server.as_mut() {
            while let Ok(event) = server.rx.try_recv() {
                events.push(event);
            }
            if let Ok(Some(status)) = server.try_wait() {
                exit_code = Some(status.code());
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

                    // stderr 也参与就绪判定：Python logging、部分 Java 框架默认写 stderr
                    let outcome = self.gate.as_mut().and_then(|g| g.feed(&text));
                    if let Some(outcome) = outcome {
                        self.handle_gate(outcome);
                    }

                    if self.app_url.is_empty() {
                        if let Some(url) = self.resolver.feed(&text) {
                            logger::info(format!("解析到服务地址：{url}"));
                            self.app_url = url.clone();
                            // Console 模式且没配标记时，地址本身就是就绪信号
                            let outcome = self.gate.as_mut().and_then(|g| g.signal_url_found(&url));
                            if let Some(outcome) = outcome {
                                self.handle_gate(outcome);
                            }
                            self.try_open(false);
                        }
                    }
                }
            }
        }

        // 闸门轮询：进程先退出会在这里立刻失败，不等超时
        let outcome = self.gate.as_mut().and_then(|g| g.poll(exit_code));
        if let Some(outcome) = outcome {
            self.handle_gate(outcome);
        }

        if let Some(code) = exit_code {
            match code {
                Some(c) => logger::warn(format!("服务进程已退出，退出码 {c}")),
                None => logger::warn("服务进程已退出"),
            }
            self.server = None;
            self.gate = None;
            self.app_url.clear();
            self.status();
            if !self.failed {
                self.notice(format!("{} 服务进程已退出", self.cfg.display_name()));
            }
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
