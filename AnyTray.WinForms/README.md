# AnyTray

通用 WebApp 托盘调度工具，参考 [DshTray](https://github.com/towerbit/DshTray) 的思路做成配置驱动。采用 **winsw 风格**：一个 AnyTray 实例只负责调度一个 WebApp，托盘图标、菜单名称都取自该实例的配置。要管多个服务，就跑多个实例、各带各的配置文件。

典型场景和 DshTray 一样——不想让 `dsh web` 之类的服务挂着控制台窗口，又不想做成系统服务。AnyTray 把服务放到后台，托盘图标统一管理，**等服务就绪后**再用浏览器的应用窗口（Chromium 的 `--app` / Firefox 的 Taskbar Tab）打开界面，看起来像独立应用。

## 编译

多目标框架：`net8.0-windows` / `net10.0-windows` / `net462`。为减小分发体积，推荐 net462 版本。

```bash
dotnet build -c Release
```

产物在 `bin\Release\<tfm>\`。net462 把整个输出目录一起拷贝（`AnyTray.exe` + 与 exe 同名的 json + 图标 + `Newtonsoft.Json.dll` / `Jint.dll` / `Serilog*.dll`）；net8/10 需要对应运行时。exe 改名时，配置文件也要同步改成同名（如 `abc.exe` 配 `abc.json`）。

## 运行（多实例）

不带参数时，读取 exe 所在目录下与 exe 同名的 json：`AnyTray.exe` 找 `AnyTray.json`，把 exe 改名为 `abc.exe` 就找 `abc.json`；找不到会报错退出，不会自动生成模板。

带参数时通过第一个参数指定配置文件，行为与之前一致（文件不存在会生成默认模板再报错）：

```bash
AnyTray.exe                          # 用 exe 同目录、与 exe 同名的 json
AnyTray.exe D:\cfg\dsh.json          # 用指定配置
AnyTray.exe D:\cfg\myapp.json        # 另一个实例，管另一个服务
```

不同实例靠 `App.Id` 自动生成独立的互斥体名与管道名，互不干扰；只有用**同一配置**（同一 Id）重复启动时，才会把请求转给已运行实例并打开窗口。

## 配置

不带参数启动时，配置文件与程序同目录且必须与 exe 同名（如 `AnyTray.json`），不存在会报错退出；带参数启动时可指定任意路径，文件不存在会自动生成模板。

### 全局设置 `Settings`

| 字段 | 说明 | 默认 |
|---|---|---|
| `MutexName` | 单实例互斥体名（加 `Global\` 前缀）；**留空按 App.Id 自动生成** | 空 |
| `PipeName` | 命名管道名；**留空按 App.Id 自动生成** | 空 |
| `EdgeAppIdPrefix` | Edge PWA `--app-id` 前缀 | `anytray-` |
| `BalloonTipMs` | 气泡提示时长（毫秒） | `3000` |
| `WatchConfigFile` | 配置文件变更时提示重新加载 | `true` |
| `Logging` | 日志设置，见「日志」一节 | 见下文 |

### 日志

程序用 [Serilog](https://serilog.net/) 写文件日志，默认**单个文件 3MB，写满自动滚动，最多保留 3 个**（超出的最旧文件自动删除）。日志目录默认在配置文件目录下的 `logs`，文件名默认取 `App.Id`：

```
logs\dsh.log          # 当前文件
logs\dsh_001.log      # 写满 3MB 后滚动出来的历史文件
logs\dsh_002.log
```

后台服务的 **stdout / stderr 会逐行写进日志**（前缀 `[out]` / `[err]`），所以即使服务不弹控制台窗口，也能事后排查启动失败、端口占用、地址没解析出来之类的问题。除此之外还会记录：程序启动/退出、配置文件路径、服务启动命令与 PID、进程退出码、解析到的 URL、打开窗口/清缓存/重载配置等菜单动作、第二实例转发的开窗请求、未处理异常。

`Logging` 字段：

| 字段 | 说明 | 默认 |
|---|---|---|
| `Enabled` | 是否启用日志，关掉后所有日志调用静默丢弃 | `true` |
| `Level` | 最低级别：`Verbose` / `Debug` / `Information` / `Warning` / `Error` / `Fatal` | `Information` |
| `Directory` | 日志目录（相对配置文件目录或绝对路径） | `logs` |
| `FileName` | 日志文件名；留空用 `App.Id` + `.log` | 空 |
| `FileSizeLimitMB` | 单个文件大小上限（MB），写满即滚动 | `3` |
| `RetainedFileCount` | 最多保留几个文件（含当前文件） | `3` |

示例：

```json
"Settings": {
  "Logging": {
    "Enabled": true,
    "Level": "Information",
    "Directory": "logs",
    "FileName": "",
    "FileSizeLimitMB": 3,
    "RetainedFileCount": 3
  }
}
```

配置都读不到时（比如无参启动找不到同名 json），会按默认设置先写一份日志到 `exe 目录\logs\` 再弹错误框，方便查原因。

### 应用 `App`（单个）

| 字段 | 说明 |
|---|---|
| `Id` | 唯一标识，用于生成实例隔离名与 app-id |
| `Name` | 托盘菜单标题与气泡标题 |
| `IconFile` | 图标路径（相对配置文件目录或绝对路径），**png 或 ico 都行**，托盘与气泡共用；留空用 exe 自带图标 |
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
| `Ready` | 服务就绪判定（什么时候可以开窗），见「服务就绪判定」一节 |

`Browser` —— 前台界面：

| 字段 | 说明 |
|---|---|
| `Mode` | `App`（应用窗口，无地址栏）/ `Default`（系统默认浏览器）/ `None`（不开界面）。旧值 `EdgePwa` 等价于 `App` + `Kind=Edge` |
| `Kind` | 浏览器种类，留空自动探测：Edge → Chrome → Chromium → Brave → Vivaldi → Opera → Firefox；也可指定 `System`、`Custom` |
| `ExePath` | `Kind=Custom` 时的浏览器 exe 完整路径 |
| `ProfileDir` | 独立用户数据目录的根，最终为 `<ProfileDir>\<Id>-<浏览器>`；留空用 `%LOCALAPPDATA%\AnyTray\Profiles` |
| `AppId` | Chromium 系的 `--app-id`，留空则用 `EdgeAppIdPrefix + Id` |
| `StartUrl` | 覆盖打开地址，留空则用服务发现/固定的 URL |
| `ExtraArgs` | 附加给浏览器的启动参数 |

### 服务就绪判定（Ready）

起进程后立刻开窗是不可靠的：Kestrel / Node 还没 listen 时浏览器只会拿到 `ERR_CONNECTION_REFUSED`，而应用窗口没有地址栏和刷新按钮，用户只能盯着错误页。所以开窗前要先确认服务真的能接请求。

| `Ready.Mode` | 判定方式 |
|---|---|
| `Console`（默认） | stdout / stderr 出现 `Ready.Regex` 任一即就绪；`Regex` 留空则退化为「解析到 URL 即就绪」（旧行为） |
| `Port` | 轮询 TCP 连接 `127.0.0.1:{Port}`，连上即就绪 |
| `Http` | 轮询 GET `Ready.HttpUrl`（可含 `{Port}`，留空用 `http://127.0.0.1:{Port}/`），收到**任何** HTTP 响应（含 4xx/5xx）即就绪 |
| `Delay` | 固定延时 `DelayMs` 后放行，最省心的兜底 |
| `None` | 进程启动即视为就绪（旧行为） |

| 字段 | 说明 | 默认 |
|---|---|---|
| `Mode` | 上表之一 | `Console` |
| `Regex` | 就绪标记正则，可写字符串或字符串数组，任一命中即就绪（忽略大小写） | `[]` |
| `HttpUrl` | `Http` 模式探测地址，可含 `{Port}` | 空 |
| `TimeoutMs` | 等待上限，超过后按 `OnTimeout` 处理 | `30000` |
| `PollIntervalMs` | `Port` / `Http` 轮询间隔 | `250` |
| `DelayMs` | `Delay` 模式延时 | `3000` |
| `OnTimeout` | `Open`（提示后照开，URL 未知时用端口兜底）/ `Warn`（只提示）/ `Stop`（停服务） | `Open` |

两个通用行为：

- **进程先退出立刻失败**。不等超时，直接报「服务启动失败（退出码 N）」并把最后 8 行控制台输出带进日志和气泡——端口占用、依赖缺失、配置写错基本一眼看得出来。
- **stderr 也参与判定**。Python logging、部分 Java 框架默认把日志写 stderr，只盯 stdout 会漏。

常见服务的预设：

```jsonc
// ASP.NET Core：宿主启动完成才算就绪（"Now listening on:" 出现时 socket 已绑定，但中间件可能还在预热）
"Ready": { "Mode": "Console", "Regex": ["Application started\\. Press Ctrl\\+C to shut down"], "TimeoutMs": 30000 }

// Node / Vite / Python（输出格式各异，用端口最稳）
"Ready": { "Mode": "Port", "TimeoutMs": 20000 }
```

### 浏览器支持与独立 profile

`Browser.Mode = App` 时按 `Kind` 找浏览器：

- **Chromium 系**（Edge / Chrome / Chromium / Brave / Vivaldi / Opera）：`--app=<url> --app-id=<id> --user-data-dir=<profile>`，得到无地址栏的应用窗口。
- **Firefox**：没有 `--app`，用 **Taskbar Tab**。启动前先在独立 profile 里写好：
  - `taskbartabs/taskbartabs.json`（tab 的 UUID、scope host、startUrl、显示名）
  - `chrome/userChrome.css`（隐藏 Taskbar Tab 自带的那条导航栏）
  - `user.js`（打开 legacy stylesheets，`browser.tabs.inTitlebar=0` 让标题回到原生标题栏）
  - `taskbartabs/icons/<uuid>.ico`（窗口图标，取 `App.IconFile`，没配就用 exe 自带图标）

  然后以 `-taskbar-tab <uuid> -new-window <url> -profile <dir> -container 0` 启动。UUID 由 `App.Id` 稳定派生（UUID v4 格式，Firefox 会校验），所以同一实例每次都是同一个窗口标识。

所有窗口都跑在**本程序独占的 profile** 里（`<ProfileDir>\<Id>-<浏览器>`），三个好处：

- 不串用户日常浏览器的登录态、扩展、书签；
- 「打开窗口」第二次点击时按命令行标记（`--app-id=` / `-taskbar-tab`）+ profile 路径匹配到已有窗口，直接切前台（最小化会还原），不会开出一堆；
- 「关闭窗口」「清除缓存」也只动带这个标记的进程和这个目录，不会误杀用户自己的浏览器。

用系统默认浏览器时（`Mode=Default` / `Kind=System`）不创建也不删除任何 profile：「清除缓存」直接跳过，
只提示去浏览器里手动清理 —— 那是用户自己的浏览器数据，程序不碰。三个实现行为一致。

找不到配置指定的浏览器时按 `Kind` 空（自动）的顺序重试，全都没有就退回系统默认浏览器并写一条日志。`Kind=System` 直接用默认浏览器（会带地址栏，但至少能打开）。

### URL 发现的四种方式

- `Console`（默认）：后台读服务 stdout，用 `UrlRegex` 匹配 URL，拿到后自动开窗。适合输出格式固定的程序。
- `Hook`：用**内嵌 JS 引擎**执行脚本解析控制台输出，适合地址动态生成、格式多变的情况（如 dsh）。见下文。
- `Fixed`：直接用 `UrlFixed`，不用等控制台输出；仍然要等服务就绪再开窗。
- `None`：不自动开界面，只能手动点「打开窗口」。

### Hook：内嵌 JS 脚本解析控制台输出

某些 WebApp（如 dsh）启动时会往控制台打印一条**动态生成、带鉴权 token** 的地址，正则写死了容易脆。Hook 模式用**内嵌的 Jint JavaScript 引擎**（纯托管 DLL，随程序分发，**无需 python / node 等外部依赖**）执行一段 JS 来解析：

- 脚本定义函数 `parse(line)`：入参是控制台输出的一行；解析出 URL 就返回以 `http://` 或 `https://` 开头的字符串，否则返回 `null`。
- 引擎实例长期复用，脚本可用**全局变量跨行保存状态**（如先记住 token、再在后续行拼 URL）。
- 引擎注入全局 `PORT`（端口，数字）和 `APP_ID`（应用 id），便于拼接。
- 任意一个 `parse` 调用返回 URL 即打开界面。

`UrlHook` 字段：

| 字段 | 说明 |
|---|---|
| `ScriptFile` | JS 脚本文件路径（相对配置文件目录或绝对路径） |
| `Script` | 内联 JS 脚本，非空时优先于 `ScriptFile` |
| `TimeoutMs` | 等待脚本返回 URL 的超时（毫秒），超时仅提示不终止服务；0 不限 |

示例（把 dsh 从 Console 改成 Hook）：

```json
"Service": {
  "FileName": "cmd",
  "Arguments": "/c dsh web --no-open --port {Port}",
  "Port": 53080,
  "UrlSource": "Hook",
  "UrlHook": {
    "ScriptFile": "hooks/dsh_url.js",
    "TimeoutMs": 15000
  }
}
```

工程里自带示例脚本 `hooks/dsh_url.js`：用正则从控制台行里抠出带 token 的地址并返回；文件末尾还附了「跨行拼接」示例（控制台只给 token 时，脚本用 `PORT` 全局拼完整 URL）。也可把 JS 直接写进 `Script` 字段，不落地文件。

脚本是标准 JavaScript（Jint 支持 ES5.1 + 部分新特性）。脚本加载或语法错误会在气泡里提示；`parse` 抛异常会被忽略，不影响服务运行。

## 使用

- 托盘双击：打开界面（已有窗口则切到前台）
- 托盘菜单：打开窗口 / 启动或停止服务 / 重启服务 / 清除缓存 / 重新加载配置 / 关于 / 退出
- 启动服务后先等服务就绪，就绪了才开窗；服务没起来会直接报退出码和最后几行输出
- 菜单 `●`/`○` 与悬停提示实时显示服务是否在监听
- 配置文件被外部修改时，托盘会提示点「重新加载配置」生效
- 同一配置重复运行：自动转给已运行实例开窗

### 图标

源资产只有一张 `assets/icon.png`（1024×1024，带透明通道），其它格式都从它派生 —— Windows 的 exe 资源、`.lnk` 快捷方式、托盘只认图标资源（`.ico` 或 PE 里的 `RT_GROUP_ICON`），裸 png 会显示成空白图标。

- `App.IconFile` 可以写 `.png` 也可以写 `.ico`。写 png 时程序现场把它转成 ICO（16/20/24/32/40/48/64/128/256 九档，全部 32bpp DIB 帧，不用 PNG 压缩帧，`System.Drawing.Icon` 与资源管理器都能安全读取），并在 png 旁边留一份同名 `.ico` 供你做快捷方式；配置目录只读（如装在 Program Files）时只用内存图标，不影响托盘。
- exe 自身图标来自 `assets/icon.ico`（csproj 的 `ApplicationIcon`），所以 `IconFile` 留空、或指定的文件不存在时，回退顺序是：exe 内嵌图标 → `SystemIcons.Application`。
- 改图只需替换 `assets/icon.png`，再重新派生各平台格式：

```bash
python ../tools/icongen.py ico assets/icon.png    # -> assets/icon.ico
python ../tools/icongen.py art assets/icon.png    # 不想用占位图时重画母版
```

仓库里已提交 `icon.ico`，正常构建不需要 Python。

气泡图标通过 Shell_NotifyIcon 的 `hBalloonIcon` 实现，若系统 API 不可用则自动降级为系统 Info 图标。注意：Vista 之后系统忽略气泡超时设置，实际显示时长由系统决定。

## 与 DshTray 的区别

- winsw 风格单应用模型：一个实例一个 WebApp，托盘图标/名称可配，多实例并存
- 命令、端口、URL 正则、浏览器模式全部可配
- URL 发现支持 Console / Hook / Fixed / None 四种，和「就绪判定」解耦
- 就绪判定支持 Console 标记 / TCP 端口 / HTTP 探测 / 延时，进程先退出立刻按失败处理
- 浏览器不绑死 Edge：Chromium 系用 `--app`，Firefox 用 Taskbar Tab，都跑在独立 profile 里
- 加了 Serilog 文件日志：服务 stdout/stderr 逐行落盘，单文件 3MB、保留 3 个
- 保留 DshTray 的关键经验：静态持有互斥体防 GC、命名管道通知开窗、按端口找 PID 停 node、按命令行标记 + profile 精确关窗/聚焦、stderr 排空防阻塞

## 许可

见 LICENSE.txt。
