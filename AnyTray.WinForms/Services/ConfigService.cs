using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;
using Newtonsoft.Json;
using AnyTray.Models;

namespace AnyTray.Services
{
    /// <summary>
    /// 加载配置文件、校验配置、生成默认配置。
    /// 一个配置文件对应一个实例，互斥体/管道名按 App.Id 派生以支持多实例并存。
    /// 不带参数启动时使用与 exe 同名的 .json，且不会自动生成模板。
    /// </summary>
    public static class ConfigService
    {
        public static string ConfigPath { get; private set; } = "";
        public static string ConfigDir { get; private set; } = "";

        /// <summary>
        /// 不带参数启动时使用的配置路径：exe 所在目录下与 exe 同名的 .json。
        /// 例：anytray.exe -> anytray.json；改名为 abc.exe -> abc.json。
        /// </summary>
        public static string GetExeConfigPath()
        {
            string exePath = Application.ExecutablePath;
            string dir = Path.GetDirectoryName(exePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            string name = Path.GetFileNameWithoutExtension(exePath);
            return Path.Combine(dir, name + ".json");
        }

        /// <param name="explicitPath">显式指定的配置路径；为空则取与 exe 同名的 json</param>
        /// <param name="createDefaultIfMissing">文件不存在时是否生成默认模板（仅带参数启动为 true，保持原行为）</param>
        public static TrayConfig Load(string explicitPath, bool createDefaultIfMissing = true)
        {
            ConfigPath = !string.IsNullOrWhiteSpace(explicitPath)
                ? Path.GetFullPath(explicitPath)
                : GetExeConfigPath();
            ConfigDir = Path.GetDirectoryName(ConfigPath) ?? AppDomain.CurrentDomain.BaseDirectory;

            if (!File.Exists(ConfigPath))
            {
                if (!createDefaultIfMissing)
                    throw new FileNotFoundException("未找到配置文件：" + ConfigPath);
                var created = CreateDefault(ConfigPath);
                throw new FileNotFoundException(
                    "未找到配置文件，已生成默认模板：" + ConfigPath + created);
            }

            var json = File.ReadAllText(ConfigPath);
            TrayConfig cfg;
            try
            {
                cfg = JsonConvert.DeserializeObject<TrayConfig>(json) ?? new TrayConfig();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("配置文件解析失败：" + ex.Message, ex);
            }

            Validate(cfg);
            return cfg;
        }

        /// <summary>相对配置文件目录解析图标路径</summary>
        public static string ResolveIconPath(string iconFile)
        {
            if (string.IsNullOrWhiteSpace(iconFile)) return "";
            if (Path.IsPathRooted(iconFile)) return iconFile;
            return Path.Combine(ConfigDir, iconFile);
        }

        /// <summary>互斥体名：显式配置优先，否则按 App.Id 派生（保证多实例互不干扰）</summary>
        public static string GetMutexName(TrayConfig cfg)
        {
            if (!string.IsNullOrWhiteSpace(cfg.Settings.MutexName))
                return cfg.Settings.MutexName;
            return "AnyTray_" + Sanitize(cfg.App.Id) + "_SingleInstance";
        }

        /// <summary>管道名：显式配置优先，否则按 App.Id 派生</summary>
        public static string GetPipeName(TrayConfig cfg)
        {
            if (!string.IsNullOrWhiteSpace(cfg.Settings.PipeName))
                return cfg.Settings.PipeName;
            return "AnyTray_" + Sanitize(cfg.App.Id) + "_OpenWindow_Pipe";
        }

        private static string Sanitize(string id)
        {
            string s = "";
            foreach (char c in string.IsNullOrWhiteSpace(id) ? "app" : id)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') s += c;
                else s += '_';
            }
            return s;
        }

        private static void Validate(TrayConfig cfg)
        {
            if (cfg.Settings == null) cfg.Settings = new TraySettings();
            if (cfg.Settings.Logging == null) cfg.Settings.Logging = new LogConfig();
            if (cfg.App == null) cfg.App = new AppConfig();
            if (string.IsNullOrWhiteSpace(cfg.App.Id))
                throw new InvalidDataException("应用 Id 不能为空。");
            if (string.IsNullOrWhiteSpace(cfg.App.Name)) cfg.App.Name = cfg.App.Id;
            if (cfg.App.Service == null) cfg.App.Service = new ServiceConfig();
            if (cfg.App.Service.Ready == null) cfg.App.Service.Ready = new ReadyConfig();
            if (cfg.App.Service.Ready.Regex == null) cfg.App.Service.Ready.Regex = new List<string>();
            if (cfg.App.Service.UrlHook == null) cfg.App.Service.UrlHook = new HookConfig();
            if (cfg.App.Browser == null) cfg.App.Browser = new BrowserConfig();
        }

        private static string CreateDefault(string path)
        {
            var sample = new TrayConfig();
            sample.Settings.Logging = new LogConfig();
            sample.App = new AppConfig
            {
                Id = "dsh",
                Name = "DeepSeek Harness",
                AutoStart = true,
                IconFile = "",
                Service = new ServiceConfig
                {
                    FileName = "cmd",
                    Arguments = "/c dsh web --no-open --port {Port}",
                    Port = 53080,
                    UrlSource = "Console",
                    UrlRegex = @"http://127\.0\.0\.1:[^\s]+\?token=[^\s]+",
                    Ready = new ReadyConfig
                    {
                        Mode = "Console",
                        Regex = new List<string>(),
                        TimeoutMs = 30000,
                        OnTimeout = "Open"
                    }
                },
                Browser = new BrowserConfig { Mode = "App", Kind = "" }
            };

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(path, JsonConvert.SerializeObject(sample, Formatting.Indented));
            return "\n（已写入默认模板，请按实际情况修改后重启程序。）";
        }
    }
}
