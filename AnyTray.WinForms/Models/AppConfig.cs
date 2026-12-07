using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace AnyTray.Models
{
    /// <summary>
    /// 根配置，对应与 exe 同名的 json（如 AnyTray.json）。
    /// 一个配置文件 = 一个 AnyTray 实例 = 一个 WebApp（winsw 风格）。
    /// </summary>
    public class TrayConfig
    {
        public TraySettings Settings { get; set; } = new TraySettings();
        public AppConfig App { get; set; } = new AppConfig();
    }

    /// <summary>
    /// 全局设置
    /// </summary>
    public class TraySettings
    {
        /// <summary>单实例互斥体名（自动加 Global\ 前缀）；留空则按 App.Id 自动生成，使多实例并存</summary>
        public string MutexName { get; set; } = "";

        /// <summary>命名管道名；留空则按 App.Id 自动生成</summary>
        public string PipeName { get; set; } = "";

        /// <summary>Edge PWA 的 --app-id 前缀，最终 id = 前缀 + App.Id</summary>
        public string EdgeAppIdPrefix { get; set; } = "anytray-";

        /// <summary>气泡提示时长（毫秒）</summary>
        public int BalloonTipMs { get; set; } = 3000;

        /// <summary>配置文件变更后是否提示重启</summary>
        public bool WatchConfigFile { get; set; } = true;

        /// <summary>日志设置（Serilog 文件输出）</summary>
        public LogConfig Logging { get; set; } = new LogConfig();
    }

    /// <summary>
    /// 日志设置：Serilog 文件输出，按大小滚动（默认单文件 3MB、最多保留 3 个）。
    /// 服务进程的 stdout/stderr 也会逐行写入日志，方便后台排查。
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

    /// <summary>
    /// 单个 WebApp 配置
    /// </summary>
    public class AppConfig
    {
        /// <summary>唯一标识，用于生成互斥体名/管道名/app-id，建议填写</summary>
        public string Id { get; set; } = "app";

        /// <summary>托盘菜单与气泡提示中显示的名称</summary>
        public string Name { get; set; } = "";

        /// <summary>托盘图标文件路径（相对配置文件目录），留空用内置图标</summary>
        public string IconFile { get; set; } = "";

        /// <summary>程序启动时是否自动启动服务并打开界面</summary>
        public bool AutoStart { get; set; } = false;

        public ServiceConfig Service { get; set; } = new ServiceConfig();
        public BrowserConfig Browser { get; set; } = new BrowserConfig();
    }

    /// <summary>
    /// 后台服务启动 / 停止 / URL 发现配置
    /// </summary>
    public class ServiceConfig
    {
        /// <summary>要启动的可执行文件，如 cmd、python、node 或完整路径</summary>
        public string FileName { get; set; } = "cmd";

        /// <summary>命令行参数，支持 {Port} 占位符</summary>
        public string Arguments { get; set; } = "";

        /// <summary>工作目录，留空则用程序所在目录</summary>
        public string WorkingDirectory { get; set; } = "";

        /// <summary>是否不创建窗口</summary>
        public bool CreateNoWindow { get; set; } = true;

        /// <summary>服务监听端口：用于停止服务（netstat 找 PID）和兜底 URL</summary>
        public int Port { get; set; } = 0;

        /// <summary>URL 来源：Console（stdout 正则提取）| Hook（脚本解析 stdout）| Fixed（固定 URL）| None（不打开）</summary>
        public string UrlSource { get; set; } = "Console";

        /// <summary>Console 模式下从 stdout 提取 URL 的正则表达式</summary>
        public string UrlRegex { get; set; } = @"http://127\.0\.0\.1:[^\s]+";

        /// <summary>Fixed 模式下的固定 URL，可含 {Port} 占位符</summary>
        public string UrlFixed { get; set; } = "";

        /// <summary>Hook 模式下的脚本配置（UrlSource=Hook 时生效）</summary>
        public HookConfig UrlHook { get; set; } = new HookConfig();

        /// <summary>服务就绪判定：等它放行后才打开界面，避免浏览器拿到 ERR_CONNECTION_REFUSED</summary>
        public ReadyConfig Ready { get; set; } = new ReadyConfig();
    }

    /// <summary>
    /// 服务就绪判定。URL 发现解决「打开哪个地址」，这里解决「什么时候可以打开」——
    /// 进程起来了但 socket 还没 bind 时开窗，用户只会看到错误页（应用窗口没有地址栏可刷新）。
    ///
    /// Mode：
    ///   Console（默认）— 等 stdout / stderr 出现 Regex 任一条；Regex 为空则退化为「解析到 URL 即就绪」
    ///   Port           — 轮询 TCP 端口可连接
    ///   Http           — 轮询 GET HttpUrl，收到任何 HTTP 响应（含 4xx/5xx）即视为就绪
    ///   Delay          — 固定延时后放行（最省心的兜底）
    ///   None           — 进程启动即视为就绪（旧行为）
    /// 无论哪种模式，进程在放行前就退出都会立刻按失败处理，不会干等到超时。
    /// </summary>
    public class ReadyConfig
    {
        /// <summary>判定方式：Console | Port | Http | Delay | None</summary>
        public string Mode { get; set; } = "Console";

        /// <summary>
        /// 就绪标记正则（任一命中即就绪，不区分大小写）。可写单个字符串或字符串数组；
        /// 留空时 Console 模式退化为「URL 正则命中即就绪」。
        /// </summary>
        [JsonConverter(typeof(StringOrArrayConverter))]
        public List<string> Regex { get; set; } = new List<string>();

        /// <summary>Http 模式的探测地址，可含 {Port}；留空则用它 http://127.0.0.1:{Port}/</summary>
        public string HttpUrl { get; set; } = "";

        /// <summary>等待上限（毫秒），超过后按 OnTimeout 处理</summary>
        public int TimeoutMs { get; set; } = 30000;

        /// <summary>轮询间隔（毫秒），Port / Http 模式用</summary>
        public int PollIntervalMs { get; set; } = 250;

        /// <summary>Delay 模式的延时（毫秒）</summary>
        public int DelayMs { get; set; } = 3000;

        /// <summary>超时处理：Open（Banner 提示后照样开窗，URL 未知时用端口兜底）| Warn（只提示不开窗）| Stop（停服务并报错）</summary>
        public string OnTimeout { get; set; } = "Open";
    }

    /// <summary>
    /// URL 解析脚本配置：用内嵌 JS 引擎（Jint）执行脚本。
    /// 脚本需定义函数 parse(line) 返回 URL 字符串或 null；引擎复用同一实例，
    /// 脚本可用全局变量跨行累积状态。引擎注入 PORT / APP_ID 全局供拼接 URL。
    /// ScriptFile 与 Script 二选一（Script 非空则优先）。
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

    /// <summary>
    /// 前台界面（浏览器）配置
    /// </summary>
    public class BrowserConfig
    {
        /// <summary>
        /// App（应用窗口，按 Kind 选浏览器）| Default（默认浏览器，带地址栏）| None（不打开）。
        /// Default 与 System 等价，都表示系统默认浏览器（此时不建 profile、「清除缓存」跳过）。
        /// 兼容旧值 EdgePwa —— 等价于 App + Kind=Edge。
        /// </summary>
        public string Mode { get; set; } = "App";

        /// <summary>
        /// 浏览器种类：留空按 Edge → Chrome → Chromium → Brave → Vivaldi → Opera → Firefox 自动探测；
        /// 也可指定 Edge / Chrome / Chromium / Brave / Vivaldi / Opera / Firefox / System / Custom。
        /// Chromium 系用 --app 开应用窗口，Firefox 用 Taskbar Tab（见 README）。
        /// </summary>
        public string Kind { get; set; } = "";

        /// <summary>Kind=Custom 时的浏览器 exe 完整路径</summary>
        public string ExePath { get; set; } = "";

        /// <summary>
        /// 独立用户数据目录的根；最终目录为 &lt;ProfileDir&gt;\&lt;App.Id&gt;-&lt;浏览器&gt;。
        /// 留空则用 %LOCALAPPDATA%\AnyTray\Profiles。独立 profile 保证不串用户的日常浏览器登录态，
        /// 也让"清除缓存""关闭窗口"能精确定位。
        /// </summary>
        public string ProfileDir { get; set; } = "";

        /// <summary>Chromium 系的 --app-id，留空则用 全局前缀 + App.Id</summary>
        public string AppId { get; set; } = "";

        /// <summary>覆盖打开地址，留空则用服务解析出的 URL</summary>
        public string StartUrl { get; set; } = "";

        /// <summary>附加到浏览器的额外启动参数</summary>
        public string ExtraArgs { get; set; } = "";
    }

    /// <summary>
    /// 让 JSON 里的 Ready.Regex 既能写字符串也能写数组：
    ///   "Regex": "Application started"   等价于   "Regex": ["Application started"]
    /// </summary>
    public class StringOrArrayConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(List<string>);
        }

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue,
            JsonSerializer serializer)
        {
            var list = new List<string>();
            if (reader.TokenType == JsonToken.String)
            {
                var s = reader.Value as string;
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            else if (reader.TokenType == JsonToken.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                {
                    if (reader.TokenType == JsonToken.String)
                    {
                        var s = reader.Value as string;
                        if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
            }
            else if (reader.TokenType != JsonToken.Null)
            {
                reader.Skip();
            }
            return list;
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            serializer.Serialize(writer, value);
        }
    }
}
