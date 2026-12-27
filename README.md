# Codex 用量助手

[English](README.en.md) · [快速上手](QUICKSTART.md) · [安装与排错](docs/installation.md) · [隐私说明](docs/privacy.md) · [参与开发](CONTRIBUTING.md)

**[下载独立版](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-portable.zip)** · [下载轻量版](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-lite.zip) · [SHA-256 校验](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/SHA256SUMS) · [版本说明](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/tag/v3.2.1)

在 Windows 桌面查看 Codex 的剩余额度、Token 消耗和 API 等值费用。可以按账号、项目、会话和任务拆分用量，也能把实时速度放在屏幕角落。

**3.2.1** · Windows x64 · .NET 8 WPF · 简体中文 / English · [MIT 许可](LICENSE)

本项目是独立社区工具，与 OpenAI 无隶属关系。

![用量概览，使用模拟数据](docs/images/overview.png)

## 先试用，再决定是否连接

1. 选择独立版或轻量版，解压整个文件夹并运行 `CodexUsageMonitor.exe`。源码包需要先构建。
2. 在[首次启动界面](docs/images/welcome.png)选择简体中文或 English，点 **进入演示**，无需登录即可体验全部示例。演示数据包含 11 个额度周期、352 个会话和 10,648 笔虚构请求。这里所有截图都来自[模拟工作区](samples/README.md)。
3. 想看自己的用量时，先核对界面上检测到的程序路径，再点 **启用本机数据**。选择「偏好设置 → 常规 → 连接设置」可指定其他可信的 codex.exe。

| 版本 | 文件 | 适用情况 |
| --- | --- | --- |
| 独立版 | [`CodexUsageMonitor-3.2.1-win-x64-portable.zip`](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-portable.zip) | 自带运行时，推荐首次使用 |
| 轻量版 | [`CodexUsageMonitor-3.2.1-win-x64-lite.zip`](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/download/v3.2.1/CodexUsageMonitor-3.2.1-win-x64-lite.zip) | 电脑已安装 .NET 8 Desktop Runtime x64 |

也可以在解压目录中直接启动演示。

```powershell
.\CodexUsageMonitor.exe --demo
```

## 个性化设置

- **[外观](docs/images/appearance.png)**　选择字体，分别调整字号和主界面缩放。主题支持浅色、深色和跟随系统，可单独调整配色和风格。Windows 11 支持时可使用云母或亚克力背景，系统材质不可用时采用主题色渐变，高对比度模式使用纯色。
- **常规**　可选择登录 Windows 时启动，仅对当前 Windows 用户生效。
- **[数据与汇率](docs/images/rates.png)**　美元兑人民币可选择随包价格表、手动输入或联网获取欧洲央行参考汇率。切换汇率只影响人民币折算。
- **用量提醒**　集中管理剩余额度、每日金额和异常消耗提醒。

登录启动和联网汇率默认关闭。演示模式不改 Windows 启动项，汇率也使用离线模拟数据。[查看英文版概览](docs/images/overview-en.png)

## 能看到什么

| 页面 | 可以回答的问题 |
| --- | --- |
| [账号用量](docs/images/accounts.png) | 哪个账号先重置？哪些额度是旧快照？ |
| [额度监测](docs/images/monitor.png) | 按最近 15 分钟、1 小时或 3 小时的速度，还能用多久？ |
| 每日用量和会话明细 | 昨天哪段会话消耗最多？缓存输入占了多少？ |
| [项目成本](docs/images/projects.png) | 哪个项目花费最高？不同模型、推理档位和速度的单位成本怎样？ |
| [月度报告](docs/images/monthly.png) | 本月 API 等值和实际订阅支出的比例是多少？ |
| [计量历史](docs/images/jobs.png) | 同一个任务优化前后，时间、Token 和等值费用相差多少？ |

## 桌面悬浮窗

按 **Ctrl + M** 切换主窗和悬浮窗。可以设置贴边隐藏、悬停展开、全屏避让、透明度、大小及显示项。开启鼠标穿透后，单击托盘图标恢复操作。

| 实时监控 | 多账号 |
| --- | --- |
| ![实时监控示例](docs/images/mini.png) | ![多账号示例](docs/images/mini-accounts.png) |

![单行极简模式](docs/images/compact.png)

## 统计口径

- 账号额度由本机登录的 Codex 查询，可能包含其他设备或共享用量。其他账号卡片显示上次快照。助手不会切换账号或使用重置卡。
- Token 和费用只统计能从本机日志识别、去重并归属的记录。总量包含缓存输入，净量扣除缓存读取，推理计入输出。无价格的请求会标记为未定价。
- API 等值按[随包价格表](src/rates.json)估算，不能视作订阅扣款。剩余量和耗尽时间只作参考，样本不足时会等待更多数据。每 1% 对应的用量变化也受模型、缓存和使用方式影响。
- 项目按工作目录末级名称分组，同名目录会合并。默认隐藏标题和项目名。近 30 天的请求可回看，月报最多保存 24 个自然月的本机汇总，首次运行不能还原已经缺失的明细。

本机模式会读取会话日志，并通过 Codex 查询账号和额度，查询可能联网。所有导出和截图在分享前都应自行检查。详见[隐私说明](docs/privacy.md)。

## 从源码构建

在 Windows x64 安装 PowerShell 7 和 [global.json](global.json) 指定的 .NET 8 SDK，然后在源码根目录运行。

```powershell
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
pwsh -NoProfile -File ./scripts/package.ps1
```

NuGet 还原与审计可能联网。测试和界面预览只使用合成数据。两种 ZIP 和 SHA256SUMS 输出到 `artifacts/release/`。详细步骤见[贡献指南](CONTRIBUTING.md)。

[更新日志](CHANGELOG.md) · [安全问题反馈](SECURITY.md) · [第三方许可](THIRD-PARTY-NOTICES.txt)
