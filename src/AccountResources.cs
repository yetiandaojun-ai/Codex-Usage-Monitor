using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace UsageDesk;

// Period identifies the usage rows and export. Effective is the current cap
// on spending, which may be a different window with its own reset and sample.
internal sealed record ResourceSlot(AccountProfile Person, AccountPeriod Period,
    bool IsCurrent, bool IsExpired, bool Conflict, long? TokensLeft, decimal? ValueLeft)
{
    public Limit Effective { get; init; } = Period.Window;
    public Limit? Other
    {
        get; init;
    }
    public bool SignedIn { get; init; } = IsCurrent;
    public bool RefreshPending
    {
        get; init;
    }
    public bool Blocked => !RefreshPending && !IsExpired && Effective.Left == 0;
    public Limit NextReset => Other != null && Other.Reset < Effective.Reset ? Other : Effective;
}

internal sealed class ResourceSummary
{
    public List<ResourceSlot> Eligible
    {
        get;
    }
    public List<ResourceSlot> WithTokens
    {
        get;
    }
    public List<ResourceSlot> WithValue
    {
        get;
    }
    public decimal Tokens => WithTokens.Sum(s => (decimal)s.TokensLeft!.Value);
    public decimal Value => WithValue.Sum(s => s.ValueLeft!.Value);
    public int Missing => Eligible.Count - WithTokens.Count;
    public int Saved => WithTokens.Count(s => !s.IsCurrent);
    public bool RefreshPending
    {
        get;
    }

    public ResourceSummary(List<ResourceSlot> slots)
    {
        RefreshPending = slots.Any(s => s.RefreshPending);
        Eligible = slots.Where(s => !s.RefreshPending && !s.IsExpired && !s.Conflict).ToList();
        WithTokens = Eligible.Where(s => s.TokensLeft.HasValue).ToList();
        WithValue = Eligible.Where(s => s.ValueLeft.HasValue).ToList();
    }
}

public partial class Dashboard
{
    int resourceSort, pendingStatus;
    string? pendingTier;
    bool pendingOnly;
    bool AwaitingQuota => refreshPending && !HistoryOnly && !CheckingIdentity;

    List<ResourceSlot> ResourceSlots() => BuildResourceSlots(accounts.Periods(windows, Now));
    List<ResourceSlot> BuildResourceSlots(IEnumerable<AccountPeriod> source)
    {
        long now = Now;
        // A failed poll leaves the last verified readings in memory. They
        // remain constraints even though they must now be labelled as saved.
        var active = HistoryOnly || CheckingIdentity || accountId <= 0 ? new List<Limit>() : ActiveLimits();
        AccountPeriod Choose(IEnumerable<AccountPeriod> periods)
        {
            var current = periods.FirstOrDefault(IsActiveAccount);
            if (current != null)
                return current;
            var latest = periods.MaxBy(p => p.Window.Stamp)!;
            // A secondary reading can outlive a weekly reset. Once a weekly
            // cycle exists again, losing focus must not select the short one.
            var concurrent = periods.Where(p => p.Window.Reset > now &&
                p.Window.Plan == latest.Window.Plan && p.Window.Start <= now + 30);
            return concurrent.OrderByDescending(p => p.Window.Minutes == 10080)
                .ThenByDescending(p => p.Window.Minutes)
                .ThenByDescending(p => p.Window.Stamp).FirstOrDefault() ?? latest;
        }
        var owned = source.Where(p => p.Owner != null).ToLookup(p => p.Owner!.Id);
        var choices = owned.Select(Choose).ToList();
        var rows = new List<ResourceSlot>(choices.Count);
        foreach (var p in choices)
        {
            bool pending = AwaitingQuota && p.Owner!.Id == accountId;
            bool connected = active.Count > 0 && IsActiveAccount(p);
            var q = connected ? active[0] : p.Window;
            var periods = owned[p.Owner!.Id];
            // A verified secondary limit is a cap, not another accounting
            // period. Merge it only with this owner's concurrent readings.
            var limits = connected ? active : MonitorRules.Windows(q, accounts.SavedLimits(p.Owner.Id, q, now)
                .Concat(periods.Where(x => !x.Conflict && x.Window.Plan == q.Plan && x.Window.Minutes != q.Minutes &&
                    x.Window.Reset > now).Select(x => x.Window))
                .OrderByDescending(x => x.Stamp).DistinctBy(x => x.Minutes), now);
            var effective = MiniLimits.Tightest(limits, now) ?? q;
            var other = MiniLimits.Tightest(limits.Where(x => !x.Same(effective)), now);
            bool expired = effective.Reset <= now;
            bool collision = p.Conflict || connected && accountOverlap ||
                choices.Any(x => x.Owner!.Id != p.Owner.Id && AccountLedger.Same(x.Window, q));
            long? tokens = null;
            decimal? value = null;
            if (!pending && !expired && !collision)
            {
                if (effective.Left == 0)
                {
                    tokens = 0;
                    value = 0;
                }
                else if (effective.Same(q) || periods.Any(x => !x.Conflict && AccountLedger.Same(x.Window, effective)))
                {
                    // A nonzero short cap cannot use the weekly conversion
                    // rate. Require records actually linked to this window.
                    var sample = connected && effective.Same(currentForRows) ? currentSum :
                        Totals.Sum(book.Collect(effective, now, false), tariff, now, 0);
                    tokens = EstimateTokens(effective, sample);
                    value = EstimateValue(effective, sample);
                }
            }
            rows.Add(new(p.Owner, p, !pending && connected && !fallback, expired, collision, tokens, value)
            {
                Effective = effective,
                Other = other,
                SignedIn = !pending && connected,
                RefreshPending = pending
            });
        }
        return rows.OrderBy(p => p.IsExpired).ThenBy(p => p.IsExpired ? -p.Period.Window.Reset : p.NextReset.Reset)
            .ThenBy(p => p.Person.Id).ToList();
    }

    static string ResourceAge(long seconds, bool countdown = false)
    {
        if (seconds < 60)
            return countdown ? T("不足 1 分钟", "Under 1 min") : T("刚刚", "Just now");
        var t = TimeSpan.FromSeconds(seconds);
        if (t.Days > 0)
            return T($"{t.Days} 天", $"{t.Days}d") + (t.Hours > 0 ? T($" {t.Hours} 小时", $" {t.Hours}h") : "");
        if (t.Hours > 0)
            return T($"{t.Hours} 小时", $"{t.Hours}h") + (t.Minutes > 0 ? T($" {t.Minutes} 分", $" {t.Minutes}m") : "");
        return T($"{t.Minutes} 分钟", $"{t.Minutes}m");
    }
    static string AccountAgeLabel(long seconds) => seconds < 60 ? T("刚刚", "Just now") : ResourceAge(seconds) + T("前", " ago");
    static string ResourceHelp => T("每个账号只计一次，按剩余比例最低的有效窗口估算。任一窗口耗尽时，可用量计为 0。\n" +
        "不同周期的样本不混用。需同一窗口至少 8 笔请求及对应读数，跨度至少 2 分钟，额度变化至少 3 个百分点。\n" +
        "已到期、归属冲突或样本不足的账号不计入估算。快照可能遗漏其他设备或尚未同步的用量。",
        "Each account contributes once, using the active window with the lowest remaining percentage. Any exhausted window means zero available.\n" +
        "Estimates require at least 8 requests with readings from that window, spanning 2 minutes and a 3-point change.\n" +
        "Expired, conflicting or insufficient data is excluded. Saved readings may miss newer activity on other devices.");
    static string ResourceCoverage(ResourceSummary totals, int count) => totals.RefreshPending ? PendingForecast.Detail :
        T($"计入 {totals.WithTokens.Count}/{count} 个账号，含 {totals.Saved} 个快照，{totals.Missing} 个样本不足。\n",
          $"{totals.WithTokens.Count}/{count} accounts included, {totals.Saved} saved. Insufficient data for {totals.Missing}.\n") + ResourceHelp;
    string AccountTimestamp(ResourceSlot slot, Limit? window = null)
    {
        var q = window ?? slot.Effective;
        // A newer usage event can carry a fresher percentage than the
        // last API poll. Label the actual source of the displayed balance.
        long stamp = q.Stamp;
        bool synced = slot.SignedIn && live != null && live.Stamp == stamp && AccountLedger.Same(live, q) ||
            accounts.Matches(q).Any(l => l.Owner == slot.Person.Id && l.Automatic && l.Snapshot.Stamp == stamp) ||
            accounts.SyncedLimit(slot.Person.Id, q);
        var source = synced ? T("末次同步", "Synced") : T("本机记录", "Local");
        return source + " " + (slot.IsCurrent ? Clock(stamp) : DateLabel(stamp)) + " · " + AccountAgeLabel(Now - stamp);
    }
    string AccountWindowHint(ResourceSlot slot, Limit q) => slot.RefreshPending ? PendingForecast.Detail :
        MonitorRules.WindowLabel(q) + T($" · 剩余 {QuotaPercent(q.Left)} · 已用 {QuotaPercent(q.Used)}\n预定重置 ",
            $" · {QuotaPercent(q.Left)} left · {QuotaPercent(q.Used)} used\nScheduled reset ") + When(q.Reset) + "\n" + AccountTimestamp(slot, q);

    FrameworkElement ResourcesBanner(List<ResourceSlot> slots)
    {
        var totals = new ResourceSummary(slots);
        var next = totals.Eligible.FirstOrDefault();
        var byTokens = totals.WithTokens;
        var byValue = totals.WithValue;
        string Coverage(int n) => n == 0 ? (totals.Eligible.Count == 0 ? T("暂无可用周期", "No eligible cycles") : T("样本不足", "More data needed")) :
            T($"计入 {n}/{slots.Count} 个账号", $"{n}/{slots.Count} included");
        var tokenNote = Coverage(byTokens.Count);
        if (byTokens.Count > 0 && totals.Missing > 0)
            tokenNote += T($" · {totals.Missing} 个样本不足", $" · {totals.Missing} need data");
        const string light = "#D6E5FB", mint = "#7AEDD9";
        FrameworkElement Value(string symbol, string title, string value, string foot, string tip, string color)
        {
            var label = Row(Icon(symbol, color, 16), Pad(Txt(title, 12.5, light, true), 7));
            var text = new Viewbox
            {
                Height = 34,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = Txt(value, 23, W, true)
            };
            return Tip(Mid(Stack(FitMetric(label), Pad(text, 0, 4), Pad(FitMetric(Txt(foot, 12, light)), 0, 3))), tip);
        }
        var tokens = Value("token", T("预计可用 Token", "Est. available tokens"), totals.RefreshPending || byTokens.Count == 0 ? "—" : Num((double)totals.Tokens),
            totals.RefreshPending ? PendingForecast.Detail : tokenNote, ResourceCoverage(totals, slots.Count), mint);
        var valueNote = byValue.Count > 0 && byTokens.SequenceEqual(byValue) ?
            Cny(totals.Value) + (totals.Saved > 0 ? T($" · 含 {totals.Saved} 个快照", $" · {totals.Saved} saved") : T(" · 仅当前账号", " · Current only")) :
            Coverage(byValue.Count);
        var dollars = Value("wallet", T("预计可用 API 等值", "Est. available USD"), totals.RefreshPending || byValue.Count == 0 ? "—" : USD(totals.Value),
            totals.RefreshPending ? PendingForecast.Detail : valueNote, totals.RefreshPending ? PendingForecast.Detail :
            ResourceHelp + T("\n缺少定价的样本不折算等值。仅为本机价格折算，不能兑换为余额。", "\nUnpriced samples are excluded. Estimated at local rates. No cash value."), "#A4CDFF");
        string nextHint = next == null ? T("暂无可参考的重置周期", "No reset scheduled") :
            next.Person.Name + " · " + PlanLabel(next.Period.Window.Plan) + "\n" + AccountWindowHint(next, next.NextReset);
        var when = Value("time", T("距下一次重置", "Next reset in"), next == null ? "—" : ResourceAge(next.NextReset.Reset - Now, true),
            next == null ? T("等待有效快照", "Awaiting snapshot") : DateLabel(next.NextReset.Reset) + " · " + next.Person.Name + " · " + MiniLimits.Scope(next.NextReset), nextHint, mint);
        FrameworkElement Rule() => Mid(new Border { Background = B("#6394B8E5"), Height = 61 });
        var banner = new Grid { MinHeight = 108, Height = Math.Max(108, Math.Ceiling(92 * FontScale)) };
        banner.Children.Add(new BannerSurface(Dark));
        banner.Children.Add(Col("1* 1 1* 1 1.06*", Pad(tokens, 19, 0, 10), Rule(), Pad(dollars, 19, 0, 10), Rule(), Pad(when, 19, 0, 13)));
        return banner;
    }

    FrameworkElement AccountListControls(int total, int unknown)
    {
        var sort = Switcher(new[] { HistoryOnly ? T("最近记录优先", "Latest first") : T("当前账号优先", "Current first"),
            T("按重置时间", "Reset time") }, resourceSort, i =>
        {
            if (resourceSort == i)
                return;
            resourceSort = i;
            Render(false);
        }, true);
        var left = Row(Txt(T("账号", "Accounts"), 15, Ink, true), Pad(Chip(T(total + " 个", N(total)), Sub, Light), 8));
        if (unknown > 0)
            left.Children.Add(Pad(ButtonEl(Row(Txt(T($"待归属 {unknown}", $"Unassigned {unknown}"), 12, Purple, true), Pad(Icon("next", Purple, 13), 4)),
            () => { pendingOnly = true; pendingPage = 0; Render(true); }, T("只看待归属周期", "Show unassigned cycles"), Tint, 9, 5), 10));
        return Col("* a", Pad(FitMetric(left), 0, 0, 10), sort);
    }

    List<AccountPeriod> PendingFilter(List<AccountPeriod> pending)
    {
        var now = Now;
        return pending.Where(p => (pendingTier == null || p.Window.Plan == pendingTier) &&
            (pendingStatus == 0 || pendingStatus == 1 && p.Window.Reset > now || pendingStatus == 2 && p.Window.Reset <= now)).ToList();
    }
    FrameworkElement PendingTools(List<AccountPeriod> pending)
    {
        var tools = OptionsRow();
        var status = Switcher(new[] { T("全部周期", "All cycles"), T("未到期", "Active"), T("已到期", "Expired") }, pendingStatus, i =>
        {
            if (i == pendingStatus)
                return;
            pendingStatus = i;
            pendingPage = 0;
            Render(false);
        }, true);
        tools.Children.Add(Pad(status, 0, 0, 14, 3));
        var keys = pending.Select(x => x.Window.Plan).Distinct().OrderBy(PlanRank).ThenBy(k => k).ToList();
        if (keys.Count > 1 || pendingTier != null)
        {
            var tierRow = OptionsRow();
            void Add(string? key)
            {
                var title = key == null ? T("全部套餐", "All plans") : PlanLabel(key);
                var b = FilterButton(title, T("待归属 · ", "Unassigned · ") + title, false, () =>
                {
                    if (pendingTier == key)
                        return;
                    pendingTier = key;
                    pendingPage = 0;
                    Render(false);
                });
                b.Height = Math.Max(26, Math.Ceiling(24 * FontScale));
                b.FontSize = 12 * FontScale;
                b.Padding = Sp(9, 0, 9);
                b.MaxWidth = 112;
                System.Windows.Automation.AutomationProperties.SetAutomationId(b, "segment:pending-tier#" + (key ?? "all"));
                tierRow.Children.Add(b);
            }
            Add(null);
            foreach (string k in keys)
                Add(k);
            var strip = FilterStrip(tierRow, T("待归属套餐", "Unassigned plans"));
            SetOption(strip, pendingTier == null ? 0 : keys.IndexOf(pendingTier) + 1);
            tools.Children.Add(Pad(strip, 0, 0, 0, 3));
        }
        return Pad(tools, 0, 12, 0, 3);
    }

    // Use the preview ledger's detached lists. No changes reach the signed-in
    // account, and the preview returns to the same filters, page and scroll.
    async Task PreviewResources(Func<string, Task> shot)
    {
        if (preview == null || page != 6)
            throw new InvalidOperationException(T("资源检查仅在账号用量预览运行。", "Resource checks require the account preview."));
        var original = accounts;
        var keep = (accountFocus, accountScope, resourceSort, pendingPage, ownedPage, pendingOnly, pendingStatus, pendingTier);
        var offset = scroller.VerticalOffset;
        try
        {
            accounts = new AccountLedger
            {
                Salt = original.Salt,
                LastId = original.LastId,
                People = original.People.ToList(),
                Links = original.Links.ToList(),
                Limits = original.Limits.ToList(),
                Unconfirmed = original.Unconfirmed.ToList()
            };
            RebindWindows(Now);
            var present = Active()!;
            var now = Now;
            long reset = now + 7200;
            while (windows.Any(w => Math.Abs(w.Reset - reset) < 60))
                reset += 600;
            var fresh = new Limit(reset, 10080, 42, present.Plan, now - 900);
            var older = fresh with
            {
                Reset = reset + 86400,
                Stamp = now - 5400,
                Used = 78
            };
            var expired = fresh with
            {
                Reset = now - 129600,
                Stamp = now - 130000,
                Used = 83
            };
            var y = new AccountProfile(-1, null, T("测试 A", "Sample A"));
            var z = new AccountProfile(-2, null, T("测试 B", "Sample B"));
            var samePlan = BuildResourceSlots(new[]{
                new AccountPeriod(older,y,true),new AccountPeriod(fresh,y,true),
                new AccountPeriod(expired,z,true)
            });
            StateTests.Check(samePlan.Count == 2 && samePlan[0].Period.Window == fresh, "one newest period per account");
            StateTests.Check(samePlan[1].IsExpired && samePlan[1].TokensLeft == null && samePlan[1].ValueLeft == null,
                "expired account excluded from estimates");
            var conflict = BuildResourceSlots(new[]{
                new AccountPeriod(fresh,y,true),new AccountPeriod(fresh with{Reset=reset+10},z,true)
            });
            StateTests.Check(conflict.All(c => c.Conflict && c.ValueLeft == null && c.TokensLeft == null), "ambiguous estimate excluded");
            var cap = new Limit(now + 1800, 300, 100, present.Plan, now);
            var saved = BuildResourceSlots(new[] { new AccountPeriod(fresh, y, true), new AccountPeriod(cap, y, true) }).Single();
            StateTests.Check(saved.Period.Window == fresh && saved.Other == fresh && saved.Effective == cap &&
                saved.TokensLeft == 0 && saved.ValueLeft == 0 && !saved.SignedIn, "saved caps constrain availability without changing attribution");
            var oldState = (accounts, liveWindows, offline, loginUnverified, accountId, refreshPending);
            try
            {
                accounts = AccountLedger.Load(null);
                accountId = accounts.Observe("preview-resource", present);
                var primary = new AccountPeriod(present, accounts.Find(accountId)!, true);
                ResourceSlot ReadSlot() => BuildResourceSlots(new[] { primary }).Single();
                liveWindows = new() { present, cap };
                offline = false;
                var connected = ReadSlot();
                offline = true;
                var cached = ReadSlot();
                StateTests.Check(connected.IsCurrent && !cached.IsCurrent && cached.SignedIn && cached.Effective == cap &&
                    cached.Other == present && cached.Period == primary && connected.TokensLeft == 0 && cached.TokensLeft == 0 &&
                    cached.ValueLeft == 0, "offline keeps the verified short cap and weekly accounting");
                liveWindows = new() { present, cap with { Used = 99 } };
                var insufficient = ReadSlot();
                StateTests.Check(insufficient.Effective.Minutes == 300 && insufficient.TokensLeft == null && insufficient.ValueLeft == null,
                    "positive short quota cannot use the weekly sample");
                refreshPending = true;
                StateTests.Check(ReadSlot() is { RefreshPending: true, SignedIn: false, IsCurrent: false, TokensLeft: null, ValueLeft: null },
                    "unconfirmed reset pauses the account estimate");
                refreshPending = false;
                loginUnverified = true;
                StateTests.Check(!ReadSlot().SignedIn && ReadSlot().Other == null, "unverified login cannot borrow an unsaved live cap");
                accounts.Observe("preview-resource", present with
                {
                    Stamp = now
                }, new() { cap });
                StateTests.Check(ReadSlot() is { SignedIn: false, Blocked: true, TokensLeft: 0 }, "unverified login retains the verified saved cap");
                loginUnverified = false;
                accountId = 0;
                StateTests.Check(!ReadSlot().SignedIn && ReadSlot().Effective == cap, "anonymous limits cannot replace saved readings");
            }
            finally { (accounts, liveWindows, offline, loginUnverified, accountId, refreshPending) = oldState; }
            var pending = windows.FirstOrDefault(p => p.Plan == present.Plan && p.Reset > now && !SameView(p, present) && !accounts.Matches(p).Any());
            var alt = accounts.Observe("preview-resource-alt", pending ?? fresh);
            accounts.Rename(alt, T("预览备用账号", "Backup account"));
            accountFocus = null;
            accountScope = resourceSort = pendingPage = pendingStatus = 0;
            pendingTier = null;
            pendingOnly = false;
            Render(true);
            await shot("-resources-test");
            var slots = ResourceSlots();
            StateTests.Check(slots.Count(s => s.Person.Id == alt) == 1 && slots.Select(s => s.Person.Id).Distinct().Count() == slots.Count, "resource uniqueness");
            StateTests.Check(slots.Where(s => !s.IsExpired).Select(s => s.NextReset.Reset).SequenceEqual(
                slots.Where(s => !s.IsExpired).Select(s => s.NextReset.Reset).OrderBy(s => s)), "nearest reset order");
            resourceSort = 1;
            Render(false);
            var remaining = accounts.Periods(windows, Now).Where(x => x.Owner == null).ToList();
            if (remaining.Count > 0)
            {
                var example = remaining.First();
                pendingOnly = true;
                pendingTier = example.Window.Plan;
                pendingStatus = example.Window.Reset > Now ? 1 : 2;
                Render(true);
                await shot("-pending-filter");
                var result = PendingFilter(remaining);
                StateTests.Check(result.Contains(example) && result.All(a => a.Owner == null && a.Window.Plan == pendingTier &&
                    (a.Window.Reset > Now) == (pendingStatus == 1)), "pending filters are independent of linked periods");
                ExitPendingList();
                StateTests.Check(!pendingOnly && page == 6, "pending list return");
            }
        }
        finally
        {
            accounts = original;
            (accountFocus, accountScope, resourceSort, pendingPage, ownedPage, pendingOnly, pendingStatus, pendingTier) = keep;
            Render(true);
            RestoreScroll(offset);
        }
    }
}
