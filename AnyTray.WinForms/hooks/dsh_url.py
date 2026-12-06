#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
AnyTray URL 解析 Hook 示例（dsh）。

作为长驻过滤器运行：从 stdin 逐行读取 dsh 服务的控制台输出，
一旦识别到带 token 的 URL，就把它打印到 stdout 并立即 flush。
AnyTray 读到第一个 http(s):// 行即用它打开前台界面，随后关闭本脚本进程。

可用环境变量：
  ANYTRAY_PORT   服务端口
  ANYTRAY_APP_ID 应用 id

用法（在 appsettings.json 中）：
  "UrlSource": "Hook",
  "UrlHook": {
    "FileName": "python",
    "Arguments": "\"hooks/dsh_url.py\"",
    "TimeoutMs": 15000
  }
"""
import os
import re
import sys


def main():
    port = os.environ.get("ANYTRAY_PORT", "53080")

    # dsh 启动时会打印形如 http://127.0.0.1:53080/?token=xxxx 的地址
    # 这里用正则提取；如需拼接，可自行组合 port / token 等片段
    pattern = re.compile(r"https?://[^\s]+\?token=[^\s&]+")

    for line in sys.stdin:
        m = pattern.search(line)
        if m:
            url = m.group(0).rstrip(".,;)]")
            # 如果控制台只给了 token，也可自行拼接，例如：
            # url = "http://127.0.0.1:%s/?token=%s" % (port, token)
            print(url, flush=True)
            break


if __name__ == "__main__":
    main()
