# Offline checks

Run `pwsh -NoProfile -File ./scripts/test.ps1 -IncludePreview` from the repository root on Windows x64. This builds the app and uses fresh output folders. A desktop session is needed to render WPF.

- [OfflineSuite](OfflineSuite.cs) runs the domain checks, fixture accounting, CLI discovery in fake directories, duplicate suppression, partial writes and compressed session files.
- [Preview](Preview.cs) checks user flows such as switching periods and comparing tasks. It also verifies native window behavior on its own off-screen test window. It uses [generated data](../src/SampleWorkspace.cs).
- The PowerShell test runner verifies both the success path and an intentionally blocked screenshot target, which must return exit code 1.
- The offline entry points never enable the local profile. Do not add any dependency on an installed Codex client or the current user's account.

For billing regressions, use an explicit synthetic timestamp and the embedded price fixture. Avoid editing the active rate card. See the [contribution guide](../CONTRIBUTING.md) for details.
