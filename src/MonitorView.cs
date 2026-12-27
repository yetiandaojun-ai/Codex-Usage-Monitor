using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UsageDesk;
public partial class Dashboard
{
    int monitorTab, speedRange, efficiencyScope;
    Limit? monitorSelection;
    void ToggleTrace(Limit q)
    {
        monitorSelection = SameView(q, monitorSelection) ? null : q;
        Render(false);
    }
    static readonly int[] paceSpans = { 15, 60, 180 };
    FrameworkElement? monitorTools;
    bool monitorDark, monitorEnglish;
    Border? monitorTabs;
    void MonitorToolbar()
    {
        if (monitorTools == null || monitorDark != Dark || monitorEnglish != English || container.Child != monitorTools)
        {
            monitorDark = Dark;
            monitorEnglish = English;
            monitorTabs = Switcher(new[] { T("消耗预测", "Forecast"), T("额度效率", "Quota value"), T("重置记录", "Resets") }, monitorTab, SelectMonitor);
            monitorTools = Pad(Col("a * a", monitorTabs, new Grid(), ActionButton(T("异常提醒", "Alerts"), SurgeSettings, "pulse")), 22, 13, 22, 13);
        }
        SetOption(monitorTabs!, monitorTab);
        if (container.Child != monitorTools)
            container.Child = monitorTools;
    }
    void SelectMonitor(int i)
    {
        if (monitorTab == i)
            return;
        monitorTab = i;
        Render(true);
    }
    void OpenSpeed()
    {
        monitorTab = 0;
        Go(7);
    }
    static string Eta(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 31536000));
        return t.Days > 0 ? T($"{t.Days} 天 {t.Hours} 小时", $"{t.Days}d {t.Hours}h") : t.Hours > 0 ? T($"{t.Hours} 小时 {t.Minutes} 分", $"{t.Hours}h {t.Minutes}m") : T($"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} 分钟", $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} min");
    }
    string Outlook(Pace p, Limit q)
    {
        if (q.Left == 0)
            return T("额度已用完", "Quota used up");
        if (p.SecondsLeft == null)
            return fallback || fetchFailed ? T("等待重新同步", "Awaiting sync") :
                p.QuotaPerHour == 0 ? T("近期额度持平", "No recent change") : T("等待更多数据", "Collecting data");
        return p.SecondsLeft >= q.Reset - Now ? T("预计可用到重置", "On track until reset") : T($"预计 {Eta(p.SecondsLeft.Value)} 后用完", $"Est. {Eta(p.SecondsLeft.Value)} left");
    }
    FrameworkElement PaceLine()
    {
        var q = Active();
        var p = CurrentPace();
        if (q == null)
            return Empty(T("正在同步当前账号", "Checking account…"));
        var badge = Row(Icon("pulse", Teal, 16), Pad(Txt(T("近 15 分钟", "Last 15 min"), 12.5, Sub, true), 7));
        var content = Col("a 1.27* 1* 1.46* a", badge, End(Txt(Num(p.TokensPerMinute) + T(" Token / 分", " tokens/min"), 12.5, Ink, true)), End(Txt(PaceCost(p) + T(" / 时", "/hr"), 12.5, Ink, true)),
            End(Txt(Outlook(p, q), 12.5, p.SecondsLeft < q.Reset - Now ? Warm : Teal, true)), Pad(Row(Txt(T("额度监测", "Quota"), 12.5, Purple, true), Pad(Icon("next", Purple, 14), 4)), 15));
        var b = FullRow(content, OpenSpeed, T("查看用量速度、预测和异常记录", "View usage rates, forecasts and alerts") + "\n" + p.Hint, 42);
        return Box(b, Card, 10, 0, Line);
    }
    FrameworkElement WindowBalances()
    {
        var balances = Stack();
        foreach (var q in ActiveLimits().OrderBy(x => x.Minutes))
        {
            var tone = q.Left <= prefs.LowLimit ? Warm : Teal;
            string amount = T($"已用 {q.Used:0.#}% · 剩余 {q.Left:0.#}%", $"{q.Used:0.#}% used · {q.Left:0.#}% left");
            string state = q.Left <= 0 ? T("限用至 ", "Blocked until ") : T("重置 ", "Resets ");
            balances.Children.Add(Pad(Col("1* 1.5* a", Txt(MonitorRules.WindowLabel(q), 13, Ink, true),
                Txt(amount, 13, tone, true), End(Txt(state + DateLabel(q.Reset), 12.5, q.Left <= 0 ? Warm : Sub))), 2, 5, 2, 5));
        }
        if (fallback)
            balances.Children.Add(AccountNote(T("上次同步的快照，当前状态可能已变化。", "Last synced readings. Status may have changed."), Warm));
        return PanelCard(balances, 12);
    }
    UIElement MonitoringView()
    {
        var q = Active();
        if (monitorTab == 2)
            return ResetsPanel();
        if (q == null)
            return Stack(Empty(T("尚未确认当前账号，请刷新额度后重试。", "Refresh the quota to confirm the current account.")), Pad(SurgePanel(), 0, 13));
        if (accountOverlap)
            return Stack(WindowBalances(), Empty(T("当前账号的周期归属冲突，无法可靠估算。", "A cycle matches multiple accounts. Forecast unavailable.")));
        if (monitorTab == 1)
            return EfficiencyPanel(q);
        var minutes = paceSpans[speedRange];
        var speed = WindowPace(minutes);
        var measured = speed.Measured;
        var control = Switcher(new[] { T("15 分钟", "15 min"), T("1 小时", "1 hr"), T("3 小时", "3 hr") }, speedRange, i => { speedRange = i; Render(); }, true);
        var accountTag = Tip(Chip(ActiveAccountLabel()), ActiveAccountLabel());
        accountTag.MaxWidth = 136;
        var heading = Col("* a", Row(Txt(T("实时消耗", "Usage rate"), 16, Ink, true), Pad(accountTag, 9), Pad(Txt(MonitorRules.WindowLabel(q), 12.5, Sub), 8)), control);
        var paceStats = Col("* 14 * 14 *", SpeedBox(T("Token / 分钟", "Tokens/min"), Num(speed.TokensPerMinute), T($"{N(measured.Calls)} 次请求", $"{N(measured.Calls)} requests"), Purple), new Grid(),
            SpeedBox(T("API 等值 / 小时", "Est. USD/hr"), PaceCost(speed), T("本时段 ", "In range  ") + Cash(measured), Teal), new Grid(),
            SpeedBox(T("额度消耗 / 小时", "Quota used / hr"), speed.QuotaPerHour is { } rate ? T($"{rate:0.##} 个百分点", $"{rate:0.##} pts") : "—", T($"已用 {q.Used:0.#}% · 剩余 {q.Left:0.#}%", $"{q.Used:0.#}% used · {q.Left:0.#}% left"), Warm));
        bool warning = speed.SecondsLeft < q.Reset - Now;
        var estimate = Stack(Txt(Outlook(speed, q), 17, warning ? Warm : Ink, true),
            Pad(Txt(speed.SecondsLeft is long left && left > 0 && left < q.Reset - Now ? T("预计耗尽于 ", "Est. depletion  ") + DateLabel(Now + left) : T("预计重置  ", "Resets  ") + DateLabel(q.Reset), 12, Sub), 0, 5));
        var value = speed.TokensLeft == null ? null : EstimateValue(q, currentSum);
        var available = Stack(End(Txt(speed.TokensLeft is { } n ? T($"约 {Num(n)} Token", $"≈ {Num(n)} tokens") : T("剩余用量待估算", "No estimate yet"), 15, Purple, true)),
            Pad(End(Txt(value != null ? T("约合 ", "≈ ") + USD(value.Value) + T(" API 费用", " in API usage") : T("API 等值暂无法估算", "API estimate unavailable"), 12, Sub)), 0, 5));
        var outlook = Col("* a", estimate, available);
        var main = PanelCard(Stack(heading, Pad(paceStats, 0, 12), Pad(outlook, 3, 15, 3, 11),
            Pad(AccountNote(speed.Hint + T("。耗尽预测依据所选时段内至少 5 分钟、1 个百分点的变化。", ". Time estimates need at least 5 minutes of readings and a 1-point change.")), 3)), 16);
        var lower = Stack();
        lower.Children.Add(Col("* a", Row(Txt(T("额度变化", "Quota history"), 15, Ink, true), Pad(Chip(T("本轮剩余", "Left this cycle"), Teal, Aqua), 9)), Txt(T("最后记录  ", "Last seen  ") + DateLabel(q.Stamp), 12, Sub)));
        lower.Children.Add(Pad(BuildTrace(QuotaTrail(q)), 0, 9));
        if (archive.Failed)
            lower.Children.Add(AccountNote(T("本地快照文件暂时无法读写，仅显示当前可用记录。", "Local snapshots unavailable. Showing accessible records only."), Warm));
        return Stack(WindowBalances(), Pad(main, 0, 16), Pad(PanelCard(lower, 16), 0, 16), Pad(SurgePanel(), 0, 16));
    }
    Border SpeedBox(string caption, string number, string label, string tone)
    {
        var amount = new Viewbox
        {
            Child = Txt(number, 21, Ink, true),
            HorizontalAlignment = HorizontalAlignment.Left,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            Height = Math.Ceiling(30 * FontScale)
        };
        return Box(Stack(Col("a *", Dot(tone, 6), Pad(Tip(Txt(caption, 12, Sub), caption), 6)),
            Pad(Tip(amount, number), 0, 5), Pad(Tip(Txt(label, 12, Sub), label), 0, 4)), PanelTint, 9, 13);
    }
    UIElement EfficiencyPanel(Limit q)
    {
        var view = ReadSamples(q).whole;
        var toggle = Switcher(new[] { T("同套餐", "Same plan"), T("相近用法", "Similar usage") }, efficiencyScope, i => { efficiencyScope = i; Render(); }, true);
        var root = Stack();
        var grid = Stack(Col("* a", Txt(T("每消耗 1% 额度的本机用量", "Local usage per 1%"), 16, Ink, true), toggle));
        bool similar(YieldSample s) => s.Model == view.Model && Math.Abs(s.FastShare - view.FastShare) <= 10 && Math.Abs(s.LongShare - view.LongShare) <= 15
            && s.Hit != null && view.Hit != null && Math.Abs(s.Hit.Value - view.Hit.Value) <= 2;
        var other = windows.Where(x => x.Plan == q.Plan && x.Minutes == q.Minutes && !SameView(x, q) && !accounts.Conflict(x))
            .Select(x => (q: x, s: ReadSamples(x).whole)).Where(p => p.s.Reliable && (efficiencyScope == 0 || similar(p.s))).ToList();
        var reference = other.Where(x => x.s.UsdUnit != null).Select(x => x.s.UsdUnit!.Value).OrderBy(x => x).ToList();
        decimal? baseline = reference.Count == 0 ? null : (reference[reference.Count / 2] + reference[(reference.Count - 1) / 2]) / 2;
        decimal? diff = view.Reliable && baseline > 0 && view.UsdUnit != null ? (view.UsdUnit / baseline - 1) * 100 : null;
        var summary = Col("* 14 * 14 *", SpeedBox(T("本轮每 1% · API 等值", "Est. cost per 1%"), view.Reliable && view.UsdUnit is { } usd ? USD(usd) : "—", T($"观察到 {view.Delta:0.#} 个百分点", $"Observed {view.Delta:0.#} points"), Purple), new Grid(),
            SpeedBox(T("历史中位数", "Historical median"), baseline is { } b ? USD(b) : "—", T($"{reference.Count} 个可比周期", reference.Count == 1 ? "1 prior cycle" : $"{reference.Count} prior cycles"), Teal), new Grid(),
            SpeedBox(T("本轮相对变化", "vs. median"), diff is { } rel ? rel.ToString("+0.0;-0.0;0") + "%" : "—", diff == null ? T("样本不足", "Insufficient data") : view.Delta < 10 || reference.Count < 2 ? T("样本较少，仅供参考", "Small sample") : diff < 0 ? T("单位额度等值降低", "Lower value per point") : T("单位额度等值持平或提高", "Stable or higher value"), diff < 0 ? Warm : Teal));
        grid.Children.Add(Pad(summary, 0, 13));
        grid.Children.Add(Pad(AccountNote(T("近 30 天同套餐记录，含待归属周期。已用比例回落超过 1 个百分点时重新取样。其他设备、价格和任务差异都会影响对比。", "Last 30 days on this plan, including unassigned cycles. A drop of over 1 point in reported usage restarts sampling. Other devices, pricing and workloads can affect comparisons.")), 1, 11));
        root.Children.Add(PanelCard(grid));
        string spec = "1.34* 1.3* .83* .93* .65* .85* 1.13* 1.08*";
        var table = Stack(Col("a *", Txt(T("周期对比", "Cycles"), 15, Ink, true), Pad(Txt(T("点击一行查看剩余额度曲线", "Select a row for quota history"), 12, Sub), 12)));
        table.Children.Add(HeadRow(Col(spec, Txt(T("预定重置", "Resets"), 12, Sub), Txt(T("主要模型", "Top model"), 12, Sub), End(Txt(T("额度变化", "Used"), 12, Sub)), End(Txt(T("命中率", "Hit rate"), 12, Sub)), End(Txt(T("加速", "Fast"), 12, Sub)), End(Txt(T("长上下文", "Long"), 12, Sub)), End(Txt("Token/1%", 12, Sub)), End(Txt("USD/1%", 12, Sub)))));
        void Add(Limit w, YieldSample s, bool active)
        {
            var line = Col(spec, Txt(active ? T("当前周期", "Current") : DateLabel(w.Reset), 12, active ? Purple : Sub, true), Tip(Txt(s.Model.Replace("gpt-", ""), 12), s.Model),
                End(Txt($"{s.Delta:0.#}%", 12)), End(Txt(Pct(s.Hit), 12)), End(Txt($"{s.FastShare:0.#}%", 12)), End(Txt($"{s.LongShare:0.#}%", 12)),
                End(Txt(s.Reliable ? Num(s.TokenUnit) : "—", 12)), End(Txt(s.Reliable && s.UsdUnit is { } amt ? USD(amt) : "—", 12, Purple, true)));
            var row = FullRow(line, () => ToggleTrace(w), T($"{DateLabel(s.Since)} 至 {DateLabel(s.End)} · {N(s.Calls)} 次请求\n{s.Model} · 加速和长上下文均按请求数占比", $"{DateLabel(s.Since)} to {DateLabel(s.End)} · {N(s.Calls)} requests\n{s.Model} · Fast and long-context shares use request counts"), 44);
            table.Children.Add(row);
            if (SameView(w, monitorSelection))
            {
                row.Background = B(Tint);
                var caption = Col("* a", Txt(T($"观察时间  {DateLabel(s.Since)}  —  {DateLabel(s.End)}", $"Observed  {DateLabel(s.Since)}  —  {DateLabel(s.End)}"), 12, Sub), Txt(N(s.Calls) + T(" 次请求", " requests"), 12, Sub));
                table.Children.Add(Pad(Box(Stack(caption, Pad(BuildTrace(QuotaTrail(w)), 0, 6)), PanelTint, 10, 11), 0, 6, 0, 7));
            }
            table.Children.Add(Divider());
        }
        Add(q, view, true);
        foreach (var item in other)
            Add(item.q, item.s, false);
        table.Children.Add(Pad(AccountNote(T("相近用法要求主要模型相同，缓存命中率相差不超过 2 个百分点，加速与长上下文请求占比分别相差不超过 10 和 15 个百分点。至少需要 8 笔请求、2 分钟和 3 个百分点的变化。", "Similar usage matches the top model and allows gaps of 2 points for cache hits, 10 for accelerated requests and 15 for long context. Each cycle needs 8 requests, 2 minutes and a 3-point quota change.")), 2, 11));
        root.Children.Add(Pad(PanelCard(table), 0, 16));
        return root;
    }
    UIElement ResetsPanel()
    {
        var q = Active();
        var timeline = archive.Timeline(accountId, Now);
        var changes = timeline.Where(c => c.Before != null && c.After != null && c.After < c.Before).ToList();
        bool anyCards = archive.Reads.Any(r => r.Owner == accountId && r.Reading.Stamp >= Now - Journal.HistorySeconds &&
            r.Reading.Stamp <= Now && r.Reading.Cards != null);
        bool known = accountId > 0 && archive.Reads.Any(r => r.Owner == accountId &&
            r.Reading.Stamp >= Now - Journal.HistorySeconds && r.Reading.Stamp <= Now);
        var intro = Col("* 14 * 14 *", SpeedBox(T("可用重置卡", "Reset credits"), q?.Cards is { } n ? n + T(" 张", "") : "—", fallback ? T("等待同步", "Waiting for sync") : T("同步于 ", "Synced ") + Clock(live?.Stamp ?? 0), Purple), new Grid(),
            SpeedBox(T("记录到的卡数减少", "Credit decreases"), anyCards ? changes.Sum(x => (long)x.Before!.Value - x.After!.Value) + T(" 张", "") : "—", T("近 30 天", "Last 30 days"), Teal), new Grid(),
            SpeedBox(T("疑似提前重置", "Likely early resets"), known ? timeline.Count(x => x.Early) + T(" 次", "") : "—", T("近 30 天", "Last 30 days"), Warm));
        var records = Stack(Row(Txt(T("重置与卡数变化", "Resets and credits"), 15, Ink, true), Pad(Chip(accountId > 0 ? ActiveAccountLabel() : T("账号未确认", "Unconfirmed")), 9)));
        string spec = "1.2* 1.25* 1.2* 1.2* .86*";
        if (timeline.Count == 0)
            records.Children.Add(Pad(Empty(T("从首次同步起记录，近期尚未观察到变化。", "Tracking started at first sync. No recent changes.")), 0, 13));
        else
        {
            records.Children.Add(HeadRow(Col(spec, Txt(T("发现时间", "Observed"), 12, Sub), Txt(T("变化类型", "Event"), 12, Sub), Txt(T("原定重置", "Old reset"), 12, Sub), Txt(T("新重置时间", "New reset"), 12, Sub), End(Txt(T("卡数", "Credits"), 12, Sub)))));
            foreach (var e in timeline)
            {
                var label = e.Early ? T("可能提前重置", "Likely reset") : e.NewCycle ? T("周期变化", "New cycle") : e.After > e.Before ? T("卡数增加", "Credits up") : T("卡数减少", "Credits down");
                records.Children.Add(Pad(Col(spec, Txt(DateLabel(e.Time), 12), Txt(label, 12.5, e.Early ? Warm : Purple, true), Txt(DateLabel(e.Prior), 12), Txt(DateLabel(e.Next), 12),
                    End(Txt((e.Before?.ToString() ?? "—") + " → " + (e.After?.ToString() ?? "—"), 12, Ink, true))), 6, 11, 6, 11));
                records.Children.Add(Divider());
            }
        }
        records.Children.Add(Pad(AccountNote(T("仅记录同步时观察到的变化。发现时间可能晚于实际操作，提前重置与卡数减少分别统计，不能单凭周期变化确认用卡。", "Changes are recorded when detected at sync, which may be later than the event. Early resets and credit drops are tracked separately. A reset alone cannot confirm that a credit was used.")), 2, 12));
        if (archive.Failed)
            records.Children.Add(AccountNote(T("本地快照文件暂时无法读写，历史变化可能不完整。", "Local snapshots unavailable. History may be incomplete."), Warm));
        return Stack(intro, Pad(PanelCard(records), 0, 16));
    }
    FrameworkElement BuildTrace(List<Limit> trail) => new BalanceChart(trail, Dark) { Height = 162 };
}
