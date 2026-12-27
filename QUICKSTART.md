# Codex Usage Monitor 3.3.0

Windows x64 · 非 OpenAI 官方应用 · Independent community tool

将独立版或轻量版完整解压，运行 **CodexUsageMonitor.exe**。可选简体中文或 English。

| 选择 / Choice | 会发生什么 / What happens |
| --- | --- |
| 进入演示 · Try demo | 内存模拟数据，无需登录。Generated data, no sign-in. |
| 仅查看本机历史 · Local history only | 读取已确认目录的记录并保存索引，不启动 Codex。Index logs in the approved folder without launching Codex. |
| 连接并同步 · Connect and sync | 另需确认可信的 `codex.exe` 完整路径，查询账号和额度可能联网。Also approve the full path to a trusted CLI. Account and quota checks may go online. |

**升级时**　每个 `CODEX_HOME` 单独授权。旧档案仅在首次勾选确认后导入。来源混杂或不明时请跳过。可到「偏好设置 → 常规 → 连接设置」更换程序或切换为仅查看历史。

**常用操作**　按 **Ctrl + M** 切换悬浮窗，单击托盘图标撤销鼠标穿透。**F5** 深度复查日志，**Ctrl + F** 搜索会话，**Esc** 返回。API 等值与剩余预测仅供参考。

Extract the entire Windows package, start **CodexUsageMonitor.exe** and choose a language. Each `CODEX_HOME` needs separate approval. On first use, import older records only if they all belong to this folder. To change mode or CLI path, open **General → Connection settings**.

Use **Ctrl + M** to toggle the floating window. Click the tray icon to cancel click-through. Press **F5** to reread local logs, **Ctrl + F** to find a session and **Esc** to go back. API equivalents and forecasts are estimates.

[安装与排错 · Installation](docs/installation.md) · [隐私说明 · Privacy](docs/privacy.md) · [MIT](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.txt)
