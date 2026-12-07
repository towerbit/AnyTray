using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AnyTray.Models;

namespace AnyTray.Services
{
    /// <summary>
    /// 单个 WebApp 的运行时实例：负责其后台服务的启动/停止、URL 发现、浏览器窗口管理。
    /// 状态与 UI 回调通过事件抛出，由 AnyTrayApp 统一在 UI 线程处理。
    /// </summary>
    public sealed class AppRuntime
    {
        public AppConfig Config { get; private set; }
        public string AppUrl { get; private set; } = "";
        public bool IsServiceRunning { get { return IsPortListening(Config.Service.Port); } }

        // UI 线程上下文，StartDsh 里的异步读取完成后用 Post 回到 UI 更新
        private readonly SynchronizationContext _uiContext;
        private readonly string _edgeAppIdPrefix;
        private CancellationTokenSource _readerCts;
        private JsUrlHook _jsHook;   // 内嵌 JS 的 URL 解析 Hook

        // 就绪闸门 + 开窗去重：URL 和就绪信号是两条独立线索，谁后到都由 TryOpen 统一决定
        private ReadyGate _gate;
        private BrowserLauncher _browser;
        private readonly object _openGate = new object();
        private bool _ready;
        private bool _opened;
        private bool _failed;

        public event Action<string> Balloon; // message

        public AppRuntime(AppConfig config, SynchronizationContext uiContext, string edgeAppIdPrefix)
        {
            Config = config;
            _uiContext = uiContext ?? new SynchronizationContext();
            _edgeAppIdPrefix = string.IsNullOrWhiteSpace(edgeAppIdPrefix) ? "anytray-" : edgeAppIdPrefix;
            _browser = new BrowserLauncher(Config.Browser, AppId, DisplayName,
                ConfigService.ResolveIconPath(Config.IconFile));
        }

        public string DisplayName { get { return string.IsNullOrEmpty(Config.Name) ? Config.Id : Config.Name; } }

        public string AppId
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Config.Browser.AppId)) return Config.Browser.AppId;
                return _edgeAppIdPrefix + Config.Id;
            }
        }

        private void Notify(string message)
        {
            if (Balloon == null) return;
            _uiContext.Post(delegate { Balloon(message); }, null);
        }

        /// <summary>启动后台服务并异步发现 URL；发现后自动打开界面</summary>
        public bool StartService()
        {
            var svc = Config.Service;
            string args = ReplacePort(svc.Arguments, svc.Port);
            string workDir = string.IsNullOrWhiteSpace(svc.WorkingDirectory)
                ? AppDomain.CurrentDomain.BaseDirectory
                : svc.WorkingDirectory;

            LogService.Info(DisplayName + " 启动服务：" + svc.FileName + " " + args
                + "（工作目录 " + workDir + "，端口 " + svc.Port + "，URL 来源 " + svc.UrlSource + "）");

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
                process.Exited += delegate
                {
                    try
                    {
                        LogService.Warn(DisplayName + " 服务进程已退出，退出码 " + process.ExitCode);
                    }
                    catch { }
                };
                process.Start();
                AppUrl = "";
                try { LogService.Info(DisplayName + " 服务进程 PID " + process.Id); }
                catch { }

                // 每次启动都重置开窗状态并重建就绪闸门（重启时不能复用上一轮结论）
                ResetOpenState();
                CreateGate();

                // 所有模式共用一个取消令牌：stdout 读取线程和 stderr 排空线程都靠它退出
                ResetReaderToken();
                var readToken = _readerCts.Token;

                // stdout 一律排空并写日志：既保证控制台输出可追溯，也避免缓冲区满阻塞子进程
                Task.Factory.StartNew(() =>
                {
                    WatchConsole(process, readToken);
                }, readToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                if (svc.UrlSource.Equals("Fixed", StringComparison.OrdinalIgnoreCase))
                {
                    AppUrl = ReplacePort(svc.UrlFixed, svc.Port);
                    LogService.Info(DisplayName + " 使用固定 URL：" + AppUrl + "（等服务就绪后再打开）");
                    // 固定 URL 时地址一开始就已知，交给闸门：Console 模式（未配标记）可据此直接放行
                    var gate = _gate;
                    if (gate != null) gate.SignalUrlFound(AppUrl);
                }
                else if (svc.UrlSource.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    // 不打开界面，只调度服务
                }
                else if (svc.UrlSource.Equals("Hook", StringComparison.OrdinalIgnoreCase))
                {
                    // Hook：用内嵌 JS 引擎解析控制台输出
                    try
                    {
                        _jsHook = new JsUrlHook(svc.UrlHook, svc.Port, AppId, DisplayName);
                    }
                    catch (Exception ex)
                    {
                        LogService.Error(ex, DisplayName + " URL 解析脚本加载失败");
                        Notify(DisplayName + " URL 解析脚本加载失败：" + ex.Message);
                        return false;
                    }
                }

                Notify(DisplayName + (_gate == null ? " 服务已启动" : " 服务正在启动，等待就绪..."));

                // stderr 必须排空，否则缓冲区满会阻塞子进程（所有模式通用）
                var errToken = readToken;
                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        string err;
                        while (!errToken.IsCancellationRequested && !process.HasExited)
                        {
                            err = process.StandardError.ReadLine();
                            if (err == null) break;
                            LogService.Service("err", err);
                            // stderr 也要参与就绪判定：Python logging、部分 Java 框架默认写 stderr
                            var gate = _gate;
                            if (gate != null) gate.FeedConsole(err);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!errToken.IsCancellationRequested)
                            LogService.Debug(DisplayName + " 读取 stderr 结束：" + ex.Message);
                    }
                }, errToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                // 闸门在这里启动：两条读取线程都已在跑，不会漏掉启动初期的输出
                var gateToStart = _gate;
                if (gateToStart != null) gateToStart.Start(process);
                return true;
            }
            catch (Exception ex)
            {
                LogService.Error(ex, DisplayName + " 服务启动失败");
                Notify(DisplayName + " 服务启动失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>重建读取循环的取消令牌，先取消上一轮，避免重启后旧线程残留</summary>
        private void ResetReaderToken()
        {
            if (_readerCts != null)
            {
                try { _readerCts.Cancel(); } catch { }
                try { _readerCts.Dispose(); } catch { }
            }
            _readerCts = new CancellationTokenSource();
        }

        /// <summary>
        /// 统一读取服务 stdout：逐行写日志；Console 模式用正则匹配 URL，Hook 模式交给内嵌 JS 引擎解析。
        /// Fixed / None 模式不解析 URL，只记录输出（同时保证管道被排空）。
        /// </summary>
        private void WatchConsole(Process process, CancellationToken token)
        {
            var svc = Config.Service;
            bool hookMode = svc.UrlSource.Equals("Hook", StringComparison.OrdinalIgnoreCase);
            bool discover = !svc.UrlSource.Equals("Fixed", StringComparison.OrdinalIgnoreCase)
                && !svc.UrlSource.Equals("None", StringComparison.OrdinalIgnoreCase);
            Regex regex = null;

            if (discover && !hookMode)
            {
                string pattern = string.IsNullOrWhiteSpace(svc.UrlRegex) ? @"http://127\.0\.0\.1:[^\s]+" : svc.UrlRegex;
                try { regex = new Regex(pattern, RegexOptions.IgnoreCase); }
                catch (Exception ex)
                {
                    LogService.Error(ex, DisplayName + " URL 正则无效，改为只记录输出：" + pattern);
                    Notify(DisplayName + " URL 正则无效：" + ex.Message);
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
                        token.WaitHandle.WaitOne(timeout);
                        if (string.IsNullOrEmpty(AppUrl) && !token.IsCancellationRequested)
                        {
                            LogService.Warn(DisplayName + " 脚本在 " + timeout + "ms 内未返回 URL");
                            Notify(DisplayName + " 脚本在 " + timeout + "ms 内未返回 URL");
                        }
                    }
                    catch { }
                }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            try
            {
                while (!token.IsCancellationRequested && !process.HasExited)
                {
                    string line = process.StandardOutput.ReadLine();
                    if (line == null) break;
                    LogService.Service("out", line);

                    // 每一行都喂给就绪闸门：既匹配标记，也留作失败时的尾部输出
                    var currentGate = _gate;
                    if (currentGate != null) currentGate.FeedConsole(line);

                    if (!discover) continue;

                    string url;
                    if (hookMode)
                    {
                        url = _jsHook != null ? _jsHook.Parse(line) : null;
                    }
                    else
                    {
                        var m = regex.Match(line);
                        url = m.Success ? m.Value.Trim().TrimEnd('。', ',', ';', ')', ']') : null;
                    }

                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        OnUrlFound(url);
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

        private void OnUrlFound(string url)
        {
            AppUrl = url;
            LogService.Info(DisplayName + " 解析到服务地址：" + url);

            // 地址是先决条件之一：Console 模式且没配就绪标记时，它本身就是就绪信号
            var gate = _gate;
            if (gate != null) gate.SignalUrlFound(url);

            _uiContext.Post(delegate { TryOpen(false); }, null);
        }

        // ===== 就绪闸门与开窗协调 =====

        private void ResetOpenState()
        {
            lock (_openGate)
            {
                _ready = false;
                _opened = false;
                _failed = false;
            }
        }

        /// <summary>重建闸门（重启服务时旧结论不能复用）</summary>
        private void CreateGate()
        {
            var old = _gate;
            if (old != null)
            {
                try { old.Dispose(); } catch { }
                _gate = null;
            }

            // UrlSource=None 表示本实例不打开界面，就绪判定没有意义，直接跳过
            if ((Config.Service.UrlSource ?? "").Trim().Equals("None", StringComparison.OrdinalIgnoreCase))
                return;

            var gate = new ReadyGate(Config.Service);
            gate.Ready += OnGateReady;
            gate.Timeout += OnGateTimeout;
            gate.Died += OnGateDied;
            _gate = gate;
        }

        private void OnGateReady(string reason)
        {
            _uiContext.Post(delegate
            {
                lock (_openGate) { _ready = true; }
                Notify(DisplayName + " 服务已就绪（" + reason + "）");
                TryOpen(false);
            }, null);
        }

        private void OnGateTimeout(string reason)
        {
            string policy = (Config.Service.Ready != null ? Config.Service.Ready.OnTimeout : "Open") ?? "Open";
            policy = policy.Trim();

            if (policy.Equals("Stop", StringComparison.OrdinalIgnoreCase))
            {
                lock (_openGate) { _failed = true; }
                Notify(DisplayName + " 启动失败，已停止服务：" + reason);
                _uiContext.Post(delegate { StopService(); }, null);
                return;
            }

            if (policy.Equals("Warn", StringComparison.OrdinalIgnoreCase))
            {
                Notify(DisplayName + "：" + reason);
                return;
            }

            // Open：用户就是要界面，超时也先把窗口打开（URL 未知时用端口兜底），日志里留证据
            LogService.Warn(DisplayName + " 超时仍按配置打开界面");
            _uiContext.Post(delegate
            {
                lock (_openGate) { _ready = true; }
                Notify(DisplayName + " 等待就绪超时，仍尝试打开界面：" + reason);
                TryOpen(true);
            }, null);
        }

        private void OnGateDied(string reason)
        {
            lock (_openGate) { _failed = true; _opened = true; }
            Notify(DisplayName + " 服务启动失败：" + reason);
        }

        /// <summary>
        /// 就绪 + 拿到 URL 同时满足才开窗；只满足一半就等另一半。
        /// allowFallback=true 时（超时兜底）URL 缺失就用 http://127.0.0.1:{Port}/。
        /// </summary>
        private void TryOpen(bool allowFallback)
        {
            string url;
            lock (_openGate)
            {
                if (_opened || _failed || !_ready) return;

                url = GetOpenUrl();
                if (string.IsNullOrWhiteSpace(url) && allowFallback) url = FallbackUrl();
                if (string.IsNullOrWhiteSpace(url)) return;   // 还在等 Console / Hook 解析出地址

                _opened = true;
            }
            OpenWindow(url);
        }

        /// <summary>URL 都不知道时的兜底：本机端口根路径</summary>
        private string FallbackUrl()
        {
            if (Config.Service.Port > 0) return "http://127.0.0.1:" + Config.Service.Port + "/";
            return "";
        }

        /// <summary>通过端口查找并终止监听进程（node 等），兼容 cmd /c 启动方式</summary>
        public bool StopService()
        {
            // 停服务后闸门不能再放行开窗
            lock (_openGate) { _failed = true; }
            var gate = _gate;
            if (gate != null)
            {
                try { gate.Dispose(); } catch { }
                _gate = null;
            }

            int port = Config.Service.Port;
            if (port <= 0)
            {
                Notify(DisplayName + " 未配置端口，无法按端口停止服务");
                return false;
            }

            bool killed = false;
            LogService.Info(DisplayName + " 准备停止服务（端口 " + port + "）");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd",
                    Arguments = "/c netstat -ano | findstr \"127.0.0.1:" + port + " \"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using (var proc = Process.Start(psi))
                {
                    string lines = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit();
                    foreach (string raw in lines.Split('\n'))
                    {
                        string line = raw.Trim();
                        if (line.IndexOf("LISTENING", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (line.IndexOf("127.0.0.1:" + port, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        var parts = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        int pid;
                        if (parts.Length > 0 && int.TryParse(parts[parts.Length - 1], out pid))
                        {
                            try
                            {
                                var target = Process.GetProcessById(pid);
                                target.Kill();
                                target.WaitForExit(3000);
                                LogService.Info(DisplayName + " 已终止监听进程 PID " + pid);
                                killed = true;
                            }
                            catch (Exception ex)
                            {
                                LogService.Warn(DisplayName + " 终止进程 PID " + pid + " 失败：" + ex.Message);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Warn(DisplayName + " 按端口查找进程失败：" + ex.Message);
            }

            if (_readerCts != null)
            {
                try { _readerCts.Cancel(); } catch { }
            }
            _jsHook = null;

            Notify(killed
                ? DisplayName + " 服务已停止"
                : DisplayName + " 未发现运行中的服务（端口 " + port + "）");
            return killed;
        }

        public void RestartService()
        {
            LogService.Info(DisplayName + " 重启服务");
            StopService();
            StartService();
        }

        /// <summary>菜单 / 双击 / 第二实例：打开（已有窗口则聚焦）前台界面</summary>
        public void OpenWindow()
        {
            string url = GetOpenUrl();
            if (string.IsNullOrWhiteSpace(url)) url = FallbackUrl();
            if (string.IsNullOrWhiteSpace(url))
            {
                LogService.Warn(DisplayName + " 打开窗口失败：尚无可用 URL");
                Notify(DisplayName + " 尚无可用 URL，服务可能仍在启动");
                return;
            }
            OpenWindow(url);
        }

        private void OpenWindow(string url)
        {
            var browser = Config.Browser;
            string mode = (browser.Mode ?? "App").Trim();

            if (mode.Equals("None", StringComparison.OrdinalIgnoreCase))
            {
                Notify(DisplayName + " 配置为不打开界面");
                return;
            }

            if (mode.Equals("Default", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("System", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    LogService.Info(DisplayName + " 用默认浏览器打开：" + url);
                    Process.Start(url);
                }
                catch (Exception ex)
                {
                    LogService.Error(ex, DisplayName + " 打开浏览器失败：" + url);
                    Notify(DisplayName + " 打开浏览器失败：" + ex.Message);
                }
                return;
            }

            // 应用窗口（Chromium --app / Firefox Taskbar Tab）；已有窗口时聚焦，不重复开
            string error;
            if (_browser.Open(url, out error))
            {
                LogService.Info(DisplayName + " 已用 " + _browser.BrowserName + " 打开：" + url);
            }
            else
            {
                LogService.Warn(DisplayName + " 打开界面失败（" + _browser.BrowserName + "）：" + url + "：" + error);
                Notify(DisplayName + " 打开界面失败：" + error);
            }
        }

        private string GetOpenUrl()
        {
            string fixedUrl = Config.Browser.StartUrl;
            if (!string.IsNullOrWhiteSpace(fixedUrl)) return ReplacePort(fixedUrl, Config.Service.Port);
            return AppUrl;
        }

        /// <summary>
        /// 清除缓存。用系统默认浏览器时什么都不动 —— 那是用户自己的浏览器数据，
        /// 程序只提示去浏览器里手动清理；应用窗口模式才关窗口 + 删本实例的独占 profile。
        /// </summary>
        public bool ClearCache()
        {
            string mode = (Config.Browser.Mode ?? "").Trim();
            if (mode.Equals("Default", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("System", StringComparison.OrdinalIgnoreCase)
                || _browser.UsesSystemBrowser)
            {
                LogService.Info(DisplayName + " 当前用系统默认浏览器打开，跳过清除缓存");
                Notify(DisplayName + " 当前用系统默认浏览器打开，缓存请在浏览器里手动清除");
                return false;
            }

            try
            {
                bool existed = _browser.ClearCache();
                LogService.Info(DisplayName + " 清除缓存：" + (existed ? "已删除" : "无缓存可删")
                    + "（" + _browser.ProfileDir + "）");
                Notify(existed ? DisplayName + " 缓存已清除" : DisplayName + " 没有可清除的缓存");
                return existed;
            }
            catch (Exception ex)
            {
                LogService.Error(ex, DisplayName + " 清除缓存失败");
                Notify(DisplayName + " 清除缓存失败：" + ex.Message);
                return false;
            }
        }

        public void CloseWindow()
        {
            _browser.Close();
        }

        public void Dispose()
        {
            var gate = _gate;
            if (gate != null)
            {
                try { gate.Dispose(); } catch { }
                _gate = null;
            }
            if (_readerCts != null)
            {
                try { _readerCts.Cancel(); } catch { }
                try { _readerCts.Dispose(); } catch { }
            }
            _jsHook = null;
        }

        private static string ReplacePort(string s, int port)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Replace("{Port}", port.ToString());
        }

        /// <summary>判断本机端口是否处于 LISTENING</summary>
        private static bool IsPortListening(int port)
        {
            if (port <= 0) return false;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd",
                    Arguments = "/c netstat -ano | findstr \"127.0.0.1:" + port + " \" | findstr LISTENING",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using (var proc = Process.Start(psi))
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit();
                    return !string.IsNullOrWhiteSpace(output);
                }
            }
            catch { return false; }
        }
    }
}
