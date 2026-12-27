using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace UsageDesk;

sealed partial class Preferences
{
    public bool MiniMulti
    {
        get; set;
    }
}

internal static class MiniLimits
{
    // Once blocked, the last exhausted window to reset governs availability.
    internal static Limit? Tightest(IEnumerable<Limit> limits, long now)
    {
        Limit? found = null;
        foreach (var q in limits)
            if (q.Reset > now && (found == null || q.Left < found.Left ||
                q.Left == found.Left && (q.Left == 0 ? q.Reset > found.Reset : q.Reset < found.Reset)))
                found = q;
        return found;
    }
    internal static string Scope(Limit q) => q.Minutes switch
    {
        10080 => T("周", "Week"),
        _ when q.Minutes % 1440 == 0 => T($"{q.Minutes / 1440}天", $"{q.Minutes / 1440}d"),
        _ when q.Minutes % 60 == 0 => T($"{q.Minutes / 60}小时", $"{q.Minutes / 60}h"),
        _ => T($"{q.Minutes}分", $"{q.Minutes}m")
    };
}

public partial class Dashboard
{
    const string MiniMuted = "#BCD0EB", MiniAccent = "#71E5CF", MiniBand = "#72102038";
    const int MiniRows = 4;
    // Keep the floating surface dark for white labels while carrying the user's accent.
    static string MiniChoiceTint => UiStyle.Hex(UiStyle.Mix(UiStyle.HeroStart, UiStyle.Accent, .25));
    int MiniMode => FloatCompact ? 1 : prefs.MiniMulti ? 2 : 0;
    int miniRange, miniPage, miniRowCount = 1, displayedMiniPage;
    bool MiniValues => prefs.ShowMiniTokens || prefs.ShowMiniCost;
    double MiniFactor => double.IsFinite(prefs.FloatScale) ? Math.Clamp(prefs.FloatScale, .85, 1.25) : 1;
    double MiniWidth => Math.Ceiling((MiniMode == 1 ? (English ? 364 : 338) : (English ? 418 : 392)) * MiniFactor) + 2;
    double MiniHeight => Math.Ceiling(MiniFactor * (MiniMode switch
    {
        1 => 41,
        2 => 126 + miniRowCount * 47,
        _ => 139 + (MiniValues ? 56 : 0) + (prefs.ShowMiniSpeed ? 28 : 0) + (prefs.ShowMiniForecast ? 35 : 0)
    })) + 2;
    Grid? miniLayout;
    readonly ScaleTransform miniScale = new();
    Border miniStage = null!, miniPanel = null!, miniModes = null!, miniProgress = null!, miniRanges = null!, miniSmallBar = null!;
    Grid miniSingle = null!, miniFull = null!, miniLive = null!, miniOther = null!, miniValues = null!, miniFooter = null!;
    StackPanel miniList = null!;
    TextBlock miniUser = null!, miniPlan = null!, miniAmount = null!, miniQuota = null!, miniTime = null!, miniTokens = null!, miniCost = null!, miniStatus = null!;
    TextBlock miniSmallName = null!, miniSmallValue = null!, miniSmallTime = null!, miniTokenRate = null!, miniDollarRate = null!, miniForecast = null!, miniUsageRate = null!;
    TextBlock miniAggregate = null!, miniSource = null!, miniPages = null!, miniEmpty = null!;
    Button miniAccountLink = null!, miniSmallLink = null!, miniSizeButton = null!, miniPinButton = null!, miniRefresh = null!, miniCloseButton = null!, miniPrev = null!, miniNext = null!;
    FrameworkElement miniSmallTimer = null!, miniReset = null!, miniTokenBlock = null!, miniCostBlock = null!, miniRateBlock = null!, miniForecastBlock = null!, miniPagination = null!, miniStatusGroup = null!;
    RadioButton miniMeter = null!, miniCycle = null!;
    Limit? miniDisplayed;
    Ellipse miniIndicator = null!, miniSmallDot = null!;
    bool? miniPinned;
    readonly List<MiniLine> miniSlots = new();
    sealed record MiniLine(Button Button, TextBlock Name, TextBlock Plan, TextBlock Quota, Border Bar, TextBlock Source, TextBlock Time, Ellipse Dot);

    // Rebuild the cached controls after a language, font or theme change.
    void InvalidateMiniAppearance()
    {
        if (miniLayout?.Parent == Root)
            Root.Children.Remove(miniLayout);
        miniLayout = null;
        miniSlots.Clear();
        miniPinned = null;
        RefreshFloatMenuText();
        if (mini)
            FitMiniView();
    }
    void FitMiniView()
    {
        if (!mini)
            return;
        Width = MiniWidth;
        Height = MiniHeight;
        Mini();
    }
    void SetMiniMode(int index)
    {
        if (index is < 0 or > 2)
            return;
        bool compact = index == 1, multi = index == 2;
        if (compact == prefs.MiniCompact && multi == prefs.MiniMulti)
            return;
        prefs.MiniCompact = compact;
        prefs.MiniMulti = multi;
        if (index == 2)
            miniPage = 0;
        Save();
        if (!mini)
            return;
        if (preview == null)
            FloatResized();
        else
            FitMiniView();
    }
    void ToggleMiniSize() => SetMiniMode(prefs.MiniCompact ? 0 : 1);
    void SelectMiniRange(int index)
    {
        if (!mini || index < 0 || index > 2 || index == miniRange || index == 2 && CurrentMeasurement == null)
            return;
        miniRange = index;
        Mini();
    }
    static void MiniHint(Button b, string hint)
    {
        Tip(b, hint);
        AutomationProperties.SetName(b, hint);
    }
    static string MiniSpan(long seconds)
    {
        var n = TimeSpan.FromSeconds(Math.Clamp(seconds, 0L, 86400L * 3650));
        if (English)
            return n.Days > 0 ? $"{n.Days}d {n.Hours}h" : n.Hours > 0 ? $"{n.Hours}h {n.Minutes:D2}m" : $"{n.Minutes}m {n.Seconds:D2}s";
        return n.Days > 0 ? $"{n.Days}天{n.Hours}时" : n.Hours > 0 ? $"{n.Hours}时{n.Minutes:D2}分" : $"{n.Minutes}分{n.Seconds:D2}秒";
    }
    static void FillMiniBar(Border fill, Limit? q, string color)
    {
        var ratio = (q?.Left ?? 0) / 100;
        fill.Background = B(color);
        if (fill.Parent is Grid track)
        {
            track.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
            track.ColumnDefinitions[1].Width = new GridLength(1 - ratio, GridUnitType.Star);
            track.ToolTip = q == null ? T("等待同步", "Awaiting sync") : T($"已用 {q.Used:0.#}% · 剩余 {q.Left:0.#}%", $"{q.Used:0.#}% used · {q.Left:0.#}% left");
        }
    }
    static Border MiniTrack(out Border fill, double height)
    {
        fill = Box(null, MiniAccent, height / 2);
        var track = Col("* *", fill, new Grid());
        track.Background = Brushes.Transparent;
        var rail = Box(track, "#405573", height / 2);
        rail.Height = height;
        return Mid(rail);
    }
    void UpdateMiniSync(bool refresh = false)
    {
        if (!mini || miniLayout == null)
            return;
        var limits = ActiveLimits();
        var q = MiniLimits.Tightest(limits, Now);
        int mode = MiniMode;
        bool stale = fetchFailed || offline || q == null || accountOverlap;
        string color = getting ? "#9CD0FF" : stale ? "#FFCA87" : MiniAccent;
        long stamp = q?.Stamp ?? 0;
        string message = T("额度 ", "Quota ") + DateLabel(stamp) + T("    本机 ", "    Local ") + Clock(lastCheck);
        if (offline || fetchFailed)
            message += T("\n同步异常，当前数值可能已过时。", "\nSync failed. Values may be out of date.");
        if (refresh || miniDisplayed != q)
        {
            miniDisplayed = q;
            UpdateMiniBalance(q, limits, mode);
        }
        if (mode == 1)
        {
            miniSmallDot.Fill = B(color);
            miniSmallTime.Text = q == null ? T("待同步", "Pending") : offline ? T("上次快照", "Snapshot") : MiniSpan(q.Reset - Now);
            miniSmallTimer.ToolTip = q == null ? message : T("预计 " + When(q.Reset) + " 重置\n", "Reset expected " + When(q.Reset) + "\n") + message;
            return;
        }
        miniIndicator.Fill = B(color);
        if (mode == 0)
        {
            miniQuota.Text = q == null ? T("额度剩余", "remaining") :
                MiniLimits.Scope(q) + (offline ? T(" · 快照", " snapshot") : T("额度剩余", " left"));
            miniTime.Text = q == null ? "—" : Duration(q.Reset - Now);
        }
        miniStatus.Text = getting ? T("同步中…", "Syncing…") : fetchFailed ? T("读取失败", "Read failed") : q == null ? T("待同步", "Pending") :
            offline ? T("上次快照", "Snapshot") : accountOverlap ? T("周期冲突", "Conflict") : !ready ? T("统计中…", "Loading…") : Clock(stamp);
        miniStatus.Foreground = B(stale ? color : MiniMuted);
        miniStatusGroup.ToolTip = message;
        miniRefresh.ToolTip = (getting ? T("正在同步", "Syncing") : T("刷新用量与额度   F5", "Refresh usage & quota   F5")) + "\n" + message;
        miniRefresh.IsEnabled = !getting;
        ToolTipService.SetShowOnDisabled(miniRefresh, true);
    }
    void Mini()
    {
        if (!mini)
            return;
        Frame.Background = B(UiStyle.Hex(UiStyle.HeroStart));
        Frame.BorderBrush = B(MiniChoiceTint);
        if (miniLayout == null)
            BuildMini();
        var layout = miniLayout!;
        if (layout.Parent != Root)
        {
            Root.Children.Clear();
            Root.Children.Add(layout);
            if (MeasuringHere && CurrentMeasurement != null)
                miniRange = 2;
        }
        // The dashboard clock tracks the accounting cycle. The floating
        // countdown must follow the same window as its percentage and bar.
        clock = null;
        int mode = MiniMode;
        bool many = mode == 2;
        if (miniScale.ScaleX != MiniFactor)
            miniScale.ScaleX = miniScale.ScaleY = MiniFactor;
        bool switchView = miniStage.Child != (mode == 1 ? miniSingle : miniFull);
        bool restoreFocus = switchView && miniStage.IsKeyboardFocusWithin;
        if (switchView)
            miniStage.Child = mode == 1 ? miniSingle : miniFull;
        if (restoreFocus)
            (mode == 1 ? miniSmallLink : miniSizeButton).Focus();
        if (mode == 1)
        {
            UpdateMiniSync(true);
            return;
        }
        var meter = CurrentMeasurement;
        if (miniPanel.Child != (many ? miniOther : miniLive))
            miniPanel.Child = many ? miniOther : miniLive;
        if (miniRange == 2 && meter == null)
            miniRange = 0;
        miniMeter.Visibility = meter == null ? Visibility.Collapsed : Visibility.Visible;
        miniMeter.Content = meter?.Running == true ? T("计量中", "Timer") : T("计量", "Task");
        miniMeter.ToolTip = meter == null ? null : T("计量开始于 " + DateLabel(meter.Start), "Task started " + DateLabel(meter.Start));
        miniRanges.Visibility = !many && MiniValues ? Visibility.Visible : Visibility.Collapsed;
        if (!many)
        {
            miniPagination.Visibility = Visibility.Collapsed;
            miniStatusGroup.Visibility = Visibility.Visible;
        }
        SetOption(miniRanges, miniRange);
        SetOption(miniModes, many ? 1 : 0);
        miniCloseButton.Visibility = prefs.CloseToTray ? Visibility.Collapsed : Visibility.Visible;
        if (miniPinned != Topmost)
        {
            miniPinned = Topmost;
            miniPinButton.Content = Icon("pin", Topmost ? MiniAccent : MiniMuted, 16);
            miniPinButton.Background = B(Topmost ? "#295064" : Clear);
            MiniHint(miniPinButton, Topmost ? T("取消置顶", "Unpin") : T("置顶", "Pin"));
        }
        MiniHint(miniSizeButton, prefs.MiniCompact ? T("保持实时视图", "Keep live view open") : T("切换到单行极简模式", "Switch to compact view"));
        UpdateMiniSync(true);
    }
    void UpdateMiniBalance(Limit? q, List<Limit> limits, int mode)
    {
        bool many = mode == 2;
        var name = q == null ? "" : ActiveAccountLabel().Replace("\r", " ").Replace("\n", " ").Trim();
        string caption = q == null ? T("Codex · 待同步", "Codex · Pending") : string.IsNullOrWhiteSpace(name) ? q.Title : name + " · " + q.Title;
        foreach (var limit in limits)
            caption += "\n" + MiniLimits.Scope(limit) + T($" 剩余 {limit.Left:0.#}% · 重置 ", $" {limit.Left:0.#}% left · Resets ") + When(limit.Reset);
        string amount = q == null ? "—" : $"{q.Left:0.#}%";
        string accent = q == null ? MiniMuted : QuotaInk(q.Left);
        if (mode == 1)
        {
            miniSmallName.Text = string.IsNullOrWhiteSpace(name) ? "Codex" : name;
            MiniHint(miniSmallLink, caption + T("\n查看各账号用量", "\nView all accounts"));
            miniSmallValue.Text = q == null ? amount : MiniLimits.Scope(q) + " " + amount;
            miniSmallValue.Foreground = B(accent);
            FillMiniBar(miniSmallBar, q, accent);
            return;
        }
        miniUser.Text = many ? T("多账号用量", "All accounts") : q == null ? "Codex" : name;
        miniPlan.Text = many ? "" : q == null ? T(" · 待同步", " · Pending") : string.IsNullOrWhiteSpace(name) ? q.Title : " · " + q.Title;
        miniPlan.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        miniUser.MaxWidth = Math.Max(40, (English ? 141 : 128) - miniPlan.DesiredSize.Width);
        MiniHint(miniAccountLink, many ? T("打开账号用量", "Open account usage") : caption + T("\n查看各账号用量", "\nView all accounts"));
        if (many)
        {
            FillMiniAccounts(q);
            return;
        }
        var cycle = Active();
        miniCycle.Content = limits.Count > 1 && cycle != null ? MiniLimits.Scope(cycle) : T("本轮", "Cycle");
        MiniCycleHint(cycle);
        miniAmount.FontSize = q?.Left is > 9 and < 100 && q.Left % 1 > 0 ? 26 : 29;
        miniAmount.Text = amount;
        miniAmount.Foreground = B(accent);
        FillMiniBar(miniProgress, q, accent);
        miniReset.ToolTip = q == null ? T("等待同步", "Awaiting sync") : T(When(q.Reset) + " 重置", "Resets " + When(q.Reset));
        FillMiniLive(q, cycle, CurrentMeasurement);
    }
    void MiniCycleHint(Limit? cycle)
    {
        string hint = T("当前账号本轮用量与费用", "Usage and cost this cycle");
        if (cycle != null)
            hint += " · " + MiniLimits.Scope(cycle);
        miniCycle.ToolTip = hint;
        AutomationProperties.SetName(miniCycle, hint);
    }
    void FillMiniLive(Limit? q, Limit? cycle, Measurement? meter)
    {
        long now = Now;
        bool available = cycle != null && ready && !accountOverlap && currentForRows?.Same(cycle) == true;
        Totals? sum = !available || !MiniValues ? null : miniRange switch
        {
            1 => ConfirmedToday(),
            2 when meter != null => Totals.Sum(currentRows.Where(x => x.Time >= meter.Start && x.Time < meter.Until(now)).ToList(), tariff, now, 0),
            _ => currentSum
        };
        miniTokens.Text = sum == null ? "—" : Num(sum.All);
        miniCost.Text = sum == null ? "—" : Cash(sum);
        miniTokenBlock.ToolTip = sum == null ? T("本机用量待同步", "Waiting for local usage") : T($"{N(sum.All)} Token · {N(sum.Calls)} 次请求\n输入缓存命中率 {Pct(sum.Hit)} · 净用量 {Num(sum.Net)}", $"{N(sum.All)} tokens · {N(sum.Calls)} requests\nCache hit rate {Pct(sum.Hit)} · {Num(sum.Net)} net tokens");
        miniCostBlock.ToolTip = sum == null ? T("暂无估算", "No estimate yet") : Converted(sum) + T("\n根据本机用量估算，实际订阅费用以账单为准。", "\nBased on local usage. See your bill for subscription charges.") + (sum.Unpriced > 0 ? T($"\n{N(sum.Unpriced)} 笔未定价", $"\n{N(sum.Unpriced)} requests without prices") : "");
        miniValues.Visibility = MiniValues ? Visibility.Visible : Visibility.Collapsed;
        miniTokenBlock.Visibility = prefs.ShowMiniTokens ? Visibility.Visible : Visibility.Collapsed;
        miniCostBlock.Visibility = prefs.ShowMiniCost ? Visibility.Visible : Visibility.Collapsed;
        int first = prefs.ShowMiniTokens ? 1 : 0, last = prefs.ShowMiniCost ? 1 : 0;
        miniValues.ColumnDefinitions[0].Width = new GridLength(first, GridUnitType.Star);
        miniValues.ColumnDefinitions[2].Width = new GridLength(last, GridUnitType.Star);
        miniValues.Children[1].Visibility = first == 1 && last == 1 ? Visibility.Visible : Visibility.Collapsed;
        miniCostBlock.Margin = Sp(first == 1 ? 17 : 0);
        miniLive.RowDefinitions[1].Height = new GridLength(MiniValues ? 56 : 0);
        miniLive.RowDefinitions[2].Height = new GridLength(prefs.ShowMiniSpeed ? 28 : 0);
        miniLive.RowDefinitions[3].Height = new GridLength(prefs.ShowMiniForecast ? 35 : 0);
        miniRateBlock.Visibility = prefs.ShowMiniSpeed ? Visibility.Visible : Visibility.Collapsed;
        miniForecastBlock.Visibility = prefs.ShowMiniForecast ? Visibility.Visible : Visibility.Collapsed;
        if (!prefs.ShowMiniSpeed && !prefs.ShowMiniForecast)
            return;
        // Local token rates are accounting-cycle metrics. Never reuse its
        // percentage slope or remaining-token forecast for a different window.
        bool sameCycle = q?.Same(cycle) == true;
        Pace? pace = available && (prefs.ShowMiniSpeed || sameCycle) ? CurrentPace() : null;
        miniTokenRate.Text = pace == null ? T("— Token/分", "— tokens/min") : Num(pace.TokensPerMinute) + T(" Token/分", " tokens/min");
        miniDollarRate.Text = pace == null ? T("— / 小时", "— / hr") : PaceCost(pace) + T(" / 小时", " / hr");
        bool stale = offline || fetchFailed || !sameCycle || pace == null;
        miniUsageRate.Text = !stale && pace?.QuotaPerHour is { } perHour ? T($"{perHour:0.##} 个百分点/时", $"{perHour:0.##} pp/h") : "";
        bool early = false;
        if (q == null || offline || fetchFailed)
            miniForecast.Text = T("等待有效额度数据", "Waiting for quota data");
        else if (q.Left <= 0)
        {
            miniForecast.Text = MiniLimits.Scope(q) + T("额度已用完", " quota exhausted");
            early = true;
        }
        else if (!sameCycle)
            miniForecast.Text = T("暂无该时段的预测", "No forecast for this window");
        else if (pace == null)
            miniForecast.Text = T("等待有效额度数据", "Waiting for quota data");
        else if (pace?.SecondsLeft is long duration)
        {
            early = duration < q.Reset - now;
            miniForecast.Text = early ? T("预计 " + MiniSpan(duration) + " 后用完", "Est. " + MiniSpan(duration) + " left") : T("按当前速度可用到重置", "On track until reset");
        }
        else
            miniForecast.Text = pace?.QuotaPerHour == 0 ? T("近期额度持平", "Quota steady") : T("正在积累预测样本", "Collecting samples");
        miniForecast.Foreground = B(early ? "#FFCB86" : MiniAccent);
        miniForecastBlock.ToolTip = stale || q?.Left <= 0 || pace == null ? miniForecast.Text :
            T("右侧速度为每小时消耗的额度百分点。\n", "pp/h = percentage points of quota used per hour.\n") + pace.Hint + (pace.TokensLeft is long tokens ? T("\n预计还可用 " + Num(tokens) + " Token", "\nEst. " + Num(tokens) + " tokens left") : "");
        miniRateBlock.ToolTip = T("按本轮最近 15 分钟的本机用量折算，时段切换不影响速度。\n", "Rates cover up to 15 minutes of this cycle, independent of the selected range.\n") + pace?.Hint;
    }
    static string RemainingTokens(double count) => T("预计剩余 " + Num(count) + " Token", "Est. " + Num(count) + " tokens left");
    void FillMiniAccounts(Limit? tightest)
    {
        var slots = ResourceSlots();
        int index = slots.FindIndex(slot => slot.IsCurrent);
        if (index >= 0 && tightest != null && !tightest.Same(slots[index].Period.Window))
        {
            // The accounting-cycle estimate cannot be spent through a tighter cap.
            var current = slots[index];
            slots[index] = current with
            {
                Period = current.Period with
                {
                    Window = tightest
                },
                TokensLeft = tightest.Left == 0 ? 0 : null,
                ValueLeft = tightest.Left == 0 ? 0 : null
            };
        }
        DrawMiniAccounts(slots);
    }
    void DrawMiniAccounts(List<ResourceSlot> slots)
    {
        int pages = Math.Max(1, (slots.Count + MiniRows - 1) / MiniRows);
        miniPage = Math.Clamp(miniPage, 0, pages - 1);
        int count = Math.Clamp(slots.Count - miniPage * MiniRows, 1, MiniRows);
        if (miniRowCount != count)
        {
            miniRowCount = count;
            ResizeAccountRows(keepFooter: miniPage != displayedMiniPage);
        }
        displayedMiniPage = miniPage;
        miniPages.Text = $"{miniPage + 1} / {pages}";
        miniPrev.IsEnabled = miniPage > 0;
        miniNext.IsEnabled = miniPage + 1 < pages;
        miniPagination.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        miniStatusGroup.Visibility = pages == 1 ? Visibility.Visible : Visibility.Collapsed;
        miniEmpty.Visibility = slots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < MiniRows; i++)
        {
            var line = miniSlots[i];
            int index = i + miniPage * MiniRows;
            line.Button.Visibility = index < slots.Count ? Visibility.Visible : Visibility.Collapsed;
            if (index >= slots.Count)
                continue;
            var slot = slots[index];
            var q = slot.Period.Window;
            string ink = slot.IsExpired ? "#91A5C1" : slot.Conflict ? "#FFCB86" : QuotaInk(q.Left);
            line.Button.Tag = slot.Person.Id;
            line.Name.Text = slot.Person.Name;
            line.Plan.Text = PlanLabel(q.Plan) + " · " + MiniLimits.Scope(q);
            line.Quota.Text = slot.IsExpired ? "—" : $"{q.Left:0.#}%";
            line.Quota.Foreground = B(ink);
            FillMiniBar(line.Bar, slot.IsExpired ? null : q, ink);
            line.Dot.Fill = B(slot.IsCurrent ? MiniAccent : "#95ABCA");
            line.Source.Text = slot.IsExpired ? T("已到期", "Expired") : slot.Conflict ? T("周期冲突", "Conflict") : slot.IsCurrent ? T("当前登录", "Signed in") : T("上次快照", "Snapshot");
            line.Source.Foreground = B(slot.IsExpired || slot.Conflict ? "#FFCB86" : slot.IsCurrent ? MiniAccent : MiniMuted);
            line.Time.Text = slot.IsCurrent ? Clock(q.Stamp) : q.Stamp.Local().ToString("MM/dd HH:mm", US);
            MiniHint(line.Button, slot.Person.Name + " · " + line.Plan.Text + "\n" + line.Source.Text + " " + DateLabel(q.Stamp) +
                T($" · 末次已用 {q.Used:0.#}%\n预定重置 ", $" · Last recorded usage: {q.Used:0.#}%\nScheduled reset: ") + When(q.Reset) + (slot.TokensLeft is long left && !slot.Conflict && !slot.IsExpired ? T("\n预计还可用 " + Num(left) + " Token", "\nEst. " + Num(left) + " tokens left") : ""));
        }
        var known = slots.Where(x => !x.IsExpired && !x.Conflict && x.TokensLeft.HasValue).ToList();
        bool eligible = slots.Any(x => !x.IsExpired && !x.Conflict);
        miniAggregate.Text = known.Count > 0 ? RemainingTokens(known.Sum(x => (double)x.TokensLeft!.Value)) :
            slots.Count == 0 ? T("暂无可汇总的账号", "No accounts to total") :
            !eligible ? T("暂无可汇总的有效周期", "No eligible quota cycles") : T("样本不足，暂无法估算", "More data needed");
        miniSource.Text = slots.Count == 0 ? "" :
            (known.Any(x => !x.IsCurrent) ? T("含快照 · ", "Saved · ") : "") +
            T($"计入 {known.Count}/{slots.Count} 个账号", $"{known.Count}/{slots.Count} included");
        miniAggregate.ToolTip = T("按各账号最后一次可用记录汇总，未计入到期、归属冲突和样本不足的账号。\n包含 " + known.Count(x => !x.IsCurrent) + " 个非实时快照。", "Latest available balances. Expired or conflicting cycles and accounts with insufficient data are excluded.\nSaved snapshots included: " + known.Count(x => !x.IsCurrent));
        miniSource.ToolTip = miniAggregate.ToolTip;
    }
    Button MiniTool(string key, string title, Action click)
    {
        var button = ButtonEl(Icon(key, MiniMuted, 16), click, title, Clear, 0, 0);
        button.Width = button.Height = 27;
        return button;
    }
    RadioButton MiniChoice(string title, string tip, Action choose)
    {
        var b = FilterButton(title, tip, false, choose);
        b.Foreground = B(MiniMuted);
        b.Tag = B(MiniChoiceTint);
        b.BorderBrush = B(W);
        b.Padding = English ? Sp(6, 0, 6) : Sp(8, 0, 8);
        b.FontSize = 12;
        b.Height = 24;
        return Tip(b, tip);
    }
    Border MiniChoices(StackPanel options, string title)
    {
        var strip = FilterStrip(options, title);
        strip.Background = B(MiniBand);
        strip.Padding = new Thickness(2);
        return strip;
    }
    Grid BuildMiniSingle()
    {
        miniSmallDot = Dot(MiniAccent, 6);
        miniSmallName = Txt("", 12.5, W, true);
        miniSmallName.MaxWidth = English ? 72 : 60;
        miniSmallLink = ButtonEl(Col("a *", miniSmallDot, Pad(miniSmallName, 6)), ShowAccounts, T("查看账号用量", "View accounts"), Clear, 3, 4);
        miniSmallLink.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        miniSmallValue = Txt("", 16, MiniAccent, true);
        var rail = MiniTrack(out miniSmallBar, 5);
        miniSmallTime = Txt("", 12, MiniMuted);
        miniSmallTimer = Row(Icon("time", MiniMuted, 13), Pad(miniSmallTime, 4));
        var grow = ButtonEl(Row(Txt(T("展开", "Expand"), 12, W, true), Pad(Icon("drop", W, 13), 4)), () => SetMiniMode(0), T("展开实时监控", "Open live view"), MiniChoiceTint, 7, 0);
        grow.Height = 28;
        var gear = MiniTool("settings", T("悬浮窗设置", "Floating window settings"), FloatSettings);
        var balance = new Viewbox { Child = miniSmallValue, StretchDirection = StretchDirection.DownOnly, MaxWidth = English ? 95 : 93 };
        return Pad(Col("* a 41 a a", miniSmallLink, Pad(balance, 4), Pad(rail, 7, 0, 7), miniSmallTimer,
            Pad(Row(grow, Pad(gear, 2)), 7)), 7, 0, 4);
    }
    Grid BuildMiniLive()
    {
        miniAmount = Txt("", 29, W, true);
        miniQuota = Tip(Txt("", 12.5, MiniMuted), T("拖动空白处移动悬浮窗，双击返回主窗口。", "Drag a blank area to move. Double-click to return to the dashboard."));
        miniTime = Txt("", 13, W, true);
        miniReset = Row(Icon("time", MiniMuted, 15), Pad(Txt(T("距重置", "Reset in"), 12, MiniMuted), 5, 0, 6), miniTime);
        var headline = Col("* a", Col("a *", miniAmount, Pad(miniQuota, 8, 5)), End(miniReset));
        var rail = MiniTrack(out miniProgress, 6);
        FrameworkElement Metric(string key, string label, string color, out TextBlock number)
        {
            number = Txt("", 20, W, true);
            var value = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = number,
                Height = 27
            };
            return Pad(Mid(Stack(Row(Icon(key, color, 15), Pad(Txt(label, 12, MiniMuted), 5)), value)), 0, 5);
        }
        miniTokenBlock = Metric("token", T("Token 用量", "Tokens"), "#8AC7FF", out miniTokens);
        miniCostBlock = Metric("wallet", T("API 等值", "Est. API cost"), MiniAccent, out miniCost);
        miniValues = Col("* a *", miniTokenBlock, Mid(new Border { Height = 36, Width = 1, Background = B("#476081") }), miniCostBlock);
        miniTokenRate = Txt("", 12, MiniMuted);
        miniDollarRate = Txt("", 12, MiniMuted);
        miniRateBlock = Mid(Col("* 1 *", Col("a *", Icon("bars", "#8AC7FF", 15), Pad(miniTokenRate, 5)), new Grid(),
            Pad(Col("a *", Icon("pulse", MiniAccent, 15), Pad(miniDollarRate, 5)), 17)));
        miniRateBlock.MinHeight = 22;
        miniForecast = Txt("", 12.5, MiniAccent, true);
        miniUsageRate = End(Txt("", 12, MiniMuted));
        var forecast = Box(Col("* a", Pad(miniForecast, 0, 0, 8), miniUsageRate), "#5910223D", 7);
        forecast.Padding = Sp(10, 1, 10, 1);
        miniForecastBlock = Pad(forecast, 0, 5);
        return Rows("55 56 28 35", Rows("43 10", headline, rail), miniValues, miniRateBlock, miniForecastBlock);
    }
    Grid BuildMiniOther()
    {
        miniList = Stack();
        miniEmpty = Txt(T("暂无账号记录。请登录 Codex 后刷新。", "No accounts. Sign in to Codex and refresh."), 12.5, MiniMuted);
        miniEmpty.Height = 47;
        miniEmpty.TextAlignment = TextAlignment.Center;
        miniList.Children.Add(miniEmpty);
        for (int i = 0; i < MiniRows; i++)
        {
            var name = Txt("", 13, W, true);
            var plan = Txt("", 11.5, MiniMuted);
            var dot = Dot(MiniAccent, 6);
            var amount = End(Txt("", 15, W, true));
            var bar = MiniTrack(out var fill, 5);
            var state = End(Txt("", 11.5, MiniMuted));
            var stamp = End(Txt("", 11.5, MiniMuted));
            var line = Col("11 112 * 60 88", dot, Mid(Stack(Pad(name, 0, 0, 9), plan)), bar, amount, Mid(Stack(state, stamp)));
            Button button = null!;
            button = ButtonEl(line, () =>
            {
                if (button.Tag is not int id || accounts.Find(id) == null)
                    return;
                ShowAccounts();
                FocusAccount(id);
            }, T("查看账号详情", "View account details"), Clear, 1, 0);
            button.Height = 47;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            miniList.Children.Add(button);
            miniSlots.Add(new(button, name, plan, amount, fill, state, stamp, dot));
        }
        miniAggregate = Txt("", 13, MiniAccent, true);
        miniSource = End(Txt("", 12, MiniMuted));
        var total = Box(Col("* a", Pad(miniAggregate, 0, 0, 6), miniSource), "#5910223D", 7);
        total.Padding = Sp(10, 0, 10);
        return Rows("a 42", miniList, Pad(total, 0, 6, 0, 5));
    }
    void BuildMini()
    {
        var mark = new Viewbox { Child = Mark(), Width = 21, Height = 21 };
        miniUser = Txt("", 12.5, W, true);
        miniPlan = Txt("", 12, MiniMuted);
        miniAccountLink = ButtonEl(Row(mark, Pad(miniUser, 7), Pad(miniPlan, 0, 0, 3), Icon("next", MiniMuted, 13)), ShowAccounts, T("查看各账号用量", "View all accounts"), Clear, 3, 3);
        miniAccountLink.HorizontalAlignment = HorizontalAlignment.Left;
        miniRefresh = MiniTool("refresh", T("刷新用量与额度   F5", "Refresh usage & quota   F5"), Manual);
        miniPinButton = MiniTool("pin", T("置顶", "Pin"), Pin);
        miniSizeButton = MiniTool("drop", T("切换到单行极简模式", "Switch to compact view"), ToggleMiniSize);
        miniSizeButton.RenderTransformOrigin = new Point(.5, .5);
        miniSizeButton.RenderTransform = new RotateTransform(180);
        miniCloseButton = MiniTool("close", T("退出助手", "Exit monitor"), Close);
        var tools = Row(miniRefresh, miniPinButton, MiniTool("settings", T("悬浮窗设置", "Floating window settings"), FloatSettings), miniSizeButton,
            MiniTool("zoom", T("返回主窗口   Ctrl + M", "Return to dashboard   Ctrl + M"), ToggleMini), MiniTool("minus", T("收起到系统托盘", "Minimize to tray"), Hide), miniCloseButton);
        var top = Col("* a", miniAccountLink, tools);
        miniMeter = MiniChoice(T("计量", "Task"), T("查看本轮计量", "View tracked usage this cycle"), () => SelectMiniRange(2));
        miniCycle = MiniChoice(T("本轮", "Cycle"), T("当前账号本轮用量与费用", "Usage and cost this cycle"), () => SelectMiniRange(0));
        miniRanges = MiniChoices(Row(miniCycle,
            MiniChoice(T("今日", "Today"), T("当前账号今天零时至今的用量与费用，含已归属的跨周期记录", "Today's assigned usage across cycles for this account"), () => SelectMiniRange(1)), miniMeter), T("迷你窗统计范围", "Floating window period"));
        var real = MiniChoice(T("实时", "Live"), T("当前账号的用量、速度和预测", "Current account, usage rate and forecast"), () => SetMiniMode(0));
        var many = MiniChoice(T("多账号", "Accounts"), T("查看所有已确认账号的最新快照", "Latest snapshots for all confirmed accounts"), () => SetMiniMode(2));
        miniModes = MiniChoices(Row(real, many), T("悬浮窗模式", "Floating window view"));
        miniIndicator = Dot(MiniAccent, 6);
        miniStatus = Txt("", 11.5, MiniMuted);
        miniStatusGroup = Row(miniIndicator, Pad(miniStatus, 6));
        miniPrev = MiniTool("back", T("上一页", "Previous page"), () => { miniPage--; Mini(); });
        miniNext = MiniTool("next", T("下一页", "Next page"), () => { miniPage++; Mini(); });
        miniPages = Txt("", 12, MiniMuted);
        miniPagination = Row(miniPrev, Pad(miniPages, 6, 0, 6), miniNext);
        miniFooter = Col("a * a a", miniModes, new Grid(), Pad(miniRanges, 0, 0, English ? 10 : 14), Row(miniStatusGroup, miniPagination));
        miniSingle = BuildMiniSingle();
        miniLive = BuildMiniLive();
        miniOther = BuildMiniOther();
        miniPanel = new Border();
        miniFull = Rows("36 * 44", Pad(top, 10, 2, 7), Pad(miniPanel, 15, 0, 15), Pad(miniFooter, 15, 2, 15, 2));
        miniStage = new Border { LayoutTransform = miniScale };
        var tint = UiStyle.Theme == "flat" ? UiStyle.HeroStart : UiStyle.Mix(UiStyle.HeroStart, UiStyle.HeroEnd, .58);
        miniLayout = new Grid { Background = Fade(UiStyle.Hex(UiStyle.HeroStart), UiStyle.Hex(tint), 24), ClipToBounds = true };
        KeyboardNavigation.SetTabNavigation(miniLayout, KeyboardNavigationMode.Cycle);
        miniLayout.Children.Add(miniStage);
        EnableMiniDrag(miniLayout);
    }
    async Task PreviewFloating(Func<string, Task> shot)
    {
        if (preview == null || !mini)
            throw new InvalidOperationException("Requires a mini preview.");
        var scale = prefs.FloatScale;
        var show = prefs.ShowMiniCost;
        try
        {
            SetMiniMode(2);
            await shot("-mini-accounts");
            StateTests.Check(MiniMode == 2 && miniPanel.Child == miniOther && miniStage.Child == miniFull, "account panel");
            // Exercise paging without assigning any of the user's historical periods.
            var sample = Enumerable.Range(0, 5).Select(i =>
            {
                var person = new AccountProfile(100 + i, null, i == 0 ? T("用于测试长备注的模拟账号", "Example account with a long name") : T("模拟账号 0", "Example account 0") + (i + 1));
                var q = new Limit(Now + (i == 3 ? -60 : 7200 + i * 300), 10080, new[] { 20, 90, 100, 45, 60 }[i], "pro", Now - i * 300);
                var p = new AccountPeriod(q, person, true, i == 4);
                return new ResourceSlot(person, p, i == 0, i == 3, i == 4, i == 2 ? null : 1000000L, 20m);
            }).ToList();
            DrawMiniAccounts(sample);
            await shot("-mini-mock");
            StateTests.Check(miniPage == 0 && miniNext.IsEnabled && !miniPrev.IsEnabled && miniAggregate.Text == RemainingTokens(2000000), "exclude expired and conflicting estimates");
            miniPage = 1;
            DrawMiniAccounts(sample);
            StateTests.Check(miniPrev.IsEnabled && !miniNext.IsEnabled && miniSlots[1].Button.Visibility == Visibility.Collapsed, "multi-account paging");
            StateTests.Check(miniRowCount == 1 && Height == MiniHeight && miniSource.Text.Contains("2/5"), "short page height and all-page total");
            await shot("-mini-last");
            DrawMiniAccounts(new List<ResourceSlot>());
            StateTests.Check(miniEmpty.Visibility == Visibility.Visible && miniPage == 0 && miniSource.Text.Length == 0 &&
                miniPagination.Visibility == Visibility.Collapsed, "empty list has no 0/0 pager");
            await shot("-mini-empty");
            DrawMiniAccounts(sample);
            StateTests.Check(miniRowCount == MiniRows && miniSlots[3].Quota.Text == "—" && miniSlots[2].Quota.Text == "0%", "expired and exhausted states are distinct");
            SetMiniMode(0);
            StateTests.Check(miniPagination.Visibility == Visibility.Collapsed && miniStatusGroup.Visibility == Visibility.Visible, "live mode hides account arrows");
            await shot("-mini-return");
            miniPage = 0;
            prefs.FloatScale = .85;
            SetMiniMode(1);
            var savedDirty = dailyDirty;
            var savedRange = range;
            var savedStats = stats;
            try
            {
                dailyDirty = true;
                for (int i = 0; i < 10; i++)
                    Render(true);
                StateTests.Check(dailyDirty && ReferenceEquals(savedRange, range) && ReferenceEquals(savedStats, stats),
                    "compact refresh preserves pending daily work and skips dashboard aggregation");
                StateTests.Check(KeyboardNavigation.GetTabNavigation(miniLayout!) == KeyboardNavigationMode.Cycle &&
                    miniSmallLink.IsTabStop, "compact keyboard navigation");
            }
            finally { dailyDirty = savedDirty; }
            await shot("-mini-line");
            StateTests.Check(MiniMode == 1 && Height < 46 && miniStage.Child == miniSingle && miniSmallBar.Parent is Grid track && track.ActualWidth > 12, "one-line mode");
            prefs.FloatScale = 1.25;
            prefs.ShowMiniCost = false;
            SetMiniMode(0);
            await shot("-mini-scale");
            StateTests.Check(miniCostBlock.Visibility == Visibility.Collapsed && Width == MiniWidth, "mini custom metrics");
            StateTests.Check(miniTokenRate.ActualHeight <= miniRateBlock.ActualHeight && miniDollarRate.ActualHeight <= miniRateBlock.ActualHeight, "speed line fits");
        }
        finally
        {
            prefs.FloatScale = scale;
            prefs.ShowMiniCost = show;
            SetMiniMode(0);
            FitMiniView();
        }
    }
    void EnableMiniDrag(Grid host)
    {
        Point? start = null;
        host.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled || e.LeftButton != MouseButtonState.Pressed)
                return;
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                ToggleMini();
                return;
            }
            if (host.CaptureMouse())
                start = e.GetPosition(host);
        };
        host.MouseLeftButtonUp += (_, _) => { if (host.IsMouseCaptured) host.ReleaseMouseCapture(); };
        host.LostMouseCapture += (_, _) => start = null;
        host.MouseMove += (_, e) =>
        {
            if (!host.IsMouseCaptured || start is not Point p || e.LeftButton != MouseButtonState.Pressed)
                return;
            Vector delta = e.GetPosition(host) - p;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
               Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            host.ReleaseMouseCapture();
            try
            {
                DragMove();
            }
            catch (InvalidOperationException) { return; }
            if (!mini || closing || preview != null)
                return;
            FloatAfterDrag();
        };
    }
}
