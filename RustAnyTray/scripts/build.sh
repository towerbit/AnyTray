#!/usr/bin/env bash
# 构建 RustAnyTray，导出可运行产物到 dist/，然后清掉 target/ 里的中间文件。
#
# 用法：
#   scripts/build.sh              # release 构建 + 清理全部中间产物
#   scripts/build.sh --debug      # 调试构建（带控制台）
#   scripts/build.sh --keep       # 保留依赖缓存，只删 incremental 与 *.pdb
#   scripts/build.sh --no-clean   # 只构建并导出，不清理
#
# Rust 的中间产物（boa_engine / tao / tray-icon）动辄 2 GB 以上，
# 真正要交付的只有 exe 加几个资源文件，所以顺序固定为：
#     构建 → 复制产物到 dist/ → 删除 target/

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
target="$root/target"
dist="$root/dist"

debug=0
keep=0
no_clean=0
for arg in "$@"; do
    case "$arg" in
        --debug | -d) debug=1 ;;
        --keep | -k) keep=1 ;;
        --no-clean) no_clean=1 ;;
        -h | --help)
            sed -n '2,17p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *)
            echo "未知参数: $arg" >&2
            exit 2
            ;;
    esac
done

cd "$root"

# cargo 可能不在 PATH 上（rustup 默认装在 ~/.cargo/bin）
cargo_bin="${CARGO:-}"
if [ -z "$cargo_bin" ]; then
    if [ -x "$HOME/.cargo/bin/cargo" ]; then
        cargo_bin="$HOME/.cargo/bin/cargo"
    elif command -v cargo >/dev/null 2>&1; then
        cargo_bin="$(command -v cargo)"
    else
        echo "找不到 cargo：请确认 rustup / cargo 已安装并在 PATH 或 ~/.cargo/bin 下" >&2
        exit 1
    fi
fi

profile=release
cargo_args=(build --release)
if [ "$debug" -eq 1 ]; then
    profile=debug
    cargo_args=(build --features console)
fi

dir_size() {
    if [ ! -d "$1" ]; then
        echo "0"
        return
    fi
    du -sm "$1" 2>/dev/null | cut -f1
}

# 增量的中间文件是 target 里最容易被忽略的一大块，构建时先关掉
export CARGO_INCREMENTAL=0

before="$(dir_size "$target")"
echo "==> cargo ${cargo_args[*]}"
"$cargo_bin" "${cargo_args[@]}"

built="$target/$profile/rustanytray.exe"
[ -f "$built" ] || built="$target/$profile/rustanytray"
if [ ! -f "$built" ]; then
    echo "没找到构建产物：$target/$profile/rustanytray[.exe]" >&2
    exit 1
fi

echo "==> 导出到 dist/"
mkdir -p "$dist"
cp -f "$built" "$dist/$(basename "$built")"
# build.rs 已把 exe 同名 json、assets、hooks 放进 target/<profile>，一并带走
for item in rustanytray.json assets hooks; do
    if [ -e "$target/$profile/$item" ]; then
        cp -rf "$target/$profile/$item" "$dist/"
    fi
done
echo "    产物：dist/$(basename "$built")（$(du -m "$dist/$(basename "$built")" | cut -f1) MB）"

if [ "$no_clean" -eq 1 ]; then
    echo "==> 已跳过清理（--no-clean）"
    echo "    target/ 现在占用 ${before} MB"
    exit 0
fi

if [ "$keep" -eq 1 ]; then
    echo "==> 清理中间文件（保留依赖缓存）"
    rm -rf "$target/debug" "$target/release/incremental"
    find "$target" -name '*.pdb' -type f -delete 2>/dev/null || true
else
    echo "==> 删除 target/（中间产物全清）"
    "$cargo_bin" clean
fi

after="$(dir_size "$target")"
echo "    target/：${before} MB → ${after} MB"
echo "    下次构建会重新编译依赖（boa_engine / tao 比较慢），这是省磁盘的代价。"
