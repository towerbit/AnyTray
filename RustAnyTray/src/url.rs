//! URL discovery: Console regex, Hook (embedded JavaScript), Fixed and None.

use crate::config::TrayConfig;
use anyhow::{anyhow, bail, Result};
use boa_engine::{Context, JsString, JsValue, Source};
use regex::Regex;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UrlSource {
    Console,
    Hook,
    Fixed,
    None,
}

struct JsHook {
    context: Context,
}

impl JsHook {
    fn new(script: &str, port: u16, app_id: &str) -> Result<Self> {
        let mut context = Context::default();
        context
            .global_object()
            .set(JsString::from("PORT"), i32::from(port), false, &mut context)
            .map_err(|e| anyhow!("注入 PORT 失败: {e}"))?;
        context
            .global_object()
            .set(
                JsString::from("APP_ID"),
                JsString::from(app_id),
                false,
                &mut context,
            )
            .map_err(|e| anyhow!("注入 APP_ID 失败: {e}"))?;
        context
            .eval(Source::from_bytes(script))
            .map_err(|e| anyhow!("Hook 脚本执行失败: {e}"))?;
        let parse = context
            .global_object()
            .get(JsString::from("parse"), &mut context)
            .map_err(|e| anyhow!("读取 Hook parse 函数失败: {e}"))?;
        if parse.is_undefined() || parse.is_null() {
            bail!("Hook 脚本未定义函数 parse(line)");
        }
        if parse.as_callable().is_none() {
            bail!("Hook 脚本中的 parse 不是函数");
        }
        Ok(Self { context })
    }

    fn parse(&mut self, line: &str) -> Option<String> {
        let result = {
            let root = self.context.global_object();
            let func = root
                .get(JsString::from("parse"), &mut self.context)
                .ok()?;
            let func = func.as_callable()?;
            func.call(
                &JsValue::undefined(),
                &[JsValue::from(JsString::from(line))],
                &mut self.context,
            )
            .ok()?
        };
        if result.is_undefined() || result.is_null() {
            return None;
        }
        let text = result
            .to_string(&mut self.context)
            .ok()?
            .to_std_string()
            .ok()?;
        normalize_url(&text)
    }
}

pub struct UrlResolver {
    source: UrlSource,
    regex: Option<Regex>,
    hook: Option<JsHook>,
    fixed: String,
    hook_timeout_ms: u64,
}

impl UrlResolver {
    pub fn new(cfg: &TrayConfig) -> Result<Self> {
        let svc = &cfg.app.service;
        let source = match svc.url_source.trim().to_ascii_lowercase().as_str() {
            "hook" => UrlSource::Hook,
            "fixed" => UrlSource::Fixed,
            "none" => UrlSource::None,
            _ => UrlSource::Console,
        };
        let mut regex = None;
        let mut hook = None;
        let mut fixed = String::new();

        match source {
            UrlSource::Console => {
                let pattern = if svc.url_regex.trim().is_empty() {
                    crate::config::DEFAULT_URL_REGEX.to_string()
                } else {
                    svc.url_regex.clone()
                };
                regex = Some(
                    Regex::new(&pattern)
                        .map_err(|e| anyhow!("Service.UrlRegex 正则无效: {e}"))?,
                );
            }
            UrlSource::Hook => {
                let script = if !svc.url_hook.script.trim().is_empty() {
                    svc.url_hook.script.clone()
                } else {
                    std::fs::read_to_string(cfg.resolve(&svc.url_hook.script_file))
                        .map_err(|e| anyhow!("读取 Hook 脚本失败: {e}"))?
                };
                hook = Some(JsHook::new(&script, svc.port, &cfg.app_id())?);
            }
            UrlSource::Fixed => {
                fixed = cfg.replace_port(&svc.url_fixed);
                match normalize_url(&fixed) {
                    Some(url) => fixed = url,
                    None => bail!("Service.UrlFixed 不是有效的 http(s) URL: {fixed}"),
                }
            }
            UrlSource::None => {}
        }

        Ok(Self {
            source,
            regex,
            hook,
            fixed,
            hook_timeout_ms: svc.url_hook.timeout_ms,
        })
    }

    pub fn source(&self) -> UrlSource {
        self.source
    }

    pub fn hook_timeout_ms(&self) -> u64 {
        self.hook_timeout_ms
    }

    /// Fixed mode has an URL available immediately; other modes wait for output.
    pub fn immediate_url(&self) -> Option<String> {
        if self.source == UrlSource::Fixed {
            Some(self.fixed.clone())
        } else {
            None
        }
    }

    /// Feed one line of stdout. Returns a normalized URL when discovered.
    pub fn feed(&mut self, line: &str) -> Option<String> {
        match self.source {
            UrlSource::Console => self
                .regex
                .as_ref()
                .and_then(|re| re.find(line).and_then(|m| normalize_url(m.as_str()))),
            UrlSource::Hook => self.hook.as_mut().and_then(|h| h.parse(line)),
            UrlSource::Fixed | UrlSource::None => None,
        }
    }
}

pub fn normalize_url(raw: &str) -> Option<String> {
    let s = raw.trim().trim_end_matches(|c| {
        matches!(c, '。' | '.' | ',' | ';' | ')' | ']' | '"' | '\'')
    });
    let lower = s.to_ascii_lowercase();
    if lower.starts_with("http://") || lower.starts_with("https://") {
        Some(s.to_string())
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalize_trims_punctuation() {
        assert_eq!(
            normalize_url("http://127.0.0.1:8080/?token=a)."),
            Some("http://127.0.0.1:8080/?token=a".into())
        );
        assert_eq!(normalize_url("not a url"), None);
    }

    #[test]
    fn hook_script_matches_antray_js_contract() {
        let script = r#"
            function parse(line) {
                var m = line.match(/https?:\/\/[^\s]+\?token=[^\s&]+/);
                if (m) return m[0].replace(/[.,;)\]]+$/, '');
                return null;
            }
        "#;
        let mut hook = JsHook::new(script, 53080, "anytray-dsh").unwrap();
        assert_eq!(
            hook.parse("listen http://127.0.0.1:53080/?token=abc123 done"),
            Some("http://127.0.0.1:53080/?token=abc123".into())
        );
        assert_eq!(hook.parse("nothing here"), None);
    }

    #[test]
    fn hook_keeps_globals_and_injects_port() {
        let script = r#"
            var cached = null;
            function parse(line) {
                var m = line.match(/token[=:]\s*([a-zA-Z0-9_-]+)/);
                if (m) cached = m[1];
                if (cached && line.indexOf('READY') >= 0)
                    return 'http://127.0.0.1:' + PORT + '/?token=' + cached;
                return null;
            }
        "#;
        let mut hook = JsHook::new(script, 53080, "demo").unwrap();
        assert_eq!(hook.parse("token=xyz"), None);
        assert_eq!(
            hook.parse("READY"),
            Some("http://127.0.0.1:53080/?token=xyz".into())
        );
    }
}
