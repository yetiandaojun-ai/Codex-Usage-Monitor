using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
namespace UsageDesk;

sealed class BalanceChart : FrameworkElement
{
    readonly List<Limit> points;
    readonly bool dark;
    int hover = -1;
    internal bool HasSelection => hover >= 0;
    bool keyboard;
    string reading = "";
    readonly Typeface font = new(UiStyle.Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    double plotLeft, plotRight;
    public BalanceChart(List<Limit> source, bool dark)
    {
        points = source;
        this.dark = dark;
        ClipToBounds = true;
        Focusable = true;
        AutomationProperties.SetName(this, T("剩余额度变化", "Remaining quota"));
        UpdateReading();
        MouseMove += (_, e) =>
        {
            var x = e.GetPosition(this).X;
            if (points.Count == 0)
                return;
            keyboard = false;
            var time = points[0].Stamp + Math.Clamp((x - plotLeft) / Math.Max(1, plotRight - plotLeft), 0, 1) * (points[^1].Stamp - points[0].Stamp);
            int a = 0, b = points.Count - 1;
            while (a < b)
            {
                int m = (a + b) / 2;
                if (points[m].Stamp < time)
                    a = m + 1;
                else
                    b = m;
            }
            Set(a > 0 && time - points[a - 1].Stamp < points[a].Stamp - time ? a - 1 : a);
        };
        MouseLeave += (_, _) =>
        {
            if (!keyboard)
                Set(-1);
        };
        GotKeyboardFocus += (_, _) =>
        {
            keyboard = true;
            Set(points.Count - 1);
        };
        LostKeyboardFocus += (_, _) =>
        {
            keyboard = false;
            Set(-1);
        };
        KeyDown += (_, e) =>
        {
            if (points.Count == 0)
                return;
            if (e.Key == Key.Escape && hover >= 0)
            {
                keyboard = false;
                Set(-1);
                e.Handled = true;
            }
            else if (e.Key is Key.Left or Key.Right or Key.Home or Key.End)
            {
                keyboard = true;
                Set(e.Key == Key.Home ? 0 : e.Key == Key.End ? points.Count - 1 : Math.Clamp((hover < 0 ? points.Count - 1 : hover) + (e.Key == Key.Left ? -1 : 1), 0, points.Count - 1));
                e.Handled = true;
            }
        };
    }
    protected override AutomationPeer OnCreateAutomationPeer() => new ChartAutomationPeer(this, () => reading);

    static string Percentage(Limit point) => point.Left.ToString("0.#", CultureInfo.InvariantCulture) + "%";
    static string Caption(Limit point)
    {
        string time = ChartTime.Label(point.Stamp, "MM/dd HH:mm:ss");
        string pct = Percentage(point);
        return T($"{time}    剩余 {pct}", $"{time}    {pct} left");
    }
    static string NoReadings => T("暂无额度记录", "No quota readings.");
    void UpdateReading()
    {
        string value = points.Count == 0 ? NoReadings : hover < 0
            ? T("未选择，最新记录 ", "No selection. Latest ") + Caption(points[^1])
            : T("已选 ", "Selected ") + Caption(points[hover]);
        string help = points.Count == 0 ? "" : T("左右键查看相邻记录，Home 和 End 到首尾，Esc 取消选择。",
            "Use Left and Right to inspect readings, Home and End for the first and last, Esc to clear selection.");
        ChartAutomationPeer.Update(this, ref reading, value, help);
    }
    void Set(int index)
    {
        if (index != hover)
        {
            hover = index;
            UpdateReading();
            InvalidateVisual();
        }
    }
    internal static string AxisFormat(long start, long end, long gap)
    {
        string date = start.Local().Date != end.Local().Date ? "MM/dd " : "";
        return date + (gap < 60 ? "HH:mm:ss" : "HH:mm");
    }
    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        double scale = UiStyle.TextScale;
        double y0 = 20 * scale, y1 = ActualHeight - 27 * scale;
        if (w < 120 || y1 <= y0)
            return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        Brush brush(string hex) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        var label = brush(dark ? "#A4B8D6" : "#647794");
        var trace = PlotTheme.Trace(dark);
        var ink = new SolidColorBrush(trace);
        var line = new Pen(brush(dark ? "#32405A" : "#E1E8F2"), 1);
        FormattedText TextFor(string text, Brush color) => new(text, CultureInfo.GetCultureInfo(English ? "en-US" : "zh-CN"), FlowDirection.LeftToRight, font, 12.5 * scale, color, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (points.Count == 0)
        {
            var message = TextFor(NoReadings, label);
            dc.DrawText(message, new Point((w - message.Width) / 2, (ActualHeight - message.Height) / 2));
            return;
        }
        var min = 100d;
        var max = 0d;
        foreach (var p in points)
        {
            max = Math.Max(max, p.Left);
            min = Math.Min(min, p.Left);
        }
        min = Math.Floor(min / 5) * 5;
        max = Math.Ceiling(max / 5) * 5;
        if (max - min < 10)
        {
            min = Math.Max(0, max - 10);
            max = Math.Min(100, min + 10);
        }
        var span = Math.Max(1, points[^1].Stamp - points[0].Stamp);
        var ticks = new FormattedText[5];
        plotLeft = 36;
        plotRight = w - 24 * scale;
        for (int i = 0; i < ticks.Length; i++)
        {
            double level = min + (max - min) * i / 4.0;
            var tick = ticks[i] = TextFor(level.ToString("0.##", CultureInfo.InvariantCulture) + "%", label);
            plotLeft = Math.Max(plotLeft, Math.Ceiling(tick.Width) + 11);
        }
        if (plotRight - plotLeft < 30)
            return;
        double X(Limit q) => plotLeft + (plotRight - plotLeft) * (q.Stamp - points[0].Stamp) / span;
        double Y(double value) => y1 - (value - min) / (max - min) * (y1 - y0);
        for (int i = 0; i <= 4; i++)
        {
            double n = min + (max - min) * i / 4.0, y = Y(n);
            var t = ticks[i];
            dc.DrawText(t, new Point(plotLeft - 10 - t.Width, y - t.Height / 2));
            dc.DrawLine(line, new Point(plotLeft, y), new Point(plotRight, y));
        }
        if (points.Count > 1)
        {
            var path = new StreamGeometry();
            using (var c = path.Open())
            {
                c.BeginFigure(new Point(X(points[0]), y1), true, true);
                double last = Y(points[0].Left);
                foreach (var p in points)
                {
                    c.LineTo(new Point(X(p), last), true, false);
                    last = Y(p.Left);
                    c.LineTo(new Point(X(p), last), true, false);
                }
                c.LineTo(new Point(X(points[^1]), y1), true, false);
            }
            dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(47, trace.R, trace.G, trace.B), Color.FromArgb(3, trace.R, trace.G, trace.B), 90), null, path);
            var step = new Pen(ink, 2);
            for (int i = 1; i < points.Count; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                var joint = new Point(X(b), Y(a.Left));
                dc.DrawLine(step, new Point(X(a), Y(a.Left)), joint);
                dc.DrawLine(step, joint, new Point(X(b), Y(b.Left)));
            }
        }
        string timeFormat = AxisFormat(points[0].Stamp, points[^1].Stamp, span / 8);
        double labelRoom = Math.Max(92, TextFor(points[0].Stamp.Local().ToString(timeFormat), label).Width + 21);
        int count = Math.Min((int)Math.Clamp((plotRight - plotLeft) / labelRoom, 1, 8), (int)Math.Min(span, 8));
        double taken = -8;
        for (int i = 0; i <= count; i++)
        {
            if (points.Count < 2 && i > 0)
                break;
            var t = TextFor(ChartTime.Label(points[0].Stamp + span * i / count, timeFormat), label);
            double anchor = Math.Clamp(plotLeft + (plotRight - plotLeft) * i / count - t.Width / 2, 0, Math.Max(0, w - t.Width));
            if (anchor < taken + 8)
                continue;
            dc.DrawText(t, new Point(anchor, y1 + 4));
            taken = anchor + t.Width;
        }
        var point = points[hover < 0 ? points.Count - 1 : hover];
        double px = X(point), py = Y(point.Left);
        if (hover >= 0)
            dc.DrawLine(new Pen(ink, 1), new Point(px, y0), new Point(px, y1));
        dc.DrawEllipse(ink, new Pen(Brushes.White, 1.5), new Point(px, py), 4.5, 4.5);
        string pct = Percentage(point);
        var caption = TextFor(hover >= 0 ? Caption(point) : pct, Brushes.White);
        if (caption.Width > w - 14)
            caption = TextFor($"{point.Stamp.Local():HH:mm}  {pct}", Brushes.White);
        double bh = Math.Ceiling(caption.Height) + 6;
        double bx = Math.Clamp(px - caption.Width - 17, 0, Math.Max(0, w - caption.Width - 16));
        double by = py > bh + 16 ? py - bh - 8 : py + 9;
        double radius = UiStyle.Corner(5);
        dc.DrawRoundedRectangle(new SolidColorBrush(UiStyle.HeroStart), null, new Rect(bx, by, caption.Width + 14, bh), radius, radius);
        dc.DrawText(caption, new Point(bx + 7, by + 3));
    }
}
