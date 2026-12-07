using System.Text;
using MufiyAnyTray.Models;
using Serilog;
using Serilog.Events;

namespace MufiyAnyTray.Services
{
    /// <summary>
    /// Serilog 文件日志：按大小滚动，默认单文件 3MB、最多保留 3 个（与 AnyTray 相同）。
    /// 服务进程的 stdout/stderr 逐行落到同一个文件，后台服务出问题可直接翻日志。
    /// 未初始化时 Logger 是静默实现，所有调用都安全；写日志失败也不影响主流程。
    /// </summary>
    public static class LogService
    {
        private static readonly object Gate = new();
        private static bool _initialized;
        private static string _logFile = "";

        /// <summary>实际使用的日志目录（未启用日志时为空）</summary>
        public static string LogDir { get; private set; } = "";

        /// <summary>实际使用的日志文件路径（滚动后的第一个文件）</summary>
        public static string LogFile => _logFile;

        /// <summary>日志策略描述，用于 --check 与关于窗口</summary>
        public static string Policy { get; private set; } = "未启用";

        /// <summary>按配置初始化；重复调用无副作用</summary>
        public static void Init(TrayConfig? cfg)
        {
            if (cfg == null)
            {
                Init(new LogConfig(), "app", ConfigService.BaseDir);
                return;
            }

            string baseDir = string.IsNullOrWhiteSpace(ConfigService.ConfigDir)
                ? ConfigService.BaseDir
                : ConfigService.ConfigDir;
            LogConfig opt = cfg.Settings?.Logging ?? new LogConfig();
            string appId = string.IsNullOrWhiteSpace(cfg.App?.Id) ? "app" : cfg.App!.Id;
            Init(opt, appId, baseDir);
        }

        /// <summary>配置都读不到时的兜底：按默认值写到 exe 目录 logs 下</summary>
        public static void InitFallback(string appId, string baseDir)
        {
            Init(new LogConfig(), appId, baseDir);
        }

        public static void Init(LogConfig? opt, string appId, string baseDir)
        {
            lock (Gate)
            {
                if (_initialized) return;
                _initialized = true;

                opt ??= new LogConfig();
                if (!opt.Enabled)
                {
                    Log.Logger = Serilog.Core.Logger.None;
                    Policy = "已关闭";
                    return;
                }

                try
                {
                    string dir = ResolvePath(opt.Directory, baseDir);
                    if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(baseDir, "logs");
                    Directory.CreateDirectory(dir);

                    string fileName = string.IsNullOrWhiteSpace(opt.FileName)
                        ? SafeName(string.IsNullOrWhiteSpace(appId) ? "app" : appId) + ".log"
                        : opt.FileName;
                    string path = Path.IsPathRooted(fileName) ? fileName : Path.Combine(dir, fileName);

                    int sizeMb = opt.FileSizeLimitMB > 0 ? opt.FileSizeLimitMB : 3;
                    int keep = opt.RetainedFileCount > 0 ? opt.RetainedFileCount : 3;

                    Log.Logger = new LoggerConfiguration()
                        .MinimumLevel.Is(ParseLevel(opt.Level))
                        .Enrich.WithProperty("App", string.IsNullOrWhiteSpace(appId) ? "app" : appId)
                        .WriteTo.File(
                            path,
                            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                            rollingInterval: RollingInterval.Infinite,
                            fileSizeLimitBytes: sizeMb * 1024L * 1024L,
                            rollOnFileSizeLimit: true,
                            retainedFileCountLimit: keep,
                            encoding: new UTF8Encoding(false))
                        .CreateLogger();

                    LogDir = dir;
                    _logFile = path;
                    Policy = $"启用，单文件 {sizeMb}MB，最多保留 {keep} 个，级别 {ParseLevel(opt.Level)}";
                    Log.Information("日志已启用：{Path}（{Policy}）", path, Policy);
                }
                catch
                {
                    // 日志不可用（目录无权限、磁盘满等）不阻断主程序
                    Log.Logger = Serilog.Core.Logger.None;
                    Policy = "不可用（已在静默模式运行）";
                }
            }
        }

        public static void Shutdown()
        {
            try { Log.CloseAndFlush(); } catch { }
        }

        // ===== 便捷包装：正文走属性传参，避免 { } 被当成模板占位符 =====

        public static void Debug(string message) => Log.Debug("{Message}", message);

        public static void Info(string message) => Log.Information("{Message}", message);

        public static void Warn(string message) => Log.Warning("{Message}", message);

        public static void Error(string message) => Log.Error("{Message}", message);

        public static void Error(Exception? ex, string message) => Log.Error(ex, "{Message}", message);

        /// <summary>记录服务进程输出：tag 为 out / err</summary>
        public static void Service(string tag, string line) => Log.Information("[{Tag}] {Line}", tag, line);

        private static LogEventLevel ParseLevel(string? level)
        {
            if (string.IsNullOrWhiteSpace(level)) return LogEventLevel.Information;
            try { return (LogEventLevel)Enum.Parse(typeof(LogEventLevel), level.Trim(), true); }
            catch { return LogEventLevel.Information; }
        }

        private static string ResolvePath(string? path, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            return Path.IsPathRooted(path!) ? path! : Path.Combine(baseDir, path!);
        }

        private static string SafeName(string id)
        {
            var sb = new StringBuilder();
            foreach (char c in id)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.') sb.Append(c);
                else sb.Append('_');
            }
            return sb.ToString();
        }
    }
}
