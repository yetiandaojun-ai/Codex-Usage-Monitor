using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace UsageDesk;

public partial class Dashboard
{
    // Keys are never shown directly for projects or written into report files.
    internal sealed record ReportGroup(string Key, string Caption, string PublicCaption, Totals Totals, int Sessions, decimal? StandardCost)
    {
        public decimal? Unit => ReportUnit(Totals);
    }
    static string[] ReportModes => new[] { T("项目成本", "Projects"), T("模型对比", "Models"), T("月度报告", "Monthly") };
    static string[] ReportPeriods => new[] { T("今天", "Today"), T("近 7 天", "7 days"), T("近 30 天", "30 days") };
    static string[] ReportDimensions => new[] { T("模型", "Model"), T("推理档位", "Effort"), T("速度", "Speed"), T("组合", "Combined") };
    int reportMode, reportPeriod = 2, reportDimension, reportIndex, reportSort;
    bool reportAscending, reportDark, reportEnglish;
    string? reportProject, reportExpanded;
    double reportListOffset;
    (int Index, int Sort, bool Ascending) reportOrigin;
    Border? reportTabs, reportRanges;
    Grid? reportToolHost;
    Button? reportExport, monthExport;
    List<ReportGroup> reportViewRows = new();
    string reportPublicScope = "";
    static string ReportProjectKey(string name) => name.Trim().ToUpperInvariant();
    static string ProjectCaption(string key, string salt) => key.Length == 0 ? T("未归类", "Unassigned") : T("项目 ", "Project ") + Json.Hash(salt + "|project|" + key)[..7];
    internal static decimal? ReportUnit(Totals x) => x.All == 0 || x.Unpriced != 0 ? null : x.Cash * 1000000m / x.All;
    static string ReportAmount(decimal? value) => value.HasValue ? CsvAmount(value) : "";
    static string ReportPrice(decimal? amount) => amount == null ? "—" : amount is > 0 and < .0001m ? "<$0.0001" : "$" + amount.Value.ToString("0.00##", US);
    // This method is also used for synthetic pricing, privacy and aggregation checks.
    internal static List<ReportGroup> GroupReport(List<Entry> rows, Tariff prices, long now, int category, string salt, bool reveal)
    {
        // Preserve the original keys across language changes. Only display captions
        // and public CSV labels are localized. Raw project and model names are opaque.
        string Category(Entry r, bool display)
        {
            if (category == -1)
                return ReportProjectKey(r.Project);
            if (category == 0)
                return r.Model;
            var effort = !display && r.Effort.Length == 0 ? "默认" : Effort(r);
            string speed = r.Tier switch
            {
                "fast" or "priority" => "Fast",
                "ultrafast" => "Ultrafast",
                "standard" or "default" => display ? T("标准", "Standard") : "标准",
                "" or "auto" => display ? T("默认", "Default") : "默认",
                _ => (display ? T("未知速度 · ", "Unknown tier · ") : "unknown:") + r.Tier
            };
            return category switch
            {
                1 => effort,
                2 => speed,
                _ => r.Model + "\n" + effort + " · " + speed
            };
        }
        var result = new List<ReportGroup>();
        foreach (var g in rows.GroupBy(r => Category(r, false)))
        {
            var batch = g.ToList();
            string code = category == -1 ? ProjectCaption(g.Key, salt) : Category(batch[0], true);
            string title = category == -1 && reveal && g.Key.Length > 0 ? batch[0].Project : code;
            var t = Totals.Sum(batch, prices, now, 0);
            decimal? baseline = t.Unpriced != 0 ? null : t.Cash;
            if (t.Fast > 0 && baseline.HasValue)
            {
                foreach (var row in batch.Where(IsFast))
                {
                    if (prices.Estimate(row with { Tier = "standard" }) is not Charge standard || prices.Estimate(row) is not Charge paid)
                    {
                        baseline = null;
                        break;
                    }
                    baseline += standard.USD - paid.USD;
                }
            }
            result.Add(new(g.Key, title, code, t, batch.Select(x => x.SessionKey).Distinct().Count(), baseline));
        }
        return result;
    }
    internal static string ReportCsv(IEnumerable<ReportGroup> groups, string scope)
    {
        var output = new StringBuilder();
        output.AppendLine(T("统计范围,分类,会话数,请求数,总Token,缓存输入,非缓存输入,输出,净Token,输入缓存命中率,API等值USD,每百万Token等值USD,加速请求,同量标准速度等值USD,未定价请求", "Range,Group,Sessions,Requests,Total tokens,Cached input,Uncached input,Output,Net tokens,Input cache hit rate,API equivalent USD,USD per million tokens,Accelerated requests,Equivalent at standard speed USD,Unpriced requests"));
        foreach (var g in groups)
        {
            var t = g.Totals;
            string cost = t.Calls == t.Unpriced ? "" : CsvAmount(t.Cash);
            output.AppendLine(string.Join(",", Csv(scope), Csv(g.PublicCaption), g.Sessions, t.Calls, t.All, t.Cache, t.Input - t.Cache, t.Output, t.Net,
                t.Hit?.ToString("0.00", US) is { } rate ? rate + "%" : "", cost, ReportAmount(g.Unit), t.Fast, ReportAmount(g.StandardCost), t.Unpriced));
        }
        return output.ToString();
    }
    void ExportReport()
    {
        if (!ready || preview != null)
            return;
        if (reportMode == 2)
        {
            SaveMonthlyReport();
            return;
        }
        if (reportViewRows.Count == 0)
        {
            Notify(T("所选范围暂无报告数据", "No report data in this range"));
            return;
        }
        var ticket = PrepareReportExport();
        if (ticket == null)
            return;
        var text = ReportCsv(reportViewRows, reportPublicScope);
        var file = new SaveFileDialog
        {
            Title = T("导出所有分页的匿名汇总", "Export anonymized summary for all pages"),
            Filter = T("CSV 表格|*.csv", "CSV files|*.csv"),
            FileName = "Codex-" + ReportModes[reportMode] + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
        };
        if (file.ShowDialog(this) != true || !ConfirmExport(ticket))
            return;
        try
        {
            File.WriteAllText(file.FileName, text, new UTF8Encoding(true));
            Notify(T("已导出匿名汇总", "Anonymized summary exported"));
        }
        catch (Exception ex) { MessageBox.Show(this, T("无法导出报告。", "Could not export report. ") + ex.Message, T("Codex 用量助手", "Codex Usage Monitor")); }
    }
    void ResetReportOrder()
    {
        reportSort = reportIndex = 0;
        reportAscending = false;
        reportExpanded = null;
    }
    void SelectReport(int index)
    {
        if (reportMode == index)
            return;
        if (index == 0 && reportProject != null)
        {
            reportExpanded = null;
            BackReport();
            return;
        }
        reportProject = null;
        reportMode = index;
        ResetReportOrder();
        Render(true);
    }
    void OpenProjectReport(string key)
    {
        reportListOffset = scroller.VerticalOffset;
        reportOrigin = (reportIndex, reportSort, reportAscending);
        reportProject = key;
        reportMode = 1;
        reportDimension = 0;
        ResetReportOrder();
        Render(true);
    }
    bool BackReport()
    {
        if (reportExpanded != null)
        {
            reportExpanded = null;
            Render();
            return true;
        }
        if (reportProject == null)
            return false;
        (reportIndex, reportSort, reportAscending) = reportOrigin;
        reportMode = 0;
        reportProject = null;
        Render(true);
        RestoreScroll(reportListOffset);
        return true;
    }
    void ReportsToolbar()
    {
        if (reportToolHost == null || reportDark != Dark || reportEnglish != English || container.Child != reportToolHost)
        {
            reportDark = Dark;
            reportEnglish = English;
            reportTabs = Switcher(ReportModes, reportMode, SelectReport);
            reportRanges = Switcher(ReportPeriods, reportPeriod, i =>
            {
                if (reportPeriod == i)
                    return;
                reportPeriod = i;
                reportIndex = 0;
                reportExpanded = null;
                Render(true);
            }, true);
            reportExport = Tip(ActionButton(T("导出汇总", "Export"), ExportReport, "save", true), T("按当前分类导出全部分页，项目名自动匿名   Ctrl+E", "Export all pages by this grouping with project names hidden   Ctrl+E"));
            monthExport = Tip(ActionButton(T("导出月报", "Export month"), ExportReport, "save", true), T("导出所选月份的匿名报告   Ctrl+E", "Export anonymized report for this month   Ctrl+E"));
            reportToolHost = Pad(Col("a * a", reportTabs, new Grid(), Row(Pad(reportRanges, 0, 0, 13), reportExport, monthExport)), 22, 13, 22, 13);
        }
        SetOption(reportTabs!, reportMode);
        SetOption(reportRanges!, reportPeriod);
        reportRanges!.Visibility = reportExport!.Visibility = reportMode == 2 ? Visibility.Collapsed : Visibility.Visible;
        monthExport!.Visibility = reportMode == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (container.Child != reportToolHost)
            container.Child = reportToolHost;
    }
    void OrderReport(int index)
    {
        reportAscending = index == reportSort && !reportAscending;
        reportSort = index;
        reportIndex = 0;
        reportExpanded = null;
        Render();
    }
    FrameworkElement ReportBreakdown(ReportGroup g)
    {
        var t = g.Totals;
        var price = Col("* * *", Txt(T("缓存输入  ", "Cached  ") + Partial(t, t.CacheUSD), 12, Sub, true),
            Txt(T("非缓存输入  ", "Uncached  ") + Partial(t, t.InUSD), 12, Sub, true), Txt(T("输出  ", "Output  ") + Partial(t, t.OutUSD), 12, Sub, true));
        var amounts = Col("* * *", Txt(Num(t.Cache) + T(" Token", " tokens"), 12, Sub), Txt(Num(t.Input - t.Cache) + T(" Token", " tokens"), 12, Sub),
            Txt(Num(t.Output) + T(" Token", " tokens"), 12, Sub));
        var extra = PrefNote(N(g.Sessions) + T(" 个会话   ·   ", " sessions   ·   ") + N(t.LongCount) + T(" 次长上下文   ·   ", " long-context   ·   ") + N(t.Fast) + T(" 次加速   ·   净用量 ", " accelerated   ·   Net ") + Num(t.Net) + T(" Token", " tokens"));
        var lines = Stack(price, Pad(amounts, 0, 4), Pad(extra, 0, 8));
        if (t.Fast > 0 && g.StandardCost is { } baseCost)
        {
            var ratio = baseCost == 0 ? "" : T($"    ·    当前等值 / 标准等值 {t.Cash / baseCost:0.##} 倍", $"    ·    Estimate / standard  {t.Cash / baseCost:0.##}×");
            lines.Children.Add(Pad(PrefNote(T("按相同模型及输入输出量估算，全部按标准速度约为 ", "Standard speed with the same model and token counts  ") + USD(baseCost) + ratio), 0, 4));
        }
        return Box(lines, PanelTint, 9, 12);
    }
    UIElement ReportsView()
    {
        stats = new();
        exportList = new();
        displayedReportTicket = null;
        if (reportMode == 2)
        {
            reportViewRows.Clear();
            return MonthlyReport();
        }
        bool projects = reportMode == 0;
        int d = reportPeriod == 0 ? 1 : reportPeriod == 1 ? 7 : 30;
        var date = DateTime.Today.AddDays(1 - d);
        long start = Unix(date), now = Now;
        var sourceRows = ReportSnapshot(now);
        var all = sourceRows.Rows.Where(r => r.Time >= start && r.Time <= now).ToList();
        var rows = reportProject == null ? all : all.Where(r => ReportProjectKey(r.Project) == reportProject).ToList();
        var total = stats = Totals.Sum(rows, tariff, now, 0);
        var groups = GroupReport(rows, tariff, now, projects ? -1 : reportDimension, accounts.Salt, prefs.ShowTitles);
        decimal? Key(ReportGroup g) => reportSort switch
        {
            1 => g.Totals.Calls,
            2 => g.Totals.All,
            3 => (decimal?)g.Totals.Hit,
            4 => g.Unit,
            _ => g.Totals.Unpriced == g.Totals.Calls ? null : g.Totals.Cash
        };
        reportViewRows = groups.OrderBy(g => Key(g) == null).ThenBy(g => reportAscending ? Key(g) : -Key(g))
            .ThenBy(g => g.PublicCaption, StringComparer.Ordinal).ToList();
        reportExport!.IsEnabled = groups.Count > 0;
        string className = projects ? T("项目", "Project") : ReportDimensions[reportDimension];
        string scope = reportProject == null ? T("全部项目", "All projects") : ProjectCaption(reportProject, accounts.Salt);
        reportPublicScope = T($"{date:yyyy-MM-dd} 至 {now.Local():yyyy-MM-dd HH:mm} · {scope} · {className}", $"{date:yyyy-MM-dd} to {now.Local():yyyy-MM-dd HH:mm} · {scope} · {className}");
        if (reportViewRows.Count > 0)
            displayedReportTicket = CaptureExport(Array.Empty<Entry>(), sourceRows.Revision);
        var root = Stack();
        string topLabel = T($"本机全部账号 · {date:MM/dd} 至 {DateTime.Today:MM/dd}", $"All local accounts · {date:MM/dd} – {DateTime.Today:MM/dd}");
        if (reportProject != null)
        {
            string project = prefs.ShowTitles && reportProject.Length > 0 && rows.Count > 0 ? rows[0].Project : scope;
            var back = ButtonEl(Row(Icon("back", Purple, 15), Pad(Txt(T("返回项目", "Projects"), 12.5, Purple, true), 5)), () => { reportExpanded = null; BackReport(); }, T("回到项目成本列表", "Back to project costs"), Tint, 9, 6);
            root.Children.Add(Pad(Col("a * a", back, Pad(Tip(Txt(project, 13, Ink, true), project), 10, 0, 8), Txt(topLabel, 12, Sub)), 0, 0, 0, 11));
        }
        else
        {
            string caption = projects ? prefs.ShowTitles ? T("同名目录合并 · 导出自动匿名", "Same names grouped · Names hidden on export") : T("项目名已隐藏 · 可在偏好设置中开启", "Names hidden · Enable in Settings") : T("跨额度周期 · 按本机请求计算", "Local requests across cycles");
            root.Children.Add(Pad(Col("* a", Tip(Txt(topLabel, 12.5, Sub), topLabel), Txt(caption, 12, Sub)), 2, 0, 2, 13));
        }
        var kpis = Col("* 12 * 12 *",
            Kpi(T("API 等值", "Est. API cost"), Cash(total), "wallet", Teal, Aqua, Txt(Converted(total), 12, Sub)),
            new Grid(), Kpi(T("总 Token", "Tokens"), Num(total.All), "token", Purple, Tint, Txt(N(total.Calls) + T(" 次请求", " requests"), 12, Sub)),
            new Grid(), Kpi(T("每百万 Token", "Per 1M tokens"), ReportPrice(ReportUnit(total)), "bars", Purple, Tint,
                Txt(T("输入缓存命中 ", "Cache hits  ") + Pct(total.Hit), 12, Sub), T("按总 Token 加权计算，含未定价请求时不显示均价。", "Blended price based on local usage. Requires all requests to have prices.")));
        root.Children.Add(Rows("124", kpis));
        var pager = Pager(groups.Count, ref reportIndex, n => { reportIndex = n; reportExpanded = null; Render(); }, 7);
        var projectHead = Row(Txt(T("项目分布", "By project"), 15, Ink, true), Pad(Chip(T($"{groups.Count} 组", N(groups.Count)), Sub, Light), 8));
        FrameworkElement title = projects ? projectHead : Switcher(ReportDimensions, reportDimension, i =>
        {
            if (i == reportDimension)
                return;
            reportDimension = i;
            ResetReportOrder();
            Render();
        }, true);
        title.HorizontalAlignment = HorizontalAlignment.Left;
        var table = Stack(Col("* a", title, pager));
        const string spec = "2.02* .85* .98* 1* 1.07* 1.25* 21";
        FrameworkElement Sort(string label, int key) => SortColumn(label, key, reportSort, reportAscending, OrderReport);
        table.Children.Add(Pad(HeadRow(Col(spec, Txt(className, 12, Sub), Sort(T("请求数", "Calls"), 1), Sort(T("总 Token", "Tokens"), 2),
            Sort(T("命中率", "Hit rate"), 3), Tip(Sort(T("每百万", "Per 1M"), 4), T("每百万 Token 的 API 等值费用（美元）。由本组已记录的输入和输出按实际构成折算。", "USD per million tokens, based on the mix of input and output in this group.")), Sort(T("API 等值", "Est. USD"), 0), new Grid())), 0, 12));
        int n = 0;
        foreach (var g in reportViewRows.Skip(reportIndex * 7).Take(7))
        {
            var t = g.Totals;
            bool on = !projects && reportExpanded == g.Key;
            string[] parts = g.Caption.Split('\n');
            var name = Stack(Txt(parts[0], 12.5, on ? Purple : Ink, true));
            if (!projects && parts.Length > 1)
                name.Children.Add(Pad(Txt(parts[1], 11.5, Sub), 0, 2));
            else if (projects)
                name.Children.Add(Pad(Txt(T($"{N(g.Sessions)} 个会话", g.Sessions == 1 ? "1 session" : $"{N(g.Sessions)} sessions"), 11.5, Sub), 0, 2));
            double percent = total.Cash == 0 ? 0 : (double)(t.Cash / total.Cash);
            var amount = Mid(Stack(End(Txt(Cash(t), 13, Ink, true))));
            if (total.Cash > 0 && t.Unpriced < t.Calls)
                amount.Children.Add(Pad(Bar(percent, on ? Sea : Blue, 4), 12, 5));
            string detail = g.Caption + "\n" + N(t.All) + T(" Token · API 等值 ", " tokens · API value ") + Cash(t);
            if (total.Cash > 0 && t.Unpriced < t.Calls)
                detail += T(" · 已定价金额占比 ", " · Share of priced costs ") + Pct(percent * 100);
            if (t.Unpriced > 0)
                detail += "\n" + N(t.Unpriced) + T(" 笔未定价", " unpriced");
            var arrow = Icon(projects ? "next" : "drop", on ? Purple : Sub, 14);
            if (on)
            {
                arrow.RenderTransformOrigin = new Point(.5, .5);
                arrow.RenderTransform = new System.Windows.Media.RotateTransform(180);
            }
            var line = Col(spec, Mid(name), End(Txt(N(t.Calls), 12.5)), End(Txt(Num(t.All), 12.5, Ink, true)), End(Txt(Pct(t.Hit), 12.5, Teal)),
                End(Txt(ReportPrice(g.Unit), 12.5)), amount, End(arrow));
            if (n++ > 0)
                table.Children.Add(Divider());
            table.Children.Add(FullRow(line, () =>
            {
                if (projects)
                {
                    OpenProjectReport(g.Key);
                    return;
                }
                reportExpanded = on ? null : g.Key;
                Render();
            }, detail + "\n" + (projects ? T("查看此项目的模型、推理档位和速度", "View models, effort and speed for this project") : T("展开或收起费用构成", "Show or hide cost breakdown")), Math.Max(52, 48 * FontScale)));
            if (on)
                table.Children.Add(Pad(ReportBreakdown(g), 0, 0, 0, 9));
        }
        if (groups.Count == 0)
            table.Children.Add(Pad(Empty(T("时段内没有可计入的本机请求，请切换范围。", "No local requests in this period. Try a different range.")), 0, 10));
        root.Children.Add(Pad(PanelCard(table, 16), 0, 16));
        string foot = projects ? T("点击项目查看模型明细。按项目目录末级名称归组，同名目录合并。", "Select a project for model details. Folders with the same final name are grouped together.") :
            T("点击行查看费用构成。每百万 Token 的等值受缓存比例、上下文和输出量影响，样本少时均价可能波动较大。", "Select a row for details. Cost per million varies with cache use, context length and output volume. Small samples can be volatile.");
        if (total.Unpriced > 0)
            foot += "  * " + N(total.Unpriced) + T(" 笔未定价，金额仅含已定价请求。", " requests have no price and are excluded from cost totals.");
        root.Children.Add(Pad(PrefNote(foot), 3, 10, 3));
        return root;
    }
    async Task PreviewReports(Func<string, Task> shot)
    {
        if (preview == null || page != 8)
            throw new InvalidOperationException("Preview only");
        SelectReport(0);
        await shot("-projects");
        var original = stats.All;
        if (reportViewRows.Count > 0)
        {
            var header = ReportCsv(reportViewRows, reportPublicScope).Split('\n')[0];
            StateTests.Check(header.Split(',').Length == 15 && header.StartsWith(T("统计范围,", "Range,"), StringComparison.Ordinal), "localized CSV headers");
            var first = reportViewRows[0];
            OpenProjectReport(first.Key);
            StateTests.Check(stats.All == first.Totals.All, "project report isolation");
            StateTests.Check(BackReport() && reportMode == 0 && stats.All == original, "project report back");
        }
        SelectReport(1);
        StateTests.Check(stats.All == original, "all model totals");
        reportDimension = 3;
        Render(true);
        StateTests.Check(reportViewRows.Sum(g => g.Totals.All) == stats.All, "report segmented total");
        if (reportViewRows.Count > 0)
            reportExpanded = reportViewRows[0].Key;
        Render();
        await shot("-models");
        reportDimension = 0;
        SelectReport(2);
        await shot("-monthly");
        SelectReport(0);
        reportIndex = 0;
    }
}
