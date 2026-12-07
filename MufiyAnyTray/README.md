# MufiyAnyTray

基于 [Mufiy](https://doc.mufiy.com/) 的跨平台 WebApp 托盘调度工具，是 [AnyTray](../AnyTray.WinForms) 的 .NET 跨平台移植。
一套代码 / 一份产物运行在 **Windows、Linux、macOS**：常驻托盘 → 拉起本地服务 → 从控制台输出解析 URL → 打开界面。

配置格式与 `MufiyAnyTray.json` 完全兼容，同一份 json 可以三个实现通用（`Browser.Mode` 多了一个 `Embedded`，`Kind` 只实现兜底需要的几种）。

## 环境要求

- .NET SDK 10.0 及以上（目标框架 `net10.0`，不带 `-windows` 后缀，这是跨平台运行期 TFM）
- NuGet 私有源：`https://nuget.mufiy.com/v3/index.json`（仓库内 `nuget.config` 已配好）
- 内嵌窗口模式需要各平台的浏览器内核（启动时会探测，缺失自动回退到浏览器应用窗口）：
  - Windows：WebView2 Runtime（一般随 Edge 一起装）
  - Linux：WebKitGTK（`libwebkit2gtk-4.1`）+ SDL2 / GTK3 运行库
  - macOS：系统自带的 WKWebView

WebView2 的承载层只有 1 MB 级（`Microsoft.Web.WebView2.Core.dll` + `WebView2Loader.dll`），运行时由系统提供；
程序包的大头是 Mufiy 的渲染栈（SkiaSharp / HarfBuzz / SDL）与字体，与是否启用内嵌窗口无关。

## 构建与运行

```bash
dotnet build -c Release
cd bin/Release/net10.0
./MufiyAnyTray            # 读取同目录下的 MufiyAnyTray.json
./MufiyAnyTray cfg.json   # 指定配置
./MufiyAnyTray --check    # 只校验配置并打印摘要（含 WebView 可用性与 profile 路径）
./MufiyAnyTray --help
```

出包用构建脚本，一次完成「发布 → 裁剪 → 清中间文件」：

```bash
pwsh -File scripts/build.ps1          # Windows；-DropEmojiFont 再省 33 MB
bash scripts/build.sh                 # Linux / macOS
```

脚本按当前 RID 发布，只保留本机 `runtimes/` 那一份原生库，删掉 `.pdb` 与 `.xml` 文档，
再把 `bin/`、`obj/` 整个清掉：未裁剪的 Release 发布约 204 MB，裁剪后 90 MB（字体占 52 MB），
`bin/` 的 1.5 GB 中间产物归零。手写发布命令时记得自己加 `-p:DebugType=none`，否则 pdb 会一起拷出来。

```bash
dotnet publish -c Release -r win-x64 --self-contained false -p:DebugType=none
dotnet publish -c Release -r linux-x64 --self-contained false -p:DebugType=none
dotnet publish -c Release -r osx-arm64 --self-contained false -p:DebugType=none
```

## 启动规则（与 AnyTray 一致）

- **不带参数**：读 exe 所在目录下与 exe 同名的 json。`MufiyAnyTray` → `MufiyAnyTray.json`；把 exe 改名成 `abc` / `abc.exe` 就找 `abc.json`。**找不到直接报错退出，不生成模板**（会往 `logs/` 写一条错误日志，并在 Windows 下弹错误框）。
- **带参数**：用 `args[0]` 作为配置路径；文件不存在时先写一份默认模板，再报错退出。

## 配置

与 AnyTray 相同结构：`Settings` + `App`（`Service` / `Browser`）。示例见仓库根目录 `MufiyAnyTray.json`（构建时复制到输出目录）。

JSON 用 `System.Text.Json`（net10.0 内建，不依赖 Newtonsoft）。解析选项与 Newtonsoft 时代保持一致：属性名不区分大小写、
允许注释与尾逗号、允许数字写成字符串（`"Port": "53080"`）、未知字段忽略。生成模板时不转义中文与 URL。

### Settings

| 字段 | 说明 | 默认 |
|---|---|---|
| `MutexName` | 实例锁名；留空按 `App.Id` 派生 | `""` |
| `PipeName` | 控制通道名；留空按 `App.Id` 派生 | `""` |
| `EdgeAppIdPrefix` | PWA 的 `--app-id` 前缀 | `anytray-` |
| `BalloonTipMs` | 兼容字段（Mufiy 无系统气泡，提示走托盘文本 + 状态窗 + 日志） | `3000` |
| `WatchConfigFile` | 配置变更时提示「重新加载配置」 | `true` |
| `Logging` | 日志设置，见下 | — |

### Settings.Logging

| 字段 | 说明 | 默认 |
|---|---|---|
| `Enabled` | 是否写日志 | `true` |
| `Level` | `Verbose` / `Debug` / `Information` / `Warning` / `Error` / `Fatal` | `Information` |
| `Directory` | 日志目录（相对配置目录或绝对路径） | `logs` |
| `FileName` | 日志文件名；留空用 `App.Id + ".log"` | `""` |
| `FileSizeLimitMB` | 单文件大小上限，写满滚动 | `3` |
| `RetainedFileCount` | 最多保留文件数（含当前文件） | `3` |

滚动后文件名形如 `dsh.log`、`dsh_001.log`、`dsh_002.log`；服务进程的 stdout / stderr 逐行记入同一个文件，前缀 `[out]` / `[err]`。

### App

| 字段 | 说明 |
|---|---|
| `Id` | 唯一标识，用于派生锁名 / 控制通道名 / app-id |
| `Name` | 托盘提示与状态窗显示名 |
| `IconFile` | 图标路径，**以 png 为源资产**；写 `.ico` 时托盘自动换用同名 png（Mufiy 托盘 API 只吃图片）。留空则用 `assets/icon.png` |
| `AutoStart` | 启动时自动拉起服务并打开界面 |

### App.Service

| 字段 | 说明 |
|---|---|
| `FileName` / `Arguments` | 要启动的命令；参数支持 `{Port}` 占位符 |
| `WorkingDirectory` | 工作目录，留空用程序目录 |
| `CreateNoWindow` | 不创建控制台窗口（仅 Windows 有意义） |
| `Port` | 服务端口：用于停止服务（按端口找 PID）与兜底判断 |
| `UrlSource` | `Console`（stdout 正则） / `Hook`（JS 脚本） / `Fixed`（固定地址） / `None`（不打开） |
| `UrlRegex` | Console 模式的 URL 正则 |
| `UrlFixed` | Fixed 模式的地址，支持 `{Port}` |
| `UrlHook` | Hook 模式脚本：`ScriptFile` / `Script` / `TimeoutMs` |

Hook 脚本契约与 AnyTray 相同：定义 `parse(line)` 返回 URL 或 `null`，引擎注入 `PORT` 与 `APP_ID`，实例长期复用可跨行保存状态（示例见 `hooks/dsh_url.js`）。

### App.Browser

| `Mode` | 行为 |
|---|---|
| `Embedded`（默认） | 用 Mufiy WebView 开一个框架内窗口，三平台一致 |
| `App` | 按 `Kind` 用浏览器应用窗口打开（Chromium 系 `--app`；`Kind=Firefox` 改走 kiosk） |
| `Kiosk` / `FirefoxKiosk` | Firefox `--kiosk` 全屏窗口，独立 profile |
| `EdgePwa` / `ChromePwa` / `ChromiumPwa` | 旧写法，等价于 `Mode=App` + 对应 `Kind` |
| `Default` | 系统默认浏览器 |
| `None` | 不打开界面 |

| 其它字段 | 说明 |
|---|---|
| `Kind` | `Edge` / `Chrome` / `Chromium` / `Firefox` / `System`，留空按 Edge→Chrome→Chromium 探测。其余取值（Brave/Vivaldi/Opera/Custom）本版未实现，会写一条日志后按自动探测处理 |
| `ProfileDir` | 浏览器 profile 目录；留空用 `%LOCALAPPDATA%/MufiyAnyTray/Profiles/<AppId>`，相对路径按配置文件目录解析 |
| `AppId` / `StartUrl` / `ExtraArgs` | 与原版一致 |

打开界面按「首选方式 → 内嵌窗口 → 默认浏览器」逐级回退，每一级失败都会写日志说明原因：
内嵌窗口不可用（Windows 缺 WebView2 Runtime、Linux 缺 WebKitGTK）时不会白屏，会退到浏览器应用窗口；
首选浏览器没装则退到内嵌，再退到默认浏览器。

`Kind=Firefox` 在本版走 `--kiosk`：Firefox 桌面端没有 `--app` 等价物，PWA 只能从地址栏手动安装，
所以跨平台拿不到「和 Edge 一样」的应用窗口。真要那种体验请用 WinForms / Rust 版的 Taskbar Tab。

补充一条启动语义：启动服务前会先探测 `Service.Port`，如果端口已在监听（例如服务是随系统启动的），
就直接复用、不再重复拉起，避免端口冲突与双实例。

## 托盘菜单

打开界面 / 启动·停止服务 / 重启服务 / 清除缓存 / 重新加载配置 / 状态·关于 / 退出。
主窗口是隐形的「托盘宿主窗口」，程序不占任务栏；状态窗从菜单打开，关闭只是隐藏。

## 与 AnyTray 的实现差异

| 能力 | AnyTray（WinForms） | 本实现（Mufiy） |
|---|---|---|
| 单实例 | `Global\` 互斥体 + 命名管道 | 配置文件旁锁文件（`FileShare.None` / flock）+ 本机回环 TCP 控制端口 |
| 停服务 | `netstat` 找 PID | 先 `Kill(entireProcessTree)`，再按端口清理（Win `netstat`、mac `lsof`、Linux `lsof`/`ss`/`fuser`） |
| 端口探测 | `netstat` | 直接连 `127.0.0.1:port`，三平台一致且更快 |
| 界面 | Edge PWA / 默认浏览器 | 新增 Mufiy WebView 内嵌窗口，PWA / 默认浏览器保留 |
| 提示 | 托盘气泡 | 托盘提示文本 + 状态窗 + 日志（跨平台不依赖系统通知 API） |
| 托盘图标 | `.ico` / `SystemIcons` | png 为源（png → 同名 ico 派生给 exe 与快捷方式） |
| 日志 | Serilog 3MB × 3 | 相同 |
| 启动配置规则 / 配置格式 / Hook 契约 | — | 完全一致 |

## 目录

```
Program.cs            入口：参数、配置、单实例、MufiyApp 构建与运行
Global.cs             Mufiy 类型别名
Models/AppConfig.cs   配置模型
Services/ConfigService.cs  配置加载、校验、默认模板
Services/LogService.cs     Serilog 文件日志（按大小滚动）
Services/AppRuntime.cs     服务进程、URL 发现、界面打开
Services/BrowserService.cs 跨平台浏览器发现与应用窗口 / kiosk 启动
Services/WebViewSupport.cs  内嵌 WebView 可用性探测（WebView2 / WebKitGTK）
Services/JsUrlHook.cs      Jint 驱动的 URL 解析 Hook
Services/PortUtil.cs       端口探测、按端口找/杀进程
Services/SingleInstance.cs 锁文件 + TCP 控制通道
Services/TrayApp.cs        托盘图标、菜单、定时状态刷新、配置监听
Windows/TrayHostWindow.cs  隐形主窗口
Windows/EmbeddedWebWindow.cs 内嵌 WebView 窗口
Windows/StatusWindow.cs    状态 / 关于窗口
hooks/dsh_url.js     Hook 脚本示例
scripts/build.ps1    出包脚本（发布 → 裁剪 → 清中间文件）
scripts/build.sh     同上，Linux / macOS
assets/icon.png      图标母版（1024×1024，唯一源资产）
assets/icon.ico      Windows 派生：exe 资源 / 快捷方式
assets/icon.icns     macOS 派生：.app 打包用
```

## 图标

源资产只有一张 `assets/icon.png`，各平台格式都由它派生：

| 平台 | 格式 | 用途 |
|---|---|---|
| Windows | `assets/icon.ico` | exe 资源（csproj `ApplicationIcon`）、`.lnk` 快捷方式、资源管理器。**裸 png 会显示空白图标**，因为 Shell 只认图标资源 |
| macOS | `assets/icon.icns` | `.app` 的 `CFBundleIconFile`；打包时放进 `Contents/Resources` |
| Linux | `assets/icon.png` | `.desktop` 的 `Icon=` 可直接给 png 路径（也可装进 hicolor 主题目录） |
| 托盘（三平台） | `assets/icon.png` | Mufiy 的 `NotifyIcon.Icon` 只接受图片，所以托盘永远读 png |

派生命令（`repos/tools/icongen.py`，需要 Pillow；仓库已提交 ico/icns，正常构建不依赖 Python）：

```bash
python ../tools/icongen.py ico  assets/icon.png   # -> icon.ico（16~256 全 32bpp DIB 帧）
python ../tools/icongen.py icns assets/icon.png   # -> icon.icns
python ../tools/icongen.py art  assets/icon.png   # 重画占位母版
```

`App.IconFile` 写成 `.ico` 也不会让托盘变空白 —— 加载时会自动换用同名 `.png`。
