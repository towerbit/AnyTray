using System.Drawing;
using Mufiy;
using MufiyAnyTray.Services;

namespace MufiyAnyTray.Windows
{
    /// <summary>
    /// 内嵌界面窗口：用 Mufiy 的 WebView 承载 WebApp。
    /// Windows 走 WebView2、macOS 走 WKWebView、Linux 走 WebKitGTK（需要 NativeWebView 内核包）。
    /// </summary>
    public sealed class EmbeddedWebWindow : Window
    {
        private readonly Mufiy.Controls.WebView _web;
        private string _pendingUrl = "";
        private string _lastNavigated = "";

        public EmbeddedWebWindow(string title)
        {
            Text = title;
            ClientSize = new Size(1200, 800);
            MinimumSize = new Size(640, 480);
            StartPosition = WindowStartPosition.CenterScreen;
            BackgroundColor = Color.FromArgb(255, 255, 255);

            _web = new Mufiy.Controls.WebView { Dock = DockStyle.Fill };
            _web.NewWindowRequested += (s, e) =>
            {
                // 站内新窗口请求：在同一视图内跳转，避免弹出无控件的系统窗口
                e.Handled = true;
                try { _web.Navigate(e.Url); }
                catch (Exception ex) { LogService.Warn("WebView 跳转失败：" + ex.Message); }
            };
            _web.NavigationCompleted += (s, e) =>
            {
                LogService.Info($"WebView 导航完成：{_web.Url}（{_web.DocumentTitle}）");
            };
            _web.LoadingStateChanged += (s, e) =>
            {
                if (!_web.IsLoading) LogService.Debug("WebView 加载结束");
            };

            Controls.Add(_web);
        }

        /// <summary>导航到指定地址（窗口未显示时延后到 Showon 再导航）</summary>
        public void Navigate(string url, string title)
        {
            Text = title;
            _pendingUrl = url;
            if (Visible) NavigateCore();
        }

        protected override void OnShowon(EventArgs e)
        {
            base.OnShowon(e);
            NavigateCore();
        }

        private void NavigateCore()
        {
            if (string.IsNullOrWhiteSpace(_pendingUrl)) return;
            if (string.Equals(_pendingUrl, _lastNavigated, StringComparison.Ordinal)) return;
            _lastNavigated = _pendingUrl;
            try
            {
                _web.Navigate(_pendingUrl);
                LogService.Info("WebView 导航：" + _pendingUrl);
            }
            catch (Exception ex)
            {
                LogService.Warn("WebView 导航失败：" + ex.Message);
                _lastNavigated = "";
            }
        }
    }
}
