using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using AnyTray.Models;

namespace AnyTray.Services
{
    /// <summary>
    /// 负责加载 appsettings.json、校验配置、生成默认配置。
    /// 配置文件与 exe 同目录；也支持通过命令行参数指定路径。
    /// </summary>
    public static class ConfigService
    {
        public static string ConfigPath { get; private set; } = "";

        public static TrayConfig Load(string explicitPath)
        {
            ConfigPath = !string.IsNullOrWhiteSpace(explicitPath)
                ? Path.GetFullPath(explicitPath)
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");

            if (!File.Exists(ConfigPath))
            {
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

        /// <summary>相对 exe 目录解析图标路径</summary>
        public static string ResolveIconPath(string iconFile)
        {
            if (string.IsNullOrWhiteSpace(iconFile))
                return "";
            if (Path.IsPathRooted(iconFile))
                return iconFile;
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, iconFile);
        }

        private static void Validate(TrayConfig cfg)
        {
            if (cfg.Settings == null) cfg.Settings = new TraySettings();
            if (cfg.Apps == null) cfg.Apps = new System.Collections.Generic.List<AppConfig>();

            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in cfg.Apps)
            {
                if (app == null) continue;
                if (string.IsNullOrWhiteSpace(app.Id))
                    throw new InvalidDataException("存在未设置 Id 的应用配置。");
                if (!seen.Add(app.Id))
                    throw new InvalidDataException("应用 Id 重复：" + app.Id);
                if (string.IsNullOrWhiteSpace(app.Name)) app.Name = app.Id;
                if (app.Service == null) app.Service = new ServiceConfig();
                if (app.Browser == null) app.Browser = new BrowserConfig();
            }
        }

        private static string CreateDefault(string path)
        {
            var sample = new TrayConfig();
            sample.Apps.Add(new AppConfig
            {
                Id = "dsh",
                Name = "DeepSeek Harness",
                Enabled = true,
                AutoStart = true,
                Service = new ServiceConfig
                {
                    FileName = "cmd",
                    Arguments = "/c dsh web --no-open --port {Port}",
                    Port = 53080,
                    UrlSource = "Console",
                    UrlRegex = @"http://127\.0\.0\.1:[^\s]+\?token=[^\s]+"
                },
                Browser = new BrowserConfig { Mode = "EdgePwa" }
            });

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(path, JsonConvert.SerializeObject(sample, Formatting.Indented));
            return "\n（已写入示例配置，请按实际情况修改后重启程序。）";
        }
    }
}
