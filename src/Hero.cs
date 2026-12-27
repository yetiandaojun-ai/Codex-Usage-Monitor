using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
namespace UsageDesk;

internal static class PlotTheme
{
    public static Color Blend(Color a, Color b, double factor, byte opacity = 255)
    {
        var shade = UiStyle.Mix(a, b, factor);
        return Color.FromArgb(opacity, shade.R, shade.G, shade.B);
    }

    public static Color Trace(bool dark)
    {
        var c = UiStyle.Accent;
        // Keep thin lines legible against both light and dark plotting surfaces.
        double luma = (c.R * .2126 + c.G * .7152 + c.B * .0722) / 255;
        if (dark && luma < .68)
            return Blend(c, Colors.White, (.68 - luma) / (1 - luma));
        if (!dark && luma > .5)
            return Blend(c, Colors.Black, 1 - .5 / luma);
        return c;
    }
}

// Static vector background; the contours stay outside the main value and resize with the window.
sealed class BannerSurface : FrameworkElement
{
    readonly bool dark;
    public BannerSurface(bool dark)
    {
        this.dark = dark;
        IsHitTestVisible = false;
    }
    static Color ColorOf(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0)
            return;
        double r = UiStyle.Corner(16);
        var frame = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        var start = UiStyle.HeroStart;
        var end = UiStyle.HeroEnd;
        var accent = UiStyle.Accent;
        var sky = new LinearGradientBrush { StartPoint = new Point(0, .1), EndPoint = new Point(1, .9) };
        sky.GradientStops.Add(new GradientStop(start, 0));
        sky.GradientStops.Add(new GradientStop(PlotTheme.Blend(start, end, .42), .55));
        sky.GradientStops.Add(new GradientStop(end, 1));
        dc.DrawGeometry(sky, new Pen(new SolidColorBrush(PlotTheme.Blend(end, Colors.White, .18, 140)), 1), frame);
        dc.PushClip(frame);
        dc.DrawEllipse(new RadialGradientBrush(PlotTheme.Blend(accent, ColorOf("#58E6CE"), .6, dark ? (byte)36 : (byte)49), Colors.Transparent), null, new Point(w * .06, h * 1.12), w * .38, h * 1.24);
        var brush = new LinearGradientBrush(PlotTheme.Blend(accent, Colors.White, .4, 10), PlotTheme.Blend(accent, Colors.White, .65, 62), 0);
        brush.GradientStops.Add(new GradientStop(PlotTheme.Blend(accent, Colors.White, .48, 41), .65));
        var contours = new Pen(brush, .95);
        contours.Freeze();
        for (int n = 0; n < 24; n++)
        {
            double v = n / 23d;
            var path = new StreamGeometry();
            using (var c = path.Open())
            {
                c.BeginFigure(new Point(w * .40, h * (1.30 - v * .27)), false, false);
                c.BezierTo(new Point(w * .56, h * (.38 + v * .69)), new Point(w * .84, h * (1.50 - v * .14)), new Point(w * 1.08, h * (-.36 + v * 1.19)), true, false);
            }
            dc.DrawGeometry(null, contours, path);
        }
        dc.Pop();
    }
}
sealed class SegmentedDial : FrameworkElement
{
    readonly double amount;
    readonly string active, track;
    public SegmentedDial(double percent, string color, string trackColor)
    {
        amount = Math.Clamp(percent / 100, 0, 1);
        active = color;
        track = trackColor;
        IsHitTestVisible = false;
    }
    protected override void OnRender(DrawingContext dc)
    {
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double r = Math.Min(ActualWidth, ActualHeight) * .5 - 2;
        if (r < 12)
            return;
        int count = r < 40 ? 40 : 60;
        var dim = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(track)), r < 40 ? 2 : 2.5);
        var ink = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(active)), r < 40 ? 2.3 : 2.9);
        dim.StartLineCap = dim.EndLineCap = ink.StartLineCap = ink.EndLineCap = PenLineCap.Round;
        double length = r < 40 ? 5 : 8;
        for (int n = 0; n < count; n++)
        {
            var a = 2 * Math.PI * n / count;
            var d = new Vector(Math.Sin(a), -Math.Cos(a));
            dc.DrawLine(n < (amount == 0 ? 0 : Math.Clamp(Math.Round(count * amount), 1, amount == 1 ? count : count - 1)) ? ink : dim, center + d * (r - length), center + d * r);
        }
    }
}
public partial class Dashboard
{
    // Constrain only overflowing values, leaving the configured font size intact elsewhere.
    static Viewbox FitMetric(UIElement child) => new()
    {
        Child = child,
        Stretch = Stretch.Uniform,
        StretchDirection = StretchDirection.DownOnly,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center
    };

    string QuotaInk(double left) => left <= 10 ? "#FF997C" : left <= 20 ? "#FFCB79" : "#58E6CE";
    static string QuotaPercent(double value) => value switch
    {
        > 0 and < .1 => "<0.1%",
        > 99.9 and < 100 => ">99.9%",
        _ => $"{value:0.#}%"
    };
    FrameworkElement Dial(Limit window, double size)
    {
        double value = window.Left;
        string accent = QuotaInk(value);
        var g = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new SegmentedDial(value, accent, "#49D1DDEF"));
        var number = Txt(QuotaPercent(value), value >= 100 ? 24 : 27, value <= 20 ? accent : W, true);
        var legend = Txt(T("剩余", "left"), 12, "#D6E2F1");
        number.HorizontalAlignment = legend.HorizontalAlignment = HorizontalAlignment.Center;
        var content = FitMetric(Stack(number, legend));
        content.MaxWidth = size - 26;
        content.HorizontalAlignment = HorizontalAlignment.Center;
        g.Children.Add(content);
        return g;
    }
    Border Kpi(string label, string value, string icon, string ink, string tint, UIElement foot, string? hint = null)
    {
        var v = Txt(value, 27, Ink, true);
        var top = Row(Box(Icon(icon, ink, 16), tint, 8, 6), Pad(Txt(label, 13, Sub, true), 9));
        var b = Box(Rows("28 * 22", FitMetric(top), FitMetric(v), FitMetric(foot)), Card, 13, 0, Line);
        b.Padding = Sp(17, 13, 16, 12);
        return Tip(b, hint);
    }
    bool TightHero => ViewWidth - (compactNav ? 72 : 180) < 900;
    internal static string OtherQuotaLabel(Limit window)
    {
        string name = MonitorRules.WindowLabel(window);
        if (window.Left == 0)
            return T($"{name}已耗尽", $"{name} quota exhausted");
        string left = QuotaPercent(window.Left);
        return T($"{name}剩余 {left}", $"{name} · {left} left");
    }
    FrameworkElement HeroQuota(Limit q, Limit? other, Pace? pace, QuotaForecast? forecast)
    {
        const string secondary = "#D0DDF2", amber = "#FFCB79";
        bool past = picked != null;
        bool snapshot = forecast?.Snapshot == true;
        var scope = MonitorRules.WindowLabel(q);
        string used = T($"已用 {QuotaPercent(q.Used)}", $"{QuotaPercent(q.Used)} used");
        string stamp = T("最后记录  ", "Last reading  ") + DateLabel(q.Stamp);
        string hint = OtherQuotaLabel(q) + " · " + used + "\n" + (past ? stamp : ResetLabel(q));
        clock = null;
        StackPanel Countdown() => Row(Icon("time", secondary, 13), Pad(clock = Txt(Duration(q.Reset - Now), 12, secondary), 5));
        var details = Stack();
        void Add(UIElement row, double gap = 0) => details.Children.Add(Pad(FitMetric(row), 0, gap));
        if (past)
        {
            Add(Row(Txt(scope, 14, W, true), Pad(Txt(used, 12.5, secondary), 8)));
            Add(Txt(T("历史周期 · 末次快照", "Past cycle · Final reading"), 13, W, true), 6);
            Add(Txt(stamp, 12, secondary), 6);
        }
        else if (other != null)
        {
            // Keep the dial and its live countdown tied to the accounting cycle.
            var title = Row(Txt(scope, 14, W, true));
            if (snapshot)
                title.Children.Add(Pad(Txt(SnapshotStatus(offline, fetchFailed), 12, amber, true), 8));
            else if (q.Left == 0)
                title.Children.Add(Pad(Txt(T("已耗尽", "Exhausted"), 12.5, QuotaInk(0), true), 8));
            else
                title.Children.Add(Pad(Countdown(), 10));
            Add(title);
            Add(Txt(ResetLabel(q), 12, secondary), 3);
            details.Children.Add(Pad(new Border { Height = 1, Background = B("#35FFFFFF") }, 0, 8, 0, 7));
            Add(Txt(OtherQuotaLabel(other), 13, QuotaInk(other.Left), true));
            Add(Txt(ResetLabel(other), 12, secondary), 3);
            hint += "\n" + OtherQuotaLabel(other) + " · " + ResetLabel(other);
        }
        else
        {
            Add(Row(Txt(scope, 14, W, true), Pad(Txt(used, 12.5, secondary), 8)));
            string estimate = snapshot ? SnapshotStatus(offline, fetchFailed) :
                q.Left == 0 ? T("额度已耗尽", "Quota exhausted") :
                pace?.TokensLeft is { } n ? T($"约可用 {Num(n)} Token", $"≈ {Num(n)} tokens left") : T("等待更多用量记录", "Awaiting data");
            Add(Txt(estimate, 13, snapshot ? amber : q.Left == 0 ? QuotaInk(0) : W, true), 5);
            Add(Txt(ResetLabel(q), 12, secondary), 9);
            Add(snapshot ? Txt(stamp, 12, secondary) : Countdown(), 2);
        }
        var layout = Col("a * a", Dial(q, TightHero ? 87 : 99),
            Pad(Mid(details), TightHero ? 12 : 16), past ? new Grid() : Pad(Icon("next", secondary, 14), 4));
        if (past)
            return Tip(layout, hint);
        if (forecast is { Paused: false } or { Snapshot: true })
            hint += "\n" + forecast.Title + " · " + forecast.Detail;
        if (forecast is { Paused: false } && pace != null)
            hint += "\n" + pace.Hint;
        if (q.Cards is { } cards)
            hint += "\n" + T($"可用重置卡 {cards} 张", $"Reset credits available  {cards}");
        var open = ButtonEl(layout, OpenSpeed, T("查看额度监测", "Open quota monitor") + "\n" + hint, Clear, 6, 8);
        open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.Resources["HoverBrush"] = B("#29FFFFFF");
        open.Resources["FocusBrush"] = B(W);
        return open;
    }
    FrameworkElement Metrics(Limit q, Limit? other, Pace? pace, QuotaForecast? forecast)
    {
        var t = stats;
        bool tight = TightHero;
        var hero = new Grid();
        hero.Children.Add(new BannerSurface(Dark));
        string secondary = "#D0DDF2", strong = "#F7FBFF";
        var glyph = PlotTheme.Blend(UiStyle.Accent, Colors.White, .61).ToString();
        var quota = HeroQuota(q, other, pace, forecast);
        string scope = other != null && period == 0 ? MonitorRules.WindowLabel(q) + " · " : "";
        var hit = Txt(t.Hit == null ? T("无输入", "No input") : T("命中 " + Pct(t.Hit), Pct(t.Hit) + " cached"), 12.3, "#75EDD8", true);
        var use = Stack(FitMetric(Row(Icon("token", glyph, 17), Pad(Txt(scope + T("Token 总量", "Total tokens"), 13.5, secondary, true), 7))),
            Pad(FitMetric(Txt(Num(t.All), tight ? 26 : 30, W, true)), 0, 6, 0, 7),
            FitMetric(Row(Txt(N(t.Calls) + T(" 次请求", t.Calls == 1 ? " request" : " requests"), 12.2, secondary), Pad(Dot("#92ACCE", 3), 7, 0, 7), hit)));
        var converted = t.Unpriced > 0 ? T($"{N(t.Unpriced)} 笔未计价", $"{N(t.Unpriced)} unpriced") : Converted(t);
        var costHint = T("按本机记录估算，实际扣款请查看账单。", "An estimate of local usage. Check your bill for actual charges.");
        if (t.Unpriced > 0)
            costHint += T("\n仅含已计价请求。", "\nPriced requests only.") + " " + Converted(t);
        var usd = Stack(FitMetric(Row(Icon("wallet", glyph, 17), Pad(Txt(scope + T("API 等值", "Est. API cost"), 13.5, secondary, true), 7))),
            Pad(FitMetric(Txt(Cash(t), tight ? 26 : 30, W, true)), 0, 6, 0, 7),
            FitMetric(Txt(converted, 12.8, strong)));
        Border LineIn() => new Border { Background = B("#45FFFFFF"), Height = 80, Width = 1, VerticalAlignment = VerticalAlignment.Center };
        var main = Col("1.4* 1 1.08* 1 1*", Pad(quota, tight ? 8 : 15, 0, tight ? 7 : 10), LineIn(),
            Tip(Pad(Mid(use), tight ? 14 : 23, 0, tight ? 10 : 14), T($"{N(t.All)} Token\n缓存读取占总输入的 {Pct(t.Hit)}", $"{N(t.All)} tokens\nCache hit rate {Pct(t.Hit)}")),
            LineIn(), Tip(Pad(Mid(usd), tight ? 14 : 23, 0, 12), costHint + T("\n参考汇率 ", "\nUSD to CNY rate ") + tariff.UsdCny));
        hero.Children.Add(main);
        return hero;
    }
}
