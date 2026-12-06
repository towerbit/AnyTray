using System.Collections.Generic;

namespace AnyTray.Models
{
    /// <summary>
    /// 根配置，对应 appsettings.json
    /// </summary>
    public class TrayConfig
    {
        public TraySettings Settings { get; set; } = new TraySettings();
        public List<AppConfig> Apps { get; set; } = new List<AppConfig>();
    }

    /// <summary>
    /// 全局设置
    /// </summary>
    public class TraySettings
    {
        /// <summary>单实例互斥体名称（会加 Global\ 前缀）</summary>
        public string MutexName { get; set; } = "AnyTray_SingleInstance";

        /// <summary>命名管道名称，用于第二实例通知已运行实例打开窗口</summary>
        public string PipeName { get; set; } = "AnyTray_OpenWindow_Pipe";

        /// <summary>Edge PWA 的 --app-id 前缀，最终 id = 前缀 + App.Id</summary>
        public string EdgeAppIdPrefix { get; set; } = "anytray-";

        /// <summary>气泡提示默认时长（毫秒）</summary>
        public int BalloonTipMs { get; set; } = 3000;

        /// <summary>从服务控制台读取 URL 的最长等待时间（毫秒）</summary>
        public int ServiceStartupTimeoutMs { get; set; } = 30000;

        /// <summary>修改配置文件后是否提示重新加载</summary>
        public bool WatchConfigFile { get; set; } = true;
    }

    /// <summary>
    /// 单个 WebApp 配置
    /// </summary>
    public class AppConfig
    {
        /// <summary>唯一标识，用于命令行 / 管道消息指定打开哪个应用</summary>
        public string Id { get; set; } = "";

        /// <summary>托盘菜单显示名称</summary>
        public string Name { get; set; } = "";

        /// <summary>是否启用（禁用的应用不出现在菜单、不启动）</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>启动托盘时是否自动启动该服务并打开界面</summary>
        public bool AutoStart { get; set; } = false;

        /// <summary>可选图标文件路径（相对配置目录），留空用默认图标</summary>
        public string IconFile { get; set; } = "";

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

        /// <summary>URL 来源：Console（从 stdout 正则提取）| Fixed（固定 URL）| None（不打开）</summary>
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
