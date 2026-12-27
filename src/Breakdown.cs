using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using Microsoft.Win32;
using System.Text;
using System.Globalization;
namespace UsageDesk;
public partial class Dashboard
{
    internal static (decimal Amount, int Missing) SpeedPremium(IEnumerable<Entry> rows, Tariff prices)
    {
        decimal amount = 0;
        int missing = 0;
        foreach (var x in rows.Where(IsFast))
        {
            var paid = prices.Estimate(x);
            var normal = prices.Estimate(x with
            {
                Tier = "standard"
            });
            if (paid == null || normal == null)
                missing++;
            else
                amount += paid.USD - normal.USD;
        }
        return (amount, missing);
    }
    internal static string PriceShare(Totals part, Totals all)
    {
        if (all.Cash <= 0 || (part.Calls != 0 && part.Calls == part.Unpriced))
            return "—";
        decimal percent = part.Cash * 100 / all.Cash;
        return (percent is > 0 and < .1m ? "<0.1%" : percent.ToString("0.0", US) + "%") + (all.Unpriced > 0 ? "*" : "");
    }
    UIElement Expenses()
    {
        var t = stats;
        var context = range.Where(x => x.Input > tariff.LongThreshold).ToList();
        var l = Totals.Sum(context, tariff, Now, 0);
        var (premium, missing) = SpeedPremium(range, tariff);
        string surcharge = missing > 0 && missing == t.Fast ? T("待定价", "Unpriced") :
            (premium < 0 ? "−" : "") + USD(Math.Abs(premium)) + (missing > 0 ? "*" : "");
        string contextShare = PriceShare(l, t);
        string contextDetail = T($"{N(l.Calls)} 次请求", $"{N(l.Calls)} " + (l.Calls == 1 ? "call" : "calls")) +
            (contextShare == "—" ? "" : T(" · 费用占比 " + contextShare, " · " + contextShare + " of cost"));
        var cards = Col("* 12 * 12 *",
           Kpi(T("API 等值费用", "Est. API cost"), Cash(t), "dollar", Teal, Aqua, Txt(Converted(t), 12, Sub)),
           new Grid(), Kpi(T("长上下文费用", "Long context"), Cash(l), "token", Purple, Tint, Txt(contextDetail, 12, Sub)),
           new Grid(), Kpi(T("加速模式溢价", "Speed premium"), surcharge, "pulse", Warm, Dark ? "#49312B" : "#FFF0DF",
               Txt(missing == 0 ? N(t.Fast) + T(" 次加速请求", t.Fast == 1 ? " accelerated call" : " accelerated calls") :
               T($"{t.Fast} 次加速 · {missing} 笔未定价", $"{t.Fast} fast · {missing} unpriced"), 12, Sub),
               T("按相同输入和输出量与标准速度比较，溢价已包含在费用合计中。", "Extra cost versus standard speed at the same usage. Included in the total.")));
        string[] categories = { T("模型", "Model"), T("推理档位", "Effort"), T("速度", "Speed"), T("上下文", "Context"), T("来源", "Source"), T("项目", "Project") };
        var breakdown = prefs.ShowTitles ? categories : categories[..^1];
        if (group >= breakdown.Length)
            group = 0;
        int activeCategory = group;
        // Group keys must be independent of the current display language.
        string GroupKey(Entry e) => activeCategory switch
        {
            1 => e.Effort.ToLowerInvariant(),
            2 => SpeedKey(e),
            3 => e.Input > tariff.LongThreshold ? "long" : "short",
            4 => e.Agent ? "agent" : "main",
            5 => e.Project.Trim().ToUpperInvariant(),
            _ => e.Model
        };
        string Cat(Entry e) => activeCategory switch
        {
            1 => Effort(e),
            2 => Speed(e),
            3 => e.Input > tariff.LongThreshold ? T("长上下文", "Long context") : T("短上下文", "Short context"),
            4 => Label(e),
            5 => string.IsNullOrWhiteSpace(e.Project) ? T("无项目", "No project") : e.Project.Trim(),
            _ => e.Model
        };
        var lines = Stack(Col("* a", Txt(T("费用明细", "Cost details"), 16, Ink, true), Switcher(breakdown, group, i => { if (group == i) return; group = i; Render(true); }, true)));
        string spec = "1.45* .7* .85* 1* .95* 1.28* 20";
        lines.Children.Add(Pad(HeadRow(Col(spec, Txt(breakdown[group], 12, Sub), End(Txt(T("请求数", "Calls"), 12, Sub)), End(Txt("Token", 12, Sub)), End(Txt(T("命中率", "Hit rate"), 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, Sub)), End(Txt(T("费用占比", "Cost share"), 12, Sub)), new Grid())), 0, 12));
        int index = 0;
        foreach (var z in range.GroupBy(GroupKey).Select(g => (key: g.Key, name: Cat(g.First()), sum: Totals.Sum(g.ToList(), tariff, Now, 0))).OrderByDescending(x => x.sum.Cash))
        {
            var x = z.sum;
            double share = t.Cash == 0 ? 0 : (double)(x.Cash / t.Cash);
            string percentText = PriceShare(x, t);
            var c = Col(spec, Tip(Txt(z.name, 12.5, Ink, true), z.name), End(Txt(N(x.Calls))), End(Txt(Num(x.All))), End(Txt(Pct(x.Hit), 12, Teal)), End(Txt(Cash(x), 13, Ink, true)),
                Pad(Col("* " + Math.Ceiling(57 * UiStyle.TextScale).ToString(US), percentText == "—" ? new Grid() : Bar(share, Blue), End(Txt(percentText, 11.5, Sub))), 10), End(Icon("next", Sub, 14)));
            int k = activeCategory;
            string name = z.name;
            if (index++ > 0)
                lines.Children.Add(Divider());
            lines.Children.Add(FullRow(c, () =>
            {

                ApplyRangeGrouping(breakdown[k] + " · " + name, x => GroupKey(x) == z.key);
            }, T("查看这组请求的会话明细", "View sessions in this group"), 43));
        }
        if (!range.Any())
            lines.Children.Add(Empty(T("所选时段暂无费用记录", "No charges in this period")));
        var types = Stack(Col("* a", Txt(T("成本构成", "Cost breakdown"), 16, Ink, true), Txt(T("按单次输入长度计价 · USD", "Per-request input tiers · USD"), 12, Sub)));
        var parts = new[] { (T("缓存输入", "Cached input"), t.Cache, t.CacheUSD, Blue), (T("非缓存输入", "Uncached input"), t.Input - t.Cache, t.InUSD, Sea), (T("输出含推理", "All output"), t.Output, t.OutUSD, Gold) };
        foreach (var (label, v, c, color) in parts)
        {
            double percent = t.Cash > 0 ? (double)(c / t.Cash) : 0;
            types.Children.Add(Pad(Col("1.28* 1.16* 1.3* .68* 1.05*", Col("14 *", Dot(color), Tip(Txt(label, 12), label)), Txt(N(v), 12, Sub), Bar(percent, color, 8), End(Txt(t.Cash > 0 ? Pct(percent * 100) : "—", 12, Sub)), End(Txt(Partial(t, c), 13, Ink, true))), 0, 13));
        }
        var hint = Txt((t.Unpriced == 0 ? "" : T($"* {N(t.Unpriced)} 笔请求未定价，费用及占比只计算已定价请求。", $"* Cost and shares exclude {N(t.Unpriced)} unpriced requests. ")) + T($"按 {tariff.Date} 价格表和 1 USD ≈ {tariff.UsdCny:0.####} CNY 估算，仅含模型用量，不代表实际订阅扣款。", $"Estimated model usage at {tariff.Date} rates and 1 USD ≈ {tariff.UsdCny:0.####} CNY. Subscription charges may differ."), 12, Sub);
        hint.TextWrapping = TextWrapping.Wrap;
        return Stack(Rows("128", cards), Pad(PanelCard(lines, 16), 0, 16), Pad(PanelCard(types, 16), 0, 16), Pad(hint, 2, 14));
    }
    string? historyFilter;
    Grid? historyToolsHost;
    string? historyToolsKey;
    readonly List<(string? plan, RadioButton button)> historyButtons = new();
    void HistoryTools()
    {
        var keys = windows.Select(w => w.Plan).Distinct().OrderBy(k => k == "" ? int.MaxValue : PlanRank(k)).ThenBy(k => k, StringComparer.Ordinal).ToArray();
        string key = Dark + "|" + English + "|" + HistoryOnly + "|" + (Active() != null) + "|" + string.Join("|", keys);
        if (historyToolsHost == null || historyToolsKey != key || !ReferenceEquals(container.Child, historyToolsHost))
        {
            historyToolsKey = key;
            historyButtons.Clear();
            var group = OptionsRow();
            foreach (var id in new string?[] { null }.Concat(keys))
            {
                string label = id == null ? T("全部", "All") : PlanLabel(id);
                var option = FilterButton(label, T("周期历史 · ", "History · ") + label, true, () =>
                {
                    if (historyFilter == id)
                        return;
                    historyFilter = id;
                    historyPage = 0;
                    Render(true);
                });
                option.MinWidth = id == null ? 53 : 72;
                historyButtons.Add((id, option));
                group.Children.Add(option);
            }
            var left = Col("a *", Pad(Txt(T("套餐", "Plan"), 12.5, Sub, true), 0, 0, 9), FilterStrip(group, T("历史套餐筛选", "Filter cycles by plan")));
            left.HorizontalAlignment = HorizontalAlignment.Left;
            var action = HistoryOnly ? ActionButton(T("扫描本机记录", "Rescan logs"), Manual, "refresh") :
                Active() == null ? ActionButton(T("重新同步", "Retry"), Manual, "refresh") :
                ActionButton(T("返回当前周期", "Current cycle"), () => SetWindow(null), "back");
            historyToolsHost = Pad(Col("* a", Pad(left, 0, 0, 12), action), 22, 13, 22, 13);
            container.Child = historyToolsHost;
        }
        updatingFilterState = true;
        try
        {
            foreach (var (plan, button) in historyButtons)
                button.IsChecked = historyFilter == plan;
        }
        finally { updatingFilterState = false; }
    }
    UIElement History()
    {
        var list = Stack();
        var filtered = windows.Where(w => historyFilter == null || w.Plan == historyFilter).ToList();
        var pager = Pager(filtered.Count, ref historyPage, i => { historyPage = i; Render(true); }, 8);
        list.Children.Add(Col("* a", Row(Txt(T("额度周期", "Quota cycles"), 16, Ink, true), Pad(Chip(T("近 30 天 · " + filtered.Count + " 个周期", filtered.Count == 1 ? "Last 30 days · 1 cycle" : $"Last 30 days · {filtered.Count} cycles"), Sub, Light), 10)), pager));
        string spec = ".94* 1.22* 1.23* 1.34* 1* 1.05* 22";
        list.Children.Add(Pad(HeadRow(Col(spec, Txt(T("套餐", "Plan"), 12, Sub), Txt(T("预定重置", "Reset due"), 12, Sub), Txt(T("末次用量快照", "Last snapshot"), 12, Sub), End(Txt(T("已用额度", "Quota used"), 12, Sub)), End(Txt("Token", 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, Sub)), new Grid())), 0, 13));
        if (filtered.Count == 0)
            list.Children.Add(Empty(T("没有可用的历史数据", "No history available")));
        int index = 0;
        foreach (var q in filtered.Skip(historyPage * 8).Take(8))
        {
            bool current = SameView(q, Active());
            if (accounts.Conflict(q))
            {
                if (index++ > 0)
                    list.Children.Add(Divider());
                var title = Col(spec, Txt(PlanLabel(q.Plan), 12.5, Sub), Txt(DateLabel(q.Reset), 12, Sub), Txt(DateLabel(q.Stamp), 12, Sub), End(Txt(T("归属冲突", "Conflict"), 12, Warm, true)), End(Txt("—", 12, Sub)), End(Txt("—", 12, Sub)), new Grid());
                var message = Tip(title, T("匹配到多个账号，无法分配本机用量，详情及导出暂不可用。", "Ambiguous owner. Details and export are unavailable."));
                message.Height = 54;
                list.Children.Add(Pad(message, 6, 0, 6));
                continue;
            }
            string id = $"{q.Plan}-{q.Minutes}-{q.Reset}";
            if (!historyStats.TryGetValue(id, out var m) || current)
            {
                m = Totals.Sum(book.Collect(q, Now), tariff, Now, 0);
                historyStats[id] = m;
            }
            var percent = Col("* " + Math.Ceiling(52 * UiStyle.TextScale).ToString(US), Bar(q.Used / 100, current ? Blue : Dark ? "#798EB5" : "#A6B9D6", 6), End(Txt($"{q.Used:0.#}%", 12.5, current ? Purple : Ink, true)));
            var status = current ? new Grid() : Col("*", Txt(DateLabel(q.Stamp), 12.5, Sub));
            if (current)
            {
                var chip = Chip(T("当前周期", "Current"), Teal, Aqua);
                chip.HorizontalAlignment = HorizontalAlignment.Left;
                status.Children.Add(chip);
            }
            var line = Col(spec, Txt(PlanLabel(q.Plan), 13, current ? Purple : Ink, true), Txt(DateLabel(q.Reset), 12.5), status, percent,
              End(Txt(Num(m.All), 13, Ink, true)), End(Txt(Cash(m), 13, Ink, true)), End(Icon("next", Sub, 14)));
            if (index++ > 0)
                list.Children.Add(Divider());
            list.Children.Add(FullRow(line, () => SetWindow(current ? null : q), T($"约从 {DateLabel(q.Start)} 开始 · {N(m.Calls)} 次请求", $"Started around {DateLabel(q.Start)} · {N(m.Calls)} calls"), 54));
        }
        var note = Txt(T("按套餐与重置周期分别统计。提前重置时，上一个周期的实际结束时间会早于预定时间。", "Grouped by plan and reset time. Early resets can end a cycle before its scheduled date."), 12.5, Sub);
        note.TextWrapping = TextWrapping.Wrap;
        note.LineHeight = 22 * UiStyle.TextScale;
        return Stack(PanelCard(list), Pad(note, 4, 12, 4));
    }
    static string Csv(string s)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (s.TrimStart() is { Length: > 0 } value && "=+-@＝＋－＠".Contains(value[0]))
            s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
    // Preserve every stored decimal so summing the CSV reconciles with the UI
    // even when the rate card contains fractional-cent prices.
    internal static string CsvAmount(decimal? value) => value?.ToString("0.############################", US) ?? T("未定价", "Unpriced");
    internal static void WriteCsv(string file, IEnumerable<Entry> rows, Tariff rates)
    {
        using var w = new StreamWriter(file, false, new UTF8Encoding(true));
        w.WriteLine(T("本地时间,匿名会话,来源,模型,速度,推理设置,计价档,输入合计,缓存输入,非缓存输入,输出,其中推理,合计Token,扣除缓存后,API等值USD,等值人民币,其中缓存写入Token,美元兑人民币汇率", "Local time,Anonymous session,Source,Model,Speed,Reasoning effort,Context tier,Input total,Cached input,Uncached input,Output,Reasoning output,Total tokens,Net tokens,API equivalent USD,Equivalent CNY,Cache writes within uncached input,USD to CNY rate"));
        foreach (var x in rows)
        {
            var ch = rates.Estimate(x);
            var usd = CsvAmount(ch?.USD);
            var cny = CsvAmount(ch?.USD * rates.UsdCny);
            w.WriteLine(string.Join(",", x.Time.Local().ToString("yyyy-MM-dd HH:mm:ss", US), Csv("S-" + Alias(x.SessionKey)), x.Agent ? T("子代理", "Agent") : T("主会话", "Main"), Csv(x.Model), Csv(Speed(x)), Csv(Effort(x)), x.Input > rates.LongThreshold ? T("长", "Long") : T("短", "Short"), x.Input, x.Cache, x.Input - x.Cache, x.Output, x.Reason, x.Total, x.Total - x.Cache, usd, cny, x.Write, CsvAmount(rates.UsdCny)));
        }
    }
    string ScopeNote => (page < 3 && MeasuringHere ? T(" · 计量时段", " · Timed task") : AccountCalendar ? T(" · 账号自然日", " · Account day") : "") +
        (page != 1 ? "" : inspect != null ? T(" · 单个会话", " · Single session") : query != "" || filter != 0 || focusGroup != null || zoomStart != null ? T(" · 会话筛选结果", " · Filtered sessions") : T(" · 会话汇总", " · Session summary"));
    void CopyStats()
    {
        var ticket = PrepareExport();
        if (ticket == null || !ConfirmExport(ticket))
            return;
        if (viewing == null && page != 5 || !ready || exportList.Count == 0)
        {
            Notify(T("所选范围暂无用量", "No usage in this range"));
            return;
        }
        var x = Totals.Sum(exportList, tariff, Now, 0);
        var caption = page == 5 ? DailyCaption : AccountCalendar ? $"Codex · {SpanLabel}{ScopeNote}" :
            $"Codex {viewing!.Title} · {SpanLabel}{ScopeNote}\n" + (picked == null ? T($"当前{viewing.Period}已用 {viewing.Used:0.#}%  剩余 {viewing.Left:0.#}%", $"{viewing.Period} · {viewing.Used:0.#}% used · {viewing.Left:0.#}% left") : T($"周期末次记录已用 {viewing.Used:0.#}%", $"Last cycle snapshot · {viewing.Used:0.#}% used"));
        var amount = x.Calls == x.Unpriced ? T("未定价", "Unpriced") : Cash(x) + T("，", " · ") + Converted(x);
        string msg = caption + "\n" +
         T($"{N(x.Calls)} 次请求  ·  {N(x.All)} Token\n缓存输入 {N(x.Cache)}  ·  非缓存输入 {N(x.Input - x.Cache)}\n输出 {N(x.Output)}（含推理 {N(x.Reason)}）\n输入缓存命中率 {Pct(x.Hit)}  ·  净用量 {N(x.Net)} Token\nAPI 等值费用 {amount}",
           $"{N(x.Calls)} {(x.Calls == 1 ? "request" : "requests")}  ·  {N(x.All)} tokens\nCached input {N(x.Cache)}  ·  Uncached input {N(x.Input - x.Cache)}\nOutput {N(x.Output)} (including {N(x.Reason)} reasoning tokens)\nCache hit rate {Pct(x.Hit)}  ·  Net {N(x.Net)} tokens\nEstimated API cost {amount}") +
         (x.Unpriced > 0 ? T($"（{x.Unpriced} 笔未定价）", $" ({x.Unpriced} unpriced)") : "");
        try
        {
            Clipboard.SetText(msg);
            Notify(T("已复制匿名用量摘要", "Anonymous summary copied"));
        }
        catch { Notify(T("剪贴板忙，请重试", "Clipboard busy. Try again.")); }
    }
    void Export()
    {
        if (exportList.Count == 0)
        {
            Notify(T("此范围内没有可导出的记录", "No records to export in this range"));
            return;
        }
        var ticket = PrepareExport();
        if (ticket == null)
            return;
        var snapshot = ticket.Rows;
        var prices = ticket.Prices;
        var file = new SaveFileDialog { Title = T("导出匿名明细 · ", "Export anonymous requests · ") + ExportTarget(), Filter = T("CSV 表格|*.csv", "CSV file|*.csv"), FileName = T("Codex用量-", "CodexUsage-") + DateTime.Now.ToString("yyyyMMdd-HHmmss", US) };
        if (file.ShowDialog(this) != true || !ConfirmExport(ticket))
            return;
        try
        {
            WriteCsv(file.FileName, snapshot, prices);
            Notify(T("已导出 " + N(snapshot.Length) + " 笔请求", $"Exported {N(snapshot.Length)} requests"));
        }
        catch (Exception e) { MessageBox.Show(this, T("无法导出。", "Export failed. ") + e.Message, T("Codex 用量助手", "Codex Usage Monitor")); }
    }
}
