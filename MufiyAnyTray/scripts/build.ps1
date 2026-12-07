<#
.SYNOPSIS
    构建 MufiyAnyTray，导出可运行产物到 dist/，然后清掉 bin/ 与 obj/ 里的中间文件。

.DESCRIPTION
    Mufiy 的发布目录默认会把所有平台的 runtimes 副本、调试符号（.pdb）和 XML 文档一起拷出来，
    单次 Release 发布接近 700 MB，而实际运行只需要本机 RID 的那一份加几个资源。
    这个脚本把顺序固定成：

        publish → 只留本机 RID 的原生库 → 删 .pdb / .xml → 删 bin、obj

    裁剪后同目录一般落在 60~100 MB 量级（大头是 Mufiy.Fonts 的字体）。
    构建失败时不会清理，方便排查。

    WebView2 的承载层（Microsoft.Web.WebView2.Core.dll + WebView2Loader.dll）只有 1 MB 级，
    运行时由系统提供，不会随包分发。

.PARAMETER Runtime
    目标 RID，默认取当前机器（如 win-x64）。跨平台出包时用它覆盖。

.PARAMETER DropEmojiFont
    删掉 NotoColorEmoji*.ttf（约 33 MB）。托盘 + WebView 场景基本用不到彩色 emoji 字体；
    如果自绘界面里要显示 emoji，就别加这个开关。

.PARAMETER KeepTarget
    保留 bin/ 与 obj/（只删其中的 .pdb）。适合连续开发。

.PARAMETER NoClean
    完全跳过清理，只构建并裁剪 dist/。

.EXAMPLE
    pwsh -File .\scripts\build.ps1
    构建 release、裁剪 dist/、清空 bin 与 obj。

.EXAMPLE
    pwsh -File .\scripts\build.ps1 -KeepTarget -DropEmojiFont
    保留中间产物，同时去掉 emoji 字体。
#>
param(
    [string]$Runtime = '',
    [switch]$DropEmojiFont,
    [switch]$KeepTarget,
    [switch]$NoClean
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$binDir = Join-Path $root 'bin'
$objDir = Join-Path $root 'obj'
$project = Join-Path $root 'MufiyAnyTray.csproj'

if (-not $Runtime) { $Runtime = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier }
# 当前系统的通用原生库目录（win / osx / linux / unix），与本机 RID 一起保留
$family = switch -Wildcard ($Runtime) {
    'win*'   { 'win' }
    'osx*'   { 'osx' }
    'linux*' { 'linux' }
    default  { '' }
}

function Get-DirSizeMB([string]$path) {
    if (-not (Test-Path $path)) { return 0 }
    $bytes = (Get-ChildItem $path -Recurse -File -ErrorAction SilentlyContinue |
        Measure-Object -Property Length -Sum).Sum
    if (-not $bytes) { return 0 }
    return [math]::Round($bytes / 1MB, 1)
}

Push-Location $root
try {
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue)?.Source
    if (-not $dotnet) { throw '找不到 dotnet：请确认 .NET SDK 已安装并在 PATH 上' }

    # 首次构建 obj/ 里没有 assets 文件，需要先按常规还原一次
    if (-not (Test-Path (Join-Path $objDir 'project.assets.json'))) {
        "==> dotnet restore"
        & $dotnet restore $project
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore 失败（退出码 $LASTEXITCODE）" }
    }

    "==> dotnet publish -c Release -r $Runtime"
    if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
    & $dotnet publish $project -c Release -r $Runtime --self-contained false `
        -p:DebugType=none -p:AllowedReferenceRelatedFileExtensions=none -o $dist --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE），未清理 bin/obj" }

    $rawMB = Get-DirSizeMB $dist
    "    发布原始：$rawMB MB"

    "==> 裁剪：只留 $Runtime 的原生库，删 .pdb / .xml"
    $runtimes = Join-Path $dist 'runtimes'
    if (Test-Path $runtimes) {
        $keep = @($Runtime, $family) | Where-Object { $_ }
        foreach ($dir in (Get-ChildItem $runtimes -Directory)) {
            if ($keep -notcontains $dir.Name) {
                Remove-Item -LiteralPath $dir.FullName -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
    foreach ($f in (Get-ChildItem $dist -Recurse -File -ErrorAction SilentlyContinue)) {
        if ($f.Extension -in '.pdb', '.xml') {
            Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue
        }
    }

    if ($DropEmojiFont) {
        "==> 删除 emoji 字体"
        foreach ($f in (Get-ChildItem (Join-Path $dist 'assets\Fonts') -File -ErrorAction SilentlyContinue |
                        Where-Object { $_.Name -like 'NotoColorEmoji*' })) {
            Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue
        }
    }

    # 运行期数据不进包：日志与 profile 都是首次运行才生成
    foreach ($junk in @('logs', 'profiles')) {
        $p = Join-Path $dist $junk
        if (Test-Path $p) { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue }
    }

    $exe = Join-Path $dist 'MufiyAnyTray.exe'
    if (-not (Test-Path $exe)) { throw "没找到发布产物：$exe" }
    $finalMB = Get-DirSizeMB $dist
    "    产物：dist\（$finalMB MB，裁剪掉 $([math]::Round($rawMB - $finalMB, 1)) MB）"

    if ($NoClean) {
        "==> 已跳过清理（-NoClean）；bin/ 现在占用 $(Get-DirSizeMB $binDir) MB"
        return
    }

    if ($KeepTarget) {
        "==> 清理调试符号（保留 bin/obj）"
        Get-ChildItem $binDir -Recurse -Include *.pdb -File -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction SilentlyContinue
    }
    else {
        "==> 删除 bin/ 与 obj/（中间产物全清）"
        foreach ($p in @($binDir, $objDir)) {
            if (Test-Path $p) { Remove-Item $p -Recurse -Force }
        }
    }

    "    bin/obj 已清理；下次构建会重新编译（首次会慢一些），这是省磁盘的代价。"
}
finally {
    Pop-Location
}
