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
| `BrowserService` (Edge PWA) | `src/browser.rs`：Edge/Chrome/Chromium `--app` 窗口 + 默认浏览器回落 |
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
- `Browser.Mode`：`EdgePwa` / `Default` / `None`。PWA 模式依次查找 Edge、Chrome、Chromium，找不到回落系统默认浏览器。`StartUrl` 可覆盖发现的 URL，`ExtraArgs` 追加启动参数。
- `Settings.WatchConfigFile`：配置文件变更时托盘提示「重新加载配置」。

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
- **浏览器**：`--app=` + `--user-data-dir=` 的 PWA 窗口在三平台都可用；`--app-id=` 仅 Edge 添加。清缓存即删除该应用的 profile 目录。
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
src/browser.rs   浏览器探测与 PWA 窗口
src/tray.rs      托盘菜单、状态、图标
src/logger.rs    文件日志（按大小轮转，默认 3MB × 3 个）
```

## 测试

```bash
cargo test
```

包含配置解析、参数拆分、PWA 参数、URL 规范化、AnyTray 风格 Hook 脚本（正则匹配与跨行状态），以及日志轮转与保留数量。
