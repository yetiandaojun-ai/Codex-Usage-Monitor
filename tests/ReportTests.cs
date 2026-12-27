using System;
using System.Collections.Generic;
using System.Linq;

namespace UsageDesk;
internal static class ReportTests
{
    public static void Run()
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
    }
}
