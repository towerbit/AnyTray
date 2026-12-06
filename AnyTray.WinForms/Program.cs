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

            // 参数0：配置文件路径（留空则用 exe 同目录的 appsettings.json）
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

            string mutexName = ConfigService.GetMutexName(cfg);
            string pipeName = ConfigService.GetPipeName(cfg);

            // 同一配置（同一 App.Id）的第二实例：通知已运行实例开窗后退出
            if (!AcquireSingleInstance(mutexName))
            {
                SendOpenRequest(pipeName);
                return;
            }

            Application.Run(new AnyTrayApp(cfg));
        }

        private static bool AcquireSingleInstance(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "AnyTray_SingleInstance";
            bool createdNew;
            try
            {
                _mutex = new Mutex(true, "Global\\" + name, out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                // Global\ 在某些环境可能无权限，回退到 Local\
                _mutex = new Mutex(true, "Local\\" + name, out createdNew);
            }
            return createdNew;
        }

        private static void SendOpenRequest(string pipeName)
        {
            if (string.IsNullOrWhiteSpace(pipeName)) pipeName = "AnyTray_OpenWindow_Pipe";
            try
            {
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out))
                {
                    client.Connect(3000);
                    using (var writer = new StreamWriter(client) { AutoFlush = true })
                    {
                        writer.Write("OPEN");
                    }
                }
            }
            catch { }
        }
    }
}
