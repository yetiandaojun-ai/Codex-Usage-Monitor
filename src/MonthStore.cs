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
    sealed record Archive(int Version, List<Day> Days, string? Zone = null, long From = 0, long Through = 0,
        long Revision = 0, bool Isolated = false);

    // Published objects are never mutated. The UI pins one view for both the cards and the table.
    internal sealed record View(List<MonthData> Months, Dictionary<string, IReadOnlyList<Limit>> Closing, string Warning)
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

    // Store the last observation for each period, not a sum of cumulative readings.
    // A blank plan can only attach to an unambiguous period.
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
                if (match >= 0 && sample.Plan.Length == 0)
                {
                    match = -2;
                    break;
                }
                if (match < 0 || Math.Abs(periods[i].Reset - sample.Reset) < Math.Abs(periods[match].Reset - sample.Reset))
                    match = i;
            }
            if (match == -2)
                continue;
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
        foreach (var g in archive.Days.GroupBy(d => d.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .OrderByDescending(g => g.Key, StringComparer.Ordinal))
        {
            var snapshots = Latest(g.SelectMany(d => d.Periods));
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
        return new(result, closing, warning.Trim());
    }

    public void Update(List<Entry> rows, Tariff prices, long now) =>
        Update(rows, prices, now, Array.Empty<Limit>(), 0, 0);

    public void Update(List<Entry> rows, Tariff prices, long now, IEnumerable<Limit> readings, int faults = 0,
        long revision = 0, bool covered = true)
    {
        lock (gate)
        {
            // Revisions restart with the journal. Compare only within this process.
            if (revision > 0 && revision < acceptedRevision)
                return;
            if (faults != 0 || now < data.Through || !covered && data.Days.Any(d => d.Calls > 0))
            {
                // Neither a partial scan nor a clock rollback can authorize withdrawals.
                published = Summarize(data, T("扫描不完整或时钟回退，已保留上次月报，等待复核。",
                    "Incomplete scan or clock rollback. Keeping the previous report until rechecked."));
                return;
            }
            var today = Date(now);
            var oldest = new DateOnly(today.Year, today.Month, 1).AddMonths(-23);
            long from = now - Journal.HistorySeconds;
            var edge = Date(from);
            bool clipped = Date(from - 1) == edge;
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
                if (partial && days.TryGetValue(date, out var prior))
                {
                    days[date] = prior with
                    {
                        Partial = true,
                        Periods = Latest(prior.Periods.Concat(observed[date]))
                    };
                    continue;
                }
                var group = calls[date].ToList();
                var meters = Latest(observed[date]);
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
            var next = new Archive(2, days.Values.OrderBy(d => d.Date).ToList(), zone.Id, from, now, revision, data.Isolated);
            var view = Summarize(next);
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
                    view = Summarize(next, T("未能保存月报归档。本次统计仍可查看。", "Could not save the monthly archive. Current totals are still available."));
                }
            }
            data = next;
            acceptedRevision = Math.Max(acceptedRevision, revision);
            published = view;
        }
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
    bool monthError;
    string MonthWarning => monthError || fetchFailed
        ? T("月报刷新失败，已保留上次结果。", "Refresh failed. Keeping the previous report.")
        : monthView?.Warning ?? (monthWork != null ? T("正在汇总月报…", "Preparing monthly report…") : "");

    // Only the dispatcher schedules work. At most one writer may hold the archive.
    // Navigation uses the last published view and never waits for grouping or I/O.
    void SyncMonths(bool force = false)
    {
        if (!ready || fetchFailed)
            return;
        long now = Now;
        var latestRead = archive.Reads.LastOrDefault();
        if (!force && (monthWork != null || now >= monthReadAt && now - monthReadAt < 120 &&
            monthRevision == book.Revision && ReferenceEquals(monthRates, tariff) && ReferenceEquals(monthLatest, latestRead) &&
            monthLive == live))
            return;
        var rates = monthRates = tariff;
        var journal = book;
        monthRevision = journal.Revision;
        monthReadAt = now;
        monthLatest = latestRead;
        var server = archive.Reads.ToArray();
        var current = monthLive = live;
        var destination = monthStore;
        string? path = IsSample ? null : Path.Combine(Paths.Local, "months-v1.json");
        MonthStore Refresh()
        {
            var store = destination ?? new MonthStore(path);
            var scan = journal.Capture(now);
            var meters = scan.Readings.Concat(server.Select(r => r.Reading));
            if (current != null)
                meters = meters.Append(current);
            // At startup a missing log root has no published scan. It is not evidence of a withdrawal.
            store.Update(scan.Rows, rates, now, meters, scan.Faults, scan.Revision, covered: scan.Revision > 0);
            return store;
        }

        if (preview != null)
        {
            monthStore = Refresh();
            monthView = monthStore.Snapshot;
            return;
        }
        if (force)
        {
            // Closed only. Drain the worker before the journal is disposed.
            try
            {
                if (monthWork != null)
                    destination = monthWork.GetAwaiter().GetResult();
                Refresh();
            }
            catch (Exception) { monthError = true; }
            return;
        }
        monthWork = Task.Run(Refresh);
        _ = PublishMonths(monthWork);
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
