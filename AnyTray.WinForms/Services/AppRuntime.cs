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
        private LuaUrlHook _luaHook;   // 内嵌 Lua 的 URL 解析 Hook

        public event Action<string> Balloon; // message

        public AppRuntime(AppConfig config, SynchronizationContext uiContext, string edgeAppIdPrefix)
        {
            Config = config;
            _uiContext = uiContext ?? new SynchronizationContext();
            _edgeAppIdPrefix = string.IsNullOrWhiteSpace(edgeAppIdPrefix) ? "anytray-" : edgeAppIdPrefix;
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

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = svc.FileName,
                    Arguments = args,
                    WorkingDirectory = string.IsNullOrWhiteSpace(svc.WorkingDirectory)
                        ? AppDomain.CurrentDomain.BaseDirectory
                        : svc.WorkingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = svc.CreateNoWindow,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                process.Start();
                AppUrl = "";

                if (svc.UrlSource.Equals("Fixed", StringComparison.OrdinalIgnoreCase))
                {
                    AppUrl = ReplacePort(svc.UrlFixed, svc.Port);
                    Notify(DisplayName + " 服务已启动");
                    _uiContext.Post(delegate { OpenWindow(); }, null);
                }
                else if (svc.UrlSource.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    Notify(DisplayName + " 服务已启动");
                }
                else if (svc.UrlSource.Equals("Hook", StringComparison.OrdinalIgnoreCase))
                {
                    // Hook：用内嵌 Lua 引擎解析控制台输出
                    _readerCts = new CancellationTokenSource();
                    try
                    {
                        _luaHook = new LuaUrlHook(svc.UrlHook, svc.Port, AppId, DisplayName);
                    }
                    catch (Exception ex)
                    {
                        Notify(DisplayName + " URL 解析脚本加载失败：" + ex.Message);
                        return false;
                    }
                    var token = _readerCts.Token;
                    Task.Factory.StartNew(() =>
                    {
                        WatchConsole(process, token);
                    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Notify(DisplayName + " 服务正在启动，等待脚本解析 URL...");
                }
                else
                {
                    // Console：后台读取 stdout，匹配 URL 后回到 UI 线程打开窗口
                    _readerCts = new CancellationTokenSource();
                    var token = _readerCts.Token;
                    Task.Factory.StartNew(() =>
                    {
                        WatchConsole(process, token);
                    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Notify(DisplayName + " 服务正在启动，请稍候...");
                }

                // stderr 必须排空，否则缓冲区满会阻塞子进程（所有模式通用）
                var errToken = _readerCts.Token;
                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        string err;
                        while (!errToken.IsCancellationRequested && !process.HasExited)
                        {
                            err = process.StandardError.ReadLine();
                            if (err == null) break;
                            Debug.Print(DisplayName + "[err]: " + err);
                        }
                    }
                    catch { }
                }, errToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return true;
            }
            catch (Exception ex)
            {
                Notify(DisplayName + " 服务启动失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 统一读取服务 stdout：Console 模式用正则匹配，Hook 模式交给内嵌 Lua 引擎解析。
        /// </summary>
        private void WatchConsole(Process process, CancellationToken token)
        {
            var svc = Config.Service;
            bool hookMode = svc.UrlSource.Equals("Hook", StringComparison.OrdinalIgnoreCase);
            Regex regex = null;

            if (!hookMode)
            {
                string pattern = string.IsNullOrWhiteSpace(svc.UrlRegex) ? @"http://127\.0\.0\.1:[^\s]+" : svc.UrlRegex;
                try { regex = new Regex(pattern, RegexOptions.IgnoreCase); }
                catch (Exception ex) { Notify(DisplayName + " URL 正则无效：" + ex.Message); return; }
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
                            Notify(DisplayName + " 脚本在 " + timeout + "ms 内未返回 URL");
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
                    Debug.Print(DisplayName + ": " + line);

                    string url;
                    if (hookMode)
                    {
                        url = _luaHook != null ? _luaHook.Parse(line) : null;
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
            catch { }
        }

        private void OnUrlFound(string url)
        {
            AppUrl = url;
            _uiContext.Post(delegate
            {
                Notify(DisplayName + " 服务已就绪");
                OpenWindow();
            }, null);
        }

        /// <summary>通过端口查找并终止监听进程（node 等），兼容 cmd /c 启动方式</summary>
        public bool StopService()
        {
            int port = Config.Service.Port;
            if (port <= 0)
            {
                Notify(DisplayName + " 未配置端口，无法按端口停止服务");
                return false;
            }

            bool killed = false;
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
                                killed = true;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            if (_readerCts != null)
            {
                try { _readerCts.Cancel(); } catch { }
            }
            _luaHook = null;

            Notify(killed
                ? DisplayName + " 服务已停止"
                : DisplayName + " 未发现运行中的服务（端口 " + port + "）");
            return killed;
        }

        public void RestartService()
        {
            StopService();
            StartService();
        }

        /// <summary>打开前台界面</summary>
        public void OpenWindow()
        {
            string url = GetOpenUrl();
            if (string.IsNullOrWhiteSpace(url))
            {
                Notify(DisplayName + " 尚无可用 URL，服务可能仍在启动");
                return;
            }

            var browser = Config.Browser;
            string mode = (browser.Mode ?? "EdgePwa").Trim();

            if (mode.Equals("None", StringComparison.OrdinalIgnoreCase))
            {
                Notify(DisplayName + " 配置为不打开界面");
                return;
            }
            if (mode.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                try { Process.Start(url); }
                catch (Exception ex) { Notify(DisplayName + " 打开浏览器失败：" + ex.Message); }
                return;
            }

            bool ok = BrowserService.Open(url, AppId, browser.ExtraArgs);
            if (!ok) Notify(DisplayName + " 打开界面失败");
        }

        private string GetOpenUrl()
        {
            string fixedUrl = Config.Browser.StartUrl;
            if (!string.IsNullOrWhiteSpace(fixedUrl)) return ReplacePort(fixedUrl, Config.Service.Port);
            return AppUrl;
        }

        public bool ClearCache()
        {
            try
            {
                bool existed = BrowserService.ClearCache(AppId);
                Notify(existed ? DisplayName + " 缓存已清除" : DisplayName + " 没有可清除的缓存");
                return existed;
            }
            catch (Exception ex)
            {
                Notify(DisplayName + " 清除缓存失败：" + ex.Message);
                return false;
            }
        }

        public void CloseWindow()
        {
            BrowserService.Close(AppId);
        }

        public void Dispose()
        {
            if (_readerCts != null)
            {
                try { _readerCts.Cancel(); } catch { }
                try { _readerCts.Dispose(); } catch { }
            }
            _luaHook = null;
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
