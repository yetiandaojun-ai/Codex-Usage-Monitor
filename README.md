# Codex 用量助手

[English](README.en.md) · [快速上手](QUICKSTART.md) · [安装与排错](docs/installation.md) · [隐私说明](docs/privacy.md) · [更新日志](CHANGELOG.md)

在 Windows 桌面查看 **Codex 还剩多少额度、何时重置、哪些会话消耗最多**。支持本机 Token 统计、缓存命中率、API 等值估算和用量预测。

**[下载 4.0 Beta 2.1 · Windows x64](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v4.0.0-beta.2.1/Codex-Usage-4.0-beta2.1-win-x64.zip)**　[预发布说明与校验文件](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1)　[下载稳定版 3.4.0](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0)

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/v4-light.png">
  <img src="docs/images/v4-overview.png" alt="用量总览，显示周额度剩余、重置时间、今日用量和七天趋势。截图使用模拟数据。">
</picture>

*截图均为合成数据。社区开源工具，与 OpenAI 无隶属关系。*

## 选择版本

| 版本 | 适合谁 | 启动文件 |
| --- | --- | --- |
| [4.0 Beta 2.1 预发布版](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v4.0.0-beta.2.1) | 想试用 Rust 原生界面、按会话估算额度、合并子代理和双窗口预测。当前界面为简体中文 | `codex-usage.exe` |
| [3.4.0 稳定版](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.4.0) | 需要中英文界面、多账号管理、任务计量或导出。可选独立版和轻量版 | `CodexUsageMonitor.exe` |

两版独立使用。请把 4.0 解压到新的可写目录，保留旧版及其档案。4.0 会根据现有 Codex 日志建立自己的索引，不会导入 3.x 设置。

## 在 4.0 里查看用量

1. **先看本机用量。** 解压整个运行包并启动。首次建立索引后即可查看每日、每月和会话统计。后续启动先显示已保存的结果，再核对增量。按 `F5` 可手动刷新。
2. **按需开启在线查额。** 确认官方 Codex 客户端已登录，在「设置」开启在线查额。周额度和五小时额度按实际返回的窗口分别展示。进度条表示剩余量。
3. **查找消耗最多的会话。** 打开「会话用量」，选择「额度从高到低」。默认合并有明确父子关系的子代理，也可切换到「单独统计」。点击会话查看每轮消耗和可核对的请求数。

![按会话查看额度、Token 与 API 等值，使用合成数据](docs/images/v4-sessions.png)

| 想知道什么 | 在哪里看 |
| --- | --- |
| 这次对话消耗了多少额度 | [会话明细](docs/images/v4-session-detail.png) 列出每轮的估算值、覆盖笔数和分摊依据 |
| 还能用多久 | [用量预测](docs/images/v4-forecast.png) 分开估算剩余 Token 和近期耗尽时间，样本不足时给出原因 |
| 有没有短窗口已耗尽 | [迷你悬浮窗](docs/images/v4-mini-blocked.png) 优先提示已用尽的窗口和重置时间 |

## 这些数字怎么算

**余额**来自当前账号的在线读数或本机日志，界面标明来源和时间。**Token 和 API 等值**覆盖本机能核实的请求，可能包含多个账号。净用量扣除缓存读取，推理已包含在输出中。费用按内置参考价卡折算，实际付费以账单为准。

**会话消耗是估算值。** 例如两个会话在同一可比区间内各占一半权重，周额度从已用 30% 变为 31%，各自估算消耗 0.5 个百分点。分摊优先按 API 等值，缺价时按 Token。跨轮累计可超过 100%。读数不足时显示「—」，不代表没有消耗。

## 数据与开发

4.0 默认仅查看本机。会话页按需读取本地标题和父子关系。程序旁的 `data` 目录保存本地统计和偏好，未加密。不要分享该目录、账号文件、原始会话或带私人标题的截图。详见[数据边界](docs/privacy.md)。

[4.0 源码与构建说明](v4/README.md) · [3.4.0 使用说明](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/blob/v3.4.0/README.md) · [参与开发](CONTRIBUTING.md) · [报告问题](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/issues/new/choose) · [MIT 许可](LICENSE)
