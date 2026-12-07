using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 系统默认浏览器。Mufiy 版的界面只有两条路：内嵌 WebView，或交给系统默认浏览器。
    /// 这里不做浏览器探测、不拼 --app / --kiosk 参数 —— Linux 各发行版的安装路径、
    /// sandbox 与 profile 规则差别太大，交给 xdg-open（macOS 用 open）最省事：
    /// 用户装了什么、认哪个默认浏览器就用哪个。
    /// </summary>
    public static class DefaultBrowser
    {
        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        /// <summary>用系统默认浏览器打开 URL，成功返回 true</summary>
        public static bool Open(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;

            try
            {
                if (IsWindows)
                {
                    // UseShellExecute 直接交给 Shell 处理 http(s) 协议关联
                    Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                }
                else
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = IsMac ? "open" : "xdg-open",
                        Arguments = $"\"{url}\"",
                        UseShellExecute = false
                    });
                }
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn("打开默认浏览器失败：" + ex.Message);
                return false;
            }
        }
    }
}
