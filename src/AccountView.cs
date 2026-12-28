using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Collections.Generic;

namespace UsageDesk;

internal static class AccountRange
{
    internal static long Start(long now, int dayCount)
    {
        if (dayCount < 1)
            throw new ArgumentOutOfRangeException(nameof(dayCount));
        return Midnight(now.Local().Date.AddDays(1 - dayCount), TimeZoneInfo.Local);
    }

    internal static long Midnight(DateTime day, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);
        // In a few time zones the DST transition occurs at midnight. Prefer
        // the first occurrence of a repeated hour or the first valid minute.
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUnixTimeSeconds();
    }

    // A merged anchor may be 30 seconds later than the displayed reset.
    // Keep the journal's 10-second tail too, then filter by each row's time.
    internal static bool CanOverlap(Limit q, long since) => q.Reset + 30 + 10 > since;

    internal static List<Entry> Rows(IEnumerable<AccountPeriod> items, Func<Limit, List<Entry>> read,
        long since, long now) => items.Where(p => !p.Conflict && CanOverlap(p.Window, since))
        .SelectMany(p => read(p.Window)).Where(r => r.Time >= since && r.Time <= now)
        .DistinctBy(r => r.Id).ToList();
}

public partial class Dashboard
{
    AccountLedger accounts;
    int accountId, accountScope, pendingPage;
    int? accountFocus;
    bool accountOverlap, returnAccounts;
    double accountsY, accountListY;
    bool IsActiveAccount(AccountPeriod p) => !HistoryOnly && !CheckingIdentity && accountId > 0 &&
        p.Owner?.Id == accountId && SameView(p.Window, Active());
    string ActiveAccountLabel() => CheckingIdentity ? T("身份待确认", "Unverified") : Active() == null ? "" :
        accounts.Find(accountId)?.Name ?? T("当前账号", "Current account");
    string ViewAccountLabel()
    {
        if (picked == null)
            return ActiveAccountLabel() is { Length: > 0 } name ? name : T("账号用量", "Accounts");
        var links = accounts.Matches(picked);
        return links.Count == 1 && accounts.Find(links[0].Owner) is { } p ? p.Name + T(" · 历史", " · Past cycle") : T("历史周期", "Past cycle");
    }
    void ShowAccounts()
    {
        if (mini)
            ToggleMini();
        if (page == 6)
        {
            if (pendingOnly)
                ExitPendingList();
            else
                FocusAccount(null);
            return;
        }
        bool goBack = returnAccounts;
        if (goBack && picked != null)
        {
            picked = null;
            period = 0;
        }
        if (!goBack)
        {
            accountFocus = null;
            accountsY = 0;
            pendingOnly = false;
        }
        Go(6);
        RestoreScroll(accountsY);
    }
    void FocusAccount(int? id)
    {
        if (accountFocus == id)
            return;
        if (id != null)
        {
            accountListY = scroller.VerticalOffset;
            pendingOnly = false;
        }
        accountFocus = id;
        ownedPage = 0;
        Render(true);
        if (id == null)
            RestoreScroll(accountListY);
    }
    void ExitPendingList()
    {
        if (!pendingOnly)
            return;
        pendingOnly = false;
        Render(true);
    }
    void OpenAccountPeriod(Limit q)
    {
        accountsY = scroller.VerticalOffset;
        returnAccounts = true;
        SetWindow(SameView(q, Active()) ? null : q);
    }
    void AccountChanged()
    {
        DataChanged();
        if (accountFocus != null && accounts.Find(accountFocus.Value) == null)
            accountFocus = null;
        Render(false);
        Notify(accounts.SaveFailed ? T("账号信息暂时无法保存", "Could not save account details") : T("本机账号信息已更新", "Local account updated"));
    }
    FrameworkElement? accountToolsHost;
    Border? accountSelector;
    TextBlock? accountScopeTitle;
    FrameworkElement? accountScopeTools, accountReturnTools;
    bool accountsDark, accountsHistoryOnly;
    Button? accountExport;
    static string[] scopes => English ? new[] { "Latest", "Today", "7 days", "30 days" } :
        new[] { "最近一轮", "今天", "近 7 天", "近 30 天" };
    bool accountsEnglish;
    void AccountTools()
    {
        if (accountToolsHost == null || accountsDark != Dark || accountsEnglish != English ||
            accountsHistoryOnly != HistoryOnly || !ReferenceEquals(container.Child, accountToolsHost))
        {
            accountsDark = Dark;
            accountsEnglish = English;
            accountsHistoryOnly = HistoryOnly;
            accountSelector = Switcher(scopes, accountScope, i =>
            {
                if (i == accountScope)
                    return;
                accountScope = i;
                Render(false);
            });
            accountScopeTitle = Txt("", 12.5, Sub, true);
            accountScopeTitle.MaxWidth = 132;
            accountScopeTools = Row(accountScopeTitle, Pad(accountSelector, 10));
            accountReturnTools = Row(ActionButton(T("返回账号", "Accounts"), ExitPendingList, "back"), Pad(Txt(T("仅显示尚未关联账号的历史周期", "Unassigned cycles only"), 12.5, Sub), 12));
            var left = new Grid();
            left.Children.Add(accountScopeTools);
            left.Children.Add(accountReturnTools);
            accountExport = Tip(ActionButton(T("导出明细", "Export"), Export, "save", true), T("只导出所选账号和时段的匿名请求   Ctrl+E", "Export anonymous requests for this account and range   Ctrl+E"));
            var refresh = Tip(ActionButton(HistoryOnly ? T("扫描本机记录", "Scan local logs") :
                T("同步当前账号", "Sync current"), Manual, "refresh"), RefreshText);
            accountToolsHost = Pad(Col("* a", Pad(FitMetric(left), 0, 0, 10), Row(refresh, Pad(accountExport, 10))), 22, 13, 22, 13);
        }
        var selected = accountFocus is int id ? accounts.Find(id) : null;
        accountScopeTitle!.Text = selected?.Name ?? T("用量范围", "Range");
        accountScopeTitle.Foreground = B(selected == null ? Sub : Purple);
        accountScopeTitle.ToolTip = selected == null ? null : T($"所选账号 · {selected.Name}", $"Selected account · {selected.Name}");
        accountScopeTools!.Visibility = pendingOnly ? Visibility.Collapsed : Visibility.Visible;
        accountReturnTools!.Visibility = pendingOnly ? Visibility.Visible : Visibility.Collapsed;
        accountExport!.Visibility = accountFocus.HasValue ? Visibility.Visible : Visibility.Collapsed;
        SetOption(accountSelector!, accountScope);
        if (container.Child != accountToolsHost)
            container.Child = accountToolsHost;
    }
    // Only assigned cycles contribute to multi-period totals. A shared window is
    // shown separately for each confirmed percentage, never counted twice.
    static long AccountStart(int scope, long? at = null) => scope switch
    {
        1 => AccountRange.Start(at ?? Now, 1),
        2 => AccountRange.Start(at ?? Now, 7),
        3 => AccountRange.Start(at ?? Now, 30),
        _ => 0
    };
    IEnumerable<AccountPeriod> RecentPeriods(IEnumerable<AccountPeriod> items)
    {
        var latest = items.OrderByDescending(p => p.Window.Stamp);
        var start = AccountStart(accountScope);
        return accountScope == 0 ? latest.Take(1) : latest.Where(p => AccountRange.CanOverlap(p.Window, start));
    }
    List<Entry> AccountRows(IEnumerable<AccountPeriod> items, int scope, long? at = null)
    {
        long now = at ?? Now;
        return AccountRange.Rows(items, q => book.Collect(q, now), AccountStart(scope, now), now);
    }
    Totals ActiveToday(long now)
    {
        long since = AccountStart(1, now);
        var rows = accountId == 0
            ? currentRows.Where(r => r.Time >= since && r.Time <= now).ToList()
            : AccountRows(accounts.Periods(windows, now).Where(p => p.Owner?.Id == accountId), 1, now);
        return Totals.Sum(rows, tariff, now, 0);
    }
    TextBlock AccountNote(string text, string? color = null)
    {
        var note = Txt(text, 12.5, color ?? Sub);
        note.TextWrapping = TextWrapping.Wrap;
        note.LineHeight = Math.Max(20, Math.Ceiling(18 * FontScale));
        return note;
    }
    FrameworkElement AccountBalance(ResourceSlot slot)
    {
        if (slot.RefreshPending)
            return Mid(FitMetric(Txt(PendingForecast.Detail, 13, Sub, true)));
        var expired = slot.IsExpired;
        FrameworkElement Reading(Limit q, bool primary)
        {
            string color = expired ? Sub : q.Left <= 15 ? Warm : Teal;
            string title = MonitorRules.WindowLabel(q) + (expired ? T("末次剩余", " · Last") : T("剩余", ""));
            var amount = Row(Txt(title, 12, Sub), Pad(Txt(QuotaPercent(q.Left), primary ? 19 : 15, color, true), 7));
            if (English)
                amount.Children.Add(Pad(Txt("left", 12, Sub), 4));
            var reset = Txt((expired ? T("原定 ", "Due ") : T("重置 ", "Reset ")) + DateLabel(q.Reset), 11.5, Sub);
            var head = Col("1.08* 1*", Pad(FitMetric(amount), 0, 0, 8), End(FitMetric(reset)));
            var bar = Bar(q.Left / 100, expired ? Dim : q.Left <= 15 ? Gold : Sea, primary ? 5 : 3);
            return Tip(Stack(head, Pad(bar, 0, 4)), AccountWindowHint(slot, q));
        }
        var cell = Stack(Reading(slot.Effective, true));
        if (slot.Other != null)
            cell.Children.Add(Pad(Reading(slot.Other, false), 0, 9));
        else
            cell.Children.Add(Pad(Txt(T($"已用 {QuotaPercent(slot.Effective.Used)}", $"{QuotaPercent(slot.Effective.Used)} used"), 12, Sub), 0, 8));
        return Mid(cell);
    }
    FrameworkElement AccountCard(ResourceSlot slot, List<AccountPeriod> list, bool detail)
    {
        var person = slot.Person;
        var last = slot.Period;
        var q = last.Window;
        bool here = slot.IsCurrent, expired = slot.IsExpired;
        var owner = Tip(Txt(person.Name, 16, Ink, true), person.Name);
        owner.MaxWidth = 170;
        var state = slot.RefreshPending ? T("额度待更新", "Quota pending") :
            here ? T("当前登录", "Signed in") : slot.SignedIn ? T("当前账号 · 离线快照", "Current · Offline") :
            expired ? T("已到期 " + ResourceAge(Now - q.Reset, true), Now - q.Reset < 60 ? "Just expired" : "Expired " + AccountAgeLabel(Now - q.Reset)) :
            last.Automatic ? T("上次快照", "Snapshot") : T("手动归属", "Manual");
        var accent = slot.SignedIn ? Purple : Teal;
        var badge = Box(Txt(person.Id.ToString("00"), person.Id < 100 ? 13 : 10, accent, true), slot.SignedIn ? Tint : Aqua, 9, 0);
        badge.Width = 34;
        badge.Height = 34;
        ((TextBlock)badge.Child).TextAlignment = TextAlignment.Center;
        var edit = Tool("edit", T("修改本机备注", "Edit local nickname"), () => EditAccount(person));
        var title = Col("a a a a *", badge, Pad(owner, 10), Pad(edit, 2), Pad(Chip(PlanLabel(q.Plan), Sub, Light), 6),
            Pad(Tip(Chip(state, here ? Teal : expired ? Warm : Sub, here ? Aqua : Light), state), 8, 0, 8));
        title.HorizontalAlignment = HorizontalAlignment.Left;
        var right = detail ? ActionButton(T("全部账号", "All accounts"), () => FocusAccount(null), "back") :
            ButtonEl(Row(Txt(T("查看详情", "Details"), 12.5, Purple, true), Pad(Icon("next", Purple, 14), 5)), () => FocusAccount(person.Id), T("查看此账号的历史周期", "View cycles for this account"), Clear, 5, 6);
        var chosen = accountScope == 0 ? new List<AccountPeriod> { last } : RecentPeriods(list).ToList();
        var entries = AccountRows(chosen, accountScope);
        var sum = Totals.Sum(entries, tariff, Now, 0);
        if (detail)
        {
            exportList = entries.OrderBy(r => r.Time).ThenBy(r => r.Id).ToList();
            stats = sum;
            accountExport!.IsEnabled = exportList.Count > 0;
        }
        var quotaCell = AccountBalance(slot);
        var shown = chosen.Count == 0 || !chosen.All(x => x.Conflict);
        FrameworkElement Value(string title, string value, string sub, string hint)
        {
            var amount = Txt(value, 20, Ink, true);
            var fit = new System.Windows.Controls.Viewbox
            {
                Child = amount,
                Height = 30,
                HorizontalAlignment = HorizontalAlignment.Left,
                StretchDirection = StretchDirection.DownOnly
            };
            return Tip(Mid(Stack(FitMetric(Txt(title, 12.5, Sub)), Pad(fit, 0, 1), Pad(FitMetric(Txt(sub, 12, Sub)), 0, 4))), hint);
        }
        string usageScope = accountScope == 0 ? MonitorRules.WindowLabel(q) : scopes[accountScope];
        var token = Value(T(usageScope + " · Token", "Tokens · " + usageScope), shown ? Num(sum.All) : "—", shown ? N(sum.Calls) + T(" 次请求", sum.Calls == 1 ? " request" : " requests") : T("周期归属冲突", "Cycle conflict"),
            T($"总计 {N(sum.All)} Token\n净用量 {N(sum.Net)} · 缓存命中 {Pct(sum.Hit)}", $"{N(sum.All)} total tokens\n{N(sum.Net)} net · Cache hit {Pct(sum.Hit)}"));
        var cost = Value(T(usageScope + " · API 等值", "Est. USD · " + usageScope), shown ? Cash(sum) : "—", shown ? Converted(sum) : T("暂不计入", "Excluded"), T("按本机记录和价格表估算", "Based on local activity and the rate card"));
        var metrics = Col("1.68* 1 1* .96*", Pad(quotaCell, 0, 0, 21), new Border { Background = B(Line) }, Pad(token, 21), Pad(cost, 12));
        var summary = Stack(Col("* a", FitMetric(title), right), Pad(metrics, 0, 15, 0, 14), Divider());
        string label = slot.RefreshPending ? T("可用量估算暂停", "Estimate paused") :
            expired ? T("已到期，未计入余量", "Expired, excluded") : slot.Conflict ? T("周期冲突，未计入余量", "Cycle conflict, excluded") :
            slot.Blocked ? OtherQuotaLabel(slot.Effective) + (here ? T(" · 当前受限", " · Blocked") : T(" · 快照受限", " · Blocked at last sync")) :
            slot.TokensLeft == null && slot.ValueLeft == null ? MonitorRules.WindowLabel(slot.Effective) + T("样本不足，暂不估算", " · More data needed") :
            T("预计可用  ", "Est. available  ") + (slot.TokensLeft is long tokens ? Num(tokens) + T(" Token", " tokens") : T("Token 暂缺", "Tokens unavailable")) +
                " · " + (slot.ValueLeft is decimal usd ? USD(usd) : T("等值暂缺", "Value unavailable"));
        var stamp = AccountTimestamp(slot);
        string note = AccountWindowHint(slot, slot.Effective) + "\n" +
            T($"近 30 天有 {list.Count} 个周期。", $"Cycles in 30 days: {list.Count}. ") +
            (last.Automatic ? T("已通过客户端登录信息确认。", "Confirmed by sign-in.") : T("该记录由本机用户手动关联。", "Assigned manually.")) +
            (here ? "" : T("其余设备的使用可能尚未同步。", " Other devices may have newer activity."));
        var meta = Tip(Col("12 *", Dot(here ? Sea : expired ? Gold : Dim, 6), FitMetric(Txt(stamp, 12, Sub))), note);
        summary.Children.Add(Pad(Col("* a", Pad(meta, 0, 0, 10),
            Tip(End(Txt(label, 12, slot.Blocked || slot.Conflict ? Warm : Sub, slot.Blocked)), ResourceHelp)), 0, 9));
        if (slot.Conflict || chosen.Any(p => p.Conflict))
            summary.Children.Add(Pad(AccountNote(T("同一重置周期对应多个账号。仅展示各自同步的额度，无法区分的本机用量已排除。", "Multiple accounts share a reset time. Each balance is shown separately. Ambiguous requests are excluded."), Warm), 0, 9));
        if (detail && shown)
        {
            var metrics2 = Col("1* 1.18* 1* .85*", Txt(T("缓存命中  ", "Hit rate  ") + Pct(sum.Hit), 12, Sub), Txt(T("非缓存输入  ", "Uncached  ") + Num(sum.Input - sum.Cache), 12, Sub),
                Txt(T("模型输出  ", "Output  ") + Num(sum.Output), 12, Sub), End(Txt(T("净用量  ", "Net  ") + Num(sum.Net), 12, Sub)));
            summary.Children.Add(Pad(Box(metrics2, Light, 7, 10), 0, 11));
        }
        var shell = PanelCard(summary, 15);
        if (slot.SignedIn)
            shell.BorderBrush = B(UiStyle.Hex(UiStyle.Mix(UiStyle.Decode(Card), UiStyle.Decode(Purple), Dark ? .52 : .34)));
        return shell;
    }
    int ownedPage;
    FrameworkElement AccountPeriods(List<AccountPeriod> source, bool pending)
    {
        if (pending && pendingTier != null && !source.Any(p => p.Window.Plan == pendingTier))
        {
            pendingTier = null;
            pendingPage = 0;
        }
        var data = pending ? PendingFilter(source) : source;
        var list = Stack();
        const int size = 6;
        var pager = pending ? Pager(data.Count, ref pendingPage, n => { pendingPage = n; Render(false); }, size) :
            Pager(data.Count, ref ownedPage, n => { ownedPage = n; Render(false); }, size);
        string count = data.Count == source.Count ? T($"{data.Count} 个", N(data.Count)) : $"{data.Count} / {source.Count}";
        var title = Row(Txt(pending ? T("待归属周期", "Unassigned cycles") : T("账号周期", "Account cycles"), 15, Ink, true), Pad(Chip(count, Sub, Light), 9));
        list.Children.Add(Col("* a", title, pager));
        if (pending)
        {
            list.Children.Add(Pad(AccountNote(T("核对套餐和重置时间后点「归属」。未确认的周期不会计入账号合计。", "Check the plan and reset time, then choose Assign. Unassigned cycles are excluded from totals.")), 0, 6));
            list.Children.Add(PendingTools(source));
            if (data.Count == 0)
            {
                var reset = ActionButton(T("清除筛选", "Clear filters"), () => { pendingTier = null; pendingStatus = pendingPage = 0; Render(false); });
                list.Children.Add(Pad(Col("* a", Txt(T("当前筛选下没有待归属周期", "No matching unassigned cycles"), 13, Sub), reset), 0, 10));
                return PanelCard(list, 16);
            }
        }
        const string spec = ".92* 1.2* 1.23* .93* 1.02* 1.14* 82";
        list.Children.Add(HeadRow(Col(spec, Txt(T("套餐", "Plan"), 12, Sub), Txt(T("预定重置", "Reset"), 12, Sub), Txt(T("末次记录", "Last seen"), 12, Sub),
            End(Txt(T("已用额度", "Used"), 12, Sub)), End(Txt(T("周期 Token", "Tokens"), 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, Sub)), End(Txt(T("归属", "Link"), 12, Sub)))));
        int i = 0;
        foreach (var p in data.Skip((pending ? pendingPage : ownedPage) * size).Take(size))
        {
            var q = p.Window;
            var t = Totals.Sum(AccountRows(new[] { p }, 0), tariff, Now, 0);
            bool canOpen = !p.Conflict && (t.Calls > 0 || SameView(q, Active()));
            string usageCaption = q.Reset <= Now ? T("已到期", "Expired") : T($"余 {QuotaPercent(q.Left)}", $"{QuotaPercent(q.Left)} left");
            var spent = Mid(Stack(End(Txt(QuotaPercent(q.Used), 12.5, q.Used >= 90 ? Warm : Ink, true)), End(FitMetric(Txt(usageCaption, 11.5, Sub)))));
            string color = canOpen ? Purple : Sub;
            FrameworkElement Cell(string label, string tone, bool bold = false) => FitMetric(Txt(label, 12.5, tone, bold));
            var cells = Col(".92* 1.2* 1.23* .93* 1.02* 1.14*",
                Mid(Stack(Cell(PlanLabel(q.Plan), color, true), Cell(MiniLimits.Scope(q), Sub))), Cell(DateLabel(q.Reset), Ink), Cell(DateLabel(q.Stamp), Sub),
                spent, End(Cell(p.Conflict ? "—" : Num(t.All), Ink, true)), End(Cell(p.Conflict ? "—" : Cash(t), Ink, true)));
            var open = FullRow(cells, () => OpenAccountPeriod(q), canOpen ? T("打开该周期的用量概览", "View usage for this cycle") : T("该周期暂无可区分的本机请求", "No attributable requests for this cycle"), 50);
            open.Padding = Sp(6, 0, 6);
            open.IsEnabled = canOpen;
            var action = p.Automatic ? (FrameworkElement)Chip(p.Conflict ? T("冲突", "Conflict") : T("已确认", "Verified"), p.Conflict ? Warm : Teal, p.Conflict ? Light : Aqua) :
                ButtonEl(Txt(pending ? T("归属", "Assign") : T("调整", "Edit"), 12.5, Purple, true), () => EditOwner(p), pending ? T("归入本机账号", "Assign to a local account") : T("调整或取消手动归属", "Change or remove the assignment"), Tint, 10, 4);
            if (i++ > 0)
                list.Children.Add(Divider());
            list.Children.Add(Col("* 82", open, Pad(End(Mid(action)), 0, 0, 6)));
        }
        return PanelCard(list, 16);
    }
    UIElement AccountsView()
    {
        exportList = new();
        stats = new();
        var periods = accounts.Periods(windows, Now);
        var pending = periods.Where(p => p.Owner == null).ToList();
        var groups = periods.Where(p => p.Owner != null).ToLookup(p => p.Owner!.Id);
        var root = Stack();
        if (accountFocus.HasValue && !groups.Contains(accountFocus.Value))
        {
            accountFocus = null;
            AccountTools();
        }
        var detail = accountFocus != null;
        if (pendingOnly && (pending.Count == 0 || detail))
        {
            pendingOnly = false;
            AccountTools();
        }
        if (!detail)
            accountExport!.Visibility = Visibility.Collapsed;
        if (accounts.SaveFailed)
            root.Children.Add(Pad(AccountNote(T("本地账号文件无法读写，本次更改可能无法保存。", "Cannot access the local account file. Changes may be lost."), Warm), 0, 0, 0, 9));
        if (CheckingIdentity)
            root.Children.Add(Pad(AccountNote(T("登录身份待确认，仅显示已保存的账号记录。", "Verifying sign-in. Only saved account records are shown."), Warm), 0, 0, 0, 9));
        if (!pendingOnly)
        {
            var slots = BuildResourceSlots(periods);
            if (!detail && slots.Count == 0)
                root.Children.Add(Pad(Empty(HistoryOnly ? T("暂无已关联账号。扫描本机记录后，可为历史周期指定归属。", "No linked accounts. Scan local logs, then assign a past cycle.") :
                    T("暂无已确认账号。请登录 Codex 后同步，或指定历史周期的归属。", "No linked accounts. Sign in to Codex and sync, or assign a past cycle.")), 0, 0, 0, 12));
            if (!detail && slots.Count > 0)
            {
                root.Children.Add(Pad(ResourcesBanner(slots), 0, 0, 0, 11));
                root.Children.Add(Pad(AccountListControls(slots.Count, pending.Count), 1, 0, 1, 10));
                if (resourceSort == 0)
                    slots = slots.OrderByDescending(p => p.SignedIn).ThenByDescending(p => p.Period.Window.Stamp).ToList();
            }
            foreach (var slot in slots.Where(s => !detail || s.Person.Id == accountFocus))
            {
                var data = groups[slot.Person.Id].ToList();
                root.Children.Add(Pad(AccountCard(slot, data, detail), 0, 0, 0, 16));
                if (detail)
                    root.Children.Add(Pad(AccountPeriods(data, false), 0, 0, 0, 12));
            }
        }
        if (!detail && pending.Count > 0)
            root.Children.Add(Pad(AccountPeriods(pending, true), 0, 0, 0, 12));
        if (detail)
            root.Children.Insert(0, Pad(AccountNote(T("时段筛选仅影响本机用量和导出。各项额度独立重置，任一耗尽即受限。", "The range filters local usage and exports only. Each limit resets separately.")), 2, 0, 2, 12));
        else if (!pendingOnly && HistoryOnly)
            root.Children.Add(Pad(AccountNote(T("当前仅查看本机历史。扫描不会查询 Codex 账号，余量仅依据已保存的记录估算。", "Local history only. Scanning does not query Codex. Estimates use saved records.")), 2, 0, 2, 8));
        else if (!pendingOnly)
            root.Children.Add(Pad(AccountNote(T("时段只影响本机用量。可用量按每个账号剩余比例最低的窗口估算，任何一个窗口耗尽时计为 0。切换登录账号后可更新快照。", "The range applies to local usage. Each account counts once at its lowest remaining quota. An exhausted window contributes zero. Sign in to refresh saved readings.")), 2, 0, 2, 8));
        return root;
    }
}
