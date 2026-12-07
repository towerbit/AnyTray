//! 服务就绪闸门：决定「什么时候可以打开界面」。
//!
//! 背景与 C# AnyTray 完全一致：进程起来不等于服务能接请求。Kestrel / Node 还没
//! listen 时开窗，应用窗口（`--app` / Firefox Taskbar Tab）没有地址栏可刷新，
//! 用户只能盯着错误页。所以先确认服务真的活了，再开窗。
//!
//! 判定方式（`Service.Ready.Mode`）：
//!   Console — 等 stdout / stderr 出现任一条 `Regex`；没配 Regex 时退化为「解析到 URL 即就绪」
//!   Port    — 轮询 TCP 端口可连接
//!   Http    — 轮询 GET 探测地址，收到任何 HTTP 状态行（含 4xx/5xx）即视为就绪
//!   Delay   — 固定延时后放行
//!   None    — 进程启动即视为就绪（旧行为）
//!
//! 无论哪种模式，进程在放行前退出都立刻按失败处理，并带上退出码与最后几行输出——
//! 比干等超时有价值得多。

use crate::config::ServiceConfig;
use crate::logger;
use regex::Regex;
use std::collections::VecDeque;
use std::io::{Read, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::time::{Duration, Instant};

const RECENT_LIMIT: usize = 24;
const TAIL_LINES: usize = 8;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum GateMode {
    Console,
    Port,
    Http,
    Delay,
    None,
}

impl GateMode {
    fn parse(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "port" => GateMode::Port,
            "http" => GateMode::Http,
            "delay" => GateMode::Delay,
            "none" => GateMode::None,
            _ => GateMode::Console,
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            GateMode::Console => "Console",
            GateMode::Port => "Port",
            GateMode::Http => "Http",
            GateMode::Delay => "Delay",
            GateMode::None => "None",
        }
    }
}

/// 超时后的处理方式，与 `Service.Ready.OnTimeout` 对应。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OnTimeout {
    Open,
    Warn,
    Stop,
}

impl OnTimeout {
    fn parse(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "warn" => OnTimeout::Warn,
            "stop" => OnTimeout::Stop,
            _ => OnTimeout::Open,
        }
    }
}

/// 闸门结论。拿到第一个即定案，之后不再重复产出。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Outcome {
    Ready(String),
    Timeout(String),
    Died(String),
}

pub struct ReadyGate {
    mode: GateMode,
    on_timeout: OnTimeout,
    regexes: Vec<Regex>,
    timeout: Duration,
    poll_interval: Duration,
    delay: Duration,
    http_url: String,
    port: u16,
    started: Option<Instant>,
    last_probe: Option<Instant>,
    finished: bool,
    console_hit: bool,
    console_hit_line: String,
    url_hint: String,
    recent: VecDeque<String>,
}

impl ReadyGate {
    pub fn new(svc: &ServiceConfig) -> Self {
        let cfg = &svc.ready;
        let mode = GateMode::parse(&cfg.mode);

        let mut regexes = Vec::new();
        for pattern in cfg.patterns() {
            match Regex::new(&format!("(?i){pattern}")) {
                Ok(re) => regexes.push(re),
                Err(e) => logger::error(format!("就绪标记正则无效，已忽略：{pattern}（{e}）")),
            }
        }

        let timeout = Duration::from_millis(if cfg.timeout_ms > 0 {
            cfg.timeout_ms
        } else {
            30000
        });
        let interval = if cfg.poll_interval_ms > 0 {
            cfg.poll_interval_ms.max(100)
        } else {
            250
        };
        let delay = Duration::from_millis(if cfg.delay_ms > 0 { cfg.delay_ms } else { 3000 });

        logger::info(format!(
            "就绪判定：模式 {}，上限 {}ms{}",
            mode.label(),
            timeout.as_millis(),
            if regexes.is_empty() {
                String::new()
            } else {
                format!("，标记 {} 条", regexes.len())
            }
        ));

        Self {
            mode,
            on_timeout: OnTimeout::parse(&cfg.on_timeout),
            regexes,
            timeout,
            poll_interval: Duration::from_millis(interval),
            delay,
            http_url: cfg.http_url.clone(),
            port: svc.port,
            started: None,
            last_probe: None,
            finished: false,
            console_hit: false,
            console_hit_line: String::new(),
            url_hint: String::new(),
            recent: VecDeque::new(),
        }
    }

    pub fn mode(&self) -> GateMode {
        self.mode
    }

    pub fn on_timeout(&self) -> OnTimeout {
        self.on_timeout
    }

    /// 进程启动后调用。`None` 模式立即放行，其余模式开始计时。
    pub fn start(&mut self) -> Option<Outcome> {
        self.started = Some(Instant::now());
        if self.mode == GateMode::None {
            self.finished = true;
            return Some(Outcome::Ready(
                "按配置视为启动即就绪（Ready.Mode=None）".into(),
            ));
        }
        None
    }

    /// 喂一行服务输出（stdout 与 stderr 都要喂）：既用于匹配就绪标记，
    /// 也留下尾部输出，供失败时告诉用户究竟发生了什么。
    pub fn feed(&mut self, line: &str) -> Option<Outcome> {
        if line.is_empty() {
            return None;
        }
        self.recent.push_back(line.to_string());
        while self.recent.len() > RECENT_LIMIT {
            self.recent.pop_front();
        }

        if self.finished || self.mode != GateMode::Console || self.console_hit {
            return None;
        }
        if self.regexes.is_empty() {
            return None;
        }

        for re in &self.regexes {
            if re.is_match(line) {
                self.console_hit = true;
                self.console_hit_line = shorten(line.trim());
                self.finished = true;
                return Some(Outcome::Ready(format!(
                    "命中控制台标记：{}",
                    self.console_hit_line
                )));
            }
        }
        None
    }

    /// 解析到服务地址时调用。Console 模式且没配标记时，URL 本身就是就绪信号；
    /// 配了标记则以标记为准（地址出来得早，服务未必真能接请求）。
    pub fn signal_url_found(&mut self, url: &str) -> Option<Outcome> {
        self.url_hint = url.to_string();
        if self.finished || self.mode != GateMode::Console || self.console_hit {
            return None;
        }
        if !self.regexes.is_empty() {
            return None;
        }
        self.finished = true;
        Some(Outcome::Ready(format!(
            "解析到服务地址：{}",
            shorten(url)
        )))
    }

    /// 每次主循环调用。`exit_code`：`None` = 还在跑；`Some(None)` = 已退出但无退出码。
    pub fn poll(&mut self, exit_code: Option<Option<i32>>) -> Option<Outcome> {
        if self.finished {
            return None;
        }
        let started = self.started?;

        // 1) 进程先退出：立刻失败，不等到超时
        if let Some(code) = exit_code {
            self.finished = true;
            let suffix = match code {
                Some(c) => format!("（退出码 {c}）"),
                None => String::new(),
            };
            return Some(Outcome::Died(format!(
                "服务进程已退出{}{}",
                suffix,
                self.tail_text()
            )));
        }

        // 2) 判定就绪
        if let Some(reason) = self.ready_reason(started) {
            self.finished = true;
            return Some(Outcome::Ready(reason));
        }

        // 3) 超时
        if started.elapsed() >= self.timeout {
            self.finished = true;
            return Some(Outcome::Timeout(format!(
                "等待就绪超时（上限 {}ms，模式 {}）{}",
                self.timeout.as_millis(),
                self.mode.label(),
                self.tail_text()
            )));
        }
        None
    }

    fn ready_reason(&mut self, started: Instant) -> Option<String> {
        match self.mode {
            GateMode::Console => {
                if self.console_hit {
                    Some(format!("控制台标记命中：{}", self.console_hit_line))
                } else {
                    None
                }
            }
            GateMode::Delay => {
                if started.elapsed() >= self.delay {
                    Some(format!("延时 {}ms 已到", self.delay.as_millis()))
                } else {
                    None
                }
            }
            GateMode::Port => {
                if self.port == 0 {
                    return None;
                }
                if !self.probe_due() {
                    return None;
                }
                if can_connect("127.0.0.1", self.port, Duration::from_millis(300)) {
                    Some(format!("端口 {} 已可连接", self.port))
                } else {
                    None
                }
            }
            GateMode::Http => {
                if !self.probe_due() {
                    return None;
                }
                self.probe_http()
            }
            GateMode::None => None,
        }
    }

    /// Port / Http 模式按 `PollIntervalMs` 探测，主循环本身跑得更快。
    fn probe_due(&mut self) -> bool {
        let now = Instant::now();
        match self.last_probe {
            Some(prev) if now.duration_since(prev) < self.poll_interval => false,
            _ => {
                self.last_probe = Some(now);
                true
            }
        }
    }

    fn probe_http(&self) -> Option<String> {
        let mut url = self.http_url.trim().to_string();
        if url.is_empty() {
            if self.port == 0 {
                return None;
            }
            url = format!("http://127.0.0.1:{}/", self.port);
        }
        url = url.replace("{Port}", &self.port.to_string());

        let (host, port, path, secure) = parse_http_url(&url)?;
        if secure {
            // 本机自签名证书常见，HTTPS 只确认端口已经监听，不校验握手。
            if can_connect(&host, port, Duration::from_millis(300)) {
                return Some(format!("HTTPS {url} 端口已可连接"));
            }
            return None;
        }

        match http_status(&host, port, &path) {
            Some(line) => Some(format!("HTTP {}（{url}）", line)),
            None => None,
        }
    }

    fn tail_text(&self) -> String {
        if self.recent.is_empty() {
            return "。".into();
        }
        let skip = self.recent.len().saturating_sub(TAIL_LINES);
        let mut text = String::from("，最后输出：");
        for line in self.recent.iter().skip(skip) {
            text.push_str("\n  ");
            text.push_str(line);
        }
        text
    }
}

fn shorten(s: &str) -> String {
    if s.chars().count() <= 120 {
        s.to_string()
    } else {
        let mut out: String = s.chars().take(117).collect();
        out.push_str("...");
        out
    }
}

fn can_connect(host: &str, port: u16, timeout: Duration) -> bool {
    if port == 0 {
        return false;
    }
    let addrs = match (host, port).to_socket_addrs() {
        Ok(a) => a,
        Err(_) => return false,
    };
    for addr in addrs {
        if TcpStream::connect_timeout(&addr, timeout).is_ok() {
            return true;
        }
    }
    false
}

/// 极简 URL 拆分：只处理 `http(s)://host[:port][/path]`，够本机探测用。
fn parse_http_url(url: &str) -> Option<(String, u16, String, bool)> {
    let lower = url.to_ascii_lowercase();
    let (secure, rest) = if let Some(rest) = lower.strip_prefix("https://") {
        (true, &url[url.len() - rest.len()..])
    } else if let Some(rest) = lower.strip_prefix("http://") {
        (false, &url[url.len() - rest.len()..])
    } else {
        (false, url as &str)
    };

    let (authority, path) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    if authority.is_empty() {
        return None;
    }

    let (host, port) = match authority.rsplit_once(':') {
        Some((h, p)) if p.chars().all(|c| c.is_ascii_digit()) && !p.is_empty() => {
            (h.to_string(), p.parse::<u16>().ok()?)
        }
        _ => (authority.to_string(), if secure { 443 } else { 80 }),
    };
    if host.is_empty() {
        return None;
    }
    Some((host, port, path.to_string(), secure))
}

/// 发一个 HTTP/1.0 请求，只看状态行。任何状态码都说明「服务在回话」。
fn http_status(host: &str, port: u16, path: &str) -> Option<String> {
    let addrs = (host, port).to_socket_addrs().ok()?;
    let mut stream = None;
    for addr in addrs {
        if let Ok(s) = TcpStream::connect_timeout(&addr, Duration::from_millis(800)) {
            stream = Some(s);
            break;
        }
    }
    let mut stream = stream?;
    let _ = stream.set_read_timeout(Some(Duration::from_millis(1200)));
    let _ = stream.set_write_timeout(Some(Duration::from_millis(1200)));

    let request = format!(
        "GET {path} HTTP/1.0\r\nHost: {host}:{port}\r\nUser-Agent: RustAnyTray-ReadyProbe\r\nAccept: */*\r\nConnection: close\r\n\r\n"
    );
    stream.write_all(request.as_bytes()).ok()?;

    let mut buf = [0u8; 128];
    let read = stream.read(&mut buf).ok()?;
    if read == 0 {
        return None;
    }
    let first = String::from_utf8_lossy(&buf[..read]);
    let line = first.lines().next()?.trim().to_string();
    if line.to_ascii_uppercase().starts_with("HTTP/") {
        // "HTTP/1.1 200 OK" → "200 OK"
        let code = line.splitn(3, ' ').nth(1).unwrap_or("").to_string();
        Some(if code.is_empty() { line } else { code })
    } else {
        Some(line)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn svc_with_ready(mode: &str, regex: &str) -> ServiceConfig {
        let mut svc = ServiceConfig::default();
        svc.port = 53080;
        svc.ready.mode = mode.into();
        svc.ready.timeout_ms = 500;
        svc.ready.poll_interval_ms = 100;
        svc.ready.delay_ms = 50;
        svc.ready.regex = if regex.is_empty() {
            crate::config::StringOrArray::default()
        } else {
            crate::config::StringOrArray::One(regex.into())
        };
        svc
    }

    #[test]
    fn console_marker_releases_gate() {
        let mut gate = ReadyGate::new(&svc_with_ready(
            "Console",
            "Application started\\. Press Ctrl\\+C to shut down",
        ));
        assert!(gate.start().is_none());
        assert!(gate.feed("booting").is_none());
        assert!(matches!(
            gate.feed("Application started. Press Ctrl+C to shut down."),
            Some(Outcome::Ready(_))
        ));
        // 结论只出一次
        assert!(gate.poll(None).is_none());
    }

    #[test]
    fn console_without_marker_uses_url_as_signal() {
        let mut gate = ReadyGate::new(&svc_with_ready("Console", ""));
        assert!(gate.start().is_none());
        assert!(matches!(
            gate.signal_url_found("http://127.0.0.1:53080/"),
            Some(Outcome::Ready(_))
        ));
    }

    #[test]
    fn early_exit_fails_fast_with_tail() {
        let mut gate = ReadyGate::new(&svc_with_ready("Console", "NEVER"));
        assert!(gate.start().is_none());
        gate.feed("starting fake service");
        match gate.poll(Some(Some(3))) {
            Some(Outcome::Died(reason)) => {
                assert!(reason.contains("退出码 3"), "{reason}");
                assert!(reason.contains("starting fake service"), "{reason}");
            }
            other => panic!("expected Died, got {other:?}"),
        }
    }

    #[test]
    fn delay_mode_times_out_then_ready() {
        let mut gate = ReadyGate::new(&svc_with_ready("Delay", ""));
        assert!(gate.start().is_none());
        // 延时 50ms 后放行
        std::thread::sleep(Duration::from_millis(120));
        assert!(matches!(gate.poll(None), Some(Outcome::Ready(_))));
    }

    #[test]
    fn timeout_respects_policy() {
        let mut svc = svc_with_ready("Console", "NEVER_PRINT_THIS");
        svc.ready.timeout_ms = 50;
        svc.ready.on_timeout = "Warn".into();
        let mut gate = ReadyGate::new(&svc);
        assert_eq!(gate.on_timeout(), OnTimeout::Warn);
        assert!(gate.start().is_none());
        std::thread::sleep(Duration::from_millis(90));
        assert!(matches!(gate.poll(None), Some(Outcome::Timeout(_))));
    }

    #[test]
    fn url_parsing() {
        assert_eq!(
            parse_http_url("http://127.0.0.1:53080/health"),
            Some(("127.0.0.1".into(), 53080, "/health".into(), false))
        );
        assert_eq!(
            parse_http_url("https://example.com"),
            Some(("example.com".into(), 443, "/".into(), true))
        );
    }
}
