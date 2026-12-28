using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace UsageDesk;

internal static class SafetyTests
{
    internal static void Run(string temp)
    {
        void Check(bool value, string reason) => StateTests.Check(value, "storage: " + reason);
        var folder = Directory.CreateDirectory(Path.Combine(temp, "storage-" + Guid.NewGuid().ToString("N"))).FullName;
        string file = Path.Combine(folder, "sample.json");
        const long now = 1800000000;
        var a = AccountLedger.Load(Path.Combine(folder, "first.json"));
        var b = AccountLedger.Load(Path.Combine(folder, "second.json"));
        var w = new Limit(now + 86400, 10080, 40, "pro", now);
        Check(a.EnsureStored() && b.EnsureStored() && a.Generation != b.Generation, "durable generations");
        Check(a.Observe("alpha", w) == 1 && b.Observe("beta", w) == 1, "distinct profiles can both use number 1");
        var oldLedger = AccountLedger.Load(Path.Combine(folder, "upgrade-ledger.json"));
        Check(oldLedger.EnsureStored() && oldLedger.Observe("alpha", w) == 1, "existing upgrade profile");
        string oldPrefs = Path.Combine(folder, "upgrade-prefs.json");
        var saved = Preferences.Read(oldPrefs);
        saved.Approve(Paths.IdFor(folder), "");
        saved.LedgerGeneration = oldLedger.Generation;
        saved.Spot = new(now - 200, now - 100, "pro", w.Reset, w.Minutes, 3, "retired", "orphan");
        Check(saved.Save() && saved.BindLedger(oldLedger) && saved.HistoryIsolated && saved.Spot == null &&
            Directory.GetFiles(folder, "upgrade-prefs.json.isolated-*.bak").Length == 1, "old orphaned task is preserved in isolation");
        string trailFile = Path.Combine(folder, "orphaned-trail.json");
        var trail = MeterArchive.Open(trailFile, oldLedger.Generation);
        trail.Observe(1, w);
        trail.Observe(5, w);
        var reopened = MeterArchive.Open(trailFile, oldLedger.Generation, false, id => oldLedger.Find(id) != null, oldLedger.ReserveThrough);
        Check(!reopened.Failed && reopened.Isolated && reopened.Reads.Single().Owner == 1 &&
            Directory.GetFiles(folder, "orphaned-trail.json.isolated-*.bak").Length == 1 &&
            oldLedger.Observe("beta", w with
            {
                Reset = w.Reset + 500
            }) == 6, "never recycle old missing IDs on upgrade");
        var first = Preferences.Read(file);
        string profile = Paths.IdFor(folder);
        Check(!first.SaveBlocked && !first.CanRestore && !File.Exists(file), "a genuinely new profile can be created");
        first.Approve(profile, "");
        first.X = -1920.25;
        first.MiniY = -413.5;
        first.FloatOpacity = .75;
        first.DailyBudget = 137;
        first.MonthlySpend["2026-01"] = 200;
        first.Spot = new Measurement(now - 200, now - 100, "pro", w.Reset, w.Minutes, 1, "task", "demo");
        first.Jobs.Add(new JobResult(first.Spot, new JobNumbers(1, 100000, 0, 0, 0, 1.60m), "done"));
        first.Alerts.Add(new AlertMark("cost", "pro", w.Reset, 10080, "20261227", 137, 1));
        first.SurgeLog.Add(new SurgeMark(1, "pro", w.Reset, 10080, now, "early", 50, 0));
        first.LedgerGeneration = a.Generation;
        Check(first.Save(), "first save");
        var bytes = File.ReadAllBytes(file);
        Preferences fallback;
        using (var locked = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            fallback = Preferences.Read(file);
        fallback.Language = "en-US";
        Check(fallback.SaveBlocked && !fallback.Save() && File.ReadAllBytes(file).SequenceEqual(bytes), "locked file remains unchanged after language edit");
        var good = Preferences.Read(file);
        Check(good.ApprovedFor(profile) && good.Jobs.Count == 1 && good.MonthlySpend.Count == 1 &&
            good.X == -1920.25 && good.MiniY == -413.5 && good.FloatOpacity == .75, "retry retains consent, history and fractional second-screen positions");
        good.Language = "en-US";
        Check(good.Save(), "create last-good backup");
        CheckRecovery(folder, file, bytes, a);
        var prior = Preferences.Read(file);
        Check(prior.BindLedger(a) && !prior.HistoryIsolated && prior.Jobs.Count == 1, "same generation");
        Check(prior.BindLedger(b) && prior.HistoryIsolated && prior.Jobs.Count == 0 && prior.Spot == null &&
            prior.SurgeLog.Count == 0 && prior.Alerts.Count == 0 && prior.MonthlySpend.Count == 1, "different generation cannot adopt old account history");
        Check(File.ReadAllBytes(Directory.GetFiles(folder, "sample.json.isolated-*.bak").Single()).SequenceEqual(bytes), "isolated snapshot");
        Check(prior.Save() && Preferences.Read(file).LedgerGeneration == b.Generation, "new generation persists");
        Check(!good.Save(), "stale revision rejected");
        var old = Preferences.Read(file);
        old.LedgerGeneration = "";
        old.Spot = first.Spot;
        old.Jobs = first.Jobs;
        Check(old.BindLedger(a, true) && old.Spot != null && old.Jobs.Count == 1, "explicit trusted migration retains matched jobs");
    }

    static void CheckRecovery(string folder, string file, byte[] backup, AccountLedger ledger)
    {
        void Check(bool value, string reason) => StateTests.Check(value, "settings recovery: " + reason);
        string profile = Paths.IdFor(folder);
        string original = File.ReadAllText(file);
        JsonObject Copy() => JsonNode.Parse(original)!.AsObject();
        bool BackupIntact() => File.ReadAllBytes(file + ".bak").SequenceEqual(backup);
        void Reject(string malformed, string reason, bool restore = false)
        {
            File.WriteAllText(file, malformed);
            var failed = Preferences.Read(file);
            Check(failed.SaveBlocked && !failed.ApprovedFor(profile) && failed.CanRestore, reason + " enters recovery");
            failed.Approve(profile, "");
            Check(!failed.Save() && !failed.BindLedger(ledger) && !failed.Save() &&
                File.ReadAllText(file) == malformed && BackupIntact(), reason + " blocks bootstrap writes");
            if (!restore)
                return;
            Check(failed.RestorePrevious() && File.ReadAllBytes(file).SequenceEqual(backup) && BackupIntact() &&
                Directory.GetFiles(folder, "*.unreadable-*.bak").Any(f => File.ReadAllText(f) == malformed),
                reason + " restores exact bytes and preserves the damaged original");
            var restored = Preferences.Read(file);
            Check(restored.ApprovedFor(profile) && restored.BindLedger(ledger) && restored.Save() &&
                restored.Jobs.Count == 1 && restored.MonthlySpend.Count == 1 && BackupIntact(), reason + " restores history");
        }

        var memory = Preferences.Read(file);
        memory.MiniX = double.NaN;
        Check(!memory.Save() && File.ReadAllText(file) == original && BackupIntact(), "reject non-finite in-memory edits without throwing");
        Reject("{}", "empty object", true);
        foreach (var malformed in new[] { "{bad", "[]", "null", """{"other":true}""", """{"Schema":2}""", """{"DailyBudget":"bad"}""" })
            Reject(malformed, "unrecognized settings");
        foreach (string field in new[] { "Schema", "ProfileId", "LedgerGeneration", "HistoryOnly", "LegacyImported", "CodexExecutable",
            "LocalAccess", "Jobs", "MonthlySpend", "Spot", "Alerts", "SurgeLog" })
        {
            var partial = Copy();
            partial.Remove(field);
            Reject(partial.ToJsonString(), "missing " + field);
        }
        var newer = Copy();
        newer["Schema"] = Preferences.CurrentSchema + 1;
        Reject(newer.ToJsonString(), "future schema");
        Reject(original[..^1] + ",\"Jobs\":[]}", "duplicate history");
        foreach (string field in new[] { "X", "Y", "Width", "Height", "MiniY", "FloatScale", "FloatOpacity", "Value", "Before", "MiniX" })
        {
            var invalid = Copy();
            var owner = field is "Value" or "Before" ? invalid["SurgeLog"]![0]!.AsObject() : invalid;
            owner[field] = JsonNode.Parse(field == "Y" ? "-1e400" : "1e400");
            Reject(invalid.ToJsonString(), "overflow in " + field, field == "MiniX");
        }

        string missing = Path.Combine(folder, "missing.json");
        var fresh = Preferences.Read(missing);
        File.WriteAllText(missing + ".bak", "{}");
        var blocked = Preferences.Read(missing);
        Check(!fresh.Save() && blocked.SaveBlocked && !blocked.CanRestore && !blocked.RestorePrevious() &&
            !File.Exists(missing), "an invalid backup never becomes a new or restored profile");
        File.WriteAllBytes(missing + ".bak", backup);
        Check(blocked.CanRestore && blocked.RestorePrevious() && File.ReadAllBytes(missing).SequenceEqual(backup),
            "missing primary can be recovered from a valid backup");

        // Freeze the 3.3.0 / 3.3.1 profile envelope independently of the current writer.
        string sameHome = Path.Combine(folder, "same-home.json");
        File.WriteAllText(sameHome, $$$"""
            {"Schema":2,"ProfileId":"{{{profile}}}","LedgerGeneration":"{{{ledger.Generation}}}",
             "LocalAccess":true,"HistoryOnly":true,"LegacyImported":false,"CodexExecutable":"",
             "Spot":null,"Alerts":[],"SurgeLog":[],"MonthlySpend":{"2026-01":200},
             "Jobs":[{"Meter":{"Start":100,"End":200,"Plan":"pro","Reset":300,"Minutes":60,"Account":1,"Id":"carried"},
                      "Values":{"Calls":1,"Input":10,"Cache":2,"Output":1,"Unpriced":0,"Cash":1},"Reason":"done"}]}
            """);
        var existing = Preferences.Read(sameHome);
        Check(!existing.SaveBlocked && existing.ApprovedFor(profile) && existing.BindLedger(ledger) && !existing.HistoryIsolated &&
            existing.Jobs.Single().Meter.Id == "carried" && existing.MonthlySpend["2026-01"] == 200,
            "3.3.0 and 3.3.1 reuse consent and history in the same home");

        var older = Copy();
        older["Schema"] = 1;
        older["ExtraField"] = "retained";
        File.WriteAllText(missing, older.ToJsonString(), System.Text.Encoding.UTF8);
        var migrated = Preferences.Read(missing);
        Check(!migrated.SaveBlocked && migrated.Schema == Preferences.CurrentSchema && migrated.Jobs.Count == 1 &&
            migrated.Save() && Preferences.Read(missing).Additional?["ExtraField"].GetString() == "retained", "versioned migration retains extra fields and accepts a UTF-8 BOM");
    }
}
