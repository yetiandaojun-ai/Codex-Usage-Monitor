using System;
using System.IO;
using System.Text;

namespace UsageDesk;

internal static class PriceTests
{
    internal static void Run(string dir)
    {
        void Check(bool result, string message)
        {
            if (!result)
                throw new InvalidOperationException("Pricing: " + message);
        }
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "test-rates-" + Guid.NewGuid().ToString("N") + ".json");
        // Always use the bundled card for published-rate tests, never a user's edited prices.
        var rates = Tariff.Load(location: path);
        Check(rates.UsingEmbedded && rates.Warning is null, "portable release");
        LogEventTests.Run(rates);
        var shortRun = new Entry("price-test", 1800000000, "gpt-6.3-astra", "default", "medium",
            272000, 230000, 0, 900, 300, null, false);
        var longer = shortRun with
        {
            Input = 272001
        };
        Check(rates.Estimate(shortRun) == new Charge(0.336m, 0.092m, 0.036m), "272000 incl. cached / reasoning");
        Check(rates.Estimate(longer) == new Charge(0.672016m, 0.184m, 0.054m), "272001 prices entire request");
        Check(rates.Estimate(longer with
        {
            Tier = "fast"
        })?.USD == 1.820032m, "fast long");
        Check(rates.Estimate(shortRun with
        {
            Tier = "priority"
        })?.USD == 0.928m, "priority");
        Check(rates.Estimate(shortRun with
        {
            Write = 7000
        })?.USD == 0.478m, "write replaces ordinary input");
        Check(rates.Estimate(shortRun with { Write = 43000 }) is null, "reject overlapping reads and writes");
        Check(rates.Estimate(shortRun with { Tier = "ultrafast" }) is null, "unsupported tier");
        Check(rates.Estimate(shortRun with { Tier = "new-tier" }) is null, "unknown tier");
        Check(rates.Estimate(shortRun with { Model = "gpt-unknown" }) is null, "unknown model");
        var combined = Totals.Sum(new()
        {
            shortRun,
            shortRun with { Time = shortRun.Time - 3599, Model = "unlisted" },
            shortRun with { Time = shortRun.Time - 3600 },
            shortRun with { Time = shortRun.Time + 1 }
        }, rates, shortRun.Time, 2);
        Check(combined.Calls == 2 && combined.Unpriced == 1 && combined.Cash == .464m &&
            combined.All == 545800 && combined.Net == 85800 && combined.Reason == 600,
            "last 3600 seconds, net excludes cached reads, reasoning already included");
        Check(Totals.Sum(new(), rates, shortRun.Time, 0).Hit == null, "no cache percentage for empty input");
        Check(rates.Estimate(shortRun with
        {
            Write = 42000,
            Tier = "fast"
        })?.USD == 1.096m, "cache-write boundary and fast premium");
        var ultra = shortRun with
        {
            Model = "gpt-6.2-astra",
            Tier = "ultrafast"
        };
        Check(rates.Estimate(ultra with
        {
            Time = 1803887999
        })?.USD == 1.392m, "last promotional second");
        Check(rates.Estimate(ultra with
        {
            Time = 1803888000
        })?.USD == 2.784m, "first regular second");
        Check(rates.Estimate(ultra with
        {
            Model = "gpt-6.1-sol"
        })?.USD == 0.696m, "6.1 sol ultrafast");
        Check(rates.Estimate(shortRun with
        {
            Model = "gpt-5.6-luna",
            Tier = "fast"
        })?.USD == 0.02816m, "5.6 luna fast");
        const string legacy = "{\"Date\":\"2026-10-20\",\"LongThreshold\":272000,\"UsdCny\":6.7,\"Models\":{\"sample\":{\"Standard\":[1,0.1,2,1.25,2,0.2,3,2.5],\"Fast\":2}}}";
        try
        {
            File.WriteAllText(path, legacy, Encoding.UTF8);
            var previous = Tariff.Load(location: path);
            Check(!previous.UsingEmbedded && previous.Warning == null && previous.Models.Count == 1, "custom rate card");
            Check(previous.Estimate(shortRun with
            {
                Model = "sample"
            })?.USD == 0.0668m, "legacy schema");
            foreach (var invalid in new[]{"","{bad","null",legacy.Replace("6.7","-1"),legacy.Replace("1,0.1","-1,0.1"),
                      legacy.Replace("2.5]","2.5,5]"),legacy.Replace("\"Fast\":2","\"UltrafastAfter\":6")})
            {
                File.WriteAllText(path, invalid);
                var fallback = Tariff.Load(location: path);
                Check(fallback.UsingEmbedded && fallback.Warning != null, "bad external file on startup");
                var held = Tariff.Load(previous, path);
                Check(held.Warning != null && held.Models.ContainsKey("sample"), "retain last good on refresh");
                Check(File.ReadAllText(path) == invalid, "external file untouched");
            }
            File.WriteAllText(path, legacy);
            Check(Tariff.Load(previous, path).Warning == null, "recovered on refresh");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
