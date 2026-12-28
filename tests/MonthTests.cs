using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;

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
        store.Update(new() { b, c, d, e, f }, rates, first + Journal.HistorySeconds + 120);
        Check(store.Months.First() == jan && store.Months.Last() == (dec with
        {
            Partial = true
        }),
            "rolling cutoff preserves the whole oldest day and flags it for review");
        store.Update(new(), rates, At(2028, 12, 1, 1));
        Check(store.Months.Count == 1 && store.Months[0] == jan, "24 months including the current month");
        store.Update(new(), rates, At(2029, 1, 1, 1));
        Check(store.Months.Count == 0 && store.Readings(jan.Month).Count == 0, "retention expiry");

        // Exercise the real scan, conflict resolution, cache, on-disk migration and reload.
        var root = Directory.CreateTempSubdirectory("UsageDesk-months-");
        try
        {
            var sessions = root.CreateSubdirectory("sessions").FullName;
            var path = Path.Combine(root.FullName, "months.json");
            var raw = Path.Combine(sessions, "raw.jsonl");
            var other = Path.Combine(sessions, "conflict.jsonl");
            long now = midnight + 600;
            string Line(long ts, string type, object payload) => JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.FromUnixTimeSeconds(ts),
                type,
                payload
            }) + "\n";
            string Meter(long ts, int percent, string plan = "pro") => Line(ts, "event_msg", new
            {
                type = "token_count",
                rate_limits = new
                {
                    limit_id = "codex",
                    plan_type = plan,
                    primary = new
                    {
                        used_percent = percent,
                        window_minutes = 10080,
                        resets_at = reset + (plan == "pro" ? 0 : 1400)
                    }
                }
            });
            string Usage(string id, long ts, string plan = "pro") => Line(ts, "token_usage_record", new
            {
                thread_id = "synthetic-thread",
                response_id = id,
                model = "test",
                usage = new
                {
                    input_tokens = 100,
                    output_tokens = 5,
                    total_tokens = 105
                }
            }) + Meter(ts + 1, 15, plan);
            void Scan(int expected)
            {
                using var journal = new Journal(root.FullName, Path.Combine(root.FullName, "cache"));
                journal.Scan(now);
                var scan = journal.Capture(now);
                Check(scan.Faults == 0 && scan.Rows.Count == expected, "synthetic scan " + expected);
                var monthly = new MonthStore(path);
                monthly.UpdateFromScan(scan, rates, now);
                Check(monthly.Warning.Length == 0 && monthly.Snapshot.Revision == scan.Revision,
                    "complete scan publishes its journal revision");
                var saved = new MonthStore(path);
                var totals = Totals.Sum(scan.Rows, rates, now, 0);
                Check(saved.Warning.Length == 0 && saved.Months.Sum(x => x.Calls) == expected &&
                    saved.Months.Sum(x => x.Cost) == totals.Cash && saved.Months.Sum(x => x.Tokens) == totals.All,
                    "withdrawal and recovery after restart " + expected);
                Check(saved.Months.Single(x => x.Month == "2026-12").Days == (expected > 0 ? 1 : 0),
                    "no active day from quota alone");
            }
            File.WriteAllText(raw, Usage("a", first) + Usage("b", first + 180) + Meter(first + 300, 67) + Meter(midnight + 3, 72));
            Scan(2);
            var reloaded = new MonthStore(path);
            Check(reloaded.Months.Last().Used == 67 && reloaded.Months.First() is { Used: 72, Days: 0, Calls: 0, Cost: 0 },
                "same-cycle readings without requests survive cache and month boundary");
            var original = File.ReadAllText(path);
            var prior = reloaded.Snapshot;
            reloaded.Update(new(), rates, now, Array.Empty<Limit>(), 1);
            Check(reloaded.Warning.Length > 0 && reloaded.Months.SequenceEqual(prior.Months) && File.ReadAllText(path) == original,
                "failed scan preserves archive and warns");
            reloaded.Update(new(), rates, now, Array.Empty<Limit>(), covered: false);
            Check(reloaded.Warning.Length > 0 && File.ReadAllText(path) == original,
                "a missing log root is not a complete empty scan");
            File.WriteAllText(other, Usage("b", first + 180, "plus"));
            Scan(1);
            File.AppendAllText(other, Usage("a", first, "plus"));
            Scan(0);
            File.Delete(other);
            Scan(2);
            var server = MeterArchive.Open(null);
            server.Observe(1, new(reset, 10080, 84, "pro", midnight + 5, 17));
            reloaded.Update(new() { a }, rates, now, server.Reads.Select(r => r.Reading));
            Check(reloaded.Readings("2027-01").Single() is { Used: 84, Cards: null } && prior.Readings("2027-01").Single().Used == 72,
                "server observation updates its own month without mutating the previous view");
            reloaded.Update(new() { a }, rates, now, Array.Empty<Limit>(), revision: 12);
            reloaded.Update(new(), rates, now, Array.Empty<Limit>(), revision: 11);
            Check(reloaded.Months.Single().Calls == 1, "an older revision cannot replace a later one");
            reloaded.Update(new(), rates, now, Array.Empty<Limit>(), faults: 1, revision: 13);
            Check(reloaded.Snapshot.Revision == 12 && reloaded.Months.Single().Calls == 1,
                "a failed scan cannot relabel the previous report with a newer revision");

            // Use a fresh journal and reload the persisted report on both sides of every failure.
            MonthStore Reopen(string folder, bool warning = false, MeterArchive? history = null)
            {
                using var journal = new Journal(folder, Path.Combine(folder, "cache"));
                journal.Scan(now);
                var monthly = Path.Combine(folder, "months.json");
                var report = new MonthStore(monthly);
                report.UpdateFromScan(journal.Capture(now), rates, now, history?.Reads, history?.Failed ?? false,
                    history?.Loaded ?? false);
                var disk = new MonthStore(monthly);
                Check((report.Warning.Length > 0) == warning && disk.Months.SequenceEqual(report.Months) &&
                    disk.Snapshot.Revision == 0, "disk totals, warning and fresh process revision " + Path.GetFileName(folder));
                return disk;
            }
            var split = root.CreateSubdirectory("split").FullName;
            string current = Directory.CreateDirectory(Path.Combine(split, "sessions")).FullName;
            string detached = Path.Combine(split, "disconnected");
            string liveLog = Path.Combine(current, "active.jsonl");
            File.WriteAllText(liveLog, Meter(first, 54));
            Check(Reopen(split).Months.Single() is { Calls: 0, Used: 54 }, "quota-only root");
            Directory.Move(current, detached);
            Check(Reopen(split, true).Months.Single() is { Calls: 0, Used: 54 }, "missing quota-only root");
            Directory.Move(detached, current);
            string archived = Directory.CreateDirectory(Path.Combine(split, "archived_sessions")).FullName;
            string olderLog = Path.Combine(archived, "older.jsonl");
            File.WriteAllText(liveLog, Usage("synthetic-current", first));
            File.WriteAllText(olderLog, Usage("synthetic-earlier", first + 60));
            Check(Reopen(split).Months.Single().Tokens == 210, "both roots restored");
            string splitFile = Path.Combine(split, "months.json");
            string intact = File.ReadAllText(splitFile);
            Check(!intact.Contains(split) && !intact.Contains("synthetic-current"), "source coverage stores no paths or ids");
            Directory.Move(current, detached);
            Check(Reopen(split, true).Months.Single().Tokens == 210 && File.ReadAllText(splitFile) == intact,
                "one root unavailable even though the other still has data");
            var legacyJson = System.Text.Json.Nodes.JsonNode.Parse(intact)!.AsObject();
            legacyJson.Remove("ActiveRoots");
            legacyJson.Remove("TrailThrough");
            File.WriteAllText(splitFile, legacyJson.ToJsonString());
            Check(Reopen(split, true).Months.Single().Tokens == 210, "older archive with no source markers is protected");
            Directory.Move(detached, current);
            Check(Reopen(split).Months.Single().Tokens == 210, "recovered scan records provenance on an older archive");
            Directory.Move(archived, detached);
            Check(Reopen(split, true).Months.Single().Tokens == 210, "missing archive root also protects the report");
            Directory.Move(detached, archived);
            File.Delete(olderLog);
            Check(Reopen(split).Months.Single().Tokens == 105, "readable empty folder permits withdrawal");
            Directory.Delete(archived);
            File.Delete(liveLog);
            Check(Reopen(split).Months.Count == 0, "empty folder has no continuing source obligation");

            var quota = root.CreateSubdirectory("quota").FullName;
            var quotaLog = Path.Combine(Directory.CreateDirectory(Path.Combine(quota, "sessions")).FullName, "usage.jsonl");
            File.WriteAllText(quotaLog, Usage("logged", first));
            var quotaFile = Path.Combine(quota, "trail.json");
            MeterArchive History() => MeterArchive.Open(quotaFile, "synthetic");
            var trail = History();
            trail.Observe(1, new(reset, 10080, 84, "pro", first + 120));
            trail.Observe(2, new(reset, 10080, 63, "plus", first + 180));
            var before = Reopen(quota, history: History());
            Check(before.Months.Single() is { Calls: 1, Periods: 2, Used: 147 }, "local and independent server readings");
            File.AppendAllText(quotaLog, Usage("added", first + 60));
            using (File.Open(quotaFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var locked = Reopen(quota, true, History());
                Check(locked.Months.Single().Calls == 2 &&
                    locked.Readings("2026-12").SequenceEqual(before.Readings("2026-12")),
                    "a locked trail preserves quota while complete request totals advance");
            }
            File.Move(quotaFile, quotaFile + ".unavailable");
            Check(Reopen(quota, true, History()).Months.Single().Used == 147, "a missing trail is not an empty trail");
            File.Move(quotaFile + ".unavailable", quotaFile);
            History().Observe(1, new(reset, 10080, 86, "pro", first + 240));
            Check(Reopen(quota, history: History()).Months.Single().Used == 149, "trail recovery accepts newer readings");
            File.WriteAllText(quotaFile, JsonSerializer.Serialize(new MeterArchive { Generation = "synthetic" }));
            Check(Reopen(quota, history: History()).Months.Single() is { Used: 15, Periods: 1 },
                "a validated empty trail authorizes recomputation");
            var serverOnly = root.CreateSubdirectory("server-only").FullName;
            Check(Reopen(serverOnly, history: server).Months.Single() is { Used: 84, Calls: 0 },
                "a server-only profile does not require a local log directory");
            Check(Reopen(serverOnly, true).Months.Single().Used == 84, "missing server-only trail retains its reading");
            server.Observe(1, new(reset, 10080, 88, "pro", midnight + 60));
            Check(Reopen(serverOnly, history: server).Months.Single().Used == 88,
                "recovery with no log roots can still refresh quota history");

            var rebuilt = root.CreateSubdirectory("rebuilt").FullName;
            string rebuiltFile = Path.Combine(rebuilt, "history.json");
            MeterArchive RebuiltHistory() => MeterArchive.Open(rebuiltFile, "synthetic");
            var originalTrail = RebuiltHistory();
            originalTrail.Observe(1, new(reset, 10080, 84, "pro", first + 120));
            originalTrail.Observe(2, new(reset, 10080, 63, "plus", first + 180));
            Check(Reopen(rebuilt, history: originalTrail).Months.Single().Used == 147, "server trail baseline");
            File.Move(rebuiltFile, rebuiltFile + ".saved");
            var replacement = RebuiltHistory();
            replacement.Observe(1, new(reset, 10080, 86, "pro", midnight + 30));
            Check(replacement.Loaded, "poll rebuilt the file before the monthly worker ran");
            foreach (var opened in new[] { replacement, RebuiltHistory(), RebuiltHistory() })
            {
                var protectedReport = Reopen(rebuilt, true, opened);
                Check(protectedReport.Readings("2026-12").Sum(q => q.Used) == 147 &&
                    protectedReport.Readings("2027-01").Single().Used == 86,
                    "a disjoint replacement trail cannot delete the prior month on first poll or restart");
            }
            RebuiltHistory().Observe(1, new(reset, 10080, 89, "pro", midnight + 60));
            Check(Reopen(rebuilt, true, RebuiltHistory()).Months.Sum(m => m.Used) == 236,
                "readings after a gap can still be corrected");
            File.Move(rebuiltFile + ".saved", rebuiltFile, true);
            RebuiltHistory().Observe(1, new(reset, 10080, 91, "pro", midnight + 90));
            Check(Reopen(rebuilt, history: RebuiltHistory()).Months.Sum(m => m.Used) == 238,
                "restoring full history ends the gap");
            File.Move(rebuiltFile, rebuiltFile + ".saved");
            RebuiltHistory().Observe(2, new(reset, 10080, 72, "plus", midnight + 120));
            Check(Reopen(rebuilt, true, RebuiltHistory()).Months.Sum(m => m.Used) == 310,
                "repeated loss preserves older readings even on the day the trail was rebuilt");
            File.WriteAllText(rebuiltFile, JsonSerializer.Serialize(new MeterArchive { Generation = "synthetic" }));
            Check(Reopen(rebuilt, history: RebuiltHistory()).Months.Count == 0,
                "a validated empty archive can explicitly clear a gap");

            var packed = root.CreateSubdirectory("packed").FullName;
            var zst = Path.Combine(Directory.CreateDirectory(Path.Combine(packed, "archived_sessions")).FullName, "one.jsonl.zst");
            using (var compressor = new ZstdSharp.Compressor())
            {
                var valid = compressor.Wrap(System.Text.Encoding.UTF8.GetBytes(Usage("z", first))).ToArray();
                File.WriteAllBytes(zst, valid);
                Check(Reopen(packed).Months.Single().Tokens == 105, "compressed log");
                File.WriteAllBytes(zst, Array.Empty<byte>());
                Check(Reopen(packed, true).Months.Single().Tokens == 105, "physical zero bytes cannot withdraw usage");
                File.WriteAllBytes(zst, valid);
                Check(Reopen(packed).Months.Single().Tokens == 105, "compressed log restored");
                File.WriteAllBytes(zst, compressor.Wrap(Array.Empty<byte>()).ToArray());
                Check(Reopen(packed).Months.Count == 0, "valid empty frame can withdraw usage");
            }

            long dayStart = At(2026, 12, 31, 0);
            foreach (long stamp in new[] { dayStart, dayStart - 1, midnight - 1 })
            {
                long boundary = stamp == midnight - 1 ? midnight : dayStart;
                var cycleFile = Path.Combine(root.FullName, "cycle-" + stamp + ".json");
                var pro = new Limit(reset, 10080, 10, "pro", stamp);
                var plus = new Limit(reset, 10080, 20, "plus", boundary + 1);
                var blank = new Limit(reset, 10080, 90, "", boundary + 2, 7);
                var cycles = new MonthStore(cycleFile);
                cycles.Update(new(), rates, now, new[] { blank, plus, pro });
                var reopened = new MonthStore(cycleFile);
                var resolved = reopened.Months.SelectMany(m => reopened.Readings(m.Month)).ToList();
                Check(reopened.Warning.Length > 0 && resolved.Count == 2 && resolved.Contains(pro) && resolved.Contains(plus) &&
                    reopened.Months.Sum(m => m.Used) / reopened.Months.Sum(m => m.Periods) == 15,
                    "a blank reading remains pending across midnight, month boundaries and restarts");
                reopened.Update(new(), rates, now, new[] { blank, pro });
                var resolvedMonth = stamp == midnight - 1 ? "2027-01" : "2026-12";
                Check(reopened.Warning.Length == 0 &&
                    reopened.Readings(resolvedMonth).Single() is { Plan: "pro", Used: 90, Cards: null },
                    "unique cross-day match remains usable");
            }
            var drift = new MonthStore(null);
            drift.Update(new(), rates, now, new[]
            {
                new Limit(reset, 10080, 10, "pro", first),
                new Limit(reset + 40, 10080, 20, "pro", midnight),
                new Limit(reset + 20, 10080, 90, "", midnight + 1)
            });
            Check(drift.Warning.Length > 0 && drift.Readings("2027-01").Single().Used == 20,
                "a blank reading between distinct same-plan resets stays pending across months");

            var utc = TimeZoneInfo.Utc;
            var east = TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
            var instant = new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var one = Sample("only", instant, 12) with
            {
                Meter = null
            };
            foreach (var initial in new[] { utc, east })
            {
                var expected = initial == utc ? "2026-12" : "2027-01";
                var file = Path.Combine(root.FullName, expected + ".json");
                foreach (var local in new[] { initial, initial == utc ? east : utc, initial })
                {
                    var reread = new MonthStore(file, local);
                    reread.Update(new() { one }, rates, instant + 86400);
                    var result = reread.Months.Single();
                    Check(result.Month == expected && result.Calls == 1 && result.Cost == .000105m &&
                        reread.Warning.Length == 0, "archive calendar survives travel both ways");
                }
            }
            var legacy = new MonthStore.Day(new(2027, 1, 1), 1, 91, 100, 5, .000105m, 0, instant, instant, new());
            var old = JsonSerializer.Serialize(new
            {
                Version = 1,
                Days = new[] { legacy }
            });
            var migration = Path.Combine(root.FullName, "legacy.json");
            File.WriteAllText(migration, old);
            new MonthStore(migration, utc).Update(new() { one }, rates, instant + 86400);
            var migrated = new MonthStore(migration, east);
            Check(migrated.Months.Single() is { Month: "2026-12", Calls: 1 } && migrated.Warning.Length > 0 &&
                File.ReadAllText(migration + ".v1.bak") == old, "isolate unprovable legacy date without losing the original");
            var broken = Path.Combine(root.FullName, "broken.json");
            File.WriteAllText(broken, "{");
            var damaged = new MonthStore(broken, utc);
            damaged.Update(new() { one }, rates, instant + 86400);
            Check(damaged.Warning.Length > 0 && damaged.Months.Single().Calls == 1 &&
                File.ReadAllText(broken) == "{", "damaged archive remains intact");
            var mixed = new MonthStore(null);
            var monthEnd = At(2027, 1, 31, 11);
            var last = Sample("last", monthEnd, 33) with
            {
                Meter = null
            };
            mixed.Update(new() { c, last }, rates, monthEnd);
            mixed.Update(new() { last }, rates with
            {
                UsdCny = 8
            }, monthEnd + 5);
            Check(!mixed.Months.Single().MixedRates, "exchange rate is independent of archived USD prices");
            mixed.Update(new() { last }, rates with
            {
                LongThreshold = 20
            }, monthEnd + 6);
            var report = mixed.Months.Single();
            Check(report.MixedRates && Dashboard.MonthlySummary(report, 50m, 7.2m).Contains("7.2000 CNY"),
                "mixed USD rates and current display conversion");
        }
        finally
        {
            root.Delete(true);
        }
    }
}
