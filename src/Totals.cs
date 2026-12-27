using System;
using System.Collections.Generic;

namespace UsageDesk;

class Totals
{
    public long Input, Cache, Output, Reason, Fast, LongCount, Unpriced, Calls, Latest;
    public long All => Input + Output;
    public long Net => All - Cache;
    public decimal Cash, InUSD, CacheUSD, OutUSD;
    public double? Hit => Input == 0 ? null : 100.0 * Cache / Input;
    public readonly long[] Bars = new long[24];
    public readonly long[] Counts = new long[24];
    public long Anchor;
    public static Totals Sum(List<Entry> rows, Tariff rates, long now, int scope)
    {
        long since = scope == 1 ? new DateTimeOffset(now.Local().Date).ToUnixTimeSeconds() : scope == 2 ? now - 3599 : 0;
        var z = new Totals { Anchor = now / 3600 * 3600 };
        foreach (var x in rows)
        {
            if (x.Time < since || x.Time > now)
                continue;
            z.Calls++;
            z.Latest = x.Time;
            z.Input += x.Input;
            z.Cache += x.Cache;
            z.Output += x.Output;
            z.Reason += x.Reason;
            if (x.Tier is "fast" or "priority" or "ultrafast")
                z.Fast++;
            if (x.Input > rates.LongThreshold)
                z.LongCount++;
            var a = rates.Estimate(x);
            if (a == null)
                z.Unpriced++;
            else
            {
                z.Cash += a.USD;
                z.InUSD += a.Input;
                z.CacheUSD += a.Cache;
                z.OutUSD += a.Output;
            }
            long col = 23 + x.Time / 3600 - z.Anchor / 3600;
            if (col is >= 0 and < 24)
            {
                z.Bars[col] += x.Total;
                z.Counts[col]++;
            }
        }
        return z;
    }
}
