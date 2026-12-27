using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace UsageDesk;

// In-memory fixtures only. Never open or save the user's preferences.
internal static class JobTests
{
    public static void Run()
    {
        static void Check(bool ok, string message)
        {
            if (!ok)
                throw new InvalidDataException("Job history: " + message);
        }
        const long start = 1800000000, reset = start + 3600;
        const string oldJson = """{"Dark":true,"Spot":{"Start":1800000000,"End":0,"Plan":"pro","Reset":1800003600,"Minutes":10080}}""";
        var prefs = JsonSerializer.Deserialize<Preferences>(oldJson)!;
        var old = prefs.Spot ?? throw new InvalidDataException("Legacy measurement was lost");
        Check(prefs.Dark && prefs.Jobs.Count == 0 && old.Running && old.Account == 0 && string.IsNullOrEmpty(old.Id),
              "old Spot survives missing history and identity fields");
        var q = new Limit(reset, 10080, 70, "pro", start);
        Check(old.OwnedBy(7, q, false) && !old.OwnedBy(7, q, true), "legacy account and ambiguous period");
        var running = old with
        {
            Account = 7,
            Id = "00000000000000000000000000000001",
            Label = "任务 A"
        };
        Check(running.OwnedBy(7, q with
        {
            Reset = reset + 12
        }, false) && !running.OwnedBy(8, q, false)
            && !running.OwnedBy(7, q, true) && !running.OwnedBy(7, null, false), "account and quota isolation");
        Check(!running.OwnedBy(7, q with
        {
            Plan = "prolite"
        }, false)
            && !running.OwnedBy(7, q with
            {
                Minutes = 300
            }, false)
            && !running.OwnedBy(7, q with
            {
                Reset = reset + 3600
            }, false), "plan, duration and reset isolation");

        Check(running.Finish(start - 5).End == start && running.Finish(reset + 600).End == reset,
              "end is clipped to the start and quota boundary");
        Check(running.Includes(start, start) && !running.Includes(start + 1, start)
            && !running.Includes(reset, reset + 5), "running interval excludes future and next period");
        var frozen = running.Finish(start + 59);
        Check(frozen.End == start + 60 && !frozen.Running && frozen.Elapsed(reset) == "00:01:00"
            && !frozen.Includes(start - 1, reset) && frozen.Includes(start, reset)
            && frozen.Includes(start + 59, reset) && !frozen.Includes(start + 60, reset),
              "frozen interval is half-open and remains fixed");

        var values = new JobNumbers(5000, 4_500_000_000L, 4_400_000_000L, 500_000, 0, 130.000042m);
        Check(values.All == 4_500_500_000L && values.Net == 100_500_000L, "64-bit token totals");
        var a = new JobResult(frozen, values, "已停止");
        Check(!prefs.ArchiveJob(a with
        {
            Meter = running
        }) && !prefs.ArchiveJob(a with
        {
            Meter = frozen with
            {
                Id = ""
            }
        })
            && prefs.Jobs.Count == 0, "do not archive running or unidentified records");
        Check(prefs.ArchiveJob(a) && !prefs.ArchiveJob(a) && prefs.Jobs.Count == 1, "idempotent archive");
        var b = a with
        {
            Meter = frozen with
            {
                Id = "00000000000000000000000000000002",
                Label = "任务 B"
            },
            Incomplete = true
        };
        Check(prefs.ArchiveJob(b) && prefs.Jobs.Count == 2, "separate tasks even in the same second");
        var late = a with
        {
            Values = values with
            {
                Calls = 5001,
                Input = values.Input + 135,
                Cash = values.Cash + .000003m
            }
        };
        Check(prefs.ArchiveJob(late) && !prefs.ArchiveJob(late) && prefs.Jobs.Count == 2
            && prefs.Jobs.Single(x => x.Meter.Id == a.Meter.Id).Values == late.Values,
              "late requests update just one snapshot");
        Check(!prefs.ArchiveJob(late with
        {
            Meter = frozen with
            {
                Account = 8
            }
        }) &&
              !prefs.ArchiveJob(late with
              {
                  Meter = frozen with
                  {
                      End = frozen.End + 60
                  }
              }),
            "ID reuse cannot overwrite another account or alter a frozen interval");
        prefs.Spot = running with
        {
            Id = "00000000000000000000000000000003",
            Label = "新任务"
        };
        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
        Check(restored.Spot == prefs.Spot && restored.Jobs.Count == 2
            && restored.Jobs.Contains(late) && restored.Jobs.Contains(b),
              "names, account, costs and partial history survive a new task and JSON roundtrip");

        // A resumed thread can carry requests from different folders and models.
        var alpha = new Entry("1", start, "alpha", "standard", "low", 100, 50, 0, 10, 4, null, false)
        {
            Project = "North",
            SessionKey = "ABC123"
        };
        var beta = alpha with
        {
            Id = "2",
            Project = "South",
            Model = "beta",
            Agent = true,
            Tier = "fast"
        };
        var unknown = beta with
        {
            Id = "3",
            Project = "North",
            Model = "unknown"
        };
        var rows = new List<Entry> { alpha, beta, unknown };
        List<Entry> Search(string term, int role = 0, bool reveal = true) =>
            Dashboard.FilterRequests(rows, "Test title", "ABC123", reveal, role, term);
        Check(Search("South").SequenceEqual(new[] { beta }) && Search("North", 2).Single() == unknown &&
            Search("North", reveal: false).Count == 0, "project search is restricted per request and respects privacy");
        Check(Search("model: ").Count == 0 && Search("model: beta").Single() == beta &&
            Search("model: beta", 1).Count == 0 && Search("missing").Count == 0 &&
            Search("S-ABC123", 2).Count == 2, "an empty or unmatched filter cannot widen exports");
        var prices = new Tariff("sample", 7m, 200, new Dictionary<string, Price>
        {
            ["beta"] = new(new[] { 10m, 1m, 20m, 1m, 20m, 2m, 40m, 2m }, 2m)
        });
        var promo = Dashboard.SpeedPremium(rows, prices);
        Check(promo.Amount == .00075m && promo.Missing == 1 &&
            Dashboard.SpeedPremium(new[] { unknown }, prices) == (0m, 1), "missing price is not a zero premium");
        var priced = Totals.Sum(new List<Entry> { beta }, prices, start, 0);
        var all = Totals.Sum(rows, prices, start, 0);
        Check(Dashboard.PriceShare(priced, all) == "100.0%*" &&
            Dashboard.PriceShare(new Totals { Calls = 1, Unpriced = 1 }, all) == "—", "cost share uses known prices only");
        Check(Dashboard.CsvAmount(.00000012345678m) == "0.00000012345678", "CSV preserves fractional charges");
    }
}
