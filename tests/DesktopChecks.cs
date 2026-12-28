using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Linq;
using System.IO;
using System.Text.Json;
namespace UsageDesk;

internal static class StateTests
{
    public static void Check(bool ok, string key)
    {
        if (!ok)
            throw new InvalidDataException("Regression: " + key);
    }
    public static void Run()
    {
        const long now = 1800012345;
        var q = new Limit(now + 86400, 10080, 93, "pro", now - 100);
        var different = q with
        {
            Plan = "prolite",
            Stamp = now - 10,
            Used = 6
        };
        var same = q with
        {
            Stamp = now - 10,
            Used = 94,
            Reset = q.Reset + 1
        };
        Check(MonitorRules.Resolve(null, same, now) == null, "no login inferred from latest log");
        Check(MonitorRules.Resolve(q, different, now) == q, "plan isolation");
        var unlabeledLive = q with
        {
            Plan = ""
        };
        Check(MonitorRules.Resolve(unlabeledLive, same, now) == unlabeledLive,
            "an account without a reported plan cannot borrow a named quota");
        Check(MonitorRules.Resolve(q, same, now)?.Used == 94, "use fresh quota");
        Check(MonitorRules.Resolve(q, same, q.Reset) == null, "expired quota");
        var day = new DateTime(2026, 12, 27);
        var prefs = new Preferences { LowLimit = 10, DailyBudget = 42m };
        var alerts = MonitorRules.Due(prefs, q, 43, day).ToList();
        Check(alerts.Count == 2, "alert eligibility");
        prefs.Alerts.AddRange(alerts);
        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
        int Count(Limit p, DateTime d) => MonitorRules.Due(restored, p, 45, d).Count(k => !MonitorRules.Seen(restored, k));
        var acc1 = MonitorRules.Due(prefs, q, 43, day, 1).First();
        Check(!acc1.Same(acc1 with
        {
            Account = 2
        }), "alerts stay with an account");
        Check(Count(same, day) == 0, "repeated low balance");
        Check(Count(different with
        {
            Used = 96
        }, day) == 2, "independent accounts");
        Check(Count(same, day.AddDays(1)) == 1, "date rollover");
        Check(Count(q with
        {
            Reset = q.Reset + 3600
        }, day) == 2, "early reset");
        var m = new Measurement(now, 0, q.Plan, q.Reset, q.Minutes);
        Check(m.Matches(same) && !m.Matches(different) && m.Until(now + 20) == now + 21, "measurement isolation");
        Check((m with
        {
            End = now + 60
        }).Until(now + 90) == now + 60, "frozen measurement");
        Check(Dashboard.TrayCaption(string.Concat(Enumerable.Repeat("👩‍💻", 36))).Length <= 127, "tray text length");
        Check(WindowLayout.Minimum(new Rect(0, 0, 780, 520)) == new Size(780, 520), "small display minimum");
        Check(WindowLayout.Scale(768, 480, 140) <= 480d / 565 && WindowLayout.Scale(1438, 1000, 140) == 1.4, "window zoom fit and restore");
        var a = new Rect(0, 0, 1440, 830);
        var b = new Rect(-1920, 0, 1920, 1080);
        Check(a.Contains(MonitorRules.Fit(new Rect(1340, 70, 1180, 850), a)), "right edge");
        Check(b.Contains(MonitorRules.Fit(new Rect(-1980, 975, 376, 157), b)), "second screen");
        Check(a.Contains(MonitorRules.Fit(new Rect(0, 0, 2400, 1100), a)), "DPI resize");
    }
}
public partial class Dashboard
{
    async Task CheckUi(string path)
    {
        void Check(bool cond, string note) => StateTests.Check(cond, note);
        var savedLive = live;
        var before = usage.ToList();
        var q = Active()!;
        var now = Now;
        var sample = before.Last();
        var fake = sample with
        {
            Id = "Synthetic",
            Time = now,
            Model = "test-only",
            SessionKey = "TESTXX"
        };
        var mixed = Groups(new[] { fake, fake with { Id = "other", Model = "not-matching" } });
        query = "test-only";
        var test = Matches(mixed);
        Check(test.Count == 1 && test[0].Items.Count == 1 && test[0].Items.Single().Id == "Synthetic", "match only model requests");
        query = "";
        Check(MetricValue(stats) == stats.All, "initial total");
        metric = 3;
        Check(MetricValue(stats) == stats.Net, "non-cached indicator");
        metric = 0;
        Go(1);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var input = sessionSearch!;
        input.Text = Alias(sample.SessionKey);
        input.CaretIndex = 2;
        var filtered = exportList.Count;
        currentRows = before.Append(sample with
        {
            Id = "Synthetic",
            Time = now
        }).OrderBy(r => r.Time).ToList();
        currentSum = Totals.Sum(currentRows, tariff, Now, 0);
        Render();
        Check(sessionSearch == input && input.CaretIndex == 2 && input.Text == query, "live search caret and text");
        Check(exportList.Count == filtered + 1, "live search totals");
        OpenSession(sample.SessionKey);
        var captured = EncodeCard();
        Check(captured.Length > 5000, "png captures visible data");
        currentRows = before.Where(r => r.SessionKey != sample.SessionKey).ToList();
        Render();
        Check(inspect == sample.SessionKey && exportList.Count == 0 && stats.Calls == 0, "expired row cannot expand export scope");
        currentRows = before;
        currentSum = Totals.Sum(before, tariff, Now, 0);
        ResetSearch();
        Go(0);
        prefs.Spot = null;
        OpenMeasurement();
        Check(period == Measuring && exportList.Count == 0, "new counter starts empty");
        prefs.Spot = new Measurement(sample.Time, 0, q.Plan, q.Reset, q.Minutes, accountId);
        Render(true);
        StopMeasurement();
        var end = prefs.Spot!.End;
        Check(end > sample.Time && range.SequenceEqual(before.Where(e => e.Time >= sample.Time)), "stop counter");
        currentRows = before.Append(sample with
        {
            Time = end + 1
        }).ToList();
        Render();
        Check(range.All(r => r.Time < end), "frozen view excludes subsequent requests");
        currentRows = before;
        SelectPeriod(0);
        prefs.Spot = null;
        Go(5);
        daySelected = sample.Time.Local().Date;
        Render(true);
        var day = daySelected.Value;
        priorPeriod = period;
        priorWindow = picked;
        Zoom(Unix(day), Unix(day.AddDays(1)));
        Check(range.Count > 0 && range.All(r => r.Time.Local().Date == day), "daily drilldown");
        BackFromGroup();
        Check(page == 5 && daySelected == day, "daily back");
        daySelected = null;
        Go(0);
        live = null;
        offline = true;
        SyncCurrent(true);
        Render();
        Check(viewing == null && usage.Count == 0 && exportList.Count == 0, "offline cold start never shows inferred account");
        live = savedLive;
        offline = false;
        SyncCurrent(true);
        Render(true);
        Check(usage.Count == before.Count, "restore original view");
        Go(4);
        exchangeBox!.Text = "8.51";
        UpdateSettingsStatus();
        Check(exchangeBox.Text == "8.51", "update preserves unsaved changes");
        exchangeBox.Text = lastRateInput;
        noticeUntil = 0;
        Go(0);
        File.WriteAllText(path + ".ux.txt", "PASS local scope / offline isolation / rates / live search / PNG / measurement / day back");
    }
}
