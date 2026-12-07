using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Newtonsoft.Json;
using AnyTray.Models;

namespace AnyTray.Services
{
    /// <summary>
    /// 浏览器启动器：把「哪个浏览器 + 什么模式 + 独立 profile」翻译成一条命令行。
    ///
    /// - Chromium 系（Edge / Chrome / Chromium / Brave / Vivaldi / Opera）用 --app 开无地址栏应用窗口，
    ///   并带 --app-id 作为本实例的识别标记。
    /// - Firefox 没有 --app，用 Taskbar Tab：先在独立 profile 里写好 taskbartabs.json 等文件，
    ///   再 `-taskbar-tab &lt;id&gt;` 启动，得到的效果同样是「标题栏 + 页面」。
    /// - System 退化成系统默认浏览器（会带地址栏，但至少能打开）。
    ///
    /// 所有窗口都跑在 <b>本程序独占的 profile</b> 里：不串用户的登录态，
    /// 也让「聚焦已开窗口」「关闭窗口」「清除缓存」能按命令行精确匹配。
    /// </summary>
    public sealed class BrowserLauncher
    {
        public enum Family { Chromium, Firefox, System }

        private sealed class Spec
        {
            public string Name;
            public string ExeName;
            public Family Family;
            public string[] Paths;
        }

        /// <summary>探测顺序：Edge 优先（Windows 自带，命中率最高），Firefox 放最后。</summary>
        private static readonly Spec[] Known = new Spec[]
        {
            new Spec { Name = "Edge", ExeName = "msedge.exe", Family = Family.Chromium, Paths = new[]
            {
                @"Microsoft\Edge\Application\msedge.exe"
            }},
            new Spec { Name = "Chrome", ExeName = "chrome.exe", Family = Family.Chromium, Paths = new[]
            {
                @"Google\Chrome\Application\chrome.exe"
            }},
            new Spec { Name = "Chromium", ExeName = "chrome.exe", Family = Family.Chromium, Paths = new[]
            {
                @"Chromium\Application\chrome.exe"
            }},
            new Spec { Name = "Brave", ExeName = "brave.exe", Family = Family.Chromium, Paths = new[]
            {
                @"BraveSoftware\Brave-Browser\Application\brave.exe"
            }},
            new Spec { Name = "Vivaldi", ExeName = "vivaldi.exe", Family = Family.Chromium, Paths = new[]
            {
                @"Vivaldi\Application\vivaldi.exe"
            }},
            new Spec { Name = "Opera", ExeName = "opera.exe", Family = Family.Chromium, Paths = new[]
            {
                @"Programs\Opera\opera.exe",
                @"Opera\opera.exe"
            }},
            new Spec { Name = "Firefox", ExeName = "firefox.exe", Family = Family.Firefox, Paths = new[]
            {
                @"Mozilla Firefox\firefox.exe"
            }}
        };

        private readonly BrowserConfig _cfg;
        private readonly string _appId;
        private readonly string _displayName;
        private readonly string _iconPath;

        private string _exePath = "";
        private string _browserName = "";
        private Family _family = Family.System;
        private string _profileDir = "";
        private string _marker = "";

        public BrowserLauncher(BrowserConfig cfg, string appId, string displayName, string iconPath)
        {
            _cfg = cfg ?? new BrowserConfig();
            _appId = string.IsNullOrWhiteSpace(appId) ? "app" : appId;
            _displayName = string.IsNullOrEmpty(displayName) ? _appId : displayName;
            _iconPath = iconPath ?? "";
            Resolve();
        }

        public string BrowserName { get { return _browserName; } }
        public string ProfileDir { get { return _profileDir; } }

        /// <summary>是否走系统默认浏览器（没有本程序创建的 profile，缓存也不归程序管）</summary>
        public bool UsesSystemBrowser { get { return _family == Family.System; } }
        public string Executable { get { return _exePath; } }

        /// <summary>Firefox 的 Taskbar Tab 标识（由 App.Id 稳定派生，同一实例每次一致）。</summary>
        private string TaskbarTabId
        {
            get { return StableGuid("AnyTray/taskbartab/" + _appId); }
        }

        private void Resolve()
        {
            string kind = (_cfg.Kind ?? "").Trim();
            bool legacyEdge = string.Equals((_cfg.Mode ?? "").Trim(), "EdgePwa", StringComparison.OrdinalIgnoreCase);

            if (kind.Length == 0)
                kind = legacyEdge ? "Edge" : "Auto";

            if (string.Equals(kind, "System", StringComparison.OrdinalIgnoreCase))
            {
                _family = Family.System;
                _browserName = "系统默认浏览器";
                _profileDir = "";
                _marker = "";
                return;
            }

            if (string.Equals(kind, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                _exePath = (_cfg.ExePath ?? "").Trim();
                _browserName = string.IsNullOrEmpty(_exePath) ? "Custom（未配置 ExePath）" : Path.GetFileNameWithoutExtension(_exePath);
                _family = _exePath.IndexOf("firefox", StringComparison.OrdinalIgnoreCase) >= 0
                    ? Family.Firefox : Family.Chromium;
                if (string.IsNullOrEmpty(_exePath) || !File.Exists(_exePath))
                {
                    LogService.Warn("Browser.Kind=Custom 但 ExePath 无效：" + _exePath + "，改用系统默认浏览器");
                    _family = Family.System;
                }
                BuildProfileAndMarker();
                return;
            }

            if (string.Equals(kind, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var spec in Known)
                {
                    string exe = FindExecutable(spec);
                    if (exe == null) continue;
                    _exePath = exe;
                    _browserName = spec.Name;
                    _family = spec.Family;
                    LogService.Info("自动探测到浏览器：" + spec.Name + "（" + exe + "）");
                    BuildProfileAndMarker();
                    return;
                }
                LogService.Warn("没有探测到可用的 Chromium 系或 Firefox 浏览器，改用系统默认浏览器");
                _family = Family.System;
                _browserName = "系统默认浏览器";
                return;
            }

            // 指定了具体种类
            foreach (var spec in Known)
            {
                if (!string.Equals(spec.Name, kind, StringComparison.OrdinalIgnoreCase)) continue;
                string exe = FindExecutable(spec);
                if (exe == null)
                {
                    LogService.Warn("找不到配置指定的浏览器 " + spec.Name + "，回退到自动探测");
                    ResolveAutoFallback();
                    return;
                }
                _exePath = exe;
                _browserName = spec.Name;
                _family = spec.Family;
                BuildProfileAndMarker();
                return;
            }

            LogService.Warn("未知的 Browser.Kind：" + kind + "，改为自动探测");
            ResolveAutoFallback();
        }

        private void ResolveAutoFallback()
        {
            foreach (var spec in Known)
            {
                string exe = FindExecutable(spec);
                if (exe == null) continue;
                _exePath = exe;
                _browserName = spec.Name;
                _family = spec.Family;
                BuildProfileAndMarker();
                return;
            }
            _family = Family.System;
            _browserName = "系统默认浏览器";
        }

        private void BuildProfileAndMarker()
        {
            if (_family == Family.System) return;

            string root = (_cfg.ProfileDir ?? "").Trim();
            if (root.Length == 0)
            {
                root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AnyTray", "Profiles");
            }
            root = Environment.ExpandEnvironmentVariables(root);
            _profileDir = Path.Combine(root, Sanitize(_appId) + "-" + _browserName.ToLowerInvariant());
            // 配置里常用正斜杠，规整成完整路径，命令行里不出现混合分隔符
            try { _profileDir = Path.GetFullPath(_profileDir); } catch { }

            _marker = _family == Family.Firefox
                ? "-taskbar-tab " + TaskbarTabId
                : "--app-id=" + _appId;
        }

        private static string FindExecutable(Spec spec)
        {
            var roots = new List<string>();
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (var rel in spec.Paths)
                {
                    string full = Path.Combine(root, rel);
                    if (File.Exists(full)) return full;
                }
            }

            // 注册表 App Paths（HKLM 优先，再 HKCU）
            string fromReg = FindViaAppPaths(spec.ExeName);
            if (fromReg != null) return fromReg;

            // Edge 偶尔会装在系统盘的非标准位置，最后用 exe 名兜底
            if (spec.Name == "Edge")
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(win))
                {
                    string p = Path.GetFullPath(Path.Combine(win, @"..\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"));
                    if (File.Exists(p)) return p;
                }
            }
            return null;
        }

        private static string FindViaAppPaths(string exeName)
        {
            if (string.IsNullOrEmpty(exeName)) return null;
            const string sub = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\";
            RegistryKey[] roots = new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser };
            foreach (var hive in roots)
            {
                try
                {
                    using (var key = hive.OpenSubKey(sub + exeName))
                    {
                        if (key == null) continue;
                        string value = key.GetValue("") as string;
                        if (!string.IsNullOrEmpty(value) && File.Exists(value)) return value;
                    }
                }
                catch { }
            }
            return null;
        }

        /// <summary>打开（或聚焦）应用窗口。失败返回 false 并给出原因。</summary>
        public bool Open(string url, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "URL 为空";
                return false;
            }

            if (_family == Family.System)
            {
                try
                {
                    LogService.Info("用系统默认浏览器打开：" + url);
                    Process.Start(url);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            // 已经有本实例的窗口就聚焦，避免点几次开几个
            if (FocusExisting()) return true;

            try
            {
                string args = BuildArguments(url);
                if (_family == Family.Firefox)
                    EnsureFirefoxTaskbarTab(_profileDir, url);

                if (!string.IsNullOrEmpty(_profileDir))
                    Directory.CreateDirectory(_profileDir);

                LogService.Info("用 " + _browserName + " 打开应用窗口：" + url
                    + "（profile " + _profileDir + "）");

                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = args,
                    UseShellExecute = false
                };
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                LogService.Warn(_browserName + " 启动失败：" + ex.Message);
            }

            // 应用窗口开不出来时，至少退回默认浏览器让用户能用
            try
            {
                Process.Start(url);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                if (error == null) error = ex.Message;
                return false;
            }
        }

        private string BuildArguments(string url)
        {
            var extra = (_cfg.ExtraArgs ?? "").Trim();
            if (_family == Family.Firefox)
            {
                string a = "-taskbar-tab " + TaskbarTabId + " -new-window \"" + url + "\""
                           + " -profile \"" + _profileDir + "\" -container 0";
                return extra.Length == 0 ? a : a + " " + extra;
            }

            string chromium = "--app=\"" + url + "\" --app-id=\"" + _appId + "\""
                              + " --user-data-dir=\"" + _profileDir + "\"";
            return extra.Length == 0 ? chromium : chromium + " " + extra;
        }

        /// <summary>把已开的本实例窗口切到前台（最小化则还原）。</summary>
        public bool FocusExisting()
        {
            if (_family == Family.System) return false;

            var pids = new HashSet<int>();
            foreach (var pair in QueryCommandLines())
            {
                if (pair.Key == 0) continue;
                if (!IsOurCommandLine(pair.Value)) continue;
                pids.Add(pair.Key);
            }
            if (pids.Count == 0) return false;

            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                // 标题为空的多半是浏览器内部的隐藏辅助窗口
                if (pids.Contains((int)pid) && IsWindowVisible(hWnd) && GetWindowTextLength(hWnd) > 0)
                {
                    found = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (found == IntPtr.Zero) return false;

            if (IsIconic(found)) ShowWindow(found, 9 /* SW_RESTORE */);
            SetForegroundWindow(found);
            LogService.Info("已聚焦现有窗口（" + _browserName + "）");
            return true;
        }

        /// <summary>关闭本实例打开的所有浏览器进程（按标记 + profile 双条件匹配）。</summary>
        public void Close()
        {
            if (_family == Family.System) return;
            int self = Process.GetCurrentProcess().Id;
            int killed = 0;
            foreach (var pair in QueryCommandLines())
            {
                if (pair.Key == self) continue;
                if (!IsOurCommandLine(pair.Value)) continue;
                if (KillProcess(pair.Key)) killed++;
            }
            if (killed > 0) LogService.Info("已关闭 " + killed + " 个本实例的浏览器进程");
        }

        /// <summary>关闭窗口并删除独立 profile（缓存）。返回是否真的删掉了目录。</summary>
        public bool ClearCache()
        {
            Close();
            if (string.IsNullOrEmpty(_profileDir)) return false;
            if (!Directory.Exists(_profileDir)) return false;
            return TryDeleteDirectory(_profileDir, 6);
        }

        private bool IsOurCommandLine(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return false;
            if (_family == Family.Firefox)
            {
                if (cmd.IndexOf("-taskbar-tab " + TaskbarTabId, StringComparison.OrdinalIgnoreCase) < 0 &&
                    cmd.IndexOf("-taskbar-tab=" + TaskbarTabId, StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
            }
            else
            {
                if (cmd.IndexOf("--app-id=" + _appId, StringComparison.OrdinalIgnoreCase) < 0 &&
                    cmd.IndexOf("--app-id=\"" + _appId + "\"", StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
            }
            // profile 目录必须对得上，避免误伤用户自己的同名 app-id / taskbar tab
            return string.IsNullOrEmpty(_profileDir)
                || cmd.IndexOf(_profileDir, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Dictionary<int, string> QueryCommandLines()
        {
            var map = new Dictionary<int, string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId,CommandLine FROM Win32_Process"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in results)
                    {
                        var pid = obj["ProcessId"];
                        var cmd = obj["CommandLine"] as string;
                        if (pid == null || cmd == null) continue;
                        map[Convert.ToInt32(pid)] = cmd;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Debug("查询进程命令行失败：" + ex.Message);
            }
            return map;
        }

        private static bool KillProcess(int pid)
        {
            try
            {
                using (var target = Process.GetProcessById(pid))
                {
                    if (target.HasExited) return false;
                    target.Kill();
                    target.WaitForExit(3000);
                    return true;
                }
            }
            catch { return false; }
        }

        private static bool TryDeleteDirectory(string path, int attempts)
        {
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    Directory.Delete(path, true);
                    return true;
                }
                catch
                {
                    if (i == attempts - 1) break;
                    System.Threading.Thread.Sleep(300);
                }
            }
            return false;
        }

        // ===== Firefox Taskbar Tab 落地文件 =====

        /// <summary>
        /// Firefox 的 -taskbar-tab 只能打开「已注册」的条目：未注册时它会走重建流程并失败退出。
        /// 所以在启动前，把该 profile 下的 taskbartabs.json 写全（这个 profile 是本程序独占的，
        /// 整份覆盖不会影响用户自己的 Firefox）。
        ///
        /// 另外补两个文件，把 Taskbar Tab 自带的地址栏藏掉：
        ///   chrome/userChrome.css — 隐藏 :root[taskbartab] #nav-bar
        ///   user.js               — 打开 legacy stylesheets；browser.tabs.inTitlebar=0 让标题显示在原生标题栏
        /// </summary>
        private void EnsureFirefoxTaskbarTab(string profileDir, string url)
        {
            if (string.IsNullOrEmpty(profileDir)) return;
            try
            {
                Directory.CreateDirectory(profileDir);

                string host = "127.0.0.1";
                try { host = new Uri(url).Host; } catch { }

                var tabDir = Path.Combine(profileDir, "taskbartabs");
                Directory.CreateDirectory(tabDir);

                var payload = new
                {
                    version = 1,
                    taskbarTabs = new[]
                    {
                        new
                        {
                            id = TaskbarTabId,
                            scopes = new[] { new { hostname = host } },
                            userContextId = 0,
                            startUrl = url,
                            name = _displayName
                        }
                    }
                };
                File.WriteAllText(Path.Combine(tabDir, "taskbartabs.json"),
                    JsonConvert.SerializeObject(payload, Formatting.Indented));

                var chromeDir = Path.Combine(profileDir, "chrome");
                Directory.CreateDirectory(chromeDir);
                File.WriteAllText(Path.Combine(chromeDir, "userChrome.css"),
                    "/* AnyTray：隐藏 Taskbar Tab 自绘的那条导航栏（标题和窗口按钮由原生标题栏负责） */\n" +
                    ":root[taskbartab] #nav-bar {\n" +
                    "  display: none !important;\n" +
                    "}\n");

                File.WriteAllText(Path.Combine(profileDir, "user.js"),
                    "user_pref(\"toolkit.legacyUserProfileCustomizations.stylesheets\", true);\n" +
                    "user_pref(\"browser.tabs.inTitlebar\", 0);\n");

                WriteTaskbarTabIcon(tabDir);
            }
            catch (Exception ex)
            {
                LogService.Warn("写入 Firefox Taskbar Tab 配置失败：" + ex.Message);
            }
        }

        /// <summary>Firefox 打开 Taskbar Tab 时读 &lt;profile&gt;/taskbartabs/icons/&lt;id&gt;.ico 作窗口图标。</summary>
        private void WriteTaskbarTabIcon(string tabDir)
        {
            try
            {
                var iconDir = Path.Combine(tabDir, "icons");
                Directory.CreateDirectory(iconDir);
                string target = Path.Combine(iconDir, TaskbarTabId + ".ico");

                if (File.Exists(target) && new FileInfo(target).Length > 0) return;

                if (!string.IsNullOrEmpty(_iconPath) && File.Exists(_iconPath))
                {
                    string ext = Path.GetExtension(_iconPath).ToLowerInvariant();
                    if (ext == ".ico")
                        File.Copy(_iconPath, target, true);
                    else if (ext == ".png")
                        File.WriteAllBytes(target, IconFactory.BuildIco(File.ReadAllBytes(_iconPath)));
                    return;
                }

                // 没配图标就用 exe 自带的，至少视觉上和托盘一致
                using (var exeIcon = System.Drawing.Icon.ExtractAssociatedIcon(
                    System.Windows.Forms.Application.ExecutablePath))
                {
                    if (exeIcon == null) return;
                    using (var fs = File.Create(target)) exeIcon.Save(fs);
                }
            }
            catch (Exception ex)
            {
                // 图标只是外观，失败不影响窗口
                LogService.Debug("写入 Taskbar Tab 图标失败：" + ex.Message);
            }
        }

        // ===== 工具方法 =====

        /// <summary>
        /// 把任意字符串稳定映射成 UUID v4 形式（Firefox 要求 taskbar tab id 是合法 UUID，
        /// 版本位与 variant 位不合规会被直接判为无效标识）。
        /// </summary>
        private static string StableGuid(string seed)
        {
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(seed));
                // 版本 4、variant RFC 4122
                hash[6] = (byte)((hash[6] & 0x0F) | 0x40);
                hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

                var sb = new StringBuilder(36);
                for (int i = 0; i < 16; i++)
                {
                    if (i == 4 || i == 6 || i == 8 || i == 10) sb.Append('-');
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        private static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in string.IsNullOrWhiteSpace(s) ? "app" : s)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }

        // ===== Win32 窗口聚焦 =====

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
