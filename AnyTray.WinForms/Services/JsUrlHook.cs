using System;
using System.Diagnostics;
using System.IO;
using Jint;
using Jint.Native;
using AnyTray.Models;

namespace AnyTray.Services
{
    /// <summary>
    /// 内嵌 JS 引擎的 URL 解析 Hook，替代外部 python 进程。
    /// 脚本约定：定义函数 parse(line) → 返回 URL 字符串或 null。
    /// 引擎实例长期复用，脚本的全局变量可跨行保存状态（如累积 token）。
    /// 注入全局：PORT（端口）、APP_ID（应用 id）。
    /// </summary>
    public sealed class JsUrlHook
    {
        private readonly Engine _engine;
        private readonly bool _hasParse;
        private readonly string _name;

        public JsUrlHook(HookConfig config, int port, string appId, string name)
        {
            _name = name;
            _engine = new Engine();
            _engine.SetValue("PORT", port);
            _engine.SetValue("APP_ID", appId ?? "");

            string script = LoadScript(config);
            _engine.Execute(script);

            JsValue parse = _engine.GetValue("parse");
            _hasParse = !parse.IsUndefined() && !parse.IsNull();
            if (!_hasParse)
                throw new InvalidDataException("Hook 脚本未定义函数 parse(line)");
        }

        private static string LoadScript(HookConfig config)
        {
            if (!string.IsNullOrWhiteSpace(config.Script))
                return config.Script;

            if (!string.IsNullOrWhiteSpace(config.ScriptFile))
            {
                string path = config.ScriptFile;
                if (!Path.IsPathRooted(path))
                    path = Path.Combine(ConfigService.ConfigDir, path);
                if (!File.Exists(path))
                    throw new FileNotFoundException("Hook 脚本不存在：" + path);
                return File.ReadAllText(path);
            }

            throw new InvalidDataException("Hook 未配置 ScriptFile 或 Script");
        }

        /// <summary>
        /// 把一行控制台输出交给脚本解析。返回以 http(s) 开头的 URL；否则返回 null。
        /// </summary>
        public string Parse(string line)
        {
            if (!_hasParse) return null;
            try
            {
                JsValue result = _engine.Invoke("parse", line ?? "");
                if (result.IsUndefined() || result.IsNull()) return null;

                string url = result.AsString();
                if (string.IsNullOrWhiteSpace(url)) return null;
                url = url.Trim().TrimEnd('。', ',', ';', ')', ']');

                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return url;

                Debug.Print(_name + "[hook] 脚本返回非 URL 值：" + url);
                return null;
            }
            catch (Exception ex)
            {
                Debug.Print(_name + "[hook] parse 执行出错：" + ex.Message);
                return null;
            }
        }
    }
}
