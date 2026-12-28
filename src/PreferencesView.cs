using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace UsageDesk;

public partial class Dashboard
{
    TextBlock? syncLabel, priceLabel, remainingLabel, dailyCostLabel;
    TextBlock? startMiniNote, alertStatusLabel, alertHint, emptyQuotaLabel, dailyBudgetLabel;
    Button? startMiniToggle, alertConnection, surgeButton;
    FrameworkElement? quotaSyncPicker, lowQuotaPicker, budgetEditor, alertSummary;
    StackPanel? alertWindows;
    List<Limit>? shownAlertWindows;
    int shownLowLimit;
    bool? shownLocalMode;
    TextBox? exchangeBox, budgetBox;
    string lastRateInput = "";
    // Keep uncommitted edits in this window only, including across theme and view rebuilds.
    string? rateDraft, budgetDraft;
    Action? clearRate, clearBudget;

    void UpdateSettingsStatus()
    {
        if (page != 4 || mini)
            return;
        UpdateConnectionSettings(HistoryOnly);
        if (syncLabel != null)
        {
            var pending = ready ? pendingText : T("正在建立用量索引…", "Indexing usage…");
            syncLabel.Text = fetchFailed ? T("本机记录读取失败，正在重试。", "Local scan failed. Retrying.")
                : errors > 0 ? pending + " · " + N(errors) + T(" 处读取异常", " log errors") : pending;
            syncLabel.Foreground = B(fetchFailed || errors > 0 ? Warm : Sub);
        }
        if (priceLabel != null)
        {
            priceLabel.Text = T(
                $"{(tariff.UsingEmbedded ? "内置" : "本地")}价格表  ·  {tariff.Date}  ·  {tariff.Models.Count} 种模型\n单次输入超过 {N(tariff.LongThreshold)} Token（含缓存）时，整笔按长上下文费率估算。",
                $"{(tariff.UsingEmbedded ? "Built-in" : "Local")} rate card  ·  {tariff.Date}  ·  {tariff.Models.Count} models\nLong-context prices apply above {N(tariff.LongThreshold)} input tokens, including cached tokens.") + (ratesBad ? "\n" + rateNotice : "");
            priceLabel.Foreground = B(ratesBad ? Warm : Sub);
        }
        if (exchangeBox != null && !exchangeBox.IsKeyboardFocusWithin && rateDraft == null && exchangeBox.Text == lastRateInput)
        {
            string value = AmountString(tariff.UsdCny);
            if (value != lastRateInput)
                exchangeBox.Text = lastRateInput = value;
        }
    }
    // Connection settings can change while this page stays open. Keep the editors
    // and their drafts in place when switching to or from local history.
    void UpdateConnectionSettings(bool localOnly)
    {
        UpdateAlertSummary(localOnly);
        if (shownLocalMode == localOnly)
            return;
        shownLocalMode = localOnly;
        if (startMiniToggle != null && startMiniNote != null)
        {
            startMiniToggle.IsEnabled = !localOnly;
            startMiniNote.Text = localOnly
                ? T("仅本机历史模式下暂停。启用额度查询后，下次启动时沿用原设置。", "Paused in local history mode. Your preference applies at the next start after quota sync is enabled.")
                : T("下次启动时直接显示悬浮窗。仅本机历史模式下暂停。", "Open the floating window at startup. Paused in local history mode.");
            startMiniNote.Foreground = B(localOnly ? Warm : Sub);
        }
        if (quotaSyncPicker != null)
            quotaSyncPicker.IsEnabled = !localOnly;
        if (lowQuotaPicker != null)
            lowQuotaPicker.IsEnabled = !localOnly;
        if (budgetEditor != null)
            budgetEditor.IsEnabled = !localOnly;
        if (surgeButton != null)
            surgeButton.IsEnabled = !localOnly;
        if (alertConnection != null)
            alertConnection.Visibility = localOnly && prefs.LocalAccess ? Visibility.Visible : Visibility.Collapsed;
        if (alertSummary != null)
            alertSummary.Visibility = localOnly ? Visibility.Collapsed : Visibility.Visible;
    }

    void UpdateAlertSummary(bool localOnly)
    {
        if (dailyCostLabel == null || dailyBudgetLabel == null || alertStatusLabel == null || alertHint == null)
            return;
        var limits = localOnly || CheckingIdentity ? new List<Limit>() : ActiveLimits();
        ShowAlertWindows(limits);
        bool confirmed = ready && limits.Count > 0 && !accountOverlap;
        bool snapshot = limits.Count > 0 && fallback;
        string paused = T("提醒已暂停", "Alerts paused");
        string status = localOnly ? T("仅本机历史", "Local history only")
            : CheckingIdentity ? T("账号待确认", "Account unverified")
            : limits.Count == 0 && offline ? T("未连接", "Offline")
            : refreshPending ? T("等待新读数", "Awaiting sync")
            : limits.Count == 0 ? getting ? T("正在同步额度", "Syncing quota") : T("额度未同步", "Quota unavailable")
            : accountOverlap ? T("周期归属待确认", "Cycle ownership unclear")
            : snapshot ? T("上次快照", "Last snapshot")
            : !ready ? T("正在建立索引", "Indexing usage")
            : alertError ?? (IsSample ? T("演示模式", "Demo") : T("已连接", "Connected"));
        bool stopped = !confirmed || snapshot || alertError != null;
        alertStatusLabel.Text = stopped ? status + " · " + paused : status;
        alertStatusLabel.Foreground = B(stopped ? Warm : IsSample ? Sub : Teal);
        alertHint.Text = localOnly
            ? T("已保留额度、每日预算和异常提醒设置。启用额度查询并确认账号后生效。", "Quota, daily budget and unusual usage settings are retained. Alerts require quota sync and a verified account.")
            : CheckingIdentity || accountOverlap ? T("账号或周期归属确认前，隐藏今日金额并暂停提醒。", "Daily costs are hidden and alerts are paused until the account and cycle are verified.")
            : snapshot ? T($"上次额度同步于 {DateLabel(live?.Stamp ?? 0)}。同步恢复后再发送提醒。", $"Quota last synced on {DateLabel(live?.Stamp ?? 0)}. Alerts resume after a successful sync.")
            : !confirmed ? T("获取当前账号的额度和本机用量后，才能发送提醒。", "Alerts require current account quota and local usage data.")
            : IsSample ? T("演示数据仅用于预览，不发送 Windows 通知。", "Sample data only. No Windows notifications are sent.")
            : T("助手运行时通过 Windows 系统通知提醒。", "Windows notifications are available while the app is running.");

        // Use the same account/day cache as the notification check. A second
        // scan-based cache can retain the previous account after a login change.
        var current = confirmed ? ConfirmedToday() : null;
        bool overBudget = current != null && prefs.DailyBudget > 0 && current.Cash >= prefs.DailyBudget;
        dailyCostLabel.Text = current == null ? "—" : Cash(current);
        dailyCostLabel.Foreground = B(overBudget ? Warm : Ink);
        bool incomplete = fetchFailed || errors > 0;
        dailyBudgetLabel.Text = current == null ? T("等待确认", "Awaiting data")
            : incomplete ? T("本机记录可能不完整", "Usage may be incomplete")
            : overBudget ? T("已达到提醒金额", "Budget reached")
            : prefs.DailyBudget > 0 ? T("提醒金额 $", "Alert at $") + AmountString(prefs.DailyBudget)
            : T("未开启每日提醒", "Daily alert off");
        dailyBudgetLabel.Foreground = B(overBudget || incomplete ? Warm : Sub);
    }

    void ShowAlertWindows(List<Limit> limits)
    {
        if (alertWindows == null || emptyQuotaLabel == null)
            return;
        // Only rebuild the read-only rows when a reading expires, changes or
        // crosses a newly selected threshold. Keep the input controls untouched.
        limits.Sort((a, b) => a.Minutes.CompareTo(b.Minutes));
        if (shownAlertWindows != null && shownLowLimit == prefs.LowLimit && shownAlertWindows.SequenceEqual(limits))
            return;
        shownAlertWindows = limits;
        shownLowLimit = prefs.LowLimit;
        alertWindows.Children.Clear();
        emptyQuotaLabel.Visibility = limits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        remainingLabel = emptyQuotaLabel;
        foreach (var limit in limits)
        {
            bool exhausted = limit.Left <= 0;
            bool low = exhausted || prefs.LowLimit > 0 && limit.Left <= prefs.LowLimit;
            string tone = low ? Warm : Teal;
            var label = MonitorRules.WindowLabel(limit);
            var percent = Txt(limit.Left is > 0 and < .05 ? "<0.1%" : $"{limit.Left:0.#}%", 18, tone, true);
            if (alertWindows.Children.Count == 0)
                remainingLabel = percent;
            var state = exhausted ? T("已用完", "Used up") : T("已达阈值", "Low");
            var reset = T("重置 ", "Resets ") + DateLabel(limit.Reset);
            var line = Col("1* .74* 1* 1.55*", FitMetric(Txt(label, 13, Ink, true)), End(FitMetric(percent)),
                Pad(low ? FitMetric(Txt(state, 12, Warm, true)) : Bar(limit.Left / 100, Sea), 10, 0, 10),
                End(FitMetric(Txt(reset, 12, exhausted ? Warm : Sub))));
            AutomationProperties.SetName(line, $"{label} · {percent.Text} · " + (low ? state + " · " : "") + reset);
            alertWindows.Children.Add(Pad(line, 0, 5));
        }
    }
    static string AmountString(decimal n) => n.ToString("0.####", US);

    bool CancelPreferenceInput()
    {
        if (page != 4 || mini)
            return false;
        if (exchangeBox?.IsKeyboardFocusWithin == true && rateDraft != null)
        {
            clearRate?.Invoke();
            return true;
        }
        if (budgetBox?.IsKeyboardFocusWithin == true && budgetDraft != null)
        {
            clearBudget?.Invoke();
            return true;
        }
        return false;
    }

    void ResetPrefs()
    {
        if (MessageBox.Show(this, T("将恢复外观、语言、同步和提醒设置，关闭联网汇率并移除本工具的登录启动项。未保存的输入会被清除。\n\n账号、月度记录和任务历史会保留。", "Reset appearance, language, sync and alerts, turn off online rates and remove this app’s startup entry? Unsaved edits will be lost. Accounts, monthly reports and timers will be kept."),
            T("恢复默认设置？", "Reset preferences?"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        if (!ClearStartupPreference())
        {
            Notify(T("启动项移除失败，请检查 Windows 权限。", "Unable to remove startup entry. Check Windows permissions."));
            return;
        }
        ResetAppearance();
        ResetExchange();
        Array.Clear(settingsScroll);
        ResetSurges();
        ResetFloatPreferences();
        prefs.MiniCompact = prefs.CompactNav = prefs.Dark = prefs.Pinned = prefs.ShowTitles = prefs.StartMini = prefs.CloseToTray = false;
        overrideFold = null;
        prefs.Exchange = prefs.DailyBudget = 0;
        prefs.LowLimit = 0;
        prefs.ScanSeconds = 3;
        prefs.SyncSeconds = 120;
        rateDraft = budgetDraft = null;
        titles.Clear();
        ResetSearch();
        group = 0;
        Topmost = false;
        tariff = IsSample ? Tariff.Embedded() : Tariff.Load();
        tariff = tariff with
        {
            UsdCny = InitialRate(tariff)
        };
        ratesBad = tariff.Warning != null;
        DataChanged();
        historyStats.Clear();
        dailyDirty = true;
        SyncCurrent(true);
        nextScan = 0;
        bool ok = Save();
        RefreshAppearance(false);
        if (ok)
            Notify(T("偏好已恢复默认", "Preferences reset"));
    }
    Button Toggle(string label, bool value, Action<bool> changed)
    {
        var knob = Dot(W, 17);
        var rail = Box(knob, Clear, 12, 3);
        rail.Width = 42;
        Button button = null!;
        void Paint()
        {
            knob.HorizontalAlignment = value ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            rail.Background = B(value ? ActionColor : Dark ? "#495970" : "#A8B6C9");
            string state = value ? T("已开启", "On") : T("已关闭", "Off");
            button.ToolTip = label + " · " + state;
            AutomationProperties.SetItemStatus(button, state);
        }
        button = ButtonEl(rail, () => { value = !value; Paint(); changed(value); }, label, Clear, 1, 6);
        Paint();
        return button;
    }

    TextBlock PrefNote(string text)
    {
        var note = Txt(text, 12, Sub);
        note.TextWrapping = TextWrapping.Wrap;
        note.TextTrimming = TextTrimming.None;
        note.LineHeight = Math.Ceiling(19 * FontScale);
        return note;
    }
    Grid Setting(string label, string description, FrameworkElement field) => Setting(label, PrefNote(description), field);
    Grid Setting(string label, TextBlock description, FrameworkElement field)
    {
        var words = Mid(Stack(Txt(label, 13.5, Ink, true), Pad(description, 0, 3)));
        return Pad(Col("* a", Pad(words, 0, 0, 9), Mid(field)), 0, 14, 0, 14);
    }
    Grid PrefHeading(string label, string icon, FrameworkElement? after = null, bool secondary = false)
    {
        var marker = Box(Icon(icon, secondary ? Teal : Purple, 18), secondary ? Aqua : Tint, 9, 7);
        return Pad(Col("* a", Row(marker, Pad(Txt(label, 16, Ink, true), 10)), after ?? new Border()), 0, 0, 0, 4);
    }
    void CommitChoice(Action change, bool alert = false)
    {
        change();
        bool ok = Save();
        UpdateSettingsStatus();
        if (ok)
            Notify(T("已保存选项", "Saved"));
        if (alert)
            CheckWarnings();
    }

    // Let the active control keep keyboard focus. Only the setting that changed is saved:
    // changing an interval must not reload either of the two amount editors.
    FrameworkElement InlineSetting(string label, string hint, string[] options, int[] values,
        int current, Action<int> apply, bool alert = false, string? pausedHint = null)
    {
        var selected = Array.IndexOf(values, current);
        string Description() => Array.IndexOf(values, current) < 0 ? T("当前值 ", "Current value ") + current + T("（自定义）", " (custom)") : hint;
        var note = PrefNote(Description());
        var strip = Switcher(options, selected, i =>
        {
            int next = values[i];
            if (current == next)
                return;
            current = next;
            note.Text = hint;
            CommitChoice(() => apply(next), alert);
        }, true);
        AutomationProperties.SetName(strip, label);
        if (strip.Child is StackPanel row && row.Children.Count == values.Length)
        {
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = values.Length };
            KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Once);
            while (row.Children.Count > 0)
            {
                var item = row.Children[0];
                row.Children.RemoveAt(0);
                grid.Children.Add(item);
            }
            strip.Child = grid;
        }
        strip.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (strip.Child is Panel choices)
        {
            for (int i = 0; i < choices.Children.Count; i++)
            {
                var item = choices.Children[i];
                AutomationProperties.SetName(item, label + " " + options[i]);
                if (item is Control control)
                {
                    control.MinWidth = 0;
                    control.Padding = Sp(2, 0, 2, 0);
                    control.ToolTip = label + " · " + options[i];
                }
            }
        }
        var setting = Pad(Stack(Col("a *", Txt(label, 13.5, Ink, true), End(Pad(note, 8))), Pad(strip, 0, 9)), 0, 5, 0, 8);
        if (pausedHint != null)
            setting.IsEnabledChanged += (_, _) =>
            {
                note.Text = setting.IsEnabled ? Description() : pausedHint;
                note.Foreground = B(setting.IsEnabled ? Sub : Warm);
                strip.Opacity = setting.IsEnabled ? 1 : .6;
            };
        return setting;
    }

    FrameworkElement AmountRow(bool rate)
    {
        string label = rate ? T("美元兑人民币", "USD to CNY") : T("每日提醒（USD）", "Daily alert (USD)");
        string help = rate ? T("1 美元折合的人民币金额", "CNY equivalent of one US dollar") : T("按当前账号的自然日累计，填 0 关闭。", "Daily total for this account. Enter 0 to disable.");
        string SavedValue() => AmountString(rate ? tariff.UsdCny : prefs.DailyBudget);
        var value = new TextBox { Text = (rate ? rateDraft : budgetDraft) ?? SavedValue(), MaxLength = 12, TextAlignment = TextAlignment.Right };
        AutomationProperties.SetName(value, label);
        if (rate)
        {
            exchangeBox = value;
            lastRateInput = SavedValue();
        }
        else
            budgetBox = value;
        var shell = InputBox(value);
        shell.Width = 102;
        var note = PrefNote(help);
        decimal min = rate ? 0.01m : 0, max = rate ? 1000 : 1000000;
        bool Valid(out decimal n) => decimal.TryParse(value.Text.Trim(), NumberStyles.AllowDecimalPoint, US, out n) &&
              n >= min && n <= max && decimal.Round(n, 4) == n;
        void Accept()
        {
            if (!Valid(out var n))
            {
                note.Foreground = B(Warm);
                note.Text = T($"请输入 {min} 至 {max} 的数值，最多四位小数。", $"Enter a value from {min} to {max}, up to 4 decimal places.");
                value.Focus();
                value.SelectAll();
                return;
            }
            if (rate)
                ManualRateSaved(n);
            else
            {
                prefs.DailyBudget = n;
                budgetDraft = null;
            }
            bool saved = Save();
            value.Text = SavedValue();
            RefreshDraft();
            UpdateSettingsStatus();
            if (saved)
                Notify(label + T("已保存", " saved"));
            if (!rate)
                CheckWarnings();
        }
        var appliedIcon = Icon("check", Teal, 15);
        var appliedLabel = Txt("", 12, Sub);
        var applied = Row(appliedIcon, Pad(appliedLabel, 3));
        applied.HorizontalAlignment = HorizontalAlignment.Right;
        Button save = null!;
        save = ActionButton(T("保存", "Save"), Accept, null, true);
        AutomationProperties.SetName(save, T("保存", "Save") + label);
        var state = new Grid { Width = English ? 88 : 70, Height = 42 };
        state.Children.Add(applied);
        state.Children.Add(save);
        void RefreshDraft()
        {
            var draft = value.Text == SavedValue() ? null : value.Text;
            if (rate)
            {
                rateDraft = draft;
                if (draft == null)
                    lastRateInput = value.Text;
            }
            else
                budgetDraft = draft;
            bool paused = !rate && !value.IsEnabled;
            bool off = !rate && prefs.DailyBudget == 0;
            appliedIcon.Visibility = paused || off ? Visibility.Collapsed : Visibility.Visible;
            appliedLabel.Text = paused ? draft == null ? T("已暂停", "Paused") : T("草稿", "Draft")
                : off ? T("已关闭", "Off") : T("已应用", "Applied");
            applied.Visibility = paused || draft == null ? Visibility.Visible : Visibility.Collapsed;
            save.Visibility = paused || draft == null ? Visibility.Collapsed : Visibility.Visible;
            if (paused)
            {
                note.Text = T("启用额度查询后可设置每日预算提醒。", "Enable quota sync to set a daily budget alert.");
                note.Foreground = B(Warm);
                return;
            }
            note.Text = draft == null ? help : Valid(out _) ? T("按 Enter 保存，按 Esc 撤销。", "Enter to save, Esc to cancel.") : T($"请输入 {min} 至 {max} 的数值，最多四位小数。", $"Enter a value from {min} to {max}, up to 4 decimal places.");
            note.Foreground = B(draft == null ? Sub : Valid(out _) ? Purple : Warm);
        }
        void Cancel()
        {
            if (rate)
                lastRateInput = SavedValue();
            value.Text = SavedValue();
            RefreshDraft();
            value.SelectAll();
        }
        if (rate)
            clearRate = Cancel;
        else
            clearBudget = Cancel;
        value.TextChanged += (_, _) => RefreshDraft();
        if (!rate)
            value.IsEnabledChanged += (_, _) => RefreshDraft();
        value.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (save.Visibility == Visibility.Visible)
                    Accept();
            }
        };
        RefreshDraft();
        return Pad(Col("* a", Pad(Mid(Stack(Txt(label, 13.5, Ink, true), Pad(note, 0, 3))), 0, 0, 6),
            Row(shell, Pad(state, 7))), 0, 8, 0, 8);
    }
    int settingsPage;
    readonly double[] settingsScroll = new double[4];
    Border? settingsTabs;
    Grid? settingsPanels;
    void SelectSettingsPage(int next)
    {
        if (next == settingsPage || next < 0 || next >= 4 || settingsPanels == null)
            return;
        settingsScroll[settingsPage] = scroller.VerticalOffset;
        settingsPage = next;
        for (int i = 0; i < settingsPanels.Children.Count; i++)
            settingsPanels.Children[i].Visibility = i == next ? Visibility.Visible : Visibility.Collapsed;
        if (settingsTabs != null)
            SetOption(settingsTabs, next);
        scroller.ScrollToVerticalOffset(settingsScroll[next]);
        UpdateSettingsStatus();
    }
    void SettingsToolbar()
    {
        var names = English ? new[] { "Appearance", "General", "Data & rates", "Alerts" } : new[] { "外观", "常规", "数据与汇率", "用量提醒" };
        settingsTabs = Switcher(names, settingsPage, SelectSettingsPage);
        var restore = ActionButton(T("恢复默认", "Reset"), ResetPrefs, "refresh");
        container.Child = Pad(Col("a * a", settingsTabs, new Grid(), restore), 22, 16, 22, 16);
    }
    FrameworkElement GeneralSettings()
    {
        var locale = Switcher(new[] { "简体中文", "English" }, English ? 1 : 0, i => SetLanguage(i == 1 ? "en-US" : "zh-CN", true));
        var region = Col("* a", Pad(Stack(Txt(T("界面语言", "Language"), 15, Ink, true), Pad(PrefNote(T("切换后立即生效，包括菜单和悬浮窗。", "Applies to the app, tray and floating window.")), 0, 5)), 0, 0, 15), Mid(locale));
        FrameworkElement Option(string label, string note, bool enabled, Action<bool> set) => Setting(label, note, Toggle(label, enabled, v => CommitChoice(() => set(v))));
        var startMiniLabel = T("启动时显示悬浮窗", "Start in floating mode");
        startMiniNote = PrefNote("");
        startMiniToggle = Toggle(startMiniLabel, prefs.StartMini, b => CommitChoice(() => prefs.StartMini = b));
        var life = Stack(PrefHeading(T("启动与窗口", "Startup and window"), "mini",
            ActionButton(T("悬浮窗设置", "Floating window"), FloatSettings, "settings")), StartupSettingRow(), Divider(),
            Setting(startMiniLabel, startMiniNote, startMiniToggle), Divider(),
            Option(T("关闭时最小化到托盘", "Close to tray"), T("关闭窗口后继续记录，可从托盘菜单退出。", "Keep monitoring when closed. Use the tray menu to quit."), prefs.CloseToTray, b => { prefs.CloseToTray = b; Header(); }));
        var data = Stack(PrefHeading(T("连接与隐私", "Connection and privacy"), "people",
            ActionButton(IsSample ? T("连接本机账号", "Connect to Codex") : T("连接设置", "Connection settings"), OpenSetup, "swap")),
            Option(T("显示本地会话标题", "Show local session titles"), T("仅在本机展示会话标题和项目名，导出时仍用匿名编号。", "Show titles and project names locally. Exports still use aliases."), prefs.ShowTitles, b =>
            {
                prefs.ShowTitles = b;
                titles.Clear();
                lastNames = 0;
                nextScan = 0;
                ResetSearch();
                group = 0;
                if (b)
                    _ = LoadTitles();
            }));
        if (IsSample)
            data.Children.Add(Pad(PrefNote(T("当前为演示模式。偏好仅在本次运行有效。", "Demo mode. Changes last for this session only.")), 0, 4));
        var commands = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (key, action) in new[] { ("F5", T("刷新", "Refresh")), ("Ctrl + B", T("侧栏", "Sidebar")), ("Ctrl + M", T("迷你窗口", "Float")), ("Ctrl + E", T("导出", "Export")), ("Ctrl + F", T("搜索会话", "Search")), ("Ctrl + / −", T("缩放", "Zoom")), ("Ctrl + 0", T("缩放还原", "Reset zoom")), ("Esc", T("撤销或返回", "Back")) })
        {
            var keyLabel = Box(Txt(key, 12, Ink, true), Light, 5);
            keyLabel.Padding = Sp(6, 4, 6, 4);
            commands.Children.Add(Pad(Row(keyLabel, Pad(Txt(action, 12, Sub), 7)), 0, 6, 20, 6));
        }
        return Stack(PanelCard(region, 20), Pad(PanelCard(life, 20), 0, 18), Pad(PanelCard(data, 20), 0, 18),
            Pad(PanelCard(Stack(Txt(T("快捷键", "Keyboard shortcuts"), 15, Ink, true), Pad(commands, 0, 9)), 20), 0, 18));
    }
    FrameworkElement DataSettings()
    {
        var sync = Stack(PrefHeading(T("数据同步", "Data sync"), "refresh", ActionButton(T("同步详情", "Sync details"), Diagnostics, "info")));
        sync.Children.Add(Pad(InlineSetting(T("本机用量刷新", "Local usage"), T("检查新增记录", "Check for new requests"),
            English ? new[] { "3 sec", "5 sec", "10 sec", "30 sec" } : new[] { "3 秒", "5 秒", "10 秒", "30 秒" },
            new[] { 3, 5, 10, 30 }, prefs.ScanSeconds, v => { prefs.ScanSeconds = v; nextScan = 0; }), 0, 13, 0, 17));
        sync.Children.Add(Divider());
        quotaSyncPicker = InlineSetting(T("账号额度查询", "Account quota"), T("从 Codex 同步额度", "Query Codex for the latest snapshot"),
            English ? new[] { "1 min", "2 min", "5 min", "10 min" } : new[] { "1 分钟", "2 分钟", "5 分钟", "10 分钟" },
            new[] { 60, 120, 300, 600 }, prefs.SyncSeconds, v => { prefs.SyncSeconds = v; nextPoll = Math.Min(nextPoll, SyncClock + v); },
            pausedHint: T("仅本机历史 · 在「常规」的连接设置中启用额度查询", "Local history only. Enable quota sync in General → Connection settings."));
        sync.Children.Add(Pad(quotaSyncPicker, 0, 16, 0, 13));
        syncLabel = PrefNote("");
        sync.Children.Add(Pad(Box(Col("24 *", Icon("info", Sub, 16), syncLabel), PanelTint, 10, 12), 0, 2));
        priceLabel = PrefNote("");
        var price = Stack(PrefHeading(T("计价规则", "Pricing"), "wallet"), Pad(priceLabel, 0, 9),
            Pad(PrefNote(T("API 等值按本机用量估算，实际订阅费用以账单为准。", "API estimates reflect local activity. Check your subscription invoice for actual charges.")), 0, 9));
        return Stack(ExchangeSection(), Pad(PanelCard(sync, 20), 0, 18), Pad(PanelCard(price, 20), 0, 18));
    }
    FrameworkElement AlertSettings()
    {
        lowQuotaPicker = InlineSetting(T("剩余额度提醒", "Low quota"), T("各周期分别判断，同一阈值每周期提醒一次", "Once per threshold per quota window"),
            new[] { T("关闭", "Off"), "5%", "10%", "15%", "20%", "30%" }, new[] { 0, 5, 10, 15, 20, 30 }, prefs.LowLimit, v => prefs.LowLimit = v, true,
            T("启用额度查询后可设置提醒", "Enable quota sync to set an alert"));
        budgetEditor = AmountRow(false);
        alertWindows = Stack();
        shownAlertWindows = null;
        emptyQuotaLabel = Txt("—", 20, Sub, true);
        dailyCostLabel = Txt("—", 20, Ink, true);
        dailyBudgetLabel = PrefNote("");
        var quota = Stack(Txt(T("各周期剩余额度", "Remaining quota"), 12.5, Sub), alertWindows, Pad(emptyQuotaLabel, 0, 5));
        var cost = Stack(FitMetric(Txt(T("今日 API 等值", "Today's API estimate"), 12.5, Sub)),
            Pad(FitMetric(dailyCostLabel), 0, 4), Pad(dailyBudgetLabel, 0, 2));
        alertSummary = Box(Col("2.45* 1 *", Pad(quota, 0, 0, 16), new Border { Background = B(Line) }, Pad(cost, 16)), PanelTint, 10, 16);
        alertStatusLabel = PrefNote("");
        alertStatusLabel.FontWeight = FontWeights.SemiBold;
        var status = Mid(Box(alertStatusLabel, PanelTint, 7));
        status.MaxWidth = 310 * FontScale;
        status.Padding = Sp(10, 4, 10, 4);
        alertHint = PrefNote("");
        alertConnection = ActionButton(T("连接设置", "Connection settings"), OpenSetup, "swap");
        var hint = Col("22 * a", Icon("info", Sub, 15), Pad(alertHint, 0, 0, 8), alertConnection);
        var alerts = Stack(PrefHeading(T("额度和预算", "Quota and budget"), "wallet", status),
            Pad(alertSummary, 0, 10), Pad(hint, 0, 10), Pad(lowQuotaPicker, 0, 18, 0, 16), Divider(), Pad(budgetEditor, 0, 13));
        surgeButton = ActionButton(T("异常提醒", "Alert settings"), SurgeSettings, "pulse");
        var abnormal = Col("* a", Pad(Stack(PrefHeading(T("异常消耗", "Unusual usage"), "pulse", secondary: true),
            Pad(PrefNote(T("连接账号后，监测额度骤降、缓存命中率下降和提前耗尽。", "Monitor quota drops, cache misses and early depletion for a connected account.")), 0, 4)), 0, 0, 20),
            Mid(surgeButton));
        return Stack(PanelCard(alerts, 20), Pad(PanelCard(abnormal, 20), 0, 18));
    }
    UIElement Settings()
    {
        var grid = settingsPanels = new Grid();
        foreach (var section in new FrameworkElement[] { AppearancePage(), GeneralSettings(), DataSettings(), AlertSettings() })
        {
            section.Visibility = grid.Children.Count == settingsPage ? Visibility.Visible : Visibility.Collapsed;
            grid.Children.Add(section);
        }
        shownLocalMode = null;
        UpdateSettingsStatus();
        return Pad(grid, 1, 0, 1, 16);
    }
    async Task LoadTitles()
    {
        var data = await Task.Run(source.ReadTitles);
        if (prefs.ShowTitles && !closing)
        {
            titles = data;
            lastNames = SyncClock;
            Notify(data.Count == 0 ? T("未找到可读标题，继续使用匿名编号", "No titles found. Using aliases.") : T("仅在本机显示会话标题", "Session titles are visible locally"));
            if (page is 0 or 1)
                Render();
        }
    }
}
