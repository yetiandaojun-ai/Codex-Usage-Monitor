using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Threading;
using System.Threading.Tasks;
using Path = System.IO.Path;

namespace UsageDesk;

public partial class Dashboard
{
    bool manualRefresh;
    bool refreshPending;
    // A cached short window may constrain the account while the billing
    // window rolls over. It cannot become a new observed billing period.
    bool provisionalBalance;
    bool AwaitingPrimary => provisionalBalance && refreshPending;
    long resetRevision;
    bool CheckingIdentity => loginUnverified || (accountId <= 0 && live != null);
    string RefreshText => HistoryOnly ? T("重新扫描本机记录   F5", "Rescan local activity   F5") :
        T("刷新额度和用量   F5", "Refresh quota and usage   F5");
    void FinishRefresh()
    {
        if (!manualRefresh || getting || reading || forceScan || closing || refreshPending && !offline)
            return;
        manualRefresh = false;
        if (!fetchFailed && errors == 0 && !offline && !CheckingIdentity && !ratesBad && noticeUntil <= Now)
            Notify(HistoryOnly ? T("本机记录已更新", "Local activity updated") :
                   IsSample ? T("已刷新模拟数据", "Sample data refreshed") : T("额度和用量已更新", "Quota and usage updated"));
    }
    void Manual()
    {
        if (book == null || (!IsSample && !prefs.LocalAccess))
            return;
        if (manualRefresh)
            return;
        manualRefresh = true;
        noticeUntil = 0;
        try
        {
            var rates = IsSample ? Tariff.Embedded() : Tariff.Load(tariff);
            tariff = rates with
            {
                UsdCny = InitialRate(rates)
            };
            ratesBad = tariff.Warning != null;
            historyStats.Clear();
            dailyDirty = true;
        }
        catch { ratesBad = true; }
        DataChanged();
        forceScan = true;
        lastNames = 0;
        nextScan = 0;
        SyncCurrent(true);
        Render();
        if (!getting && !HistoryOnly)
            _ = Poll();
        if (!reading)
            _ = Scan();
        UpdateStatus();
    }
    long loginVersion, loginChanged, nextLoginCheck;
    bool loginUnverified;
    void InvalidateLogin(long mark)
    {
        CancelQuota();
        loginVersion = mark;
        loginChanged = SyncClock;
        loginUnverified = true;
        offline = true;
        connectionEpoch++;
        // Retain the prior id for detecting a switch only. Its quota must
        // never be presented as a reading for the login being verified.
        live = latest = null;
        liveWindows.Clear();
        if (picked == null)
            exportList = new();
        refreshPending = false;
        noticeUntil = 0;
        DataChanged();
        RebindWindows(Now);
        SyncCurrent(true);
        Render(IsVisible || preview != null);
    }
    void ExpireQuota(long now)
    {
        if (live == null)
            return;
        // A shorter constraint can expire well before the accounting cycle.
        // Drop it once, redraw even on an idle desktop, and poll immediately.
        if (live.Reset > now)
        {
            if (liveWindows.RemoveAll(q => q.Reset <= now) == 0)
                return;
            resetRevision++;
            refreshPending = true;
            nextPoll = 0;
            RefreshTray();
            Render();
            return;
        }
        resetRevision++;
        var remaining = MonitorRules.Windows(live, liveWindows, now);
        var next = Limit.Preferred(remaining);
        refreshPending = true;
        provisionalBalance = true;
        live = loginUnverified ? null : next;
        liveWindows = live == null ? new() : remaining;
        RebindWindows(now);
        nextPoll = 0;
        SyncCurrent(true);
        Render();
    }
    void LaunchDemo() => LaunchMode(true);
    void LaunchLiveFromDemo() => LaunchMode(false);
    void LaunchMode(bool demo)
    {
        if (preview != null || Environment.ProcessPath == null)
            return;
        try
        {
            var launch = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                launch.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            if (demo)
                launch.ArgumentList.Add(English ? "--demo-en" : "--demo");
            using var child = Process.Start(launch);
        }
        catch (Exception) { MessageBox.Show(this, T("启动失败，请从安装目录运行程序。", "Unable to start. Run the app from its installation folder."), "Codex Usage Monitor"); }
    }
    void Tick()
    {
        if (closing)
            return;
        long now = Now, tick = SyncClock;
        bool rolledBack = lastTickUtc > now || lastCheck > now || live?.Stamp > now || latest?.Stamp > now ||
            liveWindows.Any(q => q.Stamp > now) || lastTickClock != 0 && tick - lastTickClock > now - lastTickUtc + 1;
        lastTickUtc = now;
        lastTickClock = tick;
        if (rolledBack)
            ResetAfterRollback(now);
        FloatTick();
        ExchangeTick();
        if (!HistoryOnly && tick >= nextLoginCheck)
        {
            nextLoginCheck = tick + 3;
            long mark = source.LoginVersion();
            if (rolledBack || mark != loginVersion)
                InvalidateLogin(mark);
        }
        if (loginChanged > 0 && tick > loginChanged && !getting)
        {
            loginChanged = 0;
            nextPoll = 0;
        }
        if (tableDirty && IsVisible && Mouse.Captured == null && Mouse.LeftButton != MouseButtonState.Pressed)
            Render();
        if (ready && IsVisible && !mini && page == 5 && DateTime.Today != shownDate)
        {
            dailyDirty = true;
            daySelected = null;
            Render(true);
        }
        ExpireQuota(Now);
        if (!HistoryOnly && tick >= nextPoll && !getting)
            _ = Poll();
        if (tick >= nextScan && !reading)
            _ = Scan();
        UpdateStatus();
    }
    async Task Poll()
    {
        if (HistoryOnly || closing || getting)
            return;
        var version = source.LoginVersion();
        if (version != loginVersion)
            InvalidateLogin(version);
        var startEpoch = connectionEpoch;
        var startedAtReset = resetRevision;
        var startedUtc = Now;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        quotaStop = request;
        getting = true;
        UpdateStatus();
        string? selected = CliLocator.Selected;
        var token = request.Token;
        string salt = accounts.Salt;
        var work = Task.Run(() => source.ReadQuota(token, salt), token);
        quotaWorkers.Add(work);
        try
        {
            var (next, identity, limits) = await work;
            if (closing || token.IsCancellationRequested || request != quotaStop)
                return;
            if (startEpoch != connectionEpoch || startedAtReset != resetRevision || HistoryOnly)
                return;
            long after = source.LoginVersion();
            long now = Now;
            bool rolledBack = startedUtc > now || next.Stamp > now || limits.Any(q => q.Stamp > now);
            if (version != after || selected != CliLocator.Selected || rolledBack)
            {
                if (rolledBack)
                    ResetAfterRollback(now);
                InvalidateLogin(after);
                return;
            }
            loginVersion = version;
            loginChanged = 0;
            loginUnverified = version < 0;
            SetActiveQuota(next, loginUnverified ? null : identity, limits);
        }
        catch (Exception error)
        {
            if (!closing && request == quotaStop && startEpoch == connectionEpoch && !HistoryOnly)
            {
                long after = source.LoginVersion();
                if (version != after || error is QuotaIdentityChangedException && !loginUnverified)
                    InvalidateLogin(after);
                offline = true;
            }
        }
        finally
        {
            quotaWorkers.Remove(work);
            // A retired query may complete while its replacement is active.
            // Only the current request owns the busy flag and the deadlines.
            if (request == quotaStop)
            {
                quotaStop = null;
                getting = false;
                if (!closing)
                {
                    syncComplete = true;
                    nextPoll = startedAtReset != resetRevision || selected != CliLocator.Selected
                        ? 0 : SyncClock + (offline ? 60 : prefs.SyncSeconds);
                    nextScan = 0;
                    SyncCurrent(true);
                    UpdateFeatures(true);
                    FinishRefresh();
                    Render();
                    UpdateStatus();
                    CheckWarnings();
                }
            }
        }
    }
    void SetActiveQuota(Limit next, string? identity, List<Limit>? readings = null)
    {
        refreshPending = false;
        provisionalBalance = false;
        liveWindows = readings == null ? new() { next } : new(readings);
        // Check all original reset anchors before a live reading may promote a manual link.
        BindObservedAnchors(Now);
        // If an older trail is locked at startup we cannot tell whether its
        // IDs have been retired. Never issue a new identity into that gap.
        bool unverifiedTrail = archive.Failed && !archive.Loaded && identity != null && accounts.People.All(a => a.Identity != identity);
        var observed = unverifiedTrail ? 0 : accounts.Observe(identity, next, liveWindows);
        if (observed > 0)
        {
            // A partial server reply must not accidentally release an unexpired limit.
            long now = Now;
            var previous = accounts.Links.Where(link => link.Owner == observed && link.Automatic)
                .Select(link => link.Snapshot).Where(q => q.Minutes != next.Minutes && q.Reset > now && q.Stamp <= now &&
                    q.Plan.Equals(next.Plan, StringComparison.OrdinalIgnoreCase) && !accounts.Conflict(q));
            foreach (var saved in accounts.SavedLimits(observed, next, now).Concat(previous)
                .OrderByDescending(q => q.Stamp).ThenByDescending(q => q.Used).DistinctBy(q => q.Minutes))
                if (!liveWindows.Any(x => x.Minutes == saved.Minutes))
                    liveWindows.Add(saved);
        }
        if (preview == null && source is ExampleUsageSource example && accounts.People.Count == 1)
            example.SeedOthers(accounts);
        if (live == null || !live.Same(next) || accountId != observed)
        {
            dailyDirty = true;
            historyStats.Clear();
            lastNames = 0;
            if (accountId != observed && (live != null || accountId > 0))
            {
                if (picked == null && period == Measuring)
                    period = 0;
                if (page == 1 && picked == null)
                {
                    // A different sign-in is not permission to broaden a search or export.
                    ResetSearch();
                    period = 0;
                    page = 0;
                    returnAccounts = false;
                    sessionSearch = null;
                    sessionRefresh = null;
                    exportList = new();
                    if (!mini)
                    {
                        Header();
                        Sidebar();
                        RestoreScroll(0);
                    }
                    Notify(T("登录账号已切换，已返回用量概览。", "Account changed. Returned to Overview."));
                }
                // Account details are an explicit selection, independent of the next active login.
                if (page == 6 && accountFocus.HasValue)
                    Notify(T("登录账号已变化，仍显示原先选择的账号。", "Login changed. The selected account is pinned."));
            }
            SyncDefaultPlan(next);
        }
        accountId = observed;
        live = next;
        offline = false;
        RebindWindows(Now);
        if (observed > 0 && accounts.IsAvailable && !accounts.SaveFailed)
            archive.Observe(observed, next);
    }
    bool ViewConflict => picked == null ? accountOverlap || CheckingIdentity : accounts.Conflict(picked);
    long connectionEpoch;
    void ResetConnectionState()
    {
        CancelQuota();
        connectionEpoch++;
        live = null;
        latest = null;
        accountId = 0;
        accountOverlap = false;
        liveWindows.Clear();
        lastRequestFetch = lastUnmatchedStamp = 0;
        loginChanged = 0;
        loginUnverified = false;
        refreshPending = manualRefresh = false;
        noticeUntil = 0;
        LocalizeTray();
        nextLoginCheck = nextPoll = 0;
        loginVersion = HistoryOnly ? 0 : source.LoginVersion();
        offline = false;
        syncComplete = HistoryOnly;
        currentRows = new();
        currentSum = new();
        currentForRows = null;
        picked = null;
        period = 0;
        accountFocus = null;
        ResetSearch();
        DataChanged();
        if (HistoryOnly && page < 3)
            page = 3;
        if (!mini)
        {
            Sidebar();
            Header();
        }
    }
    void RebindWindows(long now)
    {
        if (book == null)
            return;
        BindObservedAnchors(now);
        accountOverlap = live != null && (loginUnverified || accountId == 0 || accounts.Conflict(live) || !accounts.IsAvailable);
        if (live != null && !HistoryOnly && !accountOverlap && !refreshPending)
            UpdatePairedLimit(live, now);
    }
    Limit? Active() => MonitorRules.Resolve(live, accountOverlap || AwaitingPrimary ? null : latest, Now);
    async Task Scan()
    {
        if (reading)
            return;
        reading = true;
        try
        {
            long now = Now;
            bool manual = forceScan;
            forceScan = false;
            bool changed = await Task.Run(() => manual ? book.Scan(now, shutdown.Token) : book.ScanUpdates(now, shutdown.Token));
            if (closing)
                return;
            if (now > Now)
            {
                forceScan = true;
                return;
            }
            latest = book.LocalLimit is { } observed && observed.Stamp <= Now ? observed : null;
            bool wasOverlap = accountOverlap;
            RebindWindows(now);
            changed |= wasOverlap != accountOverlap;
            if (latest != null && live != null && !live.Same(latest) && latest.Stamp > live.Stamp + 4 && !getting && (lastRequestFetch == 0 || SyncClock - lastRequestFetch > 25))
            {
                nextPoll = 0;
                lastRequestFetch = SyncClock;
            }
            var current = Active();
            if (book.MissingRoots == 0)
                lastCheck = Now;
            if (changed || !ready || fetchFailed)
            {
                historyStats.Clear();
                dailyDirty = true;
            }
            bool reloadNames = prefs.ShowTitles && (manual || !ready || lastNames == 0 || SyncClock - lastNames >= 90);
            if (reloadNames)
            {
                lastNames = SyncClock;
                var dict = await Task.Run(source.ReadTitles);
                if (prefs.ShowTitles)
                    titles = dict;
            }
            if (closing)
                return;
            bool redraw = manual || changed || reloadNames || dailyDirty && !mini && page == 5 || !ready || fetchFailed ||
               !mini && (viewing != null || picked != null || current != null) && viewing?.Same(picked ?? current) != true ||
               lastPaint / 60 != now / 60;
            bool recount = changed || manual || !ready || fetchFailed;
            errors = book.Faults;
            fetchFailed = false;
            ready = true;
            SyncCurrent(recount);
            redraw |= !mini && (page == 9 || page < 3 && MeasuringHere) && jobRemaining > 0;
            UpdateFeatures(recount);
            if (redraw)
                Render();
            CheckWarnings();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { fetchFailed = true; if (preview != null) throw new Exception("scan", ex); }
        finally
        {
            reading = false;
            nextScan = forceScan ? 0 : SyncClock + prefs.ScanSeconds;
            FinishRefresh();
            UpdateStatus();
        }
    }
    long lastNames;
    bool AccountCalendar => accountId > 0 && !accountOverlap && picked == null && (period is 1 or 2) && backPage != 5 && page < 3;
    void Compute()
    {
        long revision = book.Revision;
        long now = Now;
        RebindWindows(now);
        var current = Active();
        windows = book.Windows(now, AwaitingPrimary ? null : current);
        if (picked != null)
            picked = windows.FirstOrDefault(w => SameView(w, picked)) ?? picked;
        viewing = picked ?? current;
        var blocked = ViewConflict || AwaitingPrimary && picked == null;
        var task = MeasuringHere && !blocked ? CurrentMeasurement : null;
        usage = blocked ? new() : MeasuringHere ? task == null ? new() : JobEntries(task, now) :
            picked == null ? currentRows : book.Collect(picked, now);
        whole = blocked ? new() : picked == null && !MeasuringHere ? currentSum : Totals.Sum(usage, tariff, now, 0);
        var today = AccountRange.Start(now, 1);
        // Membership already passed the original meter timestamp checks. A merged
        // reset is a display anchor, not a second eligibility cutoff.
        long start = viewing?.Start - 30 ?? now - 86400;
        if (usage.Count > 0)
            start = Math.Min(start, usage[0].Time);
        from = Math.Max(now - Journal.HistorySeconds, start);
        to = picked == null ? now + 1 : Math.Min(now + 1, Math.Max(whole.Latest, viewing!.Stamp) + 1);
        bool calendar = AccountCalendar && viewing != null;
        if (period is 1 or 2)
        {
            long first = period == 1 ? today : AccountRange.Start(now, 2);
            from = calendar ? first : Math.Max(from, first);
            if (period == 2)
                to = Math.Min(to, today);
        }
        if (period == 3)
            from = Math.Max(from, now - 3599);
        if (MeasuringHere)
        {
            if (task is { } stamp)
            {
                from = Math.Max(now - Journal.HistorySeconds, stamp.Start);
                to = Math.Min(now + 1, stamp.Until(now));
            }
            else
                from = to;
        }
        if (zoomStart.HasValue && page == 1)
        {
            from = Math.Max(from, zoomStart.Value);
            to = Math.Min(to, zoomEnd!.Value);
        }
        SetPending(from, to);
        if (calendar && !blocked)
        {
            var known = accounts.Periods(windows, now).Where(p => p.Owner?.Id == accountId && p.Window.Reset + 40 > from && p.Window.Start - 60 < to);
            range = AccountRows(known, 0, now).Where(r => r.Time >= from && r.Time < to).OrderBy(r => r.Time).ToList();
        }
        else
            range = usage.Where(r => r.Time >= from && r.Time < to).ToList();
        exportList = range;
        measuredExportRevision = page < 3 && MeasuringHere ? revision : -1;
        stats = Totals.Sum(range, tariff, now, 0);
        lastPaint = now;
        renderTime = now;
    }
    void SetPending(long lo, long hi)
    {
        unknown = lo < hi ? book.CountUnknown(lo, hi) : 0;
        pendingVolume = lo < hi ? book.UnknownTokens(lo, hi) : 0;
    }
}
