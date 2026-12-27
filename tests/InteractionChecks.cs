using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace UsageDesk;
public partial class Dashboard
{
    // The preview instance has its own Preferences. Never persist these interaction probes.
    async Task InteractionChecks(string outputPath)
    {
        if (preview == null)
            throw new InvalidOperationException("Only supported in preview.");
        void Check(bool ok, string msg) => StateTests.Check(ok, "interaction: " + msg);
        async Task Layout()
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            UpdateLayout();
        }
        RadioButton SegmentAt(Border bar, int i) => ((Panel)bar.Child).Children.OfType<RadioButton>().ElementAt(i);
        RadioButton Named(string name) => Segments(Root).First(b => AutomationProperties.GetName(b) == name);
        var home = body.Child;
        SelectPage(0);
        SelectPeriod(0);
        ChangeMetric(0);
        Check(body.Child == home, "selected page and range are no-ops");
        var strip = periodStrip!;
        var met = metricBar!;
        SegmentAt(met, 1).IsChecked = true;
        Check(metric == 3 && metricBar == met && body.Child == home, "net metric in place");
        SegmentAt(met, 0).IsChecked = true;
        Check(metric == 0, "return to initial value");
        SegmentAt(strip, 1).IsChecked = true;
        Check(period == 1 && periodStrip == strip, "switch periods in place");
        SegmentAt(strip, 0).IsChecked = true;
        Check(period == 0 && periodStrip == strip, "return to cycle");
        var id = usage[0].SessionKey;
        OpenSession(id);
        Check(fromOverviewDetail && inspect == id, "session link remembers overview");
        ReturnToList();
        Check(page == 0 && !fromOverviewDetail, "session returns to overview");
        Go(1);
        await Layout();
        sessionSearch!.Text = Alias(id);
        var keep = exportList.Count;
        SelectPage(1);
        SelectPeriod(period);
        Check(query == Alias(id) && keep == exportList.Count, "repeat range keeps query");
        OpenSession(id);
        SelectPeriod(period);
        SelectPage(1);
        Check(inspect == id && exportList.All(x => x.SessionKey == id), "detail no widening");
        ReturnToList();
        Check(page == 1 && query == Alias(id), "return to filtered list");
        query = "";
        Render(true);
        var listPage = Math.Min(1, (Groups(range).Count - 1) / SizePage);
        if (listPage > 0)
        {
            await Layout();
            void UsePageKey(TextBox box, Key key)
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, 0, key)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent
                };
                box.RaiseEvent(e);
                Check(e.Handled, "pager handles " + key);
            }
            var box = pageField!;
            var firstPageBody = body.Child;
            box.Text = "0";
            UsePageKey(box, Key.Enter);
            Check(pageField == box && detailPage == 0 && notice?.Contains("页码") == true && box.SelectionLength == 1, "page validation");
            box.Text = "2";
            UsePageKey(box, Key.Escape);
            Check(pageField == box && page == 1 && box.Text == "1" && detailPage == 0 && noticeUntil == 0, "page cancellation is local");
            UsePageKey(box, Key.Enter);
            Check(body.Child == firstPageBody && pageField == box && detailPage == 0, "repeated page is a no-op");
            box.Text = "2";
            UsePageKey(box, Key.Enter);
            await Layout();
            Check(pageField != box && pageField?.Text == "2" && detailPage == 1, "enter opens the requested page");
            noticeUntil = 0;
        }
        var target = Matches(Groups(range)).Skip(listPage * SizePage).First();
        OpenSession(target.Id);
        ReturnToList();
        await Layout();
        Check(page == 1 && detailPage == listPage, "return to page");
        SelectPeriod(1);
        Go(5);
        dayIndex = 1;
        var originalDay = usage[0].Time.Local().Date;
        daySelected = originalDay;
        Render(true);
        SelectPage(5);
        Check(daySelected == originalDay && dayIndex == 1, "daily reselect");
        CheckDailyNavigation();
        daySelected = null;
        dayIndex = 0;
        Go(2);
        SelectPeriod(0);
        group = 1;
        Render(true);
        var effort = Effort(usage[0]);
        ApplyRangeGrouping("推理档位 · " + effort, x => Effort(x) == effort);
        SelectPeriod(period);
        SelectPage(1);
        Check(focusGroup != null && exportList.All(x => Effort(x) == effort), "breakdown retained");
        BackFromGroup();
        Check(page == 2 && group == 1, "back to breakdown");
        group = 0;
        Go(3);
        var previous = windows.FirstOrDefault(x => !SameView(x, Active()));
        if (previous != null)
        {
            historyPage = Math.Min(1, (windows.Count - 1) / 8);
            var h = historyPage;
            Render(true);
            SelectPage(3);
            SetWindow(previous);
            ReturnHistory();
            Check(page == 3 && historyPage == h && picked == null, "period list page");
        }
        historyPage = 0;
        Go(4);
        await Layout();
        exchangeBox!.Text = "7.1234";
        budgetBox!.Text = "37.1";
        var draft = exchangeBox;
        Named("剩余额度提醒 15%").IsChecked = true;
        Named("本机用量刷新 10 秒").IsChecked = true;
        Named("账号额度查询 1 分钟").IsChecked = true;
        Check(prefs.ScanSeconds == 10 && prefs.SyncSeconds == 60 && prefs.LowLimit == 15, "settings options");
        Check(exchangeBox == draft && exchangeBox.Text == "7.1234" && budgetBox.Text == "37.1", "amount drafts survive");
        Named("本机用量刷新 3 秒").IsChecked = true;
        Named("账号额度查询 2 分钟").IsChecked = true;
        Named("剩余额度提醒 关闭").IsChecked = true;
        Check(prefs.ScanSeconds == 3 && prefs.SyncSeconds == 120 && prefs.LowLimit == 0, "settings revert");
        clearRate?.Invoke();
        clearBudget?.Invoke();
        noticeUntil = 0;
        Go(0);
        await Layout();
        File.WriteAllText(outputPath + ".interaction.txt", "PASS navigation / page validation enter escape / repeated filters / scope / daily history and current cycle returns with export IDs / settings / export safety");
    }

    void CheckDailyNavigation()
    {
        static IEnumerable<Button> Buttons(DependencyObject root)
        {
            if (root is Button button)
            {
                yield return button;
                yield break;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Buttons(VisualTreeHelper.GetChild(root, i)))
                    yield return child;
        }
        void Click(DependencyObject root, string label)
        {
            UpdateLayout();
            var button = Buttons(root).Single(b => b.IsVisible && b.IsEnabled &&
                AutomationProperties.GetName(b).Contains(label, StringComparison.Ordinal));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        void CheckExport(IEnumerable<Entry> rows, string step)
        {
            var expected = rows.Select(x => x.Id).Order().ToArray();
            var ticket = PrepareExport();
            StateTests.Check(expected.Length > 0 && ticket != null && ExportStillValid(ticket) &&
                expected.SequenceEqual(ticket.Rows.Select(x => x.Id).Order()), "daily export IDs: " + step);
        }

        // Two sample cycles of the same plan overlap on this day. Switch cycles
        // in both directions so an accidental fallback to the active one fails.
        var day = DateTime.Today.AddDays(-2);
        var yesterday = day.AddDays(1);
        var active = Active()!;
        var past = windows.Take(8).First(w => w.Plan == active.Plan && !SameView(w, active) &&
            book.Collect(w, Now).Any(r => r.Time.Local().Date == day));
        foreach (bool historical in new[] { true, false })
        {
            var origin = historical ? past : active;
            var destination = historical ? active : past;
            Click(nav, Pages[3]);
            Click(body, DateLabel(origin.Start));
            if (!historical)
            {
                UpdateLayout();
                Segments(periodStrip).Single(b => AutomationProperties.GetName(b) == Periods[2]).IsChecked = true;
            }
            int originalPeriod = historical ? 0 : 2;
            var originalRows = book.Collect(origin, Now).Where(r => historical || r.Time.Local().Date == yesterday).ToList();
            CheckExport(originalRows, "before drilldown");
            foreach (bool back in new[] { false, true })
            {
                string route = (historical ? "history" : "yesterday") + (back ? " via back to day" : " via costs");
                Click(nav, Pages[5]);
                if (daySelected.HasValue)
                    Click(body, T("返回按天汇总", "Daily summary"));
                Click(body, day.ToString("yyyy-MM-dd", US));
                var selectedRows = exportList.ToArray();
                Click(body, DateLabel(destination.Reset));
                StateTests.Check(page == 1 && backPage == 5 && period == 0 && SameView(destination, viewing), "daily sessions: " + route);
                CheckExport(book.Collect(destination, Now).Where(r => r.Time.Local().Date == day), "daily sessions " + route);
                if (back)
                {
                    Click(body, T("回到当天", "Back to day"));
                    StateTests.Check(page == 5 && daySelected == day && period == originalPeriod && SameView(origin, viewing), "daily return: " + route);
                    CheckExport(selectedRows, "day restored " + route);
                }
                Click(nav, Pages[back ? 0 : 2]);
                StateTests.Check(page == (back ? 0 : 2) && period == originalPeriod && (historical ? SameView(origin, picked) : picked == null)
                    && SameView(origin, viewing) && backPage == -1 && zoomStart == null && zoomEnd == null, "daily scope: " + route);
                CheckExport(originalRows, route);
            }
        }
    }
}
