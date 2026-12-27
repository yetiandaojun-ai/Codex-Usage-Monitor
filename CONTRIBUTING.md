# Contributing / 参与开发

## From a clean checkout

Use Windows x64, PowerShell 7 and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) selected by [global.json](global.json). The project uses WPF and Windows Forms. The .NET Desktop Runtime alone cannot compile it. An interactive Windows desktop is recommended for UI checks. You can contribute without a Codex account.

```powershell
dotnet --version
pwsh -NoProfile -File ./scripts/check-source.ps1
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
.\artifacts\build\CodexUsageMonitor.exe --demo
```

The build restores [locked packages](src/packages.lock.json) with NuGet auditing. Internet access may be needed for restore and advisory data. Run `scripts/test.ps1` without `-NoBuild` to rebuild. To update package versions intentionally, review the NuGet metadata and notices, run `dotnet restore src/UsageDesk.csproj --force-evaluate` and review the lockfile diff. Do not bypass the audit to get a passing build.

## Test contract

Source files in [tests](tests/README.md) are compiled into the application for offline checks of the shipped binary. Each test run gets a fresh path under `artifacts/test/`.

| CLI | Expected behavior |
| --- | --- |
| `--verify <file.json>` | Runs synthetic accounting, scope, forecast, snapshot, alert, project, task, CLI and pricing tests. Success is exit 0 and JSON with tests=passed and mode=offline. |
| `--preview <prefix>` | Renders synthetic WPF views and tests navigation, exports and native window state. Check exit 0 and a fresh .ok.txt containing PASS. Failures write .error.txt when possible. |
| `--demo` | Opens an interactive, in-memory workspace with generated sessions. |
| `--verify-live <file.json>` | Explicit real-account diagnostic. Reads local data, can use the network, and writes private output. Never include it in a build or CI workflow. |

Use absolute output paths. The GUI executable is a Windows application. In PowerShell, use `Start-Process -Wait -PassThru` when you need its exit code. A second preview instance returns 2. Invalid arguments return 64. An unsuccessful check returns 1.

## Code map

| Area | Entry points |
| --- | --- |
| Startup and consent | [Program](src/Program.cs), [SetupView](src/SetupView.cs), [CliLocator](src/CliLocator.cs) |
| Data boundary | [UsageSource](src/UsageSource.cs), [SampleWorkspace](src/SampleWorkspace.cs), [Quota](src/Quota.cs) |
| Parsing and billing | [Journal](src/Journal.cs), [Ledger](src/Ledger.cs), [Totals](src/Totals.cs) |
| UI and refresh | [Dashboard](src/Dashboard.xaml.cs), [sync](src/Dashboard.Sync.cs), [Shell](src/Shell.cs) |
| Analytics | [MeterArchive](src/MeterArchive.cs), [MonthStore](src/MonthStore.cs), [ReportsView](src/ReportsView.cs) |

Keep per-request data separate from the account's shared quota. Check duplicated responses, unknown prices, expired periods, credential-free startup and small-window layout. Use samples for every screenshot. Exercise both interface languages and check a narrow window with enlarged text. Use local exchange-rate fixtures and a fake startup store in tests. Never write to the contributor’s sign-in settings or request live rates during checks. Avoid personal filenames in fixtures.

## Packages and checks

```powershell
pwsh -NoProfile -File ./scripts/package.ps1
```

This creates the portable and lite Windows ZIPs and a SHA256SUMS file under `artifacts/release/`. Each ZIP is extracted, compared against its bundle and tested. The portable archive includes the .NET runtime and its notices. Package creation is local.

[CI](.github/workflows/ci.yml) runs on pull requests, main pushes and manual dispatch. [Package checks](.github/workflows/release.yml) also run for version tags or manual dispatch. They only retain build artifacts, with no repository write permission or automatic release publication. A tag must match the project version, e.g. `v3.2.1`.

## Before a pull request

- Keep changes focused. Add a test covering the behavior.
- Review the staged file list. Exclude build output, exports, log files and personal configuration.
- Describe any changes to stored data or local network behavior. Use [private reporting](SECURITY.md) for security-sensitive findings.
- Confirm that screenshots contain only generated examples and that public links resolve.

## 中文快速说明

请使用 Windows x64、PowerShell 7 和 global.json 匹配的 SDK。上方三条构建、测试、打包命令均可在根目录运行。测试默认无需登录。涉及统计口径时请同时验证缓存、重复请求和未知价格。涉及界面时请验证中英文、深浅色、放大字号和窄窗口。联网汇率和登录启动的测试使用模拟数据，不应联网或更改真实启动项。公开资料请只使用演示数据。不要把真实对账命令加入自动化或提交任何测试输出。
