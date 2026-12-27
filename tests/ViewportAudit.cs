using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Threading.Tasks;
using System.Linq;
using System.Windows.Threading;
using System.Windows.Controls.Primitives;
using System.Globalization;
namespace UsageDesk;
public partial class Dashboard
{
    async Task ViewportAudit(string path, Func<string, Task> shot)
    {
        if (!IsSample || preview == null)
            throw new InvalidOperationException();
        var issues = new List<string>();
        int views = 0, controls = 0;
        void Measure(DependencyObject v, string test)
        {
            if (v is UIElement el && !el.IsVisible)
                return;
            if (v is TextBlock t && t.Text.Length > 0 && t.TextWrapping == TextWrapping.NoWrap && !t.Text.Contains('\n'))
            {
                var bounds = t.TransformToAncestor(Frame).TransformBounds(new Rect(t.RenderSize));
                var text = new FormattedText(t.Text, CultureInfo.CurrentCulture, t.FlowDirection,
                    new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch), t.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(t).PixelsPerDip);
                if (bounds.Left < -2 || bounds.Right > Frame.ActualWidth + 2)
                    issues.Add($"{test} outside {bounds.Left:F1}/{bounds.Right:F1} {t.Text}");
                if (t.ActualWidth + 3 < text.Width && t.ActualWidth < text.Width * .96)
                    issues.Add($"{test} short {t.ActualWidth:F1}/{text.Width:F1} {t.Text}");
                if (t.ActualHeight + 3 < text.Height)
                    issues.Add($"{test} low {t.ActualHeight:F1}/{text.Height:F1} {t.Text}");
                if (English && t.Text.Any(c => c >= '\u4e00' && c <= '\u9fff') && !t.Text.Contains("简体中文"))
                    issues.Add($"{test} lang {t.Text}");
                controls++;
            }
            if (v is ButtonBase btn)
            {
                var box = btn.TransformToAncestor(Frame).TransformBounds(new Rect(btn.RenderSize));
                if (box.Left < -2 || box.Right > Frame.ActualWidth + 2)
                    issues.Add($"{test} BUTTON {box.Left:F1}/{box.Right:F1} {System.Windows.Automation.AutomationProperties.GetName(btn)}");
            }
            for (int n = 0; n < VisualTreeHelper.GetChildrenCount(v); n++)
                Measure(VisualTreeHelper.GetChild(v, n), test);
        }
        var initial = live!;
        var originalId = accountId;
        var profiles = accounts.People.ToList();
        var links = accounts.Links.ToList();
        var logged = archive.Reads.ToList();
        try
        {
            var another = links.First(x => x.Owner != accountId && x.Snapshot.Reset > Now);
            var alias = accounts.Find(another.Owner)!;
            Go(1);
            sessionSearch!.Text = Alias(usage[0].SessionKey);
            OpenSession(usage[0].SessionKey);
            SetActiveQuota(another.Snapshot, alias.Identity);
            SyncCurrent(true);
            Render();
            StateTests.Check(page == 0 && inspect == null && sessionSearch == null && accountId == another.Owner && query == "", "account switch invalidates old session view");
            SetActiveQuota(initial, accounts.Find(originalId)!.Identity);
            SyncCurrent(true);
            accounts.Observe("synthetic-conflict", another.Snapshot);
            SetWindow(another.Snapshot);
            StateTests.Check(ViewConflict && exportList.Count == 0 && range.Count == 0, "ambiguous historical requests cannot be exported");
        }
        finally
        {
            accounts.People = profiles;
            accounts.Links = links;
            archive.Reads = logged;
            accountId = originalId;
            live = initial;
            accountOverlap = false;
            noticeUntil = 0;
            DataChanged();
            SyncCurrent(true);
            SetWindow(null);
        }
        var w0 = Width;
        var h0 = Height;
        async Task Layout()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            UpdateLayout();
        }
        async Task SizeCase(double w, double h, string label, bool extra)
        {
            Width = w;
            Height = h;
            await Layout();
            await Layout();
            async Task Inspect(string suffix, bool capture = false)
            {
                await Layout();
                Measure(Root, label + "_" + suffix);
                if (capture)
                    await shot("-" + label + "-" + suffix);
                views++;
            }
            foreach (var i in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })
            {
                Go(i);
                await Inspect(i.ToString(), extra && i is 0 or 2 or 3 or 6 || !extra && i == 0);
                if (i == 1)
                {
                    OpenSession(usage[0].SessionKey);
                    await Inspect("detail", extra);
                    ReturnToList();
                }
                if (i == 4)
                {
                    for (int j = 1; j < 4; j++)
                    {
                        SelectSettingsPage(j);
                        await Inspect("pref" + j, extra && j == 3);
                    }
                    SelectSettingsPage(0);
                }
                if (i == 7)
                {
                    SelectMonitor(1);
                    await Inspect("eff", extra);
                    SelectMonitor(2);
                    await Inspect("cards");
                    SelectMonitor(0);
                }
                if (i == 8)
                {
                    SelectReport(1);
                    await Inspect("model");
                    SelectReport(2);
                    await Inspect("month");
                    SelectReport(0);
                }
            }
        }
        // Repeated SizeChanged events must not reset the working set, even mid-gesture.
        Go(1);
        await Layout();
        var find = sessionSearch!;
        string value = Alias(usage[0].SessionKey);
        find.Text = value;
        find.CaretIndex = 2;
        var ids = exportList.Select(r => r.Id).ToHashSet();
        int steps = 0;
        foreach (double width in new[] { 1380, 1120, 1012, 1009, 966, 961, 958, 924, 858, 890, 1011, 1280, 1620, 1120 })
        {
            Width = width;
            Height = width < 1000 ? 590 : 832;
            await Layout();
            StateTests.Check(ReferenceEquals(find, sessionSearch) && query == value && find.CaretIndex == 2 &&
                ids.SetEquals(exportList.Select(r => r.Id)), "live resize preserves search");
            StateTests.Check(compactNav == CompactNavigation, "navigation adapted before resize stopped");
            steps++;
        }
        Go(0);
        await Layout();
        var snapshot = range.Select(r => r.Id).ToHashSet();
        var graph = body.Child;
        foreach (double width in new[] { 858, 940, 1010, 1300, 1680, 1860, 1040, 925, 1120 })
        {
            Width = width;
            Height = width < 1050 ? 620 : 910;
            await Layout();
            StateTests.Check(ReferenceEquals(graph, body.Child) && snapshot.SetEquals(range.Select(r => r.Id)), "resize retained overview");
            steps++;
        }
        // This is a dedicated test window, never the real user's dashboard.
        // Keep it transparent and non-activating while exercising native state transitions.
        var opacity = Opacity;
        var startX = Left;
        var startY = Top;
        try
        {
            Opacity = 0;
            IsHitTestVisible = false;
            CheckMode();
            void CheckMode() => StateTests.Check(WindowState == WindowState.Normal, "normal before maximize");
            Width = w0;
            Height = h0;
            await Layout();
            WindowState = WindowState.Maximized;
            await Layout();
            StateTests.Check(WindowState == WindowState.Maximized && Frame.Margin.Left > 0, "native maximize");
            ToggleMini();
            await Layout();
            StateTests.Check(mini && WindowState == WindowState.Normal && ActualWidth < 650, "mini from maximized");
            ToggleMini();
            await Layout();
            StateTests.Check(!mini && WindowState == WindowState.Maximized, "restore maximized from mini");
            WindowState = WindowState.Normal;
            await Layout();
            StateTests.Check(Math.Abs(ActualWidth - w0) < 3 && Math.Abs(ActualHeight - h0) < 3, "restore prior size");
        }
        finally
        {
            WindowState = WindowState.Normal;
            Left = startX;
            Top = startY;
            Width = w0;
            Height = h0;
            await Layout();
            IsHitTestVisible = true;
            Opacity = opacity;
        }
        foreach (var lang in new[] { "zh-CN", "en-US" })
        {
            prefs.TextPercent = 120;
            prefs.UiPercent = 140;
            SetLanguage(lang, true);
            await SizeCase(858, 590, lang + "-small", true);
            await SizeCase(1416, 1018, lang + "-large", false);
        }
        Width = w0;
        Height = h0;
        prefs.TextPercent = prefs.UiPercent = 100;
        SetLanguage("zh-CN", true);
        Go(0);
        await Layout();
        File.WriteAllLines(path + ".viewport.txt", new[] { $"resize={steps} maximize=ok views={views} controls={controls} findings={issues.Count}" }.Concat(issues));
        StateTests.Check(!issues.Any(x => x.Contains(" BUTTON ") || x.Contains(" lang ") || x.Contains(" outside ")), "viewport controls or localization");
    }
}
