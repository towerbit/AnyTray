using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Windows.Forms;
using AnyTray.Models;
using AnyTray.Services;

namespace AnyTray
{
    static class Program
    {
        // 静态持有，避免 GC 回收导致互斥体失效（DshTray 曾踩过的坑）
        private static Mutex _mutex;

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string configPath = (args != null && args.Length > 0) ? args[0] : "";
            TrayConfig cfg;
            try
            {
                cfg = ConfigService.Load(configPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "AnyTray 配置错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 第二个实例：把请求（可带 appId）通过管道发给已运行实例后退出
            string requestAppId = (args != null && args.Length > 1) ? args[1] : "";
            if (!AcquireSingleInstance(cfg.Settings.MutexName))
            {
                SendOpenRequest(cfg.Settings.PipeName, requestAppId);
                return;
            }

            Application.Run(new AnyTrayApp(cfg));
        }

        private static bool AcquireSingleInstance(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "AnyTray_SingleInstance";
            string fullName = "Global\\" + name;
            bool createdNew;
            try
            {
                _mutex = new Mutex(true, fullName, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                // Global\ 在某些环境可能无权限，回退到 Local\
                _mutex = new Mutex(true, "Local\\" + name, out createdNew);
            }
            return createdNew;
        }

        private static void SendOpenRequest(string pipeName, string appId)
        {
            if (string.IsNullOrWhiteSpace(pipeName)) pipeName = "AnyTray_OpenWindow_Pipe";
            try
            {
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out))
                {
                    client.Connect(3000);
                    using (var writer = new StreamWriter(client) { AutoFlush = true })
                    {
                        writer.Write(appId ?? "");
                    }
                }
            }
            catch { }
        }
    }
}
