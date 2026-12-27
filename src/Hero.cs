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
    FrameworkElement Dial(double? value, double size, bool tiny = false)
    {
        string accent = QuotaInk(value ?? 100);
        var g = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new SegmentedDial(value ?? 0, accent, "#49D1DDEF"));
        var number = Txt(value == null ? "—" : $"{value:0.#}%", tiny ? 18 : value >= 100 ? 24 : 27, W, true);
        if (value <= 20)
            number.Foreground = B(accent);
        var legend = Txt(T("剩余", "left"), tiny ? 11 : 12, "#D6E2F1");
        number.HorizontalAlignment = legend.HorizontalAlignment = HorizontalAlignment.Center;
        var content = FitMetric(Stack(number, legend));
        content.MaxWidth = size - (tiny ? 22 : 29);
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
        string left = window.Left < .1 ? "<0.1%" : $"{window.Left:0.#}%";
        return T($"{name}剩余 {left}", $"{name} · {left} left");
    }
    FrameworkElement Metrics()
    {
        var t = stats;
        var q = viewing;
        bool past = picked != null;
        bool tight = TightHero;
        var hero = new Grid();
        hero.Children.Add(new BannerSurface(Dark));
        string secondary = "#D0DDF2", strong = "#F7FBFF";
        var glyph = PlotTheme.Blend(UiStyle.Accent, Colors.White, .61).ToString();
        var forecast = past ? null : CurrentPace();
        var estimate = forecast?.TokensLeft is { } remaining
            ? T("约可用 " + Num(remaining) + " Token", "~" + Num(remaining) + " tokens left")
            : T("等待更多用量记录", "Awaiting data");
        var next = q == null ? T("等待额度同步", "Syncing quota")
            : past ? T("最后记录  ", "Last seen  ") + DateLabel(q.Stamp)
            : T($"{q.Reset.Local():MM/dd HH:mm} 重置", $"Resets {q.Reset.Local():MM/dd HH:mm}");
        string label = past ? T("历史" + (q?.Period ?? "额度"), "Past quota")
            : q == null ? T("本周额度", "Quota") : MonitorRules.WindowLabel(q);
        clock = Txt("", 12, secondary);
        var used = q == null ? "" : T($"已用 {q.Used:0.#}%", $"{q.Used:0.#}% used");
        var description = offline && !past ? T("上次同步  ", "Synced  ") + DateLabel(q?.Stamp ?? 0)
            : past ? T("上次同步的快照", "Last snapshot") : estimate;
        // Only the primary window drives the dial, forecast and accounting.
        // Surface the tightest other constraint instead of a misleading forecast.
        var windows = past || q == null ? null : ActiveLimits();
        var other = windows is { Count: > 1 } && windows[0].Same(q) ? windows.Skip(1).MinBy(x => x.Left) : null;
        UIElement detail = Txt(description, 12.5, strong);
        string otherHint = "";
        if (other != null)
        {
            string title = OtherQuotaLabel(other);
            string color = QuotaInk(other.Left);
            otherHint = title + T($"，{other.Reset.Local():MM/dd HH:mm} 重置", $". Resets {other.Reset.Local():MM/dd HH:mm}");
            if (offline)
                otherHint += "\n" + description;
            detail = ButtonEl(Row(Txt(title, 13, color, true), Pad(Icon("next", color, 13), 3)),
                OpenSpeed, otherHint + "\n" + T("查看额度监测", "Open quota monitor"), Clear, 0, 1);
        }
        var text = Mid(Stack(
            FitMetric(Row(Txt(label, 14, W, true), Pad(Txt(used, 12.5, secondary), 8))),
            Pad(FitMetric(detail), 0, 5),
            Pad(FitMetric(Txt(next, 12, secondary)), 0, 10),
            past ? FitMetric(Txt(T("非当前周期", "Past cycle"), 12, secondary)) : Pad(FitMetric(Row(Icon("time", secondary, 13), Pad(clock, 5))), 0, 2)));
        var cardHint = q?.Cards is { } cards ? T($" 可用重置卡 {cards} 张", $" Reset credits available {cards}") : "";
        var quota = Tip(Col("a *", Mid(Dial(q?.Left, tight ? 86 : 99)), Pad(text, tight ? 12 : 16)),
            (other == null ? "" : otherHint + "\n" + label + "  ") + next + "\n" +
            (past ? T("该周期的最后一次额度记录", "Last reading for this cycle") : estimate) + "\n" + forecast?.Hint + cardHint);
        var hit = Txt(t.Hit == null ? T("无输入", "No input") : T("命中 " + Pct(t.Hit), Pct(t.Hit) + " cached"), 12.3, "#75EDD8", true);
        var use = Stack(FitMetric(Row(Icon("token", glyph, 17), Pad(Txt(T("Token 总量", "Total tokens"), 13.5, secondary, true), 7))),
            Pad(FitMetric(Txt(Num(t.All), tight ? 26 : 30, W, true)), 0, 6, 0, 7),
            FitMetric(Row(Txt(N(t.Calls) + T(" 次请求", t.Calls == 1 ? " request" : " requests"), 12.2, secondary), Pad(Dot("#92ACCE", 3), 7, 0, 7), hit)));
        var converted = t.Unpriced > 0 ? T($"{N(t.Unpriced)} 笔未计价", $"{N(t.Unpriced)} unpriced") : Converted(t);
        var costHint = T("按本机记录估算，实际扣款请查看账单。", "An estimate of local usage. Check your bill for actual charges.");
        if (t.Unpriced > 0)
            costHint += T("\n仅含已计价请求。", "\nPriced requests only.") + " " + Converted(t);
        var usd = Stack(FitMetric(Row(Icon("wallet", glyph, 17), Pad(Txt(T("API 等值", "Est. API cost"), 13.5, secondary, true), 7))),
            Pad(FitMetric(Txt(Cash(t), tight ? 26 : 30, W, true)), 0, 6, 0, 7),
            FitMetric(Txt(converted, 12.8, strong)));
        Border LineIn() => new Border { Background = B("#45FFFFFF"), Height = 80, Width = 1, VerticalAlignment = VerticalAlignment.Center };
        var main = Col("1.34* 1 1.08* 1 1*", Pad(quota, tight ? 13 : 21, 0, tight ? 10 : 16), LineIn(),
            Tip(Pad(Mid(use), tight ? 14 : 23, 0, tight ? 10 : 14), T($"{N(t.All)} Token\n缓存读取占总输入的 {Pct(t.Hit)}", $"{N(t.All)} tokens\nCache hit rate {Pct(t.Hit)}")),
            LineIn(), Tip(Pad(Mid(usd), tight ? 14 : 23, 0, 12), costHint + T("\n参考汇率 ", "\nUSD to CNY rate ") + tariff.UsdCny));
        hero.Children.Add(main);
        return hero;
    }
}
