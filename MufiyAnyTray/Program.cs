using System.Reflection;
using Mufiy;
using Mufiy.Desktop.NativeWebView;
using Mufiy.Platform.Desktop.Provider;
using MufiyAnyTray.Models;
using MufiyAnyTray.Services;
using MufiyAnyTray.Windows;

namespace MufiyAnyTray
{
    /// <summary>
    /// 程序入口：Mufiy 的 Create → 配置 → Build → Run 四步，
    /// 配置加载规则、单实例与日志策略与 AnyTray 保持一致。
    /// </summary>
    internal static class Program
    {
        /// <summary>当前配置（托盘层从这里取）</summary>
        internal static TrayConfig? Config;

        /// <summary>启动阶段错误：非空时主窗口显示错误框后退出</summary>
        internal static string StartupError = "";

        /// <summary>第二实例发来的开窗请求（托盘层注册）</summary>
        internal static Action? OpenRequested;

        private static SingleInstance? _instance;

        [STAThread]
        private static int Main(string[] args)
        {
            string exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "MufiyAnyTray");

            if (HasFlag(args, "--help") || HasFlag(args, "-h") || HasFlag(args, "/?"))
            {
                PrintUsage(exeName);
                return 0;
            }

            if (HasFlag(args, "--version"))
            {
                Console.WriteLine(Version);
                return 0;
            }

            bool checkOnly = HasFlag(args, "--check");
            string? explicitConfig = args.FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
            bool hasExplicitConfig = !string.IsNullOrWhiteSpace(explicitConfig);
            string configPath = hasExplicitConfig ? explicitConfig! : ConfigService.GetExeConfigPath();

            TrayConfig cfg;
            try
            {
                cfg = ConfigService.Load(configPath, createDefaultIfMissing: hasExplicitConfig);
            }
            catch (Exception ex)
            {
                // 配置都读不到时也要留痕：按默认日志设置写到 exe 目录 logs 下
                LogService.InitFallback(exeName, ConfigService.BaseDir);
                LogService.Error(ex, "加载配置失败：" + configPath);

                if (checkOnly)
                {
                    Console.Error.WriteLine(ex.Message);
                    LogService.Shutdown();
                    return 2;
                }

                StartupError = ex.Message;
                RunApp(null);
                LogService.Shutdown();
                return 2;
            }

            LogService.Init(cfg);
            LogService.Info($"MufiyAnyTray 启动，版本 {Version}，配置：{ConfigService.ConfigPath}");
            if (hasExplicitConfig) LogService.Debug("命令行指定配置：" + configPath);

            if (checkOnly)
            {
                PrintCheck(cfg);
                LogService.Shutdown();
                return 0;
            }

            // 单实例：同一配置只允许一个实例，第二实例转发开窗请求后退出
            string instanceName = ConfigService.GetInstanceName(cfg);
            _instance = SingleInstance.Acquire(instanceName, ConfigService.ConfigDir,
                () => OpenRequested?.Invoke());

            if (!_instance.Acquired)
            {
                LogService.Info($"已有实例在运行（{instanceName}），转发开窗请求后退出");
                SingleInstance.NotifyRunning(instanceName, ConfigService.ConfigDir);
                _instance.Dispose();
                LogService.Shutdown();
                return 0;
            }

            Config = cfg;
            try
            {
                RunApp(cfg);
            }
            catch (Exception ex)
            {
                LogService.Error(ex, "主循环异常退出");
            }
            finally
            {
                LogService.Info("MufiyAnyTray 退出");
                _instance.Dispose();
                LogService.Shutdown();
            }
            return 0;
        }

        private static void RunApp(TrayConfig? cfg)
        {
            MufiyAppBuilder builder = MufiyApp.Create()
                .AppConfiguration(option =>
                {
                    // 托盘工具不需要动画/特效，软件渲染在后端驱动缺失的环境（虚拟机、远程桌面）最稳
                    option.GpuBackend = GpuBackendType.Software;
                    option.EnableFileLog = true;
                })
                .UseDesktopPlatform()
                .RegisterTheme<Win10Theme>()
                .UseMainWindow<TrayHostWindow>();

            if (NeedsWebView(cfg))
                builder = builder.UseNativeWebView();

            builder.Build();
            MufiyApp.Run();
        }

        /// <summary>
        /// 是否可能用到内嵌 WebView（决定要不要注册 WebView 平台服务）。
        /// 配置首选内嵌但本机缺内核时不再注册，直接由 AppRuntime 回退到浏览器应用窗口。
        /// </summary>
        private static bool NeedsWebView(TrayConfig? cfg)
        {
            if (cfg == null) return false;
            string mode = (cfg.App.Browser.Mode ?? "Embedded").Trim();
            bool wantsEmbedded = !(mode.Equals("None", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("Default", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("App", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("Kiosk", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("FirefoxKiosk", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("EdgePwa", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("ChromePwa", StringComparison.OrdinalIgnoreCase)
                                   || mode.Equals("ChromiumPwa", StringComparison.OrdinalIgnoreCase));

            if (!wantsEmbedded) return false;

            if (!WebViewSupport.IsAvailable)
            {
                LogService.Warn("内嵌 WebView 不可用（" + WebViewSupport.Reason + "），将回退到浏览器应用窗口");
                return false;
            }
            return true;
        }

        private static bool HasFlag(string[] args, string flag)
            => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        private static string Version
        {
            get
            {
                try { return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"; }
                catch { return "unknown"; }
            }
        }

        private static void PrintUsage(string exeName)
        {
            string text = $"""
                MufiyAnyTray {Version} - 基于 Mufiy 的跨平台 WebApp 托盘调度工具（Windows / Linux / macOS）

                用法：
                  {exeName}                  不带参数：读取与程序同名的 json（{exeName}.json），找不到报错退出
                  {exeName} <配置.json>       用指定配置；文件不存在时先写默认模板再报错
                  {exeName} --check          只校验配置并打印运行摘要（不启动托盘）
                  {exeName} --version        打印版本
                  {exeName} --help           打印本帮助

                说明：把 exe 改名为 abc（abc.exe）后，不带参数启动会找 abc.json；控制文件名跟 exe 走。
                """;
            Console.WriteLine(text);
        }

        private static void PrintCheck(TrayConfig cfg)
        {
            var svc = cfg.App.Service;
            var browser = cfg.App.Browser;
            string iconPath = ConfigService.ResolveIconPath(cfg.App.IconFile);

            var lines = new List<string>
            {
                $"MufiyAnyTray {Version}（net10.0 / Mufiy，{Environment.OSVersion.Platform}）",
                $"配置文件    : {ConfigService.ConfigPath}",
                $"应用        : {(string.IsNullOrEmpty(cfg.App.Name) ? cfg.App.Id : cfg.App.Name)}（Id: {cfg.App.Id}）",
                $"服务命令    : {svc.FileName} {svc.Arguments}".TrimEnd(),
                $"工作目录    : {(string.IsNullOrWhiteSpace(svc.WorkingDirectory) ? ConfigService.BaseDir : svc.WorkingDirectory)}",
                $"端口        : {svc.Port}",
                $"URL 来源    : {svc.UrlSource}" + (svc.UrlSource.Equals("Fixed", StringComparison.OrdinalIgnoreCase) ? $"（{svc.UrlFixed}）" : ""),
                $"浏览器模式  : {browser.Mode}"
                    + (string.IsNullOrWhiteSpace(browser.Kind) ? "" : $"（Kind: {browser.Kind}）"),
                $"内嵌 WebView: {(WebViewSupport.IsAvailable ? "可用" : "不可用（" + WebViewSupport.Reason + "）")}",
                $"浏览器 profile: {BrowserService.GetProfilePath(cfg.App.Id, browser.ProfileDir)}",
                $"自动启动    : {(cfg.App.AutoStart ? "是" : "否")}",
                $"托盘图标    : {(string.IsNullOrWhiteSpace(iconPath) ? "（未配置）" : iconPath + (File.Exists(iconPath) ? "" : "（不存在）"))}",
                $"日志        : {(string.IsNullOrEmpty(LogService.LogFile) ? "未启用" : LogService.LogFile)}（{LogService.Policy}）",
                $"实例锁      : {ConfigService.GetInstanceName(cfg)}"
            };

            foreach (string line in lines)
                Console.WriteLine(line);

            if (LogService.Policy.Contains("不可用"))
                Console.WriteLine("警告：日志不可用，请检查日志目录权限。");
        }
    }
}
