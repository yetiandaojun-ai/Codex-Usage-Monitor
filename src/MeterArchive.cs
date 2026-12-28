using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UsageDesk;

// Server reads are independent of local requests. Keep both sides of a change.
// No email, project name, message, credential or path belongs in this file.
internal sealed record MeterRead(int Owner, Limit Reading);
internal sealed record ResetChange(int Owner, long Time, long Prior, long Next, int? Before, int? After, bool Early, bool NewCycle);
internal sealed class MeterArchive
{
    public string Generation { get; init; } = "";
    [JsonIgnore]
    public bool Isolated
    {
        get; private set;
    }
    [JsonRequired] public List<MeterRead> Reads { get; set; } = new();
    [JsonIgnore]
    public bool Loaded
    {
        get; private set;
    }
    [JsonIgnore]
    public bool Failed
    {
        get; private set;
    }
    string? path;
    // A preview has no account ledger. Never associate numeric IDs on disk
    // with a missing or unreadable ledger.
    public static MeterArchive Open(string? path)
    {
        if (path == null || !File.Exists(path))
            return new();
        try
        {
            return Read(path);
        }
        catch { return new() { Failed = true }; }
    }
    static MeterArchive Read(string path)
    {
        var a = JsonSerializer.Deserialize<MeterArchive>(File.ReadAllText(path))!;
        if (a.Reads.Any(x => x.Owner <= 0 || x.Reading is not { Plan: not null, Stamp: > 0 and < 20000000000, Reset: > 0 and < 20000000000, Used: >= 0 and <= 100, Minutes: > 0 }))
            throw new InvalidDataException();
        a.Loaded = true;
        return a;
    }
    public static MeterArchive Open(string? path, string generation, bool trustedLegacy = false, Func<int, bool>? validOwner = null, Func<int, bool>? reserve = null)
    {
        if (string.IsNullOrWhiteSpace(generation))
            return new()
            {
                Failed = path != null
            };
        if (path == null || !File.Exists(path))
            return new()
            {
                Generation = generation,
                path = path
            };
        try
        {
            var a = Read(path);
            bool same = a.Generation == generation;
            if (same && reserve != null && !reserve(a.Reads.Select(r => r.Owner).DefaultIfEmpty().Max()))
                return new()
                {
                    Failed = true
                };
            if (!same || validOwner != null && a.Reads.Any(x => !validOwner(x.Owner)))
            {
                var next = new MeterArchive { Generation = generation, path = path };
                if ((same || trustedLegacy && a.Generation == "") && validOwner != null)
                    next.Reads.AddRange(a.Reads.Where(x => validOwner(x.Owner)));
                next.Isolated = next.Reads.Count != a.Reads.Count;
                // Replace atomically and retain the original bytes for recovery.
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
                File.WriteAllText(temp, JsonSerializer.Serialize(next));
                File.Replace(temp, path, path + ".isolated-" + Guid.NewGuid().ToString("N") + ".bak");
                next.Loaded = true;
                return next;
            }
            a.path = path;
            return a;
        }
        catch { return new() { Failed = true }; }
    }
    public void Observe(int owner, Limit q)
    {
        if (owner <= 0 || q.Stamp < q.Start - 60 || q.Stamp >= q.Reset || q.Cards < 0 || q.Used is < 0 or > 100 || !double.IsFinite(q.Used))
            return;
        var last = Reads.LastOrDefault(x => x.Owner == owner);
        if (last != null && last.Reading.Stamp > q.Stamp)
            return;
        // One persisted reading per 5-min interval, plus every quota/card change.
        if (last != null && AccountLedger.Same(last.Reading, q) && last.Reading.Used == q.Used && last.Reading.Cards == q.Cards && last.Reading.Stamp / 300 == q.Stamp / 300)
            return;
        Reads.Add(new(owner, q));
        Reads.RemoveAll(x => x.Reading.Stamp < q.Stamp - Journal.HistorySeconds);
        if (path == null)
            return;
        try
        {
            File.WriteAllText(path + ".new", JsonSerializer.Serialize(this));
            File.Move(path + ".new", path, true);
            Loaded = true;
            Failed = false;
        }
        catch { Failed = true; }
    }
    public List<ResetChange> Timeline(int id, long now)
    {
        var result = new List<ResetChange>();
        Limit? previous = null;
        int? cards = null;
        var observed = Reads.Where(x => x.Owner == id && x.Reading.Stamp >= now - Journal.HistorySeconds && x.Reading.Stamp <= now)
            .GroupBy(x => x.Reading.Stamp).OrderBy(group => group.Key).Select(group => group.Last());
        foreach (var read in observed)
        {
            var q = read.Reading;
            if (previous != null)
            {
                bool sameProduct = q.Plan == previous.Plan && q.Minutes == previous.Minutes;
                if (!sameProduct)
                    cards = null;
                bool cycle = sameProduct && !previous.Same(q);
                // A correction of the projected reset is not a new quota grant.
                // Only infer an early reset if the new period began between observations.
                bool early = cycle && q.Stamp < previous.Reset - 30 && q.Reset > previous.Reset + 30
                    && q.Start >= previous.Stamp - 30 && q.Start <= q.Stamp;
                if (cycle || q.Cards != null && cards != null && q.Cards != cards)
                    result.Add(new(id, q.Stamp, previous.Reset, q.Reset, cards, q.Cards, early, cycle));
            }
            previous = q;
            cards = q.Cards ?? cards;
        }
        result.Reverse();
        return result;
    }
}
internal sealed record Pace(double TokensPerMinute, decimal CostPerHour, double? QuotaPerHour, long? SecondsLeft, long? TokensLeft, string Hint)
{
    [JsonIgnore] public Totals Measured { get; init; } = new();
}
internal sealed record YieldSample(double Delta, long Tokens, decimal Usd, long Calls, long Unpriced, double? Hit, double FastShare, double LongShare, string Model, long Since, long End)
{
    public double TokenUnit => Delta > 0 ? Tokens / Delta : 0;
    public decimal? UsdUnit => Delta is >= 0.000001 and <= 100 && Unpriced == 0 ? Usd / (decimal)Delta : null;
    public bool Reliable => Delta + 1e-9 >= 3 && Delta <= 100 && Calls >= 8 && Tokens > 0 && End - Since >= 120;
}
internal static class PaceMath
{
    // Ignore a one-point wobble in rounded snapshots. A larger drop in cumulative
    // use starts a new comparable segment. The raw display curve remains unchanged.
    public static long ComparableStart(IEnumerable<Limit> ordered, Limit q, long since)
    {
        long start = Math.Max(q.Start, since);
        double high = 0;
        foreach (var x in ordered)
        {
            if (x.Stamp < start || x.Stamp >= q.Stamp || !AccountLedger.Same(q, x))
                continue;
            if (high - x.Used > 1 + 1e-9)
            {
                start = x.Stamp;
                high = 0;
            }
            high = Math.Max(high, x.Used);
        }
        return high - q.Used > 1 + 1e-9 ? q.Stamp : start;
    }

    public static (double? rate, long? seconds) Slope(List<Limit> trail, Limit q, long now, int minutes, long floor = 0)
    {
        if (minutes <= 0 || q.Reset <= now || q.Stamp > now || q.Stamp < now - 600 || q.Stamp < Math.Max(q.Start, floor))
            return (null, null);
        if (q.Left <= 0)
            return (null, 0);
        long since = ComparableStart(trail, q, Math.Max(floor, now - minutes * 60L));
        var anchor = trail.FirstOrDefault(x => x.Stamp >= since && x.Stamp <= q.Stamp - 300 && AccountLedger.Same(x, q));
        if (anchor == null)
            return (null, null);
        double loss = q.Used - anchor.Used;
        if (loss < 0)
            return (null, null);
        if (loss == 0)
            return (0, null);
        double rate = loss * 3600 / (q.Stamp - anchor.Stamp);
        if (rate <= 0 || !double.IsFinite(rate))
            return (null, null);
        if (loss + 1e-9 < 1)
            return (rate, null);
        // Estimate from the observation time. Repainting must not push the ETA forward.
        long seconds = (long)Math.Ceiling(q.Left * 3600 / rate) - (now - q.Stamp);
        return (rate, seconds > 0 ? seconds : null);
    }

    public static (Totals totals, long seconds) Activity(IEnumerable<Entry> rows, Tariff tariff, Limit q, long now, int minutes, long floor = 0)
    {
        long from = Math.Max(Math.Max(q.Start, floor), now - minutes * 60L + 1);
        var window = rows.Where(x => x.Time >= from && x.Time <= now && x.Time < q.Reset &&
            x.Meter is { } meter && meter.Stamp >= from && meter.Stamp <= now && meter.Stamp < q.Reset && q.Same(meter)).ToList();
        return (Totals.Sum(window, tariff, now, 0), Math.Max(1, now - from + 1));
    }

    public static List<Limit> Curve(IEnumerable<Limit> limits, Limit q)
    {
        var points = new List<Limit>();
        foreach (var x in limits.Append(q).Where(x => AccountLedger.Same(q, x) && x.Stamp >= q.Start - 30 && x.Stamp <= q.Stamp && x.Stamp < q.Reset)
            .OrderBy(x => x.Stamp))
        {
            if (points.Count > 0 && points[^1].Stamp == x.Stamp)
                points[^1] = x;
            else
                points.Add(x);
        }
        // Avoid drawing a line for every request at the same percentage.
        var reduced = new List<Limit>();
        for (int i = 0; i < points.Count; i++)
        {
            if (i > 0 && i < points.Count - 1 && points[i].Used == points[i - 1].Used && points[i].Used == points[i + 1].Used
               && points[i].Stamp - reduced[^1].Stamp < 60)
                continue;
            reduced.Add(points[i]);
        }
        return reduced;
    }
    public static long? Remaining(Limit q, YieldSample x, long now)
    {
        if (q.Reset <= now)
            return null;
        if (q.Left <= 0)
            return 0;
        if (!x.Reliable)
            return null;
        var amount = x.TokenUnit * q.Left;
        return amount > 0 && amount < long.MaxValue ? (long)Math.Round(amount) : null;
    }
}
public partial class Dashboard
{
    MeterArchive archive;
    sealed record ReportSource(Journal Book, long Revision, long Minute, List<Entry> Rows);
    ReportSource? reportSource;
    ReportSource ReportSnapshot(long now)
    {
        if (reportSource == null || reportSource.Book != book || reportSource.Minute != now / 60 || reportSource.Revision != book.Revision)
        {
            var snapshot = book.Capture(now);
            reportSource = new(book, snapshot.Revision, now / 60, snapshot.Rows);
        }
        return reportSource;
    }
    List<Entry> ReportRows() => ReportSnapshot(Now).Rows;
    readonly Dictionary<(string, int, long), (Limit source, List<Limit> curve, YieldSample whole, YieldSample recent)> samples = new();
    void DataChanged()
    {
        samples.Clear();
        todaySource = null;
    }
    void UpdateFeatures(bool changed)
    {
        if (changed)
            DataChanged();
        if (!ready || closing)
            return;
        windows = book.Windows(Now, AwaitingPrimary ? null : Active());
        SyncJobs();
        SyncMonths();
        CheckSurges();
    }
    internal static YieldSample Sample(List<Entry> rows, List<Limit> curve, Limit end, Tariff tariff, int points, long floor = 0)
    {
        long since = PaceMath.ComparableStart(curve, end, Math.Max(floor, end.Start));
        var first = curve.FirstOrDefault(x => x.Stamp >= since && x.Stamp <= end.Stamp &&
            AccountLedger.Same(end, x) && x.Used >= end.Used - points) ?? end;
        double delta = end.Used - first.Used;
        var slice = rows.Where(x => x.Time > first.Stamp && x.Time <= end.Stamp && x.Meter is { } meter && end.Same(meter) &&
            meter.Stamp > first.Stamp && meter.Stamp <= end.Stamp).ToList();
        var totals = Totals.Sum(slice, tariff, end.Stamp, 0);
        var model = slice.GroupBy(x => x.Model).OrderByDescending(g => g.Sum(x => (long)x.Total)).FirstOrDefault()?.Key ?? "—";
        return new(delta, totals.All, totals.Cash, totals.Calls, totals.Unpriced, totals.Hit,
           100.0 * totals.Fast / Math.Max(1, totals.Calls), 100.0 * totals.LongCount / Math.Max(1, totals.Calls), model, first.Stamp, end.Stamp);
    }
    (Limit source, List<Limit> curve, YieldSample whole, YieldSample recent) ReadSamples(Limit q)
    {
        var key = (q.Plan, q.Minutes, q.Reset);
        if (samples.TryGetValue(key, out var stored) && stored.source == q)
            return stored;
        bool current = SameView(q, Active());
        var rows = current && currentForRows?.Reset == q.Reset && currentForRows.Same(q) ? currentRows : book.Collect(q, Now);
        var links = accounts.Matches(q);
        var trail = rows.Where(x => x.Meter != null).Select(x => x.Meter! with { Plan = q.Plan, Reset = q.Reset });
        if (links.Count == 1)
            trail = trail.Concat(archive.Reads.Where(x => x.Owner == links[0].Owner && AccountLedger.Same(q, x.Reading)).Select(x => x.Reading));
        var curve = PaceMath.Curve(trail, q);
        var floor = current ? surgeFloor : 0;
        var full = Sample(rows, curve, q, tariff, 100, floor);
        var recent = full.Delta > 15 ? Sample(rows, curve, q, tariff, 15, floor) : full;
        if (!recent.Reliable)
            recent = full;
        return samples[key] = (q, curve, full, recent);
    }
    List<Limit> QuotaTrail(Limit q) => ReadSamples(q).curve;
    long? EstimateTokens(Limit q, Totals sum)
    {
        if (accounts.Conflict(q) || sum.Calls < 8)
            return null;
        return PaceMath.Remaining(q, ReadSamples(q).recent, Now);
    }
    decimal? EstimateValue(Limit q, Totals sum)
    {
        if (q.Reset <= Now || accounts.Conflict(q) || sum.Calls < 8)
            return null;
        var r = ReadSamples(q).recent;
        return r.Reliable ? r.UsdUnit * (decimal)q.Left : null;
    }
    List<Entry>? todaySource;
    Totals dailyActive = new();
    long todayRevision;
    int todayOwner; DateTime todayDate;
    Totals ConfirmedToday()
    {
        if (accounts.Revision != todayRevision || currentRows != todaySource || todayOwner != accountId || todayDate != DateTime.Today)
        {
            todayRevision = accounts.Revision;
            todayOwner = accountId;
            todaySource = currentRows;
            todayDate = DateTime.Today;
            dailyActive = ActiveToday(Now);
        }
        return dailyActive;
    }
    internal static string PaceCost(Pace p) =>
        p.Measured.Calls > 0 && p.Measured.Calls == p.Measured.Unpriced ? "—" :
        USD(p.CostPerHour) + (p.Measured.Unpriced > 0 ? "*" : "");
    Pace CurrentPace() => WindowPace(15);
    Pace WindowPace(int minutes)
    {
        long now = Now;
        var q = Active();
        if (q == null || accountOverlap || !ready)
            return new(0, 0, null, null, null, T("等待当前账号的额度与本机记录", "Waiting for quota and local activity"));
        var s = ReadSamples(q);
        var (t, elapsed) = PaceMath.Activity(currentRows, tariff, q, now, minutes, surgeFloor);
        var rate = PaceMath.Slope(s.curve, q, now, minutes, surgeFloor);
        long? tokens = EstimateTokens(q, currentSum);
        string hint = tokens == null ? T("需至少 8 笔请求及对应快照都在观察期内，持续 2 分钟且额度变化达 3 个百分点", "Needs 8 requests and their readings within the same interval, spanning 2 minutes and a 3-point change") : T($"按最近 {s.recent.Delta:0.#} 个百分点内的本机用量估算", $"Based on local usage during the last {s.recent.Delta:0.#} percentage points of quota use");
        if (tokens != null && s.recent.Delta < 10)
            hint += T("，样本较少", ", with limited data");
        if (elapsed < minutes * 60L)
            hint += T($"。本次连续观察 {elapsed} 秒，速度按实际时长折算", $". Rates use {elapsed} seconds of continuous observation");
        if (t.Unpriced > 0)
            hint += t.Calls == t.Unpriced ? T("。本时段请求均未定价", ". No requests in this range have prices") :
                T("。* 未计入缺少价格的请求", ". * Excludes unpriced requests");
        bool stale = fallback || fetchFailed || q.Stamp < now - 600 || q.Stamp > now;
        return new(t.All * 60.0 / elapsed, t.Cash * 3600m / elapsed, stale ? null : rate.rate,
            stale ? null : rate.seconds, stale ? null : tokens,
            stale ? T("快照过旧或同步未完成，暂停预测", "Forecast paused until a fresh sync") : hint)
        {
            Measured = t
        };
    }
}
