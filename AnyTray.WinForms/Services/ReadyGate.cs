using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using AnyTray.Models;

namespace AnyTray.Services
{
    /// <summary>
    /// 服务就绪闸门：决定「什么时候可以打开界面」。
    ///
    /// 背景：起进程 → 立刻开窗是不行的。Kestrel 还没 listen 时浏览器只会拿到
    /// ERR_CONNECTION_REFUSED，而应用窗口（--app / Taskbar Tab）没有地址栏和刷新按钮，
    /// 用户只能看着错误页干瞪眼。所以必须先确认服务真的能接请求了，再开窗。
    ///
    /// 判定方式见 <see cref="ReadyConfig"/>。所有模式都有一个共同的前置判断：
    /// 进程在放行前退出（端口占用、依赖缺失、配置写错）就立刻按失败处理，
    /// 带上退出码和最后几行输出——比死等超时有价值得多。
    /// </summary>
    public sealed class ReadyGate : IDisposable
    {
        public enum GateMode { Console, Port, Http, Delay, None }

        /// <summary>就绪放行。参数为命中的依据，写日志/气泡用。</summary>
        public event Action<string> Ready;

        /// <summary>超时。参数为说明文本。</summary>
        public event Action<string> Timeout;

        /// <summary>放行前进程就退出了。参数为失败说明（含退出码与尾部输出）。</summary>
        public event Action<string> Died;

        private readonly ServiceConfig _svc;
        private readonly ReadyConfig _cfg;
        private readonly GateMode _mode;
        private readonly List<Regex> _regexes = new List<Regex>();

        private readonly object _lineLock = new object();
        private readonly Queue<string> _recent = new Queue<string>();
        private const int RecentLimit = 24;

        private Timer _timer;
        private Process _process;
        private DateTime _startedUtc;
        private DateTime _deadlineUtc;
        private int _timeoutMs;
        private int _finished;            // 1 = 已出结论（就绪/超时/失败），不再重复触发
        private volatile bool _consoleHit;
        private string _consoleHitLine = "";
        private string _urlHint = "";

        public GateMode Mode { get { return _mode; } }

        public ReadyGate(ServiceConfig svc)
        {
            _svc = svc ?? new ServiceConfig();
            _cfg = _svc.Ready ?? new ReadyConfig();
            _mode = ParseMode(_cfg.Mode);

            var patterns = new List<string>();
            if (_cfg.Regex != null)
            {
                foreach (var p in _cfg.Regex)
                    if (!string.IsNullOrWhiteSpace(p)) patterns.Add(p.Trim());
            }

            foreach (var pattern in patterns)
            {
                try
                {
                    _regexes.Add(new Regex(pattern, RegexOptions.IgnoreCase));
                }
                catch (Exception ex)
                {
                    LogService.Error(ex, "就绪标记正则无效，已忽略：" + pattern);
                }
            }
            // 没配标记时，Console 模式的语义退化为「拿到 URL 即就绪」（由 SignalUrlFound 触发）：
            // 控制台输出里出现地址，本身就说明服务已经把监听地址打出来了。

            LogService.Info("就绪判定：模式 " + _mode + "，上限 " + (_cfg.TimeoutMs > 0 ? _cfg.TimeoutMs : 30000) + "ms"
                + (_regexes.Count > 0 ? "，标记 " + _regexes.Count + " 条" : ""));
        }

        /// <summary>开始判定。None 模式立即放行，其余模式起一个轮询定时器。</summary>
        public void Start(Process process)
        {
            _process = process;
            _startedUtc = DateTime.UtcNow;
            int timeoutMs = _cfg.TimeoutMs > 0 ? _cfg.TimeoutMs : 30000;
            _timeoutMs = timeoutMs;
            _deadlineUtc = _startedUtc.AddMilliseconds(timeoutMs);

            if (_mode == GateMode.None)
            {
                Finish(true, "按配置视为启动即就绪（Ready.Mode=None）");
                return;
            }

            int interval = _cfg.PollIntervalMs > 0 ? _cfg.PollIntervalMs : 250;
            if (interval < 100) interval = 100;
            _timer = new Timer(Tick, null, interval, interval);
        }

        /// <summary>
        /// 喂一行服务输出（stdout 与 stderr 都要喂）。既用于匹配就绪标记，
        /// 也用于失败时把尾部输出带给用户——很多启动失败的唯一线索就在这里。
        /// </summary>
        public void FeedConsole(string line)
        {
            if (line == null) return;

            lock (_lineLock)
            {
                _recent.Enqueue(line);
                while (_recent.Count > RecentLimit) _recent.Dequeue();
            }

            if (_mode != GateMode.Console || _consoleHit || _regexes.Count == 0) return;

            foreach (var regex in _regexes)
            {
                Match m;
                try { m = regex.Match(line); }
                catch { continue; }
                if (!m.Success) continue;

                _consoleHitLine = line.Trim();
                _consoleHit = true;
                Finish(true, "命中控制台标记：" + Shorten(_consoleHitLine));
                return;
            }
        }

        /// <summary>
        /// 解析到服务地址时调用。Console 模式且没配标记时，URL 本身就是就绪信号；
        /// 配了标记则以标记为准（地址出来得早，服务未必真的能接请求）。
        /// </summary>
        public void SignalUrlFound(string url)
        {
            _urlHint = url ?? "";
            if (_mode != GateMode.Console || _consoleHit) return;
            if (_regexes.Count > 0) return;
            Finish(true, "解析到服务地址：" + Shorten(_urlHint));
        }

        private void Tick(object state)
        {
            if (Volatile.Read(ref _finished) == 1) return;

            // 1) 进程先退出了：立刻失败，别等到超时
            if (HasExited())
            {
                int? code = null;
                try { if (_process != null) code = _process.ExitCode; }
                catch { }
                Finish(false, "服务进程已退出"
                    + (code.HasValue ? "（退出码 " + code.Value + "）" : "")
                    + TailText());
                return;
            }

            // 2) 判定是否就绪
            string reason;
            if (IsReady(out reason))
            {
                Finish(true, reason);
                return;
            }

            // 3) 超时
            if (DateTime.UtcNow >= _deadlineUtc)
            {
                FinishTimeout("等待就绪超时（上限 " + _timeoutMs + "ms，模式 " + _mode + "）"
                    + TailText());
            }
        }

        private bool IsReady(out string reason)
        {
            reason = null;
            switch (_mode)
            {
                case GateMode.Console:
                    if (_consoleHit) { reason = "控制台标记命中：" + Shorten(_consoleHitLine); return true; }
                    return false;

                case GateMode.Delay:
                    int delay = _cfg.DelayMs > 0 ? _cfg.DelayMs : 3000;
                    if ((DateTime.UtcNow - _startedUtc).TotalMilliseconds >= delay)
                    {
                        reason = "延时 " + delay + "ms 已到";
                        return true;
                    }
                    return false;

                case GateMode.Port:
                    int port = _svc.Port;
                    if (port <= 0) return false;
                    if (!CanConnect("127.0.0.1", port, 300)) return false;
                    reason = "端口 " + port + " 已可连接";
                    return true;

                case GateMode.Http:
                    return TryHttpProbe(out reason);

                default:
                    return false;
            }
        }

        private bool TryHttpProbe(out string reason)
        {
            reason = null;
            string url = (_cfg.HttpUrl ?? "").Trim();
            if (url.Length == 0)
            {
                if (_svc.Port <= 0) return false;
                url = "http://127.0.0.1:" + _svc.Port + "/";
            }
            url = url.Replace("{Port}", _svc.Port.ToString());
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "http://" + url;
            }

            try
            {
#pragma warning disable SYSLIB0014 // net462 没有 HttpClient，继续用 HttpWebRequest
                var request = (HttpWebRequest)WebRequest.Create(url);
#pragma warning restore SYSLIB0014
                request.Method = "GET";
                request.Proxy = null;          // 本机探测别走系统代理
                request.KeepAlive = false;
                request.AllowAutoRedirect = false;
                request.Timeout = 1200;
                request.ReadWriteTimeout = 1200;
                request.UserAgent = "AnyTray-ReadyProbe";
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    int code = (int)response.StatusCode;
                    reason = "HTTP " + code + "（" + url + "）";
                    return true;
                }
            }
            catch (WebException ex)
            {
                // 4xx/5xx 也算「服务在回话」：HTTP 栈和路由都活着，界面可以开
                var resp = ex.Response as HttpWebResponse;
                if (resp != null)
                {
                    int code = (int)resp.StatusCode;
                    resp.Dispose();
                    reason = "HTTP " + code + "（" + url + "）";
                    return true;
                }
            }
            catch
            {
                // 连接被拒 / 超时 / DNS：还没起来
            }
            return false;
        }

        private static bool CanConnect(string host, int port, int timeoutMs)
        {
            if (port <= 0) return false;
            TcpClient client = null;
            try
            {
                client = new TcpClient();
                var ar = client.BeginConnect(host, port, null, null);
                bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs);
                if (!ok) return false;
                client.EndConnect(ar);
                return true;
            }
            catch { return false; }
            finally
            {
                if (client != null)
                {
                    try { client.Close(); } catch { }
                }
            }
        }

        private bool HasExited()
        {
            try { return _process == null || _process.HasExited; }
            catch { return true; }
        }

        private void Finish(bool ok, string reason)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1) return;
            StopTimer();

            if (ok)
            {
                LogService.Info("服务就绪：" + reason);
                var handler = Ready;
                if (handler != null) handler(reason);
            }
            else
            {
                LogService.Error("服务就绪判定失败：" + reason);
                var handler = Died;
                if (handler != null) handler(reason);
            }
        }

        private void FinishTimeout(string reason)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1) return;
            StopTimer();
            LogService.Warn(reason);
            var handler = Timeout;
            if (handler != null) handler(reason);
        }

        private void StopTimer()
        {
            var timer = Interlocked.Exchange(ref _timer, null);
            if (timer == null) return;
            try { timer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite); } catch { }
            try { timer.Dispose(); } catch { }
        }

        private string TailText()
        {
            lock (_lineLock)
            {
                if (_recent.Count == 0) return "。";
                var lines = new List<string>(_recent);
                int take = Math.Min(8, lines.Count);
                var sb = new System.Text.StringBuilder();
                sb.Append("，最后输出：");
                for (int i = lines.Count - take; i < lines.Count; i++)
                {
                    sb.Append(Environment.NewLine).Append("  ").Append(lines[i]);
                }
                return sb.ToString();
            }
        }

        private static string Shorten(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            return s.Length <= 120 ? s : s.Substring(0, 117) + "...";
        }

        private static GateMode ParseMode(string mode)
        {
            switch ((mode ?? "").Trim().ToLowerInvariant())
            {
                case "port": return GateMode.Port;
                case "http": return GateMode.Http;
                case "delay": return GateMode.Delay;
                case "none": return GateMode.None;
                case "console":
                default: return GateMode.Console;
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _finished, 1);
            StopTimer();
        }
    }
}
