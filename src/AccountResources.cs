using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace UsageDesk;

// Shared by the account list and the floating window. A cycle may contribute
// to the estimate only once. Never fall back to a previous, overlapping cycle.
internal sealed record ResourceSlot(AccountProfile Person, AccountPeriod Period,
    bool IsCurrent, bool IsExpired, bool Conflict, long? TokensLeft, decimal? ValueLeft);

public partial class Dashboard
{
    int resourceSort, pendingStatus;
    string? pendingTier;
    bool pendingOnly;

    List<ResourceSlot> ResourceSlots() => BuildResourceSlots(accounts.Periods(windows, Now));
    List<ResourceSlot> BuildResourceSlots(IEnumerable<AccountPeriod> source)
    {
        long now = Now;
        AccountPeriod Choose(IEnumerable<AccountPeriod> periods)
        {
            var active = periods.FirstOrDefault(IsActiveAccount);
            if (active != null)
                return active;
            var latest = periods.MaxBy(p => p.Window.Stamp)!;
            // A secondary reading can outlive a weekly reset. Once a weekly
            // cycle exists again, losing focus must not select the short one.
            var concurrent = periods.Where(p => p.Window.Reset > now &&
                p.Window.Plan == latest.Window.Plan && p.Window.Start <= now + 30);
            return concurrent.OrderByDescending(p => p.Window.Minutes == 10080)
                .ThenByDescending(p => p.Window.Minutes)
                .ThenByDescending(p => p.Window.Stamp).FirstOrDefault() ?? latest;
        }
        var choices = source.Where(p => p.Owner != null).GroupBy(p => p.Owner!.Id)
            .Select(g => Choose(g)).ToList();
        var rows = new List<ResourceSlot>(choices.Count);
        foreach (var p in choices)
        {
            var q = p.Window;
            bool current = IsActiveAccount(p), expired = q.Reset <= now;
            bool collision = p.Conflict || choices.Any(other => other.Owner!.Id != p.Owner!.Id && AccountLedger.Same(other.Window, q));
            long? tokens = null;
            decimal? value = null;
            if (!expired && !collision)
            {
                var sample = current ? currentSum : Totals.Sum(book.Collect(q, now), tariff, now, 0);
                tokens = q.Left <= 0 ? 0 : EstimateTokens(q, sample);
                value = q.Left <= 0 ? 0 : EstimateValue(q, sample);
            }
            rows.Add(new(p.Owner!, p, current && !fallback, expired, collision, tokens, value));
        }
        return rows.OrderBy(p => p.IsExpired).ThenBy(p => p.IsExpired ? -p.Period.Window.Reset : p.Period.Window.Reset)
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
    string AccountTimestamp(ResourceSlot slot)
    {
        var p = slot.Period;
        var q = p.Window;
        var observed = accounts.Matches(q).Where(l => l.Owner == slot.Person.Id && l.Automatic)
            .OrderByDescending(l => l.Snapshot.Stamp).FirstOrDefault()?.Snapshot.Stamp;
        // A newer usage event can carry a fresher percentage than the
        // last API poll. Label the actual source of the displayed balance.
        long stamp = q.Stamp;
        var source = observed == stamp ? T("末次同步", "Synced") : T("本机记录", "Local");
        return source + " " + (slot.IsCurrent ? Clock(stamp) : DateLabel(stamp)) + " · " + AccountAgeLabel(Now - stamp);
    }

    FrameworkElement ResourcesBanner(List<ResourceSlot> slots)
    {
        var liveSlots = slots.Where(s => !s.IsExpired && !s.Conflict).ToList();
        var next = liveSlots.FirstOrDefault();
        var byTokens = liveSlots.Where(s => s.TokensLeft.HasValue).ToList();
        var byValue = liveSlots.Where(s => s.ValueLeft.HasValue).ToList();
        var tokenTotal = byTokens.Sum(s => (decimal)s.TokensLeft!.Value);
        var valueTotal = byValue.Sum(s => s.ValueLeft!.Value);
        var snapshots = liveSlots.Count(s => !s.IsCurrent);
        string Coverage(int n) => n == 0 ? (liveSlots.Count == 0 ? T("暂无可用周期", "No eligible cycles") : T("待积累样本", "More data needed")) :
            T($"{n} 个账号计入" + (slots.Count > n ? $" · {slots.Count - n} 个未计入" : ""), $"{n} of {slots.Count} included");
        string inclusion = T($"共 {slots.Count} 个账号，{liveSlots.Count} 个未到期且归属明确，其中 {snapshots} 个为快照。\n" +
            "每个账号只取最近一轮。已到期、周期重合或样本不足时，不计入对应余量。\n其他设备和未同步的用量可能使实际可用额度更少。",
            $"{liveSlots.Count} of {slots.Count} accounts have a valid cycle, including {snapshots} saved snapshots.\nOnly the latest cycle per account is used. Expired, overlapping or incomplete cycles are excluded.\nUsage from other devices or unsynced requests may reduce the actual balance.");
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
        var tokens = Value("token", T("预计剩余 Token", "Est. tokens left"), byTokens.Count == 0 ? "—" : Num((double)tokenTotal),
            Coverage(byTokens.Count), inclusion, mint);
        var valueNote = byValue.Count > 0 && byTokens.SequenceEqual(byValue) ?
            Cny(valueTotal) + (byValue.Any(p => !p.IsCurrent) ? T($" · 含 {byValue.Count(p => !p.IsCurrent)} 个快照", $" · {byValue.Count(p => !p.IsCurrent)} saved") : T(" · 仅当前账号", " · Current only")) :
            Coverage(byValue.Count);
        var dollars = Value("wallet", T("预计剩余 API 等值", "Est. USD left"), byValue.Count == 0 ? "—" : USD(valueTotal),
            valueNote, inclusion + T("\n仅为本机价格折算，不能兑换为余额。", "\nEstimated at local rates. No cash value."), "#A4CDFF");
        string nextHint = next == null ? T("暂无可参考的重置周期", "No reset scheduled") :
            next.Person.Name + " · " + PlanLabel(next.Period.Window.Plan) + T($"\n预计 {When(next.Period.Window.Reset)} 重置\n", $"\nExpected reset {When(next.Period.Window.Reset)}\n") + AccountTimestamp(next);
        var when = Value("time", T("距下一次重置", "Next reset in"), next == null ? "—" : ResourceAge(next.Period.Window.Reset - Now, true),
            next == null ? T("等待有效快照", "Awaiting snapshot") : DateLabel(next.Period.Window.Reset) + " · " + next.Person.Name, nextHint, mint);
        FrameworkElement Rule() => Mid(new Border { Background = B("#6394B8E5"), Height = 61 });
        var banner = new Grid { MinHeight = 108, Height = Math.Max(108, Math.Ceiling(92 * FontScale)) };
        banner.Children.Add(new BannerSurface(Dark));
        banner.Children.Add(Col("1* 1 1* 1 1.06*", Pad(tokens, 19, 0, 10), Rule(), Pad(dollars, 19, 0, 10), Rule(), Pad(when, 19, 0, 13)));
        return banner;
    }

    FrameworkElement AccountListControls(int total, int unknown)
    {
        var sort = Switcher(new[] { T("当前账号优先", "Current first"), T("按重置时间", "Reset time") }, resourceSort, i =>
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
        var people = accounts.People;
        var links = accounts.Links;
        var keep = (accountFocus, accountScope, resourceSort, pendingPage, ownedPage, pendingOnly, pendingStatus, pendingTier);
        var offset = scroller.VerticalOffset;
        try
        {
            accounts.People = people.ToList();
            accounts.Links = links.ToList();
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
            StateTests.Check(slots.Where(s => !s.IsExpired).Select(s => s.Period.Window.Reset).SequenceEqual(
                slots.Where(s => !s.IsExpired).Select(s => s.Period.Window.Reset).OrderBy(s => s)), "nearest reset order");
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
            accounts.People = people;
            accounts.Links = links;
            (accountFocus, accountScope, resourceSort, pendingPage, ownedPage, pendingOnly, pendingStatus, pendingTier) = keep;
            Render(true);
            RestoreScroll(offset);
        }
    }
}
