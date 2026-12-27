# Contributing / 参与开发

## From a clean checkout

Use Windows x64, PowerShell 7 and the [.NET SDK](https://dotnet.microsoft.com/download/dotnet/8.0) pinned to **8.0.424** in [global.json](global.json). Patch roll-forward is disabled so the SDK and linker match the dependency lock. The desktop runtime alone cannot compile WPF. Use an interactive desktop for previews. You can contribute without a Codex account.

```powershell
dotnet --version
pwsh -NoProfile -File ./scripts/check-source.ps1
pwsh -NoProfile -File ./scripts/test-release-inputs.ps1
pwsh -NoProfile -File ./scripts/build.ps1
pwsh -NoProfile -File ./scripts/test.ps1 -NoBuild -IncludePreview
.\artifacts\build\CodexUsageMonitor.exe --demo
```

These checks also work in the extracted source ZIP. By default, the build restores [locked packages](src/packages.lock.json) with NuGet auditing. Restore and advisory data may require network access. Run `scripts/test.ps1` without `-NoBuild` to rebuild. With the SDK and all required packages cached, add `-Offline` to `build.ps1`, `test.ps1` or `package.ps1`. This keeps locked restore, uses an empty local feed and skips the advisory check. CI still needs the online audit.

For intentional dependency changes, review the NuGet metadata and notices, run `dotnet restore src/UsageDesk.csproj --force-evaluate` and inspect the lockfile diff.

## Test contract

Top-level C# files in [tests](tests/README.md) are compiled into the application for offline checks of the shipped binary. Each test run gets a fresh path under `artifacts/test/`.

| CLI | Expected behavior |
| --- | --- |
| `--verify <file.json>` | Runs synthetic accounting, scope, forecast, snapshot, alert, project, task, CLI and pricing tests. Success is exit 0 and JSON with tests=passed and mode=offline. |
| `--preview <prefix>` | Renders synthetic WPF views and tests navigation, exports and native window state. Check exit 0 and a fresh .ok.txt containing PASS. Failures write .error.txt when possible. |
| `--demo` | Opens an interactive, in-memory workspace with generated sessions. |
| `--verify-live <file.json>` | Requires prior approval of the local profile and executable. Reads real usage, can use the network and writes private output. Never include it in a build or CI workflow. |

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

Use Git with a clean checkout at the local tag matching the project version. For this candidate `-Tag` defaults to `v3.3.1`. A source ZIP has no Git history and supports the build and test commands above.

```powershell
pwsh -NoProfile -File ./scripts/package.ps1 -Tag v3.3.1
```

The script exports the tagged commit, compares the source ZIP inventory with the tag, and builds and tests the extracted source. It checks the SDK, version and MSBuild `Compile` inputs against the source manifest. [The isolation test](scripts/test-release-inputs.ps1) exercises ignored backup and extra source files in a temporary fixture. Keep private data out of source folders even when Git ignores it.

After packaging, look under `artifacts/release/` for `CodexUsageMonitor-3.3.1-source.zip`, the `win-x64-portable` and `win-x64-lite` ZIPs and a three-entry `SHA256SUMS`. The script extracts both Windows packages, checks their contents and runs tests. The portable archive includes runtime notices.

[CI](.github/workflows/ci.yml) covers pull requests, main pushes and manual dispatch. [Package checks](.github/workflows/release.yml) require a matching version tag, including on manual dispatch. They verify three hashes and rebuild from the source ZIP with cached dependencies. They retain workflow artifacts without publishing a release.

## Before a pull request

- Keep changes focused. Add a test covering the behavior.
- Review the staged file list. Exclude build output, exports, log files and personal configuration.
- Describe any changes to stored data or local network behavior. Use [private reporting](SECURITY.md) for security-sensitive findings.
- Confirm that screenshots contain only generated examples and that public links resolve.

## 中文快速说明

在 Windows x64 安装 PowerShell 7 和 .NET SDK 8.0.424。源码 ZIP 解压后可执行上方检查、构建和测试命令。依赖已缓存时，构建、测试与打包脚本可加 `-Offline`。离线仍锁定依赖，跳过 NuGet 安全公告检查。

打包需要干净的 Git 工作树，当前提交须与本地 `v3.3.1` 标签一致。两个 Windows 包从核对过的源码 ZIP 构建。脚本只在本地生成三个 ZIP 与 `SHA256SUMS`。回归测试只用合成数据，真实对账命令和输出不得进入自动化或提交记录。
