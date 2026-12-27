# Codex 用量助手

[English](README.en.md) · [快速上手](QUICKSTART.md) · [安装与排错](docs/installation.md) · [隐私说明](docs/privacy.md) · [参与开发](CONTRIBUTING.md)

在 Windows 桌面查看 Codex 的剩余额度、Token 消耗和 API 等值费用。可以按账号、项目、会话和任务拆分用量，也能把实时速度放在屏幕角落。

**3.3.1 本地候选版** · Windows x64 · .NET 8 WPF · 简体中文 / English · [MIT 许可](LICENSE)

3.3.1 尚未上传或发布。下文介绍[本地候选版的变化](CHANGELOG.md)。下载和校验文件请以[公开发布页](https://github.com/yetiandaojun-ai/Codex-Usage-Monitor/releases/latest)标明的版本为准。

本项目是独立社区工具，与 OpenAI 无隶属关系。

![用量概览，使用模拟数据](docs/images/overview.png)

## 先试用，再决定是否连接

1. 选择独立版或轻量版，解压整个文件夹并运行 `CodexUsageMonitor.exe`。源码包需要先构建。
2. 在[首次启动界面](docs/images/welcome.png)选择简体中文或 English，点 **进入演示**，无需登录即可体验全部示例。演示数据包含 11 个额度周期、352 个会话和 10,648 笔虚构请求。这里所有截图都来自[模拟工作区](samples/README.md)。
3. 想看自己的记录时，核对数据目录后点 **仅查看本机历史**。要查询额度，请核对可信的 `codex.exe` 完整路径，点 **连接并同步**。程序迁移后可在「偏好设置 → 常规 → 连接设置」重新指定。

**从旧版升级**　先从托盘退出旧版并备份。3.3.0 和 3.3.1 在同一 `CODEX_HOME` 下沿用同一份档案，无需再次导入。从 3.2.1 直接升级时，首次启用该目录前，只有确认全部旧记录都属于它才勾选导入。详见[升级与排错](docs/installation.md)。

| 包名结尾 | 适用情况 |
| --- | --- |
| `win-x64-portable.zip` | 独立版自带运行时，推荐首次使用 |
| `win-x64-lite.zip` | 轻量版需安装 .NET 8 Desktop Runtime x64 |

也可以在解压目录中直接启动演示。

```powershell
.\CodexUsageMonitor.exe --demo
```

## 读懂剩余额度

同一个账号可能同时受短窗口和周窗口限制。比如 **5 小时剩余 0%，本周剩余 42%**，仍要等短窗口重置。两个百分比分别对应各自的限额，不能相加。看预测和重置时间时，请先核对窗口名称。

在「额度监测」查看各窗口的余额。同步模式下，任一窗口到期都会触发刷新。同步失败时，多账号悬浮窗会标明快照，仍按有效的短窗口限制估算。仅查看本机历史时，**F5** 复查本机日志，不查询账号额度。要启用同步，请打开「连接设置」。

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

- 账号额度可能包含其他设备的用量。等待登录确认或暂时无法核实身份时，旧账号的快照不能说明当前账号的余额。助手不会切换账号或使用重置卡。
- 本机请求按响应去重，归属有冲突时暂停相应的分账号统计和导出。从「每日用量」进入会话再转到「费用分析」时，会恢复先前选择的周期。导出前请核对账号、周期和时间范围。
- **F5** 会从头复查普通和压缩日志，大目录可能耗时较长。若状态栏提示读取失败，已有统计可能过时。
- 总 Token 包含缓存读取，净量扣除缓存读取，推理计入输出。API 等值按[随包价格表](src/rates.json)估算，缺价部分单列。加速档的 API 倍率不能直接换算为套餐额度或订阅扣款。
- 项目按工作目录末级名称分组，同名目录会合并。默认隐藏标题和项目名。近 30 天的请求可回看，月报最多保存 24 个自然月的本机汇总，首次运行不能还原已经缺失的明细。

仅查看历史也会读取会话日志并保存索引。同步额度会启动已确认的 Codex 程序，可能联网。分享前请检查导出与截图，详见[隐私说明](docs/privacy.md)。

## 从源码构建

在 Windows x64 安装 PowerShell 7 和 [global.json](global.json) 指定的 .NET 8 SDK，然后在源码根目录运行。

```powershell
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
```

NuGet 还原与审计可能联网。依赖已缓存时可加 `-Offline`。测试和界面预览使用合成数据。打包需本地 Git 标签匹配干净工作树，输出源码、独立版、轻量版和 `SHA256SUMS`。详细步骤见[贡献指南](CONTRIBUTING.md)。

[更新日志](CHANGELOG.md) · [安全问题反馈](SECURITY.md) · [第三方许可](THIRD-PARTY-NOTICES.txt)
