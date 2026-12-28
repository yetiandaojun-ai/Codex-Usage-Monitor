using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
    public bool OwnedBy(int account, Limit? q, bool overlap) => !overlap && Account > 0 && Account == account && Matches(q);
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
internal sealed record JobResult(Measurement Meter, JobNumbers Values, string Reason, bool Incomplete = false,
    string? PriceKey = null, JobNumbers? Original = null, JobNumbers? Candidate = null, JobNumbers? Previous = null)
{
    // Keep the initial aggregate. A partial scan or a different rate card
    // must never silently replace saved charges with today's estimate.
    internal JobResult Reconcile(JobResult next)
    {
        if (next.Meter != Meter)
            throw new InvalidOperationException();
        if (next.Incomplete)
            return this with
            {
                Incomplete = true,
                Candidate = null
            };
        if (Values != next.Values && PriceKey != next.PriceKey && (Values.Calls > 0 || Original != null))
            return this with
            {
                Incomplete = true,
                Candidate = next.Values
            };
        return next with
        {
            PriceKey = Values.Calls == 0 && Original == null ? next.PriceKey : PriceKey ?? next.PriceKey,
            Original = Original ?? (Values == next.Values ? null : Values),
            Previous = Values == next.Values ? Previous : Values
        };
    }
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
        if (old == result || old.Meter != m || old.Values.Calls > result.Values.Calls)
            return false;
        Jobs[at] = result;
        return true;
    }
}
public partial class Dashboard
{
    const int Measuring = 4;
    TextBlock? meterLabel, measureDuration;
    Measurement? CurrentMeasurement => prefs.Spot is { } m && m.OwnedBy(accountId, Active(), accountOverlap)
        && !JobWindowConflict(m, Now) ? m : null;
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
    bool JobWindowConflict(Measurement m, long now)
    {
        if (m.Account <= 0 || string.IsNullOrWhiteSpace(accounts.Find(m.Account)?.Identity) ||
            string.IsNullOrWhiteSpace(m.Plan) || m.Minutes <= 0 || m.Start < m.Window.Start - 30 ||
            m.Start >= m.Reset || m.Start < now - Journal.HistorySeconds || accounts.Conflict(m.Window))
            return true;
        var links = accounts.Matches(m.Window);
        return links.Any(l => l.Owner != m.Account) || !links.Any(l => l.Automatic &&
            l.Snapshot.Stamp >= now - Journal.HistorySeconds && l.Snapshot.Stamp <= now);
    }
    // A timer's own window can be valid even when a merged row belongs to
    // another account. Never turn failed verification into a completed zero.
    bool TryJobEntries(Measurement m, long now, out List<Entry> rows)
    {
        if (book != null && accounts.IsAvailable && !accounts.SaveFailed && !JobWindowConflict(m, now))
        {
            long revision = book.Revision;
            var candidates = book.CollectRange(m.Window, now, m.Start, m.Until(now));
            if (candidates.All(row => VerifiedRowOwner(row, m.Account)) && revision == book.Revision)
            {
                rows = candidates;
                return true;
            }
        }
        rows = new();
        return false;
    }
    bool JobConflict(Measurement m) => JobConflict(m, Now);
    bool JobConflict(Measurement m, long now) => !TryJobEntries(m, now, out _);
    List<Entry> JobEntries(Measurement m, long now)
    {
        TryJobEntries(m, now, out var rows);
        return rows;
    }
    Tariff? jobTariff;
    string jobPriceKey = "";
    string JobPriceKey()
    {
        if (jobTariff?.Models != tariff.Models || jobTariff.LongThreshold != tariff.LongThreshold)
        {
            jobTariff = tariff;
            jobPriceKey = Json.Hash(JsonSerializer.Serialize(new
            {
                tariff.LongThreshold,
                Models = tariff.Models.OrderBy(p => p.Key, StringComparer.Ordinal)
            }));
        }
        return jobPriceKey;
    }
    bool JobScanPending(Measurement m, long now) => !ready || fetchFailed || book.Faults != 0 ||
        m.End > now + 1 || !IsSample && m.End > book.ScannedAt ||
        book.CountUnknown(m.Start, m.Until(now)) > 0;
    bool JobPending(Measurement m, long now) => JobScanPending(m, now) || JobConflict(m, now);
    long awaitJobScan = long.MaxValue;
    JobResult JobSnapshot(Measurement m, string reason, long now)
    {
        long revision = book.Revision;
        bool verified = TryJobEntries(m, now, out var rows);
        var data = Totals.Sum(rows, tariff, now, 0);
        if (!IsSample && m.End > book.ScannedAt)
            awaitJobScan = Math.Min(awaitJobScan, m.End);
        return new(m, JobNumbers.From(data), reason, !verified || JobScanPending(m, now) || revision != book.Revision, JobPriceKey());
    }
    readonly record struct JobVersion(Journal Book, long Rows, AccountLedger Ledger, long Owners, string Prices, bool Failed);
    JobVersion CurrentJobVersion => new(book, book.Revision, accounts, accounts.Revision, JobPriceKey(), fetchFailed || accounts.SaveFailed);
    JobVersion jobVersion;
    readonly HashSet<string> verifiedJobs = new(StringComparer.Ordinal);
    int jobCursor, jobRemaining;
    bool JobBlocked(JobResult job) => job.Incomplete || !ready || !accounts.IsAvailable || accounts.SaveFailed ||
        jobVersion != CurrentJobVersion || !verifiedJobs.Contains(job.Meter.Id) || JobWindowConflict(job.Meter, Now);
    // Check full task membership and charges before allowing a filtered export.
    bool MatchJobRows(JobResult job, List<Entry> shown, out List<Entry> verified)
    {
        long now = Now;
        if (!JobBlocked(job) && !JobScanPending(job.Meter, now) &&
            TryJobEntries(job.Meter, now, out var fresh) && shown.SequenceEqual(fresh) &&
            JobNumbers.From(Totals.Sum(fresh, tariff, now, 0)) == job.Values && jobVersion == CurrentJobVersion)
        {
            verified = fresh;
            return true;
        }
        verified = new();
        return false;
    }
    bool JobConnectionReady => !closing && ready && !reading && !getting && !offline && !accountOverlap && accountId > 0 &&
        live != null && live.Reset > Now && !loginUnverified && loginChanged == 0 && source.LoginVersion() == loginVersion;
    bool JobExportReady
    {
        get
        {
            if (page >= 3 || !MeasuringHere)
                return true;
            if (CurrentMeasurement is not { } m)
                return false;
            if (m.Running)
                return !JobPending(m, Now);
            if (!JobConnectionReady || prefs.Jobs.FirstOrDefault(j => j.Meter == m) is not { } job ||
                !MatchJobRows(job, usage, out var rows))
                return false;
            if (page != 1)
                return rows.SequenceEqual(exportList);
            // Sessions may narrow the task by zoom, project, role or search.
            var remaining = rows.ToHashSet();
            return exportList.All(remaining.Remove);
        }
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
        var version = CurrentJobVersion;
        var saved = JobSnapshot(m, reason, now);
        if (!prefs.ArchiveJob(saved))
            return false;
        if (jobVersion == version && !saved.Incomplete)
            verifiedJobs.Add(m.Id);
        return true;
    }
    bool jobsChecked;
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
            // A legacy timer without an owner cannot be assigned from a reset alone.
            if (!m.Running)
            {
                if (!prefs.Jobs.Any(j => j.Meter.Id == m.Id))
                    changed |= EndJob(m, now, "历史计量");
            }
            else
            {
                var current = Active();
                bool switching = current != null && !fallback && accountId > 0 && m.Account != 0 && accountId != m.Account;
                bool rollover = current != null && !AwaitingPrimary && !fallback && !m.Matches(current);
                if (now >= m.Reset || switching || rollover || JobWindowConflict(m, now))
                {
                    changed |= EndJob(m, now, now >= m.Reset ? "周期结束" : switching ? "账号切换" : rollover ? "周期切换" : "归属冲突");
                    if (period == Measuring)
                        period = 0;
                    if (!mini && started)
                        Sidebar();
                }
            }
        }
        // A delayed marker or withdrawal can arrive at any time in retention.
        // Rotate through bounded batches even when revisions arrive continuously.
        var version = CurrentJobVersion;
        if (version != jobVersion || awaitJobScan <= book.ScannedAt)
        {
            awaitJobScan = long.MaxValue;
            jobVersion = version;
            verifiedJobs.Clear();
            jobRemaining = prefs.Jobs.Count;
        }
        int batch = Math.Min(32, Math.Min(jobRemaining, prefs.Jobs.Count));
        for (int i = 0; i < batch; i++)
        {
            jobCursor %= prefs.Jobs.Count;
            var archived = prefs.Jobs[jobCursor];
            var updated = archived.Reconcile(JobSnapshot(archived.Meter, archived.Reason, now));
            if (version != CurrentJobVersion)
                break;
            if (archived != updated)
            {
                prefs.Jobs[jobCursor] = updated;
                changed = true;
            }
            if (!updated.Incomplete)
                verifiedJobs.Add(updated.Meter.Id);
            jobCursor++;
            jobRemaining--;
        }
        if (changed)
            Save();
    }
    void OpenMeasurement(bool restart = false, string label = "")
    {
        var q = Active();
        if (HistoryOnly || CheckingIdentity)
        {
            Notify(HistoryOnly ? T("连接 Codex 后即可计量", "Connect to Codex to use timers") :
                T("账号核实后即可计量", "Waiting for account verification"));
            return;
        }
        if (accountOverlap)
        {
            Notify(T("本轮记录对应多个账号，暂时无法分账号计量", "This cycle overlaps multiple accounts. Tracking is unavailable."));
            return;
        }
        if (q == null || !ready || !CanTrack(q))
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
    bool CanTrack(Limit? q) => !AwaitingPrimary && q != null && accountId > 0 && !accountOverlap && !offline && !fallback &&
        q.Reset > Now + 1 && !JobConflict(new Measurement(Now + 1, 0, q.Plan, q.Reset, q.Minutes, accountId));
    void StopMeasurement()
    {
        if (CurrentMeasurement is not { Running: true } m)
            return;
        EndJob(m, Now, "已停止");
        if (Save())
            Notify(prefs.Jobs.Any(j => j.Meter == prefs.Spot && !JobBlocked(j)) ? T("已归档，可在计量历史中查看和对比", "Saved. Open task history to view or compare.") :
                T("已归档，待核验后可对比", "Saved. Comparison awaits verification."));
        nextScan = 0;
        Sidebar();
        Render(true);
    }
    void MeasureToolbar()
    {
        var m = CurrentMeasurement;
        var text = m == null ? T("原计量周期已变更", "Cycle changed") : (m.Running ? T("计量中", "Running") :
            prefs.Jobs.Any(j => j.Meter == m && !JobBlocked(j)) ? T("已停止", "Stopped") : T("待核验", "Pending")) + "  ·  " + m.Elapsed(Now);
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
