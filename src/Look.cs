using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Globalization;
using IconPath = System.Windows.Shapes.Path;
namespace UsageDesk;

public partial class Dashboard
{
    static readonly CultureInfo US = CultureInfo.GetCultureInfo("en-US");
    static string N(long n) => n.ToString("N0", US);
    static string Num(double n)
    {
        // Round first so a boundary value cannot render as 1000.00K or 10000.00 万.
        double v = Math.Abs(n);
        if (English)
        {
            if (v >= 999995000)
                return (n / 1e9).ToString("0.00", US) + "B";
            if (v >= 999995)
                return (n / 1e6).ToString("0.00", US) + "M";
            if (v >= 10000)
                return (n / 1e3).ToString("0.00", US) + "K";
        }
        else
        {
            if (v >= 99999950)
                return (n / 1e8).ToString("0.00", US) + " 亿";
            if (v >= 10000)
                return (n / 1e4).ToString("0.00", US) + " 万";
        }
        return n.ToString("N0", US);
    }
    static string USD(decimal n) => n is > 0 and < 0.005m ? "<$0.01" : "$" + n.ToString("N2", US);
    string Cny(decimal n) => n > 0 && n * tariff.UsdCny < .005m ? "<¥0.01" : "¥" + (n * tariff.UsdCny).ToString("N2", US);
    static string Pct(double? n) => n is null ? "—" : n.Value.ToString("0.00", US) + "%";
    static string Cash(Totals a) => a.Unpriced > 0 && a.Calls == a.Unpriced ? T("待定价", "No price") : USD(a.Cash) + (a.Unpriced > 0 ? "*" : "");
    string Converted(Totals t) => t.Calls > 0 && t.Calls == t.Unpriced ? T("待定价", "No price") : T("约 ", "≈ ") + Cny(t.Cash) + (t.Unpriced > 0 ? "*" : "");
    static string Partial(Totals t, decimal cost) => t.Calls > 0 && t.Calls == t.Unpriced ? "—" : USD(cost) + (t.Unpriced > 0 ? "*" : "");
    static readonly Dictionary<string, Brush> brushes = new();
    static Brush B(string s)
    {
        if (!brushes.TryGetValue(s, out var brush))
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s));
            brush.Freeze();
            brushes[s] = brush;
        }
        return brush;
    }
    static LinearGradientBrush Fade(string a, string b, double angle = 20) => new((Color)ColorConverter.ConvertFromString(a), (Color)ColorConverter.ConvertFromString(b), angle);
    bool Dark => prefs.FollowSystem ? systemDark : prefs.Dark;
    string Bg => UiStyle.Canvas;
    string Card => UiStyle.Surface;
    string Ink => Dark ? "#F0F5FF" : "#16233A";
    string Sub => Dark ? "#B0BED3" : "#566983";
    string Line => UiStyle.Stroke;
    string Light => Dark ? "#242F43" : "#EFF3F8";
    string Purple => UiStyle.Primary;
    string Tint => UiStyle.Tint;
    string Teal => Dark ? "#60D6BD" : "#087E70";
    string Aqua => Dark ? "#183F40" : "#E3F8F1";
    string Warm => Dark ? "#FFCD90" : "#A25614";
    string Blue => UiStyle.Hex(UiStyle.Accent);
    string Sea => Dark ? "#5BD5C5" : "#14AF9D";
    string Gold => Dark ? "#FFBE78" : "#F1A140";
    string Dim => Dark ? "#91A3BD" : "#70809A";
    string PanelTint => UiStyle.Soft;
    const string Navy = "#121F39", SideText = "#C3D1E8", W = "#FFFFFF", Clear = "Transparent";
    static Thickness Sp(double l = 0, double t = 0, double r = 0, double b = 0) => new(l, t, r, b);
    static T Pad<T>(T e, double l = 0, double t = 0, double r = 0, double b = 0) where T : FrameworkElement
    {
        e.Margin = Sp(l, t, r, b);
        return e;
    }
    static T End<T>(T e) where T : FrameworkElement
    {
        e.HorizontalAlignment = HorizontalAlignment.Right;
        return e;
    }
    static T Mid<T>(T e) where T : FrameworkElement
    {
        e.VerticalAlignment = VerticalAlignment.Center;
        return e;
    }
    static T Tip<T>(T e, string? text) where T : FrameworkElement
    {
        if (!string.IsNullOrEmpty(text))
        {
            e.ToolTip = text;
            ToolTipService.SetInitialShowDelay(e, 600);
            ToolTipService.SetBetweenShowDelay(e, 0);
            ToolTipService.SetShowDuration(e, 9000);
        }
        return e;
    }
    TextBlock Txt(string? text, double size = 13, string? color = null, bool bold = false)
    {
        return new TextBlock { Text = text ?? "", VerticalAlignment = VerticalAlignment.Center, FontSize = (size < 14 ? Math.Max(12, size + .5) : size) * FontScale, Foreground = B(color ?? Ink), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
    }
    static StackPanel Stack(params UIElement[] items)
    {
        var z = new StackPanel();
        foreach (var el in items)
            z.Children.Add(el);
        return z;
    }
    static StackPanel Row(params UIElement[] items)
    {
        var z = Stack(items);
        z.Orientation = Orientation.Horizontal;
        z.VerticalAlignment = VerticalAlignment.Center;
        return z;
    }
    static Grid GridOf(string spec, bool cols, params UIElement[] items)
    {
        Grid g = new();
        foreach (var part in spec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var x = part == "a" ? GridLength.Auto : part.EndsWith('*') ? new GridLength(part == "*" ? 1 : double.Parse(part[..^1], US), GridUnitType.Star) : new GridLength(double.Parse(part, US));
            if (cols)
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = x });
            else
                g.RowDefinitions.Add(new RowDefinition { Height = x });
        }
        for (int n = 0; n < items.Length; n++)
        {
            var it = items[n];
            if (cols)
                Grid.SetColumn(it, n);
            else
                Grid.SetRow(it, n);
            g.Children.Add(it);
        }
        return g;
    }
    static Grid Col(string spec, params UIElement[] xs) => GridOf(spec, true, xs);
    static Grid Rows(string spec, params UIElement[] xs) => GridOf(spec, false, xs);
    static Border Box(UIElement? e, string bg, double radius = 12, double pad = 0, string? border = null)
    {
        return new Border { Child = e, Background = B(bg), Padding = new Thickness(pad), CornerRadius = new CornerRadius(radius is >= 6 and <= 18 ? UiStyle.Corner(radius) : radius), BorderThickness = new Thickness(border == null ? 0 : 1), BorderBrush = border == null ? null : B(border) };
    }
    Border PanelCard(UIElement e, double pad = 17) => Box(e, Card, 13, pad, Line);
    FrameworkElement HeadRow(UIElement content)
    {
        var hdr = Box(content, Light, 7);
        hdr.Padding = Sp(6, 1, 6, 1);
        hdr.Height = 32;
        return Pad(hdr, 0, 8);
    }
    Border Divider() => new() { Height = 1, Background = B(Line) };
    static Ellipse Dot(string c, double size = 7) => new() { Width = size, Height = size, Fill = B(c), VerticalAlignment = VerticalAlignment.Center };
    static readonly Dictionary<string, string> paths = new()
    {
        ["collapse"] = "M4 3H20Q22 3 22 5V19Q22 21 20 21H4Q2 21 2 19V5Q2 3 4 3Z M9 3V21 M16 9L13 12L16 15",
        ["expand"] = "M4 3H20Q22 3 22 5V19Q22 21 20 21H4Q2 21 2 19V5Q2 3 4 3Z M9 3V21 M14 9L17 12L14 15",
        ["restore"] = "M3 7H17V21H3Z M7 7V3H21V17H17",
        ["more"] = "M5 12H5.3 M12 12H12.3 M19 12H19.3",
        ["play"] = "M3 12A9 9 0 1 1 21 12A9 9 0 1 1 3 12 M10 8L16 12L10 16Z",
        ["report"] = "M4 21V3H15L20 8V21Z M14 3V9H20 M8 12H16 M8 16H13",
        ["speed"] = "M4 18A9 9 0 1 1 20 18 M12 14L17 9 M10 18H14",
        ["swap"] = "M4 8H19L15 4 M20 16H5L9 20",
        ["bars"] = "M5 19V12 M12 19V5 M19 19V9 M2 22H22",
        ["people"] = "M9 11A4 4 0 1 1 9 3A4 4 0 1 1 9 11 M2 21V19A6 6 0 0 1 8 13H10A6 6 0 0 1 16 19V21 M16 4A3.5 3.5 0 0 1 16 11 M18 14Q22 15 22 20",
        ["edit"] = "M14 5L19 10 M4 15L16 3Q17 2 18 3L21 6Q22 7 21 8L9 20L3 21Z M14 21H21",
        ["home"] = "M3 3H11V11H3Z M15 3H21V8H15Z M3 15H11V21H3Z M15 12H21V21H15Z",
        ["chat"] = "M4 4H20Q22 4 22 6V16Q22 18 20 18H11L5 22V18H4Q2 18 2 16V6Q2 4 4 4Z M7 9H17 M7 13H13",
        ["wallet"] = "M4 7L18 2V7 M4 7H20V21H4Q2 21 2 19V6Q2 5 4 5L17 2 M20 11H15A2.5 2.5 0 0 0 15 16H21V11Z",
        ["clock"] = "M3 10A9.5 9.5 0 1 1 4 17 M2 4L3 10 9 8 M12 7V13L16 15",
        ["settings"] = "M3 6H9 M13 6H21 M3 12H15 M19 12H21 M3 18H6 M10 18H21 M9 6A2 2 0 1 0 13 6A2 2 0 1 0 9 6 M15 12A2 2 0 1 0 19 12A2 2 0 1 0 15 12 M6 18A2 2 0 1 0 10 18A2 2 0 1 0 6 18",
        ["photo"] = "M3 4H21V20H3Z M3 16L9 11 14 16 17 13 21 17 M14 8A1.5 1.5 0 1 0 17 8 A1.5 1.5 0 1 0 14 8",
        ["refresh"] = "M21 10A9 9 0 0 0 5 6L3 9 M3 3V9H9 M3 14A9 9 0 0 0 19 18L21 15 M21 21V15H15",
        ["save"] = "M12 2V16 M6 10L12 16L18 10 M3 15V21H21V15",
        ["mini"] = "M2 4H22V20H2Z M11 11H19V17H11Z",
        ["pin"] = "M13 2L22 11 M14 3L10 7 5 8 16 19 17 14 21 10 M10 14L3 21",
        ["close"] = "M5 5L19 19 M19 5L5 19",
        ["minus"] = "M4 12H20",
        ["max"] = "M4 4H20V20H4Z",
        ["back"] = "M15 4L7 12L15 20",
        ["next"] = "M9 4L17 12L9 20",
        ["drop"] = "M5 9L12 16L19 9",
        ["token"] = "M12 2L22 7L12 12L2 7Z M2 12L12 17L22 12 M2 17L12 22L22 17",
        ["copy"] = "M9 8H21V22H9Z M15 8V3H3V16H9",
        ["sun"] = "M12 2V4 M12 20V22 M2 12H4 M20 12H22 M5 5L6.5 6.5 M17.5 17.5L19 19 M19 5L17.5 6.5 M6.5 17.5L5 19 M7 12A5 5 0 1 0 17 12 A5 5 0 1 0 7 12",
        ["moon"] = "M21 15A9.5 9.5 0 1 1 9 3 A9 9 0 0 0 21 15Z",
        ["pulse"] = "M1 13H6L10 4L14 20L18 9L20 13H23",
        ["dollar"] = "M17 6C16 3 7 3 7 8C7 13 17 10 17 16C17 21 8 21 6 18 M12 2V22",
        ["bot"] = "M4 7H20V20H4Z M9 12V14 M15 12V14 M12 7V3 M10 3H14 M1 12V16 M23 12V16",
        ["search"] = "M3 10.5 A7.5 7.5 0 1 0 18 10.5 A7.5 7.5 0 1 0 3 10.5 M16 16L22 22",
        ["check"] = "M4 12L10 18L20 6",
        ["cal"] = "M3 5H21V21H3Z M3 10H21 M8 3V7 M16 3V7 M8 14H10 M14 14H16 M8 17H10",
        ["time"] = "M2 12 A10 10 0 0 1 22 12 A10 10 0 0 1 2 12 M12 6V12L16 14",
        ["hist"] = "M4 20V12 M10 20V4 M16 20V9 M22 20V2",
        ["arrow"] = "M3 12H21 M14 5L21 12L14 19",
        ["info"] = "M2 12A10 10 0 1 1 22 12A10 10 0 1 1 2 12 M12 11V17 M12 7V7.5",
        ["zoom"] = "M3 9V3H9 M15 3H21V9 M3 15V21H9 M21 15V21H15"
    };
    static readonly Dictionary<string, Geometry> iconData = new();
    new static Viewbox Icon(string name, string color, double size = 18)
    {
        if (!iconData.TryGetValue(name, out var g))
        {
            g = Geometry.Parse(paths[name]);
            g.Freeze();
            iconData[name] = g;
        }
        var path = new IconPath { Data = g, Stroke = B(color), StrokeThickness = 1.85, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, Child = canvas };
    }
    static Button ButtonEl(UIElement c, Action act, string? tip = null, string bg = Clear, double px = 10, double py = 6)
    {
        var b = Tip(new Button { Content = c, Background = B(bg), Padding = Sp(px, py, px, py) }, tip);
        if (tip != null)
            AutomationProperties.SetName(b, tip);
        b.Click += (_, e) => { e.Handled = true; act(); };
        return b;
    }
    Button Tool(string key, string tip, Action act, string? color = null, bool active = false)
    {
        var b = ButtonEl(Icon(key, color ?? (active ? Purple : Sub), 17), act, tip, active ? Tint : Clear, 0, 0);
        b.Width = b.Height = 32;
        return b;
    }
    Button ActionButton(string label, Action act, string? icon = null, bool accent = false)
    {
        string fg = accent ? W : Ink;
        var b = ButtonEl(icon == null ? Txt(label, 12.5, fg, true) : Row(Icon(icon, fg, 15), Pad(Txt(label, 12.5, fg, true), 6)), act, null, accent ? ActionColor : Card, 11, 7);
        AutomationProperties.SetName(b, label);
        if (!accent)
        {
            b.BorderThickness = new Thickness(1);
            b.BorderBrush = B(Line);
        }
        b.Height = Math.Max(35, 17 * FontScale + 18);
        return b;
    }
    // All short, mutually exclusive controls share native checked state and keyboard behavior.
    // Use stable group names for focus when the containing panel is rebuilt.
    Border Switcher(string[] labels, int value, Action<int> choose, bool small = false)
    {
        var group = Row();
        string name = string.Join("|", labels);
        KeyboardNavigation.SetTabNavigation(group, KeyboardNavigationMode.Once);
        for (int i = 0; i < labels.Length; i++)
        {
            int k = i;
            var b = FilterButton(labels[i], labels[i], false, () => choose(k));
            b.Height = Math.Ceiling((small ? 26 : 30) * Math.Max(1, FontScale));
            b.Padding = new Thickness(small ? 9 : 11, 0, small ? 9 : 11, 0);
            b.FontSize = (small ? 12.2 : 13) * FontScale;
            AutomationProperties.SetAutomationId(b, "segment:" + name + "#" + i);
            group.Children.Add(b);
        }
        var strip = FilterStrip(group, name);
        SetOption(strip, value);
        return strip;
    }
    void SetOption(Border strip, int index)
    {
        bool previous = updatingFilterState;
        try
        {
            updatingFilterState = true;
            if (strip.Child is Panel parent)
            {
                var buttons = parent.Children.OfType<RadioButton>().ToList();
                for (int k = 0; k < buttons.Count; k++)
                    if (buttons[k].IsChecked != (k == index))
                        buttons[k].IsChecked = k == index;
            }
        }
        finally { updatingFilterState = previous; }
    }
    static IEnumerable<RadioButton> Segments(DependencyObject? root)
    {
        if (root == null)
            yield break;
        if (root is RadioButton radio)
        {
            yield return radio;
            yield break;
        }
        if (root is TextBlock or Viewbox)
            yield break;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            foreach (var b in Segments(VisualTreeHelper.GetChild(root, i)))
                yield return b;
    }
    void FollowSegment(RadioButton? prior)
    {
        if (prior == null || prior.IsLoaded && Root.IsAncestorOf(prior))
            return;
        string id = AutomationProperties.GetAutomationId(prior);
        if (!id.StartsWith("segment:", StringComparison.Ordinal))
            return;
        var restorePage = page;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (closing || mini || !IsActive || restorePage != page || Keyboard.FocusedElement is TextBox)
                return;
            if (Keyboard.FocusedElement is UIElement node && node.IsVisible && Root.IsAncestorOf(node))
                return;
            var active = Segments(Root).FirstOrDefault(e => e.IsVisible && e.IsChecked == true && AutomationProperties.GetAutomationId(e) == id);
            active?.Focus();
        }));
    }
    Border Chip(string text, string? fg = null, string? bg = null)
    {
        var v = Box(Txt(text, 11, fg ?? Purple, true), bg ?? Tint, 5);
        v.Padding = Sp(7, 3, 7, 3);
        return Mid(v);
    }
    FrameworkElement Bar(double f, string color, double height = 5)
    {
        double v = Math.Clamp(f, 0, 1);
        var g = Col($"{Math.Max(v, .000001).ToString("F7", US)}* {Math.Max(1 - v, .000001).ToString("F7", US)}*", Box(null, color, height), new Grid());
        g.Height = height;
        return Mid(Box(g, Light, height));
    }
    static Border Mark()
    {
        var g = new Canvas { Width = 34, Height = 34 };
        foreach (var (x, y, h, c) in new[] { (7, 15, 11, W), (15, 7, 19, W), (23, 11, 15, "#9CF3E7") })
        {
            var b = Box(null, c, 2.5);
            b.Width = 4.5;
            b.Height = h;
            Canvas.SetLeft(b, x);
            Canvas.SetTop(b, y);
            g.Children.Add(b);
        }
        var tile = Box(g, UiStyle.Action, 10);
        tile.Background = Fade(UiStyle.Hex(UiStyle.Mix(UiStyle.Accent, Colors.White, .20)), UiStyle.Action, 58);
        return tile;
    }
}
