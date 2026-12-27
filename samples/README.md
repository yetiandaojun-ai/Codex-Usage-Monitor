# Synthetic workspace / 模拟工作区

Use `CodexUsageMonitor.exe --demo` to explore the dashboard without signing in.
For automated screenshots, run `CodexUsageMonitor.exe --preview <output-prefix>`
with an absolute file prefix inside a writable folder.

The fixture lives in [SampleWorkspace.cs](../src/SampleWorkspace.cs). It
constructs the example in memory, with no external log files, account IDs,
credentials, project directories or conversation content. The generator takes
a Unix timestamp in seconds. With the same timestamp it produces the same
ordered requests and quota readings. Calendar views group those requests by
the local time zone.

The sample includes 11 periods across Pro 200, Pro 100 and one unlabeled
period. Each contains 968 requests in 32 sessions. The active week shows 58%
used after 72 hours. The last 15 minutes include 36 requests and a two-point
change. This can demonstrate pace. Estimating remaining tokens needs a
longer sample if usage has changed by fewer than three percentage points.
Usage, quota changes and project names are fictional. The dashboard computes
the API equivalent from the generated token counts using its regular pricing
logic. These examples cannot establish actual plan limits or account costs.

## 中文

运行 `CodexUsageMonitor.exe --demo` 即可体验演示，无需登录。
自动生成预览时，运行 `CodexUsageMonitor.exe --preview <输出前缀>`，
将前缀指定为可写目录中的绝对文件路径。

[模拟数据生成器](../src/SampleWorkspace.cs) 仅在内存中构造数据。
给定相同的 Unix 秒数，生成的请求与额度记录保持一致。
日期分组使用本地时区，跨日和跨月的展示结果可能随运行时间与时区而变化。

演示包含 11 个周期，每个周期有 32 个会话、968 笔请求。当前模拟套餐为
Pro 200，周额度已使用 58%。模拟数据也包括 Pro 100、未标注套餐、
长上下文请求、加速请求、主会话和子代理。费用按模拟请求的 Token
构成与软件内的计价逻辑计算。最后 15 分钟的 36 笔请求对应 2 个百分点的变化。
估算剩余 Token 至少需要 3 个百分点，可能用到更早的同段样本。
这些示例不能用来推断实际套餐额度或账单。
