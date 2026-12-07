using System.Diagnostics;
using System.Runtime.InteropServices;
using MufiyAnyTray.Models;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 浏览器种类。Mufiy 版只保留实际会走到的四家：
    /// Chromium 系三家（应用窗口）+ Firefox（kiosk）。
    /// 其余 Kind（Brave/Vivaldi/Opera/Custom）解析成 null，交给自动探测或内嵌处理，
    /// 不为兜底路径维护探测表。
    /// </summary>
    public enum BrowserKind
    {
        Edge,
        Chrome,
        Chromium,
        Firefox,
        System
    }

    /// <summary>
    /// 浏览器启动。本版默认走内嵌 WebView，这里的路径只在两种情况下用到：
    ///   · 配置显式要求 Mode=App/Kiosk（与 WinForms/Rust 共用配置时的兼容）
    ///   · 本机缺 WebView 内核，内嵌窗口起不来
    /// Chromium 系用 --app + --app-id + 独立 --user-data-dir 得到无地址栏窗口；
    /// Firefox 没有应用窗口，用 --kiosk 全屏并强制独立 profile。
    /// </summary>
    public static class BrowserService
    {
        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        /// <summary>自动探测顺序：与 WinForms / Rust 版一致</summary>
        public static readonly BrowserKind[] AutoOrder = { BrowserKind.Edge, BrowserKind.Chrome, BrowserKind.Chromium };

        /// <summary>解析配置里的 Kind；不支持的种类返回 null</summary>
        public static BrowserKind? ParseKind(string? kind)
        {
            if (string.IsNullOrWhiteSpace(kind)) return null;
            return kind!.Trim().ToLowerInvariant() switch
            {
                "edge" or "msedge" => BrowserKind.Edge,
                "chrome" => BrowserKind.Chrome,
                "chromium" => BrowserKind.Chromium,
                "firefox" => BrowserKind.Firefox,
                "system" or "default" => BrowserKind.System,
                _ => null
            };
        }

        /// <summary>该应用的独立浏览器 profile 目录（配置优先）</summary>
        public static string GetProfilePath(string appId, string configured = "")
        {
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string p = configured.Trim();
                return Path.IsPathRooted(p)
                    ? Path.GetFullPath(p)
                    : Path.GetFullPath(Path.Combine(ConfigService.ConfigDir, p));
            }
            string safe = ConfigService.Sanitize(appId);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MufiyAnyTray", "Profiles", safe);
        }

        /// <summary>按种类找浏览器可执行文件；找不到返回 null</summary>
        public static string? FindBrowser(BrowserKind kind)
        {
            foreach (string candidate in Candidates(kind))
            {
                if (File.Exists(candidate)) return candidate;
            }
            return FindOnPath(PathNames(kind));
        }

        /// <summary>按 AutoOrder 探测第一个可用的 Chromium 系浏览器</summary>
        public static (BrowserKind Kind, string Exe)? FindAnyChromium()
        {
            foreach (BrowserKind kind in AutoOrder)
            {
                string? exe = FindBrowser(kind);
                if (!string.IsNullOrEmpty(exe)) return (kind, exe!);
            }
            return null;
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
                    BrowserKind.Chromium => new[]
                    {
                        Path.Combine(local, @"Chromium\Application\chrome.exe"),
                        Path.Combine(pf, @"Chromium\Application\chrome.exe"),
                    },
                    BrowserKind.Firefox => new[]
                    {
                        Path.Combine(pf, @"Mozilla Firefox\firefox.exe"),
                        Path.Combine(pf86, @"Mozilla Firefox\firefox.exe"),
                    },
                    _ => Array.Empty<string>()
                };
            }

            if (IsMac)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] apps = kind switch
                {
                    BrowserKind.Edge => new[] { "Microsoft Edge.app/Contents/MacOS/Microsoft Edge" },
                    BrowserKind.Chrome => new[] { "Google Chrome.app/Contents/MacOS/Google Chrome" },
                    BrowserKind.Chromium => new[] { "Chromium.app/Contents/MacOS/Chromium" },
                    BrowserKind.Firefox => new[] { "Firefox.app/Contents/MacOS/firefox" },
                    _ => Array.Empty<string>()
                };
                var list = new List<string>();
                foreach (string app in apps)
                {
                    list.Add("/Applications/" + app);
                    list.Add(Path.Combine(home, "Applications", app));
                }
                return list;
            }

            return kind switch
            {
                BrowserKind.Edge => new[] { "/usr/bin/microsoft-edge", "/usr/bin/microsoft-edge-stable" },
                BrowserKind.Chrome => new[] { "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/opt/google/chrome/google-chrome" },
                BrowserKind.Chromium => new[] { "/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium" },
                BrowserKind.Firefox => new[] { "/usr/bin/firefox", "/snap/bin/firefox", "/usr/lib/firefox/firefox" },
                _ => Array.Empty<string>()
            };
        }

        private static IEnumerable<string> PathNames(BrowserKind kind) => kind switch
        {
            BrowserKind.Edge => new[] { "microsoft-edge", "microsoft-edge-stable", "msedge", "msedge.exe" },
            BrowserKind.Chrome => new[] { "google-chrome", "google-chrome-stable", "chrome.exe" },
            BrowserKind.Chromium => new[] { "chromium", "chromium-browser", "chrome.exe" },
            BrowserKind.Firefox => new[] { "firefox", "firefox.exe" },
            _ => Array.Empty<string>()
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

        /// <summary>以应用窗口方式打开 URL（Chromium 系）；成功返回进程句柄，失败返回 null</summary>
        public static Process? OpenApp(string url, BrowserConfig browser, string appId,
                                       BrowserKind kind, string? exeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            string? exe = exeOverride;
            if (string.IsNullOrEmpty(exe)) exe = FindBrowser(kind);
            if (string.IsNullOrEmpty(exe))
            {
                LogService.Warn($"{kind} 未安装，无法以应用窗口打开");
                return null;
            }

            try
            {
                string profile = GetProfilePath(appId, browser.ProfileDir);
                Directory.CreateDirectory(profile);

                // --app 给无地址栏窗口，--app-id 复用同一应用身份，profile 隔离登录态与缓存
                string args = $"--app=\"{url}\" --app-id=\"{appId}\" --user-data-dir=\"{profile}\""
                              + " --no-first-run --no-default-browser-check";
                if (!string.IsNullOrWhiteSpace(browser.ExtraArgs)) args += " " + browser.ExtraArgs;

                var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false
                });
                LogService.Info($"{kind} 应用窗口已启动：{exe}（app-id {appId}）");
                return proc;
            }
            catch (Exception ex)
            {
                LogService.Warn($"{kind} 启动失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>Firefox 没有 --app 等价物，用 --kiosk 开全屏窗口（必须独立 profile）</summary>
        public static Process? OpenKiosk(string url, BrowserConfig browser, string appId)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            string? exe = FindBrowser(BrowserKind.Firefox);
            if (string.IsNullOrEmpty(exe))
            {
                LogService.Warn("Firefox 未安装，无法以 kiosk 方式打开");
                return null;
            }

            try
            {
                string profile = GetProfilePath(appId, browser.ProfileDir);
                Directory.CreateDirectory(profile);
                string args = $"--kiosk \"{url}\" --profile \"{profile}\" --no-remote --new-instance";
                if (!string.IsNullOrWhiteSpace(browser.ExtraArgs)) args += " " + browser.ExtraArgs;

                var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false
                });
                LogService.Info($"Firefox kiosk 窗口已启动：{exe}（profile {profile}）");
                return proc;
            }
            catch (Exception ex)
            {
                LogService.Warn($"Firefox kiosk 启动失败：{ex.Message}");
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

        /// <summary>关闭之前打开的浏览器窗口进程（连同子进程）</summary>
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
        public static bool ClearCache(string appId, string configuredProfile = "")
        {
            string profile = GetProfilePath(appId, configuredProfile);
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
