using Mufiy;
using MufiyAnyTray.Models;
using MufiyAnyTray.Windows;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 托盘主体（单应用 / winsw 风格）：一个实例只调度配置中的一个 WebApp。
    /// 托盘图标与菜单用 Mufiy 的 NotifyIcon + TrayMenu；主窗口始终隐藏，程序常驻托盘。
    /// </summary>
    public sealed class TrayApp : IEmbeddedWindowHost, IDisposable
    {
        private TrayConfig _config;
        private readonly Window _host;
        private readonly NotifyIcon _tray = new();
        private Image? _icon;
        private AppRuntime _runtime;
        private Mufiy.Controls.Timer? _timer;
        private FileSystemWatcher? _watcher;
        private StatusWindow? _status;
        private EmbeddedWebWindow? _web;
        private bool _lastRunning;
        private bool _disposed;

        public TrayApp(TrayConfig config, Window host)
        {
            _config = config;
            _host = host;
            _runtime = BuildRuntime();
        }

        private string DisplayName => string.IsNullOrEmpty(_config.App.Name) ? _config.App.Id : _config.App.Name;

        // ===== UI 线程调度 =====

        /// <summary>把动作切到 UI 线程执行（Mufiy 窗口的 Invoke，等价于 WinForms 的 Control.Invoke）</summary>
        private void UI(Action action)
        {
            if (_disposed) return;
            try { _host.Invoke(action, Array.Empty<object>()); }
            catch (Exception ex) { LogService.Debug("UI 调度失败：" + ex.Message); }
        }

        private T UI<T>(Func<T> func, T fallback)
        {
            if (_disposed) return fallback;
            try
            {
                object? result = _host.Invoke(func, Array.Empty<object>());
                return result is T t ? t : fallback;
            }
            catch (Exception ex)
            {
                LogService.Debug("UI 调度失败：" + ex.Message);
                return fallback;
            }
        }

        // ===== 启动 / 退出 =====

        public void Start()
        {
            LogService.Info($"初始化托盘：{DisplayName}（Id {_config.App.Id}，自动启动 {(_config.App.AutoStart ? "是" : "否")}）");

            _icon = LoadIcon();
            _tray.Icon = _icon;
            _tray.Text = DisplayName;
            _tray.Visible = true;
            _tray.Show();
            _tray.Click += (s, e) => UI(() => _runtime.OpenWindow());

            RebuildMenu();

            _timer = new Mufiy.Controls.Timer { Interval = 2000 };
            _timer.Tick += (s, e) => RefreshStatus(force: false);
            _timer.Start();

            WatchConfig();
            RefreshStatus(force: true);

            // 第二实例的开窗请求（单实例控制通道）
            Program.OpenRequested = () => UI(() => _runtime.OpenWindow());

            if (_config.App.AutoStart)
                UI(() => _runtime.StartService());
        }

        private AppRuntime BuildRuntime()
        {
            var runtime = new AppRuntime(_config, UI)
            {
                WindowHost = this
            };
            runtime.Notify += OnNotify;
            runtime.ServiceStateChanged += () => RefreshStatus(force: true);
            return runtime;
        }

        private Image? LoadIcon()
        {
            // 统一以 png 为源资产；配置里写 .ico（给 Windows 快捷方式用）时自动换同名 png
            string path = ConfigService.ResolveTrayImagePath(_config.App.IconFile);
            if (string.IsNullOrWhiteSpace(path))
                path = Path.Combine(ConfigService.BaseDir, "assets", "icon.png");

            if (!File.Exists(path))
            {
                LogService.Warn("托盘图标不存在（Mufiy 托盘只支持 png）：" + path);
                return null;
            }

            try
            {
                var image = Image.FromFile(path);
                LogService.Info("托盘图标：" + path);
                return image;
            }
            catch (Exception ex)
            {
                LogService.Warn("加载托盘图标失败：" + path + "：" + ex.Message);
                return null;
            }
        }

        // ===== 菜单与状态 =====

        private void RebuildMenu()
        {
            bool running = _runtime.IsServiceRunning;
            _lastRunning = running;

            var menu = new TrayMenu();
            menu.AddButton("打开界面", (s, e) => UI(() => _runtime.OpenWindow()));
            menu.AddButton(running ? "停止服务" : "启动服务", (s, e) => UI(() =>
            {
                if (_runtime.IsServiceRunning) _runtime.StopService();
                else _runtime.StartService();
                RefreshStatus(force: true);
            }));
            menu.AddButton("重启服务", (s, e) => UI(() =>
            {
                _runtime.RestartService();
                RefreshStatus(force: true);
            }));
            menu.AddSeparator();
            menu.AddButton("清除缓存", (s, e) => UI(() => _runtime.ClearCache()));
            menu.AddButton("重新加载配置", (s, e) => UI(ReloadConfig));
            menu.AddButton("状态 / 关于", (s, e) => UI(ShowStatus));
            menu.AddSeparator();
            menu.AddButton("退出", (s, e) => UI(ExitApp));

            _tray.ContextMenuStrip = menu;
        }

        /// <summary>刷新托盘提示文本、菜单文案与状态窗</summary>
        private void RefreshStatus(bool force)
        {
            bool running = _runtime.IsServiceRunning;
            if (force || running != _lastRunning)
            {
                RebuildMenu();
            }

            string text = _runtime.StatusText;
            if (_tray.Text != text) _tray.Text = text;
            _status?.Update(
                _runtime.IsServiceRunning ? "运行中" : "已停止",
                string.IsNullOrEmpty(_runtime.AppUrl) ? "（尚未解析到地址）" : _runtime.AppUrl,
                ConfigService.ConfigPath,
                LogService.LogFile,
                _lastMessage);
        }

        private string _lastMessage = "";

        private void OnNotify(string message)
        {
            _lastMessage = message;
            LogService.Info("提示：" + message);
            RefreshStatus(force: true);
        }

        private void ShowStatus()
        {
            if (_status == null)
            {
                _status = new StatusWindow(DisplayName);
                _status.OpenRequested += () => UI(() => _runtime.OpenWindow());
                _status.StartRequested += () => UI(() => _runtime.StartService());
                _status.StopRequested += () => UI(() => _runtime.StopService());
            }

            RefreshStatus(force: true);
            _status.Show();
            _status.Focus();
        }

        // ===== 配置监听与重载 =====

        private void WatchConfig()
        {
            if (!_config.Settings.WatchConfigFile) return;
            try
            {
                _watcher = new FileSystemWatcher(ConfigService.ConfigDir, Path.GetFileName(ConfigService.ConfigPath));
                _watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName;
                _watcher.Changed += (s, e) =>
                {
                    LogService.Info("检测到配置文件变更：" + ConfigService.ConfigPath);
                    _lastMessage = "配置文件已变更，点托盘菜单『重新加载配置』生效";
                    UI(() => RefreshStatus(force: true));
                };
                _watcher.EnableRaisingEvents = true;
                LogService.Debug("已监听配置文件变更：" + ConfigService.ConfigPath);
            }
            catch (Exception ex)
            {
                LogService.Warn("监听配置文件失败：" + ex.Message);
            }
        }

        private void ReloadConfig()
        {
            LogService.Info("重新加载配置：" + ConfigService.ConfigPath);
            try
            {
                TrayConfig cfg = ConfigService.Load(ConfigService.ConfigPath);
                _runtime.Dispose();
                _config = cfg;

                _icon?.Dispose();
                _icon = LoadIcon();
                _tray.Icon = _icon;

                _runtime = BuildRuntime();
                _lastMessage = "配置已重新加载";
                RebuildMenu();
                RefreshStatus(force: true);
            }
            catch (Exception ex)
            {
                LogService.Error(ex, "重新加载配置失败");
                _lastMessage = "重新加载失败：" + ex.Message;
                RefreshStatus(force: true);
            }
        }

        // ===== 内嵌 WebView 窗口（IEmbeddedWindowHost） =====

        public bool OpenWindow(string url, string title)
        {
            return UI(() =>
            {
                try
                {
                    if (_web == null)
                    {
                        _web = new EmbeddedWebWindow(title);
                    }
                    _web.Navigate(url, title);
                    _web.Show();
                    _web.Focus();
                    return true;
                }
                catch (Exception ex)
                {
                    LogService.Warn("内嵌窗口打开失败：" + ex.Message);
                    _web = null;
                    return false;
                }
            }, false);
        }

        public void CloseWindow()
        {
            UI(() =>
            {
                try { _web?.Close(); } catch { }
                _web = null;
            });
        }

        // ===== 退出 =====

        private void ExitApp()
        {
            LogService.Info("从托盘菜单退出");
            try { _runtime.StopService(); } catch { }
            try { _runtime.CloseWindow(); } catch { }
            _runtime.Dispose();
            Dispose();
            MufiyApp.Exit();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _timer?.Stop(); } catch { }
            try { _watcher?.Dispose(); } catch { }
            try { _status?.Close(); } catch { }
            try { _web?.Close(); } catch { }
            try
            {
                _tray.Visible = false;
                _tray.Hide();
                _tray.Dispose();
            }
            catch { }
            try { _icon?.Dispose(); } catch { }
        }
    }
}
