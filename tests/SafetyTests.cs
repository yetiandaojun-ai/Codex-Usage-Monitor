using System;
using System.IO;
using System.Linq;
using System.Text.Json;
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
        var first = Preferences.Read(file);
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
        Check(good.Jobs.Count == 1 && good.MonthlySpend.Count == 1, "retry retains history");
        good.Language = "en-US";
        Check(good.Save(), "create last-good backup");
        foreach (var malformed in new[] { "{bad", "{\"Schema\":1000}", "{\"DailyBudget\":\"bad\"}" })
        {
            File.WriteAllText(file, malformed);
            var failed = Preferences.Read(file);
            Check(failed.SaveBlocked && !failed.Save() && File.ReadAllText(file) == malformed, "blocked corrupt settings");
        }
        var recovered = Preferences.Read(file);
        Check(recovered.CanRestore && recovered.RestorePrevious() && File.ReadAllBytes(file).SequenceEqual(bytes), "explicit restore");
        Check(Directory.GetFiles(folder, "*.unreadable-*.bak").Length == 1, "preserve corrupted original");
        var prior = Preferences.Read(file);
        Check(prior.BindLedger(a) && !prior.HistoryIsolated && prior.Jobs.Count == 1, "same generation");
        Check(prior.BindLedger(b) && prior.HistoryIsolated && prior.Jobs.Count == 0 && prior.Spot == null &&
            prior.SurgeLog.Count == 0 && prior.Alerts.Count == 0 && prior.MonthlySpend.Count == 1, "different generation cannot adopt old account history");
        Check(File.ReadAllBytes(Directory.GetFiles(folder, "*.isolated-*.bak").Single()).SequenceEqual(bytes), "isolated snapshot");
        Check(prior.Save() && Preferences.Read(file).LedgerGeneration == b.Generation, "new generation persists");
        Check(!good.Save(), "stale revision rejected");
        var old = Preferences.Read(file);
        old.LedgerGeneration = "";
        old.Spot = first.Spot;
        old.Jobs = first.Jobs;
        Check(old.BindLedger(a, true) && old.Spot != null && old.Jobs.Count == 1, "explicit trusted migration retains matched jobs");
    }
}
