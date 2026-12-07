#!/usr/bin/env bash
# 构建 MufiyAnyTray，导出可运行产物到 dist/，然后清掉 bin/ 与 obj/ 里的中间文件。
#
#   bash scripts/build.sh                # 按当前机器出包并清理
#   bash scripts/build.sh linux-x64      # 指定 RID
#   DROP_EMOJI=1 bash scripts/build.sh   # 顺带删掉 emoji 字体（约 33 MB）
#   KEEP_TARGET=1 bash scripts/build.sh  # 保留 bin/obj，只删 pdb
#   NO_CLEAN=1 bash scripts/build.sh     # 只发布并裁剪 dist/
#
# 发布目录默认会把所有平台的 runtimes 副本、.pdb 和 .xml 一起拷出来（约 204 MB），
# 实际只需要本机 RID 那一份，裁剪后落在 90 MB 量级（字体占 52 MB）。
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

dist="$root/dist"
project="$root/MufiyAnyTray.csproj"

dotnet_bin="${DOTNET:-$(command -v dotnet || true)}"
if [[ -z "$dotnet_bin" ]]; then
    echo "找不到 dotnet：请确认 .NET SDK 已安装并在 PATH 上" >&2
    exit 1
fi

# RID：命令行参数优先，其次 dotnet --info，最后按 uname 推断
rid="${1:-}"
if [[ -z "$rid" ]]; then
    rid="$("$dotnet_bin" --info 2>/dev/null | awk -F': *' '/RID:/{print $2; exit}')"
fi
if [[ -z "$rid" ]]; then
    case "$(uname -s)" in
        Linux)  rid="linux-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')" ;;
        Darwin) rid="osx-$(uname -m | sed 's/x86_64/x64/;s/arm64/arm64/')" ;;
        *)      rid="win-x64" ;;
    esac
fi
family="$(echo "$rid" | cut -d- -f1)"

dir_mb() { [[ -d "$1" ]] && du -sm "$1" | cut -f1 || echo 0; }

if [[ ! -f "$root/obj/project.assets.json" ]]; then
    echo "==> dotnet restore"
    "$dotnet_bin" restore "$project"
fi

echo "==> dotnet publish -c Release -r $rid"
rm -rf "$dist"
"$dotnet_bin" publish "$project" -c Release -r "$rid" --self-contained false \
    -p:DebugType=none -p:AllowedReferenceRelatedFileExtensions=none -o "$dist" --nologo

raw="$(dir_mb "$dist")"
echo "    发布原始：${raw} MB"

echo "==> 裁剪：只留 $rid 的原生库，删 .pdb / .xml"
if [[ -d "$dist/runtimes" ]]; then
    for d in "$dist/runtimes"/*/; do
        [[ -d "$d" ]] || continue
        name="$(basename "$d")"
        if [[ "$name" != "$rid" && "$name" != "$family" ]]; then
            rm -rf "$d"
        fi
    done
fi
find "$dist" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete

if [[ "${DROP_EMOJI:-0}" == "1" ]]; then
    echo "==> 删除 emoji 字体"
    rm -f "$dist"/assets/Fonts/NotoColorEmoji*.ttf
fi

rm -rf "$dist/logs" "$dist/profiles"

final="$(dir_mb "$dist")"
echo "    产物：dist/（${final} MB，裁剪掉 $((raw - final)) MB）"

if [[ "${NO_CLEAN:-0}" == "1" ]]; then
    echo "==> 已跳过清理（NO_CLEAN=1）；bin/ 现在占用 $(dir_mb "$root/bin") MB"
    exit 0
fi

if [[ "${KEEP_TARGET:-0}" == "1" ]]; then
    echo "==> 清理调试符号（保留 bin/obj）"
    find "$root/bin" -name '*.pdb' -delete 2>/dev/null || true
else
    echo "==> 删除 bin/ 与 obj/（中间产物全清）"
    rm -rf "$root/bin" "$root/obj"
fi

echo "    bin/obj 已清理；下次构建会重新编译（首次会慢一些），这是省磁盘的代价。"
