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

        /// <summary>打开前台界面（按 Browser.Mode 选择内嵌窗口 / 浏览器应用窗口 / 默认浏览器）</summary>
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

            if (TryGetBrowserKind(mode, out BrowserKind kind))
            {
                LogService.Info(DisplayName + $" 以 {kind} 应用窗口打开：" + url + "（app-id " + AppId + "）");
                Process? proc = BrowserService.OpenPwa(url, AppId, browser.ExtraArgs, kind);
                if (proc != null)
                {
                    _windowProc = proc;
                    return;
                }
                LogService.Warn($"{kind} 不可用，回退到内嵌窗口 / 默认浏览器");
            }

            // Embedded：框架内嵌 WebView 窗口，三平台一致
            if (WindowHost != null && WindowHost.OpenWindow(url, DisplayName))
            {
                LogService.Info(DisplayName + " 已在内嵌窗口打开：" + url);
                return;
            }

            LogService.Warn(DisplayName + " 内嵌窗口不可用，回退到默认浏览器：" + url);
            if (!BrowserService.OpenDefault(url)) Raise(DisplayName + " 打开界面失败");
        }

        private static bool TryGetBrowserKind(string mode, out BrowserKind kind)
        {
            if (mode.Equals("EdgePwa", StringComparison.OrdinalIgnoreCase)) { kind = BrowserKind.Edge; return true; }
            if (mode.Equals("ChromePwa", StringComparison.OrdinalIgnoreCase)) { kind = BrowserKind.Chrome; return true; }
            if (mode.Equals("ChromiumPwa", StringComparison.OrdinalIgnoreCase)) { kind = BrowserKind.Chromium; return true; }
            kind = default;
            return false;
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
                bool existed = BrowserService.ClearCache(AppId);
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
