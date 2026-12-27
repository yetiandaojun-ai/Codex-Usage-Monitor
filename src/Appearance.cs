global using static UsageDesk.I18n;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace UsageDesk;

// Each process has one dashboard. Resolve text at display time, including menu
// rebuilds. User-supplied names and stable data keys never pass through a translator.
internal static class I18n
{
    internal static bool English
    {
        get; set;
    }
    internal static string T(string zh, string en) => English ? en : zh;
}

sealed partial class Preferences
{
    public string Language { get; set; } = "zh-CN";
    public string FontName { get; set; } = "";
    public int TextPercent { get; set; } = 100;
    public int UiPercent { get; set; } = 100;
    public string Look { get; set; } = "classic";
    public string Accent { get; set; } = "#3567E4";
    public string Material { get; set; } = "solid";
    public bool FollowSystem
    {
        get; set;
    }

    public void NormalizeAppearance()
    {
        Language = Language == "en-US" ? "en-US" : "zh-CN";
        TextPercent = Math.Clamp(TextPercent, 90, 120);
        UiPercent = Math.Clamp(UiPercent, 85, 140);
        if (Look is not ("classic" or "soft" or "flat"))
            Look = "classic";
        if (Material is not ("solid" or "mica" or "acrylic"))
            Material = "solid";
        Accent = UiStyle.ParseAccent(Accent);
        FontName ??= "";
    }
}

internal static class UiStyle
{
    internal static readonly FontFamily DefaultFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    internal static FontFamily Font { get; private set; } = DefaultFont;
    internal static double TextScale { get; private set; } = 1;
    internal static string Theme { get; private set; } = "classic";
    internal static Color Accent { get; private set; } = Color.FromRgb(53, 103, 228);
    internal static Color HeroStart
    {
        get; private set;
    }
    internal static Color HeroEnd
    {
        get; private set;
    }
    internal static string Primary = "", Action = "", Tint = "", Soft = "", Canvas = "", Surface = "", Stroke = "";
    internal static string ParseAccent(string? hex) =>
        hex is { Length: 7 } && hex[0] == '#' && hex.Skip(1).All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : "#3567E4";
    internal static Color Decode(string value) => (Color)ColorConverter.ConvertFromString(value);
    internal static Color Mix(Color a, Color b, double t)
    {
        byte Channel(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromRgb(Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }
    internal static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    internal static double Contrast(Color a, Color b)
    {
        static double Component(byte v) => v <= 10 ? v / 3294.6 : Math.Pow((v / 255.0 + .055) / 1.055, 2.4);
        static double L(Color c) => .2126 * Component(c.R) + .7152 * Component(c.G) + .0722 * Component(c.B);
        double x = L(a), y = L(b);
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }
    static Color Legible(Color target, Color bg, Color direction, double min)
    {
        for (int step = 0; step <= 100; step++)
        {
            var candidate = Mix(target, direction, step / 100d);
            if (Contrast(candidate, bg) >= min)
                return candidate;
        }
        return direction;
    }
    internal static double Corner(double radius) => radius <= 0 ? 0 : Theme switch
    {
        "flat" => Math.Min(4, radius),
        "soft" => Math.Min(22, radius * 1.35),
        _ => radius
    };
    internal static void Apply(Preferences p, bool dark)
    {
        p.NormalizeAppearance();
        English = p.Language == "en-US";
        Theme = p.Look;
        TextScale = p.TextPercent / 100d;
        if (p.FontName.Length == 0)
            Font = DefaultFont;
        else
        {
            var known = Installed.FirstOrDefault(f => f.Source == p.FontName);
            Font = known == null ? DefaultFont : new FontFamily(known.Source + ", Segoe UI, Microsoft YaHei UI");
        }
        var chosen = Decode(p.Accent);
        var frame = Decode(dark ? "#171F2F" : "#FFFFFF");
        var bg = Decode(dark ? "#101622" : "#F4F6FA");
        var action = Legible(chosen, Colors.White, Colors.Black, 4.55);
        var text = Legible(chosen, frame, dark ? Colors.White : Colors.Black, dark ? 6.9 : 5.3);
        var spot = dark ? Mix(text, Colors.White, .1) : Mix(action, Colors.White, .055);
        if (Theme == "soft")
        {
            bg = Mix(bg, chosen, dark ? .095 : .07);
            frame = Mix(frame, chosen, dark ? .065 : .021);
        }
        if (Theme == "flat")
        {
            bg = Decode(dark ? "#12161C" : "#F6F7F8");
            frame = Decode(dark ? "#191F28" : "#FFFFFF");
        }
        Accent = spot;
        Primary = Hex(text);
        Action = Hex(action);
        Canvas = Hex(bg);
        Surface = Hex(frame);
        Stroke = Hex(Mix(frame, dark ? Colors.White : Decode("#1D3758"), Theme == "flat" ? .18 : .115));
        Tint = Hex(Mix(frame, text, dark ? .17 : .105));
        Soft = Hex(Mix(frame, text, dark ? .065 : .043));
        HeroStart = Mix(Decode("#101D32"), action, Theme == "flat" ? .06 : .22);
        HeroEnd = Mix(Decode("#1C2F49"), action, Theme == "flat" ? .20 : .48);
    }
    static readonly Lazy<List<FontFamily>> fonts = new(() => Fonts.SystemFontFamilies
        .Where(f => !string.IsNullOrWhiteSpace(f.Source) && !f.Source.StartsWith("@") && f.Source.IndexOfAny(new[] { ',', '#', '/', (char)92, ':' }) < 0)
        .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToList());
    internal static IReadOnlyList<FontFamily> Installed => fonts.Value;
    internal static string FontLabel(FontFamily family)
    {
        var code = System.Windows.Markup.XmlLanguage.GetLanguage(English ? "en-US" : "zh-CN");
        return family.FamilyNames.TryGetValue(code, out string? name) ? name : family.Source;
    }
}

public partial class Dashboard
{
    double FontScale => mini ? 1 : UiStyle.TextScale;
    string ActionColor => UiStyle.Action;
    bool systemDark;
    double displayScale = 1;
    static bool ReadTheme()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int n && n == 0;
        }
        catch { return false; }
    }
    void SystemThemeChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!prefs.FollowSystem || closing)
            return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (closing || !prefs.FollowSystem)
                return;
            bool value = ReadTheme();
            if (value == systemDark)
                return;
            systemDark = value;
            if (!mini)
                RefreshAppearance(false);
        }));
    }
    void LoadAppearance()
    {
        UiStyle.Apply(prefs, Dark);
        FontFamily = UiStyle.Font;
        FontSize = 13 * UiStyle.TextScale;
        Title = IsSample ? T("Codex 用量助手 · 演示", "Codex Usage Monitor · Demo") : T("Codex 用量助手", "Codex Usage Monitor");
        Resources["ButtonRadius"] = new CornerRadius(UiStyle.Corner(8));
        Resources["SegmentRadius"] = new CornerRadius(UiStyle.Corner(7));
        Resources["HoverBrush"] = B("#32" + ActionColor[1..]);
        Resources["FocusBrush"] = B(Purple);
    }
    void SetLanguage(string code, bool rebuild)
    {
        prefs.Language = code == "en-US" ? "en-US" : "zh-CN";
        I18n.English = prefs.Language == "en-US";
        noticeUntil = 0;
        if (rebuild)
            RefreshAppearance();
        else if (!IsSample && ProfileApproved(prefs))
            prefs.Save();
    }
    void ResetAppearance()
    {
        prefs.Language = "zh-CN";
        prefs.FontName = "";
        prefs.TextPercent = prefs.UiPercent = 100;
        prefs.Look = "classic";
        prefs.Accent = "#3567E4";
        prefs.Material = "solid";
        prefs.FollowSystem = false;
    }
    void RefreshAppearance(bool save = true)
    {
        double y = scroller.VerticalOffset;
        bool oldLanguage = appliedEnglish;
        LoadAppearance();
        appliedEnglish = English;
        if (save)
            Save();
        if (tray != null && oldLanguage != English)
            LocalizeTray();
        InvalidateMiniAppearance();
        if (!mini)
        {
            Build();
            RestoreScroll(y);
        }
    }
    bool appliedEnglish;
    void ApplyWindowScale()
    {
        if (mini || layout.ColumnDefinitions.Count == 0)
            return;
        var client = ContentSize;
        double target = WindowLayout.Scale(client.Width, client.Height, prefs.UiPercent);
        displayScale = target;
        if (Math.Abs(target - 1) < .00001)
            layout.LayoutTransform = Transform.Identity;
        else if (layout.LayoutTransform is not ScaleTransform prior || Math.Abs(prior.ScaleX - target) > .00001)
            layout.LayoutTransform = new ScaleTransform(target, target);
        ShowEffectiveScale();
    }
    void ChangeScale(int requested)
    {
        prefs.UiPercent = Math.Clamp(requested, 85, 140);
        var scale = prefs.UiPercent / 100d;
        if (WindowState == WindowState.Normal && !mini)
        {
            double w = Math.Max(Width, Math.Ceiling(866 * scale) + 2);
            double h = Math.Max(Height, Math.Ceiling(590 * scale) + 2);
            if (preview == null && (w > Width || h > Height))
                MoveInsideWorkArea(Left, Top, w, h, false);
            if (preview != null)
            {
                Width = w;
                Height = h;
            }
        }
        RefreshAppearance();
    }
    void ScaleDialog(Window dialog)
    {
        var scale = mini ? 1 : Math.Clamp(displayScale, .85, 1.4);
        dialog.FontFamily = FontFamily;
        dialog.SourceInitialized += (_, _) =>
        {
            if (dialog.Content is not FrameworkElement child)
                return;
            var area = FloatArea();
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = child.DesiredSize;
            var limit = Math.Min((area.Width - 56) / Math.Max(1, size.Width), (area.Height - 90) / Math.Max(1, size.Height));
            double fit = Math.Min(scale, Math.Max(.65, limit));
            if (Math.Abs(fit - 1) < .001)
                return;
            child.LayoutTransform = new ScaleTransform(fit, fit);
        };
    }
}
