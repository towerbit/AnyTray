# RustAnyTray

AnyTray 的跨平台 Rust 移植：**Windows / Linux / macOS** 桌面通用，配置格式与 C# 版 AnyTray 兼容（`AnyTray.json` 可直接用）。

一个配置文件 = 一个实例 = 一个 WebApp（winsw 风格）。托盘调度后台服务、发现 URL、用浏览器应用窗口打开界面。

## 与 AnyTray 的对应关系

| AnyTray (C#) | RustAnyTray (Rust) |
|---|---|
| `Program.Main` 启动参数 | `src/main.rs`：无参找 exe 同名 json；带参保持原行为 |
| `ConfigService` / `AppConfig` | `src/config.rs`：PascalCase JSON，serde 校验 |
| `Mutex` + `NamedPipeServerStream` | `src/instance.rs`：跨平台文件锁 + 本机 TCP 控制端口 |
| `NotifyIcon` / `ContextMenuStrip` | `src/tray.rs`：tao + tray-icon，菜单一致 |
| `AppRuntime` | `src/main.rs` 的 `Core` 状态机 + `src/process.rs` |
| `Jint` 内嵌 JS Hook | `src/url.rs`：Boa JS 引擎（纯 Rust），`parse(line)` 契约不变 |
| `BrowserLauncher`（多浏览器 + 独立 profile） | `src/browser.rs`：Chromium 系 `--app` 窗口 / Firefox Taskbar Tab / 系统默认浏览器 |
| `ReadyGate` 服务就绪闸门 | `src/ready.rs`：Console / Port / Http / Delay / None 五种判定，同一套字段名 |
| `netstat` 按端口停服务 | 进程树终止 + 按端口清理残留（Windows taskkill / Unix lsof·fuser） |
| `Shell_NotifyIcon` 气泡 | 托盘提示（鼠标悬停）+ 日志文件；跨平台不依赖系统通知 API |
| Serilog 文件日志（3MB × 3 个） | `src/logger.rs`：自带按大小轮转，默认同为 3MB / 3 个 |

## 编译

```bash
cargo build --release
```

Windows 默认使用 GUI 子系统（不闪控制台窗口）。需要保留控制台时用：

```bash
cargo build --release --features console
```

构建脚本会把 `AnyTray.json` 复制为 `rustanytray.json`，并带上 `assets/` 与 `hooks/`，产物在 `target/release/`，开箱即用。分发时保持这个相对结构；把 exe 改名时，配置文件也要同步改成同名。

### 构建并清理中间产物

Rust 的 `target/` 很容易涨到 GB 级（`debug` 1.5G、`release` 700M+），真正要交付的只有 exe 和几个资源文件。用脚本构建，产物导出到 `dist/`，中间文件随手清掉：

```powershell
pwsh -File .\scripts\build.ps1                 # release 构建 → 导出 dist/ → 删除 target/
pwsh -File .\scripts\build.ps1 -DebugBuild -KeepTarget   # 调试版 + 保留依赖缓存
```

```bash
scripts/build.sh              # 同上的 bash 版本（Git Bash / Linux / macOS）
scripts/build.sh --debug --keep
```

| 开关 | 作用 |
|---|---|
| （默认） | 构建后 `cargo clean`，`target/` 归零 |
| `-KeepTarget` / `--keep` | 保留依赖缓存，只删 `debug/`、`incremental/` 与 `*.pdb` |
| `-NoClean` / `--no-clean` | 只构建并导出，不清理 |
| `-DebugBuild` / `--debug` | 调试构建（`--features console`，带控制台） |

脚本会先设 `CARGO_INCREMENTAL=0`，构建失败时跳过清理；结束时打印 `target/` 清理前后的体积。`Cargo.toml` 里 `[profile.dev] debug = 0` 也是为此：调试包不产出调试信息，体积小一个量级。

## 运行

```bash
# 无参数：读取 exe 同目录、与 exe 同名的 json
rustanytray.exe                 # -> rustanytray.json
abc.exe                         # -> abc.json（找不到则报错退出，不生成模板）

# 带参数：显式指定配置路径（保持 AnyTray 行为：不存在时生成默认模板再报错）
rustanytray.exe D:\cfg\dsh.json
rustanytray.exe --check         # 仅校验配置并打印摘要
rustanytray.exe --no-tray       # 不创建托盘，纯命令行常驻
```

同一个配置重复启动：第二个实例通知已运行实例打开窗口后退出（与 AnyTray 一致）。

## 配置

字段与 AnyTray 相同，见 `AnyTray.json` 示例。要点：

- `Settings.EdgeAppIdPrefix`：PWA 标识前缀，最终 `AppId = 前缀 + App.Id`（或 `Browser.AppId` 覆盖）。
- `App.IconFile`：相对配置文件目录；**以 `.png` 为源资产**，`.ico` 仅为兼容保留（Windows 托盘也能读）。
- `App.AutoStart`：启动后自动启动服务并发现 URL。
- `Service.FileName` / `Arguments`：`{Port}` 占位符会替换为 `Service.Port`；参数支持双引号分组。新增可选 `Shell: true`，通过 `cmd /C`（Windows）或 `sh -c`（Unix）执行，便于跨平台写命令。
- `Service.UrlSource`：
  - `Console`：从 stdout 用 `UrlRegex` 提取 URL；
  - `Hook`：用内嵌 JS 引擎执行脚本，约定 `parse(line)` 返回 URL 或 `null`，注入 `PORT` / `APP_ID`，全局变量可跨行保存状态；
  - `Fixed`：直接用 `UrlFixed`；
  - `None`：不自动开窗。
- `Browser.Mode`：`App`（应用窗口）/ `Default`（系统默认浏览器）/ `None`（不开界面）；旧值 `EdgePwa` / `ChromePwa` / `ChromiumPwa` 仍按应用窗口处理。
- `Browser.Kind`：`Edge` / `Chrome` / `Chromium` / `Brave` / `Vivaldi` / `Opera` / `Firefox` / `System` / `Custom`；留空按 Edge → Chrome → Chromium → Brave → Vivaldi → Opera → Firefox 自动探测，指定了但找不到会回退到自动探测，最后退到系统默认浏览器。
- `Browser.ExePath`：`Kind=Custom` 时的浏览器路径；`Browser.ProfileDir`：独立 profile 的根目录（留空用 `%LOCALAPPDATA%\rustanytray\Profiles`），实际目录为 `<根>\<AppId>-<浏览器名>`。
- `Settings.WatchConfigFile`：配置文件变更时托盘提示「重新加载配置」。

### 服务就绪判定（Service.Ready）

起进程 → 立刻开窗是不行的：服务还没 listen 时，应用窗口（`--app` / Taskbar Tab）没有地址栏可刷新，用户只能看到错误页。`Service.Ready` 决定「什么时候可以打开」：

| 字段 | 说明 | 默认 |
|---|---|---|
| `Mode` | `Console`（等控制台标记）/ `Port`（轮询端口可连）/ `Http`（GET 探测，收到任何 HTTP 响应即就绪）/ `Delay`（固定延时）/ `None`（启动即就绪） | `Console` |
| `Regex` | 就绪标记，任一命中即放行；可写字符串或字符串数组。留空时 `Console` 退化为「解析到 URL 即就绪」 | 空 |
| `HttpUrl` | `Http` 模式的探测地址，可含 `{Port}`；留空用它 `http://127.0.0.1:{Port}/` | 空 |
| `TimeoutMs` | 等待上限，超过按 `OnTimeout` 处理 | `30000` |
| `PollIntervalMs` | `Port` / `Http` 的轮询间隔 | `250` |
| `DelayMs` | `Delay` 模式的延时 | `3000` |
| `OnTimeout` | `Open`（提示后照样开窗）/ `Warn`（只提示）/ `Stop`（停服务并报错） | `Open` |

几条实现上的约定：

- **stdout 与 stderr 都参与匹配**：Python `logging`、部分 Java 框架默认写 stderr。
- **进程在放行前退出 = 立刻失败**，不再等超时；日志和托盘提示带退出码与最后 8 行输出。
- **`UrlSource=Fixed` 不再一启动就开窗**，同样等闸门放行。
- 开窗要求「就绪 + 拿到 URL」两个条件同时满足，先到的那一半会等着；超时按 `OnTimeout=Open` 时 URL 缺失用 `http://127.0.0.1:{Port}/` 兜底。

ASP.NET Core / Node 的常用片段：

```json
"Ready": { "Mode": "Console", "Regex": ["Now listening on:", "Application started\\. Press Ctrl\\+C to shut down"], "TimeoutMs": 30000, "OnTimeout": "Open" }
```

```json
"Ready": { "Mode": "Console", "Regex": ["Listening on", "ready in"], "TimeoutMs": 20000, "OnTimeout": "Warn" }
```

### 日志

默认与 C# 版一致：日志写在配置文件目录的 `logs\<App.Id>.log`，单个文件 3MB 写满滚动，最多保留 3 个；服务进程的 stdout / stderr 逐行记录（`[out]` / `[err]` 前缀），所以不弹控制台也能事后查。

| 字段 | 说明 | 默认 |
|---|---|---|
| `Enabled` | 是否启用日志（关闭后不再写文件，也不输出到 stderr） | `true` |
| `Level` | `Verbose` / `Debug` / `Information` / `Warning` / `Error` / `Fatal` | `Information` |
| `Directory` | 日志目录（相对配置文件目录或绝对路径） | `logs` |
| `FileName` | 日志文件名；留空用 `App.Id` + `.log` | 空 |
| `FileSizeLimitMB` | 单个文件大小上限（MB），写满即滚动 | `3` |
| `RetainedFileCount` | 最多保留文件数（含当前文件） | `3` |

滚动后的文件名为 `<名>_001.log`、`<名>_002.log`，重启时续用最新文件、不会覆盖历史；`--check` 会打印实际日志路径与策略。

配置文件支持以 `_` 开头的注释键（会被忽略）。

## 跨平台差异

- **托盘图标**：PNG 全平台（唯一源资产）；ICO 仅 Windows 兼容读。
- **浏览器**：Chromium 系（Edge/Chrome/Chromium/Brave/Vivaldi/Opera）用 `--app=` + `--app-id=` + `--user-data-dir=` 开应用窗口，三平台都可用；Firefox 在 Windows 上用 Taskbar Tab（写 `taskbartabs.json` / `userChrome.css` / `user.js` / 图标，再 `-taskbar-tab <uuid>` 启动），Linux/macOS 上 Firefox 没有该机制，退化为独立 profile 的普通窗口（`--new-instance`）。
- **清缓存**：只删本实例的 profile 目录（`<根>\<AppId>-<浏览器名>`），不碰用户的日常浏览器；删之前先按命令行标记结束本实例的浏览器进程。`Mode=Default`（系统默认浏览器）时什么都不删，只提示去浏览器里手动清理 —— 三个实现行为一致。
- **停止服务**：先终止自己启动的进程树，再按端口清理残留监听进程（`taskkill` / `lsof` / `fuser`）。
- **提示**：不调用系统通知 API，改为托盘 tooltip 临时显示消息 + 日志（避免 Windows Toast / Linux D-Bus 的额外依赖）。
- **单实例**：数据目录为 `dirs::data_local_dir()/rustanytray/<App.Id>/`，包含锁文件与控制端口文件。

## 图标

源资产只有一张 `assets/icon.png`（1024×1024），各平台格式由它派生：

| 平台 | 格式 | 用途 |
|---|---|---|
| Windows | `assets/icon.ico` | `.lnk` 快捷方式、资源管理器、打包进 exe。裸 png 会显示空白（Shell 只认图标资源） |
| macOS | `assets/icon.icns` | `.app` 的 `CFBundleIconFile` |
| Linux | `assets/icon.png` | `.desktop` 的 `Icon=` 可直接给 png |
| 托盘（三平台） | `assets/icon.png`（或 `.ico`，仅 Windows） | `tray-icon` 吃 RGBA 像素，png 已足够 |

`build.rs` 会把 png 与 ico 一起复制到产物目录的 `assets/` 下。派生用 `repos/tools/icongen.py`（需 Pillow；仓库已提交 ico/icns，构建不依赖 Python）：

```bash
python ../tools/icongen.py ico  assets/icon.png
python ../tools/icongen.py icns assets/icon.png
python ../tools/icongen.py art  assets/icon.png
```

## 模块

```
src/main.rs      入口、CLI、Core 状态机（服务/URL/菜单命令）
src/config.rs    AnyTray 兼容配置、校验、路径与模板
src/instance.rs  单实例锁与本机控制通道
src/process.rs   服务进程启动、输出排空、进程树终止
src/url.rs       Console / Hook(Boa JS) / Fixed / None URL 发现
src/ready.rs     服务就绪闸门（Console / Port / Http / Delay / None）
src/browser.rs   浏览器探测、Chromium --app / Firefox Taskbar Tab、清缓存
src/tray.rs      托盘菜单、状态、图标
src/logger.rs    文件日志（按大小轮转，默认 3MB × 3 个）
```

## 测试

```bash
cargo test
```

包含配置解析（含 `Ready.Regex` 的字符串/数组两种写法）、参数拆分、Chromium/Firefox 启动参数、Taskbar Tab UUID 的版本位与 variant 位、就绪闸门的五种模式与快速失败、URL 规范化、AnyTray 风格 Hook 脚本（正则匹配与跨行状态），以及日志轮转与保留数量。
