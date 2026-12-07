using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Mufiy;
using MufiyAnyTray.Services;

namespace MufiyAnyTray.Windows
{
    /// <summary>
    /// 状态 / 关于窗口：托盘菜单打开，展示服务状态、地址、配置与日志位置，
    /// 并提供打开界面、启动/停止服务、打开日志目录等入口。关闭时只隐藏，程序仍在托盘运行。
    /// </summary>
    public sealed class StatusWindow : Window
    {
        private readonly Label _stateValue;
        private readonly Label _urlValue;
        private readonly Label _configValue;
        private readonly Label _logValue;
        private readonly Label _messageValue;

        public event Action? OpenRequested;
        public event Action? StartRequested;
        public event Action? StopRequested;

        public StatusWindow(string title)
        {
            Text = title + " - 状态";
            ClientSize = new Size(620, 400);
            StartPosition = WindowStartPosition.CenterScreen;
            MinimumSize = new Size(520, 340);
            BackgroundColor = Color.FromArgb(247, 248, 250);
            ShowShadow = true;

            int y = 24;
            AddRow("服务状态", out _stateValue, ref y);
            AddRow("界面地址", out _urlValue, ref y);
            AddRow("配置文件", out _configValue, ref y);
            AddRow("日志文件", out _logValue, ref y);
            AddRow("最近提示", out _messageValue, ref y);

            var openButton = new Button
            {
                Text = "打开界面",
                Location = new Point(24, 330),
                Size = new Size(120, 40),
                ButtonType = ButtonType.Accent,
                CornerRadius = new CornerRadius(8)
            };
            openButton.Click += (s, e) => OpenRequested?.Invoke();

            var startButton = new Button
            {
                Text = "启动服务",
                Location = new Point(156, 330),
                Size = new Size(110, 40),
                CornerRadius = new CornerRadius(8)
            };
            startButton.Click += (s, e) => StartRequested?.Invoke();

            var stopButton = new Button
            {
                Text = "停止服务",
                Location = new Point(278, 330),
                Size = new Size(110, 40),
                CornerRadius = new CornerRadius(8)
            };
            stopButton.Click += (s, e) => StopRequested?.Invoke();

            var logButton = new Button
            {
                Text = "打开日志目录",
                Location = new Point(400, 330),
                Size = new Size(130, 40),
                CornerRadius = new CornerRadius(8)
            };
            logButton.Click += (s, e) => OpenFolder(Path.GetDirectoryName(_logValue.Tag as string ?? ""));

            var closeButton = new Button
            {
                Text = "关闭",
                Location = new Point(542, 330),
                Size = new Size(60, 40),
                CornerRadius = new CornerRadius(8)
            };
            closeButton.Click += (s, e) => Hide();

            Controls.Add(openButton);
            Controls.Add(startButton);
            Controls.Add(stopButton);
            Controls.Add(logButton);
            Controls.Add(closeButton);
        }

        private void AddRow(string caption, out Label value, ref int y)
        {
            var cap = new Label
            {
                Text = caption,
                Location = new Point(24, y + 4),
                Size = new Size(96, 24),
                TextColor = Color.FromArgb(110, 118, 132)
            };

            value = new Label
            {
                Text = "-",
                Location = new Point(128, y),
                Size = new Size(468, 46),
                AutoWrap = true
            };

            Controls.Add(cap);
            Controls.Add(value);
            y += 56;
        }

        /// <summary>刷新显示内容（由托盘层在 UI 线程调用）</summary>
        public void Update(string state, string url, string configPath, string logFile, string message)
        {
            _stateValue.Text = state;
            _stateValue.TextColor = state.Contains("运行中")
                ? Color.FromArgb(22, 140, 92)
                : Color.FromArgb(180, 80, 60);
            _urlValue.Text = url;
            _configValue.Text = configPath;
            _logValue.Text = string.IsNullOrEmpty(logFile) ? "（未启用日志）" : logFile;
            _logValue.Tag = logFile;
            _messageValue.Text = string.IsNullOrEmpty(message) ? "-" : message;
        }

        private static void OpenFolder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                LogService.Warn("日志目录不存在，无法打开：" + path);
                return;
            }

            try
            {
                var psi = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    psi.FileName = "explorer.exe";
                    psi.Arguments = $"\"{path}\"";
                    psi.UseShellExecute = true;
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    psi.FileName = "open";
                    psi.Arguments = $"\"{path}\"";
                }
                else
                {
                    psi.FileName = "xdg-open";
                    psi.Arguments = $"\"{path}\"";
                }
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                LogService.Warn("打开日志目录失败：" + ex.Message);
            }
        }
    }
}
