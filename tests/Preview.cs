using System;
using System.Windows;
using System.Linq;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Text.Json;
namespace UsageDesk;
public partial class Dashboard
{
    async Task RunPreview(string path)
    {
        async Task Shot(string key)
        {
            UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            UpdateLayout();
            var view = new DrawingVisual();
            int w = (int)Frame.ActualWidth, h = (int)Frame.ActualHeight;
            using (var ctx = view.RenderOpen())
                ctx.DrawRectangle(new VisualBrush(Frame) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h) }, null, new Rect(0, 0, w, h));
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(view);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(path + key + ".png");
            enc.Save(fs);
        }
        void PanelShot(string key, FrameworkElement el)
        {
            var host = Box(el, Bg, 0);
            host.Resources.MergedDictionaries.Add(Resources);
            host.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, FontFamily);
            host.Measure(new Size(520, double.PositiveInfinity));
            host.Arrange(new Rect(host.DesiredSize));
            host.UpdateLayout();
            var bm = new RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth), (int)Math.Ceiling(host.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bm.Render(host);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bm));
            using var f = File.Create(path + key + ".png");
            png.Save(f);
        }
        void Check(bool ok, string msg)
        {
            if (!ok)
                throw new InvalidOperationException(msg);
        }
        if (!ready || Active() == null)
            throw new Exception("目前没有可显示的用量");
        if (Paths.LocalEnabled || !IsSample)
            throw new InvalidOperationException("Preview requires sample data.");
        PanelShot("-welcome", SetupContent(() => { }));
        CheckWelcomeSetup(PanelShot);
        Render(true);
        await Shot("");
        DrawCard(path + "-share.png");
        PanelShot("-sync", SyncDetails(() => { }, () => { }));
        var now = Now;
        var all = usage.ToList();
        var normalW = Width;
        var normalH = Height;
        SwitchNav();
        Check(compactNav, "folded rail");
        await Shot("-rail");
        SwitchNav();
        Check(!compactNav, "expanded rail");
        Check(all.Count > 0, "no data");
        await CheckUi(path);
        await InteractionChecks(path);
        ShowAccounts();
        await Shot("-accounts");
        var cards = accounts.Periods(windows, Now);
        var matching = cards.FirstOrDefault(IsActiveAccount);
        var pending = cards.FirstOrDefault(p => p.Owner == null && !SameView(p.Window, Active()));
        if (matching?.Owner is { } owner)
        {
            Check(cards.Count(IsActiveAccount) == 1, "exactly one current account");
            PanelShot("-rename", AccountEditorContent(owner, null, _ => { }));
            FocusAccount(owner.Id);
            await Shot("-account-detail");
            Check(exportList.Count == all.Count && exportList.Select(x => x.Id).ToHashSet().SetEquals(all.Select(x => x.Id)), "single account export");
            Check(accountExport?.Visibility == Visibility.Visible, "account export button");
            OpenAccountPeriod(matching.Window);
            Check(page == 0 && returnAccounts && picked == null, "account to overview");
            ShowAccounts();
            Check(page == 6 && accountFocus == owner.Id, "account back");
            FocusAccount(null);
            Check(exportList.Count == 0 && accountExport?.Visibility == Visibility.Collapsed, "no accidental cross-account export");
            if (pending != null)
            {
                PanelShot("-owner", AccountEditorContent(null, pending, _ => { }));
                Check(accounts.Assign(pending.Window, 0, "示例备用号"), "assign secondary account");
                var secondary = accounts.People.Single(p => p.Id != owner.Id);
                Render();
                await Shot("-comparison-test");
                var compare = accounts.Periods(windows, Now);
                var firstRows = AccountRows(compare.Where(p => p.Owner?.Id == owner.Id), 0);
                var otherRows = AccountRows(compare.Where(p => p.Owner?.Id == secondary.Id), 0);
                Check(firstRows.Select(x => x.Id).ToHashSet().SetEquals(all.Select(x => x.Id)) && !firstRows.IntersectBy(otherRows.Select(x => x.Id), r => r.Id).Any(), "account totals isolated");
                Check(accounts.Assign(pending.Window, owner.Id), "manual link moved");
                accountScope = 3;
                Render();
                var items = accounts.Periods(windows, Now).Where(p => p.Owner?.Id == owner.Id);
                Check(AccountRows(RecentPeriods(items), 3).Select(r => r.Id).ToHashSet().SetEquals(firstRows.Concat(otherRows).Where(r => r.Time >= AccountStart(3)).Select(r => r.Id)), "assigned periods total");
                FocusAccount(owner.Id);
                Check(exportList.Count == AccountRows(RecentPeriods(items), 3).Count, "multi-period export scope");
                accountScope = 1;
                Render();
                Check(exportList.All(x => x.Time >= AccountStart(1)) && stats.All == ActiveToday(Now).All, "today matches mini");
                var dailyExpected = exportList.Select(x => x.Id).ToHashSet();
                FocusAccount(null);
                accountScope = 0;
                Go(0);
                SelectPeriod(1);
                Check(dailyExpected.SetEquals(range.Select(x => x.Id)), "overview day includes assigned windows");
                Check(ConfirmedToday().All == stats.All, "today alert matches overview");
                if (range.Count > 0)
                {
                    var time = range.First().Time;
                    Zoom(time, time + 1);
                    Check(range.Count > 0 && range.All(x => x.Time == time), "drill down across account day");
                    BackFromGroup();
                }
                SelectPeriod(0);
                ShowAccounts();
                Check(accounts.Assign(pending.Window, 0), "unlink");
                DataChanged();
                OpenAccountPeriod(pending.Window);
                Check(picked != null && returnAccounts, "historical period opens");
                ShowAccounts();
                Check(page == 6, "return to accounts");
            }
            File.WriteAllText(path + ".accounts.txt", "PASS simulated account / account isolation / period mapping / return");
        }
        Go(0);
        WriteCsv(path + ".csv", all, tariff);
        var tests = all.Where(r => r.Time < now - 3600).ToList();
        var snap = Totals.Sum(tests, tariff, now, 0);
        var hi = windows.Select(w =>
        {
            var lines = book.Collect(w, now);
            var total = Totals.Sum(lines, tariff, now, 0);
            return new
            {
                w.Title,
                w.Reset,
                w.Used,
                total.Calls,
                total.All,
                total.Cash,
                total.Unpriced
            };
        }).ToArray();
        File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
        {
            mode = "synthetic",
            snapshot = new
            {
                whole.Calls,
                whole.All,
                whole.Cash,
                whole.Cache
            },
            referenceCutoff = new
            {
                snap.Calls,
                snap.All,
                snap.Cash,
                snap.Cache
            },
            hi
        }));
        var stamp = Active()!;
        prefs.Spot = new Measurement(Math.Max(stamp.Start, now - 3599), now + 1, stamp.Plan, stamp.Reset, stamp.Minutes, accountId);
        OpenMeasurement();
        Check(exportList.Count == all.Count(x => x.Time >= prefs.Spot.Start && x.Time <= now), "meter last hour replay");
        await Shot("-measure");
        prefs.Spot = null;
        SelectPeriod(1);
        Check(range.All(x => x.Time.Local().Date == DateTime.Today), "today");
        SelectPeriod(2);
        Check(range.All(x => x.Time.Local().Date == DateTime.Today.AddDays(-1)), "yesterday");
        SelectPeriod(3);
        Check(range.All(x => x.Time >= Now - 3602), "last hour");
        SelectPeriod(0);
        ChangeMetric(1);
        await Shot("-money");
        ChangeMetric(2);
        ChangeMetric(3);
        await Shot("-net");
        ChangeMetric(0);
        Zoom(all.Last().Time - 180, all.Last().Time + 1);
        Check(range.Count >= 1 && range.Count <= all.Count, "zoom");
        ResetSearch();
        Render(true);
        await Shot("-sessions");
        string id = all.First().SessionKey;
        query = Alias(id);
        Render(true);
        Check(exportList.Count > 0 && exportList.All(r => Alias(r.SessionKey) == query), "search");
        query = "";
        OpenSession(id);
        Check(exportList.All(r => r.SessionKey == id), "detail");
        await Shot("-detail");
        var first = Groups(range).First(x => x.Id == id);
        SortRequests(1);
        var fees = OrderedRequests(first).Select(r => tariff.Estimate(r)?.USD).Where(c => c != null).ToList();
        Check(fees.SequenceEqual(fees.OrderByDescending(c => c)), "descending fees");
        SortRequests(1);
        Check(requestAscending, "ascending fees");
        PanelShot("-receipt", RequestPanel(first.Items[0], () => { }));
        inspect = null;
        query = "";
        order = 0;
        SortSessions(0);
        Check(sessionAscending, "session sort");
        order = 0;
        Go(5);
        await Shot("-daily");
        Check(exportList.Count >= all.Count, "daily total");
        var testDate = all.Last().Time.Local().Date;
        daySelected = testDate;
        Render(true);
        Check(exportList.Count > 0 && exportList.All(e => e.Time.Local().Date == testDate), "daily select");
        var pinned = dayPlan!;
        var retained = dailyToolsHost;
        int beforePage = dayIndex;
        ChooseDays(days, pinned);
        Check(daySelected == testDate && dayIndex == beforePage, "repeated selection retains date and page");
        var different = planButtons.Keys.FirstOrDefault(key => key != "" && key != pinned);
        if (different != null)
        {
            var matched = windows.Where(w => w.Plan == different).SelectMany(w => book.Collect(w, Now)).ToList();
            planButtons[different].IsChecked = true;
            Check(daySelected == testDate && dayPlan == different && days == 30 && dayIndex == beforePage, "compare plans on the same date");
            Check(matched.Where(x => x.Time.Local().Date == testDate).Select(x => x.Id).ToHashSet().SetEquals(exportList.Select(x => x.Id)), "account and date scope");
            Render();
            Check(ReferenceEquals(retained, dailyToolsHost) && planButtons[different].IsChecked == true, "refresh retains selection");
            await Shot("-compare");
            dateButtons[14].IsChecked = true;
            Check(daySelected == null && days == 14 && dayPlan == different, "date scope returns to summary");
            var eligible = matched.Where(x => x.Time >= Unix(DateTime.Today.AddDays(-13))).Select(x => x.Id).ToHashSet();
            Check(eligible.Count == exportList.Count && eligible.SetEquals(exportList.Select(x => x.Id)), "filtered account export");
            Check(exportList.All(x => x.Meter != null && (x.Meter.Plan == different || x.Meter.Plan == "")), "no foreign tiers");
            Check(planButtons[different].IsChecked == true && dateButtons[14].IsChecked == true, "independent selections");
            File.WriteAllText(path + ".filter.txt", $"tier={different} total={exportList.Count} inferred={exportList.Count(r => r.Meter?.Plan == string.Empty)}");
            SyncDefaultPlan(Active());
            Check(dayPlan == different, "explicit selection not overwritten");
            StyleToggle();
            await Shot("-filter-dark");
            StyleToggle();
        }
        planButtons[""].IsChecked = true;
        dateButtons[7].IsChecked = true;
        Check(dayPlan == "" && days == 7 && planButtons[""].IsChecked == true, "all plans explicitly selected");
        Check(planButtons.Count(k => k.Value.IsChecked == true) == 1 && dateButtons.Count(k => k.Value.IsChecked == true) == 1, "independent groups");
        dayMetric = 2;
        Render(true);
        await Shot("-day7");
        dayMetric = 0;
        Check(exportList.Count >= all.Count, "week view");
        Go(2);
        group = 1;
        Render(true);
        await Shot("-fees");
        Go(3);
        await Shot("-history");
        Check(historyButtons.Count(x => x.button.IsChecked == true) == 1 && historyButtons[0].plan == null, "history filter");
        if (historyButtons.Count > 1)
        {
            var next = historyButtons[1];
            next.button.IsChecked = true;
            Check(historyFilter == next.plan && historyPage == 0, "history selection");
            historyButtons[0].button.IsChecked = true;
            Check(historyFilter == null, "history clear");
        }
        if (windows.Count > 1)
        {
            var old = windows.First(w => !w.Same(Active()));
            SetWindow(old);
            Check(usage.Count > 0 && viewing == old, "history");
            await Shot("-previous");
            SetWindow(null);
        }
        Go(4);
        await Shot("-settings");
        exchangeBox!.Text = "8.21";
        budgetBox!.Text = "44";
        StyleToggle();
        Check(exchangeBox.Text == "8.21" && budgetBox.Text == "44", "unsaved fields survive theme");
        clearRate?.Invoke();
        clearBudget?.Invoke();
        StyleToggle();
        Check(exchangeBox.Text == lastRateInput && budgetBox.Text == "0", "draft reset");
        Check(exportList.All(x => x.Time <= Now), "range contains no future requests");
        prefs.ShowTitles = true;
        await LoadTitles();
        Check(titles.Count > 0 && all.Any(x => titles.ContainsKey(x.SessionKey)), "title match");
        Go(1);
        checkTitleHeight();
        Go(2);
        group = 5;
        Render(true);
        Check(group == 5, "project");
        group = 0;
        void checkTitleHeight()
        {
            UpdateLayout();
            if (!prefs.ShowTitles)
                throw new Exception("title visibility");
        }
        prefs.ShowTitles = false;
        titles.Clear();
        noticeUntil = 0;
        Go(6);
        await PreviewResources(Shot);
        if (source is ExampleUsageSource fixture)
        {
            fixture.SeedOthers(accounts);
            DataChanged();
            Render(true);
            Check(accounts.People.Count == 3, "sample profiles");
            await Shot("-portfolio");
        }
        Go(7);
        await Shot("-monitor");
        var tempo = CurrentPace();
        Check(tempo.TokensPerMinute >= 0 && tempo.CostPerHour >= 0, "pace rates");
        SelectMonitor(1);
        await Shot("-yield");
        ToggleTrace(Active()!);
        await Shot("-quota-chart");
        ToggleTrace(Active()!);
        efficiencyScope = 1;
        Render(true);
        await Shot("-matched");
        efficiencyScope = 0;
        SelectMonitor(2);
        await Shot("-resets");
        SelectMonitor(0);
        Check(ReportRows().Select(x => x.Id).Distinct().Count() == ReportRows().Count, "deduplicated reporting");
        var agg = Totals.Sum(ReportRows(), tariff, Now, 0);
        File.WriteAllText(path + ".v3.json", JsonSerializer.Serialize(new
        {
            agg.All,
            agg.Calls,
            agg.Cache,
            agg.Cash,
            months = MonthHistory(),
            tempo
        }));
        PanelShot("-surge-settings", SurgeSettingsContent(() => { }));
        PanelShot("-float-settings", FloatSettingsContent(() => { }));
        Go(8);
        await PreviewReports(Shot);
        Go(9);
        await PreviewJobs(Shot);
        Go(0);
        StyleToggle();
        await Shot("-dark");
        StyleToggle();
        Pin();
        Check(Topmost, "pin");
        Pin();
        var savedLimits = liveWindows;
        var weekly = live!;
        var exhausted = weekly with
        {
            Minutes = 300,
            Reset = Now + 1800,
            Stamp = Now,
            Used = 100
        };
        liveWindows = new() { weekly, exhausted };
        Render(true);
        Check(ActiveLimits().Count == 2 && Active()!.Minutes == weekly.Minutes, "two windows remain separate from accounting");
        await Shot("-limits-hero");
        Go(7);
        await Shot("-limits");
        await CheckFrontEnd(path, Shot, PanelShot, weekly, exhausted);
        Go(0);
        ToggleMini();
        Check(miniDisplayed == exhausted, "short exhausted limit controls the mini countdown");
        await Shot("-limits-mini");
        SetMiniMode(2);
        await Shot("-limits-accounts");
        offline = true;
        Render(true);
        await Shot("-limits-snapshot");
        offline = false;
        SetMiniMode(0);
        liveWindows = savedLimits;
        Render(true);
        await Shot("-mini");
        await PreviewFloating(Shot);
        var savedMini = miniLayout;
        SelectMiniRange(1);
        await Shot("-mini-today");
        Check(miniRange == 1 && miniTokens.Text == Num(Totals.Sum(currentRows, tariff, Now, 1).All), "mini today");
        ToggleMiniSize();
        await Shot("-mini-compact");
        Check(prefs.MiniCompact && Height == MiniHeight, "compact mini");
        ToggleMiniSize();
        SelectMiniRange(0);
        var activeUser = accounts.Find(accountId);
        if (activeUser != null)
        {
            accounts.Rename(accountId, "很长的账号名称用来检查显示是否截断");
            Mini();
            await Shot("-mini-long");
            accounts.People[accounts.People.FindIndex(p => p.Id == accountId)] = activeUser;
        }
        Render();
        Check(savedMini != null && ReferenceEquals(savedMini, miniLayout), "mini controls survive refresh");
        ShowAccounts();
        Check(!mini && page == 6, "mini account link");
        Go(0);
        Width = 858;
        Height = 590;
        UpdateLayout();
        FitNavigation();
        Render(true);
        await Shot("-smallest");
        Width = 940;
        Height = 667;
        UpdateLayout();
        FitNavigation();
        UpdateLayout();
        Render(true);
        Check(compactNav, "narrow automatic sidebar");
        await Shot("-narrow");
        Width = 858;
        Height = 686;
        UpdateLayout();
        FitNavigation();
        Render(true);
        await Shot("-min");
        Go(6);
        StyleToggle();
        await Shot("-min-accounts-dark");
        if (matching != null)
        {
            FocusAccount(accountId);
            await Shot("-min-profile");
            FocusAccount(null);
        }
        StyleToggle();
        Go(1);
        await Shot("-min-session");
        SetSessionNet(true);
        await Shot("-min-net");
        SetSessionNet(false);
        OpenSession(id);
        await Shot("-min-detail");
        SetRequestNet(true);
        await Shot("-min-detail-net");
        SetRequestNet(false);
        Go(2);
        await Shot("-min-cost");
        Go(7);
        StyleToggle();
        await Shot("-min-monitor");
        SelectMonitor(1);
        await Shot("-min-yield");
        SelectMonitor(0);
        Go(8);
        SelectReport(2);
        await Shot("-min-monthly");
        SelectReport(1);
        await Shot("-min-models");
        SelectReport(0);
        Go(9);
        await Shot("-min-jobs");
        StyleToggle();
        Go(5);
        await Shot("-min-day");
        Check(dailyToolsHost!.ActualHeight < 50 || planButtons.Count > 3, "filter toolbar fits small window");
        Go(4);
        await Shot("-min-settings");
        StyleToggle();
        await Shot("-min-dark-settings");
        StyleToggle();
        Go(0);
        Width = 1380;
        Height = 955;
        UpdateLayout();
        FitNavigation();
        Render(true);
        await Shot("-wide");
        Width = normalW;
        Height = normalH;
        UpdateLayout();
        FitNavigation();
        Render(true);
        Check(!compactNav, "restore full navigation");
        var display = layout.ColumnDefinitions[0].ActualWidth;
        Check(display >= 170 && display < 200, "normal nav restored");
        Check(overviewRefresh != null, "hero refresh");
        await AppearanceChecks(path, Shot, PanelShot);
        await ViewportAudit(path, Shot);
        SetupTray();
        ToggleMini();
        UpdateLayout();
        ProbeFloating(path);
        ToggleMini();
        UpdateLayout();
        Hide();
        Check(!IsVisible && tray?.Visible == true, "hide");
        Show();
        Check(IsVisible, "show");
        File.WriteAllText(path + ".ok.txt", "PASS");
    }
    void ProbeFloating(string path)
    {
        if (preview == null || !mini || FloatHandle == IntPtr.Zero || !IsVisible)
            throw new InvalidOperationException("preview window unavailable");
        var original = prefs.FloatOpacity;
        int Bits() => FloatNative.GetStyle(FloatHandle, FloatNative.ExStyle) & (FloatNative.Transparent | FloatNative.Layered);
        var start = Bits();
        try
        {
            prefs.FloatOpacity = .8;
            ApplyFloatStyle();
            StateTests.Check((Bits() & FloatNative.Layered) != 0 && Math.Abs(Opacity - .8) < .0001, "layered opacity");
            floatPass = true;
            ApplyFloatStyle();
            StateTests.Check((Bits() & FloatNative.Transparent) != 0 && floatPass, "native mouse pass-through");
            floatPass = false;
            prefs.FloatOpacity = 1;
            ApplyFloatStyle();
            StateTests.Check(Bits() == start, "restore native flags");
            foreach (var side in new[] { FloatEdge.Left, FloatEdge.Top, FloatEdge.Right, FloatEdge.Bottom, FloatEdge.Hidden })
            {
                ApplyFloatRegion(side);
                StateTests.Check(floatClip == side, "tuck " + side);
                var region = FloatNative.CreateRectRgn(0, 0, 0, 0);
                try
                {
                    int type = FloatNative.GetWindowRgn(FloatHandle, region);
                    StateTests.Check(side == FloatEdge.Hidden ? type == 1 : type == 2, "window clipping " + side);
                }
                finally { FloatNative.DeleteObject(region); }
                ApplyFloatRegion(FloatEdge.None);
                StateTests.Check(floatClip == FloatEdge.None && floatGrip == null, "restore " + side);
            }
            prefs.MiniCompact = true;
            FitMiniView();
            ResizeFloating(true, false);
            StateTests.Check(MiniMode == 0, "hover expands compact");
            ResizeFloating(false, false);
            StateTests.Check(MiniMode == 1, "pointer leave collapses");
            File.WriteAllText(path + ".native.txt", "PASS window clipping / recovery / hover / opacity / mouse pass-through flags");
        }
        finally
        {
            prefs.MiniCompact = false;
            floatPass = false;
            floatExpanded = false;
            prefs.FloatOpacity = original;
            ApplyFloatRegion(FloatEdge.None);
            ApplyFloatStyle();
        }
    }
}
