using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 跨平台的端口工具：探测端口是否在监听、按端口找监听进程、终止进程树。
    /// Windows 走 netstat，Linux/macOS 走 lsof（Linux 再回退 ss / fuser）。
    /// </summary>
    public static class PortUtil
    {
        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        /// <summary>本机 127.0.0.1:port 是否可连接（比 netstat 快，且三平台一致）</summary>
        public static bool IsListening(int port)
        {
            if (port <= 0) return false;
            try
            {
                using var client = new TcpClient();
                var task = client.ConnectAsync("127.0.0.1", port);
                if (!task.Wait(300)) return false;
                return client.Connected;
            }
            catch { return false; }
        }

        /// <summary>找出监听该端口的进程号</summary>
        public static IReadOnlyList<int> FindListeningPids(int port)
        {
            var pids = new List<int>();
            if (port <= 0) return pids;

            try
            {
                if (IsWindows)
                {
                    var (_, stdout, _) = Run("netstat", "-ano");
                    foreach (string raw in stdout.Split('\n'))
                    {
                        string line = raw.Trim();
                        if (!line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!line.Contains(":" + port + " ", StringComparison.Ordinal)) continue;
                        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 0 && int.TryParse(parts[^1], out int pid) && pid > 0)
                            pids.Add(pid);
                    }
                }
                else if (IsMac)
                {
                    var (_, stdout, _) = Run("lsof", $"-nP -iTCP:{port} -sTCP:LISTEN -t");
                    AddPids(stdout, pids);
                }
                else
                {
                    var (_, stdout, _) = Run("lsof", $"-nP -iTCP:{port} -sTCP:LISTEN -t");
                    AddPids(stdout, pids);
                    if (pids.Count == 0)
                    {
                        var (_, ssOut, _) = Run("ss", $"-ltnpH sport = :{port}");
                        foreach (System.Text.RegularExpressions.Match m in
                                 System.Text.RegularExpressions.Regex.Matches(ssOut, @"pid=(\d+)"))
                        {
                            if (int.TryParse(m.Groups[1].Value, out int pid)) pids.Add(pid);
                        }
                    }
                    if (pids.Count == 0)
                    {
                        // fuser 把 PID 打到 stdout，错误信息在 stderr
                        var (_, fuserOut, fuserErr) = Run("fuser", $"-n tcp {port}");
                        AddPids(fuserOut, pids);
                        AddPids(fuserErr, pids);
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Warn("按端口查找进程失败：" + ex.Message);
            }

            return pids.Distinct().ToList();
        }

        private static void AddPids(string text, List<int> pids)
        {
            foreach (var token in text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(token.Trim(), out int pid) && pid > 0 && pid != Environment.ProcessId)
                    pids.Add(pid);
            }
        }

        /// <summary>终止进程（连同子进程）</summary>
        public static bool TryKill(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) return false;
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn($"终止进程 PID {pid} 失败：{ex.Message}");
                return false;
            }
        }

        /// <summary>执行一个命令并收集输出；失败返回空字符串而不是抛异常</summary>
        public static (int exitCode, string stdout, string stderr) Run(string fileName, string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return (-1, "", "");
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);
                return (proc.HasExited ? proc.ExitCode : -1, stdout, stderr);
            }
            catch
            {
                return (-1, "", "");
            }
        }
    }
}
