<#
.SYNOPSIS
    构建 RustAnyTray，导出可运行产物到 dist/，然后清掉 target/ 里的中间文件。

.DESCRIPTION
    Rust 的中间产物（尤其 boa_engine / tao / tray-icon 这些大依赖）动辄 2 GB 以上，
    而真正要交付的只有 exe 加几个资源文件。这个脚本把顺序固定成：

        构建 → 复制 exe / 配置模板 / 资源到 dist/ → 删除 target/

    默认连 target/ 整个删掉（-KeepTarget 可保留依赖缓存，只清增量目录与调试符号，
    下次构建快很多但磁盘占用仍然较大）。构建失败时不会清理，方便排查。

.PARAMETER DebugBuild
    构建调试版（带控制台窗口，`--features console`），用于本地排错。
    默认构建 release（GUI 子系统、无控制台、opt-level=s + LTO + strip）。

.PARAMETER KeepTarget
    保留 target/ 依赖缓存，只删除 incremental 目录与 *.pdb。
    适合连续开发；正式出包建议不加这个开关。

.PARAMETER NoClean
    完全跳过清理，只构建并导出产物。

.EXAMPLE
    pwsh -File .\scripts\build.ps1
    构建 release 并清理全部中间文件。

.EXAMPLE
    pwsh -File .\scripts\build.ps1 -DebugBuild -KeepTarget
    构建调试版并保留依赖缓存。
#>
param(
    [switch]$DebugBuild,
    [switch]$KeepTarget,
    [switch]$NoClean
)

$ErrorActionPreference = 'Stop'
# 中文提示在非 UTF-8 代码页的终端里会变乱码，统一一下输出编码
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$root = Split-Path -Parent $PSScriptRoot
$target = Join-Path $root 'target'
$dist = Join-Path $root 'dist'
$profileName = if ($DebugBuild) { 'debug' } else { 'release' }

function Get-DirSizeMB([string]$path) {
    if (-not (Test-Path $path)) { return 0 }
    $bytes = (Get-ChildItem $path -Recurse -File -ErrorAction SilentlyContinue |
        Measure-Object -Property Length -Sum).Sum
    if (-not $bytes) { return 0 }
    return [math]::Round($bytes / 1MB, 1)
}

Push-Location $root
try {
    # 增量的中间文件是 target 里最容易被忽略的一大块，构建时先关掉
    $env:CARGO_INCREMENTAL = '0'

    # cargo 可能不在 PATH 上（rustup 默认装在 ~/.cargo/bin）
    $cargo = $env:CARGO
    if (-not $cargo) {
        $candidate = Join-Path $HOME '.cargo\bin\cargo.exe'
        if (Test-Path $candidate) { $cargo = $candidate }
    }
    if (-not $cargo) {
        $cmd = Get-Command cargo -ErrorAction SilentlyContinue
        if ($cmd) { $cargo = $cmd.Source }
    }
    if (-not $cargo) { throw '找不到 cargo：请确认 rustup / cargo 已安装并在 PATH 或 ~\.cargo\bin 下' }

    $cargoArgs = @('build')
    if ($DebugBuild) {
        $cargoArgs += @('--features', 'console')
    }
    else {
        $cargoArgs += '--release'
    }

    "==> cargo $($cargoArgs -join ' ')"
    $beforeMB = Get-DirSizeMB $target
    & $cargo @cargoArgs
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build 失败（退出码 $LASTEXITCODE），未清理 target/，方便排查"
    }

    $built = Join-Path $target "$profileName\rustanytray.exe"
    if (-not (Test-Path $built)) { throw "没找到构建产物：$built" }

    "==> 导出到 dist/"
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    Copy-Item $built (Join-Path $dist 'rustanytray.exe') -Force
    # build.rs 已把 exe 同名 json、assets、hooks 放进 target\<profile>，一并带走
    foreach ($item in @("rustanytray.json", "assets", "hooks")) {
        $src = Join-Path $target "$profileName\$item"
        if (Test-Path $src) {
            Copy-Item $src (Join-Path $dist $item) -Recurse -Force
        }
    }
    $exeMB = [math]::Round((Get-Item (Join-Path $dist 'rustanytray.exe')).Length / 1MB, 1)
    "    产物：dist\rustanytray.exe（$exeMB MB）"

    if ($NoClean) {
        "==> 已跳过清理（-NoClean）"
        "    target/ 现在占用 $beforeMB MB"
        return
    }

    if ($KeepTarget) {
        "==> 清理中间文件（保留依赖缓存）"
        foreach ($path in @("$target\debug", "$target\release\incremental")) {
            if (Test-Path $path) { Remove-Item $path -Recurse -Force -ErrorAction SilentlyContinue }
        }
        Get-ChildItem $target -Recurse -Include *.pdb -File -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction SilentlyContinue
    }
    else {
        "==> 删除 target/（中间产物全清）"
        & $cargo clean
        if ($LASTEXITCODE -ne 0) { throw "cargo clean 失败（退出码 $LASTEXITCODE）" }
    }

    $afterMB = Get-DirSizeMB $target
    "    target/：$beforeMB MB → $afterMB MB"
    "    下次构建会重新编译依赖（boa_engine / tao 比较慢），这是省磁盘的代价。"
}
finally {
    Pop-Location
}
