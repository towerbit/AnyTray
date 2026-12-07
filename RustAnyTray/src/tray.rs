//! System tray UI. tao owns the main thread (required on macOS); the core
//! state machine runs on a worker thread and communicates through channels.

use crate::config::TrayConfig;
use crate::{Command, UiEvent};
use anyhow::{anyhow, bail, Context, Result};
use std::io::BufReader;
use std::path::Path;
use std::sync::mpsc::{Receiver, Sender, TryRecvError};
use std::time::{Duration, Instant};
use tao::event_loop::{ControlFlow, EventLoop};
use tray_icon::menu::{Menu, MenuEvent, MenuItem, PredefinedMenuItem};
use tray_icon::{Icon, TrayIcon, TrayIconBuilder, TrayIconEvent};

struct TrayUi {
    tray: TrayIcon,
    _menu: Menu,
    open_item: MenuItem,
    toggle_item: MenuItem,
    base_tip: String,
    notice: Option<(String, Instant)>,
    running: bool,
}

/// Never returns on success: the event loop runs until the core thread exits.
pub fn run(
    cfg: &TrayConfig,
    cmd_tx: Sender<Command>,
    ui_rx: Receiver<UiEvent>,
    done_rx: Receiver<()>,
) -> Result<()> {
    let event_loop = EventLoop::new();
    let mut ui = build_ui(cfg)?;
    crate::logger::info("系统托盘已创建");

    event_loop.run(move |_event, _, control_flow| {
        *control_flow = ControlFlow::WaitUntil(Instant::now() + Duration::from_millis(120));

        while let Ok(event) = MenuEvent::receiver().try_recv() {
            let command = match event.id().as_ref() {
                "open" => Some(Command::Open),
                "toggle" => Some(Command::ToggleService),
                "restart" => Some(Command::RestartService),
                "cache" => Some(Command::ClearCache),
                "reload" => Some(Command::ReloadConfig),
                "about" => Some(Command::About),
                "quit" => Some(Command::Quit),
                other => {
                    crate::logger::warn(format!("未知菜单项: {other}"));
                    None
                }
            };
            if let Some(command) = command {
                let _ = cmd_tx.send(command);
            }
        }

        while let Ok(event) = TrayIconEvent::receiver().try_recv() {
            if matches!(event, TrayIconEvent::DoubleClick { .. }) {
                let _ = cmd_tx.send(Command::Open);
            }
        }

        while let Ok(update) = ui_rx.try_recv() {
            match update {
                UiEvent::Status { running } => ui.running = running,
                UiEvent::Notice { text, duration_ms } => {
                    crate::logger::info(format!("提示: {text}"));
                    ui.notice = Some((text, Instant::now() + Duration::from_millis(duration_ms)));
                }
            }
        }

        ui.refresh();

        match done_rx.try_recv() {
            Ok(()) | Err(TryRecvError::Disconnected) => *control_flow = ControlFlow::Exit,
            Err(TryRecvError::Empty) => {}
        }
    });
}

impl TrayUi {
    fn refresh(&mut self) {
        let state = if self.running { "运行中" } else { "已停止" };
        let prefix = if self.running { "● " } else { "○ " };
        let _ = self.open_item.set_text(&format!("{prefix}打开窗口"));
        let _ = self.toggle_item.set_text(if self.running { "停止服务" } else { "启动服务" });

        let tip = match &self.notice {
            Some((text, until)) if *until > Instant::now() => text.clone(),
            _ => {
                self.notice = None;
                format!("{}（{}）", self.base_tip, state)
            }
        };
        let _ = self.tray.set_tooltip(Some(&tip));
    }
}

fn build_ui(cfg: &TrayConfig) -> Result<TrayUi> {
    let menu = Menu::new();
    let open_item = MenuItem::with_id("open", "打开窗口", true, None);
    let toggle_item = MenuItem::with_id("toggle", "启动服务", true, None);
    let restart = MenuItem::with_id("restart", "重启服务", true, None);
    let cache = MenuItem::with_id("cache", "清除缓存", true, None);
    let reload = MenuItem::with_id("reload", "重新加载配置", true, None);
    let about = MenuItem::with_id("about", "关于", true, None);
    let quit = MenuItem::with_id("quit", "退出", true, None);
    for item in [&open_item, &toggle_item, &restart, &cache, &reload, &about] {
        menu.append(item).context("添加菜单项失败")?;
    }
    menu.append(&PredefinedMenuItem::separator())
        .context("添加分隔线失败")?;
    menu.append(&quit).context("添加菜单项失败")?;

    let icon = load_icon(cfg)?;
    let base_tip = cfg.display_name().to_string();
    let tray = TrayIconBuilder::new()
        .with_menu(Box::new(menu.clone()))
        .with_tooltip(&base_tip)
        .with_icon(icon)
        .with_menu_on_left_click(false)
        .build()
        .map_err(|e| anyhow!("创建托盘图标失败: {e}"))?;

    Ok(TrayUi {
        tray,
        _menu: menu,
        open_item,
        toggle_item,
        base_tip,
        notice: None,
        running: false,
    })
}

/// Load the configured icon (PNG everywhere, ICO on Windows), falling back to
/// a built-in icon so a broken asset never costs us the tray.
fn load_icon(cfg: &TrayConfig) -> Result<Icon> {
    if cfg.app.icon_file.trim().is_empty() {
        return default_icon();
    }
    let path = cfg.resolve(&cfg.app.icon_file);
    let result = if !path.is_file() {
        Err(anyhow!("图标文件不存在: {}", path.display()))
    } else {
        let ext = path
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        match ext.as_str() {
            "png" => load_png(&path),
            "ico" => load_ico(&path),
            _ => bail!("图标只支持 .png{}", if cfg!(windows) { " / .ico" } else { "" }),
        }
    };
    match result {
        Ok(icon) => Ok(icon),
        Err(e) => {
            crate::logger::warn(format!("加载图标失败: {e:#}，改用内置图标"));
            default_icon()
        }
    }
}

fn default_icon() -> Result<Icon> {
    const SIZE: u32 = 32;
    let mut rgba = vec![0u8; (SIZE * SIZE * 4) as usize];
    for y in 0..SIZE {
        for x in 0..SIZE {
            let i = ((y * SIZE + x) * 4) as usize;
            let edge = x < 3 || x >= SIZE - 3 || y < 3 || y >= SIZE - 3;
            let corner = (x < 6 && y < 6)
                || (x >= SIZE - 6 && y < 6)
                || (x < 6 && y >= SIZE - 6)
                || (x >= SIZE - 6 && y >= SIZE - 6);
            let transparent = edge || (corner && (x + y) % 2 == 0);
            let bar = y >= 10 && y < 13 && x >= 8 && x < SIZE - 8;
            let body = y >= 15 && y < 24 && x >= 8 && x < SIZE - 8;
            let (r, g, b, a) = if transparent {
                (0, 0, 0, 0)
            } else if bar || body {
                (255, 255, 255, 255)
            } else {
                (24, 110, 190, 255)
            };
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }
    }
    Icon::from_rgba(rgba, SIZE, SIZE).map_err(|e| anyhow!("生成托盘图标失败: {e}"))
}

fn load_png(path: &Path) -> Result<Icon> {
    let file = std::fs::File::open(path)
        .with_context(|| format!("读取图标文件失败: {}", path.display()))?;
    let mut decoder = png::Decoder::new(BufReader::new(file));
    decoder.set_transformations(
        png::Transformations::normalize_to_color8() | png::Transformations::ALPHA,
    );
    let mut reader = decoder
        .read_info()
        .map_err(|e| anyhow!("PNG 头解析失败: {e}"))?;
    let size = reader
        .output_buffer_size()
        .ok_or_else(|| anyhow!("无法确定 PNG 输出缓冲区大小"))?;
    let mut buffer = vec![0u8; size];
    let info = reader
        .next_frame(&mut buffer)
        .map_err(|e| anyhow!("PNG 解码失败: {e}"))?;
    let (width, height) = (info.width, info.height);
    let bytes = &buffer[..info.buffer_size()];
    let rgba: Vec<u8> = match info.color_type {
        png::ColorType::Rgba => bytes.to_vec(),
        png::ColorType::Rgb => bytes
            .chunks_exact(3)
            .flat_map(|p| [p[0], p[1], p[2], 255])
            .collect(),
        png::ColorType::Grayscale => bytes.iter().flat_map(|g| [*g, *g, *g, 255]).collect(),
        png::ColorType::GrayscaleAlpha => bytes
            .chunks_exact(2)
            .flat_map(|p| [p[0], p[0], p[0], p[1]])
            .collect(),
        other => bail!("不支持的 PNG 颜色类型: {other:?}"),
    };
    Icon::from_rgba(rgba, width, height).map_err(|e| anyhow!("构造托盘图标失败: {e}"))
}

#[cfg(windows)]
fn load_ico(path: &Path) -> Result<Icon> {
    Icon::from_path(path, None).map_err(|e| anyhow!("加载 ICO 图标失败: {e}"))
}

#[cfg(not(windows))]
fn load_ico(path: &Path) -> Result<Icon> {
    bail!("ICO 图标仅在 Windows 上支持: {}", path.display())
}
