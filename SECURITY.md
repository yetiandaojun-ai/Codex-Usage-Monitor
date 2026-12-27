# Security and privacy reports / 安全与隐私反馈

Please report issues involving private data exposure, unexpected program execution or unsafe package contents privately. If the repository's **Security** tab offers **Report a vulnerability**, use it. If private reporting is unavailable, ask for a private contact channel with a brief, non-sensitive message. Do not post technical details or personal data in a public issue.

Include the version, Windows build, package type, affected mode and the smallest synthetic reproduction you can provide. Describe the observed behavior and the expected boundary. A safe reproduction with `--demo` is particularly useful.

Never send authentication files, tokens, unredacted screenshots, session logs, account databases, credentials or `--verify-live` output. Inspect paths and identifiers in exception messages. If you exposed a credential, follow your provider's revocation process.

**Scope.** The current 3.2 source and package scripts are the maintenance target. The tool is independent of OpenAI. For Codex service issues, use the provider's support channel. See [Privacy](docs/privacy.md) for how this application handles data.

---

涉及隐私泄露、程序异常执行或安装包安全的问题，请优先通过仓库 Security 页提供的私密漏洞报告功能联系维护者。若暂未启用，请只公开请求一个私密联系方式，不要公开技术细节。请提供版本、Windows 版本、运行模式和最小模拟复现步骤。

不要附上登录文件、密钥、会话日志、账号数据库、真实用量截图或对账输出。提交错误信息前请检查路径与个人标识。
