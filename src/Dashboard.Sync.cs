using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Threading.Tasks;
using Path = System.IO.Path;

namespace UsageDesk;

public partial class Dashboard
{
    void Manual()
    {
        if (book == null || (!IsSample && !prefs.LocalAccess))
            return;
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
        if (!getting)
            _ = Poll();
        if (!reading)
            _ = Scan();
        Notify(IsSample ? T("已刷新模拟数据", "Sample data refreshed") : T("正在同步额度与用量…", "Updating usage and quota…"));
    }
    long loginVersion, loginChanged, nextLoginCheck;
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
        FloatTick();
        ExchangeTick();
        if (Now >= nextLoginCheck)
        {
            nextLoginCheck = Now + 3;
            long mark = source.LoginVersion();
            if (mark > 0 && mark != loginVersion)
            {
                loginVersion = mark;
                loginChanged = Now;
            }
        }
        if (loginChanged > 0 && Now > loginChanged && !getting)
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
        if (live != null && live.Reset <= Now && Now >= renegotiateAfter)
        {
            live = null;
            nextPoll = 0;
            renegotiateAfter = Now + 60;
            SyncCurrent(true);
            Render();
        }
        if (Now >= nextPoll && !getting)
            _ = Poll();
        if (Now >= nextScan && !reading)
            _ = Scan();
        UpdateStatus();
    }
    async Task Poll()
    {
        getting = true;
        UpdateStatus();
        var version = source.LoginVersion();
        string? selected = CliLocator.Selected;
        try
        {
            var (next, identity) = await Task.Run(() => source.ReadQuota(shutdown.Token, accounts.Salt));
            if (closing)
                return;
            if (version != source.LoginVersion() || selected != CliLocator.Selected)
            {
                offline = true;
                loginChanged = Now;
                return;
            }
            SetActiveQuota(next, identity);
        }
        catch (Exception) { offline = true; }
        finally
        {
            syncComplete = true;
            getting = false;
            nextPoll = selected != CliLocator.Selected ? 0 : Now + (offline ? 60 : prefs.SyncSeconds);
            nextScan = 0;
            if (!closing)
            {
                SyncCurrent(true);
                UpdateFeatures(true);
                Render();
                UpdateStatus();
                CheckWarnings();
            }
        }
    }
    void SetActiveQuota(Limit next, string? identity)
    {
        var observed = accounts.Observe(identity, next);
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
                if (page == 6 && accountFocus == accountId)
                    accountFocus = observed == 0 ? null : observed;
            }
            SyncDefaultPlan(next);
        }
        accountId = observed;
        live = next;
        offline = false;
        accountOverlap = accounts.Conflict(next);
        archive.Observe(accountId, next);
    }
    bool ViewConflict => picked == null ? accountOverlap : accounts.Conflict(picked);
    Limit? Active() => MonitorRules.Resolve(live, accountOverlap ? null : latest, Now);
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
            latest = book.LocalLimit;
            if (latest != null && live != null && !live.Same(latest) && latest.Stamp > live.Stamp + 4 && !getting && now - lastRequestFetch > 25)
            {
                nextPoll = 0;
                lastRequestFetch = now;
            }
            var current = Active();
            lastCheck = Now;
            if (changed || !ready || fetchFailed)
            {
                historyStats.Clear();
                dailyDirty = true;
            }
            bool reloadNames = prefs.ShowTitles && (manual || !ready || now - lastNames >= 90);
            if (reloadNames)
            {
                lastNames = now;
                var dict = await Task.Run(source.ReadTitles);
                if (prefs.ShowTitles)
                    titles = dict;
            }
            if (closing)
                return;
            bool redraw = manual || changed || reloadNames || dailyDirty && page == 5 || !ready || fetchFailed ||
               (viewing != null || picked != null || current != null) && viewing?.Same(picked ?? current) != true ||
               lastPaint / 60 != now / 60;
            bool recount = changed || manual || !ready || fetchFailed;
            errors = book.Faults;
            fetchFailed = false;
            ready = true;
            SyncCurrent(recount);
            UpdateFeatures(recount);
            if (redraw)
                Render();
            CheckWarnings();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { fetchFailed = true; if (preview != null) throw new Exception("scan", ex); }
        finally { reading = false; nextScan = forceScan ? 0 : Now + prefs.ScanSeconds; UpdateStatus(); }
    }
    long lastNames;
    bool AccountCalendar => accountId > 0 && !accountOverlap && picked == null && (period is 1 or 2) && backPage != 5 && page < 3;
    void Compute()
    {
        long now = Now;
        var current = Active();
        windows = book.Windows(now, current);
        if (picked != null)
            picked = windows.FirstOrDefault(w => SameView(w, picked)) ?? picked;
        viewing = picked ?? current;
        var blocked = ViewConflict;
        usage = blocked ? new() : picked == null ? currentRows : book.Collect(picked, now);
        whole = blocked ? new() : picked == null ? currentSum : Totals.Sum(usage, tariff, now, 0);
        var today = AccountRange.Start(now, 1);
        from = Math.Max(now - Journal.HistorySeconds, viewing?.Start - 30 ?? now - 86400);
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
            if (CurrentMeasurement is { } stamp)
            {
                from = Math.Max(from, stamp.Start);
                to = Math.Min(to, stamp.Until(now));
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
            var known = accounts.Periods(windows, now).Where(p => p.Owner?.Id == accountId && p.Window.Reset + 10 > from && p.Window.Start - 30 < to);
            range = AccountRows(known, 0, now).Where(r => r.Time >= from && r.Time < to).OrderBy(r => r.Time).ToList();
        }
        else
            range = usage.Where(r => r.Time >= from && r.Time < to).ToList();
        exportList = range;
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
