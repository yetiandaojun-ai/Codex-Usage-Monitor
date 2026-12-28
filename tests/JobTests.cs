using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Controls;

namespace UsageDesk;

// Synthetic clocks, owners and logs. Never open or save the user's preferences.
internal static class JobTests
{
    public static void Run(string? temp = null)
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
        Check(!old.OwnedBy(7, q, false) && !old.OwnedBy(0, q, false) && !old.OwnedBy(7, q, true),
            "a legacy timer cannot inherit a new owner from its reset");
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
        if (temp != null)
            Dashboard.VerifyJobHistory(Path.Combine(temp, "jobs"), Check);
    }
}

public partial class Dashboard
{
    internal static void VerifyJobHistory(string root, Action<bool, string> check)
    {
        var now = Now;
        var window = new Limit(now + 3600, 10080, 30, "pro", now - 90000);
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName, "pending.jsonl");
        var cache = Path.Combine(root, "cache");
        long[] delays = { 599, 601, 86400 };
        void Write(bool marked, bool withdraw = false, int[]? offsets = null)
        {
            var lines = new List<string>();
            var events = offsets == null ? delays.Reverse().Select(d => (d, 0)) :
                offsets.Select((offset, i) => (800L - 30 * i, offset));
            foreach (var (delay, offset) in events)
            {
                if (withdraw && delay == 601)
                    continue;
                var timestamp = DateTimeOffset.FromUnixTimeSeconds(now - delay - 1);
                lines.Add(JsonSerializer.Serialize(new
                {
                    timestamp,
                    type = "token_usage_record",
                    payload = new
                    {
                        model = "gpt-6.3-astra",
                        response_id = $"response-{delay}",
                        usage = new
                        {
                            input_tokens = 100000 + offset,
                            output_tokens = 10,
                            total_tokens = 100010 + offset
                        }
                    }
                }));
                if (marked)
                    lines.Add(JsonSerializer.Serialize(new
                    {
                        timestamp,
                        type = "event_msg",
                        payload = new
                        {
                            type = "token_count",
                            rate_limits = new
                            {
                                limit_id = "codex",
                                plan_type = "pro",
                                primary = new
                                {
                                    window_minutes = 10080,
                                    resets_at = window.Reset + offset,
                                    used_percent = 30
                                }
                            }
                        }
                    }));
            }
            File.WriteAllLines(file, lines);
        }
        Dashboard Create(Journal journal, int offset = 0)
        {
            var app = new Dashboard(root) { book = journal, ready = true, live = window with { Reset = window.Reset + offset } };
            app.accountId = app.accounts.Observe("owner", app.live);
            app.RebindWindows(now);
            return app;
        }
        Write(false);
        string json;
        using (var initial = new Journal(root, cache))
        {
            initial.Scan(now);
            var app = Create(initial);
            foreach (var delay in delays)
            {
                var meter = new Measurement(now - delay - 2, 0, window.Plan, window.Reset, window.Minutes, app.accountId, $"job-{delay}");
                app.EndJob(meter, now - delay - 1, "已停止");
            }
            app.SyncJobs();
            check(initial.CountUnknown(now - 90000, now) == 3 && app.prefs.Jobs.Count == 3 &&
                app.prefs.Jobs.All(j => j.Incomplete && app.JobBlocked(j)), "pending markers cannot complete tasks");
            json = JsonSerializer.Serialize(app.prefs.Jobs);
        }
        Write(true);
        using var journal = new Journal(root, cache);
        journal.Scan(now);
        var resumed = Create(journal);
        resumed.prefs.Jobs = JsonSerializer.Deserialize<List<JobResult>>(json)!;
        resumed.SyncJobs();
        check(resumed.prefs.Jobs.All(j => !resumed.JobBlocked(j) && !j.Incomplete && j.Values.Calls == 1 &&
            j.Values.Cash > 0 && j.Original?.Calls == 0), "reconcile 599s, 601s and next-day requests after restart");
        JobResult Target() => resumed.prefs.Jobs.Single(j => j.Meter.Id == "job-601");
        var job = Target();
        var context = resumed.JobExportContext();
        var rows = resumed.JobEntries(job.Meter, now);
        bool Allowed() => resumed.CheckJobExport(job, context, rows, out _);
        check(Allowed(), "unchanged task can be exported");
        resumed.accountId++;
        check(!Allowed(), "account switch invalidates save");
        resumed.accountId--;
        check(!resumed.CheckJobExport(job, context, new() { rows.Single() with { Id = "other" } }, out _),
            "same totals but different request identity must cancel export");
        resumed.fetchFailed = true;
        resumed.SyncJobs();
        check(!Allowed() && Target().Incomplete && Target().Values == job.Values, "failed scan preserves saved totals");
        resumed.fetchFailed = false;
        var card = resumed.tariff;
        resumed.tariff = card with
        {
            Models = new()
        };
        resumed.SyncJobs();
        check(!Allowed() && Target().Incomplete && Target().Values == job.Values && Target().Candidate?.Unpriced == 1,
            "rate changes never reprice archived usage silently");
        resumed.tariff = card;
        Write(true, true);
        journal.Scan(now);
        resumed.SyncJobs();
        check(!Allowed() && !Target().Incomplete && Target().Values.Calls == 0 && Target().Previous == job.Values &&
            resumed.prefs.Jobs.Sum(j => j.Values.Calls) == 2, "withdraw a request without losing other tasks");
        Write(true);
        journal.Scan(now);
        resumed.SyncJobs();
        check(Target().Values == job.Values && !resumed.JobBlocked(Target()), "reappearing request restores the saved task");
        check(resumed.JobConflict(job.Meter with
        {
            Account = 0
        }) && resumed.JobConflict(job.Meter with
        {
            Account = 999
        }) &&
            resumed.JobConflict(job.Meter, now + Journal.HistorySeconds), "unknown owner, missing link and expired history");
        var drift = job.Meter with
        {
            Reset = window.Reset - 20
        };
        resumed.accounts.Observe("second", window with
        {
            Reset = window.Reset + 30
        });
        var ambiguous = resumed.JobSnapshot(drift, "已停止", now);
        check(resumed.accounts.Conflict(drift.Window) && resumed.JobConflict(drift) && ambiguous.Incomplete &&
            ambiguous.Values.Calls == 0 && !Allowed(), "overlap through a shared anchor invalidates the task and export");

        void Scan(params int[] offsets)
        {
            Write(true, offsets: offsets);
            journal.Scan(now);
            check(journal.Faults == 0, "valid job records");
        }
        Measurement Meter(Dashboard app) => new(now - 900, 0, window.Plan, app.live!.Reset, window.Minutes, app.accountId, "task");
        void Refresh(Dashboard app)
        {
            app.RebindWindows(now);
            app.SyncCurrent(true);
            app.SyncJobs();
            app.period = Measuring;
            app.Compute();
        }
        Scan(0);
        var pair = Create(journal);
        int other = pair.accounts.Observe("other", window with
        {
            Reset = window.Reset + 40
        });
        pair.EndJob(Meter(pair), now - 650, "已停止");
        Refresh(pair);
        var original = pair.prefs.Jobs.Single();
        check(!pair.JobBlocked(original) && original.Values.Calls == 1, "separate owner before a bridge arrives");
        foreach (var order in new[] { new[] { 0, 20 }, new[] { 20, 0 }, new[] { 0, 20, 20 } })
        {
            Scan(order);
            // Even before the next raw-window bind, the snapshot must check
            // the original meter of each row in the merged period.
            var direct = pair.JobSnapshot(original.Meter, "已停止", now);
            check(pair.JobConflict(original.Meter) && direct.Incomplete && direct.Values.Calls == 0,
                "a conflicting request must block direct task snapshots");
            Refresh(pair);
            var saved = pair.prefs.Jobs.Single();
            check(pair.JobBlocked(saved) && saved.Values == original.Values && pair.exportList.Count == 0 &&
                !pair.JobExportReady && !pair.CheckJobExport(saved, pair.JobExportContext(), journal.Collect(window, now), out _),
                "a bridge pauses both exports and preserves the last verified totals");
        }
        Scan(0, 20, 40);
        using (var restarted = new Journal(root, Path.Combine(root, "restart")))
        {
            restarted.Scan(now);
            var restored = Create(restarted);
            restored.accounts = JsonSerializer.Deserialize<AccountLedger>(JsonSerializer.Serialize(pair.accounts))!;
            restored.RebindWindows(now);
            foreach (var (owner, offset) in new[] { (pair.accountId, 0), (other, 40) })
            {
                var meter = original.Meter with
                {
                    Account = owner,
                    Reset = window.Reset + offset
                };
                check(restored.JobConflict(meter) && restored.JobEntries(meter, now).Count == 0,
                    "neither account can claim an ambiguous row after reopening the ledger and journal");
            }
        }
        Scan(0);
        Refresh(pair);
        check(!pair.JobBlocked(pair.prefs.Jobs.Single()) && pair.JobExportReady, "removing the bridge restores the task");

        foreach (var (anchor, saved, live, calls) in new[] { (0, 0, 25, 1), (25, 25, 0, 2), (0, 25, 0, 0) })
        {
            Scan(0, 40, 40);
            var app = Create(journal, anchor);
            app.live = window with
            {
                Reset = window.Reset + saved,
                Stamp = now - 950
            };
            app.accounts.Observe("owner", app.live);
            app.EndJob(Meter(app), now - 650, "已停止");
            app.live = window with
            {
                Reset = window.Reset + live,
                Stamp = now - 1
            };
            app.accounts.Observe("owner", app.live);
            Refresh(app);
            var stopped = app.prefs.Jobs.Single();
            var shown = app.JobEntries(stopped.Meter, now);
            var expected = app.JobExportContext();
            var ticket = app.PrepareExport();
            bool allowed = app.CheckJobExport(stopped, expected, shown, out var csv);
            if (calls == 0)
            {
                check(ticket == null && !allowed && stopped.Incomplete && app.exportList.Count == 0,
                    "a live correction cannot bridge the task to an unowned period");
                continue;
            }
            check(ticket != null && app.ExportStillValid(ticket) && allowed && csv.Count == calls &&
                ticket.Rows.SequenceEqual(csv) && JobNumbers.From(app.stats) == stopped.Values &&
                stopped.Values.Cash > 0, "both exports use identical requests, tokens and charges after reset corrections");
            app.offline = true;
            check(!app.JobExportReady && !app.CheckJobExport(stopped, expected, shown, out _),
                "both stopped task exports wait for an active login");
            app.offline = false;
            app.page = 1;
            app.exportList = shown.Take(1).ToList();
            check(app.JobExportReady, "a filtered session may export part of a verified task");
            app.exportList = journal.Collect(app.live, now);
            check(!app.JobExportReady, "a filtered session cannot substitute requests from another period");
            app.page = 0;
            app.exportList = shown;
            app.usage = app.usage.Select(r => r with { Id = r.Id + "-replaced" }).ToList();
            check(!app.JobExportReady, "the same totals cannot substitute for different task request IDs");
            Scan(0, 40, 40, saved == 0 ? 0 : 40);
            Refresh(app);
            check(app.exportList.Count == calls + 1 && !app.ExportStillValid(ticket!) &&
                !app.CheckJobExport(stopped, expected, shown, out _), "late rows invalidate both open save dialogs");
        }
        foreach (int count in new[] { 33, 65 })
        {
            var app = Create(journal);
            for (int i = 0; i < count; i++)
            {
                var m = Meter(app) with
                {
                    Start = now - 500 + i * 4,
                    Id = $"job-{i}"
                };
                app.EndJob(m, m.Start + 2, "已停止");
            }
            for (int i = 0; i < count; i += 32)
                app.SyncJobs();
            check(app.jobRemaining == 0 && !app.prefs.Jobs.Any(app.JobBlocked), "initial verification completed");
            var a = app.jobA = app.prefs.Jobs[0].Meter.Id;
            var b = app.jobB = app.prefs.Jobs[^1].Meter.Id;
            app.accounts.Observe("owner", window with
            {
                Stamp = now - 1
            });
            app.RebindWindows(now);
            app.SyncJobs();
            app.JobsView();
            check(app.jobA == a && app.jobB == b, "a routine refresh keeps both selections");
            Scan(0, count);
            app.RebindWindows(now);
            for (int i = 0; i < count; i += 32)
            {
                app.SyncJobs();
                bool comparing = InView<TextBlock>(app.JobsView()).Any(t => t.Text == T("差额", "Difference"));
                check(app.jobA == a && app.jobB == b && comparing == (i + 32 >= count),
                    "each verification batch keeps the comparison and resumes after the final batch");
            }
            app.prefs.Jobs.RemoveAt(0);
            app.JobsView();
            check(app.jobA == b && app.jobB == null, "an absent task leaves the other selection in place");
            app.accounts.Observe("other", window);
            app.SyncJobs();
            app.JobsView();
            check(app.jobA == null && app.jobB == null, "a confirmed account conflict clears the selection");
        }
    }
}
