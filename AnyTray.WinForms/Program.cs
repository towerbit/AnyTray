using System;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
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
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainException;

            // 参数0：配置文件路径（带参数时保持原行为，含不存在时生成默认模板）
            // 不带参数时：找 exe 同目录、与 exe 同名的 json（anytray.exe -> anytray.json，
            // 改名为 abc.exe -> abc.json），找不到直接报错退出，不生成模板。
            bool hasExplicitConfig = args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]);
            string configPath = hasExplicitConfig ? args[0] : ConfigService.GetExeConfigPath();
            TrayConfig cfg;
            try
            {
                cfg = ConfigService.Load(configPath, createDefaultIfMissing: hasExplicitConfig);
            }
            catch (Exception ex)
            {
                // 配置都读不到时也要留痕：按默认日志设置写到 exe 目录 logs 下
                LogService.InitFallback(
                    Path.GetFileNameWithoutExtension(Application.ExecutablePath),
                    AppDomain.CurrentDomain.BaseDirectory);
                LogService.Error(ex, "加载配置失败：" + configPath);
                MessageBox.Show(ex.Message, "AnyTray 配置错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                LogService.Shutdown();
                return;
            }

            LogService.Init(cfg);
            LogService.Info("AnyTray 启动，版本 " + GetVersion() + "，配置：" + ConfigService.ConfigPath);
            if (hasExplicitConfig)
                LogService.Debug("命令行指定配置：" + configPath);

            string mutexName = ConfigService.GetMutexName(cfg);
            string pipeName = ConfigService.GetPipeName(cfg);

            // 同一配置（同一 App.Id）的第二实例：通知已运行实例开窗后退出
            if (!AcquireSingleInstance(mutexName))
            {
                LogService.Info("已有实例在运行（互斥体 " + mutexName + "），转发开窗请求后退出");
                SendOpenRequest(pipeName);
                LogService.Shutdown();
                return;
            }

            try
            {
                Application.Run(new AnyTrayApp(cfg));
            }
            catch (Exception ex)
            {
                LogService.Error(ex, "主循环异常退出");
                MessageBox.Show(ex.Message, "AnyTray 运行错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                LogService.Info("AnyTray 退出");
                LogService.Shutdown();
            }
        }

        private static string GetVersion()
        {
            try { return Assembly.GetExecutingAssembly().GetName().Version.ToString(); }
            catch { return "unknown"; }
        }

        private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            LogService.Error(e.Exception, "未处理的界面线程异常");
        }

        private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
        {
            LogService.Error(e.ExceptionObject as Exception, "未处理的应用程序域异常");
            LogService.Shutdown();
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
            catch (Exception ex)
            {
                LogService.Warn("通知已运行实例开窗失败：" + ex.Message);
            }
        }
    }
}
