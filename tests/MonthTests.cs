using System;
using System.Collections.Generic;
using System.Linq;

namespace UsageDesk;

internal static class MonthTests
{
    internal static void Run()
    {
        static void Check(bool ok, string key)
        {
            if (!ok)
                throw new InvalidOperationException("MonthStore: " + key);
        }
        static long At(int year, int month, int day, int hour) => new DateTimeOffset(
            new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        var rates = new Tariff("synthetic", 7, 10000, new Dictionary<string, Price>
        {
            ["test"] = new(new decimal[] { 1, 1, 1, 1, 1, 1, 1, 1 })
        });
        var first = At(2026, 12, 31, 8);
        var second = At(2027, 1, 1, 11);
        var reset = At(2027, 1, 4, 11);
        Entry Sample(string id, long time, double used, string plan = "pro", long delta = 0, string model = "test") =>
            new(id, time, model, "standard", "", 100, 91, 0, 5, 2, new Limit(reset + delta, 10080, used, plan, time, 1), false);
        var a = Sample("a", first, 12);
        var b = Sample("b", first + 600, 20, "pro", 10);
        var c = Sample("c", second, 23);
        var d = Sample("d", second + 60, 32, "", 4);
        var e = Sample("e", second + 120, 9, "pro", 1800, "missing");
        var f = Sample("f", second + 86400, 49, "pro", 9);
        var all = new List<Entry> { f, b, d, c, e, a };
        var store = new MonthStore(null);
        store.Update(all, rates, second + 86500);
        var dec = store.Months.Last();
        var jan = store.Months.First();
        Check(store.Months.Count == 2 && dec.Month == "2026-12" && jan.Month == "2027-01", "month boundary");
        Check(dec.Days == 1 && dec.Calls == 2 && dec.First == first && dec.Last == first + 600 &&
            dec.Periods == 1 && dec.Used == 20, "latest snapshot per month");
        Check(jan.Days == 2 && jan.Periods == 2 && jan.Used == 58, "periods with drift and unlabeled observations");
        Check(jan.Tokens == 420 && jan.Cached == 364 && jan.Inputs == 400 && jan.Outputs == 20 &&
            jan.Unpriced == 1 && jan.Cost == 0.000315m, "mixed pricing and token totals");
        var decemberReadings = store.Readings(dec.Month);
        var januaryReadings = store.Readings(jan.Month);
        Check(decemberReadings.Count == 1 && decemberReadings.Single().Stamp == b.Time &&
            decemberReadings.Single().Used == 20 && decemberReadings.Single().Cards == null,
            "December keeps its closing reading when the same cycle continues in January");
        Check(januaryReadings.Count == 2 && januaryReadings.Sum(q => q.Used) == jan.Used &&
            januaryReadings.All(q => q.Cards == null), "table and summary use the same denominators");
        var ledger = AccountLedger.Load(null);
        var account = ledger.Observe("one", f.Meter!);
        Check(Dashboard.MonthlyOwner(decemberReadings.Single(), ledger) == account &&
            Dashboard.MonthlyOwner(e.Meter!, ledger) == 0, "current links resolve earlier readings only for their own period");
        ledger.Observe("two", f.Meter!);
        Check(Dashboard.MonthlyOwner(decemberReadings.Single(), ledger) == -1, "ambiguous cycle reported once, without an owner");
        long midnight = At(2027, 1, 1, 0);
        var edge = new MonthStore(null);
        var near = Sample("near", midnight - 1, 28);
        edge.Update(new() { near with { Meter = near.Meter! with { Stamp = midnight + 1 } },
            Sample("on", midnight, 29), Sample("future", midnight + 1000, 32) }, rates, midnight + 2);
        Check(edge.Months.Count == 2 && edge.Months.First().Month == "2027-01" &&
            edge.Months.First().Calls == 1 && edge.Months.Last().Periods == 0 &&
            edge.Months.Last().Calls == 1, "local midnight, delayed quota and future request");
        store.Update(all, rates, second + 86501);
        Check(store.Months.First() == jan && store.Months.Last() == dec, "idempotent refresh");
        store.Update(new() { b, c, e, f }, rates, first + Journal.HistorySeconds + 120);
        Check(store.Months.First() == jan && store.Months.Last() == dec, "rolling cutoff and partial reload");
        store.Update(new(), rates, At(2028, 12, 1, 1));
        Check(store.Months.Count == 1 && store.Months[0] == jan, "24 months including the current month");
        store.Update(new(), rates, At(2029, 1, 1, 1));
        Check(store.Months.Count == 0 && store.Readings(jan.Month).Count == 0, "retention expiry");
    }
}
