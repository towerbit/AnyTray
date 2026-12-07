using System.Net;
using System.Net.Sockets;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 跨平台单实例：配置文件目录下的锁文件（独占打开，Windows 用共享模式、Unix 用 flock）
    /// + 本机回环 TCP 控制通道（替代 Windows 命名管道，三平台一致）。
    /// 第二个实例拿不到锁时，向已运行实例发 "OPEN" 后退出，已运行实例随即打开界面。
    /// </summary>
    public sealed class SingleInstance : IDisposable
    {
        private FileStream? _lockStream;
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private string _portFile = "";

        /// <summary>是否拿到了实例锁（true 表示本进程是主实例）</summary>
        public bool Acquired { get; private set; }

        /// <summary>控制通道端口（主实例才有值）</summary>
        public int Port { get; private set; }

        /// <summary>尝试成为主实例；成功时启动控制通道监听，收到开窗请求就回调 onControl</summary>
        public static SingleInstance Acquire(string instanceName, string configDir, Action onControl)
        {
            var inst = new SingleInstance();
            string safe = ConfigService.Sanitize(instanceName);
            string lockDir = configDir;
            if (string.IsNullOrWhiteSpace(lockDir) || !Directory.Exists(lockDir))
                lockDir = Path.Combine(Path.GetTempPath(), "MufiyAnyTray");

            LockResult result = inst.TryLock(lockDir, safe);
            if (result == LockResult.Error)
            {
                // 配置目录不可写（只读介质等）：退到临时目录再试，避免直接判定为「已在运行」
                string temp = Path.Combine(Path.GetTempPath(), "MufiyAnyTray");
                if (!string.Equals(Path.GetFullPath(temp), Path.GetFullPath(lockDir), StringComparison.Ordinal))
                    result = inst.TryLock(temp, safe);
            }

            if (result == LockResult.Busy) return inst;
            if (result == LockResult.Error)
            {
                // 锁完全不可用：放行（降级为无单实例保护），总比程序起不来好
                LogService.Warn("实例锁不可用，本次运行不做单实例限制");
                inst.Acquired = true;
                return inst;
            }

            try
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                inst._listener = listener;
                inst.Port = ((IPEndPoint)listener.LocalEndpoint).Port;

                inst._portFile = Path.Combine(
                    inst._lockDirUsed, safe + ".port");
                File.WriteAllText(inst._portFile, inst.Port.ToString());

                inst._cts = new CancellationTokenSource();
                CancellationToken token = inst._cts.Token;
                Task.Run(() => inst.ListenLoop(listener, token, onControl), token);
                LogService.Info($"实例锁已获得：{inst._lockPathUsed}，控制通道 127.0.0.1:{inst.Port}");
            }
            catch (Exception ex)
            {
                LogService.Warn("启动控制通道失败，单实例开窗通知不可用：" + ex.Message);
            }
            return inst;
        }

        private string _lockDirUsed = "";
        private string _lockPathUsed = "";

        private enum LockResult
        {
            /// <summary>拿到锁</summary>
            Acquired,
            /// <summary>锁被别的实例持有</summary>
            Busy,
            /// <summary>目录不可用等错误</summary>
            Error
        }

        private LockResult TryLock(string dir, string safe)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, safe + ".lock");
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                _lockStream = stream;
                _lockDirUsed = dir;
                _lockPathUsed = path;
                Acquired = true;
                return LockResult.Acquired;
            }
            catch (IOException)
            {
                // 文件被占用 = 已有实例在运行（Unix 下由 flock 抛出）
                Acquired = false;
                return LockResult.Busy;
            }
            catch (UnauthorizedAccessException)
            {
                return LockResult.Error;
            }
            catch (Exception ex)
            {
                LogService.Warn("创建实例锁失败：" + ex.Message);
                return LockResult.Error;
            }
        }

        private async Task ListenLoop(TcpListener listener, CancellationToken token, Action onControl)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    using NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream);
                    string text = await reader.ReadLineAsync(token).ConfigureAwait(false) ?? "";
                    if (text.Contains("OPEN", StringComparison.OrdinalIgnoreCase))
                    {
                        LogService.Info("收到第二个实例的开窗请求");
                        try { onControl(); } catch (Exception ex) { LogService.Warn("处理开窗请求失败：" + ex.Message); }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    LogService.Debug("控制通道异常，继续监听：" + ex.Message);
                }
            }
        }

        /// <summary>第二个实例：把开窗请求发给已运行实例</summary>
        public static bool NotifyRunning(string instanceName, string configDir)
        {
            string safe = ConfigService.Sanitize(instanceName);
            string[] dirs =
            {
                configDir,
                Path.Combine(Path.GetTempPath(), "MufiyAnyTray")
            };

            foreach (string dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string portFile = Path.Combine(dir, safe + ".port");
                if (!File.Exists(portFile)) continue;

                // 主实例刚拿到锁时端口文件可能还没写完，短暂重试
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    if (!int.TryParse(File.ReadAllText(portFile).Trim(), out int port) || port <= 0)
                    {
                        Thread.Sleep(100);
                        continue;
                    }
                    try
                    {
                        using var client = new TcpClient();
                        if (!client.ConnectAsync(IPAddress.Loopback, port).Wait(1000)) continue;
                        using NetworkStream stream = client.GetStream();
                        using var writer = new StreamWriter(stream) { AutoFlush = true };
                        writer.WriteLine("OPEN");
                        LogService.Info($"已通知运行中的实例开窗（127.0.0.1:{port}）");
                        return true;
                    }
                    catch
                    {
                        Thread.Sleep(100);
                    }
                }
            }

            LogService.Warn("未找到运行中的实例控制通道，开窗请求未送达");
            return false;
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _lockStream?.Dispose(); } catch { }
            try
            {
                if (!string.IsNullOrEmpty(_portFile) && File.Exists(_portFile))
                    File.Delete(_portFile);
            }
            catch { }
        }
    }
}
