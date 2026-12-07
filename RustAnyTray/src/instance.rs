//! Cross-platform single instance: file lock + loopback control port.
//!
//! A second launch notifies the running instance to open its window, then
//! exits (the behaviour AnyTray implemented with a Windows mutex + named pipe).

use crate::config::{sanitize, TrayConfig};
use anyhow::{bail, Context, Result};
use fs2::FileExt;
use std::fs::{self, File, OpenOptions};
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::PathBuf;
use std::sync::mpsc::{channel, Receiver};
use std::time::Duration;

pub struct Guard {
    _lock: Option<File>,
    pub json_path: PathBuf,
}

impl Drop for Guard {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.json_path);
    }
}

pub enum Outcome {
    Primary { guard: Guard, commands: Receiver<String> },
    Secondary { port: u16, message: String },
}

pub fn acquire(cfg: &TrayConfig) -> Result<Outcome> {
    let dir = &cfg.data_dir;
    fs::create_dir_all(dir).with_context(|| format!("创建数据目录失败: {}", dir.display()))?;
    let base = if cfg.settings.mutex_name.trim().is_empty() {
        sanitize(&cfg.app.id)
    } else {
        sanitize(&cfg.settings.mutex_name)
    };
    let ctl = if cfg.settings.pipe_name.trim().is_empty() {
        base.clone()
    } else {
        sanitize(&cfg.settings.pipe_name)
    };
    let lock_path = dir.join(format!("{base}.lock"));
    let json_path = dir.join(format!("{ctl}.json"));

    let file = OpenOptions::new()
        .create(true)
        .read(true)
        .write(true)
        .open(&lock_path)
        .with_context(|| format!("打开锁文件失败: {}", lock_path.display()))?;

    match file.try_lock_exclusive() {
        Ok(()) => {
            let listener = TcpListener::bind("127.0.0.1:0").context("绑定控制端口失败")?;
            let port = listener.local_addr()?.port();
            fs::write(
                &json_path,
                format!("{{\"pid\":{},\"port\":{port}}}", std::process::id()),
            )?;
            listener.set_nonblocking(true)?;
            let (tx, rx) = channel();
            std::thread::spawn(move || loop {
                match listener.accept() {
                    Ok((mut stream, _)) => {
                        let mut line = String::new();
                        let _ = BufReader::new(&mut stream).read_line(&mut line);
                        let _ = stream.write_all(b"ok\n");
                        let command = line.trim().to_string();
                        if !command.is_empty() && tx.send(command).is_err() {
                            break;
                        }
                    }
                    Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(100));
                    }
                    Err(_) => break,
                }
            });
            Ok(Outcome::Primary {
                guard: Guard {
                    _lock: Some(file),
                    json_path,
                },
                commands: rx,
            })
        }
        Err(_) => {
            let port = read_port(&json_path);
            match port {
                Some(port) => {
                    let message = notify(port, "OPEN")
                        .unwrap_or_else(|e| format!("通知现有实例失败: {e:#}"));
                    Ok(Outcome::Secondary { port, message })
                }
                None => bail!(
                    "已有实例在运行，但无法读取 {}；若确认没有实例，请手动删除 {}",
                    json_path.display(),
                    lock_path.display()
                ),
            }
        }
    }
}

fn read_port(path: &std::path::Path) -> Option<u16> {
    let text = fs::read_to_string(path).ok()?;
    let value: serde_json::Value = serde_json::from_str(&text).ok()?;
    value.get("port")?.as_u64().and_then(|p| u16::try_from(p).ok())
}

pub fn notify(port: u16, command: &str) -> Result<String> {
    let addr = std::net::SocketAddr::from(([127, 0, 0, 1], port));
    let mut stream = TcpStream::connect_timeout(&addr, Duration::from_secs(2))
        .with_context(|| format!("连接控制端口 127.0.0.1:{port} 失败"))?;
    stream.set_read_timeout(Some(Duration::from_secs(2)))?;
    stream.write_all(format!("{command}\n").as_bytes())?;
    stream.flush()?;
    let mut reply = String::new();
    let _ = stream.read_to_string(&mut reply);
    Ok(reply.trim().to_string())
}
