using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

namespace UsageDesk;

sealed partial class Preferences
{
    public bool SurgeNotify
    {
        get; set;
    }
    public int SurgeQuotaPoints { get; set; } = 5;
    public int SurgeCachePoints { get; set; } = 10;
    public int SurgeHours { get; set; } = 3;
    public List<SurgeMark> SurgeLog { get; set; } = new();
}

// Keep only scalar measurements and the application's anonymous account number.
internal sealed record SurgeMark(int Account, string Plan, long Reset, int Minutes, long At,
    string Kind, double Value, double Before)
{
    internal bool Matches(SurgeMark other) => Account == other.Account && Kind == other.Kind &&
        Plan == other.Plan && Minutes == other.Minutes && Math.Abs(Reset - other.Reset) <= 30;
    internal string Label => Kind switch { "burst" => T("额度骤降", "Quota drop"), "cache" => T("命中率下降", "Cache drop"), _ => T("提前耗尽", "Early limit") };
    internal string Detail => Kind == "cache" ? Description : MonitorRules.WindowLabel(Minutes) + " · " + Description;
    string Description => Kind switch
    {
        "burst" => T($"近 10 分钟内已用额度增加 {Value:0.#} 个百分点", $"Quota use rose by {Value:0.#} points in 10 min."),
        "cache" => T($"缓存命中率从 {Before:0.#}% 降至 {Value:0.#}%", $"Cache hits fell from {Before:0.#}% to {Value:0.#}%."),
        _ => T($"按当时速度，预计 {Math.Max(1, Math.Ceiling(Value / 60)):0} 分钟后耗尽", $"At that rate, about {Math.Max(1, Math.Ceiling(Value / 60)):0} min remained.")
    };
}
internal static class SurgeRules
{
    internal static bool Enabled(Preferences p) => p.SurgeCachePoints > 0 || p.SurgeHours > 0 || p.SurgeQuotaPoints > 0;
    internal static bool IsRecent(SurgeMark? mark, long now) => mark != null && mark.At >= now - 30 * 86400L && mark.At <= now &&
        mark.Reset is > 0 and <= 20000000000L && mark.Account > 0 && mark.Kind is "burst" or "cache" or "early";
    internal static bool Cooling(IEnumerable<SurgeMark> history, SurgeMark hit) =>
        history.Any(x => IsRecent(x, hit.At) && x.Matches(hit) && hit.At - x.At < (hit.Kind == "early" ? 10800 : 1800));

    // Compare weighted input hit rates. Eight tiny completions do not make a baseline.
    internal static (double Previous, double Current)? HitRates(IReadOnlyList<Entry> rows, Limit q, long now, long since)
    {
        long oldInput = 0, oldHit = 0, newInput = 0, newHit = 0, last = 0;
        int oldN = 0, newN = 0;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            var row = rows[i];
            if (row.Time <= now - 2400 || row.Time < since)
                break;
            if (row.Time > now || row.Input <= 0 || row.Meter is not { } meter || !q.Same(meter) ||
                meter.Stamp < since || meter.Stamp <= now - 2400 || meter.Stamp > now ||
                (row.Time > now - 600) != (meter.Stamp > now - 600))
                continue;
            if (row.Time > now - 600)
            {
                newInput += row.Input;
                newHit += row.Cache;
                newN++;
                last = Math.Max(last, row.Time);
            }
            else
            {
                oldInput += row.Input;
                oldHit += row.Cache;
                oldN++;
            }
        }
        if (oldN < 8 || newN < 8 || oldInput < 100000 || newInput < 100000 || last < now - 180)
            return null;
        return (100d * oldHit / oldInput, 100d * newHit / newInput);
    }

    internal static List<SurgeMark> Evaluate(Preferences p, int id, Limit q, long now, long since,
        IReadOnlyList<Limit> trail, IReadOnlyList<Entry> rows, long? seconds = null)
    {
        var hits = new List<SurgeMark>(3);
        if (id <= 0 || q.Reset <= now || q.Stamp > now || q.Stamp < now - 180 || q.Stamp < since)
            return hits;
        void Add(string kind, double value, double before = 0) => hits.Add(new(id, q.Plan, q.Reset, q.Minutes, now, kind, value, before));
        if (p.SurgeCachePoints > 0 && HitRates(rows, q, now, since) is { } rates && rates.Previous - rates.Current + 1e-9 >= p.SurgeCachePoints)
            Add("cache", rates.Current, rates.Previous);
        Limit? start = null;
        double minimum = q.Used;
        for (int i = trail.Count - 1; i >= 0; i--)
        {
            var x = trail[i];
            if (x.Stamp < now - 600 || x.Stamp < since)
                break;
            if (x.Stamp > q.Stamp || !AccountLedger.Same(q, x))
                continue;
            // Even a very recent correction must break the comparison. A reading
            // less than 30 seconds old can invalidate but never start an interval.
            if (x.Used > minimum + .01)
                break;
            minimum = Math.Min(minimum, x.Used);
            if (x.Stamp <= q.Stamp - 30)
                start = x;
        }
        if (start != null && q.Used > start.Used)
        {
            double drop = q.Used - start.Used;
            if (p.SurgeQuotaPoints > 0 && drop + 1e-9 >= p.SurgeQuotaPoints)
                Add("burst", drop);
            // A caller's estimate may be based on samples before a sign-in
            // change. It can veto an alert but cannot establish a valid ETA.
            long horizon = Math.Min(p.SurgeHours * 3600L, q.Reset - now - 1);
            if (horizon > 0 && q.Left > 0 && q.Stamp - start.Stamp >= 60 &&
                (seconds == null || seconds > 0 && seconds <= horizon))
            {
                var eta = PaceMath.Slope(trail as List<Limit> ?? trail.ToList(), q, now, 15, since).seconds;
                if (eta is > 0 && eta <= horizon)
                    Add("early", eta.Value);
            }
        }
        return hits;
    }
}

public partial class Dashboard
{
    int surgeAccount;
    Limit? surgeWindow;
    long nextSurge, surgeFloor, lastSurgeCheck;
    readonly List<SurgeMark> surgeEpisode = new();
    readonly List<Limit> secondaryReadings = new();
    void ResetSurges()
    {
        prefs.SurgeNotify = false;
        prefs.SurgeQuotaPoints = 5;
        prefs.SurgeCachePoints = 10;
        prefs.SurgeHours = 3;
        surgeEpisode.Clear();
        nextSurge = 0;
    }
    void CheckSurges()
    {
        if (IsSample || closing)
            return;
        long now = Now;
        if (!ready || offline || refreshPending || HasReadIssue || accountOverlap || accountId <= 0 || Active() is not { } q)
        {
            if (surgeWindow != null)
            {
                surgeFloor = now;
                samples.Clear();
                secondaryReadings.Clear();
                surgeWindow = null;
                surgeEpisode.Clear();
                nextSurge = 0;
            }
            return;
        }
        bool changed = surgeAccount != accountId || surgeWindow == null || !AccountLedger.Same(q, surgeWindow);
        if (changed || now - lastSurgeCheck > 120 || now < lastSurgeCheck)
        {
            if (surgeWindow != null || surgeFloor != 0)
                surgeFloor = now;
            samples.Clear();
            secondaryReadings.Clear();
            surgeEpisode.Clear();
            nextSurge = 0;
        }
        surgeWindow = q;
        surgeAccount = accountId;
        lastSurgeCheck = now;
        if (!SurgeRules.Enabled(prefs) || now < nextSurge)
            return;
        nextSurge = now + 15;
        // Background checks need only the last 15 minutes of readings and
        // 40 minutes of cache activity. Never build full-cycle yield samples here.
        long since = Math.Max(surgeFloor, now - 900);
        bool useQuota = prefs.SurgeQuotaPoints > 0 || prefs.SurgeHours > 0;
        var rows = book.CollectRange(q, now, prefs.SurgeCachePoints > 0 ? Math.Max(surgeFloor, now - 2400) : since, now + 1);
        var trail = new List<Limit>();
        if (useQuota)
        {
            for (int i = archive.Reads.Count - 1; i >= 0; i--)
            {
                var read = archive.Reads[i];
                if (read.Owner != accountId)
                    continue;
                if (read.Reading.Stamp < since)
                    break;
                trail.Add(read.Reading);
            }
            trail.Reverse();
            trail.AddRange(rows.Where(r => r.Time >= since && r.Meter?.Stamp >= since)
                .Select(r => r.Meter! with { Plan = q.Plan, Reset = q.Reset }));
            trail = PaceMath.Curve(trail, q);
        }
        var hits = SurgeRules.Evaluate(prefs, accountId, q, now, surgeFloor, trail, rows);
        secondaryReadings.RemoveAll(x => x.Stamp < since || x.Reset <= now);
        if (useQuota)
            foreach (var extra in ActiveLimits().Skip(1))
            {
                if (!secondaryReadings.Contains(extra))
                    secondaryReadings.Add(extra);
                hits.AddRange(SurgeRules.Evaluate(prefs, accountId, extra, now, surgeFloor,
                    PaceMath.Curve(secondaryReadings, extra), Array.Empty<Entry>()));
            }
        var history = prefs.SurgeLog ??= new();
        history.RemoveAll(x => !SurgeRules.IsRecent(x, now));
        var fresh = hits.Where(h => !surgeEpisode.Any(x => x.Matches(h)) && !SurgeRules.Cooling(history, h)).ToList();
        surgeEpisode.Clear();
        surgeEpisode.AddRange(hits);
        if (fresh.Count == 0)
            return;
        history.InsertRange(0, fresh);
        if (history.Count > 120)
            history.RemoveRange(120, history.Count - 120);
        Save();
        if (prefs.SurgeNotify && tray != null)
        {
            try
            {
                tray.ShowBalloonTip(6500, T("Codex · 异常消耗提醒", "Codex · Usage alert"), string.Join("\n", fresh.Select(x => x.Detail)), Forms.ToolTipIcon.Warning);
            }
            catch (Exception) { Notify(T("系统通知不可用，已保存异常记录", "Notification unavailable. Alert logged.")); }
        }
    }
    FrameworkElement SurgePanel()
    {
        bool enabled = SurgeRules.Enabled(prefs);
        string state = IsSample ? T("演示模式", "Demo") : !enabled ? T("已关闭", "Off") : fallback || accountOverlap || accountId == 0 || fetchFailed ? T("暂停监测", "Paused") :
            prefs.SurgeNotify ? T("系统通知已开启", "Notifications on") : T("仅记录", "Log only");
        var edit = ButtonEl(Row(Txt(T("提醒设置", "Settings"), 12.5, Purple, true), Pad(Icon("next", Purple, 14), 5)), SurgeSettings, T("设置异常阈值与系统通知", "Edit thresholds and notifications"), Clear, 6, 6);
        var actions = Row(edit);
        var head = Col("* a", Row(Icon("pulse", Teal, 18), Pad(Txt(T("异常消耗", "Usage alerts"), 15, Ink, true), 7), Pad(Chip(state, Sub, Light), 9)), actions);
        var stack = Stack(head);
        long now = Now;
        var history = (prefs.SurgeLog ?? new()).Where(x => SurgeRules.IsRecent(x, now) && x.Account == accountId)
            .OrderByDescending(x => x.At).ToList();
        if (history.Count > 3)
        {
            var show = ButtonEl(Txt(T("查看全部", "View all"), 12.5, Purple, true), () => ShowSurgeHistory(history), T("查看当前账号的异常记录", "Show alerts for this account"), Clear, 8, 6);
            actions.Children.Insert(0, Pad(show, 0, 0, 7));
        }
        var caption = history.Count == 0 ?
            IsSample ? T("演示模式不会记录异常或发送系统通知。", "Demo mode does not record alerts or send notifications.") :
            !enabled ? T("可在提醒设置中开启额度变化、缓存命中率和提前耗尽监测。", "Enable quota, cache or early limit alerts in Settings.") :
            accountId == 0 || fallback || accountOverlap || fetchFailed ? T("等待当前账号的额度和本机数据同步。", "Waiting for account and usage data to sync.") :
            T("当前账号近 30 天暂无异常记录。样本不足时会继续观察。", "No alerts in the last 30 days. Monitoring continues as data arrives.") :
            T($"当前账号近 30 天共 {history.Count} 条，显示最近 {Math.Min(history.Count, 3)} 条。", $"Showing the latest {Math.Min(history.Count, 3)} of {history.Count} alerts in the last 30 days.");
        stack.Children.Add(Pad(PrefNote(caption), 0, 4));
        foreach (var item in history.Take(3))
        {
            var row = Col("a a *", Pad(Txt(DateLabel(item.At), 12.5, Sub), 0, 0, 16), Pad(Row(Chip(item.Label, Warm, Light)), 0, 0, 16), AccountNote(item.Detail, Ink));
            stack.Children.Add(Pad(Divider(), 0, 9, 0, 9));
            stack.Children.Add(row);
        }
        return PanelCard(stack, 15);
    }
    void ShowSurgeHistory(IReadOnlyList<SurgeMark> history)
    {
        var popup = SessionPopup(T("异常记录", "Alert history"));
        var items = Stack();
        foreach (var item in history)
        {
            var row = Col("a a *", Pad(Txt(DateLabel(item.At), 12.5, Sub), 0, 0, 14), Pad(Row(Chip(item.Label, Warm, Light)), 0, 0, 15), PrefNote(item.Detail));
            if (items.Children.Count > 0)
                items.Children.Add(Divider());
            items.Children.Add(Pad(row, 4, 10, 5, 10));
        }
        var viewer = new ScrollViewer
        {
            Content = items,
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var head = PrefHeading(T("异常记录", "Alert history"), "pulse", Chip(T($"近 30 天 · {history.Count} 条", $"Last 30 days · {history.Count}"), Sub, Light));
        var panel = Stack(head, Pad(PanelCard(viewer, 9), 0, 12, 0, 13), End(ActionButton(T("关闭", "Close"), () => popup.DialogResult = true)));
        panel.Width = 568;
        popup.Content = Pad(panel, 18, 16, 18, 16);
        popup.ShowDialog();
    }
    void SurgeSettings()
    {
        var dialog = SessionPopup(T("异常消耗提醒", "Usage alerts"));
        dialog.Content = new ScrollViewer
        {
            Content = SurgeSettingsContent(() => dialog.DialogResult = true),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(260, SystemParameters.WorkArea.Height - 86)
        };
        dialog.ShowDialog();
        if (page == 7 && !mini)
            Render();
    }
    FrameworkElement SurgeSettingsContent(Action close)
    {
        void Change(Action apply)
        {
            apply();
            nextSurge = 0;
            surgeEpisode.Clear();
        }
        var notify = Toggle(T("Windows 异常通知", "Windows notifications"), prefs.SurgeNotify, b => CommitChoice(() => prefs.SurgeNotify = b));
        var options = Stack(
            InlineSetting(T("额度骤降", "Quota drop"), T("近 10 分钟消耗的百分点", "Points used in 10 min"), new[] { T("关闭", "Off"), "2", "5", "10", "15" },
                new[] { 0, 2, 5, 10, 15 }, prefs.SurgeQuotaPoints, n => Change(() => prefs.SurgeQuotaPoints = n)),
            Pad(Divider(), 0, 8, 0, 8),
            InlineSetting(T("缓存命中率下降", "Cache hit drop"), T("近 10 分钟与此前 30 分钟对比", "Last 10 vs. prior 30 min"), new[] { T("关闭", "Off"), "3", "5", "10", "20" },
                new[] { 0, 3, 5, 10, 20 }, prefs.SurgeCachePoints, n => Change(() => prefs.SurgeCachePoints = n)),
            Pad(Divider(), 0, 8, 0, 8),
            InlineSetting(T("预计提前耗尽", "Early limit"), T("仅在预计早于重置时触发", "Only if quota runs out before reset"), new[] { T("关闭", "Off"), T("1 小时", "1 hr"), T("3 小时", "3 hr"), T("6 小时", "6 hr"), T("12 小时", "12 hr") },
                new[] { 0, 1, 3, 6, 12 }, prefs.SurgeHours, n => Change(() => prefs.SurgeHours = n)),
            Pad(Divider(), 0, 8, 0, 8),
            Setting(T("Windows 异常通知", "Windows notifications"), T("关闭后仍会在助手中记录异常。", "Alerts are logged even with notifications off."), notify));
        var note = PrefNote(T("命中率按输入量加权，阈值以百分点计。两段各需至少 8 次请求和 10 万输入 Token。同类提醒间隔至少 30 分钟，提前耗尽为 3 小时。", "Cache thresholds use percentage points, weighted by input tokens. Both periods need 8 requests and 100,000 input tokens. Matching alerts are held for 30 min, or 3 hours for early limits."));
        var done = ActionButton(T("完成", "Done"), close, "check", true);
        var panel = Stack(PrefHeading(T("异常消耗提醒", "Usage alerts"), "pulse", Chip(T("更改自动保存", "Autosaved"), Teal, Aqua)),
            Pad(PanelCard(options, 16), 0, 16, 0, 14), note, Pad(End(done), 0, 14));
        panel.Width = English ? 480 : 448;
        return Pad(panel, 20, 18, 20, 18);
    }
}
