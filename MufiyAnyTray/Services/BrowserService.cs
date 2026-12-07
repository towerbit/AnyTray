using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MufiyAnyTray.Services
{
    /// <summary>Chromium 系浏览器类型</summary>
    public enum BrowserKind
    {
        Edge,
        Chrome,
        Chromium
    }

    /// <summary>
    /// 跨平台浏览器启动：
    ///   · PWA 应用窗口（--app + --app-id + 独立 --user-data-dir），Windows / Linux / macOS 通用；
    ///   · 系统默认浏览器（Windows 走 ShellExecute，macOS 走 open，Linux 走 xdg-open）。
    /// 每个应用使用独立 profile 目录，既便于精确关闭，也不干扰用户自己的浏览器数据。
    /// </summary>
    public static class BrowserService
    {
        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        /// <summary>该应用的独立浏览器 profile 目录</summary>
        public static string GetProfilePath(string appId)
        {
            string safe = ConfigService.Sanitize(appId);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MufiyAnyTray", "Profiles", safe);
        }

        /// <summary>按类型找浏览器可执行文件；找不到返回 null</summary>
        public static string? FindBrowser(BrowserKind kind)
        {
            foreach (string candidate in Candidates(kind))
            {
                if (File.Exists(candidate)) return candidate;
            }
            return FindOnPath(PathNames(kind));
        }

        private static IEnumerable<string> Candidates(BrowserKind kind)
        {
            if (IsWindows)
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return kind switch
                {
                    BrowserKind.Edge => new[]
                    {
                        Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                        Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
                        Path.Combine(local, @"Microsoft\Edge\Application\msedge.exe"),
                    },
                    BrowserKind.Chrome => new[]
                    {
                        Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                        Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                        Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
                    },
                    _ => new[]
                    {
                        Path.Combine(local, @"Chromium\Application\chrome.exe"),
                        Path.Combine(pf, @"Chromium\Application\chrome.exe"),
                    }
                };
            }

            if (IsMac)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] apps = kind switch
                {
                    BrowserKind.Edge => new[] { "Microsoft Edge.app/Contents/MacOS/Microsoft Edge" },
                    BrowserKind.Chrome => new[] { "Google Chrome.app/Contents/MacOS/Google Chrome" },
                    _ => new[] { "Chromium.app/Contents/MacOS/Chromium" }
                };
                var list = new List<string>();
                foreach (string app in apps)
                {
                    list.Add("/Applications/" + app);
                    list.Add(Path.Combine(home, "Applications", app));
                }
                return list;
            }

            // Linux：常见安装路径 + PATH 名称
            return new[]
            {
                "/usr/bin/microsoft-edge",
                "/usr/bin/google-chrome",
                "/usr/bin/chromium",
                "/opt/google/chrome/chrome",
                "/snap/bin/chromium",
            };
        }

        private static IEnumerable<string> PathNames(BrowserKind kind) => kind switch
        {
            BrowserKind.Edge => new[] { "microsoft-edge", "microsoft-edge-stable", "msedge", "msedge.exe" },
            BrowserKind.Chrome => new[] { "google-chrome", "google-chrome-stable", "chrome.exe" },
            _ => new[] { "chromium", "chromium-browser", "chrome.exe" }
        };

        private static string? FindOnPath(IEnumerable<string> names)
        {
            string[] dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            foreach (string name in names)
            {
                foreach (string dir in dirs)
                {
                    try
                    {
                        string full = Path.Combine(dir.Trim('"'), name);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }
            return null;
        }

        /// <summary>以应用窗口方式打开 URL；成功返回进程句柄，便于之后精确关闭</summary>
        public static Process? OpenPwa(string url, string appId, string extraArgs, BrowserKind kind)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            string? browser = FindBrowser(kind);
            if (string.IsNullOrEmpty(browser))
            {
                LogService.Warn($"{kind} 未安装，无法以应用窗口打开");
                return null;
            }

            try
            {
                string profile = GetProfilePath(appId);
                Directory.CreateDirectory(profile);
                string args = $"--app=\"{url}\" --app-id=\"{appId}\" --user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check";
                if (!string.IsNullOrWhiteSpace(extraArgs)) args += " " + extraArgs;

                var psi = new ProcessStartInfo
                {
                    FileName = browser,
                    Arguments = args,
                    UseShellExecute = false
                };
                var proc = Process.Start(psi);
                LogService.Info($"{kind} 应用窗口已启动：{browser}（app-id {appId}）");
                return proc;
            }
            catch (Exception ex)
            {
                LogService.Warn($"{kind} 启动失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>用系统默认浏览器打开 URL</summary>
        public static bool OpenDefault(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            try
            {
                if (IsWindows)
                {
                    Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                }
                else
                {
                    string opener = IsMac ? "open" : "xdg-open";
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = opener,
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

        /// <summary>关闭之前打开的 PWA 窗口进程（连同子进程）</summary>
        public static void CloseWindow(Process? proc)
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        }

        /// <summary>删除该应用的独立 profile（缓存）</summary>
        public static bool ClearCache(string appId)
        {
            string profile = GetProfilePath(appId);
            try
            {
                if (!Directory.Exists(profile)) return false;
                Directory.Delete(profile, true);
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn("删除 profile 失败：" + ex.Message);
                return false;
            }
        }
    }
}
