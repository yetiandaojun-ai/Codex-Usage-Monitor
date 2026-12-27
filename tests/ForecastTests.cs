using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace UsageDesk;
internal static class ForecastTests
{
    public static void Run(string temp)
    {
        void Check(bool ok, string name)
        {
            if (!ok)
                throw new InvalidDataException("Forecast: " + name);
        }
        const long now = 1800000000L;
        var q = new Limit(now + 120000, 10080, 35, "pro", now, 2);
        var t0 = q with
        {
            Stamp = now - 900,
            Used = 30
        };
        var trail = PaceMath.Curve(new[] { t0, t0, q with { Stamp = now - 300, Used = 34 } }, q);
        var r = PaceMath.Slope(trail, q, now, 15);
        Check(r.rate == 20 && r.seconds == 11700, "15 minute slope");
        Check(PaceMath.Slope(trail, q, now + 601, 60).seconds == null, "no stale extrapolation");
        var flat = q with
        {
            Used = 30
        };
        Check(PaceMath.Slope(new() { t0, flat }, flat, now, 15).rate == 0, "no drain");
        Check(PaceMath.Slope(trail, flat, now, 15).rate == null, "correction is not a flat reading");
        Check(PaceMath.Slope(trail, q, now + 30, 60).seconds == 11670, "ETA anchored to observed timestamp");
        Check(PaceMath.Slope(trail, q with
        {
            Stamp = now + 1
        }, now, 60).seconds == null, "future reading");
        var correction = new List<Limit>{ t0, q with { Stamp = now - 660, Used = 60 },
            q with { Stamp = now - 180, Used = 31 }, q };
        Check(PaceMath.Slope(correction, q, now, 15).seconds == null, "short segment after large correction");
        Check(PaceMath.Curve(new[] { t0, t0 with { Plan = "prolite", Stamp = now - 450 } }, q).Count == 2, "curve excludes other plans");
        var older = q with
        {
            Stamp = now - 300,
            Used = 99
        };
        var expiredEta = q with
        {
            Used = 99,
            Stamp = now - 30
        };
        Check(PaceMath.Slope(new() { t0, older }, expiredEta, now, 15).seconds == null, "old ETA cannot be pushed into the future");
        Check(PaceMath.Slope(trail, q with
        {
            Used = 100
        }, now, 15).seconds == 0, "fully used");
        Check(PaceMath.Slope(trail, q with
        {
            Plan = "prolite"
        }, now, 15).seconds == null, "no different plan");
        Check(PaceMath.Slope(new() { q }, q, now, 15).seconds == null, "single reading");
        var a = new YieldSample(5, 1000000, 10, 30, 0, 93, 0, 42, "test", now - 900, now);
        Check(PaceMath.Remaining(q, a, now) == 13000000 && a.UsdUnit == 2, "unit projection");
        Check(PaceMath.Remaining(q, a with
        {
            Delta = 1
        }, now) == null && PaceMath.Remaining(q, a with
        {
            Calls = 7
        }, now) == null, "sparse sample");
        Check(PaceMath.Remaining(q, a, q.Reset) == null && (a with
        {
            Unpriced = 1
        }).UsdUnit == null, "expired or missing price");
        var fresh = new Limit(now + 300 - 30, 5, 3, "pro", now);
        var prices = new Tariff("synthetic", 7m, 272000, new Dictionary<string, Price>
        {
            ["sample"] = new Price(new decimal[] { 1, 0, 1, 0, 1, 0, 1, 0 })
        });
        Entry Row(long time, string model = "sample") => new($"id-{time}", time, model, "standard", "low", 100_000,
            0, 0, 0, 0, fresh with
            {
                Stamp = time
            }, false);
        var rows = new[] { Row(now - 30), Row(now + 1), Row(now - 31), Row(now), Row(now - 2, "unknown") };
        var (totals, elapsed) = PaceMath.Activity(rows, prices, fresh, now, 15);
        Check(totals.Calls == 3 && totals.All == 300_000 && totals.Cash == .2m && totals.Unpriced == 1 && elapsed == 31,
            "rates clip to current cycle, skip future rows and retain unpriced volume");
        var rate = new Pace(0, 12m, null, null, null, "") { Measured = totals };
        Check(Dashboard.PaceCost(rate).EndsWith("*"), "partial rate marked");
        var none = rate with
        {
            Measured = new Totals { Calls = 3, Unpriced = 3 }
        };
        Check(Dashboard.PaceCost(none) == "—", "unpriced hourly rate is not free");
        var correctedRows = Enumerable.Range(0, 21).Select(i => Row(now - 600 + i * 30) with
        {
            Meter = q with
            {
                Stamp = now - 600 + i * 30
            }
        }).ToList();
        var part = Dashboard.Sample(correctedRows, correction, q, prices, 100);
        Check(part.Since == now - 180 && part.Calls == 6 && part.Delta == 4 && !part.Reliable,
            "efficiency counts requests strictly after the newer baseline");
        var file = Path.Combine(temp, "meter-history.json");
        var history = MeterArchive.Open(file);
        history.Observe(0, q);
        history.Observe(1, t0);
        history.Observe(1, t0);
        history.Observe(2, q with
        {
            Cards = 6
        });
        history.Observe(1, q);
        history.Observe(1, q with
        {
            Stamp = now + 10,
            Reset = now + 604810,
            Used = 0,
            Cards = 1
        });
        history.Observe(1, q with
        {
            Stamp = now + 20,
            Reset = now + 604810,
            Used = 1,
            Cards = null
        });
        var stored = MeterArchive.Open(file);
        var timeline = stored.Timeline(1, now + 40);
        Check(!stored.Failed && timeline.Count == 1 && timeline[0] is { Early: true, Before: 2, After: 1 }, "detect two independent changes");
        Check(!stored.Timeline(2, now + 40).Any(), "owner isolation");
        Check(!stored.Timeline(1, now + Journal.HistorySeconds + 100).Any(), "history retention");
        stored.Observe(1, q with
        {
            Stamp = now + 604810,
            Reset = now + 1209610,
            Cards = 1
        });
        Check(stored.Timeline(1, now + 604810).First() is { Early: false, NewCycle: true }, "normal rollover");
        var variant = MeterArchive.Open(null);
        variant.Observe(1, t0);
        variant.Observe(1, q with
        {
            Reset = q.Reset + 120
        });
        variant.Observe(1, q with
        {
            Plan = "prolite",
            Stamp = now + 10,
            Cards = 0
        });
        variant.Observe(1, q with
        {
            Plan = "prolite",
            Stamp = now + 20,
            Cards = 3
        });
        var events = variant.Timeline(1, now + 10);
        Check(events.Count == 1 && events[0] is { Early: false, NewCycle: true },
            "a shifted reset is not an early grant, cross-plan balances and future events are excluded");
        Check(variant.Timeline(1, now + 30).Count == 2, "later card addition");
        variant.Observe(1, q with
        {
            Plan = "prolite",
            Stamp = now + 20,
            Cards = 0
        });
        Check(variant.Timeline(1, now + 30).Count == 1, "only the final reading for the same second counts");
        var d = new AlertMark("cost", "pro", q.Reset, 10080, "20261227", 20, 1);
        Check(d.Same(d with
        {
            Reset = q.Reset + 999
        }) && !d.Same(d with
        {
            Account = 2
        }), "one budget alert per account day");
    }
}
