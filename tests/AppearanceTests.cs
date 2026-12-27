using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
namespace UsageDesk;

internal static class AppearanceTests
{
    internal static void Run()
    {
        var saved = English;
        try
        {
            var p = new Preferences { Accent = "bad", FontName = null!, Language = "fr", Look = "broken", UiPercent = 400, TextPercent = 0, Material = "broken" };
            p.NormalizeAppearance();
            StateTests.Check(p.UiPercent == 140 && p.TextPercent == 90 && p.Material == "solid" && p.Accent == "#3567E4" && p.Look == "classic", "appearance value validation");
            foreach (var s in new[] { "#FFFFFF", "#000000", "#FCCA00", "#B93284", "#007C78", "#3567E4" })
            {
                p.Accent = s;
                foreach (bool dark in new[] { false, true })
                {
                    UiStyle.Apply(p, dark);
                    StateTests.Check(UiStyle.Contrast(UiStyle.Decode(UiStyle.Action), Colors.White) >= 4.5, "accent label contrast");
                    StateTests.Check(UiStyle.Contrast(UiStyle.Decode(UiStyle.Primary), UiStyle.Decode(UiStyle.Surface)) >= 4.5, "accent text contrast");
                }
            }
            p.Look = "soft";
            p.FollowSystem = true;
            p.Material = "mica";
            p.Language = "en-US";
            p.UiPercent = 115;
            p.TextPercent = 105;
            var roundtrip = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(p))!;
            UiStyle.Apply(roundtrip, false);
            StateTests.Check(English && roundtrip.Material == "mica" && roundtrip.FollowSystem && roundtrip.UiPercent == 115 && UiStyle.Corner(10) > 10 && Math.Abs(UiStyle.TextScale - 1.05) < .0001, "appearance round trip");
            StateTests.Check(T("设置", "Settings") == "Settings", "English lookup");
        }
        finally { UiStyle.Apply(new Preferences(), false); I18n.English = saved; }
    }
}
public partial class Dashboard
{
    async Task AppearanceChecks(string path, Func<string, Task> shot, Action<string, FrameworkElement> panel)
    {
        if (!IsSample || preview == null)
            throw new InvalidOperationException("Sample-only checks");
        var w = Width;
        var h = Height;
        var before = tariff;
        var words = new List<string>();
        void Inspect(DependencyObject node, string name)
        {
            if (node is UIElement u && !u.IsVisible)
                return;
            if (node is TextBlock text)
            {
                var v = text.Text;
                if (English && v.Any(c => c >= '\u4e00' && c <= '\u9fff') && !v.Contains("简体中文") && !v.Contains(" / 语言"))
                    words.Add(name + " " + v);
                return;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                Inspect(VisualTreeHelper.GetChild(node, i), name);
        }
        async Task Capture(string name)
        {
            await shot("-" + name);
            Inspect(Frame, name);
        }
        void Check(bool pass, string reason) => StateTests.Check(pass, "appearance: " + reason);
        Go(4);
        SelectSettingsPage(1);
        await Capture("general");
        SelectSettingsPage(2);
        ChangeFxSource(FxRates.Manual);
        await Capture("manual");
        exchangeBox!.Text = "7.055";
        budgetBox!.Text = "58";
        SelectSettingsPage(3);
        await Capture("alerts");
        Check(budgetBox.Text == "58" && exchangeBox.Text == "7.055", "draft retained between tabs");
        clearRate?.Invoke();
        clearBudget?.Invoke();
        SelectSettingsPage(2);
        ChangeFxSource(FxRates.Online);
        await Capture("rates");
        Check(tariff.UsdCny == 7.1234m, "simulated daily quote");
        ChangeFxSource(FxRates.Card);
        Check(tariff.UsdCny == before.UsdCny, "rate card restored");
        SelectSettingsPage(0);
        prefs.Accent = "#007C78";
        prefs.Look = "soft";
        prefs.Material = "mica";
        RefreshAppearance();
        await Capture("appearance");
        panel("-fonts", FontPicker(_ => { }));
        prefs.Material = "acrylic";
        prefs.Look = "flat";
        prefs.Accent = "#7045D8";
        SetLanguage("en-US", true);
        await Capture("appearance-en");
        panel("-welcome-en", SetupContent(() => { }));
        Check(Pages[0] == "Overview" && Pages[4] == "Settings" && prefs.Language == "en-US", "language applied");
        SelectSettingsPage(1);
        await Capture("general-en");
        SelectSettingsPage(2);
        await Capture("rates-en");
        SelectSettingsPage(3);
        await Capture("alerts-en");
        panel("-floating-settings-en", FloatSettingsContent(() => { }));
        panel("-surges-en", SurgeSettingsContent(() => { }));
        Go(0);
        await Capture("overview-en");
        foreach (int section in new[] { 1, 2, 3, 5, 6, 7, 8, 9 })
        {
            Go(section);
            await Capture("en-" + section);
        }
        Go(8);
        SelectReport(1);
        await Capture("models-en");
        SelectReport(2);
        await Capture("monthly-en");
        SelectReport(0);
        Go(7);
        SelectMonitor(1);
        await Capture("yield-en");
        SelectMonitor(2);
        await Capture("resets-en");
        SelectMonitor(0);
        Go(0);
        ToggleMini();
        await Capture("mini-en");
        SetMiniMode(1);
        await Capture("compact-en");
        SetMiniMode(2);
        await Capture("multi-en");
        SetMiniMode(0);
        ToggleMini();
        prefs.FontName = UiStyle.Installed.FirstOrDefault(x => x.Source == "Segoe UI")?.Source ?? "";
        prefs.TextPercent = 120;
        Go(4);
        SelectSettingsPage(0);
        ChangeScale(125);
        await Capture("zoom");
        Check(displayScale > 1.1 && FontScale > 1.19, "independent zoom and font size");
        prefs.Dark = true;
        Width = 858;
        Height = 686;
        UpdateLayout();
        RefreshAppearance();
        await Capture("narrow-settings-en");
        SelectSettingsPage(1);
        await Capture("narrow-general-en");
        SelectSettingsPage(2);
        await Capture("narrow-rates-en");
        foreach (var section in new[] { 0, 1, 3, 5, 6, 7, 8 })
        {
            Go(section);
            await Capture("narrow-en-" + section);
        }
        Check(displayScale <= 1.01 && prefs.UiPercent == 125, "fit small window without forgetting zoom");
        Width = w;
        Height = h;
        settingsPage = 0;
        ResetAppearance();
        ResetExchange();
        tariff = before;
        InitialRate(before);
        prefs.Dark = false;
        RefreshAppearance();
        Go(0);
        UpdateLayout();
        ApplyWindowScale();
        FitNavigation();
        Check(!English && Pages[4] == "偏好设置", "language restored");
        File.WriteAllLines(path + ".labels.txt", words.Distinct());
        Check(words.Count == 0, "unexpected Chinese interface strings in English views");
        File.WriteAllText(path + ".appearance.txt", "PASS themes / language / zoom / manual and simulated online rates / drafts");
    }
}
