using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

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
        if (HistoryOnly || CheckingIdentity)
        {
            container.Child = null;
            return;
        }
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
        // The overview always shows the last 15 minutes.
        speedRange = monitorTab = 0;
        Go(7);
    }
    static string Eta(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 31536000));
        return t.Days > 0 ? T($"{t.Days} 天 {t.Hours} 小时", $"{t.Days}d {t.Hours}h") : t.Hours > 0 ? T($"{t.Hours} 小时 {t.Minutes} 分", $"{t.Hours}h {t.Minutes}m") : T($"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} 分钟", $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} min");
    }
    internal sealed record QuotaForecast(string Title, string Detail, bool Paused, bool Warning, bool Snapshot = false);
    static string SnapshotStatus(bool offline, bool readFailed) => offline ? T("离线快照", "Offline snapshot") :
        readFailed ? T("本机读取失败", "Local scan failed") : T("等待新快照", "Awaiting sync");

    static QuotaForecast PendingForecast => new(T("等待新读数 · 预测暂停", "Awaiting sync · Forecast paused"),
        T("新周期额度尚未确认", "New balance unconfirmed"), true, true, true);
    QuotaForecast ForecastFor(Limit q, IReadOnlyList<Limit> limits, Pace pace) => refreshPending
        ? PendingForecast
        : DescribeForecast(q, limits, pace, Now, fallback, fetchFailed);

    // A rate is measured against the accounting cycle only. Any exhausted
    // window takes precedence, including the last to reset if both are empty.
    internal static QuotaForecast DescribeForecast(Limit primary, IReadOnlyList<Limit> limits, Pace pace, long now, bool offline, bool readFailed)
    {
        var tightest = MiniLimits.Tightest(limits, now) ?? primary;
        var stale = limits.FirstOrDefault(x => x.Reset > now && (x.Stamp < now - 600 || x.Stamp > now));
        if (offline || readFailed || stale != null || primary.Reset <= now || primary.Stamp < now - 600 || primary.Stamp > now)
        {
            return new(SnapshotStatus(offline, readFailed) + T(" · 预测暂停", " · Forecast paused"),
                T("最后记录  ", "Last reading  ") + DateLabel((stale ?? primary).Stamp), true, true, true);
        }
        if (tightest.Left == 0)
            return new(OtherQuotaLabel(tightest), ResetLabel(tightest), true, true);

        string scope = MonitorRules.WindowLabel(primary) + " · ";
        if (pace.SecondsLeft is not long seconds || seconds <= 0)
            return new(scope + (pace.QuotaPerHour == 0 ? T("近期持平", "No recent change") : T("等待更多数据", "Collecting data")),
                ResetLabel(primary), false, false);
        if (seconds >= primary.Reset - now)
            return new(scope + T("预计可用到重置", "On track until reset"), ResetLabel(primary), false, false);
        return new(scope + T($"预计 {Eta(seconds)} 后用完", $"Est. {Eta(seconds)} left"),
            T("预计耗尽于 ", "Est. depletion  ") + DateLabel(now + seconds), false, true);
    }
    static string ResetLabel(Limit q) => T("重置  ", "Resets  ") + DateLabel(q.Reset);
    FrameworkElement PaceLine(Pace p, QuotaForecast forecast)
    {
        var badge = Row(Icon("pulse", Teal, 17), Pad(Txt(T("近 15 分钟", "Last 15 min"), 12.5, Sub, true), 7));
        var tokens = FitMetric(Txt(Num(p.TokensPerMinute) + T(" Token / 分", " tokens/min"), 13, Ink, true));
        var cost = FitMetric(Txt(PaceCost(p) + T(" / 时", "/hr"), 13, Ink, true));
        tokens.HorizontalAlignment = cost.HorizontalAlignment = HorizontalAlignment.Center;
        string title = forecast.Paused ? T("额度预测暂停", "Quota forecast paused") : forecast.Title;
        string detail = !forecast.Paused ? forecast.Detail : forecast.Snapshot
            ? T("同步最新数据后恢复", "Resumes after a fresh sync")
            : T("额度重置并同步后恢复", "Resumes after reset and sync");
        var status = Stack(FitMetric(Txt(title, 13, forecast.Warning ? Warm : Teal, true)),
            Pad(FitMetric(Txt(detail, 12, Sub)), 0, 2));
        var open = Row(Txt(T("额度监测", "Quota"), 12.5, Purple, true), Pad(Icon("next", Purple, 14), 4));
        var content = Col("a 1.5* 1* 1 2.15* a", Pad(badge, 6, 0, 8), tokens, Pad(cost, 5, 0, 5),
            new Border { Background = B(Line), Height = 28 }, Pad(Mid(status), 16, 0, 6), Pad(open, 4, 0, 5));
        string hint = T("查看近 15 分钟的消耗与额度预测", "View usage and quota estimates for the last 15 minutes") +
            "\n" + forecast.Title + " · " + forecast.Detail + (forecast.Paused ? "" : "\n" + p.Hint);
        return Box(FullRow(content, OpenSpeed, hint, 55), Card, 11, 0, Line);
    }
    FrameworkElement WindowBalances(IReadOnlyList<Limit> limits)
    {
        var balances = Stack();
        foreach (var q in limits)
        {
            var tone = q.Left <= prefs.LowLimit ? Warm : Teal;
            string used = T($"已用 {QuotaPercent(q.Used)}", $"{QuotaPercent(q.Used)} used");
            string left = T($"剩余 {QuotaPercent(q.Left)}", $"{QuotaPercent(q.Left)} left");
            var scope = Row(Txt(MonitorRules.WindowLabel(q), 14, Ink, true));
            if (q.Left == 0)
                scope.Children.Add(Pad(Chip(T("已耗尽", "Exhausted"), Warm, Light), 8));
            else if (limits.Count > 1 && q == limits[0])
                scope.Children.Add(Pad(Chip(T("统计周期", "Main cycle")), 8));
            var row = Col("1.4* .9* 1.2* .9* 1.25*", Pad(FitMetric(scope), 0, 0, 12), FitMetric(Txt(left, 14, tone, true)),
                Pad(Bar(q.Left / 100, tone, 6), 0, 0, 16), FitMetric(Txt(used, 12, Sub)),
                End(FitMetric(Txt(ResetLabel(q), 12.5, q.Left == 0 ? Warm : Ink, q.Left == 0))));
            if (balances.Children.Count > 0)
                balances.Children.Add(Divider());
            balances.Children.Add(Tip(Pad(row, 1, 9, 1, 9),
                OtherQuotaLabel(q) + " · " + ResetLabel(q) + "\n" + T("最后记录  ", "Last reading  ") + DateLabel(q.Stamp)));
        }
        if (fallback || limits.Any(x => x.Stamp < Now - 600 || x.Stamp > Now))
            balances.Children.Add(AccountNote(T("上次同步的快照，当前状态可能已变化。", "Last synced readings. Status may have changed."), Warm));
        var card = PanelCard(balances);
        card.Padding = Sp(16, 6, 16, 6);
        return card;
    }
    UIElement MonitoringView()
    {
        if (HistoryOnly)
        {
            var actions = Row(ActionButton(T("连接设置", "Connection settings"), OpenSetup, "settings", true));
            if (windows.Count > 0)
                actions.Children.Add(Pad(ActionButton(T("周期历史", "Cycle history"), ReturnHistory, "clock"), 10));
            var intro = Row(Box(Icon("pulse", Purple, 18), Tint, 8, 8), Pad(Txt(T("仅查看本机历史", "Local history only"), 16, Ink, true), 10));
            string note = T("额度监测需要连接 Codex。在「连接设置」中确认程序路径，选择「连接并同步」即可查看当前额度和消耗预测。",
                "Quota tracking requires a Codex connection. In Connection settings, confirm the executable and choose “Connect and sync” to see balances and forecasts.");
            var guide = Pad(PanelCard(Stack(intro, Pad(AccountNote(note), 0, 12, 0, 16), actions), 22), 0, 16);
            guide.VerticalAlignment = VerticalAlignment.Top;
            return guide;
        }
        if (CheckingIdentity)
            return IdentityPanel();
        var q = Active();
        var limits = ActiveLimits();
        if (monitorTab == 2 && accountId > 0)
            return ResetsPanel();
        if (q == null)
            return Stack(getting ? Empty(T("正在同步当前账号的额度…", "Checking account quota…")) : EmptyGuide(false), Pad(SurgePanel(), 0, 13));
        if (accountOverlap)
        {
            var message = accounts.Conflict(q)
                ? T("多个账号的额度周期重合，暂时无法分账号预测。", "Multiple accounts share this cycle. Per-account forecasts are paused.")
                : T("暂时无法核对周期归属，预测已暂停。", "Cycle ownership could not be verified. Forecasts are paused.");
            return Stack(WindowBalances(limits), Pad(Empty(message), 0, 14));
        }
        if (monitorTab == 1)
            return EfficiencyPanel(q);
        var minutes = paceSpans[speedRange];
        var speed = WindowPace(minutes);
        var measured = speed.Measured;
        var forecast = ForecastFor(q, limits, speed);
        string scope = MonitorRules.WindowLabel(q);
        var control = Switcher(new[] { T("15 分钟", "15 min"), T("1 小时", "1 hr"), T("3 小时", "3 hr") }, speedRange, i => { speedRange = i; Render(); }, true);
        var accountTag = Tip(Chip(ActiveAccountLabel()), ActiveAccountLabel());
        accountTag.MaxWidth = 136;
        var heading = Col("* a", FitMetric(Row(Txt(T("消耗速度", "Usage rate"), 16, Ink, true), Pad(accountTag, 9), Pad(Txt(scope, 12.5, Sub), 8))), control);
        var paceStats = Col("* 14 * 14 *", SpeedBox(T("Token / 分钟", "Tokens/min"), Num(speed.TokensPerMinute), T($"{N(measured.Calls)} 次请求", $"{N(measured.Calls)} requests"), Purple), new Grid(),
            SpeedBox(T("API 等值 / 小时", "Est. USD/hr"), PaceCost(speed), T("本时段 ", "In range  ") + Cash(measured), Teal), new Grid(),
            SpeedBox(T($"{scope}消耗 / 小时", $"{scope} quota used/hr"), speed.QuotaPerHour is { } rate ? T($"{rate:0.##} 个百分点", $"{rate:0.##} pts") : "—",
                T($"已用 {QuotaPercent(q.Used)} · 剩余 {QuotaPercent(q.Left)}", $"{QuotaPercent(q.Used)} used · {QuotaPercent(q.Left)} left"), Warm));
        var estimate = Stack(FitMetric(Txt(forecast.Title, 17, forecast.Warning ? Warm : Ink, true)),
            Pad(FitMetric(Txt(forecast.Detail, 12.5, Sub)), 0, 4));
        FrameworkElement available;
        if (forecast.Snapshot)
            available = refreshPending && !offline || getting ? Chip(T("同步中…", "Syncing…")) :
                ActionButton(T("重新同步", "Sync again"), Manual, "refresh");
        else if (forecast.Paused)
            available = Chip(T("预测暂停", "Forecast paused"), Warm, Light);
        else
        {
            var value = speed.TokensLeft == null ? null : EstimateValue(q, currentSum);
            string tokens = speed.TokensLeft is { } n ? (limits.Count > 1 ? scope + " · " : "") +
                T($"约 {Num(n)} Token", $"≈ {Num(n)} tokens") : T("剩余用量待估算", "No estimate yet");
            string cost = value != null ? T("约合 ", "≈ ") + USD(value.Value) + T(" API 等值", " in API usage") : T("API 等值暂无法估算", "API estimate unavailable");
            available = FitMetric(Stack(End(Txt(tokens, 15, Purple, true)), Pad(End(Txt(cost, 12, Sub)), 0, 5)));
        }
        var outlook = Col("1.6* 1*", estimate, End(available));
        string hint = forecast.Snapshot ? T("同步最新额度与本机用量后恢复预测。", "Forecasts resume after quota and local activity sync.") :
            forecast.Paused ? T("上方速度反映所选时段的历史消耗。额度重置并同步后恢复预测。", "Rates reflect past activity in the selected interval. Forecasts resume after reset and sync.") :
            speed.Hint + T("。耗尽预测需要至少 5 分钟的记录和 1 个百分点的变化。", ". Time estimates need 5 minutes of readings and a 1-point change.");
        var main = PanelCard(Stack(heading, Pad(paceStats, 0, 12), Pad(outlook, 3, 15, 3, 11), Pad(AccountNote(hint), 3)), 16);
        var lower = Stack();
        lower.Children.Add(Col("* a", FitMetric(Row(Txt(T("额度变化", "Quota history"), 15, Ink, true), Pad(Chip(T($"{scope}剩余", $"{scope} left"), Teal, Aqua), 9))), Txt(T("最后记录  ", "Last reading  ") + DateLabel(q.Stamp), 12, Sub)));
        lower.Children.Add(Pad(BuildTrace(QuotaTrail(q)), 0, 9));
        if (archive.Failed)
            lower.Children.Add(AccountNote(T("本地快照文件暂时无法读写，仅显示当前可用记录。", "Local snapshots unavailable. Showing accessible records only."), Warm));
        return Stack(WindowBalances(limits), Pad(main, 0, 16), Pad(PanelCard(lower, 16), 0, 16), Pad(SurgePanel(), 0, 16));
    }
    Border SpeedBox(string caption, string number, string label, string tone)
    {
        var amount = FitMetric(Txt(number, 21, Ink, true));
        amount.Height = Math.Ceiling(30 * FontScale);
        return Box(Stack(Col("a *", Dot(tone, 6), Pad(Tip(FitMetric(Txt(caption, 12, Sub)), caption), 6)),
            Pad(Tip(amount, number), 0, 5), Pad(Tip(FitMetric(Txt(label, 12, Sub)), label), 0, 4)), PanelTint, 9, 13);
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
