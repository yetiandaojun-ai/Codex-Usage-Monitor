using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;

namespace UsageDesk;

// The verification entry point is STA. All records are synthetic.
internal static class ChartTests
{
    public static void Run()
    {
        static void Check(bool result, string reason) => StateTests.Check(result, "chart: " + reason);
        const long at = 1800000001;
        var price = new Price(new decimal[] { 1, .5m, 3, 1, 1, .5m, 3, 1 });
        var rates = new Tariff("test", 7, 1000, new Dictionary<string, Price> { ["known"] = price });
        Entry Record(long t, string model) => new("r" + t + model, t, model, "standard", "", 100, 40, 0, 10, 3, null, false);
        var sample = new[] {
            Record(at - 1, "known"), Record(at, "known"), Record(at + 59, "missing"),
            Record(at + 59, "known"), Record(at + 3599, "missing"), Record(at + 3600, "known")
        };
        var chart = new UsageChart();
        chart.SetData(sample, rates, at, at + 3600, 1, false);
        var bins = chart.IntervalsShown;
        Check(bins.Count == 61 && bins[0].From == at && bins[^1].Until == at + 3600, "clip both ends");
        Check(bins[0].Until == bins[1].From && bins[1].Count == 2 && bins[1].Unknown == 1 && !bins[1].Unpriced, "boundary and mixed costs");
        Check(bins[^1].Unpriced && bins.Sum(b => b.Count) == 4, "unknown price retained");
        Check(bins.Sum(b => b.Input) == 400 && bins.Sum(b => b.Output) == 40 && bins.Sum(b => b.Net) == 280, "input cache reasoning");
        Check(bins.Sum(b => b.Usd) == .00022m, "price sum");
        Check(chart.IndexAtTime(-1) == -1 && chart.IndexAtTime(0) == 0 && chart.IndexAtTime(59) == 1 &&
            chart.IndexAtTime(3599.999) == bins.Count - 1 && chart.IndexAtTime(3600) == -1, "half-open hit targets");
        (long start, long end)? picked = null;
        chart.RangePicked += (start, end) => picked = (start, end);
        chart.Pick(2);
        Check(!picked.HasValue, "empty bucket not selectable");
        chart.Pick(1);
        Check(picked == (bins[1].From, bins[1].Until), "correct selected interval");
        chart.Pick(bins.Count - 1);
        Check(picked == (at + 3599, at + 3600), "subpixel interval selection");
        foreach (int w in new[] { 318, 1240, 344, 720 })
        {
            chart.Measure(new Size(w, 195));
            chart.Arrange(new Rect(0, 0, w, 195));
            Check(ReferenceEquals(chart.IntervalsShown, bins), "resize must not re-bin");
        }
        chart.SetData(new[] { Record(at, "missing") }, rates, at, at + 1, 1, false);
        Check(AutomationProperties.GetName(chart).Contains(T("未定价", "No prices")), "unpriced is not a zero charge");
        chart.SetData(new[] { Record(at, "known") with { Cache = 100, Output = 0, Reason = 0 } }, rates, at, at + 1, 3, false);
        Check(chart.IntervalsShown[0].Net == 0 && chart.IndexAtTime(0) == 0, "zero net still selectable");
        chart.SetData(Array.Empty<Entry>(), rates, at, at, 0, true);
        Check(chart.IndexAtTime(0) == -1 && !chart.HasDetail, "empty range resets chart state");

        var day = new DateTimeOffset(new DateTime(2027, 1, 1, 12, 0, 0)).ToUnixTimeSeconds();
        string fmt = BalanceChart.AxisFormat(day, day + 86400, 10800);
        Check(ChartTime.Label(day, fmt) != ChartTime.Label(day + 86400, fmt), "24-hour labels include date");
        Check(ChartTime.Ticks(day, day + 3 * 86400, 86400).Select(t => t.Local().Date).Distinct().Count() == 3, "local day marks");
        Check(Dashboard.OverviewOrder(2) == 3 && Dashboard.OverviewOrder(3) == 4, "requests and net sort order");
        var unknown = new Totals { Calls = 1, Unpriced = 1 };
        var mixed = new Totals { Calls = 2, Unpriced = 1, Cash = 2 };
        Check(Dashboard.MetricShare(1, unknown, mixed) == null && Dashboard.MetricShare(1, mixed, mixed) == 1,
            "missing cost has no share");
        Check(Dashboard.MetricShare(3, new Totals(), new Totals()) == null, "zero denominator");
    }
}
