using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AnyTray.Services
{
    /// <summary>
    /// WinForms 的 NotifyIcon.ShowBalloonTip 只支持四种系统图标，气泡里放不了自定义 ico。
    /// 这里直接调用 Shell_NotifyIcon(NIM_MODIFY)，用 hBalloonIcon 指定配置里的图标。
    /// 窗口句柄从 NotifyIcon 内部反射取得（uID 固定为 0），失败时调用方回退到系统图标。
    /// </summary>
    public static class BalloonTipService
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public uint uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA pnid);

        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIF_INFO = 0x00000010;
        private const uint NIIF_USER = 0x00000004;

        /// <summary>
        /// 用自定义图标显示气泡。成功返回 true；反射/API 失败返回 false，由调用方决定是否回退。
        /// 注意：Vista 之后系统忽略 uTimeout，气泡实际显示时长由系统决定。
        /// </summary>
        public static bool Show(NotifyIcon notifyIcon, IntPtr iconHandle,
            string title, string text, int timeoutMs)
        {
            IntPtr hwnd = GetNotifyWindowHandle(notifyIcon);
            if (hwnd == IntPtr.Zero || iconHandle == IntPtr.Zero) return false;

            var data = new NOTIFYICONDATA();
            data.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
            data.hWnd = hwnd;
            data.uID = 0;
            data.uFlags = NIF_INFO;
            data.szInfoTitle = title ?? "";
            data.szInfo = text ?? "";
            data.uTimeoutOrVersion = (uint)Math.Max(1000, timeoutMs);
            data.dwInfoFlags = NIIF_USER;   // 配合 hBalloonIcon
            data.hBalloonIcon = iconHandle;

            try
            {
                return Shell_NotifyIcon(NIM_MODIFY, ref data);
            }
            catch (Exception ex)
            {
                Debug.Print("自定义气泡提示失败：" + ex.Message);
                return false;
            }
        }

        private static IntPtr GetNotifyWindowHandle(NotifyIcon notifyIcon)
        {
            Type t = typeof(NotifyIcon);
            // 不同版本 WinForms 内部字段名不同
            string[] candidates = new string[] { "window", "_window" };
            foreach (string name in candidates)
            {
                FieldInfo field = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                if (field == null) continue;
                object value = field.GetValue(notifyIcon);
                NativeWindow nw = value as NativeWindow;
                if (nw != null && nw.Handle != IntPtr.Zero) return nw.Handle;
            }
            return IntPtr.Zero;
        }
    }
}
