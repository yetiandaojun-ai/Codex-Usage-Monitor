using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace UsageDesk;

internal sealed record MonthData(string Month, long Calls, long Tokens, long Cached, long Inputs, long Outputs,
    decimal Cost, long Unpriced, int Days, long First, long Last, int Periods, double Used);

// Daily aggregates let an earlier day survive the rolling journal cutoff. No
// request, title, project, account, credit balance or authentication data is stored.
internal sealed class MonthStore
{
    internal sealed record Day(DateOnly Date, long Calls, long Cached, long Inputs, long Outputs,
        decimal Cost, long Unpriced, long First, long Last, List<Limit> Periods);
    sealed record Archive(int Version, List<Day> Days);
    readonly Dictionary<DateOnly, Day> days = new();
    readonly Dictionary<string, IReadOnlyList<Limit>> closingReadings = new(StringComparer.Ordinal);
    internal IReadOnlyList<Limit> Readings(string month) =>
        closingReadings.TryGetValue(month, out var readings) ? readings : Array.Empty<Limit>();
    readonly string? file;
    readonly bool invalid;
    string? lastJson;
    enum ArchiveIssue
    {
        None, Read, Write
    }
    ArchiveIssue issue;
    public string Warning => issue switch
    {
        ArchiveIssue.Read => T("月报归档读取失败，已保留原文件。仅显示本次可读取的用量。", "The archive could not be read and was left untouched. Showing available records only."),
        ArchiveIssue.Write => T("未能保存月报归档。本次统计仍可查看。", "Could not save the monthly archive. Current totals are still available."),
        _ => ""
    };
    public List<MonthData> Months { get; private set; } = new();

    static bool Valid(Day d) => d.Date.Year >= 1970 && d.Calls > 0 && d.Calls <= int.MaxValue && d.Cached >= 0 && d.Inputs >= d.Cached &&
        d.Outputs >= 0 && d.Inputs < 10000000000000000L && d.Outputs < 10000000000000000L && d.Cost is >= 0 and < 10000000000000000000m &&
        d.Unpriced >= 0 && d.Unpriced <= d.Calls && d.First > 0 && d.Last >= d.First && d.Last < 20000000000L &&
        d.Periods != null && d.Periods.All(q => q.Plan != null && q.Reset is > 0 and < 20000000000L &&
            q.Minutes > 0 && q.Stamp is > 0 and < 20000000000L && q.Used is >= 0 and <= 100 && q.Cards == null);

    public MonthStore(string? file)
    {
        this.file = file;
        if (file == null || !File.Exists(file))
            return;
        try
        {
            var input = File.ReadAllText(file);
            var archive = JsonSerializer.Deserialize<Archive>(input);
            if (archive is not { Version: 1, Days: not null } || archive.Days.Count > 750)
                throw new InvalidDataException();
            foreach (var d in archive.Days)
            {
                if (!Valid(d) || !days.TryAdd(d.Date, d))
                    throw new InvalidDataException();
            }
            Months = Summarize();
            lastJson = input;
        }
        catch (Exception)
        {
            invalid = true;
            days.Clear();
            issue = ArchiveIssue.Read;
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
    List<MonthData> Summarize()
    {
        // The summary and account table share the same per-cycle observations.
        // A later month's live balance must not replace an earlier closing reading.
        closingReadings.Clear();
        var result = new List<MonthData>();
        foreach (var g in days.Values.GroupBy(d => d.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .OrderByDescending(g => g.Key, StringComparer.Ordinal))
        {
            var snapshots = Latest(g.SelectMany(d => d.Periods));
            closingReadings[g.Key] = snapshots;
            long input = g.Sum(d => d.Inputs), output = g.Sum(d => d.Outputs);
            result.Add(new MonthData(g.Key, g.Sum(d => d.Calls), input + output, g.Sum(d => d.Cached), input, output,
                g.Sum(d => d.Cost), g.Sum(d => d.Unpriced), g.Count(), g.Min(d => d.First), g.Max(d => d.Last),
                snapshots.Count, snapshots.Sum(q => q.Used)));
        }
        return result;
    }

    // The caller supplies one stable, de-duplicated snapshot of all local periods.
    public void Update(List<Entry> rows, Tariff prices, long now)
    {
        var today = DateOnly.FromDateTime(now.Local());
        var oldest = new DateOnly(today.Year, today.Month, 1).AddMonths(-23);
        var cutoff = now - Journal.HistorySeconds;
        foreach (var key in days.Keys.Where(k => k < oldest).ToArray())
            days.Remove(key);
        foreach (var group in rows.Where(r => r.Time >= cutoff && r.Time <= now)
            .GroupBy(r => DateOnly.FromDateTime(r.Time.Local())))
        {
            var date = group.Key;
            long first = group.Min(r => r.Time), last = group.Max(r => r.Time);
            if (days.TryGetValue(date, out var previous))
            {
                // Partial oldest days must never overwrite a full day already archived.
                if (previous.First < cutoff || previous.First < first || previous.Last > last ||
                    previous.Calls > group.Count())
                    continue;
            }
            var totals = Totals.Sum(group.ToList(), prices, now, 0);
            var meters = Latest(group.Select(r => r.Meter).OfType<Limit>()
                .Where(q =>
                {
                    if (q.Stamp > now)
                        return false;
                    var observed = q.Stamp.Local();
                    return observed.Year == date.Year && observed.Month == date.Month;
                }));
            days[date] = new(date, totals.Calls, totals.Cache, totals.Input, totals.Output, totals.Cash,
                totals.Unpriced, first, last, meters);
        }
        Months = Summarize();
        if (invalid || file == null)
            return;
        try
        {
            var output = JsonSerializer.Serialize(new Archive(1, days.Values.OrderBy(d => d.Date).ToList()));
            if (output != lastJson)
            {
                File.WriteAllText(file + ".new", output);
                File.Move(file + ".new", file, true);
                lastJson = output;
            }
            issue = ArchiveIssue.None;
        }
        catch (Exception) { issue = ArchiveIssue.Write; }
    }
}

public partial class Dashboard
{
    MonthStore? monthStore;
    Task? monthWork;
    long monthReadAt;
    List<Entry>? lastMonthBatch;
    Tariff? monthRates;
    string MonthWarning => monthStore?.Warning ?? "";
    void SyncMonths(bool force = false)
    {
        if (!ready || fetchFailed)
            return;
        long now = Now;
        if (!force && (monthWork?.IsCompleted == false ||
            (now >= monthReadAt && now - monthReadAt < 120 && ReferenceEquals(monthRates, tariff))))
            return;
        try
        {
            monthWork?.GetAwaiter().GetResult();
            var batch = ReportRows();
            var rates = tariff;
            var destination = monthStore ??= new MonthStore(!IsSample ? Path.Combine(Paths.Local, "months-v1.json") : null);
            lastMonthBatch = batch;
            monthReadAt = now;
            monthRates = rates;
            if (force || preview != null)
            {
                destination.Update(batch, rates, now);
                monthWork = null;
            }
            else
                monthWork = Task.Run(() => destination.Update(batch, rates, now));
        }
        catch (Exception)
        {
            lastMonthBatch = null;
            monthWork = null;
            monthReadAt = 0;
            if (preview != null)
                throw;
        }
    }
    List<MonthData> MonthHistory()
    {
        if (ready && !fetchFailed && (monthStore == null || Now - monthReadAt >= 20 || !ReferenceEquals(monthRates, tariff) || !ReferenceEquals(lastMonthBatch, ReportRows())))
            SyncMonths(true);
        if (monthWork != null)
        {
            try
            {
                monthWork.GetAwaiter().GetResult();
            }
            catch (Exception) { lastMonthBatch = null; monthReadAt = 0; if (preview != null) throw; }
            finally { monthWork = null; }
        }
        return monthStore?.Months.ToList() ?? new List<MonthData>();
    }
}
