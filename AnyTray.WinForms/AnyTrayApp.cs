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
        private Icon _trayIcon;   // 保持引用：气泡要用它的句柄，避免被 GC 回收
        private FileSystemWatcher _configWatcher;
        private CancellationTokenSource _pipeCts;
        private NamedPipeServerStream _pipeServer;
        private readonly SynchronizationContext _uiContext;

        public AnyTrayApp(TrayConfig config)
        {
            _config = config;
            // 构造发生在 UI 线程，显式建立 WinForms 同步上下文，确保异步回调回到 UI 线程
            _uiContext = new WindowsFormsSynchronizationContext();

            LogService.Info("初始化托盘：" + DisplayName + "（Id " + _config.App.Id + "，自动启动 "
                + (_config.App.AutoStart ? "是" : "否") + "）");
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
            _trayIcon = LoadIcon();
            _notifyIcon = new NotifyIcon
            {
                Icon = _trayIcon,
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
            // 图标取自配置的 IconFile，png / ico 都行：png 会现场转成 ICO（Windows 只认图标资源）
            string path = ConfigService.ResolveIconPath(_config.App.IconFile);
            if (string.IsNullOrWhiteSpace(path))
                return FallbackIcon();

            if (!File.Exists(path))
            {
                LogService.Warn("配置图标不存在，改用 exe 自带图标：" + path);
                return FallbackIcon();
            }

            try
            {
                Icon icon = IconFactory.Load(path);
                LogService.Info("托盘图标：" + path + "（" + icon.Width + "x" + icon.Height + "）");
                return icon;
            }
            catch (Exception ex)
            {
                LogService.Warn("加载配置图标失败：" + path + "：" + ex.Message);
                return FallbackIcon();
            }
        }

        /// <summary>配置没给图标或加载失败时：先用 exe 内嵌图标，再退到系统默认。</summary>
        private static Icon FallbackIcon()
        {
            try
            {
                Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exeIcon != null) return exeIcon;
            }
            catch (Exception ex)
            {
                LogService.Debug("读取 exe 图标失败：" + ex.Message);
            }
            return SystemIcons.Application;
        }

        private void OnBalloon(string message)
        {
            LogService.Info("提示：" + message);
            if (_notifyIcon == null) return;
            int ms = _config.Settings.BalloonTipMs;

            // 优先用配置图标作为气泡图标；失败则回退到系统 Info 图标
            if (_trayIcon != null &&
                BalloonTipService.Show(_notifyIcon, _trayIcon.Handle, "", message, ms))
                return;

            _notifyIcon.ShowBalloonTip(ms, "", message, ToolTipIcon.Info);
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
            LogService.Info("重新加载配置：" + ConfigService.ConfigPath);
            try
            {
                var cfg = ConfigService.Load(ConfigService.ConfigPath);
                _runtime.Dispose();
                _config = cfg;
                _trayIcon = LoadIcon();
                _notifyIcon.Icon = _trayIcon;
                BuildRuntime();
                RebuildMenu();
                OnBalloon("配置已重新加载");
            }
            catch (Exception ex)
            {
                LogService.Error(ex, "重新加载配置失败");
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
                    LogService.Info("检测到配置文件变更：" + ConfigService.ConfigPath);
                    _uiContext.Post(delegate
                    {
                        OnBalloon("配置文件已变更，点托盘菜单『重新加载配置』生效");
                    }, null);
                };
                _configWatcher.EnableRaisingEvents = true;
                LogService.Debug("已监听配置文件变更：" + ConfigService.ConfigPath);
            }
            catch (Exception ex)
            {
                LogService.Warn("监听配置文件失败：" + ex.Message);
            }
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
            if (!string.IsNullOrEmpty(LogService.LogDir))
                sb.AppendLine("日志：" + LogService.LogDir);
            LogService.Info("查看关于信息");
            _notifyIcon.ShowBalloonTip(8000, "", sb.ToString().Trim(), ToolTipIcon.Info);
        }

        private void ExitApp()
        {
            LogService.Info("从托盘菜单退出");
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
            LogService.Info("监听开窗管道：" + pipeName);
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

                        LogService.Info("收到第二个实例的开窗请求");
                        _uiContext.Post(delegate { _runtime.OpenWindow(); }, null);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    LogService.Debug("开窗管道异常，重试中：" + ex.Message);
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
                if (_trayIcon != null) { try { _trayIcon.Dispose(); } catch { } }
            }
            base.Dispose(disposing);
        }
    }
}
