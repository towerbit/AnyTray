namespace MufiyAnyTray.Models
{
    /// <summary>
    /// 根配置，对应与 exe 同名的 json（如 MufiyAnyTray.json）。
    /// 与 AnyTray 完全兼容：一个配置文件 = 一个实例 = 一个 WebApp。
    /// </summary>
    public class TrayConfig
    {
        public TraySettings Settings { get; set; } = new TraySettings();
        public AppConfig App { get; set; } = new AppConfig();
    }

    /// <summary>全局设置</summary>
    public class TraySettings
    {
        /// <summary>
        /// 实例锁名。留空则按 App.Id 派生，用于「同一配置只允许一个实例」。
        /// Windows/Linux/macOS 统一用配置文件旁的锁文件实现。
        /// </summary>
        public string MutexName { get; set; } = "";

        /// <summary>
        /// 控制通道名（第二实例通知已运行实例开窗）。留空则按 App.Id 派生。
        /// 跨平台实现为本机回环 TCP，不使用 Windows 命名管道。
        /// </summary>
        public string PipeName { get; set; } = "";

        /// <summary>PWA 的 --app-id 前缀，最终 id = 前缀 + App.Id</summary>
        public string EdgeAppIdPrefix { get; set; } = "anytray-";

        /// <summary>提示时长（毫秒），保留字段；Mufiy 版以日志与状态窗提示为主</summary>
        public int BalloonTipMs { get; set; } = 3000;

        /// <summary>配置文件变更后是否提示重新加载</summary>
        public bool WatchConfigFile { get; set; } = true;

        /// <summary>日志设置（Serilog 文件输出）</summary>
        public LogConfig Logging { get; set; } = new LogConfig();
    }

    /// <summary>
    /// 日志设置：Serilog 文件输出，按大小滚动（默认单文件 3MB、最多保留 3 个）。
    /// 服务进程的 stdout/stderr 也会逐行写入日志。
    /// </summary>
    public class LogConfig
    {
        /// <summary>是否启用日志；关闭后所有日志调用静默丢弃</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>最低日志级别：Verbose / Debug / Information / Warning / Error / Fatal</summary>
        public string Level { get; set; } = "Information";

        /// <summary>日志目录（相对配置文件目录或绝对路径）</summary>
        public string Directory { get; set; } = "logs";

        /// <summary>日志文件名；留空则用 App.Id + ".log"</summary>
        public string FileName { get; set; } = "";

        /// <summary>单个日志文件大小上限（MB），写满即滚动到新文件</summary>
        public int FileSizeLimitMB { get; set; } = 3;

        /// <summary>最多保留的日志文件个数（含当前文件），超出删除最旧的</summary>
        public int RetainedFileCount { get; set; } = 3;
    }

    /// <summary>单个 WebApp 配置</summary>
    public class AppConfig
    {
        /// <summary>唯一标识，用于生成锁名/控制通道名/app-id</summary>
        public string Id { get; set; } = "app";

        /// <summary>托盘提示与状态窗中显示的名称</summary>
        public string Name { get; set; } = "";

        /// <summary>托盘图标文件路径（相对配置文件目录）。Mufiy 托盘图标只支持 png</summary>
        public string IconFile { get; set; } = "";

        /// <summary>程序启动时是否自动启动服务并打开界面</summary>
        public bool AutoStart { get; set; } = false;

        public ServiceConfig Service { get; set; } = new ServiceConfig();
        public BrowserConfig Browser { get; set; } = new BrowserConfig();
    }

    /// <summary>后台服务启动 / 停止 / URL 发现配置</summary>
    public class ServiceConfig
    {
        /// <summary>要启动的可执行文件，如 node、python 或完整路径</summary>
        public string FileName { get; set; } = "";

        /// <summary>命令行参数，支持 {Port} 占位符</summary>
        public string Arguments { get; set; } = "";

        /// <summary>工作目录，留空则用程序所在目录</summary>
        public string WorkingDirectory { get; set; } = "";

        /// <summary>是否不创建控制台窗口（仅 Windows 有意义）</summary>
        public bool CreateNoWindow { get; set; } = true;

        /// <summary>服务监听端口：用于停止服务（按端口找 PID）和兜底 URL</summary>
        public int Port { get; set; } = 0;

        /// <summary>
        /// URL 来源：Console（stdout 正则提取）| Hook（脚本解析 stdout）
        /// | Fixed（固定 URL）| None（不打开）
        /// </summary>
        public string UrlSource { get; set; } = "Console";

        /// <summary>Console 模式下从 stdout 提取 URL 的正则表达式</summary>
        public string UrlRegex { get; set; } = @"http://127\.0\.0\.1:[^\s]+";

        /// <summary>Fixed 模式下的固定 URL，可含 {Port} 占位符</summary>
        public string UrlFixed { get; set; } = "";

        /// <summary>Hook 模式下的脚本配置（UrlSource=Hook 时生效）</summary>
        public HookConfig UrlHook { get; set; } = new HookConfig();
    }

    /// <summary>
    /// URL 解析脚本配置：内嵌 JS 引擎（Jint）执行，与 AnyTray 的脚本契约一致。
    /// 脚本需定义 parse(line) 返回 URL 字符串或 null；引擎注入 PORT / APP_ID 全局。
    /// ScriptFile 与 Script 二选一（Script 非空优先）。
    /// </summary>
    public class HookConfig
    {
        /// <summary>JS 脚本文件路径（相对配置文件目录或绝对路径）</summary>
        public string ScriptFile { get; set; } = "";

        /// <summary>内联 JS 脚本，非空时优先于 ScriptFile</summary>
        public string Script { get; set; } = "";

        /// <summary>等待脚本返回 URL 的超时（毫秒），超时仅提示、不终止服务；0 表示不限</summary>
        public int TimeoutMs { get; set; } = 15000;
    }

    /// <summary>前台界面配置</summary>
    public class BrowserConfig
    {
        /// <summary>
        /// 打开模式（与 WinForms / Rust 版同名字段）：
        ///   Embedded（默认，框架内嵌 WebView 窗口，三平台通用）
        /// | App（按 Kind 选浏览器应用窗口）
        /// | Kiosk（Firefox kiosk 全屏窗口，仅 Kind=Firefox 时有意义）
        /// | Default（系统默认浏览器）| None（不打开）
        /// 兼容旧值 EdgePwa / ChromePwa / ChromiumPwa（等价于 Mode=App + 对应 Kind）。
        /// </summary>
        public string Mode { get; set; } = "Embedded";

        /// <summary>
        /// 浏览器种类：Edge / Chrome / Chromium / Firefox / System。
        /// 留空时按 Edge→Chrome→Chromium 顺序探测。Mufiy 版只为兜底路径实现这几种，
        /// 其余取值（Brave/Vivaldi/Opera/Custom 等）按自动探测处理并写一条日志。
        /// </summary>
        public string Kind { get; set; } = "";

        /// <summary>
        /// 浏览器 profile 目录，留空则用 %LOCALAPPDATA%/MufiyAnyTray/Profiles/&lt;AppId&gt;。
        /// 每个 AppId 尽量独立，避免与用户日常浏览器数据混淆。
        /// </summary>
        public string ProfileDir { get; set; } = "";

        /// <summary>PWA 的 --app-id，留空则用 全局前缀 + App.Id</summary>
        public string AppId { get; set; } = "";

        /// <summary>覆盖打开地址，留空则用服务解析出的 URL</summary>
        public string StartUrl { get; set; } = "";

        /// <summary>附加到浏览器的额外启动参数</summary>
        public string ExtraArgs { get; set; } = "";
    }
}
