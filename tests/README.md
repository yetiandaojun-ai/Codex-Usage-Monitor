# Offline checks

Run `pwsh -NoProfile -File ./scripts/test.ps1 -IncludePreview` from the repository root on Windows x64. This builds the app and uses fresh output folders. Add `-Offline` to restore from cached dependencies without a NuGet advisory check. A desktop session is needed to render WPF.

- [OfflineSuite](OfflineSuite.cs) checks accounting, attribution, delayed requests, partial writes, compressed mirrors, archive calendars and forecasts. Compare response IDs across cold, incremental and deep scans in addition to checking totals.
- [ProtocolTests](ProtocolTests.cs) replay account and quota messages through an in-memory channel. They cover interleaved notifications, old and current formats, identity changes, expired windows, blocked reads and writes, timeout and cancellation.
- [Preview](Preview.cs) checks user flows such as switching periods and comparing tasks. It also verifies native window behavior on its own off-screen test window. It uses [generated data](../src/SampleWorkspace.cs).
- The PowerShell test runner verifies both the success path and an intentionally blocked screenshot target, which must return exit code 1.
- The offline entry points never enable the local profile. Do not add any dependency on an installed Codex client or the current user's account.
- [Release input checks](../scripts/test-release-inputs.ps1) verify that nested test backups are excluded and unexpected compiler inputs are rejected.

## Manual checks / 人工复核

Use the demo to check Narrator with Left, Right, Home and End on both charts. Compare time, units and missing readings with what the chart shows. Check maximized and full-screen windows separately on a second display and with an auto-hidden taskbar. Automated layout checks cannot establish speech output or hardware behavior.

在演示模式用讲述人核对趋势图与额度图的选中点。检查副屏和自动隐藏任务栏下的普通最大化、全屏及退出全屏。合成测试还应覆盖切换数据目录、旧档导入、设置锁定、账本重建、保存中换号、跨月时区变化及超过十分钟的迟到请求。仅提交模拟样本。

For billing regressions, use an explicit synthetic timestamp and the embedded price fixture. Avoid editing the active rate card. See the [contribution guide](../CONTRIBUTING.md) for details.
