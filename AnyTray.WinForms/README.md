# AnyTray

通用 WebApp 托盘调度工具，参考 [DshTray](https://github.com/towerbit/DshTray) 的思路做成配置驱动：把「后台启动一个 Web 服务 + 用 Edge 应用窗口打开它的界面」这套流程抽象成一份配置，可以同时管理任意多个 WebApp。

典型场景和 DshTray 一样——不想让 `dsh web` 之类的服务挂着控制台窗口，又不想做成系统服务。AnyTray 把服务放到后台，托盘图标统一管理，界面用 Edge 的 `--app` 模式（PWA 风格）打开，看起来像独立应用。

## 编译

多目标框架：`net8.0-windows` / `net10.0-windows` / `net462`。为减小分发体积，推荐 net462 版本（单 exe，无需 .NET 运行时）。

```bash
dotnet build -c Release
```

产物在 `bin\Release\<tfm>\`。net462 直接拷贝 `AnyTray.exe` + `appsettings.json` 即可；net8/10 需要对应运行时。

## 配置

配置文件 `appsettings.json` 与程序同目录。首次启动若不存在会自动生成一份 dsh 示例。命令行可指定其它配置路径：

```bash
AnyTray.exe D:\cfg\my.json
```

### 全局设置 `Settings`

| 字段 | 说明 | 默认 |
|---|---|---|
| `MutexName` | 单实例互斥体名（自动加 `Global\` 前缀） | `AnyTray_SingleInstance` |
| `PipeName` | 命名管道名，用于第二实例通知已运行实例开窗 | `AnyTray_OpenWindow_Pipe` |
| `EdgeAppIdPrefix` | Edge PWA `--app-id` 前缀 | `anytray-` |
| `BalloonTipMs` | 气泡提示时长（毫秒） | `3000` |
| `ServiceStartupTimeoutMs` | 预留：启动等待上限 | `30000` |
| `WatchConfigFile` | 预留：配置文件变更监听 | `true` |

### 应用列表 `Apps`

每个元素代表一个 WebApp：

| 字段 | 说明 |
|---|---|
| `Id` | 唯一标识，命令行/管道指定开窗时用，**必须唯一** |
| `Name` | 托盘菜单显示名 |
| `Enabled` | 是否启用（禁用的不进菜单、不启动） |
| `AutoStart` | 程序启动时自动启动该服务 |
| `IconFile` | 图标文件路径（相对程序目录），留空用默认 |

`Service` —— 后台服务：

| 字段 | 说明 |
|---|---|
| `FileName` | 可执行文件，如 `cmd`、`python`、`node` 或完整路径 |
| `Arguments` | 命令行参数，支持 `{Port}` 占位符（自动替换为 `Port`） |
| `WorkingDirectory` | 工作目录，留空用程序目录 |
| `CreateNoWindow` | 是否隐藏窗口 |
| `Port` | 服务监听端口：用于按端口停服务（`netstat` 找 PID）及 URL 兜底 |
| `UrlSource` | URL 发现方式：`Console` / `Fixed` / `None` |
| `UrlRegex` | `Console` 模式下从 stdout 提取 URL 的正则 |
| `UrlFixed` | `Fixed` 模式下的固定 URL，可含 `{Port}` |

`Browser` —— 前台界面：

| 字段 | 说明 |
|---|---|
| `Mode` | `EdgePwa`（Edge 应用窗口）/ `Default`（默认浏览器）/ `None`（不开界面） |
| `AppId` | PWA 的 `--app-id`，留空则用 `EdgeAppIdPrefix + Id` |
| `StartUrl` | 覆盖打开地址，留空则用服务发现/固定的 URL |
| `ExtraArgs` | 附加给 Edge 的启动参数 |

### URL 发现的三种方式

- `Console`（默认）：后台读服务 stdout，用 `UrlRegex` 匹配第一行 URL，拿到后自动开窗。适合 dsh web 这种启动后往控制台打印带 token 地址的程序。
- `Fixed`：直接用 `UrlFixed`，服务一启动就打开，不等控制台输出。
- `None`：不自动开界面，只能手动点「打开窗口」。

## 使用

- 托盘双击：打开第一个应用的界面
- 每个应用一个子菜单：打开窗口 / 启动或停止服务 / 重启服务 / 清除缓存
- 顶部还有：打开默认窗口 / 全部启动 / 全部停止 / 重新加载配置 / 关于 / 退出
- 菜单里的 `●` 表示该应用端口正在监听，`○` 表示未运行
- 单实例：重复运行程序（或带 appId 参数）会把请求转给已运行实例并打开对应窗口

```bash
AnyTray.exe D:\cfg\my.json dsh    # 打开已运行实例的 dsh 窗口
```

## 与 DshTray 的区别

- 配置驱动，可同时管理多个 WebApp，无需为每个服务单独编译
- 命令、端口、URL 正则、浏览器模式全部可配
- URL 发现支持 Console / Fixed / None 三种
- 保留 DshTray 的关键经验：静态持有互斥体防 GC、命名管道通知开窗、按端口找 PID 停 node、Edge 独立 profile + app-id 精确关窗、stderr 排空防阻塞

## 许可

见 LICENSE.txt。
