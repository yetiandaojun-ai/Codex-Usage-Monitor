using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UsageDesk;

// Explicit opt-in diagnostic. Not used by builds, preview or automated tests.
internal static class LiveDiagnostic
{
    public static void Run(string file)
    {
        Directory.CreateDirectory(Paths.Local);
        CliLocator.Selected = Preferences.Read().CodexExecutable;
        var rates = Tariff.Load();
        var sw = Stopwatch.StartNew();
        var query = Task.Run(() => Quota.Fetch(CancellationToken.None));
        using var book = new Journal(cachePath: Path.Combine(Path.GetDirectoryName(file)!, "verify-index"));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        book.Scan(now);
        double scanSec = sw.Elapsed.TotalSeconds;
        var quota = query.GetAwaiter().GetResult();
        var rows = book.Collect(quota, now);
        object Result(List<Entry> data)
        {
            var t = Totals.Sum(data, rates, now, 0);
            return new
            {
                t.All,
                t.Input,
                t.Cache,
                t.Output,
                t.Reason,
                t.Calls,
                t.Fast,
                t.Unpriced,
                t.LongCount,
                t.Cash,
                t.Hit
            };
        }
        var prior = book.Windows(now).FirstOrDefault(q => q.Plan == quota.Plan && !quota.Same(q));
        var prev = prior == null ? null : Result(book.Collect(prior, now));
        book.Collect(quota, now);
        sw.Restart();
        book.Scan(now);
        var refreshMs = sw.Elapsed.TotalMilliseconds;
        book.ScanUpdates(now);
        sw.Restart();
        int idle = 0;
        for (int i = 0; i < 18; i++)
            if (!book.ScanUpdates(now))
                idle++;
        var updatesMs = sw.Elapsed.TotalMilliseconds / 18;
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            mode = "live",
            scanSec,
            refreshMs,
            idle,
            updatesMs,
            quota,
            book.LocalLimit,
            book.Faults,
            book.Uncertain,
            total = Result(rows),
            prev
        }));
    }
}
