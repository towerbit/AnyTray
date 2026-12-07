//! Copy the sample config/assets next to the built binary, mirroring AnyTray's
//! `CopyToOutputDirectory` behaviour. Existing newer files are left untouched.

use std::env;
use std::fs;
use std::path::{Path, PathBuf};

fn main() {
    let out = PathBuf::from(env::var("OUT_DIR").expect("OUT_DIR"));
    // OUT_DIR = target/<profile>/build/<crate>-<hash>/out
    let target = out
        .parent()
        .and_then(|p| p.parent())
        .and_then(|p| p.parent())
        .expect("target profile directory")
        .to_path_buf();

    copy_newer(Path::new("AnyTray.json"), &target.join("rustanytray.json"));
    copy_newer(
        Path::new("assets/icon.png"),
        &target.join("assets/icon.png"),
    );
    // Windows 快捷方式 / 资源管理器需要 ico；托盘本身仍读 png。
    copy_newer(
        Path::new("assets/icon.ico"),
        &target.join("assets/icon.ico"),
    );
    copy_newer(
        Path::new("hooks/dsh_url.js"),
        &target.join("hooks/dsh_url.js"),
    );

    println!("cargo:rerun-if-changed=AnyTray.json");
    println!("cargo:rerun-if-changed=assets/icon.png");
    println!("cargo:rerun-if-changed=assets/icon.ico");
    println!("cargo:rerun-if-changed=hooks/dsh_url.js");
}

fn copy_newer(src: &Path, dst: &Path) {
    if !src.is_file() {
        return;
    }
    if let Some(parent) = dst.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let src_stamp = fs::metadata(src).and_then(|m| m.modified()).ok();
    let dst_stamp = fs::metadata(dst).and_then(|m| m.modified()).ok();
    if !dst.is_file() || src_stamp > dst_stamp {
        let _ = fs::copy(src, dst);
    }
}
