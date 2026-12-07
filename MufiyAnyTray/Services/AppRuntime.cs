using System.Diagnostics;
using System.Text.RegularExpressions;
using MufiyAnyTray.Models;

namespace MufiyAnyTray.Services
{
    /// <summary>内嵌界面宿主（由托盘层实现，负责在 UI 线程打开/关闭 WebView 窗口）</summary>
    public interface IEmbeddedWindowHost
    {
        bool OpenWindow(string url, string title);
        void CloseWindow();
    }

    /// <summary>
    /// 单个 WebApp 的运行时：后台服务的启动/停止、URL 发现、界面打开。
    /// 状态通过事件抛出，由托盘层在 UI 线程处理；后台线程一律经 _post 回到 UI 线程。
    /// </summary>
    public sealed class AppRuntime : IDisposable
    {
        public TrayConfig Config { get; }
        public string AppUrl { get; private set; } = "";

        /// <summary>内嵌窗口宿主；为 null 时 Embedded 模式回退到默认浏览器</summary>
        public IEmbeddedWindowHost? WindowHost { get; set; }

        /// <summary>提示消息（已在 UI 线程）</summary>
        public event Action<string>? Notify;

        /// <summary>服务状态变化（启动 / 退出 / 停止），供托盘刷新菜单与提示</summary>
        public event Action? ServiceStateChanged;

        private readonly Action<Action> _post;
        private CancellationTokenSource? _readCts;
        private JsUrlHook? _hook;
        private Process? _service;
        private Process? _windowProc;

        public AppRuntime(TrayConfig config, Action<Action> postToUi)
        {
            Config = config;
            _post = postToUi;
        }

        private AppConfig App => Config.App;

        public string DisplayName => string.IsNullOrEmpty(App.Name) ? App.Id : App.Name;

        public string AppId => !string.IsNullOrWhiteSpace(App.Browser.AppId)
            ? App.Browser.AppId
            : (string.IsNullOrWhiteSpace(Config.Settings.EdgeAppIdPrefix) ? "anytray-" : Config.Settings.EdgeAppIdPrefix) + App.Id;

        /// <summary>服务是否在运行：优先看自己启动的进程，其次探测端口</summary>
        public bool IsServiceRunning
        {
            get
            {
                try
                {
                    if (_service != null && !_service.HasExited) return true;
                }
                catch { }
                return PortUtil.IsListening(App.Service.Port);
            }
        }

        /// <summary>托盘提示文本</summary>
        public string StatusText
        {
            get
            {
                bool running = IsServiceRunning;
                string text = DisplayName + (running ? "（运行中）" : "（已停止）");
                return text.Length > 100 ? text.Substring(0, 100) : text;
            }
        }

        private void Raise(string message)
        {
            _post(() => Notify?.Invoke(message));
        }

        // ===== 服务进程 =====

        /// <summary>启动后台服务并异步发现 URL；发现后自动打开界面</summary>
        public bool StartService()
        {
            var svc = App.Service;
            if (string.IsNullOrWhiteSpace(svc.FileName))
            {
                Raise(DisplayName + " 未配置 Service.FileName");
                return false;
            }

            if (IsServiceRunning)
            {
                LogService.Info(DisplayName + " 服务已在运行，直接打开界面");
                Raise(DisplayName + " 服务已在运行");
                OpenWindow();
                return true;
            }

            string args = ReplacePort(svc.Arguments, svc.Port);
            string workDir = string.IsNullOrWhiteSpace(svc.WorkingDirectory)
                ? ConfigService.BaseDir
                : svc.WorkingDirectory;

            LogService.Info($"{DisplayName} 启动服务：{svc.FileName} {args}（工作目录 {workDir}，端口 {svc.Port}，URL 来源 {svc.UrlSource}）");

            string source = (svc.UrlSource ?? "Console").Trim();
            bool hookMode = source.Equals("Hook", StringComparison.OrdinalIgnoreCase);
            _hook = null;
            if (hookMode)
            {
                try
                {
                    _hook = new JsUrlHook(svc.UrlHook, svc.Port, AppId, DisplayName);
                }
                catch (Exception ex)
                {
                    LogService.Error(ex, DisplayName + " URL 解析脚本加载失败");
                    Raise(DisplayName + " URL 解析脚本加载失败：" + ex.Message);
                    return false;
                }
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = svc.FileName,
                    Arguments = args,
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = svc.CreateNoWindow,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                process.Exited += (s, e) =>
                {
                    string detail;
                    try { detail = "退出码 " + process.ExitCode; }
                    catch { detail = "退出码未知"; }
                    LogService.Warn(DisplayName + " 服务进程已退出，" + detail);
                    _post(() =>
                    {
                        Notify?.Invoke(DisplayName + " 服务进程已退出");
                        ServiceStateChanged?.Invoke();
                    });
                };

                process.Start();
                _service = process;
                AppUrl = "";
                try { LogService.Info(DisplayName + " 服务进程 PID " + process.Id); }
                catch { }

                ResetReaderToken();
                CancellationToken token = _readCts!.Token;

                Task.Factory.StartNew(() => WatchStdout(process, token), token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Task.Factory.StartNew(() => WatchStderr(process, token), token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);

                if (source.Equals("Fixed", StringComparison.OrdinalIgnoreCase))
                {
                    AppUrl = ReplacePort(svc.UrlFixed, svc.Port);
                    LogService.Info(DisplayName + " 使用固定 URL：" + AppUrl);
                    Raise(DisplayName + " 服务已启动");
                    _post(OpenWindow);
                }
                else if (source.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    Raise(DisplayName + " 服务已启动");
                }
                else if (hookMode)
                {
                    Raise(DisplayName + " 服务正在启动，等待脚本解析 URL...");
                }
                else
                {
                    Raise(DisplayName + " 服务正在启动，请稍候...");
                }

                _post(() => ServiceStateChanged?.Invoke());
                return true;
            }
            catch (Exception ex)
            {
                LogService.Error(ex, DisplayName + " 服务启动失败");
                Raise(DisplayName + " 服务启动失败：" + ex.Message);
                return false;
            }
        }

        private void ResetReaderToken()
        {
            try { _readCts?.Cancel(); } catch { }
            try { _readCts?.Dispose(); } catch { }
            _readCts = new CancellationTokenSource();
        }

        /// <summary>统一读取 stdout：逐行写日志；Console 模式用正则、Hook 模式交给 JS 引擎解析 URL</summary>
        private void WatchStdout(Process process, CancellationToken token)
        {
            var svc = App.Service;
            string source = (svc.UrlSource ?? "Console").Trim();
            bool hookMode = source.Equals("Hook", StringComparison.OrdinalIgnoreCase);
            bool discover = !source.Equals("Fixed", StringComparison.OrdinalIgnoreCase)
                && !source.Equals("None", StringComparison.OrdinalIgnoreCase);
            Regex? regex = null;

            if (discover && !hookMode)
            {
                string pattern = string.IsNullOrWhiteSpace(svc.UrlRegex)
                    ? @"http://127\.0\.0\.1:[^\s]+"
                    : svc.UrlRegex;
                try { regex = new Regex(pattern, RegexOptions.IgnoreCase); }
                catch (Exception ex)
                {
                    LogService.Error(ex, DisplayName + " URL 正则无效，改为只记录输出：" + pattern);
                    Raise(DisplayName + " URL 正则无效：" + ex.Message);
                    discover = false;
                }
            }

            // Hook 超时提示（仅提示，不终止服务）
            if (hookMode && svc.UrlHook != null && svc.UrlHook.TimeoutMs > 0)
            {
                int timeout = svc.UrlHook.TimeoutMs;
                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        if (!token.WaitHandle.WaitOne(timeout)) return;
                        if (string.IsNullOrEmpty(AppUrl) && !token.IsCancellationRequested)
                        {
                            LogService.Warn(DisplayName + $" 脚本在 {timeout}ms 内未返回 URL");
                            Raise(DisplayName + $" 脚本在 {timeout}ms 内未返回 URL");
                        }
                    }
                    catch { }
                }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            try
            {
                while (!token.IsCancellationRequested && !process.HasExited)
                {
                    string? line = process.StandardOutput.ReadLine();
                    if (line == null) break;
                    LogService.Service("out", line);

                    if (!discover) continue;

                    string? url;
                    if (hookMode)
                    {
                        url = _hook?.Parse(line);
                    }
                    else
                    {
                        Match m = regex!.Match(line);
                        url = m.Success ? m.Value.Trim().TrimEnd('。', ',', ';', ')', ']') : null;
                    }

                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        OnUrlFound(url!);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    LogService.Error(ex, DisplayName + " 读取服务 stdout 异常");
            }
        }

        private void WatchStderr(Process process, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested && !process.HasExited)
                {
                    string? err = process.StandardError.ReadLine();
                    if (err == null) break;
                    LogService.Service("err", err);
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    LogService.Debug(DisplayName + " 读取 stderr 结束：" + ex.Message);
            }
        }

        private void OnUrlFound(string url)
        {
            AppUrl = url;
            LogService.Info(DisplayName + " 解析到服务地址：" + url);
            _post(() =>
            {
                Notify?.Invoke(DisplayName + " 服务已就绪");
                OpenWindow();
            });
        }

        /// <summary>停止服务：先终止自己启动的进程树，再按端口清理残留</summary>
        public bool StopService()
        {
            int port = App.Service.Port;
            bool killed = false;
            LogService.Info(DisplayName + " 准备停止服务（端口 " + port + "）");

            if (_service != null)
            {
                try
                {
                    if (!_service.HasExited)
                    {
                        _service.Kill(entireProcessTree: true);
                        _service.WaitForExit(3000);
                        LogService.Info(DisplayName + " 已终止服务进程树 PID " + _service.Id);
                        killed = true;
                    }
                }
                catch (Exception ex)
                {
                    LogService.Warn(DisplayName + " 终止服务进程失败：" + ex.Message);
                }
            }

            if (PortUtil.IsListening(port))
            {
                foreach (int pid in PortUtil.FindListeningPids(port))
                {
                    if (PortUtil.TryKill(pid))
                    {
                        LogService.Info(DisplayName + " 已终止监听进程 PID " + pid);
                        killed = true;
                    }
                }
            }

            try { _readCts?.Cancel(); } catch { }
            _hook = null;

            Raise(killed
                ? DisplayName + " 服务已停止"
                : DisplayName + " 未发现运行中的服务（端口 " + port + "）");
            _post(() => ServiceStateChanged?.Invoke());
            return killed;
        }

        public void RestartService()
        {
            LogService.Info(DisplayName + " 重启服务");
            StopService();
            Thread.Sleep(300);
            StartService();
        }

        // ===== 界面 =====

        /// <summary>
        /// 打开前台界面。按 Browser.Mode 决定首选方式，失败时按
        /// 「应用窗口 / kiosk → 内嵌 WebView → 默认浏览器」逐级回退，
        /// 任何一级都写日志说明原因，不静默失败。
        /// </summary>
        public void OpenWindow()
        {
            string url = GetOpenUrl();
            if (string.IsNullOrWhiteSpace(url))
            {
                LogService.Warn(DisplayName + " 打开界面失败：尚无可用 URL");
                Raise(DisplayName + " 尚无可用 URL，服务可能仍在启动");
                return;
            }

            var browser = App.Browser;
            string mode = (browser.Mode ?? "Embedded").Trim();

            if (mode.Equals("None", StringComparison.OrdinalIgnoreCase))
            {
                Raise(DisplayName + " 配置为不打开界面");
                return;
            }

            if (mode.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                LogService.Info(DisplayName + " 用默认浏览器打开：" + url);
                if (!BrowserService.OpenDefault(url)) Raise(DisplayName + " 打开默认浏览器失败");
                return;
            }

            // 首选：浏览器应用窗口 / Firefox kiosk
            if (TryResolveAppIntent(mode, browser, out BrowserKind kind, out bool kiosk))
            {
                bool opened = kiosk
                    ? TryKiosk(url, browser, kind)
                    : TryChromiumApp(url, browser, kind);
                if (opened) return;
                LogService.Warn(DisplayName + $" {kind} 方式打开失败，回退到内嵌窗口 / 默认浏览器");
            }
            else if (!IsEmbeddedMode(mode))
            {
                LogService.Warn(DisplayName + $" 未识别的 Browser.Mode={mode}，按 Embedded 处理");
            }

            // 次选：内嵌 WebView
            if (TryEmbedded(url)) return;

            // 兜底：默认浏览器。如果首选是 Embedded（未走到这里的应用窗口分支），先试一次应用窗口
            if (IsEmbeddedMode(mode) && TryChromiumApp(url, browser, null)) return;

            LogService.Warn(DisplayName + " 回退到默认浏览器：" + url);
            if (!BrowserService.OpenDefault(url)) Raise(DisplayName + " 打开界面失败");
        }

        /// <summary>是否 Embedded（含无法识别的值，按默认处理）</summary>
        private static bool IsEmbeddedMode(string mode)
        {
            return mode.Equals("Embedded", StringComparison.OrdinalIgnoreCase)
                   || (!IsKnownMode(mode));
        }

        private static bool IsKnownMode(string mode)
        {
            return mode.Equals("App", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("Default", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("None", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("Kiosk", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("FirefoxKiosk", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("EdgePwa", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("ChromePwa", StringComparison.OrdinalIgnoreCase)
                   || mode.Equals("ChromiumPwa", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 把 Mode 解析成「用哪个浏览器、要不要 kiosk」。
        /// Mode=App 时按 Kind 取；Kind 留空则自动探测 Chromium 系，Firefox 只能走 kiosk。
        /// </summary>
        private static bool TryResolveAppIntent(string mode, Models.BrowserConfig browser,
                                                out BrowserKind kind, out bool kiosk)
        {
            kiosk = false;

            if (mode.Equals("Kiosk", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("FirefoxKiosk", StringComparison.OrdinalIgnoreCase))
            {
                kind = BrowserKind.Firefox;
                kiosk = true;
                return true;
            }

            if (mode.Equals("EdgePwa", StringComparison.OrdinalIgnoreCase)) { kind = BrowserKind.Edge; return true; }
            if (mode.Equals("ChromePwa", StringComparison.OrdinalIgnoreCase)) { kind = BrowserKind.Chrome; return true; }
            if (mode.Equals("ChromiumPwa", StringComparison.OrdinalIgnoreCase)) { kind = BrowserKind.Chromium; return true; }

            if (!mode.Equals("App", StringComparison.OrdinalIgnoreCase))
            {
                kind = default;
                return false;
            }

            BrowserKind? configured = BrowserService.ParseKind(browser.Kind);
            if (configured == null && !string.IsNullOrWhiteSpace(browser.Kind))
            {
                // Mufiy 版只为兜底路径保留四家，其余种类按自动探测处理
                LogService.Warn($"Browser.Kind={browser.Kind} 在 Mufiy 版未实现，改为自动探测");
            }

            // Firefox 没有应用窗口，统一走 kiosk
            if (configured == BrowserKind.Firefox)
            {
                kind = BrowserKind.Firefox;
                kiosk = true;
                return true;
            }

            if (configured == BrowserKind.System)
            {
                kind = BrowserKind.System;
                return true;
            }

            // Kind 留空：按与 WinForms / Rust 版一致的顺序探测
            if (configured == null)
            {
                var found = BrowserService.FindAnyChromium();
                if (found == null)
                {
                    LogService.Warn("未探测到任何 Chromium 系浏览器");
                    kind = default;
                    return false;
                }
                LogService.Info($"未指定 Browser.Kind，自动选用 {found.Value.Kind}");
                kind = found.Value.Kind;
                return true;
            }

            kind = configured.Value;
            return true;
        }

        private bool TryChromiumApp(string url, Models.BrowserConfig browser, BrowserKind? forced)
        {
            if (forced == BrowserKind.System) return false;

            BrowserKind kind = forced ?? default;
            string? exe = null;
            if (forced == null)
            {
                var found = BrowserService.FindAnyChromium();
                if (found == null) return false;
                kind = found.Value.Kind;
                exe = found.Value.Exe;
            }

            LogService.Info(DisplayName + $" 以 {kind} 应用窗口打开：" + url + "（app-id " + AppId + "）");
            Process? proc = BrowserService.OpenApp(url, browser, AppId, kind, exe);
            if (proc == null) return false;
            _windowProc = proc;
            return true;
        }

        private bool TryKiosk(string url, Models.BrowserConfig browser, BrowserKind kind)
        {
            LogService.Info(DisplayName + $" 以 {kind} 打开：" + url);
            Process? proc = BrowserService.OpenKiosk(url, browser, AppId);
            if (proc == null) return false;
            _windowProc = proc;
            return true;
        }

        private bool TryEmbedded(string url)
        {
            if (WindowHost == null) return false;

            if (!WebViewSupport.IsAvailable)
            {
                LogService.Warn(DisplayName + " 内嵌 WebView 不可用（" + WebViewSupport.Reason + "）");
                return false;
            }

            if (!WindowHost.OpenWindow(url, DisplayName)) return false;
            LogService.Info(DisplayName + " 已在内嵌窗口打开：" + url);
            return true;
        }

        private string GetOpenUrl()
        {
            string fixedUrl = App.Browser.StartUrl;
            if (!string.IsNullOrWhiteSpace(fixedUrl)) return ReplacePort(fixedUrl, App.Service.Port);
            return AppUrl;
        }

        /// <summary>清除缓存：关掉界面（内嵌窗口 + 浏览器应用窗口）并删除独立 profile</summary>
        public bool ClearCache()
        {
            try
            {
                CloseWindow();
                bool existed = BrowserService.ClearCache(AppId, App.Browser.ProfileDir);
                LogService.Info(DisplayName + " 清除缓存：" + (existed ? "已删除" : "无缓存可删") + "（app-id " + AppId + "）");
                Raise(existed ? DisplayName + " 缓存已清除" : DisplayName + " 没有可清除的缓存");
                return existed;
            }
            catch (Exception ex)
            {
                LogService.Error(ex, DisplayName + " 清除缓存失败");
                Raise(DisplayName + " 清除缓存失败：" + ex.Message);
                return false;
            }
        }

        public void CloseWindow()
        {
            BrowserService.CloseWindow(_windowProc);
            _windowProc = null;
            WindowHost?.CloseWindow();
        }

        public void Dispose()
        {
            try { _readCts?.Cancel(); } catch { }
            try { _readCts?.Dispose(); } catch { }
            _readCts = null;
            _hook = null;
            _service = null;
        }

        private static string ReplacePort(string? s, int port)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            return s.Replace("{Port}", port.ToString());
        }
    }
}
