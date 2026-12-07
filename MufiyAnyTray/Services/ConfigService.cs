using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MufiyAnyTray.Models;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// 加载配置、校验配置、生成默认模板。
    /// 启动规则与 AnyTray 一致：
    ///   不带参数 → 读 exe 同目录下与 exe 同名的 json（abc.exe → abc.json），找不到直接报错，不生成模板；
    ///   带参数   → 用参数指定路径，文件不存在时先写默认模板再报错。
    /// </summary>
    public static class ConfigService
    {
        public static string ConfigPath { get; private set; } = "";
        public static string ConfigDir { get; private set; } = "";

        /// <summary>
        /// 配置序列化选项。读写都用这一份，保证与 AnyTray 的宽容度一致：
        ///   · 属性名匹配不区分大小写（Newtonsoft 的默认行为）
        ///   · 允许注释与尾逗号，方便手工编辑
        ///   · 允许数字写成字符串（"Port": "53080"）
        ///   · 输出不转义中文与 URL，避免生成的模板里出现 \uXXXX
        /// 未知字段一律忽略（这是两个库的默认行为）。
        /// </summary>
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>程序所在目录（与 exe 同级）</summary>
        public static string BaseDir => AppContext.BaseDirectory;

        /// <summary>不带参数启动时使用的配置路径：exe 所在目录下与 exe 同名的 .json</summary>
        public static string GetExeConfigPath()
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(BaseDir, "MufiyAnyTray");
            string dir = Path.GetDirectoryName(exePath) ?? BaseDir;
            string name = Path.GetFileNameWithoutExtension(exePath);
            return Path.Combine(dir, name + ".json");
        }

        /// <param name="explicitPath">显式指定的配置路径；为空则取与 exe 同名的 json</param>
        /// <param name="createDefaultIfMissing">文件不存在时是否生成默认模板（仅带参数启动为 true）</param>
        public static TrayConfig Load(string explicitPath, bool createDefaultIfMissing = true)
        {
            ConfigPath = !string.IsNullOrWhiteSpace(explicitPath)
                ? Path.GetFullPath(explicitPath)
                : GetExeConfigPath();
            ConfigDir = Path.GetDirectoryName(ConfigPath) ?? BaseDir;

            if (!File.Exists(ConfigPath))
            {
                if (!createDefaultIfMissing)
                    throw new FileNotFoundException("未找到配置文件：" + ConfigPath);

                string created = CreateDefault(ConfigPath);
                throw new FileNotFoundException(
                    "未找到配置文件，已生成默认模板：" + ConfigPath + created);
            }

            string json = File.ReadAllText(ConfigPath);
            TrayConfig cfg;
            try
            {
                cfg = JsonSerializer.Deserialize<TrayConfig>(json, JsonOptions) ?? new TrayConfig();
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
            return Path.GetFullPath(Path.Combine(ConfigDir, iconFile));
        }

        /// <summary>
        /// 托盘实际用的图片路径。Mufiy 的托盘只吃 png，配置写 .ico 时
        /// （Windows 快捷方式需要 ico）自动换用同名 png。
        /// </summary>
        public static string ResolveTrayImagePath(string iconFile)
        {
            string path = ResolveIconPath(iconFile);
            if (string.IsNullOrWhiteSpace(path)) return "";

            if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                string png = Path.ChangeExtension(path, ".png");
                if (File.Exists(png)) return png;
            }
            return path;
        }

        /// <summary>实例名：显式配置优先，否则按 App.Id 派生（多实例互不干扰）</summary>
        public static string GetInstanceName(TrayConfig cfg)
        {
            return !string.IsNullOrWhiteSpace(cfg.Settings.MutexName)
                ? cfg.Settings.MutexName
                : "MufiyAnyTray_" + Sanitize(cfg.App.Id) + "_SingleInstance";
        }

        /// <summary>控制通道名：显式配置优先，否则按 App.Id 派生</summary>
        public static string GetControlName(TrayConfig cfg)
        {
            return !string.IsNullOrWhiteSpace(cfg.Settings.PipeName)
                ? cfg.Settings.PipeName
                : "MufiyAnyTray_" + Sanitize(cfg.App.Id) + "_OpenWindow";
        }

        public static string Sanitize(string? id)
        {
            var sb = new StringBuilder();
            foreach (char c in string.IsNullOrWhiteSpace(id) ? "app" : id!)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.') sb.Append(c);
                else sb.Append('_');
            }
            return sb.ToString();
        }

        private static void Validate(TrayConfig cfg)
        {
            cfg.Settings ??= new TraySettings();
            cfg.Settings.Logging ??= new LogConfig();
            cfg.App ??= new AppConfig();
            if (string.IsNullOrWhiteSpace(cfg.App.Id))
                throw new InvalidDataException("应用 Id 不能为空。");
            if (string.IsNullOrWhiteSpace(cfg.App.Name)) cfg.App.Name = cfg.App.Id;
            cfg.App.Service ??= new ServiceConfig();
            cfg.App.Service.UrlHook ??= new HookConfig();
            cfg.App.Browser ??= new BrowserConfig();
            if (string.IsNullOrWhiteSpace(cfg.App.Browser.Mode)) cfg.App.Browser.Mode = "Embedded";
        }

        private static string CreateDefault(string path)
        {
            var sample = new TrayConfig();
            sample.App = new AppConfig
            {
                Id = "dsh",
                Name = "DeepSeek Harness",
                AutoStart = true,
                IconFile = "assets/icon.png",
                Service = new ServiceConfig
                {
                    FileName = "node",
                    Arguments = "web.js --port {Port}",
                    Port = 53080,
                    UrlSource = "Console",
                    UrlRegex = @"http://127\.0\.0\.1:[^\s]+\?token=[^\s]+"
                },
                Browser = new BrowserConfig { Mode = "Embedded" }
            };

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(path, JsonSerializer.Serialize(sample, JsonOptions));
            return "\n（已写入默认模板，请按实际情况修改后重启程序。）";
        }
    }
}
