using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Management;

namespace AnyTray.Services
{
    /// <summary>
    /// 负责 Edge PWA 窗口的查找、打开、关闭，以及默认浏览器降级。
    /// 每个应用用独立的 --app-id 与 --user-data-dir，便于精确关闭窗口且不干扰其他 Edge 实例。
    /// </summary>
    public static class BrowserService
    {
        /// <summary>根据应用 Id 得到独立的 Edge 用户数据目录</summary>
        public static string GetProfilePath(string appId)
        {
            string safe = string.Empty;
            foreach (char c in appId)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') safe += c;
                else safe += '_';
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AnyTray", "Profiles", safe);
        }

        public static string FindEdgeBrowser()
        {
            string[] paths = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                             @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                             @"Microsoft\Edge\Application\msedge.exe"),
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
            };

            foreach (var p in paths)
            {
                if (File.Exists(p)) return p;
            }

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe"))
                {
                    var value = key == null ? null : key.GetValue("") as string;
                    if (!string.IsNullOrEmpty(value) && File.Exists(value)) return value;
                }
            }
            catch { }
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe"))
                {
                    var value = key == null ? null : key.GetValue("") as string;
                    if (!string.IsNullOrEmpty(value) && File.Exists(value)) return value;
                }
            }
            catch { }

            return null;
        }

        /// <summary>用 Edge 应用窗口打开 URL；失败则回退默认浏览器</summary>
        public static bool Open(string url, string appId, string extraArgs)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;

            string edge = FindEdgeBrowser();
            if (!string.IsNullOrEmpty(edge))
            {
                try
                {
                    string profile = GetProfilePath(appId);
                    string args = "--app=\"" + url + "\" --app-id=\"" + appId +
                                  "\" --user-data-dir=\"" + profile + "\"";
                    if (!string.IsNullOrWhiteSpace(extraArgs)) args += " " + extraArgs;

                    var psi = new ProcessStartInfo
                    {
                        FileName = edge,
                        Arguments = args,
                        UseShellExecute = false
                    };
                    Process.Start(psi);
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.Print("Edge 启动失败，回退默认浏览器：" + ex.Message);
                }
            }

            try
            {
                Process.Start(url);
                return true;
            }
            catch { return false; }
        }

        /// <summary>关闭该应用对应的 Edge PWA 进程（按 app-id + user-data-dir 精确匹配）</summary>
        public static void Close(string appId)
        {
            string profile = GetProfilePath(appId);
            try
            {
                var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId,CommandLine FROM Win32_Process WHERE Name='msedge.exe'");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string cmd = obj["CommandLine"] as string ?? string.Empty;
                    if (cmd.Contains("--app-id=\"" + appId + "\"") &&
                        cmd.Contains("--user-data-dir=\"" + profile + "\""))
                    {
                        int pid;
                        if (int.TryParse(obj["ProcessId"] == null ? "" : obj["ProcessId"].ToString(), out pid))
                        {
                            try
                            {
                                var p = Process.GetProcessById(pid);
                                if (!p.HasExited) p.Kill();
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
        }

        /// <summary>关闭窗口并清除该应用的 Edge 用户数据（缓存）</summary>
        public static bool ClearCache(string appId)
        {
            Close(appId);
            try
            {
                string profile = GetProfilePath(appId);
                if (Directory.Exists(profile))
                {
                    Directory.Delete(profile, true);
                    return true;
                }
                return false;
            }
            catch { throw; }
        }
    }
}
