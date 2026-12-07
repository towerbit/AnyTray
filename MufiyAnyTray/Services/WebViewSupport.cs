using System.Runtime.InteropServices;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 内嵌 WebView 的可用性探测。
    /// 内嵌窗口的代价不在程序包体积（WebView2 承载层只有 1MB 级，运行时由系统提供），
    /// 而在运行时依赖：Windows 需要 WebView2 Runtime、Linux 需要 WebKitGTK、macOS 用系统 WKWebView。
    /// 缺了内核，窗口要么起不来要么白屏，所以启动时先探测，不可用就直接回退到系统默认浏览器。
    /// </summary>
    public static class WebViewSupport
    {
        private static bool? _available;
        private static string _reason = "";

        /// <summary>本机能否用内嵌 WebView。结果缓存，首次探测后不再重复。</summary>
        public static bool IsAvailable
        {
            get
            {
                if (_available == null) _available = Probe();
                return _available.Value;
            }
        }

        /// <summary>不可用的原因（可用时为空），用于写日志与提示</summary>
        public static string Reason => _reason;

        private static bool Probe()
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return ProbeWindows();
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return true; // WKWebView 随系统提供
                return ProbeLinux();
            }
            catch (Exception ex)
            {
                _reason = ex.Message;
                return false;
            }
        }

        private static bool ProbeWindows()
        {
            try
            {
                // 与 WebView2 官方推荐一致：取已安装运行时的版本号，取不到就说明没装
                string version = Microsoft.Web.WebView2.Core.CoreWebView2Environment
                    .GetAvailableBrowserVersionString();
                if (!string.IsNullOrWhiteSpace(version)) return true;

                _reason = "WebView2 Runtime 未安装";
                return false;
            }
            catch (Exception ex)
            {
                _reason = "WebView2 Runtime 不可用：" + ex.Message;
                return false;
            }
        }

        private static bool ProbeLinux()
        {
            // WebKitGTK 4.1 是 Mufiy NativeWebView 在 Linux 上的后端
            foreach (string lib in new[] { "libwebkit2gtk-4.1.so.0", "libwebkit2gtk-4.0.so.37" })
            {
                if (NativeLibrary.TryLoad(lib, out IntPtr handle))
                {
                    NativeLibrary.Free(handle);
                    return true;
                }
            }
            _reason = "未找到 WebKitGTK（Debian/Ubuntu 需 libwebkit2gtk-4.1-0）";
            return false;
        }
    }
}
