# AnyTray

通用 WebApp 托盘调度工具，参考 [DshTray](https://github.com/towerbit/DshTray) 的思路做成配置驱动。采用 **winsw 风格**：一个 AnyTray 实例只负责调度一个 WebApp，托盘图标、菜单名称都取自该实例的配置。要管多个服务，就跑多个实例、各带各的配置文件。

典型场景和 DshTray 一样——不想让 `dsh web` 之类的服务挂着控制台窗口，又不想做成系统服务。AnyTray 把服务放到后台，托盘图标统一管理，界面用 Edge 的 `--app` 模式（PWA 风格）打开，看起来像独立应用。

## 编译

多目标框架：`net8.0-windows` / `net10.0-windows` / `net462`。为减小分发体积，推荐 net462 版本。

```bash
dotnet build -c Release
```

产物在 `bin\Release\<tfm>\`。net462 拷贝 `AnyTray.exe` + `appsettings.json` + 图标即可；net8/10 需要对应运行时。

## 运行（多实例）

每个实例通过命令行参数指定自己的配置文件：

```bash
AnyTray.exe                          # 用 exe 同目录的 appsettings.json
AnyTray.exe D:\cfg\dsh.json          # 用指定配置
AnyTray.exe D:\cfg\myapp.json        # 另一个实例，管另一个服务
```

不同实例靠 `App.Id` 自动生成独立的互斥体名与管道名，互不干扰；只有用**同一配置**（同一 Id）重复启动时，才会把请求转给已运行实例并打开窗口。

## 配置

配置文件 `appsettings.json` 与程序同目录，首次启动若不存在会自动生成模板。

### 全局设置 `Settings`

| 字段 | 说明 | 默认 |
|---|---|---|
| `MutexName` | 单实例互斥体名（加 `Global\` 前缀）；**留空按 App.Id 自动生成** | 空 |
| `PipeName` | 命名管道名；**留空按 App.Id 自动生成** | 空 |
| `EdgeAppIdPrefix` | Edge PWA `--app-id` 前缀 | `anytray-` |
| `BalloonTipMs` | 气泡提示时长（毫秒） | `3000` |
| `WatchConfigFile` | 配置文件变更时提示重新加载 | `true` |

### 应用 `App`（单个）

| 字段 | 说明 |
|---|---|
| `Id` | 唯一标识，用于生成实例隔离名与 app-id |
| `Name` | 托盘菜单标题与气泡标题 |
| `IconFile` | ico 路径（相对配置文件目录或绝对路径），托盘与气泡共用；留空用系统默认图标 |
| `AutoStart` | 启动时自动启动服务并打开界面 |

`Service` —— 后台服务：

| 字段 | 说明 |
|---|---|
| `FileName` | 可执行文件，如 `cmd`、`python`、`node` 或完整路径 |
| `Arguments` | 命令行参数，支持 `{Port}` 占位符（自动替换为 `Port`） |
| `WorkingDirectory` | 工作目录，留空用程序目录 |
| `CreateNoWindow` | 是否隐藏窗口 |
| `Port` | 服务监听端口：用于按端口停服务（`netstat` 找 PID）及 URL 兜底 |
| `UrlSource` | URL 发现方式：`Console` / `Hook` / `Fixed` / `None` |
| `UrlRegex` | `Console` 模式下从 stdout 提取 URL 的正则 |
| `UrlFixed` | `Fixed` 模式下的固定 URL，可含 `{Port}` |
| `UrlHook` | `Hook` 模式下的脚本配置，见下文 |

`Browser` —— 前台界面：

| 字段 | 说明 |
|---|---|
| `Mode` | `EdgePwa`（Edge 应用窗口）/ `Default`（默认浏览器）/ `None`（不开界面） |
| `AppId` | PWA 的 `--app-id`，留空则用 `EdgeAppIdPrefix + Id` |
| `StartUrl` | 覆盖打开地址，留空则用服务发现/固定的 URL |
| `ExtraArgs` | 附加给 Edge 的启动参数 |

### URL 发现的四种方式

- `Console`（默认）：后台读服务 stdout，用 `UrlRegex` 匹配 URL，拿到后自动开窗。适合输出格式固定的程序。
- `Hook`：用**内嵌 Lua 引擎**执行脚本解析控制台输出，适合地址动态生成、格式多变的情况（如 dsh）。见下文。
- `Fixed`：直接用 `UrlFixed`，服务一启动就打开，不等控制台输出。
- `None`：不自动开界面，只能手动点「打开窗口」。

### Hook：内嵌 Lua 脚本解析控制台输出

某些 WebApp（如 dsh）启动时会往控制台打印一条**动态生成、带鉴权 token** 的地址，正则写死了容易脆。Hook 模式用**内嵌的 MoonSharp Lua 引擎**（纯托管 DLL，约 360 KB，随程序分发，**无需 python / node / 原生 dll 等任何外部依赖**）执行一段 Lua 来解析：

- 脚本定义函数 `parse(line)`：入参是控制台输出的一行；解析出 URL 就返回以 `http://` 或 `https://` 开头的字符串，否则返回 `nil`。
- 引擎实例长期复用，脚本可用**全局变量跨行保存状态**（如先记住 token、再在后续行拼 URL）。
- 引擎注入全局 `PORT`（端口，数字）和 `APP_ID`（应用 id），便于拼接。
- 任意一个 `parse` 调用返回 URL 即打开界面。

`UrlHook` 字段：

| 字段 | 说明 |
|---|---|
| `ScriptFile` | Lua 脚本文件路径（相对配置文件目录或绝对路径） |
| `Script` | 内联 Lua 脚本，非空时优先于 `ScriptFile` |
| `TimeoutMs` | 等待脚本返回 URL 的超时（毫秒），超时仅提示不终止服务；0 不限 |

示例（把 dsh 从 Console 改成 Hook）：

```json
"Service": {
  "FileName": "cmd",
  "Arguments": "/c dsh web --no-open --port {Port}",
  "Port": 53080,
  "UrlSource": "Hook",
  "UrlHook": {
    "ScriptFile": "hooks/dsh_url.lua",
    "TimeoutMs": 15000
  }
}
```

工程里自带示例脚本 `hooks/dsh_url.lua`：用 Lua 模式匹配从控制台行里抠出带 token 的地址并返回；文件末尾还附了「跨行拼接」示例（控制台只给 token 时，脚本用 `PORT` 全局拼完整 URL）。也可把 Lua 直接写进 `Script` 字段，不落地文件。

脚本是标准 Lua 5.2（MoonSharp 支持 5.2 语法，如 `string:match`、`..` 拼接、`nil`）。脚本加载或语法错误会在气泡里提示；`parse` 抛异常会被忽略，不影响服务运行。

为什么是 Lua 而不是 VBScript / 其它：Windows 的 `ScriptControl`(MSScript.ocx) 只有 32 位，.NET 5+ 也不支持 COM 脚本宿主；`cscript.exe` 仍是外部进程。NLua/KeraLua 虽是 Lua 却依赖原生 `lua54.dll`。MoonSharp 是纯托管 Lua 解释器，一个 DLL 搞定，真正零外部依赖，且比 JS 引擎 Jint（约 2.6 MB）小得多。

## 使用

- 托盘双击：打开界面
- 托盘菜单：打开窗口 / 启动或停止服务 / 重启服务 / 清除缓存 / 重新加载配置 / 关于 / 退出
- 菜单 `●`/`○` 与悬停提示实时显示服务是否在监听
- 配置文件被外部修改时，托盘会提示点「重新加载配置」生效
- 同一配置重复运行：自动转给已运行实例开窗

### 图标

程序不嵌入任何 ico 资源。`App.IconFile` 指定的 ico 文件（相对配置文件目录，或绝对路径）同时用作托盘图标和气泡提示图标；未指定或文件不存在时回退系统默认图标。气泡图标通过 Shell_NotifyIcon 的 `hBalloonIcon` 实现，若系统 API 不可用则自动降级为系统 Info 图标。注意：Vista 之后系统忽略气泡超时设置，实际显示时长由系统决定。

## 与 DshTray 的区别

- winsw 风格单应用模型：一个实例一个 WebApp，托盘图标/名称可配，多实例并存
- 命令、端口、URL 正则、浏览器模式全部可配
- URL 发现支持 Console / Fixed / None 三种
- 保留 DshTray 的关键经验：静态持有互斥体防 GC、命名管道通知开窗、按端口找 PID 停 node、Edge 独立 profile + app-id 精确关窗、stderr 排空防阻塞

## 许可

见 LICENSE.txt。
