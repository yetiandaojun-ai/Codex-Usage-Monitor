using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace UsageDesk;
public partial class Dashboard
{
    int jobScope, jobPage;
    string? jobA, jobB;
    string JobOwner(Measurement m) => m.Account == 0 ? T("旧记录", "Legacy") : accounts.Find(m.Account)?.Name ?? T($"账号 {m.Account:00}", $"Account {m.Account:00}");
    string JobCash(JobNumbers v) => v.Unpriced > 0 && v.Calls == v.Unpriced ? T("待定价", "Unpriced") : USD(v.Cash) + (v.Unpriced > 0 ? "*" : "");
    static long SecondsOf(Measurement m) => Math.Max(0, m.End - m.Start);
    string JobSpan(Measurement m) => $"{m.Start.Local():MM/dd HH:mm:ss}  —  " + (m.Running ? T("现在", "Now") :
        Math.Max(m.Start, m.End - 1).Local().ToString(m.Start.Local().Date == Math.Max(m.Start, m.End - 1).Local().Date ? "HH:mm:ss" : "MM/dd HH:mm:ss"));
    string JobChange(JobResult j)
    {
        string Detail(JobNumbers n) => T($"{N(n.Calls)} 笔 / {N(n.All)} Token / {JobCash(n)}",
            $"{N(n.Calls)} requests / {N(n.All)} tokens / {JobCash(n)}");
        if (j.Candidate != null)
            return T("价格表已变更或旧价格不明。保留原记录，暂停比较。", "Rates changed or could not be verified. Saved values retained. Comparison paused.") +
                "\n" + Detail(j.Values) + " → " + Detail(j.Candidate);
        return j.Previous != null ? T("重核前后  ", "Before and after verification  ") + Detail(j.Previous) + " → " + Detail(j.Values) : "";
    }
    string JobInfo(JobResult j) => j.Meter.Title + "\n" + JobOwner(j.Meter) + " · " + PlanLabel(j.Meter.Plan) + " · " + j.DisplayReason + "\n" +
        JobSpan(j.Meter) + (JobChange(j) is { Length: > 0 } change ? "\n" + change : "");
    void NameJob(Measurement? selected = null)
    {
        var dlg = SessionPopup(selected == null ? T("新建计量", "New task") : T("命名任务", "Name task"));
        var input = new TextBox
        {
            Text = selected?.Label ?? "",
            MaxLength = 36,
            Background = B(Clear),
            BorderThickness = new Thickness(0),
            Foreground = B(Ink),
            CaretBrush = B(Ink),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 14 * UiStyle.TextScale,
            MinHeight = 36
        };
        AutomationProperties.SetName(input, T("任务名称", "Task name"));
        var inputFrame = Box(Pad(input, 10, 0, 10), Card, 9, 0, Line);
        input.GotKeyboardFocus += (_, _) => inputFrame.BorderBrush = B(Purple);
        input.LostKeyboardFocus += (_, _) => inputFrame.BorderBrush = B(Line);
        var startAccount = accountId;
        var initial = Active();
        var note = AccountNote(T("名称仅保存在本机。留空时使用计量开始时间。", "Names stay on this device. Leave blank to use the start time."));
        var save = ActionButton(selected == null ? T("开始计量", "Start tracking") : T("保存", "Save"), () =>
        {
            if (selected == null && (initial == null || !initial.Same(Active()) || startAccount != accountId ||
                prefs.Spot is { Running: true } || !CanTrack(Active())))
            {
                note.Text = T("账号或计量状态已变更，请关闭后重新打开。", "The account or task changed. Reopen this dialog.");
                note.Foreground = B(Warm);
                return;
            }
            if (input.Text.Any(char.IsControl))
            {
                note.Text = T("名称中不能含有控制字符", "Names cannot contain control characters.");
                note.Foreground = B(Warm);
                return;
            }
            dlg.DialogResult = true;
        }, selected == null ? "play" : "check", true);
        save.IsDefault = true;
        var panel = Stack(Row(Box(Icon(selected == null ? "play" : "edit", Purple, 17), Tint, 8, 8), Pad(Txt(dlg.Title, 17, Ink, true), 10)),
            Pad(AccountNote(selected == null ? T("统计本机当前账号本轮所有会话，含子代理。切换账号或额度周期后会自动结束并归档。", "Tracks this account’s local sessions and subagents. Changing accounts or cycles ends and archives the task.") :
                JobSpan(selected) + "  ·  " + JobOwner(selected)), 0, 12),
            Pad(Txt(T("任务名称", "Task name"), 13, Ink, true), 0, 15, 0, 7), inputFrame, Pad(note, 0, 9), Pad(Col("* a a", new Grid(), ActionButton(T("取消", "Cancel"), () => dlg.DialogResult = false), Pad(save, 9)), 0, 18));
        panel.Width = 428 * Math.Max(1, UiStyle.TextScale);
        dlg.Content = Pad(panel, 21, 18, 21, 18);
        dlg.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (dlg.ShowDialog() != true)
            return;
        var value = input.Text.Trim();
        if (selected == null)
        {
            OpenMeasurement(true, value);
            return;
        }
        if (prefs.Spot is { } spot && spot.Id == selected.Id)
            prefs.Spot = spot with
            {
                Label = value
            };
        var at = prefs.Jobs.FindIndex(j => j.Meter.Id == selected.Id);
        if (at >= 0)
        {
            var j = prefs.Jobs[at];
            prefs.Jobs[at] = j with
            {
                Meter = j.Meter with
                {
                    Label = value
                }
            };
        }
        if (Save())
            Notify(T("任务名称已保存", "Task name saved."));
        Render(false);
    }
    void JobsToolbar()
    {
        var scope = Switcher(new[] { T("全部任务", "All tasks"), T("当前账号", "Current account") }, jobScope, i =>
        {
            if (i == jobScope)
                return;
            jobScope = i;
            jobPage = 0;
            jobA = jobB = null;
            Render(true);
        });
        var run = prefs.Spot is { Running: true };
        var action = run ? ActionButton(T("停止并归档", "Stop and save"), () =>
        {
            if (prefs.Spot is not { Running: true } m)
                return;
            if (CurrentMeasurement != null)
            {
                StopMeasurement();
                return;
            }
            EndJob(m, Now, "已停止");
            Save();
            Sidebar();
            Render(true);
        }, "check") : ActionButton(T("新建计量", "New task"), () => NameJob(), "play", true);
        action.IsEnabled = ready && (run || CanTrack(Active()));
        container.Child = Pad(Col("a * a", scope, new Grid(), action), 22, 13, 22, 13);
    }
    void CompareJob(string id)
    {
        if (jobA == id)
        {
            jobA = jobB;
            jobB = null;
        }
        else if (jobB == id)
            jobB = null;
        else if (jobA == null)
            jobA = id;
        else
            jobB = id;
        Render(true);
    }
    FrameworkElement JobComparison(JobResult a, JobResult? b)
    {
        var clear = ActionButton(T("清空", "Clear"), () => { jobA = jobB = null; Render(true); });
        if (JobBlocked(a) || b != null && JobBlocked(b))
        {
            var note = AccountNote(T("已保留所选任务，核验完成后自动恢复对比。", "Selection saved. Comparison resumes after verification."), Warm);
            return PanelCard(Col("* a", note, Pad(clear, 8)), 13);
        }
        if (b == null)
        {
            var msg = Col("a * a", Chip("A"), Pad(Tip(Txt(a.Meter.Title, 13.5, Ink, true), JobInfo(a)), 9, 0, 12),
                Row(Txt(T("再选一项，比较两次计量", "Choose another task to compare"), 12.5, Sub), Pad(Tool("close", T("取消选择", "Deselect"), () => CompareJob(a.Meter.Id)), 12)));
            return PanelCard(msg, 13);
        }
        var swap = Tool("swap", T("交换 A 和 B", "Swap A and B"), () => { (jobA, jobB) = (jobB, jobA); Render(false); });
        var head = Col("* a", Row(Txt(T("任务对比", "Task comparison"), 16, Ink, true), Pad(Chip("B − A", Purple, Tint), 10)), Row(swap, Pad(clear, 8)));
        const string spec = "1.62* .95* .93* .94* 1.05*";
        var titles = Col(spec, Txt(T("任务", "Task"), 12, Sub), End(Txt(T("时长", "Duration"), 12, Sub)), End(Txt(T("总 Token", "Total tokens"), 12, Sub)), End(Txt(T("净 Token", "Net tokens"), 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, Sub)));
        FrameworkElement Item(JobResult j, bool second)
        {
            var tag = second ? Chip("B", Teal, Aqua) : Chip("A");
            var v = j.Values;
            var name = Tip(Pad(Txt(j.Meter.Title, 13, Ink, true), 8, 0, 8), JobInfo(j));
            var row = Col(spec, Col("a *", tag, name), End(Txt(j.Meter.Elapsed(Now), 13, Ink)),
                    End(Txt(Num(v.All), 13, Ink, true)), End(Txt(Num(v.Net), 13, Ink)), End(Txt(JobCash(v), 13, Ink, true)));
            row.MinHeight = 43;
            return Pad(row, 6, 0, 6);
        }
        string Sign(decimal n) => n < 0 ? "−" : n > 0 ? "+" : "";
        TextBlock Delta(long n, bool time = false)
        {
            long elapsed = Math.Abs(n);
            string duration = $"{elapsed / 3600:00}:{elapsed / 60 % 60:00}:{elapsed % 60:00}";
            return End(Txt(Sign(n) + (time ? duration : Num(elapsed)), 12.5, n < 0 ? Teal : n > 0 ? Warm : Sub, true));
        }
        var delta = b.Values.Cash - a.Values.Cash;
        bool priced = a.Values.Unpriced == 0 && b.Values.Unpriced == 0;
        var money = priced ? Sign(delta) + USD(Math.Abs(delta)) : "—";
        var diffs = Col(spec, Txt(T("差额", "Difference"), 12.5, Sub, true), Delta(SecondsOf(b.Meter) - SecondsOf(a.Meter), true),
            Delta(b.Values.All - a.Values.All), Delta(b.Values.Net - a.Values.Net), End(Txt(money, 12.5, !priced || delta == 0 ? Sub : delta < 0 ? Teal : Warm, true)));
        var panel = Stack(head, HeadRow(titles), Item(a, false), Divider(), Item(b, true), Divider(), Pad(diffs, 6, 10, 6));
        if (!priced)
            panel.Children.Add(Pad(AccountNote(T("含未定价请求，不比较金额。", "Some requests have no rate, so the cost difference is unavailable."), Warm), 6, 8));
        return PanelCard(panel, 16);
    }
    FrameworkElement RunningJob(Measurement m)
    {
        var partial = JobPending(m, Now);
        var values = JobNumbers.From(Totals.Sum(JobEntries(m, Now), tariff, Now, 0));
        measureDuration = Txt(T("计量中  ·  ", "Running  ·  ") + m.Elapsed(Now), 12.5, Teal, true);
        var status = Mid(Box(measureDuration, Aqua, 7, 6));
        var open = ActionButton(T("查看实时用量", "View live"), () => OpenMeasurement(), "arrow");
        open.IsEnabled = CurrentMeasurement != null;
        var name = Col("* a", Tip(Txt(m.Title, 15, Ink, true), m.Title), Tool("edit", T("命名当前任务", "Name this task"), () => NameJob(m)));
        var head = Col("a * a", status, Pad(name, 12, 0, 12), open);
        string requestUnit = values.Calls == 1 ? "request" : "requests";
        string tokenUnit = values.All == 1 ? "token" : "tokens";
        string info = partial ? T("归属冲突或日志不完整", "Account conflict or incomplete logs") :
            T($"{N(values.Calls)} 次请求    {Num(values.All)} Token    {JobCash(values)}",
                $"{N(values.Calls)} {requestUnit}    {Num(values.All)} {tokenUnit}    {JobCash(values)}");
        var desc = Col("* a", Txt(JobOwner(m) + "  ·  " + T(DateLabel(m.Start) + " 起", "Since " + DateLabel(m.Start)), 12.5, Sub), End(Txt(info, 13, Purple, true)));
        return PanelCard(Stack(head, Pad(desc, 0, 12)), 16);
    }
    UIElement JobsView()
    {
        exportList = new();
        stats = new();
        var items = prefs.Jobs.Where(j => jobScope == 0 || accountId > 0 && j.Meter.Account == accountId).OrderByDescending(j => j.Meter.Start).ToList();
        var main = Stack();
        if (prefs.Spot is { Running: true } m && (jobScope == 0 || accountId > 0 && m.Account == accountId))
            main.Children.Add(Pad(RunningJob(m), 0, 0, 0, 16));
        // Preserve selections through batch rechecks. Only remove tasks
        // that are missing, outside the selected scope or no longer valid.
        long now = Now;
        JobResult? Lookup(string? id) => items.FirstOrDefault(j => j.Meter.Id == id &&
            (!ready || !accounts.IsAvailable || accounts.SaveFailed || !JobWindowConflict(j.Meter, now)));
        var a = Lookup(jobA);
        var b = Lookup(jobB);
        if (a == null)
        {
            a = b;
            b = null;
        }
        jobA = a?.Meter.Id;
        jobB = b?.Meter.Id;
        if (a != null)
            main.Children.Add(Pad(JobComparison(a, b), 0, 0, 0, 16));
        var list = Stack();
        const int size = 7;
        var pager = Pager(items.Count, ref jobPage, i => { jobPage = i; Render(); }, size);
        var title = Row(Txt(T("已归档任务", "Archived tasks"), 16, Ink, true), Pad(Chip(N(items.Count) + T(" 个", ""), Sub, Light), 9));
        list.Children.Add(Col("* a", title, pager));
        const string cols = "1.9* 1.08* .95* 1.03* 1.09*";
        if (items.Count > 0)
        {
            var headers = Col(cols, Txt(T("任务 / 开始时间", "Task / Start time"), 12, Sub), Txt(T("账号", "Account"), 12, Sub), End(Txt(T("时长", "Duration"), 12, Sub)), End(Txt(T("总 Token", "Total tokens"), 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, Sub)));
            list.Children.Add(HeadRow(Col("* 96", headers, End(Txt(T("对比", "Compare"), 12, Sub)))));
        }
        else
        {
            list.Children.Add(Pad(Empty(jobScope == 1 && accountId == 0 ? T("请先同步登录账号。", "Sync the signed-in account first.") : T("暂无归档任务。停止计量后会自动保留结果。", "No saved tasks yet. Stop tracking to save a task.")), 0, 16));
        }
        int rowIndex = 0;
        foreach (var j in items.Skip(jobPage * size).Take(size))
        {
            var item = j.Meter;
            var v = j.Values;
            bool blocked = JobBlocked(j);
            var stamp = j.Original == null && j.Candidate == null ? "" : T("已重核 · ", "Rechecked · ");
            var task = Mid(Stack(Txt(item.Title, 13, Ink, true), Pad(Txt(stamp + DateLabel(item.Start), 12, stamp == "" ? Sub : Purple), 0, 5)));
            var login = Mid(Stack(Txt(JobOwner(item), 12.5), Pad(Txt(PlanLabel(item.Plan), 12, Sub), 0, 5)));
            var row = Col(cols, Pad(task, 0, 0, 8), Pad(login, 0, 0, 5), End(Txt(item.Elapsed(Now), 12.5)),
                End(Txt(blocked ? T("待确认", "Pending") : Num(v.All), 13, blocked ? Warm : Ink, true)), End(Txt(blocked ? "—" : JobCash(v), 13, Ink, true)));
            var open = FullRow(row, () => JobDetail(j), JobInfo(j) + T("\n点击查看详情、修改名称或导出明细", "\nView details, rename or export"), 64);
            open.Padding = Sp(6, 0, 6);
            string mark = jobA == item.Id ? "A" : jobB == item.Id ? "B" : "";
            var compare = ButtonEl(Txt(mark == "" ? (jobB != null ? T("替换 B", "Use as B") : T("对比", "Compare")) : mark + "  ×", 12.5, mark == "B" ? Teal : Purple, true),
                () => CompareJob(item.Id), mark == "" ? T("加入任务对比", "Add to comparison") : T("移出任务对比", "Remove from comparison"), mark == "" ? Light : mark == "B" ? Aqua : Tint, 5, 5);
            compare.MinWidth = 72;
            compare.MinHeight = 31;
            compare.IsEnabled = !blocked || mark != "";
            if (rowIndex++ > 0)
                list.Children.Add(Divider());
            list.Children.Add(Col("* 96", open, Pad(Mid(End(compare)), 0, 0, 6)));
        }
        main.Children.Add(PanelCard(list, 16));
        main.Children.Add(Pad(AccountNote(T("点任务行查看详情、改名或导出。选择两项对比用量、时长与费用。计量包含所选账号在本机该周期内的所有会话和子代理。", "Select a task to view, rename or export it. Compare two tasks by duration, tokens and cost. Tracking includes all local sessions and subagents for that account and cycle.")), 2, 10, 2, 8));
        return main;
    }
    readonly record struct JobExportState(JobVersion Version, int Account, long Login, long Epoch, Limit? Current, Tariff Prices);
    JobExportState JobExportContext() => new(CurrentJobVersion, accountId, loginVersion, connectionEpoch, live, tariff);
    bool CheckJobExport(JobResult job, JobExportState expected, List<Entry> shown, out List<Entry> verified)
    {
        verified = new();
        if (!JobConnectionReady || JobExportContext() != expected || shown.Count == 0 ||
            prefs.Jobs.FirstOrDefault(j => j.Meter.Id == job.Meter.Id) != job)
            return false;
        if (!MatchJobRows(job, shown, out var fresh) ||
            JobExportContext() != expected || source.LoginVersion() != loginVersion)
            return false;
        verified = fresh;
        return true;
    }
    void JobDetail(JobResult job)
    {
        var m = job.Meter;
        var v = job.Values;
        bool blocked = JobBlocked(job);
        var context = JobExportContext();
        var rows = JobEntries(m, Now);
        var summary = JobNumbers.From(Totals.Sum(rows, tariff, Now, 0));
        bool canExport = !blocked && rows.Count > 0 && summary == v;
        var dlg = SessionPopup(T("计量详情", "Task details"));
        var label = Tip(Txt(m.Title, 17, Ink, true), m.Title);
        var head = Col("* a", Pad(label, 0, 0, 8), Chip(blocked ? T("待核验", "Pending") : job.DisplayReason, Sub, Light));
        var lines = Stack(head, Pad(Txt(JobOwner(m) + "  ·  " + PlanLabel(m.Plan), 12.5, Sub), 0, 8),
            Pad(Txt(JobSpan(m) + "    " + m.Elapsed(Now), 12.5, Sub), 0, 5));
        if (!blocked)
        {
            var rowsPanel = Stack();
            void Item(string title, string value, bool strong = false)
            {
                rowsPanel.Children.Add(Pad(Col("* a", Txt(title, 12.5, Sub), End(Txt(value, 13, strong ? Purple : Ink, strong))), 0, 5));
            }
            Item(T("请求数", "Requests"), N(v.Calls));
            Item(T("缓存输入", "Cached input"), N(v.Cache));
            Item(T("非缓存输入", "Uncached input"), N(v.Input - v.Cache));
            Item(T("模型输出（含推理）", "Output incl. reasoning"), N(v.Output));
            Item(T("输入缓存命中率", "Input cache hit rate"), Pct(v.Input == 0 ? null : 100d * v.Cache / v.Input));
            rowsPanel.Children.Add(Pad(Divider(), 0, 6, 0, 6));
            Item(T("总 Token", "Total tokens"), N(v.All), true);
            Item(T("净 Token", "Net tokens"), N(v.Net));
            Item(T("API 等值", "Est. USD"), JobCash(v), true);
            lines.Children.Add(Pad(PanelCard(rowsPanel, 15), 0, 15));
        }
        if (JobChange(job) is { Length: > 0 } change)
            lines.Children.Add(Pad(AccountNote(change, Purple), 0, 11));
        var hint = blocked ? T("账号、日志或费率仍待核验。保留归档，暂停对比和导出。", "Account, logs or rates pending verification. Saved values retained. Comparison and export paused.") :
            !canExport ? (v.Calls == 0 ? T("此时段没有可导出的请求。", "No requests to export for this period.") : T("日志或价格表已变化。保留原始快照，暂停导出不一致的明细。", "Logs or prices have changed. The saved snapshot is preserved. Export is disabled because the details differ.")) :
            T("CSV 仅含统计字段和匿名会话编号，未包含任务名称。", "The CSV includes usage and anonymous session IDs. The task name is omitted.");
        lines.Children.Add(Pad(AccountNote(hint, blocked ? Warm : Sub), 0, 11));
        if (!blocked && v.Unpriced > 0)
            lines.Children.Add(Pad(AccountNote(T($"{v.Unpriced} 笔未定价，金额仅含可估算的请求。", $"Cost excludes {N(v.Unpriced)} unpriced {(v.Unpriced == 1 ? "request" : "requests")}."), Warm), 0, 5));
        var saveFile = ActionButton(T("导出明细", "Export CSV"), () =>
        {
            if (!CheckJobExport(job, context, rows, out _))
            {
                Notify(T("账号或明细尚未核实，请同步后重新打开任务。", "Sync the account and usage, then reopen the task."));
                dlg.DialogResult = false;
                return;
            }
            var file = new SaveFileDialog { Title = T("导出任务", "Export task") + " · " + JobOwner(m) + " · " + JobSpan(m), Filter = T("CSV 表格|*.csv", "CSV files|*.csv"), FileName = T("Codex计量-", "Codex-task-") + m.Start.Local().ToString("yyyyMMdd-HHmmss", US) };
            if (file.ShowDialog(dlg) != true)
                return;
            // A sync can finish while the native save dialog is open.
            if (!CheckJobExport(job, context, rows, out var verified))
            {
                Notify(T("计量结果或归属已变化，请重新打开任务后导出。", "The saved task or account changed. Reopen the task to export."));
                dlg.DialogResult = false;
                return;
            }
            try
            {
                WriteCsv(file.FileName, verified, context.Prices);
                Notify(T($"已导出 {N(rows.Count)} 笔请求", $"Exported {N(rows.Count)} {(rows.Count == 1 ? "request" : "requests")}."));
                dlg.DialogResult = false;
            }
            catch (Exception e) { MessageBox.Show(dlg, T("无法导出。", "Export failed. ") + e.Message, T("Codex 用量助手", "Codex Usage Monitor")); }
        }, "save", true);
        saveFile.IsEnabled = canExport;
        var actions = Col("a * a a", ActionButton(T("修改名称", "Rename"), () => dlg.DialogResult = true, "edit"), new Grid(), ActionButton(T("关闭", "Close"), () => dlg.DialogResult = false), Pad(saveFile, 8));
        lines.Children.Add(Pad(actions, 0, 16));
        lines.Width = 438 * Math.Max(1, UiStyle.TextScale);
        dlg.Content = Pad(lines, 20, 19, 20, 18);
        if (dlg.ShowDialog() == true)
            NameJob(m);
    }
    async Task PreviewJobs(Func<string, Task> shot)
    {
        if (preview == null)
            throw new InvalidOperationException("Preview only");
        var old = prefs.Jobs;
        var original = prefs.Spot;
        var livePeriod = Active()!;
        var initial = (jobA, jobB, jobScope, jobPage);
        try
        {
            prefs.Jobs = new();
            jobA = jobB = null;
            jobScope = jobPage = 0;
            var now = Now;
            long lo = Math.Max(now - 4500, livePeriod.Start);
            long mid = lo + (now - lo) / 2;
            Measurement M(long start, long end, string id, string label) => new(start, end, livePeriod.Plan, livePeriod.Reset, livePeriod.Minutes, accountId, id, label);
            var first = M(lo, mid, "a", T("初次计量", "First run"));
            var second = M(mid, now + 1, "b", T("后续计量", "Second run"));
            prefs.Spot = first;
            SyncJobs();
            StateTests.Check(prefs.Jobs.Count == 1 && prefs.Jobs[0].Meter.Id == "a", "existing frozen task imported");
            prefs.Spot = second with
            {
                End = 0
            };
            EndJob(prefs.Spot, now, "已停止");
            StateTests.Check(prefs.Jobs.Count == 2 && prefs.Jobs[0].Meter == second, "job archive never replaces an older run");
            var combined = JobEntries(first, now).Concat(JobEntries(second, now)).ToList();
            StateTests.Check(combined.Select(e => e.Id).Distinct().Count() == combined.Count &&
                combined.Count == JobEntries(first with
                {
                    End = now + 1
                }, now).Count, "job ranges do not overlap");
            Render(true);
            CompareJob("a");
            CompareJob("b");
            await shot("-jobs");
            StateTests.Check(jobA == "a" && jobB == "b", "task comparison ordering");
            CompareJob("a");
            StateTests.Check(jobA == "b" && jobB == null, "task comparison removal");
            CompareJob("b");
            prefs.Spot = M(now + 1, 0, "c", T("新计量", "New run"));
            Render(true);
            await shot("-job-active");
        }
        finally
        {
            prefs.Spot = original;
            prefs.Jobs = old;
            (jobA, jobB, jobScope, jobPage) = initial;
            Render(true);
        }
    }
}
