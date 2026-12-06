using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AnyTray.Models;
using AnyTray.Services;

namespace AnyTray
{
    /// <summary>
    /// 托盘主体：根据配置动态生成菜单，调度各 AppRuntime。
    /// 支持命名管道接收第二实例的"打开窗口"请求（可指定 appId）。
    /// </summary>
    public class AnyTrayApp : ApplicationContext
    {
        private TrayConfig _config;
        private NotifyIcon _notifyIcon;
        private System.Collections.Generic.List<AppRuntime> _runtimes;
        private CancellationTokenSource _pipeCts;
        private NamedPipeServerStream _pipeServer;

        public AnyTrayApp(TrayConfig config)
        {
            _config = config;
            // 构造发生在 UI 线程，显式建立 WinForms 同步上下文，确保异步回调能回到 UI 线程
            _uiContext = new WindowsFormsSynchronizationContext();
            BuildRuntimes();
            InitializeTray();
            StartPipeServer();

            foreach (var rt in _runtimes)
            {
                if (rt.Config.Enabled && rt.Config.AutoStart)
                    rt.StartService();
            }
        }

        private void BuildRuntimes()
        {
            _runtimes = new System.Collections.Generic.List<AppRuntime>();
            foreach (var app in _config.Apps)
            {
                if (app == null || !app.Enabled) continue;
                var rt = new AppRuntime(app, _uiContext);
                rt.Balloon += OnBalloon;
                _runtimes.Add(rt);
            }
        }

        private void InitializeTray()
        {
            _notifyIcon = new NotifyIcon
            {
                Icon = LoadIcon(),
                BalloonTipTitle = _appTitle,
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip()
            };
            _notifyIcon.DoubleClick += (s, e) =>
            {
                var first = FirstRuntime();
                if (first != null) first.OpenWindow();
            };
            _notifyIcon.ContextMenuStrip.Opening += Menu_Opening;
            RebuildMenu();
        }

        private static string _appTitle = GetAppTitle();

        private static string GetAppTitle()
        {
            object[] attrs = Assembly.GetExecutingAssembly()
                .GetCustomAttributes(typeof(AssemblyTitleAttribute), false);
            if (attrs.Length > 0)
                return ((AssemblyTitleAttribute)attrs[0]).Title;
            return "AnyTray";
        }

        private Icon LoadIcon()
        {
            try
            {
                return new Icon(Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("AnyTray.app.ico"));
            }
            catch
            {
                return SystemIcons.Application;
            }
        }

        private void OnBalloon(string message)
        {
            if (_notifyIcon == null) return;
            _notifyIcon.ShowBalloonTip(_config.Settings.BalloonTipMs, "", message, ToolTipIcon.Info);
        }

        private AppRuntime FirstRuntime()
        {
            foreach (var rt in _runtimes)
                if (rt.Config.Enabled) return rt;
            return null;
        }

        private AppRuntime FindRuntime(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            foreach (var rt in _runtimes)
                if (string.Equals(rt.Config.Id, id, StringComparison.OrdinalIgnoreCase))
                    return rt;
            return null;
        }

        /// <summary>每次打开菜单前重建，以反映实时运行状态</summary>
        private void RebuildMenu()
        {
            var menu = _notifyIcon.ContextMenuStrip;
            menu.Items.Clear();

            // 各应用子菜单
            foreach (var rt in _runtimes)
            {
                string status = rt.IsServiceRunning ? "●" : "○";
                var item = new ToolStripMenuItem(status + " " + rt.DisplayName);
                item.DropDownItems.Add("打开窗口", null, (s, e) => rt.OpenWindow());
                item.DropDownItems.Add(rt.IsServiceRunning ? "停止服务" : "启动服务", null, (s, e) =>
                {
                    if (rt.IsServiceRunning) rt.StopService(); else rt.StartService();
                    RebuildMenu();
                });
                item.DropDownItems.Add("重启服务", null, (s, e) => { rt.RestartService(); RebuildMenu(); });
                item.DropDownItems.Add(new ToolStripSeparator());
                item.DropDownItems.Add("清除缓存", null, (s, e) => rt.ClearCache());
                menu.Items.Add(item);
            }

            if (_runtimes.Count > 0) menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add("打开默认窗口", null, (s, e) =>
            {
                var first = FirstRuntime();
                if (first != null) first.OpenWindow();
            });
            menu.Items.Add("全部启动", null, (s, e) =>
            {
                foreach (var rt in _runtimes) rt.StartService();
                RebuildMenu();
            });
            menu.Items.Add("全部停止", null, (s, e) =>
            {
                foreach (var rt in _runtimes) rt.StopService();
                RebuildMenu();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("重新加载配置", null, (s, e) => ReloadConfig());
            menu.Items.Add("关于", null, (s, e) => ShowAbout());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => ExitApp());
        }

        private void Menu_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // 刷新状态标记（○/●）与启动/停止文案
            var menu = sender as ContextMenuStrip;
            if (menu == null) return;
            int idx = 0;
            foreach (var rt in _runtimes)
            {
                if (idx >= menu.Items.Count) break;
                var item = menu.Items[idx] as ToolStripMenuItem;
                if (item == null) { idx++; continue; }
                bool running = rt.IsServiceRunning;
                item.Text = (running ? "● " : "○ ") + rt.DisplayName;
                if (item.DropDownItems.Count >= 2)
                {
                    var toggle = item.DropDownItems[1];
                    if (toggle != null) toggle.Text = running ? "停止服务" : "启动服务";
                }
                idx++;
            }
        }

        private void ReloadConfig()
        {
            try
            {
                var cfg = ConfigService.Load("");
                foreach (var rt in _runtimes) rt.Dispose();
                _config = cfg;
                BuildRuntimes();
                RebuildMenu();
                OnBalloon("配置已重新加载");
            }
            catch (Exception ex)
            {
                OnBalloon("重新加载失败：" + ex.Message);
            }
        }

        private void ShowAbout()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("AnyTray " + version);
            sb.AppendLine("通用 WebApp 托盘调度工具");
            sb.AppendLine();
            sb.AppendLine("配置文件：" + ConfigService.ConfigPath);
            sb.AppendLine("已加载应用：" + _runtimes.Count + " 个");
            _notifyIcon.ShowBalloonTip(8000, "", sb.ToString().Trim(), ToolTipIcon.Info);
        }

        private void ExitApp()
        {
            foreach (var rt in _runtimes)
            {
                rt.StopService();
                rt.CloseWindow();
                rt.Dispose();
            }
            if (_pipeCts != null)
            {
                try { _pipeCts.Cancel(); } catch { }
            }
            if (_pipeServer != null)
            {
                try { _pipeServer.Dispose(); } catch { }
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }
            ExitThread();
        }

        // ===== 命名管道：接收第二实例的打开请求 =====

        private void StartPipeServer()
        {
            string pipeName = _config.Settings.PipeName;
            if (string.IsNullOrWhiteSpace(pipeName)) pipeName = "AnyTray_OpenWindow_Pipe";
            _pipeCts = new CancellationTokenSource();
            var token = _pipeCts.Token;
            Task.Run(() => PipeLoop(pipeName, token), token);
        }

        private async Task PipeLoop(string pipeName, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(
                        pipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                    {
                        _pipeServer = server;
                        await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                        string message;
                        using (var reader = new StreamReader(server))
                            message = await reader.ReadToEndAsync().ConfigureAwait(false);

                        string appId = (message ?? "").Trim();
                        _uiContext.Post(delegate
                        {
                            var rt = string.IsNullOrEmpty(appId) ? FirstRuntime() : FindRuntime(appId);
                            if (rt != null) rt.OpenWindow();
                        }, null);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    if (token.IsCancellationRequested) break;
                    try { await Task.Delay(200).ConfigureAwait(false); } catch { }
                }
            }
        }

        private readonly SynchronizationContext _uiContext;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_pipeCts != null) { try { _pipeCts.Cancel(); } catch { } }
                if (_pipeServer != null) { try { _pipeServer.Dispose(); } catch { } }
                if (_notifyIcon != null) { try { _notifyIcon.Dispose(); } catch { } }
            }
            base.Dispose(disposing);
        }
    }
}
