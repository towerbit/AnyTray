-- AnyTray URL 解析 Hook 示例（dsh）—— 由内嵌 MoonSharp Lua 引擎执行。
--
-- 约定：定义函数 parse(line)，参数是服务控制台输出的一行；
-- 解析出 URL 就返回以 http:// 或 https:// 开头的字符串，否则返回 nil。
-- 引擎实例长期复用，可用全局变量跨行保存状态。
--
-- 引擎注入的全局：
--   PORT    服务端口（数字）
--   APP_ID  应用 id（字符串）
--
-- 配置示例（appsettings.json）：
--   "UrlSource": "Hook",
--   "UrlHook": {
--     "ScriptFile": "hooks/dsh_url.lua",
--     "TimeoutMs": 15000
--   }

-- dsh 启动时会打印形如 http://127.0.0.1:53080/?token=xxxx 的地址
function parse(line)
    local url = line:match('https?://%S+%?token=[^%s&]+')
    if url then
        return (url:gsub('[.,;%)%]]+$', ''))
    end
    return nil
end

-- —— 跨行拼接示例（若控制台只打印 token）——
-- local cachedToken = nil
-- function parse(line)
--     local t = line:match('token[=:]%s*([%w_%-]+)')
--     if t then cachedToken = t end
--     if cachedToken and line:find('READY', 1, true) then
--         return 'http://127.0.0.1:' .. PORT .. '/?token=' .. cachedToken
--     end
--     return nil
-- end
