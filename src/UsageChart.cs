using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace UsageDesk;

internal static class ChartTime
{
    // The two readings on a fall-back clock can have the same wall time.
    internal static string Label(long stamp, string format)
    {
        DateTimeOffset value = DateTimeOffset.FromUnixTimeSeconds(stamp).ToLocalTime();
        if (format.Contains("HH", StringComparison.Ordinal) && TimeZoneInfo.Local.IsAmbiguousTime(value.DateTime))
            format += " zzz";
        return value.ToString(format, CultureInfo.InvariantCulture);
    }

    internal static IEnumerable<long> Ticks(long start, long end, long stride)
    {
        if (stride < 1 || end < start)
            yield break;
        if (stride >= 86400 && stride % 86400 == 0)
        {
            // Local calendar days can span 23 or 25 elapsed hours.
            for (DateTime day = start.Local().Date; day <= end.Local().Date; day = day.AddDays(stride / 86400))
            {
                long tick = new DateTimeOffset(day).ToUnixTimeSeconds();
                if (tick >= start && tick <= end)
                    yield return tick;
            }
            yield break;
        }
        long zone = (long)DateTimeOffset.FromUnixTimeSeconds(start).ToLocalTime().Offset.TotalSeconds;
        long remainder = ((start + zone) % stride + stride) % stride;
        for (long tick = remainder == 0 ? start : start + stride - remainder; tick <= end; tick += stride)
            yield return tick;
    }
}

/// <summary>Local-time, half-open buckets. Neither the raw rows nor their session identities are kept here.</summary>
public sealed class UsageChart : FrameworkElement
{
    internal sealed class Bucket(long from, long until)
    {
        internal readonly long From = from, Until = until;
        internal long Input, Cached, Output;
        internal int Count, Unknown;
        internal decimal Usd;
        internal long Net => Input - Cached + Output;
        internal double Value(int metric) => metric switch { 1 => (double)Usd, 2 => Count, 3 => Net, _ => Input + Output };
        internal bool Unpriced => Count > 0 && Unknown == Count;
    }

    static CultureInfo DisplayCulture => CultureInfo.GetCultureInfo(English ? "en-US" : "zh-CN");
    readonly Typeface Normal = new(UiStyle.Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    readonly Typeface Medium = new(UiStyle.Font, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    static readonly int[] Intervals = { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 14400, 21600, 43200, 86400 };
    Color TraceColor => PlotTheme.Trace(darkMode);
    static Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    static SolidColorBrush Ink(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
    static readonly Brush OnDark = Ink(Color.FromRgb(245, 248, 255));
    static readonly Brush OnDarkDim = Ink(Color.FromRgb(170, 184, 207));
    static readonly Brush OnLightDim = Ink(Color.FromRgb(103, 117, 140));
    static readonly Brush Teal = Ink(Color.FromRgb(109, 235, 206));
    static readonly Brush Night = Ink(Color.FromRgb(18, 30, 51));
    static readonly Brush BorderPale = Ink(Color.FromRgb(221, 228, 240));
    static readonly Brush BorderNight = Ink(Color.FromRgb(52, 66, 89));

    Bucket[] buckets = Array.Empty<Bucket>();
    int mode, peak, hovered = -1;
    long startTime, endTime, origin, step;
    double maximum, dpi;
    Rect plot;
    bool darkMode, keyboard, suppressed, partialPricing;
    DrawingGroup? backdrop, summary;
    Point[] centers = Array.Empty<Point>();
    Size backdropSize;
    string? empty = T("正在读取用量记录…", "Reading usage…");
    string reading = "";

    internal IReadOnlyList<Bucket> IntervalsShown => buckets;
    internal bool HasDetail => hovered >= 0;
    int pressed = -1;
    Point pressLocation;
    static bool IsUnknown(int mode, Bucket b) => mode == 1 && b.Unpriced;
    bool PartialEnd => buckets.Length > 0 && endTime < origin + buckets.Length * step;
    bool IsPartial(Bucket b) => b.Until - b.From < step;
    string PartialLabel => buckets.Length == 1 ? T("时段未满", "Partial") : T("末段未满", "Partial interval");
    internal event Action<long, long>? RangePicked;

    public UsageChart()
    {
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetName(this, T("用量趋势", "Usage trend"));
        UpdateReading();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ChartAutomationPeer(this, () => reading);

    string ClockFormat(long from, long until) =>
        step < 60 || from.Local().Second != 0 || until.Local().Second != 0 ? "HH:mm:ss" : "HH:mm";

    string RangeLabel(long from, long until)
    {
        string fmt = ClockFormat(from, until);
        return ChartTime.Label(from, "M/d " + fmt) + " – " +
            ChartTime.Label(until, from.Local().Date == until.Local().Date ? fmt : "M/d " + fmt);
    }

    static string Vacant => T("此时段没有请求记录", "No requests.");
    int Highlight => mode switch { 1 => 7, 2 => 0, 3 => 2, _ => 1 };
    static (string Label, string Value)[] CardRows(Bucket b)
    {
        string Number(long n) => n.ToString("N0", DisplayCulture);
        string cost = b.Unpriced ? T("未定价", "Unpriced") : Currency(b.Usd) + (b.Unknown > 0 ? " *" : "");
        return new[]
        {
            (T("请求数", "Requests"), Number(b.Count)),
            (T("总 Token", "Total tokens"), Number(b.Input + b.Output)),
            (T("净 Token", "Net tokens"), Number(b.Net)),
            (T("输入总计", "Input"), Number(b.Input)),
            (T("缓存输入", "Cached"), Number(b.Cached)),
            (T("非缓存输入", "Uncached"), Number(b.Input - b.Cached)),
            (T("输出", "Output"), Number(b.Output)),
            (b.Unknown > 0 && !b.Unpriced ? T("已计价部分", "Priced USD") : T("API 等值", "Est. USD"), cost)
        };
    }

    void UpdateReading()
    {
        string value;
        if (hovered >= 0)
        {
            var b = buckets[hovered];
            string detail = Vacant;
            if (b.Count > 0)
            {
                var row = CardRows(b)[Highlight];
                detail = row.Label + " " + row.Value;
                if (mode == 1 && b.Unknown > 0 && !b.Unpriced)
                    detail += T($"，{b.Unknown} 笔未定价", $", {b.Unknown} unpriced");
            }
            value = T("已选 ", "Selected ") + RangeLabel(b.From, b.Until) + "  " + detail;
        }
        else
        {
            string span = endTime > startTime ? RangeLabel(startTime, endTime) + "  " : "";
            value = span + (empty ?? T("未选择时段", "No interval selected"));
        }
        string help = empty != null ? "" : T("左右键逐段查看，Home 和 End 到首尾，回车打开非空时段的会话，Esc 收起详情。",
            "Use Left and Right to inspect intervals, Home and End for the first and last, Enter for sessions in a non-empty interval, Esc to close details.");
        ChartAutomationPeer.Update(this, ref reading, value, help);
    }

    // Keep the interval stable across resizes. Place bucket boundaries on local clock ticks,
    // clipping the first and last buckets to the exact range requested by the host.
    internal void SetData(IReadOnlyList<Entry> rows, Tariff rates, long start, long end, int metric, bool dark)
    {
        CancelPress();
        long focusTime = hovered >= 0 ? buckets[hovered].From : long.MinValue;
        mode = metric;
        darkMode = dark;
        partialPricing = false;
        backdrop = null;
        summary = null;
        startTime = start;
        endTime = end;
        buckets = Array.Empty<Bucket>();
        centers = Array.Empty<Point>();
        hovered = -1;
        Cursor = Cursors.Arrow;
        plot = Rect.Empty;
        peak = 0;
        maximum = 0;
        empty = T("所选时段暂无请求", "No requests in this range.");
        if (end > start && rows.Count > 0)
        {
            var span = end - start;
            step = 86400;
            foreach (int interval in Intervals)
                if (span <= interval * 64L)
                {
                    step = interval;
                    break;
                }
            // Bound work in case a client supplies an unusually long custom range.
            if (span > step * 128L)
                step *= (long)Math.Ceiling(span / (64d * step));
            long offset = (long)DateTimeOffset.FromUnixTimeSeconds(start).ToLocalTime().Offset.TotalSeconds;
            origin = start - ((start + offset) % step + step) % step;
            int count = (int)((end - origin + step - 1) / step);
            buckets = new Bucket[count];
            for (int j = 0; j < count; j++)
            {
                long a = origin + step * j;
                buckets[j] = new Bucket(Math.Max(a, start), Math.Min(a + step, end));
            }
            int calls = 0, missing = 0;
            foreach (Entry r in rows)
            {
                if (r.Time < start || r.Time >= end)
                    continue;
                var p = buckets[(int)((r.Time - origin) / step)];
                p.Input += r.Input;
                p.Cached += r.Cache;
                p.Output += r.Output;
                p.Count++;
                calls++;
                var cost = rates.Estimate(r);
                if (cost == null)
                {
                    p.Unknown++;
                    missing++;
                }
                else
                    p.Usd += cost.USD;
            }
            partialPricing = mode == 1 && missing > 0;
            // Prefer an actual record when all known values are zero (e.g. 100% cached input).
            bool picked = false;
            for (int j = 0; j < count; j++)
            {
                var bucket = buckets[j];
                if (bucket.Count == 0 || mode == 1 && bucket.Unpriced)
                    continue;
                double v = bucket.Value(mode);
                if (!picked || v > maximum)
                {
                    maximum = v;
                    peak = j;
                    picked = true;
                }
            }
            if (calls > 0)
                empty = mode == 1 && calls == missing ? T("此时段的请求均未定价，请切换到请求数查看", "No prices available. Switch to Calls.") : null;
            if (keyboard && IsKeyboardFocusWithin && empty == null)
                hovered = focusTime >= start && focusTime < end ? (int)((focusTime - origin) / step) : peak;
        }
        AutomationProperties.SetName(this, empty ?? T(
            $"{MetricLabel()}趋势，按{IntervalLabel()}汇总，{PeakTitle()}{(PartialEnd ? "，" + PartialLabel : "")}",
            $"{MetricLabel()} trend, {IntervalLabel()} intervals, {PeakTitle()}{(PartialEnd ? ", " + PartialLabel : "")}"));
        UpdateReading();
        InvalidateVisual();
    }

    string MetricLabel() => mode switch
    {
        1 => T("API 等值", "Est. API cost"),
        2 => T("请求数", "Request count"),
        3 => T("净 Token", "Net token"),
        _ => "Token"
    };
    string IntervalLabel() => step >= 86400 ? T($"{step / 86400} 天", $"{step / 86400} d")
        : step >= 3600 ? T($"{step / 3600} 小时", $"{step / 3600} h")
        : step >= 60 ? T($"{step / 60} 分钟", $"{step / 60} min") : T($"{step} 秒", $"{step} s");
    static string Short(double n)
    {
        if (English)
            return n >= 1e9 ? $"{n / 1e9:0.##}B" : n >= 1e6 ? $"{n / 1e6:0.##}M" :
                n >= 1000 ? $"{n / 1000:0.##}K" : n.ToString("N0", DisplayCulture);
        return n >= 1e8 ? $"{n / 1e8:0.##} 亿" :
            n >= 1e4 ? $"{n / 1e4:0.##} 万" : n.ToString("N0", DisplayCulture);
    }
    string PeakLabel() => mode switch
    {
        1 => Currency(buckets[peak].Usd),
        2 => Short(maximum) + T(" 次", maximum == 1 ? " call" : " calls"),
        _ => Short(maximum)
    };
    string PeakTitle() => (partialPricing ? T("已计价峰值  ", "Priced peak  ") : T("峰值  ", "Peak  ")) + PeakLabel();
    static string Currency(decimal n) => n == 0 ? "$0.00" : n < .00000001m ? "<$0.00000001" :
        "$" + n.ToString(n < .01m ? "0.00######" : "N2", DisplayCulture);
    string Tick(double n, double gap)
    {
        if (n <= 0)
            return mode == 1 ? "$0" : "0";
        if (!English && (mode is 0 or 3) && maximum >= 1e8 && n >= 1e6)
            return $"{n / 1e8:0.##} 亿";
        if (mode != 1)
            return Short(n);
        if (gap < .0000001 || n < .0000001)
            return "$" + n.ToString("0.#e0", DisplayCulture);
        return "$" + n.ToString(maximum < 1 ? "0.#######" : "#,0.###", DisplayCulture);
    }
    static double NiceStep(double max, int lines, bool dollars)
    {
        if (max <= 0)
            return 1;
        var scale = Math.Pow(10, Math.Floor(Math.Log10(max / lines)));
        var v = max / (scale * lines);
        // Prefer whole, legible tick values to a tightly packed fractional scale.
        var result = (v <= 1 ? 1 : v <= 1.5 ? 1.5 : v <= 2 ? 2 : v <= 2.5 ? 2.5 : v <= 3 ? 3 : v <= 4 ? 4 : v <= 5 ? 5 : 10) * scale;
        return dollars ? result : Math.Ceiling(result);
    }

    FormattedText Text(string value, double size, Brush color, bool bold = false) =>
        new(value, DisplayCulture, FlowDirection.LeftToRight, bold ? Medium : Normal, size * UiStyle.TextScale, color, dpi);
    void Label(DrawingContext g, FormattedText text, double x, double y, double anchor = 0)
    {
        double left = Math.Clamp(x - text.Width * anchor, 0, Math.Max(0, ActualWidth - text.Width));
        g.DrawText(text, new Point(Math.Round(left * dpi) / dpi, Math.Round((y - text.Height / 2) * dpi) / dpi));
    }
    double X(double t) => plot.Left + (t - startTime) / (endTime - startTime) * plot.Width;
    internal int IndexAtTime(double elapsed)
    {
        if (empty != null || !double.IsFinite(elapsed) || elapsed < 0 || elapsed >= endTime - startTime)
            return -1;
        return Math.Clamp((int)((elapsed + (startTime - origin)) / step), 0, buckets.Length - 1);
    }
    int IndexAt(Point p)
    {
        if (plot.IsEmpty || empty != null || p.X < plot.Left || p.X > plot.Right ||
            p.Y < plot.Top - 9 || p.Y > plot.Bottom + 5)
            return -1;
        // Use offsets, avoiding cancellation in a large absolute Unix timestamp.
        double elapsed = (p.X - plot.Left) / plot.Width * (endTime - startTime);
        // The right border is part of the hit target, never a request at endTime.
        return elapsed >= endTime - startTime ? buckets.Length - 1 : IndexAtTime(elapsed);
    }
    int PointerAt(Point p)
    {
        // Clipping to the selected time range can leave a subpixel first or last
        // bucket. Make its endpoint clickable without stealing a closer point.
        if (!plot.IsEmpty && empty == null && centers.Length == buckets.Length)
        {
            var index = IndexAt(p);
            int closest = index;
            double distance = index >= 0 && buckets[index].Count > 0
                ? Math.Min(25, (centers[index] - p).LengthSquared) : 25;
            void CheckEdge(int edge)
            {
                var b = buckets[edge];
                if (b.Count == 0 || !IsPartial(b) || X(b.Until) - X(b.From) >= 6)
                    return;
                var d = (centers[edge] - p).LengthSquared;
                if (d < distance)
                {
                    closest = edge;
                    distance = d;
                }
            }
            CheckEdge(0);
            if (buckets.Length > 1)
                CheckEdge(buckets.Length - 1);
            return closest;
        }
        return IndexAt(p);
    }
    protected override void OnRender(DrawingContext g)
    {
        base.OnRender(g);
        double w = ActualWidth, h = ActualHeight;
        if (w < 100 || h < 65)
        {
            plot = Rect.Empty;
            return;
        }
        g.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        var scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (backdrop == null || backdropSize != RenderSize || dpi != scale || plot.IsEmpty && empty == null)
        {
            // Geometry, axes and labels are constant across hover/keyboard moves.
            dpi = scale;
            var frame = new DrawingGroup();
            using (var layer = frame.Open())
                DrawBackdrop(layer, w, h);
            if (frame.CanFreeze)
                frame.Freeze();
            backdrop = frame;
            backdropSize = RenderSize;
        }
        g.DrawDrawing(backdrop);
        if (empty != null || centers.Length == 0)
            return;
        if (!keyboard && !suppressed)
        {
            int index = IsMouseOver ? PointerAt(Mouse.GetPosition(this)) : -1;
            if (index != hovered)
            {
                hovered = index;
                UpdateReading();
            }
        }
        UpdateCursor();
        var lineColor = TraceColor;
        var ink = Ink(lineColor);
        if (hovered >= 0)
        {
            var b = buckets[hovered];
            var dot = centers[hovered];
            // Show the actual selected time range, not a nearest-neighbour sample.
            g.DrawRectangle(Ink(Alpha(lineColor, 19)), null,
                new Rect(X(b.From), plot.Top, X(b.Until) - X(b.From), plot.Height));
            g.DrawLine(new Pen(Ink(Alpha(lineColor, 150)), 1) { DashStyle = DashStyles.Dash },
                new Point(dot.X, plot.Top), new Point(dot.X, plot.Bottom));
            if (!(mode == 1 && b.Unpriced))
                Marker(g, dot, lineColor, ink);
            DrawCard(g, b, dot.X);
        }
        else
        {
            if (summary != null)
                g.DrawDrawing(summary);
            if (maximum > 0)
                Marker(g, centers[peak], lineColor, ink);
        }
    }

    void DrawBackdrop(DrawingContext g, double w, double h)
    {
        var axis = darkMode ? OnDarkDim : OnLightDim;
        var lineColor = TraceColor;
        var ink = Ink(lineColor);
        var guide = darkMode ? BorderNight : BorderPale;
        if (empty != null)
        {
            Label(g, Text(empty, 13, axis), w / 2, h / 2, .5);
            return;
        }
        int desired = h < 125 ? 2 : h < 168 ? 3 : h < 235 ? 4 : 5;
        var gap = NiceStep(maximum, desired, mode == 1);
        int levels = Math.Max(1, (int)Math.Ceiling(maximum / gap - 1e-10));
        var grid = new Pen(guide, 1 / dpi) { DashStyle = new DashStyle(new double[] { 3.5 * dpi, 4 * dpi }, 0) };
        var zero = new Pen(guide, 1 / dpi);
        double left = 24;
        var labels = new FormattedText[levels + 1];
        for (int i = 0; i <= levels; i++)
        {
            labels[i] = Text(Tick(i * gap, gap), h < 155 ? 11.5 : 12.25, axis);
            left = Math.Max(left, Math.Ceiling(labels[i].Width) + 12);
        }
        double upper = h < 125 ? 11 : Math.Ceiling(34 * Math.Max(1, UiStyle.TextScale));
        plot = new Rect(left, upper, Math.Max(1, w - left - 9), Math.Max(2, h - upper - 29 * Math.Max(1, UiStyle.TextScale)));
        for (int i = 0; i <= levels; i++)
        {
            double y = (Math.Floor((plot.Bottom - plot.Height * i / levels) * dpi) + .5) / dpi;
            g.DrawLine(i == 0 ? zero : grid, new Point(left, y), new Point(plot.Right, y));
            Label(g, labels[i], left - 10, y, 1);
        }
        DrawTimeAxis(g, axis);
        if (PartialEnd)
        {
            // Only the measured interval is tinted; do not extend the trace into the future.
            double x = X(buckets[^1].From);
            g.DrawRectangle(Ink(Alpha(lineColor, darkMode ? (byte)28 : (byte)16)), null, new Rect(x, plot.Top, plot.Right - x, plot.Height));
            if (buckets.Length > 1 && plot.Right - x >= 4)
                g.DrawLine(new Pen(Ink(Alpha(lineColor, 95)), 1 / dpi) { DashStyle = DashStyles.Dash },
                    new Point(x, plot.Top), new Point(x, plot.Bottom));
        }

        var points = new Point[buckets.Length];
        for (int j = 0; j < points.Length; j++)
        {
            var b = buckets[j];
            points[j] = new Point(X(b.From + (b.Until - b.From) * .5),
                IsUnknown(mode, b) ? plot.Top + plot.Height * .5 :
                plot.Bottom - plot.Height * b.Value(mode) / (levels * gap));
        }
        centers = points;
        DrawTrace(g, points, lineColor, ink);
        summary = null;
        if (h >= 125 && w > 245)
        {
            summary = new DrawingGroup();
            using var cap = summary.Open();
            DrawLegend(cap, w, axis, lineColor, ink);
        }
    }

    void DrawLegend(DrawingContext g, double w, Brush axis, Color color, Brush ink)
    {
        double x = 3;
        double cy = 12 * Math.Max(1, UiStyle.TextScale);
        var unit = Text(T($"每 {IntervalLabel()}", IntervalLabel()), 12, axis);
        var line = new Pen(ink, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        g.DrawLine(line, new Point(x, cy), new Point(x + 17, cy));
        g.DrawEllipse(ink, null, new Point(x + 8.5, cy), 2.65, 2.65);
        x += 25;
        Label(g, unit, x, cy);
        x += unit.Width;
        var duration = Text(PartialLabel, 11.75, axis);
        var badgeInk = Ink(PlotTheme.Blend(color, darkMode ? Colors.White : Colors.Black, darkMode ? .23 : .17));
        var compact = Text(PeakTitle(), 12.25, badgeInk, true);
        string stamp = ChartTime.Label(buckets[peak].From, step < 60 ? "HH:mm:ss" :
            startTime.Local().Date == (endTime - 1).Local().Date ? "HH:mm" : "M/d HH:mm");
        var withTime = Text(PeakTitle() + "   ·   " + stamp, 12.25, badgeInk, true);
        bool canDrawPartial = PartialEnd && x + duration.Width + 83 + compact.Width <= w;
        if (canDrawPartial)
        {
            x += 18;
            g.DrawLine(new Pen(ink, 1.7) { DashStyle = new DashStyle(new double[] { 2, 1.3 }, 0) }, new Point(x, cy), new Point(x + 17, cy));
            x += 23;
            Label(g, duration, x, cy);
            x += duration.Width;
        }
        var title = w - x > withTime.Width + 40 ? withTime : compact;
        if (w - x < title.Width + 30)
            return;
        var width = title.Width + 20;
        g.DrawRoundedRectangle(Ink(Alpha(color, darkMode ? (byte)39 : (byte)20)), null,
            new Rect(w - width - 1, 0, width, cy * 2), UiStyle.Corner(7), UiStyle.Corner(7));
        Label(g, title, w - width + 9, cy);
    }

    void DrawTimeAxis(DrawingContext g, Brush axis)
    {
        long span = endTime - startTime;
        bool multi = startTime.Local().Date != (endTime - 1).Local().Date;
        string format = span < 180 ? "HH:mm:ss" : span > 3 * 86400 ? "M/d" : "HH:mm";
        int pixels = format == "HH:mm:ss" ? 72 : format == "M/d" ? 56 : multi ? 73 : 62;
        int desired = Math.Max(2, (int)(plot.Width / (pixels * UiStyle.TextScale)));
        long stride = 86400;
        foreach (int s in Intervals)
            if (span <= (long)desired * s)
            {
                stride = s;
                break;
            }
        if (stride < 60)
            format = "HH:mm:ss";
        if (format == "M/d")
            stride = Math.Max(1, (long)Math.Ceiling(span / (86400.0 * desired))) * 86400;
        double taken = -10;
        DateTime? seenDate = null;
        foreach (long t in ChartTime.Ticks(startTime, endTime, stride))
        {
            var local = t.Local();
            var dateNeeded = multi && format.StartsWith("HH", StringComparison.Ordinal) && seenDate != local.Date;
            string fmt = dateNeeded ? "M/d " + format : format;
            var label = Text(ChartTime.Label(t, fmt), 12, axis);
            double x = Math.Clamp(X(t) - label.Width / 2, plot.Left - 8, Math.Max(plot.Left, ActualWidth - label.Width));
            if (x < taken + 10)
                continue;
            Label(g, label, x, plot.Bottom + 16 * Math.Max(1, UiStyle.TextScale));
            seenDate = local.Date;
            taken = x + label.Width;
        }
        if (seenDate == null)
            Label(g, Text(startTime.Local().ToString(format, DisplayCulture), 12, axis), plot.Left, plot.Bottom + 17);
    }

    void Marker(DrawingContext g, Point p, Color c, Brush ink)
    {
        g.DrawEllipse(Ink(Alpha(c, 42)), null, p, 8.6, 8.6);
        g.DrawEllipse(ink, new Pen(darkMode ? Night : Brushes.White, 2), p, 4.8, 4.8);
    }
    void DrawTrace(DrawingContext g, Point[] pts, Color lineColor, Brush ink)
    {
        var marks = new StreamGeometry();
        var calm = new Pen(Ink(Alpha(lineColor, 117)), 1.3);
        var dashed = new Pen(ink, 1.9) { DashStyle = new DashStyle(new double[] { 2.1, 1.55 }, 0), DashCap = PenLineCap.Round };
        var unknownBrush = Ink(Alpha(lineColor, darkMode ? (byte)48 : (byte)28));
        bool Has(int i) => buckets[i].Count > 0 && !(mode == 1 && buckets[i].Unpriced);
        bool Partial(int i) => PartialEnd && i == pts.Length - 1;
        using (var path = marks.Open())
        {
            for (int i = 0; i < pts.Length;)
            {
                var b = buckets[i];
                if (!Has(i))
                {
                    // A gap represents zero recorded usage; an unknown fee is not a zero.
                    if (b.Count == 0)
                        g.DrawLine(Partial(i) ? dashed : calm, new Point(X(b.From), plot.Bottom), new Point(X(b.Until), plot.Bottom));
                    else
                    {
                        // A missing price is a gap, not a zero-dollar data point.
                        var band = new Rect(X(b.From), plot.Top, Math.Max(1, X(b.Until) - X(b.From)), plot.Height);
                        g.DrawRectangle(unknownBrush, null, band);
                        if (band.Width >= 10)
                            Label(g, Text("?", 11, ink, true), pts[i].X, plot.Top + 9, .5);
                    }
                    i++;
                    continue;
                }
                int first = i;
                while (i + 1 < pts.Length && Has(i + 1))
                    i++;
                int last = i;
                double start = X(buckets[first].From), end = X(buckets[last].Until);
                bool rise = first > 0 && buckets[first - 1].Count == 0;
                bool fall = last + 1 < pts.Length && buckets[last + 1].Count == 0;
                path.BeginFigure(new Point(start, plot.Bottom), true, false);
                if (!rise)
                    path.LineTo(new Point(start, pts[first].Y), false, false);
                // Preserve the observed bucket values and their exact interval boundaries.
                for (int j = first; j <= last; j++)
                    path.LineTo(pts[j], !Partial(j), false);
                path.LineTo(new Point(end, fall ? plot.Bottom : pts[last].Y), !Partial(last), false);
                path.LineTo(new Point(end, plot.Bottom), false, false);
                i++;
            }
        }
        var wash = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = {
                new GradientStop(Alpha(lineColor,darkMode?(byte)94:(byte)61),0),
                new GradientStop(Alpha(lineColor,darkMode?(byte)42:(byte)29),.58),
                new GradientStop(Alpha(lineColor,3),1)
            }
        };
        g.DrawGeometry(wash, new Pen(ink, 2.1) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, marks);
        if (PartialEnd && Has(pts.Length - 1))
        {
            int last = pts.Length - 1;
            var prev = last > 0 && Has(last - 1) ? pts[last - 1] : new Point(X(buckets[last].From),
                last > 0 && buckets[last - 1].Count == 0 ? plot.Bottom : pts[last].Y);
            g.DrawLine(dashed, prev, pts[last]);
            g.DrawLine(dashed, pts[last], new Point(plot.Right, pts[last].Y));
            g.DrawEllipse(darkMode ? Night : Brushes.White, new Pen(ink, 1.8), pts[last], 3.2, 3.2);
        }
        for (int j = 0; j < pts.Length; j++)
        {
            if (!Has(j) || Partial(j))
                continue;
            bool isolated = (j == 0 || !Has(j - 1)) && (j == pts.Length - 1 || !Has(j + 1));
            if (isolated || pts.Length <= 15)
                g.DrawEllipse(ink, new Pen(darkMode ? Night : Brushes.White, 1.2), pts[j], 3.2, 3.2);
            else if (plot.Width / pts.Length > 10)
                g.DrawEllipse(ink, null, pts[j], 1.7, 1.7);
        }
    }

    void DrawCard(DrawingContext g, Bucket b, double x)
    {
        if (ActualHeight < 86 || ActualWidth < 210)
            return;
        // Select the larger side and keep the measured point unobstructed.
        bool right = x <= ActualWidth / 2;
        var room = right ? ActualWidth - x : x;
        double scale = Math.Max(1, UiStyle.TextScale);
        double w = Math.Min(ActualWidth - 4, Math.Min(238 * scale, Math.Max(176 * scale, room - 14)));
        bool narrow = w < 185, small = ActualHeight < 152;
        bool drill = b.Count > 0 && RangePicked != null && !small;
        bool vacant = b.Count == 0;
        double h = Math.Min(ActualHeight - 4, scale * (vacant ? 63 : small ? 129 : drill ? 196 : 168));
        var bounds = new Rect(right ? Math.Min(x + 12, ActualWidth - w - 2) : Math.Max(2, x - w - 12),
            Math.Clamp((plot.Top + plot.Bottom - h) / 2, 1, Math.Max(1, ActualHeight - h - 3)), w, h);
        g.DrawRoundedRectangle(Ink(Color.FromArgb(26, 8, 21, 45)), null,
            new Rect(bounds.X - 1, bounds.Y + 2, bounds.Width + 2, bounds.Height + 1), UiStyle.Corner(12), UiStyle.Corner(12));
        var gradient = new LinearGradientBrush(darkMode ? Color.FromRgb(36, 53, 80) : Color.FromRgb(29, 45, 73),
            darkMode ? Color.FromRgb(31, 45, 68) : Color.FromRgb(19, 31, 52), 90);
        g.DrawRoundedRectangle(gradient, darkMode ? new Pen(Ink(Color.FromRgb(68, 87, 116)), 1) : null, bounds, UiStyle.Corner(11), UiStyle.Corner(11));
        double pad = narrow ? 9 : 13;
        double a = bounds.Left + pad, z = bounds.Right - pad, top = bounds.Top;
        var from = b.From.Local();
        var until = b.Until.Local();
        string fmt = ClockFormat(b.From, b.Until);
        string date = RangeLabel(b.From, b.Until);
        var heading = Text(date, 12.5, OnDark, true);
        if (heading.Width > z - a)
        {
            // Keep the date or explicit UTC offsets even at midnight / DST rollover.
            string startLabel = ChartTime.Label(b.From, "M/d " + fmt);
            int days = (until.Date - from.Date).Days;
            string endLabel = (days == 0 ? "" : T($"+{days}天 ", $"+{days}d ")) + ChartTime.Label(b.Until, fmt);
            heading = Text(startLabel + " – " + endLabel, 11.5, OnDark, true);
            if (heading.Width > z - a)
            {
                heading = Text(ChartTime.Label(b.From, fmt) + " – " + endLabel, 11.5, OnDark, true);
                if (heading.Width > z - a)
                    heading = Text(ChartTime.Label(b.From, fmt) + " – " + endLabel, 11.5 * (z - a) / heading.Width, OnDark, true);
            }
        }
        Label(g, heading, a, top + (small ? 13 : 16));
        var rule = new Pen(Ink(Color.FromArgb(41, 200, 221, 253)), 1 / dpi);
        g.DrawLine(rule, new Point(a, top + (small ? 25 : 30)), new Point(z, top + (small ? 25 : 30)));
        if (vacant)
        {
            Label(g, Text(Vacant, 12, OnDarkDim), a, top + 45);
            return;
        }
        var rows = CardRows(b);
        int[] idx = h / scale < 117 ? new[] { 0, 1, 2, 7 } : small || h / scale < 164 ? new[] { 0, 1, 2, 4, 6, 7 } : h / scale >= 190 ? new[] { 0, 1, 2, 3, 4, 5, 6, 7 } : new[] { 0, 1, 2, 4, 5, 6, 7 };
        double y0 = small ? 28 : 34;
        double space = (h - (drill ? 27 : 6) - y0) / idx.Length;
        for (int row = 0; row < idx.Length; row++)
        {
            int i = idx[row];
            double y = top + y0 + space * (row + .5);
            bool selected = i == Highlight;
            if (selected)
                g.DrawRoundedRectangle(Ink(Color.FromArgb(22, 95, 232, 205)), null,
                new Rect(a - 5, y - space / 2, z - a + 10, space), UiStyle.Corner(4), UiStyle.Corner(4));
            double font = Math.Min(12.25, Math.Max(8.5, space * .72 / scale));
            var name = Text(rows[i].Label, font, selected ? Teal : OnDarkDim);
            var number = Text(rows[i].Value, font + .25, selected ? Teal : OnDark, selected);
            if (name.Width + number.Width > z - a - 6)
            {
                var fit = (z - a - 6) / (name.Width + number.Width);
                name = Text(rows[i].Label, font * fit, selected ? Teal : OnDarkDim);
                number = Text(rows[i].Value, (font + .25) * fit, selected ? Teal : OnDark, selected);
            }
            Label(g, name, a, y);
            Label(g, number, z, y, 1);
        }
        if (drill)
        {
            double y = bounds.Bottom - 14;
            var action = Text(keyboard ? T("回车查看会话 →", "Enter to open →") : T("点击数据点查看会话", "Click point for sessions"), 11.7, Teal);
            Label(g, action, a, y);
            var partial = Text(T("未满时段", "Partial"), 11.5, OnDarkDim);
            if (IsPartial(b) && action.Width + partial.Width + 8 <= z - a)
                Label(g, partial, z, y, 1);
        }
    }

    void UpdateCursor()
    {
        var target = hovered >= 0 && buckets[hovered].Count > 0 && RangePicked != null ? Cursors.Hand :
            hovered >= 0 ? Cursors.Cross : Cursors.Arrow;
        if (Cursor != target)
            Cursor = target;
    }
    void Change(int index)
    {
        if (pressed >= 0 && pressed != index)
            CancelPress();
        if (hovered == index)
            return;
        hovered = index;
        UpdateCursor();
        UpdateReading();
        InvalidateVisual();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        suppressed = false;
        keyboard = false;
        Change(PointerAt(e.GetPosition(this)));
    }
    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (keyboard && IsKeyboardFocusWithin)
            return;
        suppressed = false;
        keyboard = false;
        Change(-1);
    }
    internal void Pick(int index)
    {
        if (index < 0 || index >= buckets.Length)
            return;
        Bucket b = buckets[index];
        if (b.Count > 0)
            RangePicked?.Invoke(b.From, b.Until);
    }
    void CancelPress()
    {
        pressed = -1;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        pressed = -1;
        base.OnLostMouseCapture(e);
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pos = e.GetPosition(this);
        int index = PointerAt(pos);
        if (index < 0)
            return;
        e.Handled = true;
        Focus();
        keyboard = suppressed = false;
        Change(index);
        if (buckets[index].Count > 0 && CaptureMouse())
        {
            pressed = index;
            pressLocation = pos;
        }
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (pressed < 0)
            return;
        e.Handled = true;
        var pos = e.GetPosition(this);
        var delta = pos - pressLocation;
        int selected = pressed;
        bool activate = selected == PointerAt(pos) &&
            Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance;
        CancelPress();
        if (activate)
            Pick(selected);
    }
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (empty == null && !IsMouseOver && buckets.Length > 0)
        {
            keyboard = true;
            Change(peak);
        }
    }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        keyboard = false;
        suppressed = true;
        Change(-1);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (empty != null || buckets.Length == 0)
            return;
        int i = hovered >= 0 ? hovered : peak;
        switch (e.Key)
        {
            case Key.Escape:
                if (hovered < 0)
                    return;
                CancelPress();
                suppressed = true;
                keyboard = false;
                Change(-1);
                break;
            case Key.Left:
            case Key.Right:
            case Key.Home:
            case Key.End:
                keyboard = true;
                suppressed = false;
                Change(e.Key == Key.Home ? 0 : e.Key == Key.End ? buckets.Length - 1 :
                    Math.Clamp(i + (e.Key == Key.Left ? -1 : 1), 0, buckets.Length - 1));
                break;
            case Key.Enter:
            case Key.Space:
                if (hovered < 0)
                {
                    keyboard = true;
                    suppressed = false;
                    Change(peak);
                }
                else
                    Pick(i);
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
