using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace UsageDesk;
internal static class ReportTests
{
    public static void Run(string? temp = null)
    {
        static void Check(bool value, string label) => StateTests.Check(value, "report: " + label);
        const long now = 1798300000;
        var rates = new Tariff("test", 7m, 100000, new Dictionary<string, Price>
        {
            ["alpha"] = new(new[] { 10m, 1m, 20m, 1m, 20m, 2m, 40m, 2m }, 2m)
        });
        var r = new Entry("a", now - 9, "alpha", "standard", "low", 10000, 9000, 0, 1000, 100, null, false) { Project = "Private-Test", SessionKey = "Session1" };
        var batch = new List<Entry>{
            r,
            r with{Id="b",Tier="fast",Effort="high",Project="private-test"},
            r with{Id="c",Model="other",Project="Secret",SessionKey="Session2"},
            r with{Id="d",Project="",SessionKey="Session3"}
        };
        List<Dashboard.ReportGroup> Slice(int k, bool reveal = false) => Dashboard.GroupReport(batch, rates, now, k, "sample salt", reveal);
        var totals = Totals.Sum(batch, rates, now, 0);
        for (int k = -1; k < 4; k++)
        {
            var items = Slice(k);
            Check(items.Sum(x => x.Totals.Calls) == 4 && items.Sum(x => x.Totals.All) == 44000 && items.Sum(x => x.Totals.Cash) == totals.Cash, "all grouping dimensions reconcile");
        }
        var project = Slice(-1).Single(x => x.Totals.Calls == 2);
        Check(project.Sessions == 1 && project.Totals.Cash == .117m && project.Totals.Hit == 90, "project totals and cache");
        Check(project.Unit == .117m * 1000000m / 22000, "weighted unit cost");
        Check(Slice(-1).Count == 3 && Slice(-1).All(g => g.Caption == g.PublicCaption) && Slice(-1, true).Any(g => g.Caption == "Private-Test"), "project privacy");
        Check(Slice(0).Single(g => g.Key == "other").Unit == null && Slice(2).Single(g => g.Key == "标准").Unit == null, "partial pricing has no blended unit cost");
        var fast = Slice(2).Single(g => g.Key == "Fast");
        Check(fast.Totals.Cash == .078m && fast.StandardCost == .039m && project.StandardCost == .078m, "fast premium");
        var csv = Dashboard.ReportCsv(Slice(-1, true), "test");
        Check(!csv.Contains("private", StringComparison.OrdinalIgnoreCase) && !csv.Contains("Secret") && !csv.Contains("Session1") && csv.Contains(project.PublicCaption), "anonymous project export");
        var tiers = new List<Entry> { r with { Tier = "unknown-tier" }, r with { Id = "special", Tier = "" } };
        var unknown = Dashboard.GroupReport(tiers, rates, now, 2, "sample salt", false);
        Check(unknown.Count == 2 && unknown.Single(x => x.Totals.Unpriced == 1).StandardCost == null,
            "an unsupported tier must not be blended into default speed");
        Check(Slice(2).Single(g => g.Key == "标准").StandardCost == null,
            "partially priced totals do not claim a standard cost");
        var tiny = new Entry("tiny", now, "tiny", "fast", "", 1, 0, 0, 0, 0, null, false);
        var tinyPrices = new Tariff("small", 7, 100000, new Dictionary<string, Price>
        {
            ["tiny"] = new(Enumerable.Repeat(.001m, 8).ToArray(), 1.5m)
        });
        var tinyGroup = Dashboard.GroupReport(new() { tiny }, tinyPrices, now, 0, "sample salt", false);
        var tinyCsv = Dashboard.ReportCsv(tinyGroup, "test").TrimEnd().Split('\n').Last().Split(',');
        Check(tinyCsv.Length == 15 && tinyCsv[10] == "0.0000000015" && tinyCsv[13] == "0.000000001",
            "small but nonzero estimated and standard amounts survive export");
        var missing = Dashboard.ReportCsv(Slice(0).Where(g => g.Key == "other"), "test").TrimEnd().Split('\n').Last().Split(',');
        Check(missing[10] == "" && missing[11] == "" && missing[13] == "" && missing[14] == "1",
            "unpriced requests never turn into zero-dollar rows");
        var monthly = new MonthData("2026-12", 5, 11000, 9000, 10000, 1000, 180.75m, 0, 2, now - 80000, now, 2, 110d);
        Check(Dashboard.MonthlyMultiple(monthly, 50m) == 3.615m && Dashboard.MonthlyMultiple(monthly, 0) == null &&
            Dashboard.MonthlyMultiple(monthly with
            {
                Unpriced = 1
            }, 50) == null, "monthly equivalent");
        var small = Dashboard.MonthlySummary(monthly with
        {
            Cost = .0000000015m,
            Unpriced = 1
        }, 50);
        Check(small.Contains("$0.0000000015*"), "monthly export preserves fractional prices");
        var allUnknown = Dashboard.MonthlySummary(monthly with
        {
            Cost = 0,
            Unpriced = monthly.Calls
        }, 50);
        Check(allUnknown.Contains(T("待定价", "Unpriced")) && !allUnknown.Contains("$0.00"), "unpriced monthly amounts");
        var summary = Dashboard.MonthlySummary(monthly, 50);
        Check(summary.Contains("2026-12") && summary.Contains("55.00%") && summary.Contains("180.75"), "month summary uses period mean");
        if (temp != null)
            Dashboard.VerifyReportExports(Path.Combine(temp, "report-exports"), Check);
    }
}

public partial class Dashboard
{
    internal static void VerifyReportExports(string root, Action<bool, string> check)
    {
        var now = Now;
        var window = new Limit(now + 3600, 300, 12, "pro", now - 20);
        var second = window with
        {
            Reset = window.Reset + 1800,
            Stamp = now - 10
        };
        string Record(string id, Limit q)
        {
            var timestamp = DateTimeOffset.FromUnixTimeSeconds(q.Stamp);
            return JsonSerializer.Serialize(new
            {
                timestamp,
                type = "token_usage_record",
                payload = new
                {
                    response_id = id,
                    model = "gpt-6.2-astra",
                    usage = new
                    {
                        input_tokens = 10,
                        output_tokens = 2
                    }
                }
            }) + "\n" + JsonSerializer.Serialize(new
            {
                timestamp,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    rate_limits = new
                    {
                        limit_id = "codex",
                        plan_type = q.Plan,
                        primary = new
                        {
                            window_minutes = q.Minutes,
                            used_percent = q.Used,
                            resets_at = q.Reset
                        }
                    }
                }
            }) + "\n";
        }
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName, "usage.jsonl");
        var cache = Path.Combine(root, "cache");
        using var journal = new Journal(root, cache);
        void Publish(params string[] records)
        {
            File.WriteAllText(file, string.Concat(records));
            journal.Scan(now);
            check(journal.Faults == 0, "synthetic journal");
        }
        var named = Record("named", window);
        var blank = Record("blank", window with
        {
            Plan = "",
            Stamp = now - 15
        });
        var other = Record("other", second);
        Publish(named, blank);
        var app = new Dashboard(root) { book = journal, ready = true, live = window };
        app.accountId = app.accounts.Observe("first", window);
        app.RebindWindows(now);
        app.SyncCurrent(true);
        app.Compute();
        ExportTicket Detail() => app.PrepareExport() ?? throw new InvalidDataException("Expected detail rows");
        var first = Detail();
        check(first.Rows.Length == 2 && first.Rows.Any(r => r.Meter?.Plan == "") && app.ExportStillValid(first),
            "overview exports uniquely attributed unlabeled rows");
        app.page = 6;
        app.accountFocus = app.accountId;
        app.exportList = app.AccountRows(app.accounts.Periods(app.windows, now).Where(p => p.Owner?.Id == app.accountId), 0, now);
        var account = Detail();
        check(first.Rows.SequenceEqual(account.Rows) && app.ExportStillValid(account), "account export shares overview attribution");
        app.accounts.Observe("second", second);
        Publish(named, blank, other);
        check(app.ExportStillValid(account), "ordinary detail survives an unrelated append");
        app.accountFocus = null;
        app.page = 5;
        app.dayPlan = "pro";
        app.Compute();
        app.Daily();
        var daily = Detail();
        check(daily.Rows.Length == 3 && app.ExportStillValid(daily), "daily usage includes all matching local accounts");
        Publish(named, other);
        check(!app.ExportStillValid(daily), "a withdrawal invalidates the original detail even before repaint");
        Publish(named, blank, other);

        app.page = 8;
        app.reportMode = 1;
        app.ReportsToolbar();
        app.ReportsView();
        var original = app.PrepareReportExport() ?? throw new InvalidDataException("Expected a model report");
        check(app.reportViewRows.Sum(g => g.Totals.Calls) == 3 && app.ExportStillValid(original),
            "unchanged report passes both checks");
        Publish(named);
        check(app.ReportRows().Count == 1 && app.reportRevision == original.Revision &&
            app.PrepareReportExport() == null && !app.ExportStillValid(original),
            "a newer cache cannot re-stamp the visible report before click or during save");
        app.ReportsView();
        var refreshed = app.PrepareReportExport() ?? throw new InvalidDataException("Expected a refreshed report");
        check(app.reportViewRows.Sum(g => g.Totals.Calls) == 1 && app.ExportStillValid(refreshed),
            "redrawn report uses the new source revision");
        app.reportDimension = 1;
        check(!app.ExportStillValid(refreshed), "grouping changed during save");
        app.reportDimension = 0;
        app.connectionEpoch++;
        check(app.PrepareReportExport() == null, "connection changed before click");
        app.reportMode = 2;
        app.ReportsView();
        var month = app.PrepareReportExport() ?? throw new InvalidDataException("Expected a monthly report");
        var key = app.displayedReportMonth!.Month;
        check(app.ExportStillValid(month), "unchanged monthly report");
        app.selectedReportMonth = "2000-01";
        check(!app.ExportStillValid(month), "monthly selection changed during save");
        app.selectedReportMonth = null;
        app.prefs.MonthlySpend[key] = 25;
        check(!app.ExportStillValid(month), "monthly fee changed during save");
        app.prefs.MonthlySpend.Clear();
        Publish(named, blank);
        check(app.PrepareReportExport() == null && !app.ExportStillValid(month), "new scan invalidates a displayed month");

        app.page = 6;
        app.accountFocus = app.accountId;
        app.exportList = journal.Collect(window, now);
        var unique = Detail();
        check(app.ExportStillValid(unique), "unique owner before conflicting plan appears");
        app.accounts.Observe("third", window with
        {
            Plan = "plus"
        });
        check(!app.ExportStillValid(unique), "unlabeled request cannot choose between two account plans");

        var right = window with
        {
            Reset = window.Reset + 40,
            Stamp = now - 12
        };
        var middle = window with
        {
            Reset = window.Reset + 20,
            Stamp = now - 3
        };
        var b = Record("B", right);
        var x = Record("X", middle);
        var ledgerFile = Path.Combine(root, "ledger.json");
        app.accounts = AccountLedger.Load(ledgerFile);
        var ownerA = app.accountId = app.accounts.Observe("A", window);
        var ownerB = app.accounts.Observe("B", right);
        void CheckBridge(Journal book)
        {
            app.book = book;
            app.RebindWindows(now);
            var disputed = book.Capture(now).Rows.Single(r => r.Id == Json.Hash("X"));
            var periods = app.accounts.Periods(book.Windows(now), now);
            foreach (int owner in new[] { ownerA, ownerB })
            {
                app.accountFocus = owner;
                var rows = app.AccountRows(periods.Where(p => p.Owner?.Id == owner), 0, now);
                check(!rows.Contains(disputed), "neither account displays the ambiguous request");
                app.exportList = new() { disputed };
                check(!app.ExportStillValid(Detail()), "neither account can export a stale ambiguous request");
            }
        }
        foreach (var extra in new[] { window, right, middle })
        {
            var entries = new[] { named, b, x, Record("extra", extra) };
            Publish(entries);
            CheckBridge(journal);
            Publish(entries.Reverse().ToArray());
            CheckBridge(journal);
        }
        using (var reopened = new Journal(root, cache))
        {
            reopened.Scan(now);
            app.accounts = AccountLedger.Load(ledgerFile);
            CheckBridge(reopened);
        }
        app.book = journal;
        app.accountFocus = ownerA;
        Publish(named, b);
        app.exportList = journal.Collect(window, now);
        check(app.exportList.Count == 1 && app.ExportStillValid(Detail()), "removing the ambiguous reading restores export");

        var trail = Path.Combine(root, "trail.json");
        var generation = app.accounts.Generation;
        var archive = MeterArchive.Open(trail, generation);
        check(!archive.Loaded && !archive.Failed, "absent quota history has no evidence of coverage");
        archive.Observe(ownerA, window);
        check(archive.Loaded && MeterArchive.Open(trail, generation).Loaded, "saved and reopened quota history");
        using (File.Open(trail, FileMode.Open, FileAccess.Read, FileShare.None))
            check(MeterArchive.Open(trail, generation) is { Failed: true, Loaded: false }, "locked history cannot authorize withdrawals");
    }
}
