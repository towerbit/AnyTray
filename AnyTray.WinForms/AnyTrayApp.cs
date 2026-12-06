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
    /// 托盘主体（单应用 / winsw 风格）：一个实例只调度配置中的一个 WebApp。
    /// 托盘图标取自配置 IconFile，菜单只针对当前服务，命名管道接收第二实例的开窗请求。
    /// </summary>
    public class AnyTrayApp : ApplicationContext
    {
        private TrayConfig _config;
        private AppRuntime _runtime;
        private NotifyIcon _notifyIcon;
        private FileSystemWatcher _configWatcher;
        private CancellationTokenSource _pipeCts;
        private NamedPipeServerStream _pipeServer;
        private readonly SynchronizationContext _uiContext;

        public AnyTrayApp(TrayConfig config)
        {
            _config = config;
            // 构造发生在 UI 线程，显式建立 WinForms 同步上下文，确保异步回调回到 UI 线程
            _uiContext = new WindowsFormsSynchronizationContext();

            BuildRuntime();
            InitializeTray();
            StartPipeServer();
            WatchConfig();

            if (_config.App.AutoStart)
                _runtime.StartService();
        }

        private void BuildRuntime()
        {
            _runtime = new AppRuntime(_config.App, _uiContext, _config.Settings.EdgeAppIdPrefix);
            _runtime.Balloon += OnBalloon;
        }

        private void InitializeTray()
        {
            _notifyIcon = new NotifyIcon
            {
                Icon = LoadIcon(),
                Text = DisplayName,
                BalloonTipTitle = DisplayName,
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip()
            };
            _notifyIcon.DoubleClick += (s, e) => _runtime.OpenWindow();
            _notifyIcon.ContextMenuStrip.Opening += Menu_Opening;
            RebuildMenu();
        }

        private string DisplayName
        {
            get { return string.IsNullOrEmpty(_config.App.Name) ? _config.App.Id : _config.App.Name; }
        }

        private static string _appTitle = GetAppTitle();

        private static string GetAppTitle()
        {
            object[] attrs = Assembly.GetExecutingAssembly()
                .GetCustomAttributes(typeof(AssemblyTitleAttribute), false);
            if (attrs.Length > 0) return ((AssemblyTitleAttribute)attrs[0]).Title;
            return "AnyTray";
        }

        private Icon LoadIcon()
        {
            string path = ConfigService.ResolveIconPath(_config.App.IconFile);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try { return new Icon(path); }
                catch (Exception ex) { Debug.Print("加载图标失败：" + ex.Message); }
            }
            try
            {
                return new Icon(Assembly.GetExecutingAssembly()
                    .GetManifestResourceStream("AnyTray.app.ico"));
            }
            catch { return SystemIcons.Application; }
        }

        private void OnBalloon(string message)
        {
            if (_notifyIcon == null) return;
            _notifyIcon.ShowBalloonTip(_config.Settings.BalloonTipMs, "", message, ToolTipIcon.Info);
        }

        private void RebuildMenu()
        {
            var menu = _notifyIcon.ContextMenuStrip;
            menu.Items.Clear();

            menu.Items.Add("打开窗口", null, (s, e) => _runtime.OpenWindow());
            menu.Items.Add(_runtime.IsServiceRunning ? "停止服务" : "启动服务", null, (s, e) =>
            {
                if (_runtime.IsServiceRunning) _runtime.StopService();
                else _runtime.StartService();
                RebuildMenu();
            });
            menu.Items.Add("重启服务", null, (s, e) => { _runtime.RestartService(); RebuildMenu(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("清除缓存", null, (s, e) => _runtime.ClearCache());
            menu.Items.Add("重新加载配置", null, (s, e) => ReloadConfig());
            menu.Items.Add("关于", null, (s, e) => ShowAbout());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => ExitApp());
        }

        private void Menu_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // 刷新状态标记与启动/停止文案
            var menu = sender as ContextMenuStrip;
            if (menu == null || menu.Items.Count < 2) return;
            bool running = _runtime.IsServiceRunning;
            _notifyIcon.Text = DisplayName + (running ? "（运行中）" : "（已停止）");
            menu.Items[0].Text = (running ? "● " : "○ ") + "打开窗口";
            menu.Items[1].Text = running ? "停止服务" : "启动服务";
        }

        private void ReloadConfig()
        {
            try
            {
                var cfg = ConfigService.Load(ConfigService.ConfigPath);
                _runtime.Dispose();
                _config = cfg;
                _notifyIcon.Icon = LoadIcon();
                BuildRuntime();
                RebuildMenu();
                OnBalloon("配置已重新加载");
            }
            catch (Exception ex)
            {
                OnBalloon("重新加载失败：" + ex.Message);
            }
        }

        private void WatchConfig()
        {
            if (!_config.Settings.WatchConfigFile) return;
            try
            {
                _configWatcher = new FileSystemWatcher(ConfigService.ConfigDir,
                    Path.GetFileName(ConfigService.ConfigPath));
                _configWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName;
                _configWatcher.Changed += (s, e) =>
                {
                    _uiContext.Post(delegate
                    {
                        OnBalloon("配置文件已变更，点托盘菜单『重新加载配置』生效");
                    }, null);
                };
                _configWatcher.EnableRaisingEvents = true;
            }
            catch { }
        }

        private void ShowAbout()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("AnyTray " + version);
            sb.AppendLine("通用 WebApp 托盘调度工具（单应用模式）");
            sb.AppendLine();
            sb.AppendLine("配置：" + ConfigService.ConfigPath);
            sb.AppendLine("应用：" + DisplayName + "（Id: " + _config.App.Id + "）");
            _notifyIcon.ShowBalloonTip(8000, "", sb.ToString().Trim(), ToolTipIcon.Info);
        }

        private void ExitApp()
        {
            _runtime.StopService();
            _runtime.CloseWindow();
            _runtime.Dispose();

            if (_pipeCts != null) { try { _pipeCts.Cancel(); } catch { } }
            if (_pipeServer != null) { try { _pipeServer.Dispose(); } catch { } }
            if (_configWatcher != null) { try { _configWatcher.Dispose(); } catch { } }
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
            string pipeName = ConfigService.GetPipeName(_config);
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
                        using (var reader = new StreamReader(server))
                            await reader.ReadToEndAsync().ConfigureAwait(false);

                        _uiContext.Post(delegate { _runtime.OpenWindow(); }, null);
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_pipeCts != null) { try { _pipeCts.Cancel(); } catch { } }
                if (_pipeServer != null) { try { _pipeServer.Dispose(); } catch { } }
                if (_configWatcher != null) { try { _configWatcher.Dispose(); } catch { } }
                if (_runtime != null) { try { _runtime.Dispose(); } catch { } }
                if (_notifyIcon != null) { try { _notifyIcon.Dispose(); } catch { } }
            }
            base.Dispose(disposing);
        }
    }
}
