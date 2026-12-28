using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Threading.Tasks;

namespace UsageDesk;

public partial class Dashboard
{
    static IEnumerable<T> InView<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T hit)
            yield return hit;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in InView<T>(VisualTreeHelper.GetChild(node, i)))
                yield return child;
    }
    // Exercise the same controls, journal and routed events as the window. All
    // state changes are confined to a synthetic preview launched off screen.
    async Task CheckFrontEnd(string path, Func<string, Task> shot, Action<string, FrameworkElement> panel, Limit weekly, Limit exhausted)
    {
        if (preview == null || source is not ExampleUsageSource sample || Paths.LocalEnabled)
            throw new InvalidOperationException("Requires synthetic preview");
        var checks = new List<string>();
        void Expect(bool ok, string test)
        {
            StateTests.Check(ok, test);
            checks.Add("PASS " + test);
        }
        bool VisibleText(string text) => InView<TextBlock>(Frame).Any(t => t.IsVisible && t.Text.Contains(text));
        int id = accountId;
        var threshold = prefs.LowLimit;
        var savedSettings = settingsPage;
        var savedNextPoll = nextPoll;
        var selectedScope = accountScope;
        var oldPage = pendingOnly;
        var oldPermission = prefs.LocalAccess;
        var oldErrors = errors;
        var oldStamp = loginVersion;
        var oldLatest = latest;
        var oldEpoch = connectionEpoch;
        var savedReset = resetRevision;
        var oldNotice = notice;
        var oldUntil = noticeUntil;
        var beforeRows = currentRows.Select(r => r.Id).ToHashSet();
        var limits = new List<Limit> { weekly, exhausted };
        try
        {
            prefs.LowLimit = 10;
            var forecast = DescribeForecast(weekly, ActiveLimits(), CurrentPace(), Now, false, false);
            Expect(forecast.Paused && forecast.Title == OtherQuotaLabel(exhausted) &&
                forecast.Detail.Contains(DateLabel(exhausted.Reset)), "exhausted short window overrides ambiguous forecast");
            Expect(DescribeForecast(weekly, ActiveLimits(), CurrentPace(), Now, true, false).Snapshot,
                "offline forecast paused");
            var chart = InView<BalanceChart>(body).First();
            bool Send(Key key, RoutedEvent routed)
            {
                var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(chart)!, 0, key) { RoutedEvent = routed };
                chart.RaiseEvent(e);
                return e.Handled;
            }
            Expect(Send(Key.Left, Keyboard.KeyDownEvent) && chart.HasSelection, "select a point on the quota chart");
            bool first = Send(Key.Escape, Keyboard.PreviewKeyDownEvent) || Send(Key.Escape, Keyboard.KeyDownEvent);
            Expect(first && !chart.HasSelection && page == 7, "first Escape clears the chart and keeps quota monitor");
            Expect(Send(Key.Escape, Keyboard.PreviewKeyDownEvent) && page == 0, "second Escape returns to overview");

            accountScope = 0;
            ShowAccounts();
            FocusAccount(id);
            await shot("-limits-account");
            var online = ResourceSlots();
            var current = online.Single(s => s.Person.Id == id);
            Expect(current.IsCurrent && current.Effective == exhausted && current.Other?.Minutes == weekly.Minutes &&
                current.TokensLeft == 0 && current.ValueLeft == 0 && current.Period.Window.Minutes == weekly.Minutes,
                "account displays the limiting window and retains the weekly accounting period");
            Expect(beforeRows.SetEquals(exportList.Select(r => r.Id)), "account export stays on the original requests");
            sample.PendingRead = Task.FromException<(Limit, string?, List<Limit>)>(new IOException("Simulated outage"));
            await Poll();
            sample.PendingRead = null;
            Expect(offline && ActiveLimits().Count == 2, "failed poll retains all verified constraints");
            var cached = ResourceSlots();
            var snapshot = cached.Single(s => s.Person.Id == id);
            var firstSum = new ResourceSummary(online);
            var nextSum = new ResourceSummary(cached);
            Expect(!snapshot.IsCurrent && snapshot.Effective == exhausted && snapshot.TokensLeft == 0 &&
                firstSum.Tokens == nextSum.Tokens && firstSum.Value == nextSum.Value, "offline status cannot manufacture remaining tokens or value");
            checks.Add($"Tokens online={firstSum.Tokens} offline={nextSum.Tokens}");
            OpenMeasurement();
            await shot("-feedback");
            Expect(actionBar?.IsVisible == true && actionText?.Text == notice && !string.IsNullOrWhiteSpace(notice) &&
                statusMsg!.Text.Contains(T("同步失败", "Sync failed")) && actionText!.Text != statusMsg.Text,
                "operation result and persistent offline warning are simultaneously visible");
            noticeUntil = 0;
            offline = false;
            FocusAccount(null);
            Go(4);
            SelectSettingsPage(3);
            UpdateStatus();
            Expect(alertWindows?.Children.Count == 2 && remainingLabel?.Text == "0%" &&
                remainingLabel.Foreground == B(Warm) && dailyCostLabel?.Text == Cash(ConfirmedToday()),
                "alerts show both readings, highlight 0%, and keep the cost for this account");
            await shot("-limits-alerts");
            panel("-sync-dual", SyncDetails(() => { }, () => { }));
            offline = true;
            UpdateStatus();
            Expect(alertStatusLabel!.Text.Contains(T("快照", "snapshot"), StringComparison.OrdinalIgnoreCase), "offline alerts use saved readings");
            offline = false;
            Go(0);
            await shot("-limits-before");
            nextPoll = SyncClock + 600;
            var oldReply = new TaskCompletionSource<(Limit, string?, List<Limit>)>(TaskCreationOptions.RunContinuationsAsynchronously);
            sample.PendingRead = oldReply.Task;
            var pending = Poll();
            ExpireQuota(exhausted.Reset);
            await shot("-limits-after");
            Expect(nextPoll == 0 && refreshPending && ActiveLimits().Count == 1 && Active() == weekly &&
                !VisibleText(OtherQuotaLabel(exhausted)), "short reset removes the stale badge and schedules an immediate poll");
            oldReply.SetResult((weekly, "sample-01", limits));
            await pending;
            Expect(refreshPending && nextPoll == 0 && ActiveLimits().Count == 1, "late reply cannot reinstate expired short window");
            nextPoll = 123;
            ExpireQuota(exhausted.Reset);
            Expect(nextPoll == 123, "expiry handled once");
            sample.PendingRead = Task.FromException<(Limit, string?, List<Limit>)>(new TimeoutException("sample timeout"));
            await Poll();
            Expect(offline && refreshPending && nextPoll > SyncClock && !getting &&
                ResourceSlots().Single(s => s.Person.Id == id) is { RefreshPending: true, IsCurrent: false, SignedIn: false, TokensLeft: null, ValueLeft: null },
                "a timeout after reset cannot promote a weekly balance or restart forecasts");
            await shot("-reset-offline");
            sample.PendingRead = null;
            await Poll();
            Expect(!refreshPending && !offline && nextPoll > SyncClock && ActiveLimits().Count == 1, "next successful poll resumes normal cadence");
            var ticket = PrepareExport() ?? throw new InvalidDataException("Expected a valid original range");
            sample.PendingRead = Task.FromException<(Limit, string?, List<Limit>)>(new QuotaIdentityChangedException());
            await Poll();
            sample.PendingRead = null;
            Expect(loginUnverified && !getting && Active() == null, "service identity switch detected without a new file timestamp");
            await shot("-identity");
            Expect(live == null && ActiveLimits().Count == 0 && !accounts.Conflict(weekly) && !accountOverlap &&
                !ExportStillValid(ticket) && exportList.Count == 0 &&
                VisibleText(T("账号身份待确认", "Waiting for sign-in verification")) &&
                !VisibleText(T("多个账号的额度周期重合", "Multiple accounts share")),
                "login pending hides prior balance, invalidates export and does not report a false conflict");
            await Poll();
            Expect(!loginUnverified && Active() != null && accountId == id, "successful poll resolves sign-in");
            InvalidateLogin(loginVersion + 1);
            Expect(Active() == null && !accountOverlap && !ExportStillValid(ticket), "login file change also hides the last balance");
            Go(4);
            SelectSettingsPage(3);
            UpdateStatus();
            Expect(alertWindows!.Children.Count == 0 && dailyCostLabel!.Text == "—", "unknown login cannot retain prior account values");
            sample.LocalOnly = true;
            ResetConnectionState();
            Go(3);
            fetchFailed = true;
            errors = 2;
            Notify(T("正在重新扫描", "Scanning"));
            await shot("-history-error");
            Expect(statusMsg!.Text.Contains(T("读取失败", "Read failed")), "history mode keeps read failure visible over ordinary notices");
            fetchFailed = false;
            UpdateStatus();
            Expect(statusMsg.Text.Contains("2") && statusMsg.Text.Contains(T("异常", "error")), "partial failure count remains visible");
            errors = 0;
            noticeUntil = 0;
            Go(7);
            await shot("-history-monitor");
            Expect(VisibleText(T("连接设置", "Connection settings")) && !VisibleText(T("请刷新额度", "Refresh the quota")),
                "history mode offers a connection action instead of a quota retry loop");
            Go(4);
            SelectSettingsPage(3);
            UpdateStatus();
            Expect(lowQuotaPicker?.IsEnabled == false && budgetBox?.IsEnabled == false &&
                   startMiniToggle?.IsEnabled == false && prefs.LowLimit == 10, "local-only alerts are paused without clearing preferences");
            await shot("-history-alerts");
            sample.LocalOnly = false;
            ApplyApprovedMode();
            Expect(measureButton != null && System.Windows.Automation.AutomationProperties.GetName(measureButton)
                .Contains(MeasurementText) && !HistoryOnly, "first connection rebinds the sidebar before any page change");
            CheckPairedScan(path);
            checks.Add("PASS paired journal updates the verified short window and raises only one low-window alert");
            File.WriteAllLines(path + ".frontend.txt", checks);
        }
        finally
        {
            sample.LocalOnly = false;
            sample.PendingRead = null;
            prefs.LocalAccess = oldPermission;
            fetchFailed = offline = loginUnverified = refreshPending = false;
            loginVersion = oldStamp;
            loginChanged = 0;
            connectionEpoch = oldEpoch;
            resetRevision = savedReset;
            nextPoll = savedNextPoll;
            errors = oldErrors;
            live = weekly;
            latest = oldLatest;
            liveWindows = limits;
            accountId = id;
            prefs.LowLimit = threshold;
            accountScope = selectedScope;
            pendingOnly = oldPage;
            accountFocus = null;
            notice = oldNotice;
            noticeUntil = oldUntil;
            RebindWindows(Now);
            DataChanged();
            SyncCurrent(true);
            SelectSettingsPage(savedSettings);
            Go(0);
            Header();
            Sidebar();
            Render(true);
        }
    }

    static void CheckPairedScan(string prefix)
    {
        if (Paths.LocalEnabled)
            throw new InvalidOperationException("Synthetic test only");
        var test = new Dashboard(prefix + "-synthetic");
        long now = Now;
        var main = new Limit(now + 86400, 10080, 57, "pro", now - 20);
        var cap = new Limit(now + 3600, 300, 75, "pro", now - 20);
        var root = System.IO.Path.GetFullPath(prefix + "-windows");
        var log = System.IO.Path.Combine(Directory.CreateDirectory(System.IO.Path.Combine(root, "sessions")).FullName, "paired.jsonl");
        string Line(long t, long reset, double used) => System.Text.Json.JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.FromUnixTimeSeconds(t),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    plan_type = main.Plan,
                    primary = new
                    {
                        window_minutes = 300,
                        resets_at = reset,
                        used_percent = used
                    },
                    secondary = new
                    {
                        window_minutes = 10080,
                        resets_at = main.Reset,
                        used_percent = 58
                    }
                }
            }
        }) + "\n";
        File.WriteAllText(log, Line(now - 2, cap.Reset, 100));
        using var journal = new Journal(root, System.IO.Path.Combine(root, "index"));
        test.book = journal;
        test.prefs.LowLimit = 10;
        test.SetActiveQuota(main, "sample-paired", new() { main, cap });
        journal.Scan(now);
        test.latest = journal.LocalLimit;
        test.RebindWindows(now);
        var limits = test.ActiveLimits();
        StateTests.Check(limits.Count == 2 && limits[0].Left == 42 && limits[1].Left == 0 &&
            MonitorRules.Pending(test.prefs, limits, 0, DateTime.Today, test.accountId).Single().Window.Minutes == 300 &&
            test.accounts.SavedLimits(test.accountId, main, now).Single().Left == 0, "paired live + journal reading and saved limit");
        File.AppendAllText(log, Line(now - 1, cap.Reset + 300, 5));
        test.nextPoll = SyncClock + 500;
        journal.Scan(now);
        test.RebindWindows(now);
        StateTests.Check(test.nextPoll == 0 && test.ActiveLimits()[1].Left == 0,
            "a different secondary reset requires server confirmation");
        var currentCap = cap with
        {
            Stamp = now,
            Used = 100
        };
        test.SetActiveQuota(currentCap, "sample-paired", new() { currentCap });
        StateTests.Check(test.ActiveLimits().Count == 2 && test.ActiveLimits().Any(l => l.Minutes == main.Minutes),
            "primary-only reply retains the unexpired weekly link");
        test.SetActiveQuota(main with
        {
            Stamp = now
        }, "sample-paired");
        StateTests.Check(test.ActiveLimits().Single(l => l.Minutes == cap.Minutes).Left == 0,
            "alternating partial replies must not drop the exhausted constraint");

        var prior = main with
        {
            Reset = now - 1,
            Stamp = now - 60
        };
        var savedCap = cap with
        {
            Stamp = prior.Stamp,
            Used = 100
        };
        var fresh = new Dashboard(prefix + "-expiry") { book = journal };
        fresh.SetActiveQuota(prior, "expiry", new() { prior, savedCap });
        int priorLinks = fresh.accounts.Links.Count, priorReads = fresh.archive.Reads.Count;
        fresh.ExpireQuota(now);
        StateTests.Check(fresh.AwaitingPrimary && fresh.accounts.Links.Count == priorLinks &&
            fresh.archive.Reads.Count == priorReads && fresh.ActiveLimits().Single().Left == 0,
            "a short cap survives a primary rollover without being recorded as a server poll");
        fresh.SetActiveQuota(main with
        {
            Stamp = now
        }, "expiry");
        StateTests.Check(fresh.ActiveLimits().Single(l => l.Minutes == cap.Minutes).Left == 0 &&
            !fresh.accounts.Links.Any(l => l.Snapshot.Minutes == cap.Minutes),
            "a weekly-only refresh cannot clear the still-valid short cap");
    }
}
