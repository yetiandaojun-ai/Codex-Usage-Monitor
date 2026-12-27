using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
namespace UsageDesk;

// One local interval, [Start, End). Only a user-supplied label and aggregate
// statistics are archived. Never copy session names or project paths.
internal sealed record Measurement(long Start, long End, string Plan, long Reset, int Minutes, int Account = 0, string Id = "", string Label = "")
{
    public bool Matches(Limit? q) => q != null && q.Reset > 0 && Reset > 0 && Start > 0 && Start < Reset &&
        string.Equals(q.Plan, Plan, StringComparison.OrdinalIgnoreCase) &&
        Minutes == q.Minutes && Math.Abs(Reset - q.Reset) <= 30;
    public bool OwnedBy(int account, Limit? q, bool overlap) => !overlap && (Account == 0 || Account == account) && Matches(q);
    public long Until(long now) => Math.Min(Reset, End == 0 ? (now == long.MaxValue ? now : now + 1) : End);
    public bool Includes(long unix, long now) => unix >= Start && unix < Until(now);
    public Measurement Finish(long now) => this with { End = Math.Max(Start, Until(now)) };
    [JsonIgnore] public bool Running => End == 0;
    [JsonIgnore] public Limit Window => new(Reset, Minutes, 0, Plan, Start);
    [JsonIgnore] public string Title => string.IsNullOrWhiteSpace(Label) ? T("计量 ", "Task ") + Start.Local().ToString("MM/dd HH:mm:ss") : Label;
    public string Elapsed(long now)
    {
        long elapsed = Math.Max(0, Until(now) - Start);
        return $"{elapsed / 3600:00}:{elapsed / 60 % 60:00}:{elapsed % 60:00}";
    }
}
internal sealed record JobNumbers(long Calls, long Input, long Cache, long Output, long Unpriced, decimal Cash)
{
    [JsonIgnore] public long All => Input + Output;
    [JsonIgnore] public long Net => All - Cache;
    public static JobNumbers From(Totals t) => new(t.Calls, t.Input, t.Cache, t.Output, t.Unpriced, t.Cash);
}
internal sealed record JobResult(Measurement Meter, JobNumbers Values, string Reason, bool Incomplete = false)
{
    // Reason is persisted using the original values. Localize only the visible caption.
    [JsonIgnore]
    public string DisplayReason => English ? Reason switch
    {
        "历史计量" => "Imported",
        "周期结束" => "Cycle ended",
        "账号切换" => "Account changed",
        "周期切换" => "Cycle changed",
        "归属冲突" => "Account conflict",
        "重新计量" => "Restarted",
        "已停止" => "Stopped",
        _ => Reason
    } : Reason;
}
sealed partial class Preferences
{
    public List<JobResult> Jobs { get; set; } = new();
    public bool ArchiveJob(JobResult result)
    {
        var m = result.Meter;
        if (m.Running || string.IsNullOrWhiteSpace(m.Id) || m.End < m.Start || m.End > m.Reset)
            return false;
        Jobs ??= new();
        int at = Jobs.FindIndex(j => j.Meter.Id == m.Id);
        if (at < 0)
        {
            Jobs.Insert(0, result);
            return true;
        }
        var old = Jobs[at];
        // Late records may refine totals, but never move the saved interval
        // or its owner just because a duplicate task identifier was supplied.
        if (old == result || old.Values.Calls > result.Values.Calls ||
            old.Meter.Start != m.Start || old.Meter.End != m.End ||
            old.Meter.Account != m.Account || !old.Meter.Matches(m.Window))
            return false;
        Jobs[at] = result;
        return true;
    }
}
public partial class Dashboard
{
    const int Measuring = 4;
    TextBlock? meterLabel, measureDuration;
    Measurement? CurrentMeasurement => prefs.Spot is { } m && m.OwnedBy(accountId, Active(), accountOverlap) ? m : null;
    bool MeasuringHere => period == Measuring && picked == null;
    string MeasurementText
    {
        get
        {
            var m = CurrentMeasurement;
            if (m == null)
                return T("从现在计量", "Start tracking");
            return m.Running ? T("计量中 ", "Live ") + m.Elapsed(Now) : T("查看上次计量", "Last task");
        }
    }
    bool JobConflict(Measurement m)
    {
        var links = accounts.Matches(m.Window);
        return links.Any(l => m.Account != 0 && l.Owner != m.Account) || links.Select(l => l.Owner).Distinct().Skip(1).Any();
    }
    List<Entry> JobEntries(Measurement m, long now)
    {
        if (JobConflict(m))
            return new();
        return book.Collect(m.Window, now).Where(e => m.Includes(e.Time, now)).ToList();
    }
    JobResult JobSnapshot(Measurement m, string reason, long now)
    {
        var data = Totals.Sum(JobEntries(m, now), tariff, now, 0);
        return new(m, JobNumbers.From(data), reason, m.Start < now - Journal.HistorySeconds || JobConflict(m));
    }
    bool EndJob(Measurement m, long now, string reason)
    {
        m = m.Finish(now);
        if (string.IsNullOrWhiteSpace(m.Id))
            m = m with
            {
                Id = Guid.NewGuid().ToString("N")
            };
        prefs.Spot = m;
        return prefs.ArchiveJob(JobSnapshot(m, reason, now));
    }
    bool jobsChecked;
    long jobRefreshAt;
    void SyncJobs()
    {
        if (!ready)
            return;
        long now = Now;
        bool changed = false;
        if (!jobsChecked)
        {
            prefs.Jobs ??= new();
            changed = prefs.Jobs.RemoveAll(j => j?.Meter == null || j.Values == null || j.Meter.Start <= 0 ||
                j.Meter.Reset > 20000000000 || j.Meter.End < j.Meter.Start || j.Meter.End > j.Meter.Reset ||
                string.IsNullOrWhiteSpace(j.Meter.Id) || j.Meter.Plan == null) > 0;
            jobsChecked = true;
        }
        if (prefs.Spot is { } m && m.Start > 0 && m.Reset > m.Start && m.Reset <= 20000000000 && m.Plan != null)
        {
            if (string.IsNullOrWhiteSpace(m.Id))
            {
                prefs.Spot = m = m with
                {
                    Id = Guid.NewGuid().ToString("N")
                };
                changed = true;
            }
            // The first scan may finish before the first authenticated poll.
            if (m.Account == 0)
            {
                var links = accounts.Matches(m.Window);
                if (links.Count == 1 && links[0].Automatic)
                {
                    prefs.Spot = m = m with
                    {
                        Account = links[0].Owner
                    };
                    int i = prefs.Jobs.FindIndex(j => j.Meter.Id == m.Id);
                    if (i >= 0)
                        prefs.Jobs[i] = prefs.Jobs[i] with
                        {
                            Meter = m
                        };
                    changed = true;
                }
            }
            if (!m.Running)
            {
                if (!prefs.Jobs.Any(j => j.Meter.Id == m.Id))
                    changed |= EndJob(m, now, "历史计量");
            }
            else
            {
                var current = Active();
                bool switching = current != null && !fallback && accountId > 0 && m.Account != 0 && accountId != m.Account;
                bool rollover = current != null && !fallback && !m.Matches(current);
                if (now >= m.Reset || switching || rollover || JobConflict(m))
                {
                    changed |= EndJob(m, now, now >= m.Reset ? "周期结束" : switching ? "账号切换" : rollover ? "周期切换" : "归属冲突");
                    if (period == Measuring)
                        period = 0;
                    if (!mini && started)
                        Sidebar();
                }
            }
        }
        // The final record can arrive after the stop click. Recheck recent
        // intervals; never replace a saved total with a shorter log fragment.
        if (now >= jobRefreshAt)
        {
            jobRefreshAt = now + 4;
            foreach (var archived in prefs.Jobs.Where(j => j.Meter.End >= now - 600).ToList())
            {
                if (JobConflict(archived.Meter))
                    continue;
                var updated = JobSnapshot(archived.Meter, archived.Reason, now);
                if (updated.Values.Calls > archived.Values.Calls || archived.Incomplete && !updated.Incomplete)
                    changed |= prefs.ArchiveJob(updated);
            }
        }
        if (changed)
            Save();
    }
    void OpenMeasurement(bool restart = false, string label = "")
    {
        var q = Active();
        if (accountOverlap)
        {
            Notify(T("本轮记录对应多个账号，暂时无法分账号计量", "This cycle overlaps multiple accounts. Tracking is unavailable."));
            return;
        }
        if (q == null || !ready)
        {
            Notify(T("请先同步当前账号与本机数据", "Sync the active account and local usage first."));
            return;
        }
        if (!restart && CurrentMeasurement != null && MeasuringHere && page == 0)
            return;
        SyncJobs();
        if (restart || CurrentMeasurement == null)
        {
            if (offline)
            {
                Notify(T("额度查询离线，请刷新后再开始", "Quota unavailable. Refresh before starting."));
                return;
            }
            long now = Now;
            if (now + 1 >= q.Reset)
            {
                Notify(T("即将重置，请稍后再试", "Reset due shortly. Try again after it resets."));
                return;
            }
            if (prefs.Spot is { Running: true } previous)
                EndJob(previous, now, "重新计量");
            prefs.Spot = new Measurement(now + 1, 0, q.Plan, q.Reset, q.Minutes, accountId, Guid.NewGuid().ToString("N"), label);
            if (Save())
                Notify(T("已开始，统计本机此周期内所有会话", "Tracking all local sessions in this cycle."));
        }
        returnAccounts = false;
        picked = null;
        period = Measuring;
        ResetSearch();
        Go(0);
    }
    void StopMeasurement()
    {
        if (CurrentMeasurement is not { Running: true } m)
            return;
        EndJob(m, Now, "已停止");
        if (Save())
            Notify(T("已归档，可在计量历史中查看和对比", "Saved. Open task history to view or compare."));
        nextScan = 0;
        Sidebar();
        Render(true);
    }
    void MeasureToolbar()
    {
        var m = CurrentMeasurement;
        var text = m == null ? T("原计量周期已变更", "Cycle changed") : (m.Running ? T("计量中", "Running") : T("已停止", "Stopped")) + "  ·  " + m.Elapsed(Now);
        string span = m == null ? T("原任务请在计量历史中查看", "See task history") : JobSpan(m);
        measureDuration = Txt(text, 13, Purple, true);
        var lines = Tip(Stack(measureDuration, Txt(string.IsNullOrWhiteSpace(m?.Label) ? span : m.Label, 11.5, Sub)),
           (m?.Title ?? T("计量", "Task")) + "\n" + span + T("\n按请求完成秒计量，包含此周期所有会话与子代理。已完成但标记延迟的请求仍可能补入。", "\nCounts requests by completion time across all sessions and subagents in this cycle. Delayed records may be added later."));
        var toggle = m?.Running == true ? ActionButton(T("停止计量", "Stop"), StopMeasurement) : ActionButton(T("重新计量", "Restart"), () => OpenMeasurement(true));
        var cmds = Row(m == null ? new Grid() : Tool("edit", T("命名任务", "Name task"), () => NameJob(m)), Tool("hist", T("计量历史", "Task history"), () => Go(9)), Pad(toggle, 8),
                     Pad(ShareTools(), 12), ActionButton(T("导出明细", "Export CSV"), Export, "save", true));
        container.Child = Pad(Col("a * a", ActionButton(T("本轮", "Cycle"), () => SelectPeriod(0), "back"), Pad(Mid(lines), 14, 0, 9), cmds), 22, 13, 22, 13);
    }
}
