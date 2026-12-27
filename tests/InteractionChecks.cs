using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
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
        var previous = windows.FirstOrDefault(x => !SameView(x, Active()));
        if (previous != null)
        {
            priorWindow = picked;
            priorPeriod = period;
            picked = previous;
            period = 0;
            Zoom(Unix(originalDay), Unix(originalDay.AddDays(1)));
            SelectPage(2);
            Check(picked == null && period == 1, "leave daily drilldown restores prior range");
        }
        else
            Go(2);
        daySelected = null;
        dayIndex = 0;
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
        File.WriteAllText(outputPath + ".interaction.txt", "PASS navigation / page validation enter escape / repeated filters / scope / drilldown / settings / export safety");
    }
}
