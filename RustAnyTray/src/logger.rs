//! Lightweight file logger with size-based rotation.
//!
//! Defaults match the C# AnyTray: one file capped at 3 MB, at most 3 files kept.
//! Rolling keeps `<App.Id>.log` as the first file and appends `_001`, `_002`, ...
//! The oldest files are deleted once the retention limit is exceeded.
//! Messages are mirrored to stderr so the app is still debuggable from a terminal.

use anyhow::Result;
use std::fmt;
use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug)]
pub enum Level {
    Debug,
    Info,
    Warn,
    Error,
}

impl Level {
    pub fn parse(s: &str) -> Level {
        match s.trim().to_ascii_lowercase().as_str() {
            "verbose" | "trace" | "debug" => Level::Debug,
            "warn" | "warning" => Level::Warn,
            "error" | "fatal" => Level::Error,
            _ => Level::Info,
        }
    }

    fn label(self) -> &'static str {
        match self {
            Level::Debug => "DEBUG",
            Level::Info => "INFO",
            Level::Warn => "WARN",
            Level::Error => "ERROR",
        }
    }
}

struct Sink {
    /// First file of the family (`<stem><ext>`); rolled files derive their name from it.
    base: PathBuf,
    /// Current file: `base` or `<stem>_NNN<ext>`.
    path: PathBuf,
    file: File,
    /// Approximate bytes already written to `file`.
    size: u64,
    /// Size cap in bytes; 0 means unlimited.
    max_bytes: u64,
    /// Number of files to keep, including the current one.
    retain: usize,
}

struct State {
    enabled: bool,
    level: Level,
    sink: Option<Sink>,
}

static STATE: OnceLock<Mutex<State>> = OnceLock::new();

/// Initialise (or re-initialise) the logger.
///
/// `max_bytes`/`retain` are ignored when `path` is `None`.
#[allow(dead_code)]
pub fn init(
    level: Level,
    path: Option<&Path>,
    max_bytes: u64,
    retain: usize,
) -> Result<()> {
    init_ex(true, level, path, max_bytes, retain)
}

/// Same as [`init`] but allows disabling the file sink entirely.
pub fn init_ex(
    enabled: bool,
    level: Level,
    path: Option<&Path>,
    max_bytes: u64,
    retain: usize,
) -> Result<()> {
    let sink = if enabled {
        path.and_then(|p| match open_sink(p, max_bytes, retain) {
            Ok(s) => Some(s),
            Err(e) => {
                eprintln!("[WARN] 无法打开日志文件 {}: {e}", p.display());
                None
            }
        })
    } else {
        None
    };

    let state = State { enabled, level, sink };
    if let Some(st) = STATE.get() {
        if let Ok(mut guard) = st.lock() {
            *guard = state;
        }
    } else {
        let _ = STATE.set(Mutex::new(state));
    }
    Ok(())
}

fn open_sink(path: &Path, max_bytes: u64, retain: usize) -> std::io::Result<Sink> {
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }

    // Append to the newest existing file when it still has room; otherwise start a
    // new one so restarts never clobber history.
    let max_seq = max_seq_of_dir(path);
    let newest = seq_path(path, max_seq);
    let target = if max_bytes == 0 || file_len(&newest) < max_bytes {
        newest
    } else {
        seq_path(path, max_seq + 1)
    };

    let file = OpenOptions::new().create(true).append(true).open(&target)?;
    let size = file.metadata().map(|m| m.len()).unwrap_or(0);
    cleanup(path, retain, &target);
    Ok(Sink {
        base: path.to_path_buf(),
        path: target,
        file,
        size,
        max_bytes,
        retain,
    })
}

fn write_line(sink: &mut Sink, line: &str) {
    let bytes = line.len() as u64 + 1;
    if sink.max_bytes > 0 && sink.size > 0 && sink.size + bytes > sink.max_bytes {
        roll(sink);
    }
    if writeln!(sink.file, "{line}").is_ok() {
        sink.size += bytes;
        let _ = sink.file.flush();
    }
}

fn roll(sink: &mut Sink) {
    let _ = sink.file.flush();
    let next = max_seq_of_dir(&sink.base) + 1;
    let target = seq_path(&sink.base, next);
    match OpenOptions::new().create(true).append(true).open(&target) {
        Ok(file) => {
            sink.path = target;
            sink.file = file;
            sink.size = 0;
            cleanup(&sink.base, sink.retain, &sink.path);
        }
        Err(e) => {
            eprintln!("[WARN] 滚动日志失败: {e}");
        }
    }
}

pub fn write(level: Level, args: fmt::Arguments<'_>) {
    let Some(st) = STATE.get() else { return };
    let Ok(mut guard) = st.lock() else { return };
    if !guard.enabled || level < guard.level {
        return;
    }
    let line = format!("{} [{}] {}", timestamp(), level.label(), args);
    eprintln!("{line}");
    if let Some(sink) = guard.sink.as_mut() {
        write_line(sink, &line);
    }
}

#[allow(dead_code)]
pub fn debug(msg: impl AsRef<str>) {
    write(Level::Debug, format_args!("{}", msg.as_ref()));
}
pub fn info(msg: impl AsRef<str>) {
    write(Level::Info, format_args!("{}", msg.as_ref()));
}
pub fn warn(msg: impl AsRef<str>) {
    write(Level::Warn, format_args!("{}", msg.as_ref()));
}
pub fn error(msg: impl AsRef<str>) {
    write(Level::Error, format_args!("{}", msg.as_ref()));
}

fn timestamp() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or(Duration::ZERO)
        .as_secs() as i64;
    let days = secs.div_euclid(86_400);
    let sod = secs.rem_euclid(86_400);
    let (y, m, d) = civil_from_days(days);
    format!(
        "{y:04}-{m:02}-{d:02} {:02}:{:02}:{:02}Z",
        sod / 3600,
        (sod % 3600) / 60,
        sod % 60
    )
}

fn civil_from_days(z: i64) -> (i64, i64, i64) {
    let z = z + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = mp + if mp < 10 { 3 } else { -9 };
    (y + if m <= 2 { 1 } else { 0 }, m, d)
}

// ===== rotation helpers =====

/// Split `<dir>/<stem><ext>` so rolled files can be named `<stem>_001<ext>`.
fn split_path(path: &Path) -> (PathBuf, String, String) {
    let dir = path
        .parent()
        .map(|p| p.to_path_buf())
        .unwrap_or_else(|| PathBuf::from("."));
    let stem = path
        .file_stem()
        .map(|s| s.to_string_lossy().into_owned())
        .unwrap_or_else(|| "app".into());
    let ext = path
        .extension()
        .map(|s| format!(".{}", s.to_string_lossy()))
        .unwrap_or_else(|| ".log".into());
    (dir, stem, ext)
}

fn seq_path(base: &Path, seq: u32) -> PathBuf {
    let (dir, stem, ext) = split_path(base);
    if seq == 0 {
        return dir.join(format!("{stem}{ext}"));
    }
    dir.join(format!("{stem}_{seq:03}{ext}"))
}

/// Sequence number encoded in a file name; `None` when the name does not match.
fn seq_of_path(base: &Path, candidate: &Path) -> u32 {
    let (_, stem, ext) = split_path(base);
    let name = candidate
        .file_name()
        .map(|s| s.to_string_lossy().into_owned())
        .unwrap_or_default();
    if name == format!("{stem}{ext}") {
        return 0;
    }
    let prefix = format!("{stem}_");
    if !name.starts_with(&prefix) || !name.ends_with(&ext) {
        return 0;
    }
    let digits = &name[prefix.len()..name.len() - ext.len()];
    if digits.is_empty() || !digits.chars().all(|c| c.is_ascii_digit()) {
        return 0;
    }
    digits.parse().unwrap_or(0)
}

/// Highest sequence number present next to `base` (0 when only the base file exists).
fn max_seq_of_dir(base: &Path) -> u32 {
    let (dir, _, _) = split_path(base);
    let Ok(entries) = std::fs::read_dir(dir) else {
        return 0;
    };
    entries
        .filter_map(|e| e.ok())
        .map(|e| seq_of_path(base, &e.path()))
        .max()
        .unwrap_or(0)
}

fn file_len(path: &Path) -> u64 {
    std::fs::metadata(path).map(|m| m.len()).unwrap_or(0)
}

/// Delete the oldest files until at most `retain` remain; never deletes `current`.
fn cleanup(base: &Path, retain: usize, current: &Path) {
    let (dir, _, _) = split_path(base);
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<(u32, PathBuf)> = entries
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| p.is_file())
        .map(|p| (seq_of_path(base, &p), p))
        .filter(|(seq, p)| *seq > 0 || *p == base)
        .collect();
    files.sort_by_key(|(seq, _)| *seq);

    let keep = retain.max(1);
    while files.len() > keep {
        let (_, oldest) = files.remove(0);
        if oldest != current {
            let _ = std::fs::remove_file(&oldest);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn civil_date() {
        assert_eq!(civil_from_days(0), (1970, 1, 1));
        assert_eq!(civil_from_days(20_769), (2026, 11, 12));
    }

    #[test]
    fn level_parse() {
        assert_eq!(Level::parse("TRACE"), Level::Debug);
        assert_eq!(Level::parse("warning"), Level::Warn);
        assert_eq!(Level::parse("Information"), Level::Info);
        assert_eq!(Level::parse("FATAL"), Level::Error);
        assert_eq!(Level::parse("?"), Level::Info);
    }

    #[test]
    fn rotates_and_retains_three_files() {
        let dir = std::env::temp_dir().join(format!("rustanytray-log-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("demo.log");

        init(Level::Info, Some(&path), 8 * 1024, 3).unwrap();
        let pad = "x".repeat(60);
        for i in 0..1500 {
            info(format!("line {i} {pad}"));
        }

        let mut files: Vec<PathBuf> = std::fs::read_dir(&dir)
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.path())
            .filter(|p| p.extension().map(|e| e == "log").unwrap_or(false))
            .collect();
        files.sort();
        assert!(
            files.len() <= 3,
            "retained {} files: {:?}",
            files.len(),
            files
        );
        assert!(!files.is_empty());
        for f in &files {
            let len = std::fs::metadata(f).unwrap().len();
            assert!(len <= 8 * 1024 + 256, "{} is {len} bytes", f.display());
        }

        // Restart must not clobber existing history.
        init(Level::Info, Some(&path), 8 * 1024, 3).unwrap();
        info("after restart");
        let after = std::fs::read_dir(&dir).unwrap().count();
        assert!(after <= 3 && after >= 1);

        let _ = std::fs::remove_dir_all(&dir);
    }
}
