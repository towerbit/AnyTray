# AnyTray

配置驱动的 WebApp 托盘调度工具，同一套思路的三种实现：**Windows 原生 C#（WinForms）**、**跨平台 C#（Mufiy）**、**跨平台 Rust**。三者共用同一份 JSON 配置格式，换实现不用换配置。

思路来自 [DshTray](https://github.com/towerbit/DshTray)：很多服务（`dsh web` 这类）本身只提供本地 HTTP 界面，跑起来就得挂一个控制台窗口，做成系统服务又太重。AnyTray 把它放到后台，托盘图标统一管理，界面用浏览器的 `--app` 应用窗口打开（或框架内嵌 WebView），看起来就像个独立应用。

采用 **winsw 风格**：**一个配置文件 = 一个实例 = 一个 WebApp**。要管多个服务，就跑多个实例、各带各的配置，互不干扰。

## 三个实现

| 目录 | 技术栈 | 平台 | 构建 | 特点 |
|---|---|---|---|---|
| [`AnyTray.WinForms`](AnyTray.WinForms/) | C# / WinForms `NotifyIcon` + Edge PWA | Windows | `net462` / `net8.0-windows` / `net10.0-windows` | 原生实现，net462 版体积最小（托管代码 + 3 个 dll，无运行时依赖） |
| [`MufiyAnyTray`](MufiyAnyTray/) | C# / [Mufiy](https://doc.mufiy.com/) + NativeWebView | Windows / Linux / macOS | `net10.0` | 内嵌 WebView 窗口（`Browser.Mode = Embedded`），一套代码一份产物三平台跑 |
| [`RustAnyTray`](RustAnyTray/) | Rust / tao + tray-icon + Boa JS | Windows / Linux / macOS | `cargo` | 单静态 exe，无运行时依赖；GUI 子系统不闪控制台 |

选型建议：

- 只跑 Windows、要**最小分发体积** → `AnyTray.WinForms` 的 net462
- 要**跨平台**但想留在 .NET 生态、偏好内嵌窗口 → `MufiyAnyTray`
- 要**跨平台 + 零运行时依赖**（一台机器上什么都没有也能跑） → `RustAnyTray`

## 共同约定

三个实现的行为刻意保持一致，配置可以互相对拷：

- **配置文件按 exe 名找**：无参数启动时读 exe 同目录、与 exe 同名的 json —— `AnyTray.exe` → `AnyTray.json`，改名为 `abc.exe` 就找 `abc.json`；找不到**直接报错退出**，不自动生成模板。带参数时第一个参数即配置路径，文件不存在会先写一份默认模板再报错。
- **配置结构**：`Settings`（实例锁、PWA 前缀、日志…）+ `App`（`Id` / `Name` / `IconFile` / `AutoStart` + `Service` + `Browser`）。
- **URL 发现**：`Service.UrlSource` 取 `Console`（从服务控制台输出按正则抓）、`Hook`（走 `hooks/` 里的 JS 脚本自己解析）、`Fixed`（写死）或 `None`。
- **就绪判定**：`Service.Ready` 决定「什么时候可以开窗」——`Console`（等控制台出现就绪标记，如 ASP.NET Core 的 `Application started`）、`Port`、`Http`、`Delay`、`None`。放行前进程就退出会立刻报退出码和尾部输出，不会干等超时。WinForms 与 Rust 版均已实现，字段名一致。
- **界面打开方式**：`Browser.Mode` 取 `App`（浏览器应用窗口）/ `Default` / `None`，`Browser.Kind` 选 Edge / Chrome / Chromium / Brave / Vivaldi / Opera / Firefox / System / Custom（留空自动探测）；Mufiy 版另有 `Embedded`（框架内嵌 WebView，默认值），它的 `Kind` 只实现兜底需要的 Edge / Chrome / Chromium / Firefox / System，且内嵌窗口不可用时会自动回退到应用窗口。
- **日志**：单文件 3MB 滚动、最多保留 3 个，默认落在配置目录的 `logs/` 下。后台服务的 stdout / stderr 逐行入库（前缀 `[out]` / `[err]`），所以服务不弹控制台也能查启动失败、端口占用、URL 没抓到之类的问题。
- **单实例**：WinForms 用互斥体 + 命名管道，Rust 用文件锁 + 本机 TCP 控制端口，锁名都由 `App.Id` 派生。重复启动会转成「让已运行实例打开窗口」。

## 快速上手

Windows 上最省事的一份（net462，拷过去就能跑）：

```bash
git clone https://github.com/towerbit/AnyTray.git
cd AnyTray/AnyTray.WinForms
dotnet build -c Release -f net462
# 产物在 bin/Release/net462/，整个目录拷走，改 exe 名记得同步改同名 json
```

跨平台内嵌窗口版：

```bash
cd AnyTray/MufiyAnyTray
pwsh -File scripts/build.ps1     # 发布 → 裁剪 → 清 bin/obj，产物在 dist/（约 90 MB）
```

跨平台零依赖版：

```bash
cd AnyTray/RustAnyTray
pwsh -File scripts/build.ps1     # 构建 → 导出 dist/ → 清 target/（默认全清）
```

## 配置示例

最小的 `dsh.json`（`Service` 起服务，`Console` 抓 URL，Edge 应用窗口打开）：

```json
{
  "Settings": { "EdgeAppIdPrefix": "anytray-", "BalloonTipMs": 3000 },
  "App": {
    "Id": "dsh",
    "Name": "DeepSeek Harness",
    "IconFile": "assets/icon.png",
    "AutoStart": true,
    "Service": {
      "FileName": "cmd",
      "Arguments": "/c dsh web --no-open --port {Port}",
      "CreateNoWindow": true,
      "Port": 53080,
      "UrlSource": "Console",
      "UrlRegex": "http://127\\.0\\.0\\.1:[^\\s]+\\?token=[^\\s]+"
    },
    "Browser": { "Mode": "EdgePwa" }
  }
}
```

各字段的完整说明见对应工程的 README，三份内容基本一致，差异只在平台特有能力。

## 目录结构

```
AnyTray/
├── AnyTray.WinForms/     # Windows 原生版（C# / WinForms）
│   ├── AnyTray.csproj
│   ├── AnyTray.json      # 示例配置
│   ├── Services/         # 配置、服务调度、浏览器、日志、图标
│   └── assets/ hooks/
├── MufiyAnyTray/         # 跨平台托管控件版（C# / Mufiy）
│   ├── MufiyAnyTray.csproj
│   ├── MufiyAnyTray.json
│   ├── Services/ Windows/ scripts/
│   └── assets/ hooks/
└── RustAnyTray/          # 跨平台 Rust 版
    ├── Cargo.toml
    ├── src/              # config / instance / process / url / browser / tray / logger
    └── assets/ hooks/
```

## 文档

- [`AnyTray.WinForms/README.md`](AnyTray.WinForms/README.md) — 完整的配置字段表、Hook 脚本写法、日志与菜单行为
- [`MufiyAnyTray/README.md`](MufiyAnyTray/README.md) — 跨平台差异、内嵌 WebView 模式、三平台发布方法
- [`RustAnyTray/README.md`](RustAnyTray/README.md) — 与 C# 版的模块对应关系、跨平台单实例与停服务实现

## 许可

见 [`AnyTray.WinForms/LICENSE.txt`](AnyTray.WinForms/LICENSE.txt)。
