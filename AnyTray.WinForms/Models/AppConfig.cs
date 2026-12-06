namespace AnyTray.Models
{
    /// <summary>
    /// 根配置，对应 appsettings.json。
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

        /// <summary>URL 来源：Console（stdout 正则提取）| Fixed（固定 URL）| None（不打开）</summary>
        public string UrlSource { get; set; } = "Console";

        /// <summary>Console 模式下从 stdout 提取 URL 的正则表达式</summary>
        public string UrlRegex { get; set; } = @"http://127\.0\.0\.1:[^\s]+";

        /// <summary>Fixed 模式下的固定 URL，可含 {Port} 占位符</summary>
        public string UrlFixed { get; set; } = "";
    }

    /// <summary>
    /// 前台界面（浏览器）配置
    /// </summary>
    public class BrowserConfig
    {
        /// <summary>打开模式：EdgePwa（Edge 应用窗口）| Default（默认浏览器）| None（不打开）</summary>
        public string Mode { get; set; } = "EdgePwa";

        /// <summary>Edge PWA 的 --app-id，留空则用 全局前缀 + App.Id</summary>
        public string AppId { get; set; } = "";

        /// <summary>覆盖打开地址，留空则用服务解析出的 URL</summary>
        public string StartUrl { get; set; } = "";

        /// <summary>附加到 Edge 的额外启动参数</summary>
        public string ExtraArgs { get; set; } = "";
    }
}
