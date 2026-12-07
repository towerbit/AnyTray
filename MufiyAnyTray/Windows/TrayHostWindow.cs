using System.Drawing;
using Mufiy;
using MufiyAnyTray.Services;

namespace MufiyAnyTray.Windows
{
    /// <summary>
    /// 托盘宿主窗口：Mufiy 的 Run() 需要一个主窗体，而托盘工具本身不需要界面，
    /// 所以用它做「隐形主窗口」——挪到屏幕外、显示后立刻隐藏，只负责承载托盘与运行时。
    /// </summary>
    public sealed class TrayHostWindow : Window
    {
        private TrayApp? _tray;
        private bool _started;

        public TrayHostWindow()
        {
            Text = "MufiyAnyTray";
            Size = new Size(1, 1);
            MinimumSize = new Size(1, 1);
            StartPosition = WindowStartPosition.Manual;
            Location = new Point(-32000, -32000);
            ShowShadow = false;
            ShowIcon = false;
            WindowBorderStyle = Mufiy.WindowBorderStyle.None;
        }

        protected override void OnShowon(EventArgs e)
        {
            base.OnShowon(e);

            if (!string.IsNullOrEmpty(Program.StartupError))
            {
                // 配置读不到：弹一次错误框后退出（对应 AnyTray 的 MessageBox 行为）
                MessageBox.Show(Program.StartupError, "MufiyAnyTray 配置错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                MufiyApp.Exit();
                return;
            }

            if (_started) return;
            _started = true;

            Visible = false;
            _tray = new TrayApp(Program.Config!, this);
            _tray.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            _tray?.Dispose();
            _tray = null;
        }
    }
}
