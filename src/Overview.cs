using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
namespace UsageDesk;
public partial class Dashboard
{
    void ApplyRangeGrouping(string name, Func<Entry, bool> test)
    {
        groupOriginY = scroller.VerticalOffset;
        page = 1;
        ResetSearch();
        backPage = 2;
        focusGroup = test;
        focusName = name;
        Sidebar();
        Header();
        Render(true);
    }
    Action? overviewRefresh, overviewResize;
    Border? metricBar;
    UIElement Overview()
    {
        var chart = new UsageChart();
        chart.RangePicked += (start, end) =>
        {
            order = OverviewOrder(metric);
            Zoom(start, end);
        };
        var switcher = metricBar = Switcher(new[] { T("总量", "Total"), T("净量", "Net"), T("等值", "USD"), T("请求", "Calls") }, new[] { 0, 2, 3, 1 }[metric], i => ChangeMetric(new[] { 0, 3, 1, 2 }[i]), true);
        Tip(switcher, T("净量 = 非缓存输入 + 全部输出；点击图中任一非空时段可查看相关会话", "Net = uncached input + all output. Select a non-empty interval to see its sessions."));
        var chartTitle = Col("* a", Pad(FitMetric(Txt(T("用量趋势", "Usage trend"), 16, Ink, true)), 0, 0, 8), switcher);
        var trend = PanelCard(Rows("36 *", chartTitle, Pad(chart, 0, 8)));
        var speedBar = new Border();
        var summary = new Border { MinHeight = 142 + Math.Max(0, FontScale - 1) * 72 };
        var dist = new Border();
        var high = new Border();
        var main = Rows("a a 282 18 a", summary, speedBar, Col("1.53* 18 1*", trend, new Grid(), dist), new Grid(), high);
        bool? tight = null;
        int shown = -1;
        void FitOverview()
        {
            double extra = Math.Clamp((ViewHeight - 852) * .38, 0, 165);
            double textRoom = Math.Max(0, UiStyle.TextScale - 1) * 145;
            double height = Math.Round(282 + extra + textRoom);
            if (height != main.RowDefinitions[2].Height.Value)
                main.RowDefinitions[2].Height = new GridLength(height);
            // The chart draws into the remaining star row. Resizing only changes
            // its drawing geometry, not the bucket totals or the selected interval.
            if (tight != TightHero && viewing is { } q)
            {
                tight = TightHero;
                // Read both windows once so the banner and rate line agree.
                var limits = picked == null ? ActiveLimits() : new List<Limit>();
                var other = MiniLimits.Tightest(limits.Where(x => !q.Same(x)), Now);
                var pace = picked == null ? CurrentPace() : null;
                var forecast = pace == null ? null : ForecastFor(q, limits, pace);
                summary.Child = Metrics(q, other, pace, forecast);
                speedBar.Child = period == 0 && pace != null && forecast != null ?
                    Pad(PaceLine(pace, forecast), 0, 10, 0, 12) : new Grid { Height = 18 };
                UpdateStatus();
            }
            int capacity = Math.Min(15, 3 + (int)Math.Max(0, (ViewHeight - 841 - extra - textRoom) / (47 + Math.Max(0, UiStyle.TextScale - 1) * 24)));
            if (capacity != shown)
            {
                shown = capacity;
                high.Child = ready && picked == null && period == 0 && currentRows.Count == 0 && !IsSample ? EmptyGuide(true) : TopSessions(capacity);
            }
        }
        void Fill()
        {
            chart.SetData(range, tariff, from, to, metric, Dark);
            dist.Child = Composition(stats);
            tight = null;
            shown = -1;
            FitOverview();
        }
        overviewResize = FitOverview;
        overviewRefresh = Fill;
        Fill();
        return Stack(main);
    }
    double MetricValue(Totals t) => MetricValueOf(metric, t);
    static double MetricValueOf(int metric, Totals t) => metric switch { 1 => (double)t.Cash, 2 => t.Calls, 3 => t.Net, _ => t.All };
    internal static int OverviewOrder(int metric) => metric switch { 2 => 3, 3 => 4, _ => metric };
    internal static double? MetricShare(int metric, Totals part, Totals total)
    {
        if (metric == 1 && part.Unpriced == part.Calls)
            return null;
        double denominator = MetricValueOf(metric, total);
        return denominator > 0 ? MetricValueOf(metric, part) / denominator : null;
    }
    FrameworkElement TopSessions(int capacity)
    {
        var t = stats;
        var tbl = Stack();
        var toggle = ButtonEl(Row(Txt(T("查看全部", "View all"), 12, Purple, true), Pad(Icon("next", Purple, 13), 4)), () => { order = OverviewOrder(metric); Go(1); }, T("查看所有会话", "All sessions"));
        var lst = Groups(range).OrderBy(x => metric == 1 && x.Sum.Unpriced == x.Sum.Calls).ThenByDescending(x => MetricValue(x.Sum)).ThenBy(x => x.Id).ToList();
        string heading = metric switch
        {
            1 => T("按 API 等值排序", "Sessions by estimated cost"),
            2 => T("请求最多的会话", "Sessions by requests"),
            3 => T("净用量最高的会话", "Sessions by net tokens"),
            _ => T("高用量会话", "Top sessions")
        };
        var count = lst.Count + T(" 个会话", lst.Count == 1 ? " session" : " sessions");
        tbl.Children.Add(Col("* a", FitMetric(Row(Txt(heading, 16, Ink, true), Pad(Chip(count, Sub, Light), 9))), toggle));
        tbl.Children.Add(Pad(HeadRow(TopHeader()), 0, 7, 0, 0));
        if (lst.Count == 0)
            tbl.Children.Add(Empty(T("这个时段没有会话记录", "No sessions in this period.")));
        foreach (var s in lst.Take(capacity))
        {
            var p = s.Sum;
            var share = MetricShare(metric, p, t);
            var box = TopCols(SessionName(s), End(FitMetric(Txt(N(p.Calls), 12, Sub))), End(FitMetric(Txt(Num(metric == 3 ? p.Net : p.All), 13, Ink, true))),
               Pad(Col("* 60", Bar(share ?? 0, Blue, 6), End(FitMetric(Txt(Pct(share * 100), 11.5, Sub)))), 12, 0, 0, 0),
               End(FitMetric(Txt(Cash(p), 13.5, Ink, true))), End(Icon("next", Sub, 14)));
            tbl.Children.Add(Divider());
            tbl.Children.Add(FullRow(box, () => OpenSession(s.Id), T("查看会话明细", "Session details"), 46));
        }
        if (t.Unpriced > 0)
            tbl.Children.Add(Pad(AccountNote(T($"有 {N(t.Unpriced)} 笔请求未定价。带 * 的金额和费用占比只统计已定价部分。",
                $"Unpriced requests: {N(t.Unpriced)}. Amounts marked * and USD shares use priced requests only.")), 6, 9, 6));
        return PanelCard(tbl, 13);
    }
    Grid TopCols(params UIElement[] items) => Col("2.1* .8* 1* 1.34* 1.15* 24", items);
    FrameworkElement TopHeader() => TopCols(
        Txt(T("会话", "Session"), 11.7, Sub),
        End(Txt(T("请求数", "Calls"), 11.7, Sub)),
        End(Txt(metric == 3 ? T("净 Token", "Net") : T("Token", "Tokens"), 11.7, Sub)),
        End(Txt(T(new[] { "用量占比", "费用占比", "请求占比", "净用量占比" }[metric], "Share"), 11.7, Sub)),
        End(Txt(T("API 等值", "Est. USD"), 11.7, Sub)), new Grid());
    Button FullRow(UIElement row, Action click, string tip, double h = 42)
    {
        var b = ButtonEl(row, click, tip, Clear, 6, 0);
        b.Height = h + Math.Max(0, UiStyle.TextScale - 1) * 24;
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return b;
    }
    Border Empty(string label)
    {
        var message = Txt(label, 12, Sub);
        message.TextWrapping = TextWrapping.Wrap;
        return Box(Mid(Col("a *", Icon("info", Sub, 17), Pad(message, 8))), Light, 9, 18);
    }
    Border Composition(Totals t)
    {
        var c = Stack();
        var details = ButtonEl(Row(Txt(T("费用分析", "Details"), 12.5, Purple, true), Pad(Icon("arrow", Purple, 15), 4)), () => Go(2), T("查看费用分析", "Cost analysis"), Clear, 1, 6);
        c.Children.Add(Col("* a", Pad(FitMetric(Txt(T("API 等值构成", "Cost breakdown"), 16, Ink, true)), 0, 0, 6), details));
        var parts = new[] {
            (T("缓存输入", "Cached"), t.Cache, t.CacheUSD, Blue),
            (T("非缓存输入", "Uncached"), t.Input - t.Cache, t.InUSD, Sea),
            (T("输出含推理", "Output"), t.Output, t.OutUSD, Gold)
        };
        var bar = new Grid { Height = 10, ClipToBounds = true };
        foreach (var (name, v, sum, col) in parts)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(t.Cash <= 0 ? 1 : (double)(sum / t.Cash), GridUnitType.Star) });
            var b = Box(null, t.Cash <= 0 ? Line : col, 2);
            Grid.SetColumn(b, bar.ColumnDefinitions.Count - 1);
            bar.Children.Add(b);
        }
        c.Children.Add(Tip(Pad(bar, 0, 11, 0, 14), t.Unpriced > 0
            ? T("条形图仅含已定价请求。Token 数包含全部请求。", "The bar uses priced requests only. Token counts include every request.")
            : T("API 等值构成，输出已包含推理。", "API equivalent by category. Output includes reasoning.")));
        c.Children.Add(Pad(Col("1.17* 1.06* 1.06*", Txt(T("分类", "Type"), 11, Sub), End(Txt(T("Token", "Tokens"), 11, Sub)), End(Txt("USD", 11, Sub))), 0, 0, 0, 4));
        foreach (var (name, v, sum, col) in parts)
        {
            var label = Row(Dot(col, 8), Pad(Txt(name, 12), 6));
            var row = Col("1.17* 1.06* 1.06*", FitMetric(label), End(Pad(FitMetric(Txt(Num(v), 13, Ink, true)), 4)), End(Pad(FitMetric(Txt(Partial(t, sum), 12.5, Ink)), 6)));
            row.Height = 34 + Math.Max(0, UiStyle.TextScale - 1) * 18;
            string quantity = N(v) + T(" Token", " tokens");
            var part = t.Cash > 0 ? T($"   占比 {100 * sum / t.Cash:0.00}%", $"   {100 * sum / t.Cash:0.00}% of total") : "";
            c.Children.Add(Tip(row, $"{name}  {quantity}  ·  {Partial(t, sum)}" + part));
        }
        c.Children.Add(Pad(Divider(), 0, 5, 0, 8));
        c.Children.Add(Col("* a", Txt(T("净 Token", "Net tokens"), 12.5, Sub), Tip(End(Txt(Num(t.Net), 12.5, Ink, true)), N(t.Net) + T(" Token，扣除缓存读取后", " tokens after excluding cache reads"))));
        c.Children.Add(Pad(Col("* a", Txt(T("输出中的推理量", "Reasoning output"), 12.5, Sub), End(Txt(Num(t.Reason), 12.5, Ink, true))), 0, 6));
        return PanelCard(c, 16);
    }
}
