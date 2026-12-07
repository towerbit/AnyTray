//! Background service process: startup, output draining and process-tree shutdown.

use crate::config::{split_args, TrayConfig};
use crate::logger;
use anyhow::{Context, Result};
use std::io::{BufRead, BufReader, Read};
use std::process::{Child, Command, ExitStatus, Stdio};
use std::sync::mpsc::{channel, Receiver, Sender};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Stream {
    Stdout,
    Stderr,
}

pub enum OutputEvent {
    Line { stream: Stream, text: String },
}

pub struct ServerProcess {
    child: Child,
    pub rx: Receiver<OutputEvent>,
    #[allow(dead_code)]
    pub pid: u32,
    _threads: Vec<JoinHandle<()>>,
}

impl ServerProcess {
    pub fn spawn(cfg: &TrayConfig) -> Result<Option<Self>> {
        let svc = &cfg.app.service;
        if svc.file_name.trim().is_empty() {
            logger::info("Service.FileName 为空，不启动后台服务");
            return Ok(None);
        }
        let mut cmd = build_command(cfg)?;
        logger::info(format!(
            "启动服务: {} {:?}",
            svc.file_name,
            split_args(&cfg.replace_port(&svc.arguments))
        ));
        let mut child = cmd
            .spawn()
            .with_context(|| format!("无法启动服务进程 {:?}", svc.file_name))?;
        let pid = child.id();
        let stdout = child.stdout.take().context("无法接管 stdout")?;
        let stderr = child.stderr.take().context("无法接管 stderr")?;
        let (tx, rx) = channel();
        let t_out = spawn_reader(stdout, Stream::Stdout, tx.clone());
        let t_err = spawn_reader(stderr, Stream::Stderr, tx);
        Ok(Some(Self {
            child,
            rx,
            pid,
            _threads: vec![t_out, t_err],
        }))
    }

    pub fn try_wait(&mut self) -> std::io::Result<Option<ExitStatus>> {
        self.child.try_wait()
    }

    pub fn shutdown(&mut self, grace: Duration) {
        terminate_tree(&mut self.child, grace);
    }
}

fn spawn_reader<R: Read + Send + 'static>(
    reader: R,
    stream: Stream,
    tx: Sender<OutputEvent>,
) -> JoinHandle<()> {
    std::thread::spawn(move || {
        let mut br = BufReader::new(reader);
        let mut buf: Vec<u8> = Vec::new();
        loop {
            buf.clear();
            match br.read_until(b'\n', &mut buf) {
                Ok(0) | Err(_) => break,
                Ok(_) => {
                    while let Some(&last) = buf.last() {
                        if last == b'\n' || last == b'\r' {
                            buf.pop();
                        } else {
                            break;
                        }
                    }
                    // Windows console output is often GBK; lossy keeps the line usable.
                    let text = String::from_utf8_lossy(&buf).into_owned();
                    if tx.send(OutputEvent::Line { stream, text }).is_err() {
                        break;
                    }
                }
            }
        }
    })
}

fn build_command(cfg: &TrayConfig) -> Result<Command> {
    let svc = &cfg.app.service;
    let args: Vec<String> = split_args(&cfg.replace_port(&svc.arguments));
    let mut cmd;
    if svc.shell {
        let mut line = svc.file_name.clone();
        for arg in &args {
            line.push(' ');
            line.push_str(&quote_shell(arg));
        }
        #[cfg(windows)]
        {
            cmd = Command::new("cmd");
            cmd.arg("/C").arg(&line);
        }
        #[cfg(not(windows))]
        {
            cmd = Command::new("sh");
            cmd.arg("-c").arg(&line);
        }
    } else {
        cmd = Command::new(&svc.file_name);
        cmd.args(&args);
    }
    let cwd = if svc.working_directory.trim().is_empty() {
        cfg.base_dir.clone()
    } else {
        cfg.resolve(&svc.working_directory)
    };
    cmd.current_dir(cwd);
    if svc.create_no_window {
        configure_background(&mut cmd);
    }
    cmd.stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    Ok(cmd)
}

fn quote_shell(s: &str) -> String {
    format!("\"{}\"", s.replace('"', "\\\""))
}

/// Hide console on Windows; own process group on Unix so the whole tree can be signalled.
pub fn configure_background(cmd: &mut Command) {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        cmd.creation_flags(CREATE_NO_WINDOW);
    }
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        cmd.process_group(0);
    }
}

pub fn terminate_tree(child: &mut Child, grace: Duration) {
    if matches!(child.try_wait(), Ok(Some(_))) {
        return;
    }
    let pid = child.id();
    logger::info(format!("终止服务进程树 pid={pid}"));
    signal_tree(pid, false);
    let deadline = Instant::now() + grace;
    while Instant::now() < deadline {
        if matches!(child.try_wait(), Ok(Some(_))) {
            return;
        }
        std::thread::sleep(Duration::from_millis(50));
    }
    logger::warn(format!("服务未在 {:?} 内退出，强制终止", grace));
    signal_tree(pid, true);
    let _ = child.wait();
}

fn signal_tree(pid: u32, force: bool) {
    #[cfg(windows)]
    {
        let mut cmd = Command::new("taskkill");
        cmd.args(["/PID", &pid.to_string(), "/T"]);
        if force {
            cmd.arg("/F");
        }
        configure_background(&mut cmd);
        let _ = cmd.output();
    }
    #[cfg(unix)]
    {
        let signal = if force { "-KILL" } else { "-TERM" };
        let mut cmd = Command::new("kill");
        cmd.arg(signal).arg(format!("-{pid}"));
        let _ = cmd.output();
    }
    #[cfg(not(any(windows, unix)))]
    {
        let _ = (pid, force);
    }
}

/// Cross-platform "is something listening on 127.0.0.1:port" check.
#[allow(dead_code)]
pub fn is_port_listening(port: u16) -> bool {
    if port == 0 {
        return false;
    }
    std::net::TcpStream::connect(("127.0.0.1", port)).is_ok()
}

/// Best-effort cleanup of a process still listening on the configured port,
/// after our own process tree has been terminated. Mirrors AnyTray's netstat
/// behaviour without depending on Windows commands.
pub fn kill_port_listener(port: u16) -> bool {
    if port == 0 {
        return false;
    }
    #[cfg(windows)]
    {
        let out = Command::new("netstat")
            .args(["-ano", "-p", "TCP"])
            .output()
            .ok();
        let Some(out) = out else { return false };
        let text = String::from_utf8_lossy(&out.stdout);
        let needle = format!("127.0.0.1:{port} ");
        let mut killed = false;
        for line in text.lines() {
            if !line.contains(&needle) || !line.to_ascii_uppercase().contains("LISTENING") {
                continue;
            }
            if let Some(pid) = line.split_whitespace().last() {
                let mut cmd = Command::new("taskkill");
                cmd.args(["/PID", pid, "/F"]);
                configure_background(&mut cmd);
                if cmd.output().is_ok() {
                    killed = true;
                }
            }
        }
        killed
    }
    #[cfg(target_os = "macos")]
    {
        let out = Command::new("lsof")
            .args(["-nP", &format!("-iTCP:{port}"), "-sTCP:LISTEN", "-t"])
            .output()
            .ok();
        kill_pids_from_output(out)
    }
    #[cfg(all(unix, not(target_os = "macos")))]
    {
        let out = Command::new("lsof")
            .args(["-nP", &format!("-iTCP:{port}"), "-sTCP:LISTEN", "-t"])
            .output()
            .or_else(|_| {
                Command::new("fuser")
                    .args(["-n", "tcp", &port.to_string()])
                    .output()
            })
            .ok();
        kill_pids_from_output(out)
    }
}

#[cfg(unix)]
fn kill_pids_from_output(out: Option<std::process::Output>) -> bool {
    let Some(out) = out else { return false };
    let text = String::from_utf8_lossy(&out.stdout);
    let mut killed = false;
    for token in text.split_whitespace() {
        let pid = token.trim_end_matches(':');
        if !pid.chars().all(|c| c.is_ascii_digit()) {
            continue;
        }
        let _ = Command::new("kill").args(["-TERM", pid]).output();
        killed = true;
    }
    killed
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shell_quoting() {
        assert_eq!(quote_shell("a b"), "\"a b\"");
        assert_eq!(quote_shell("a\"b"), "\"a\\\"b\"");
    }
}
