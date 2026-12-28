using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace UsageDesk;

internal sealed record MonthData(string Month, long Calls, long Tokens, long Cached, long Inputs, long Outputs,
    decimal Cost, long Unpriced, int Days, long First, long Last, int Periods, double Used)
{
    // Resolve dates with the archive calendar even after a move across time zones.
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public bool MixedRates
    {
        get; init;
    }
    public bool Partial
    {
        get; init;
    }
}

// No request, title, project, account, credit balance or authentication data is stored.
internal sealed class MonthStore
{
    internal sealed record Day(DateOnly Date, long Calls, long Cached, long Inputs, long Outputs,
        decimal Cost, long Unpriced, long First, long Last, List<Limit> Periods, string? Prices = null, bool Partial = false);
    // Only roots that contributed data can block a later withdrawal. No paths or account IDs.
    // Null indicates that an older writer did not record where its data came from.
    sealed record Archive(int Version, List<Day> Days, string? Zone = null, long From = 0, long Through = 0,
        long Revision = 0, bool Isolated = false, int? ActiveRoots = null, long TrailThrough = 0, long TrailGapThrough = 0);
    readonly record struct Coverage(int Roots, int ActiveRoots, long TrailFrom, long TrailThrough, bool TrailLoaded, bool TrailFailed);

    // Published objects are never mutated. The UI pins one view for both the cards and the table.
    internal sealed record View(List<MonthData> Months, Dictionary<string, IReadOnlyList<Limit>> Closing, string Warning,
        long Revision = 0)
    {
        public IReadOnlyList<Limit> Readings(string month) =>
            Closing.TryGetValue(month, out var readings) ? readings : Array.Empty<Limit>();
    }
    volatile View published = new(new(), new(), "");
    internal View Snapshot => published;
    public string Warning => published.Warning;
    public List<MonthData> Months => published.Months;
    internal IReadOnlyList<Limit> Readings(string month) => published.Readings(month);

    readonly object gate = new();
    readonly string? file;
    readonly bool invalid;
    internal bool CanImport => !invalid;
    readonly TimeZoneInfo zone;
    Archive data;
    string? lastJson;
    bool migrating;
    long acceptedRevision;
    DateOnly Date(long stamp) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(stamp), zone).DateTime);

    static bool ValidReading(Limit q) => q is
    {
        Plan: not null, Reset: > 0 and < 20000000000L,
        Minutes: > 0, Stamp: > 0 and < 20000000000L, Used: >= 0 and <= 100
    };
    static bool Valid(Day d) => d.Date.Year >= 1970 && d.Calls is >= 0 and <= int.MaxValue && d.Cached >= 0 && d.Inputs >= d.Cached &&
        d.Outputs >= 0 && d.Inputs < 10000000000000000L && d.Outputs < 10000000000000000L && d.Cost is >= 0 and < 10000000000000000000m &&
        d.Unpriced >= 0 && d.Unpriced <= d.Calls && d.Last < 20000000000L && d.Periods != null &&
        (d.Calls == 0 ? d.First == 0 && d.Last == 0 && d.Inputs == 0 && d.Outputs == 0 && d.Cost == 0 && d.Periods.Count > 0 :
            d.First > 0 && d.Last >= d.First) && d.Periods.All(q => ValidReading(q) && q.Cards == null);

    public MonthStore(string? file, TimeZoneInfo? calendar = null)
    {
        this.file = file;
        zone = calendar ?? TimeZoneInfo.Local;
        data = new(2, new(), zone.Id);
        if (file == null || !File.Exists(file))
            return;
        try
        {
            var input = File.ReadAllText(file);
            var archive = JsonSerializer.Deserialize<Archive>(input);
            if (archive is not { Version: 1 or 2, Days: not null } || archive.Days.Count > 750 ||
                archive.ActiveRoots is < 0 or > 3 || archive.TrailThrough < 0 || archive.TrailThrough > archive.Through ||
                archive.TrailGapThrough < 0 || archive.TrailGapThrough > archive.TrailThrough ||
                archive.Days.Any(d => !Valid(d)) || archive.Days.DistinctBy(d => d.Date).Count() != archive.Days.Count)
                throw new InvalidDataException();
            migrating = archive.Version == 1;
            if (!migrating)
                zone = TimeZoneInfo.FindSystemTimeZoneById(archive.Zone ?? throw new InvalidDataException());

            // v1 used the machine calendar but never saved its ID. Keep provable days only.
            // An incompatible day remains recoverable in the untouched original backup.
            var kept = archive.Days.Where(d => (d.Calls == 0 || Date(d.First) == d.Date && Date(d.Last) == d.Date) &&
                d.Periods.All(q => Date(q.Stamp) == d.Date)).ToList();
            bool mismatched = kept.Count != archive.Days.Count;
            if (!migrating && mismatched)
                throw new InvalidDataException();
            data = archive with
            {
                Version = 2,
                Zone = zone.Id,
                Days = kept,
                Revision = 0, // Disk revisions belong to a different journal instance.
                Isolated = archive.Isolated || mismatched
            };
            published = Summarize(data);
            lastJson = input;
        }
        catch (Exception)
        {
            invalid = true;
            data = new(2, new(), zone.Id);
            published = Summarize(data);
        }
    }

    // Preserve the raw plan and reset in the daily archive. Resolving an unnamed reading
    // against one day alone could silently discard another plan across midnight.
    static List<Limit> Observations(IEnumerable<Limit> meters) =>
        meters.GroupBy(q => (q.Plan, q.Minutes, q.Reset))
            .Select(g => g.MaxBy(q => (q.Stamp, q.Used))! with { Cards = null }).ToList();

    // Resolve unnamed readings against all raw candidates, including other months and
    // the retained portion of a clipped day. Keep ambiguous values on disk for rechecks.
    static List<Limit> ResolvePeriods(List<Day> days, out int pending)
    {
        var named = days.SelectMany(d => d.Periods).Where(q => q.Plan.Length != 0)
            .DistinctBy(q => (q.Plan, q.Minutes, q.Reset)).ToLookup(q => (q.Minutes, q.Reset / 60));
        var resolved = new List<Limit>();
        pending = 0;
        foreach (var q in days.SelectMany(d => d.Periods))
        {
            if (q.Plan.Length != 0)
            {
                resolved.Add(q);
                continue;
            }
            // Same() allows 30 seconds of drift in either direction.
            var matches = named[(q.Minutes, (q.Reset - 30) / 60)]
                .Concat(named[(q.Minutes, (q.Reset + 30) / 60)]).Where(q.Same).OrderBy(x => x.Reset).ToList();
            if (matches.Count == 0)
                resolved.Add(q); // Legacy logs without any named plan retain their anonymous cycle.
            else if (matches.All(matches[0].Same))
            {
                var owner = matches.MinBy(x => Math.Abs(x.Reset - q.Reset))!;
                resolved.Add(q with
                {
                    Plan = owner.Plan,
                    Reset = owner.Reset
                });
            }
            else
                pending++;
        }
        return resolved;
    }

    // Keep the last observation per cycle within a month, not a sum of cumulative readings.
    static List<Limit> Latest(IEnumerable<Limit> meters)
    {
        var exact = meters.GroupBy(q => (q.Plan, q.Minutes, q.Reset))
            .OrderBy(g => g.Key.Plan.Length == 0).ThenByDescending(g => g.Count()).ThenBy(g => g.Key.Reset);
        var periods = new List<Limit>();
        foreach (var g in exact)
        {
            var sample = g.MaxBy(q => (q.Stamp, q.Used))!;
            int match = -1;
            for (int i = 0; i < periods.Count; i++)
            {
                if (!periods[i].Same(sample))
                    continue;
                if (match < 0 || Math.Abs(periods[i].Reset - sample.Reset) < Math.Abs(periods[match].Reset - sample.Reset))
                    match = i;
            }
            if (match < 0)
            {
                periods.Add(sample with
                {
                    Cards = null
                });
                continue;
            }
            var found = periods[match];
            if (sample.Stamp > found.Stamp || sample.Stamp == found.Stamp && sample.Used > found.Used)
                periods[match] = found with
                {
                    Used = sample.Used,
                    Stamp = sample.Stamp
                };
        }
        return periods;
    }
    View Summarize(Archive archive, string warning = "")
    {
        var closing = new Dictionary<string, IReadOnlyList<Limit>>(StringComparer.Ordinal);
        var result = new List<MonthData>();
        string Month(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var resolved = ResolvePeriods(archive.Days, out var pending).ToLookup(q => Month(Date(q.Stamp)));
        foreach (var g in archive.Days.GroupBy(d => Month(d.Date))
            .OrderByDescending(g => g.Key, StringComparer.Ordinal))
        {
            var snapshots = Latest(resolved[g.Key]);
            closing[g.Key] = snapshots;
            long input = g.Sum(d => d.Inputs), output = g.Sum(d => d.Outputs);
            var active = g.Where(d => d.Calls > 0).ToList();
            result.Add(new MonthData(g.Key, g.Sum(d => d.Calls), input + output, g.Sum(d => d.Cached), input, output,
                g.Sum(d => d.Cost), g.Sum(d => d.Unpriced), active.Count, active.Count == 0 ? 0 : active.Min(d => d.First),
                g.Max(d => d.Last), snapshots.Count, snapshots.Sum(q => q.Used))
            {
                Zone = zone,
                MixedRates = active.Select(d => d.Prices).Distinct().Skip(1).Any(),
                Partial = g.Any(d => d.Partial)
            });
        }
        if (invalid)
            warning += T(" 月报归档读取失败，已保留原文件。仅显示本次可读取的用量。", " Archive unreadable and left untouched. Showing available records only.");
        if (archive.Isolated)
            warning += T(" 旧档中有日期与归档时区不符，已隔离并保留原件。", " Incompatible dates were isolated. The original archive was preserved.");
        if (pending > 0)
            warning += T($" 归档中有 {pending} 条无套餐的额度快照归属待确认，未计入周期均值。",
                $" {pending} quota snapshots have ambiguous plan links and are excluded from the average.");
        return new(result, closing, warning.Trim(), archive.Revision);
    }

    public void Update(List<Entry> rows, Tariff prices, long now) =>
        Update(rows, prices, now, Array.Empty<Limit>(), 0, 0);

    public void Update(List<Entry> rows, Tariff prices, long now, IEnumerable<Limit> readings, int faults = 0,
        long revision = 0, bool covered = true) =>
        Refresh(rows, prices, now, readings, faults, revision, covered, null);

    internal void UpdateFromScan((long Revision, int Faults, List<Entry> Rows, List<Limit> Readings, int Roots, int ActiveRoots) scan,
        Tariff prices, long now, IReadOnlyCollection<MeterRead>? server = null, bool trailFailed = false,
        bool trailLoaded = false, Limit? current = null)
    {
        var trail = (server ?? Array.Empty<MeterRead>()).Select(r => r.Reading)
            .Where(q => ValidReading(q) && q.Stamp >= now - Journal.HistorySeconds && q.Stamp <= now).ToList();
        var meters = scan.Readings.Concat(trail);
        if (current != null)
            meters = meters.Append(current);
        var sources = new Coverage(scan.Roots, scan.ActiveRoots,
            trail.Count == 0 ? 0 : trail.Min(q => q.Stamp), trail.Count == 0 ? 0 : trail.Max(q => q.Stamp),
            trailLoaded || trail.Count > 0, trailFailed);
        Refresh(scan.Rows, prices, now, meters, scan.Faults, scan.Revision, scan.Revision > 0, sources);
    }

    void Refresh(List<Entry> rows, Tariff prices, long now, IEnumerable<Limit> readings, int faults,
        long revision, bool covered, Coverage? sources)
    {
        lock (gate)
        {
            // Revisions restart with the journal. Compare only within this process.
            if (revision > 0 && revision < acceptedRevision)
                return;
            long from = now - Journal.HistorySeconds;
            bool missingRoot = sources is { } scan && data.Through >= from && data.ActiveRoots is int required &&
                (required & ~scan.Roots) != 0;
            // A fresh journal with no roots has revision zero. If the saved report
            // used no logs, or all its logs are outside the correction window, a
            // server-only refresh is still possible. Unmarked archives are checked below.
            bool noScan = !covered && data.Days.Count > 0 && sources is not { Roots: 0 };
            if (faults != 0 || now < data.Through || missingRoot || noScan)
            {
                // Neither a partial scan nor a clock rollback can authorize withdrawals.
                published = Summarize(data, missingRoot ?
                    T("此前有数据的日志目录暂不可用，已保留上次月报。", "A previous log folder is unavailable. Keeping the last report.") :
                    T("扫描不完整或时钟回退，已保留上次月报，等待复核。",
                        "Incomplete scan or clock rollback. Keeping the previous report until rechecked."));
                return;
            }
            var today = Date(now);
            var oldest = new DateOnly(today.Year, today.Month, 1).AddMonths(-23);
            var edge = Date(from);
            bool clipped = Date(from - 1) == edge;
            // An unavailable quota trail must not rewind previously observed values to an
            // earlier local reading. Complete request totals can still be reconciled.
            bool keepMeters = sources is { } s && (s.TrailFailed ||
                !s.TrailLoaded && data.TrailThrough > 0 && data.TrailThrough >= from);
            // The first poll can recreate a missing file before this worker even starts.
            // A disjoint newer trail proves coverage of its own readings only. Carry the
            // missing prefix through restarts until it is restored, explicitly cleared
            // by a valid empty archive, or outside the rolling correction window.
            long gap = data.TrailGapThrough;
            if (!keepMeters)
            {
                long start = sources?.TrailFrom ?? 0;
                if (start > data.TrailThrough)
                    gap = data.TrailThrough;
                if (start <= gap || gap < from)
                    gap = 0;
            }
            var days = data.Days.Where(d => d.Date >= oldest).ToDictionary(d => d.Date);
            var calls = rows.Where(r => r.Time >= from && r.Time <= now).ToLookup(r => Date(r.Time));
            // Attach readings by observation time even when there is no request that day.
            var observed = readings.Concat(rows.Where(r => r.Time <= now).Select(r => r.Meter).OfType<Limit>())
                .Where(q => ValidReading(q) && q.Stamp >= from && q.Stamp <= now).ToLookup(q => Date(q.Stamp));
            // CNY is a display conversion. Only USD pricing changes distinguish rate cards.
            string rates = Json.Hash(JsonSerializer.Serialize(new
            {
                prices.LongThreshold,
                Models = prices.Models.OrderBy(x => x.Key, StringComparer.Ordinal)
            }));
            // Traverse the covered calendar, including dates absent from the new row set.
            for (var date = edge; date <= today; date = date.AddDays(1))
            {
                bool partial = clipped && date == edge;
                days.TryGetValue(date, out var prior);
                IEnumerable<Limit> incoming = observed[date];
                if (prior != null && (partial || gap > 0))
                    incoming = prior.Periods.Where(q => partial || q.Stamp <= gap).Concat(incoming);
                var meters = keepMeters && prior is { Periods.Count: > 0 } ? prior.Periods : Observations(incoming);
                if (partial && prior != null)
                {
                    days[date] = prior with
                    {
                        Partial = true,
                        Periods = meters
                    };
                    continue;
                }
                var group = calls[date].ToList();
                if (group.Count == 0 && meters.Count == 0)
                {
                    days.Remove(date);
                    continue;
                }
                var totals = Totals.Sum(group, prices, now, 0);
                days[date] = new(date, totals.Calls, totals.Cache, totals.Input, totals.Output, totals.Cash,
                    totals.Unpriced, group.Count == 0 ? 0 : group.Min(r => r.Time), group.Count == 0 ? 0 : group.Max(r => r.Time),
                    meters, group.Count == 0 ? null : rates, partial);
            }
            // Older archives have no source markers. Do not bootstrap the markers from
            // a reduced scan if a missing root or quota file could explain the loss.
            if (sources is { } input && data.ActiveRoots == null && data.Days.Any(d =>
                d.Date >= edge && d.Date <= today && LostCoverage(d, days.GetValueOrDefault(d.Date), input)))
            {
                published = Summarize(data, T("旧月报的部分来源无法核实，已保留上次结果。",
                    "Some sources of the older report could not be verified. Keeping the previous report."));
                return;
            }
            var next = new Archive(2, days.Values.OrderBy(d => d.Date).ToList(), zone.Id, from, now, revision,
                data.Isolated, sources?.ActiveRoots, keepMeters ? data.TrailThrough : sources?.TrailThrough ?? 0, gap);
            string warning = keepMeters || gap > 0 ? T("额度轨迹暂不完整，已保留原有额度快照。",
                "Quota history incomplete. Keeping earlier quota readings.") : "";
            var view = Summarize(next, warning);
            if (!invalid && file != null)
            {
                try
                {
                    var output = JsonSerializer.Serialize(next);
                    if (output != lastJson)
                    {
                        if (migrating)
                        {
                            string backup = file + ".v1.bak";
                            if (!File.Exists(backup))
                                File.Copy(file, backup);
                            if (File.ReadAllText(backup) != lastJson)
                                throw new InvalidDataException();
                        }
                        File.WriteAllText(file + ".new", output);
                        File.Move(file + ".new", file, true);
                        lastJson = output;
                        migrating = false;
                    }
                }
                catch (Exception)
                {
                    view = Summarize(next, warning + T(" 未能保存月报归档。本次统计仍可查看。", " Could not save the monthly archive. Current totals are still available."));
                }
            }
            data = next;
            acceptedRevision = Math.Max(acceptedRevision, revision);
            published = view;
        }
    }

    static bool LostCoverage(Day prior, Day? next, Coverage input)
    {
        if (input.Roots != 3 && (prior.Calls > (next?.Calls ?? 0) || prior.Inputs > (next?.Inputs ?? 0) ||
            prior.Outputs > (next?.Outputs ?? 0)))
            return true;
        return (input.Roots != 3 || !input.TrailLoaded) && prior.Periods.Any(old =>
            next == null || !next.Periods.Any(q => q.Same(old) && q.Stamp >= old.Stamp));
    }
}

public partial class Dashboard
{
    MonthStore? monthStore;
    MonthStore.View? monthView;
    Task<MonthStore>? monthWork;
    long monthReadAt, monthRevision;
    Tariff? monthRates;
    MeterRead? monthLatest;
    Limit? monthLive;
    bool monthError, monthTrailFailed, monthTrailLoaded;
    string MonthWarning => monthError || fetchFailed
        ? T("月报刷新失败，已保留上次结果。", "Refresh failed. Keeping the previous report.")
        : monthView?.Warning ?? (monthWork != null ? T("正在汇总月报…", "Preparing monthly report…") : "");

    // Only the dispatcher schedules work. At most one writer may hold the archive.
    // Navigation uses the last published view and never waits for grouping or I/O.
    void SyncMonths() => _ = QueueMonthRefresh(false);
    Task GetFinalMonthTask() => QueueMonthRefresh(true);
    Task QueueMonthRefresh(bool final)
    {
        var previous = monthWork;
        if (!ready || fetchFailed || final && IsSample)
            return previous ?? Task.CompletedTask;
        long now = Now;
        var latestRead = archive.Reads.LastOrDefault();
        if (!final && (previous != null || now >= monthReadAt && now - monthReadAt < 120 &&
            monthRevision == book.Revision && ReferenceEquals(monthRates, tariff) && ReferenceEquals(monthLatest, latestRead) &&
            monthTrailFailed == archive.Failed && monthTrailLoaded == archive.Loaded && monthLive == live))
            return previous ?? Task.CompletedTask;
        var rates = monthRates = tariff;
        var journal = book;
        monthRevision = journal.Revision;
        monthReadAt = now;
        monthLatest = latestRead;
        var server = archive.Reads.ToArray();
        bool failed = monthTrailFailed = archive.Failed;
        bool loaded = monthTrailLoaded = archive.Loaded;
        var current = monthLive = live;
        var destination = monthStore;
        string? path = IsSample ? null : Path.Combine(Paths.Local, "months-v1.json");
        MonthStore Refresh()
        {
            var store = destination ?? new MonthStore(path);
            store.UpdateFromScan(journal.Capture(now), rates, now, server, failed, loaded, current);
            return store;
        }

        if (preview != null)
        {
            monthStore = Refresh();
            monthView = monthStore.Snapshot;
            return Task.CompletedTask;
        }
        if (final)
        {
            // Closing waits on this chain with a shared timeout. No dispatcher callback,
            // filesystem watcher or open journal handle is needed by Capture().
            return Task.Run(async () =>
            {
                if (previous != null)
                {
                    try
                    {
                        destination = await previous.ConfigureAwait(false);
                    }
                    catch (Exception) { /* PublishMonths reports the failure. Retry the final scan. */ }
                }
                Refresh();
            });
        }
        var work = monthWork = Task.Run(Refresh);
        _ = PublishMonths(work);
        return work;
    }

    async Task PublishMonths(Task<MonthStore> work)
    {
        try
        {
            monthStore = await work;
            monthView = monthStore.Snapshot;
            monthError = false;
        }
        catch (Exception) { monthError = true; }
        finally { monthWork = null; }
        if (closing)
            return;
        // An intervening scan or poll only queues one follow-up, using the newest view.
        SyncMonths();
        if (page == 8 && reportMode == 2 && !mini)
            Render();
    }

    List<MonthData> MonthHistory()
    {
        SyncMonths();
        return monthView?.Months.ToList() ?? new List<MonthData>();
    }
}
