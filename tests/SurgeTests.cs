using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace UsageDesk;
internal static class SurgeTests
{
    public static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok)
                throw new InvalidDataException("Surge alerts: " + message);
        }
        const long now = 1800000000;
        var cfg = new Preferences();
        Check(!cfg.SurgeNotify && cfg.SurgeLog.Count == 0, "system notifications opt in");
        var q = new Limit(now + 86400, 10080, 92, "pro", now - 10);
        var before = q with
        {
            Stamp = now - 490,
            Used = 86
        };
        var trail = new[] { before, q };
        var rows = new List<Entry>();
        void Add(int i, long t, int n, int c) => rows.Add(new Entry("fixture" + i, t, "demo", "default", "high", n, c, 0, 1000, 500,
            q with
            {
                Stamp = t
            }, false));
        for (int i = 0; i < 8; i++)
            Add(i, now - 1300 + i * 30, 50000, 49000);
        for (int i = 8; i < 16; i++)
            Add(i, now - 500 + (i - 8) * 63, 50000, 40000);
        var hits = SurgeRules.Evaluate(cfg, 12, q, now, 0, trail, rows, 7200);
        Check(hits.Select(x => x.Kind).OrderBy(x => x).SequenceEqual(new[] { "burst", "cache", "early" }), "independent alert types");
        Check(hits.Single(x => x.Kind == "cache").Value == 80 && hits.Single(x => x.Kind == "burst").Value == 6, "weighted values");
        Check(SurgeRules.Evaluate(cfg, 12, q, now, 0, new[] { q }, rows.Take(13).ToArray(), 7200).Count == 0, "insufficient sample");
        Check(SurgeRules.Evaluate(cfg, 12, q, now, now - 60, trail, rows, 7200).Count == 0, "account switch breaks history");
        var current = q with
        {
            Stamp = now,
            Used = 51
        };
        var switched = new List<Limit> { current with { Used = 20, Stamp = now - 900 },
            current with { Used = 50, Stamp = now - 300 }, current };
        var stale = PaceMath.Slope(switched, current, now, 15).seconds;
        Check(stale == 1423 && PaceMath.Slope(switched, current, now, 15, now - 300).seconds == 14700 &&
            !SurgeRules.Evaluate(cfg, 1, current, now, now - 300, switched, Array.Empty<Entry>(), stale)
                .Any(x => x.Kind == "early"), "old 15-minute slope cannot leak across a switch");
        Check(PaceMath.Slope(switched, current, now, 15, now - 299).seconds == null, "need five minutes after switch");
        var low = new Preferences { LowLimit = 10, DailyBudget = 5 };
        var week = current with
        {
            Used = 20
        };
        var shortLimit = new Limit(now + 5000, 300, 100, "pro", now);
        Check(MonitorRules.Windows(week with
        {
            Reset = now - 1
        }, new[] { shortLimit, week with { Reset = now - 1 } }, now).Single() == shortLimit,
            "valid short window survives primary expiration");
        var active = MonitorRules.Windows(week, new[] { week, shortLimit, shortLimit with { Reset = now + 5010 },
            shortLimit with { Reset = now }, shortLimit with { Plan = "plus" } }, now);
        var day = DateTime.Today;
        var due = MonitorRules.Pending(low, active, 10, day, 1).ToList();
        Check(active.Count == 2 && active[0] == week && due.Count == 2 &&
            due.Single(x => x.Mark.Kind == "quota").Window == shortLimit, "exhausted five-hour limit plus one budget reminder");
        low.Alerts.AddRange(due.Select(x => x.Mark));
        active[0] = week with
        {
            Used = 96
        };
        Check(MonitorRules.Pending(low, active, 10, day, 1).Single().Window == active[0], "independent quota alert per window");
        var unaligned = rows.ToArray();
        unaligned[0] = unaligned[0] with
        {
            Meter = q
        };
        Check(SurgeRules.HitRates(unaligned, q, now, 0) == null, "late snapshot does not enter earlier cache interval");
        Check(SurgeRules.Evaluate(cfg, 12, q, now + 300, 0, trail, rows, 7200).Count == 0, "stale sample");
        Check(SurgeRules.Evaluate(cfg, 12, q, now, 0, new[] { before with { Plan = "prolite" } }, Array.Empty<Entry>(), 7200).Count == 0, "plan isolation");
        Check(SurgeRules.Evaluate(cfg, 12, q, now, 0, new[] { before with { Reset = before.Reset - 900 } }, Array.Empty<Entry>(), 7200).Count == 0, "reset isolation");
        Check(SurgeRules.Evaluate(cfg, 0, q, now, 0, trail, rows, 7200).Count == 0, "unidentified account");
        Check(!SurgeRules.Evaluate(cfg, 12, q, now, 0, trail, rows, 100000).Any(x => x.Kind == "early"), "after reset");
        var soon = q with
        {
            Reset = now + 240
        };
        Check(!SurgeRules.Evaluate(cfg, 12, soon, now, 0, new[] { before with { Reset = soon.Reset } }, rows, 600).Any(x => x.Kind == "early"), "reset before depletion");
        Check(SurgeRules.Evaluate(cfg, 12, q, now, 0, new[] { before with { Used = 95 } }, Array.Empty<Entry>(), 7200).Count == 0, "corrected quota");
        var corrected = new[] { before, q with { Stamp = q.Stamp - 20, Used = 96 }, q };
        Check(SurgeRules.Evaluate(cfg, 12, q, now, 0, corrected, Array.Empty<Entry>(), 600).Count == 0, "last-second correction breaks surge");
        Check(SurgeRules.Evaluate(cfg, 12, q with
        {
            Stamp = now + 1
        }, now, 0, trail, rows, 600).Count == 0, "future quota sample ignored");
        var boundary = rows.ToArray();
        boundary[8] = boundary[8] with
        {
            Time = now - 600
        };
        Check(SurgeRules.HitRates(boundary, q, now, 0) == null, "10-minute boundary belongs to the prior window");
        var small = rows.Select(x => x with { Input = 1000, Cache = x.Cache / 50 }).ToArray();
        Check(SurgeRules.HitRates(small, q, now, 0) == null, "small volume");
        var skew = rows.ToArray();
        skew[^1] = skew[^1] with
        {
            Input = 1_000_000,
            Cache = 1_000_000
        };
        Check(!SurgeRules.Evaluate(cfg, 12, q, now, 0, trail, skew, null).Any(x => x.Kind == "cache"), "input weighted not request mean");
        cfg.SurgeLog.AddRange(hits);
        var restore = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(cfg))!;
        var burst = hits.First(x => x.Kind == "burst");
        var early = hits.First(x => x.Kind == "early");
        Check(SurgeRules.Cooling(restore.SurgeLog, burst with
        {
            At = now + 1799,
            Reset = q.Reset + 12
        }), "cooldown survives restart");
        Check(!SurgeRules.Cooling(hits, burst with
        {
            At = now + 1800
        }), "cooldown end");
        Check(!SurgeRules.Cooling(hits, burst with
        {
            Account = 44
        }), "cooldown per account");
        Check(!SurgeRules.Cooling(hits, burst with
        {
            Reset = q.Reset + 600
        }), "independent cycle");
        Check(SurgeRules.Cooling(hits, early with
        {
            At = now + 7200
        }), "forecast cooldown");
        Check(!SurgeRules.IsRecent(early, now + 31 * 86400), "retention");
        cfg.SurgeQuotaPoints = cfg.SurgeCachePoints = cfg.SurgeHours = 0;
        Check(!SurgeRules.Enabled(cfg) && SurgeRules.Evaluate(cfg, 12, q, now, 0, trail, rows, 7200).Count == 0, "each rule can be disabled");
    }
}
