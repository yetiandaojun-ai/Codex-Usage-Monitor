using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Collections.Generic;
namespace UsageDesk;
public partial class Dashboard
{
    string? dayPlan;
    // null means "not confirmed". Only a user click on 全部 may select every local plan.
    bool explicitDayPlan, updatingFilterState;
    static WrapPanel OptionsRow() => new() { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal };
    int days = 30, dayIndex, dayMetric;
    static string[] dailyFields => English ? new[] { "Total", "Net", "Est. USD" } :
        new[] { "总 Token", "净 Token", "API 等值" };
    bool dailyDirty = true;
    DateTime shownDate = DateTime.Today;
    DateTime? daySelected;
    List<Entry> dayRows = new();
    List<(Limit Window, List<Entry> Rows)> dayBreakdown = new();
    long daySince;
    // Drilldown, summary and CSV must use exactly the same rows, even if
    // the journal publishes another snapshot while the page is rendering.
    internal static List<(Limit Window, List<Entry> Rows)> DailySnapshot(
        IEnumerable<Limit> periods, string plan, long start, long now, Func<Limit, List<Entry>> read)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(Limit Window, List<Entry> Rows)>();
        foreach (var period in periods)
        {
            if ((plan.Length > 0 && period.Plan != plan) || period.Reset + 10 <= start)
                continue;
            var rows = read(period).Where(r => r.Time >= start && r.Time <= now && seen.Add(r.Id)).ToList();
            if (rows.Count > 0)
                result.Add((period, rows));
        }
        return result;
    }
    string DayName => dayPlan switch { null => T("未选择套餐", "No plan selected"), "" => T("全部套餐", "All plans"), _ => PlanLabel(dayPlan) };
    string DailyCaption => "Codex · " + DayName + " · " + (daySelected?.ToString("yyyy-MM-dd", US) ?? T($"最近 {days} 个自然日", $"Last {days} calendar days"));
    string? dailyToolsKey;
    Grid? dailyToolsHost;
    readonly Dictionary<string, RadioButton> planButtons = new();
    readonly Dictionary<int, RadioButton> dateButtons = new();
    static int PlanRank(string key) => key switch
    {
        "free" => 0,
        "go" => 1,
        "plus" => 2,
        "prolite" => 3,
        "pro" => 4,
        "promax" => 5,
        "team" => 6,
        "business" => 7,
        "enterprise" => 8,
        _ => 9
    };
    static string PlanLabel(string key)
    {
        if (key.Length == 0)
            return T("未标注", "Unlabeled");
        string label = new Limit(0, 1, 0, key, 0).Title;
        return label == "Codex" ? key : label;
    }
    static bool SameView(Limit a, Limit? b) => b != null && a.Plan == b.Plan && a.Same(b);
    void SyncDefaultPlan(Limit? q)
    {
        if (explicitDayPlan)
            return;
        string? next = string.IsNullOrWhiteSpace(q?.Plan) ? null : q.Plan;
        if (next == dayPlan)
            return;
        dayPlan = next;
        dailyDirty = true;
    }
    void ChooseDays(int n, string? plan)
    {
        if (plan != dayPlan)
            explicitDayPlan = plan != null;
        if (dayPlan == plan && days == n)
            return;
        if (n != days)
        {
            dayIndex = 0;
            daySelected = null;
        }
        dayPlan = plan;
        days = n;
        dailyDirty = true;
        Render(true);
    }
    RadioButton FilterButton(string caption, string name, bool accent, Action action)
    {
        var b = new RadioButton
        {
            Content = caption,
            Style = (Style)FindResource(accent ? "PlanOption" : "PeriodOption"),
            Foreground = B(Sub),
            Tag = accent ? B(ActionColor) : B(Card),
            FontSize = 13 * FontScale,
            Height = Math.Max(30, Math.Ceiling(26 * FontScale)),
            BorderBrush = B(accent ? W : Purple)
        };
        System.Windows.Automation.AutomationProperties.SetName(b, name);
        b.Checked += (_, _) => { if (!updatingFilterState) action(); };
        b.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == System.Windows.Input.Key.Enter)
            {
                b.IsChecked = true;
                args.Handled = true;
                return;
            }
            if (b.Parent is not Panel parent || args.Key is not (System.Windows.Input.Key.Left or System.Windows.Input.Key.Right or System.Windows.Input.Key.Home or System.Windows.Input.Key.End))
                return;
            var items = parent.Children.OfType<RadioButton>().Where(t => t.IsEnabled && t.Visibility == Visibility.Visible).ToList();
            if (items.Count == 0)
                return;
            int step = args.Key == System.Windows.Input.Key.Left ? -1 : 1;
            int index = args.Key == System.Windows.Input.Key.Home ? 0 : args.Key == System.Windows.Input.Key.End ? items.Count - 1 : (items.IndexOf(b) + step + items.Count) % items.Count;
            args.Handled = true;
            var other = items[index];
            other.Focus();
            other.IsChecked = true;
        };
        return b;
    }
    Border FilterStrip(Panel content, string label)
    {
        System.Windows.Input.KeyboardNavigation.SetTabNavigation(content, System.Windows.Input.KeyboardNavigationMode.Once);
        var stripColor = UiStyle.Hex(UiStyle.Mix(UiStyle.Decode(Card), UiStyle.Decode(Dark ? "#000000" : Purple), Dark ? .28 : .10));
        var shell = Mid(Box(content, stripColor, 10, 3));
        System.Windows.Automation.AutomationProperties.SetName(shell, label);
        return shell;
    }
    void DailyTools()
    {
        if (ready)
            SyncDefaultPlan(Active());
        var keys = windows.Select(w => w.Plan).Where(k => k.Length > 0)
            .Concat(string.IsNullOrEmpty(dayPlan) ? Array.Empty<string>() : new[] { dayPlan })
            .Distinct().OrderBy(PlanRank).ThenBy(k => k, StringComparer.Ordinal).Prepend("").ToList();
        string key = $"{Dark}|{English}|{FontScale}|{ActionColor}|" + string.Join("|", keys);
        // Keep the same buttons during timer ticks and preserve keyboard focus.
        if (dailyToolsKey != key || dailyToolsHost == null || !ReferenceEquals(container.Child, dailyToolsHost))
        {
            dailyToolsKey = key;
            planButtons.Clear();
            dateButtons.Clear();
            var plans = OptionsRow();
            foreach (var id in keys)
            {
                var title = id == "" ? T("全部", "All") : PlanLabel(id);
                var b = FilterButton(title, id == "" ? T("汇总本机全部套餐", "All local plans") : T($"查看 {title} 的本地用量", $"View local {title} usage"), true, () =>
                {
                    explicitDayPlan = true;
                    ChooseDays(days, id);
                });
                b.MinWidth = id == "" ? 53 : 72;
                Tip(b, id == "" ? T("合计本机所有套餐的记录，包含未标注套餐", "Combine all local plans, including unlabeled cycles") : T($"仅筛选 {title} 的用量，不会切换登录账号", $"Show {title} usage only. Your sign-in stays the same."));
                planButtons.Add(id, b);
                plans.Children.Add(b);
            }
            var dates = Row();
            foreach (int n in new[] { 7, 14, 30 })
            {
                var label = T($"近 {n} 天", $"{n} days");
                var b = FilterButton(label, label, false, () => ChooseDays(n, dayPlan));
                b.MinWidth = 72;
                dateButtons.Add(n, b);
                dates.Children.Add(b);
            }
            var left = OptionsRow();
            // The plan list can include several workspace types. Let long lists
            // wrap within the available space instead of clipping the last plan.
            left.SizeChanged += (_, e) =>
            {
                if (e.WidthChanged)
                    plans.MaxWidth = Math.Max(110, e.NewSize.Width - 96);
            };
            left.Children.Add(Pad(Row(Pad(Txt(T("套餐", "Plan"), 12.5, Sub, true), 0, 0, 9), FilterStrip(plans, T("套餐筛选", "Filter by plan"))), 0, 3, 19, 3));
            left.Children.Add(Pad(Row(Pad(Txt(T("范围", "Range"), 12.5, Sub, true), 0, 0, 9), FilterStrip(dates, T("时间范围", "Date range"))), 0, 3, 0, 3));
            dailyToolsHost = Pad(Col("* a", left, Row(ShareTools(), ActionButton(T("导出明细", "Export"), Export, "save", true))), 22, 10, 22, 10);
            container.Child = dailyToolsHost;
        }
        updatingFilterState = true;
        try
        {
            foreach (var (id, b) in planButtons)
                b.IsChecked = dayPlan == id;
            foreach (var (n, b) in dateButtons)
                b.IsChecked = days == n;
        }
        finally { updatingFilterState = false; }
    }
    void OpenDay(DateTime date)
    {
        dayTableY = scroller.VerticalOffset;
        daySelected = date;
        dayIndex = (DateTime.Today - date).Days / 8;
        Render(true);
    }
    void CloseDay()
    {
        daySelected = null;
        Render(true);
        RestoreScroll(dayTableY);
    }
    UIElement Daily()
    {
        long now = Now;
        var today = now.Local().Date;
        long since = AccountRange.Start(now, days);
        if (shownDate != today || daySince != since)
        {
            if (daySelected is DateTime day && (day < today.AddDays(1 - days) || day > today))
                daySelected = null;
            if (daySelected.HasValue)
                dayIndex = (today - daySelected.Value).Days / 8;
            shownDate = today;
            daySince = since;
            dailyDirty = true;
        }
        if (dayPlan == null)
        {
            CommitRows(new());
            return Empty(T("请先确认登录账号，或从上方选择要查询的本地套餐。", "Sign in or select a local plan above."));
        }
        if (daySelected is DateTime dayStamp)
            SetPending(AccountRange.Midnight(dayStamp, TimeZoneInfo.Local), Math.Min(now + 1, AccountRange.Midnight(dayStamp.AddDays(1), TimeZoneInfo.Local)));
        else
            SetPending(since, now + 1);
        if (dailyDirty)
        {
            dayBreakdown = DailySnapshot(windows.Where(q => !accounts.Conflict(q)).ToList(), dayPlan, since, now, q => book.Collect(q, now));
            dayRows = dayBreakdown.SelectMany(p => p.Rows).OrderBy(e => e.Time).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
            dailyDirty = false;
        }
        var daily = dayRows.GroupBy(e => e.Time.Local().Date).ToDictionary(g => g.Key, g => g.ToList());
        var ranges = Enumerable.Range(0, days).Select(i => today.AddDays(-i))
            .Select(d => (day: d, tot: Totals.Sum(daily.GetValueOrDefault(d) ?? new(), tariff, now, 0))).ToList();
        var set = daySelected is DateTime selectedDay ? daily.GetValueOrDefault(selectedDay) ?? new List<Entry>() : dayRows;
        exportList = set;
        var x = Totals.Sum(set, tariff, now, 0);
        stats = x;
        string ShowDay(DateTime d) => English ? d.ToString("MMM d", US) : d.ToString("MM 月 dd 日", US);
        string title = daySelected is DateTime onDay ? ShowDay(onDay) : T($"最近 {days} 天", $"Last {days} days");
        var summary = Col("* 12 * 12 *", Kpi(T(title + "用量", "Tokens · " + title), Num(x.All), "token", Purple, Tint, Txt(N(x.Calls) + T(" 次请求", x.Calls == 1 ? " request" : " requests"), 12, Sub), N(x.All)),
          new Grid(), Kpi(T("缓存命中率", "Cache hit rate"), Pct(x.Hit), "pulse", Teal, Aqua, Txt(T("非缓存输入 ", "Uncached ") + Num(x.Input - x.Cache), 12, Sub)),
          new Grid(), Kpi(T("API 等值", "Est. API cost"), Cash(x), "wallet", Warm, Dark ? "#503527" : "#FFF1E1", Txt(Converted(x), 12, Sub)));
        summary.Height = Math.Max(120, Math.Ceiling(111 * FontScale));
        var result = Stack(summary);
        if (daySelected.HasValue)
        {
            var box = Stack(Col("a * a", ActionButton(T("返回按天汇总", "Daily summary"), CloseDay, "back"),
                Pad(Txt(title + T("  ·  按周期查看", "  ·  By cycle"), 14, Ink, true), 12), Txt(N(x.Calls) + T(" 次请求", x.Calls == 1 ? " request" : " requests"), 12, Sub)));
            var date = daySelected.Value;
            foreach (var (q, captured) in dayBreakdown)
            {
                var part = captured.Where(e => e.Time.Local().Date == date).ToList();
                if (part.Count == 0)
                    continue;
                var u = Totals.Sum(part, tariff, now, 0);
                box.Children.Add(Pad(Divider(), 0, 12));
                var row = Col("1* 1.5* .9* 1* 1* 24", FitMetric(Txt(PlanLabel(q.Plan), 13, Ink, true)), FitMetric(Txt(T("重置 ", "Reset ") + DateLabel(q.Reset), 12, Sub)), End(Txt(N(u.Calls) + T(" 笔", " req."), 12)), End(Txt(Num(u.All), 13, Ink, true)), End(Txt(Cash(u), 13, Purple, true)), End(Icon("next", Sub, 14)));
                box.Children.Add(FullRow(row, () =>
                {
                    priorWindow = picked;
                    priorPeriod = period;
                    picked = SameView(q, Active()) ? null : q;
                    period = 0;
                    Zoom(AccountRange.Midnight(date, TimeZoneInfo.Local), AccountRange.Midnight(date.AddDays(1), TimeZoneInfo.Local));
                }, T("查看此周期在当天的会话", "View this cycle’s sessions on the selected day"), 51));
            }
            if (set.Count == 0)
                box.Children.Add(Pad(Empty(T(DayName + " 在这一天没有可计入的请求。", "No requests on this date for " + DayName + ".")), 0, 14));
            result.Children.Add(Pad(PanelCard(box), 0, 14));
        }
        else
        {
            double MeasureDay(Totals y) => dayMetric == 0 ? y.All : dayMetric == 1 ? y.Net : (double)y.Cash;
            double largest = ranges.Max(z => MeasureDay(z.tot));
            var pager = Pager(days, ref dayIndex, i => { dayIndex = i; Render(true); }, 8);
            var select = Switcher(dailyFields, dayMetric, k => { dayMetric = k; Render(false); }, true);
            var sheet = Stack(Col("* a", Row(Txt(T("按日汇总", "Daily totals"), 16, Ink, true), Pad(Chip(T(daily.Count + " 个活跃日", daily.Count + (daily.Count == 1 ? " active day" : " active days")), Sub, Light), 10)), Row(select, Pad(pager, 10))));
            double captionHeight = Math.Max(20, Math.Ceiling(18 * FontScale));
            var strip = new System.Windows.Controls.Primitives.UniformGrid { Columns = days, Rows = 1, Height = 42 + captionHeight };
            foreach (var (day, t) in ranges.AsEnumerable().Reverse())
            {
                double amount = MeasureDay(t);
                var shade = t.Calls == 0 ? Line : amount == largest ? Sea : Blue;
                var level = Box(null, shade, 2.5);
                level.Height = amount <= 0 ? 2 : Math.Max(3, amount / Math.Max(largest, 1e-10) * 38);
                level.VerticalAlignment = VerticalAlignment.Bottom;
                level.MaxWidth = days > 14 ? 21 : 32;
                var dateText = Txt(day.ToString(days <= 7 ? "MM/dd" : "dd", US), 11.5, day == today ? Purple : Sub, day == today);
                dateText.HorizontalAlignment = HorizontalAlignment.Center;
                var caption = FitMetric(dateText);
                caption.HorizontalAlignment = HorizontalAlignment.Center;
                var line = Rows("39 *", Pad(level, 2, 0, 2), caption);
                var tip = day.ToString("yyyy-MM-dd", US) + "\n" + N(t.All) + T(" Token　·　净量 ", " tokens · Net ") + N(t.Net) + "\n" +
                    N(t.Calls) + T(" 次请求　·　", t.Calls == 1 ? " request · " : " requests · ") + Cash(t);
                var b = ButtonEl(line, () => OpenDay(day), tip, Clear, 0, 0);
                b.IsEnabled = t.Calls > 0;
                b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                b.VerticalContentAlignment = VerticalAlignment.Bottom;
                strip.Children.Add(b);
            }
            sheet.Children.Add(Pad(strip, 0, 7, 0, 10));
            const string spec = "1.18* .77* 1.05* 1* 1* 1.04* 20";
            var hdr = Col(spec, Txt(T("日期", "Date"), 12, Sub), End(Txt(T("请求数", "Requests"), 12, Sub)), End(Txt(T("总 Token", "Total tokens"), 12, dayMetric == 0 ? Purple : Sub)), End(Txt(T("净 Token", "Net tokens"), 12, dayMetric == 1 ? Purple : Sub)), End(Txt(T("命中率", "Hit rate"), 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, dayMetric == 2 ? Purple : Sub)), new Grid());
            sheet.Children.Add(HeadRow(hdr));
            int j = 0;
            foreach (var (d, t) in ranges.Skip(dayIndex * 8).Take(8))
            {
                var lab = d == today ? T("今天", "Today") : d == today.AddDays(-1) ? T("昨天", "Yesterday") :
                    d.ToString("ddd", English ? US : CultureInfo.GetCultureInfo("zh-CN"));
                var r = Col(spec, FitMetric(Row(Txt(d.ToString("MM/dd", US), 13, Ink, true), Pad(Txt(lab, 12, d == today ? Purple : Sub), 7))), End(Txt(N(t.Calls), 12.5, Sub)),
                   End(Txt(Num(t.All), 13, dayMetric == 0 ? Purple : Ink, true)), End(Txt(Num(t.Net), 13, dayMetric == 1 ? Purple : Ink, true)), End(Txt(Pct(t.Hit), 12.5, Teal)), End(Txt(Cash(t), 13, dayMetric == 2 ? Purple : Ink, true)), End(Icon("next", Sub, 14)));
                if (j++ > 0)
                    sheet.Children.Add(Divider());
                var b = FullRow(r, () => OpenDay(d), T($"查看 {ShowDay(d)} 的用量", $"View usage for {ShowDay(d)}"), Math.Max(42, 36 * FontScale));
                b.IsEnabled = t.Calls > 0;
                sheet.Children.Add(b);
            }
            result.Children.Add(Pad(PanelCard(sheet, 15), 0, 14));
        }
        result.Children.Add(Pad(AccountNote(T("套餐筛选只影响本页统计，不切换登录账号。同一套餐的多个账号会合并。", "These filters only affect this page. Accounts with the same plan are combined, and your sign-in stays the same.")), 4, 11));
        return result;
    }
}
