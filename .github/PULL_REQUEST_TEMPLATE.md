## 改动说明 · Summary

<!-- Describe the user-facing result and link a related issue when available. -->

## 验证 · Verification

<!-- List the checks you ran, your Windows version and any untested scenarios. -->

- [ ] 已运行适用的离线检查，或说明未运行的原因。I ran applicable offline checks or explained why I skipped them.
- [ ] 界面改动已检查明暗主题及窄窗口。I checked light, dark and narrow layouts for UI changes.
- [ ] 涉及数据的改动已说明读取、保存及导出范围。I documented any changes to data access, storage and exports.
- [ ] 提交和截图均已排除凭据、真实账号、会话数据及个人路径。I excluded credentials, real accounts, session data and personal paths from commits and screenshots.

```powershell
pwsh -NoProfile -File ./scripts/test.ps1 -IncludePreview
```
