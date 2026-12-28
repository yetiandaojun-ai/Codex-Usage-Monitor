using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
namespace UsageDesk;
public partial class Dashboard
{
    long DisplayedStart => viewing == null || AccountCalendar || MeasuringHere ? from :
        Math.Min(Math.Max(viewing.Start, from), range.Count == 0 ? long.MaxValue : range[0].Time);
    string SpanLabel => viewing == null ? T("等待额度数据", "Waiting for quota") : to <= from ? T("该时段不在所选周期内", "Outside this cycle") : DateLabel(DisplayedStart) + "  —  " + DateLabel(to - 1);
    void Maximize()
    {
        if (mini)
            ToggleMini();
        else
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }
    T Draggable<T>(T e) where T : Panel
    {
        e.Background = Brushes.Transparent;
        e.MouseLeftButtonDown += (_, ev) =>
        {
            if (ev.Handled || ev.LeftButton != MouseButtonState.Pressed)
                return;
            if (ev.ClickCount == 2)
            {
                if (mini)
                    ToggleMini();
                else
                    Maximize();
            }
            else
                try
                {
                    DragMove();
                }
                catch (InvalidOperationException) { }
        };
        return e;
    }
    const double SmallWidth = 1010;
    bool compactNav;
    Grid layout = new();
    System.Windows.Shapes.Ellipse? syncDot;
    Button? measureButton;
    bool? overrideFold;
    bool CompactNavigation => prefs.CompactNav || ViewWidth < 960 || (ViewWidth < SmallWidth && overrideFold != false);
    void EnableAdaptiveLayout()
    {
        // Coalesce within a frame, never wait for the resize gesture to stop.
        SizeChanged += (_, _) => QueueLayout();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(AdjustForDisplay));
        Closed += (_, _) => pendingLayout?.Abort();
    }
    void FitNavigation()
    {
        if (mini || layout.ColumnDefinitions.Count < 2)
            return;
        if (ViewWidth >= SmallWidth || ViewWidth < 958)
            overrideFold = null;
        var x = CompactNavigation;
        if (compactNav == x)
            return;
        compactNav = x;
        layout.ColumnDefinitions[0].Width = new GridLength(compactNav ? 72 : 180);
        Sidebar();
        Header();
        UpdateStatus();
    }
    void SwitchNav()
    {
        if (mini)
            return;
        if (compactNav && ViewWidth < 960)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var here = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
            double w = here.Width / dpi.DpiScaleX, l = here.Left / dpi.DpiScaleX;
            double preferredScale = prefs.UiPercent / 100d;
            if (WindowState != WindowState.Normal || w < 965 * preferredScale)
            {
                Notify(T("展开导航需要更宽的窗口", "Widen the window to expand the sidebar"));
                return;
            }
            Width = Math.Min(1040 * preferredScale, w);
            Left = Math.Clamp(Left, l, Math.Max(l, l + w - Width));
        }
        prefs.CompactNav = !compactNav;
        overrideFold = compactNav ? false : null;
        Save();
        UpdateLayout();
        ApplyWindowScale();
        FitNavigation();
    }
    void Build()
    {
        if (mini)
        {
            ApplyMaterial();
            Mini();
            return;
        }
        Root.Children.Clear();
        Frame.Background = B(Bg);
        Frame.BorderBrush = B(Dark ? "#303D52" : "#D8DFEA");
        Foreground = B(Ink);
        Background = B(Bg);
        nav = new Border { Background = B(Card), BorderBrush = B(Line), BorderThickness = Sp(0, 0, 1, 0) };
        header = new Border { Background = B(Card), BorderBrush = B(Line), BorderThickness = Sp(0, 0, 0, 1) };
        body = new Border { Padding = Sp(21, 0, 21, 0) };
        scroller = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false };
        container = new Border();
        var host = Rows("62 a * a 37", header, container, scroller, ActionFeedback(), BarStatus());
        compactNav = CompactNavigation;
        layout = Col(compactNav ? "72 *" : "180 *", nav, host);
        Root.Children.Add(layout);
        ApplyWindowScale();
        ApplyMaterial();
        FitNavigation();
        Header();
        Sidebar();
        Render(true);
    }
    TextBlock? headerAccount;
    void Header()
    {
        var fold = Tool(compactNav ? "expand" : "collapse", compactNav ? T("展开导航   Ctrl+B", "Expand sidebar   Ctrl+B") : T("收起导航   Ctrl+B", "Collapse sidebar   Ctrl+B"), SwitchNav);
        var middle = Row(fold, Pad(new Border { Height = 18, Width = 1, Background = B(Line) }, 10, 0, 15),
            Txt(Pages[page], 19, Ink, true));
        headerAccount = null;
        if (page < 3)
        {
            headerAccount = Txt(HeaderAccountName, 12.5, Purple, true);
            headerAccount.MaxWidth = English && FontScale > 1.1 ? 110 : 140;
            headerAccount.ToolTip = headerAccount.Text;
            var accountsLink = ButtonEl(Row(Icon("people", Purple, 15), Pad(headerAccount, 6), Pad(Icon("next", Purple, 12), 5)), ShowAccounts, T("查看账号用量", "View accounts"), Tint, 9, 5);
            middle.Children.Add(Pad(accountsLink, 13));
        }
        netStatus = Txt("", 12, Sub, true);
        syncDot = Dot(Teal, 7);
        syncBadge = ButtonEl(Row(syncDot, Pad(netStatus, 7)), IsSample || HistoryOnly ? OpenSetup : Diagnostics,
            HistoryOnly ? T("打开连接设置", "Connection settings") :
            IsSample ? T("当前使用模拟数据，点击启动本机模式", "Using sample data. Click to launch local mode.") : T("查看同步详情", "Sync details"), Light, 10, 5);
        refreshButton = Tool("refresh", RefreshText, Manual);
        ToolTipService.SetShowOnDisabled(refreshButton, true);
        var tools = Row(syncBadge, Pad(refreshButton, 7), Pad(Tool(Dark ? "sun" : "moon", Dark ? T("切换浅色", "Light mode") : T("切换深色", "Dark mode"), StyleToggle), 4),
            Pad(Tool("pin", Topmost ? T("取消置顶", "Unpin") : T("窗口置顶", "Always on top"), Pin, null, Topmost), 4),
            Pad(new Border { Width = 1, Height = 16, Background = B(Line) }, 13, 0, 11),
            Tool("minus", T("收起到系统托盘", "Minimize to tray"), Hide), Pad(Tool(WindowState == WindowState.Maximized ? "restore" : "max", WindowState == WindowState.Maximized ? T("还原窗口", "Restore") : T("最大化", "Maximize"), Maximize), 5),
            Pad(Tool("close", prefs.CloseToTray ? T("收起到托盘", "Hide in tray") : T("退出助手", "Exit"), Close), 5));
        header.Child = Pad(Draggable(Col("* a", FitMetric(middle), tools)), 15, 0, 12, 0);
        UpdateStatus();
    }
    void Sidebar()
    {
        var panel = Stack();
        string[] icons = { "home", "chat", "wallet", "clock", "settings", "cal", "people", "pulse", "report", "time" };
        foreach (int i in new[] { 0, 6, 7, 5, 1, 2, 8, 3, 9, 4 })
        {
            int p = i;
            bool selected = page == i;
            string fg = selected ? Purple : Dark ? "#BDCAE0" : "#495972";
            if (i is 5 or 4)
                panel.Children.Add(Pad(Divider(), 7, 6, 7, 8));
            var mark = Icon(icons[i], fg, 19);
            FrameworkElement item = compactNav ? mark : Row(mark, Pad(Txt(Pages[i], 14, fg, selected), 11));
            if (selected && !compactNav)
            {
                var accent = new Border { Background = B(Purple), Width = 3, Height = 18, CornerRadius = new CornerRadius(1.5) };
                item = Row(accent, Pad(item, 8));
            }
            var c = ButtonEl(item, () => SelectPage(p), Pages[i], selected ? Tint : Clear, compactNav ? 0 : selected ? 4 : 15, 0);
            if (!compactNav)
                c.ToolTip = null;
            c.Height = 41;
            c.HorizontalContentAlignment = compactNav ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            System.Windows.Automation.AutomationProperties.SetItemStatus(c, selected ? T("当前页面", "Current page") : "");
            panel.Children.Add(Pad(c, 0, 0, 0, 7));
        }
        var logo = Mid(Mark());
        var title = Draggable(Col("*", compactNav ? logo : Pad(Row(logo, Pad(Txt("Codex", 20, Ink, true), 10), Pad(Txt(T("用量", "Usage"), 13, Sub, true), 5)), 4)));
        logo.HorizontalAlignment = HorizontalAlignment.Center;
        bool active = CurrentMeasurement?.Running == true;
        meterLabel = Txt(MeasurementText, 12.5, active ? Teal : Purple, true);
        var sym = Icon(active ? "time" : "play", active ? Teal : Purple, 18);
        measureButton = ButtonEl(compactNav ? sym : Row(sym, Pad(meterLabel, 6)), () => OpenMeasurement(), MeasurementText + T(" · 统计同一周期所有本机请求", " · Includes every local request in this cycle"), active ? Aqua : Tint, compactNav ? 0 : 7, 10);
        if (HistoryOnly)
        {
            measureButton = ButtonEl(compactNav ? Icon("settings", Purple, 18) :
                Row(Icon("settings", Purple, 17), Pad(Txt(T("连接设置", "Connection"), 12.5, Purple, true), 7)),
                OpenSetup, T("连接 Codex 后可使用账号额度和计量", "Connect Codex to view quotas and use timers"), Tint, 6, 10);
        }
        var miniSym = Icon("mini", Sub, 17);
        var m = ButtonEl(compactNav ? miniSym : Row(miniSym, Pad(Txt(T("迷你悬浮窗", "Floating window"), 13, Ink), 9)), ToggleMini, T("迷你悬浮窗   Ctrl+M", "Floating window   Ctrl+M"), Card, compactNav ? 0 : 8, 9);
        m.BorderThickness = new Thickness(1);
        m.BorderBrush = B(Line);
        plan = Txt(Active()?.Title ?? "Codex", 13, Ink, true);
        var badge = Box(Icon("pulse", Teal, 19), Aqua, 11, 8);
        var a = ButtonEl(compactNav ? badge : Row(badge, Pad(Stack(plan, Txt(T("用量助手  3.4.0", "Monitor  3.4.0"), 11.5, Sub)), 9)), Diagnostics, T("套餐与同步状态", "Plan and sync status"), Clear, 4, 3);
        a.HorizontalContentAlignment = compactNav ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        var navigator = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Focusable = false };
        navigator.SizeChanged += (_, _) =>
        {
            double step = Math.Clamp(Math.Floor((navigator.ActualHeight - 30) / Pages.Length), 29, 49);
            foreach (UIElement el in panel.Children)
            {
                if (el is Button item)
                {
                    var gap = step < 38 ? 3 : step < 45 ? 5 : 8;
                    item.Height = step - gap;
                    item.Margin = Sp(0, 0, 0, gap);
                }
                else if (el is Border rule)
                    rule.Margin = Sp(7, 5, 7, 8);
            }
        };
        var side = Rows("68 * a a a", title, navigator, Pad(measureButton, 0, 0, 0, 9), Pad(m, 0, 0, 0, 14),
                      Stack(Pad(Divider(), 0, 0, 0, 12), Pad(a, 0, 0, 0, 14)));
        nav.Child = Pad(side, 12, 0, 12);
        if (panel.Children.OfType<Button>().FirstOrDefault(x => System.Windows.Automation.AutomationProperties.GetItemStatus(x) == T("当前页面", "Current page")) is { } activeButton)
            activeButton.Loaded += (_, _) => activeButton.BringIntoView();
    }
    Grid BarStatus()
    {
        footer = Txt("", 11.5, Sub);
        statusMsg = Txt("", 11.5, Sub);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(statusMsg, System.Windows.Automation.AutomationLiveSetting.Polite);
        var open = ButtonEl(Col("* a", statusMsg, Pad(Icon("info", Sub, 14), 6)), Diagnostics, T("查看同步和计价状态", "Sync and pricing status"), Clear, 4, 4);
        open.HorizontalAlignment = HorizontalAlignment.Right;
        return Pad(Col("1.1* 14 *", Col("a *", Icon("time", Sub, 13), Pad(footer, 6)), new Grid(), open), 23, 0, 18);
    }
    void Diagnostics()
    {
        var pop = SessionPopup(T("同步详情", "Sync details"));
        pop.Content = SyncDetails(() => pop.DialogResult = true, () => { pop.DialogResult = true; Manual(); });
        pop.ShowDialog();
    }
    FrameworkElement SyncDetails(Action close, Action reload)
    {
        var q = Active();
        var badge = ConnectionBadge(q);
        var head = Col("* a", Row(Mid(Mark()), Pad(Stack(Txt(T("数据同步", "Data sync"), 17, Ink, true),
            Txt(T("Codex 用量助手  3.4.0", "Codex Usage Monitor  3.4.0"), 12, Sub)), 10)), Chip(badge.Text, badge.Color, badge.Fill));
        var panel = Stack(head);
        FrameworkElement Stat(string label, string value, string? color = null)
        {
            var num = Txt(value, 12.5, color ?? Ink, true);
            num.TextWrapping = TextWrapping.Wrap;
            num.TextAlignment = TextAlignment.Right;
            return Pad(Col("125 *", Txt(label, 12.5, Sub), End(num)), 0, 5);
        }
        var status = Stack(Stat(T("账号额度", "Quota"), HistoryOnly ? T("仅本机历史", "Local history only") :
            CheckingIdentity ? T("身份待确认", "Account unverified") : q?.Title ?? T("等待同步", "Waiting for sync")),
            Stat(T("上次额度同步", "Last quota sync"), live == null || CheckingIdentity ? "—" : DateLabel(live.Stamp)));
        if (!HistoryOnly && !CheckingIdentity)
            foreach (var window in ActiveLimits().OrderBy(x => x.Minutes))
                status.Children.Add(Stat(MonitorRules.WindowLabel(window),
                    T($"剩余 {window.Left:0.#}% · {DateLabel(window.Reset)} 重置", $"{window.Left:0.#}% left · Resets {DateLabel(window.Reset)}"),
                    window.Left <= prefs.LowLimit ? Warm : Teal));
        panel.Children.Add(Pad(PanelCard(status, 14), 0, 14));
        var logs = Stack(Stat(T("本机检查", "Local scan"), DateLabel(lastCheck)),
            Stat(T("最近计入", "Latest request"), currentSum.Latest > 0 ? DateLabel(currentSum.Latest) : T("本轮暂无记录", "No records this cycle")),
            Stat(T("待确认记录", "Pending records"), pendingText, unknown > 0 ? Warm : Teal), Stat(T("日志读取状态", "Local logs"), fetchFailed ? T("读取失败，正在重试", "Read failed · Retrying") :
                errors > 0 ? T($"{N(errors)} 处异常", $"{N(errors)} errors") : T("正常", "OK"), HasReadIssue ? Warm : Teal));
        if (book != null && book.PricingWarnings > 0)
            logs.Children.Add(Stat(T("计价字段异常", "Pricing warnings"), N(book.PricingWarnings), Warm));
        if (book != null && book.CounterConflicts > 0)
            logs.Children.Add(Stat(T("用量冲突", "Conflicting totals"), T($"{N(book.CounterConflicts)} 笔未计入", $"{N(book.CounterConflicts)} excluded"), Warm));
        panel.Children.Add(Pad(PanelCard(logs, 14), 0, 10));
        var rates = Stack(Stat(T("价格表", "Rate card"), (tariff.UsingEmbedded ? T("内置", "Built-in") : T("本地", "Local")) + "  ·  " + tariff.Date + "  ·  " + tariff.Models.Count + T(" 种模型", " models")),
           Stat(T("参考汇率", "Exchange rate"), "USD / CNY    " + tariff.UsdCny.ToString("0.####", US)),
           Stat(T("暂未定价", "Unpriced"), N(stats.Unpriced) + T(" 笔", " requests"), stats.Unpriced > 0 ? Warm : Ink));
        panel.Children.Add(Pad(PanelCard(rates, 14), 0, 10));
        var message = (HistoryOnly ? T("仅扫描本机记录。可在连接设置中启用账号额度查询。\n", "Local logs only. Enable quota lookup in Connection settings.\n") :
                    CheckingIdentity ? T("请在 Codex 中确认登录账号后重新同步。\n", "Verify sign-in in Codex and retry.\n") : q == null ? T("请检查 Codex 登录状态，或查看本机周期历史。\n", "Check your Codex sign-in or browse local cycles.\n") : "") +
                    (rateNotice == "" ? "" : rateNotice + "\n") +
                    T("待确认的请求缺少明确的周期标记，可能来自其他账号或仍在写入。额度包含其他设备和 ChatGPT 的共享用量，Token 和费用只统计本机日志。", "Pending requests lack a cycle marker or are still being written. Quota may include other devices and ChatGPT. Token counts and costs use local logs.");
        var note = Txt(message, 12, Sub);
        note.TextWrapping = TextWrapping.Wrap;
        note.LineHeight = 19;
        panel.Children.Add(Pad(note, 2, 12, 2, 12));
        panel.Children.Add(Col("* a a", new Grid(), ActionButton(T("关闭", "Close"), close), Pad(ActionButton(HistoryOnly ? T("重新扫描", "Rescan logs") : T("立即刷新", "Refresh now"), reload, "refresh", true), 8)));
        panel.Width = 414;
        return Pad(panel, 20, 16, 20, 17);
    }
    int backPage = -1, priorPeriod;
    Limit? priorWindow;
    double groupOriginY, overviewOriginY, historyY, dayY, dayTableY;
    bool fromOverviewDetail;
    void RestoreScroll(double offset)
    {
        // Queue the change behind the content change; WPF clamps to the new extent.
        scroller.ScrollToVerticalOffset(Math.Max(0, offset));
    }
    void BackFromGroup()
    {
        int target = backPage;
        if (target is 0 or 2 or 5)
        {
            // Use the same scope restoration and search reset as sidebar navigation.
            Go(target);
            RestoreScroll(groupOriginY);
        }
        else
        {
            ResetSearch();
            Render(true);
        }
    }
    bool ReturnFromOverviewDetail()
    {
        if (!fromOverviewDetail)
            return false;
        fromOverviewDetail = false;
        Go(0);
        RestoreScroll(overviewOriginY);
        return true;
    }
    void SelectPage(int index)
    {
        if (page == index)
            return;
        if (index == 6)
        {
            ShowAccounts();
            return;
        }
        if (index == 3 && picked != null && backPage != 5)
        {
            ReturnHistory();
            return;
        }
        Go(index);
    }
    void Go(int index)
    {
        if (index >= 3)
            returnAccounts = false;
        if (page != index)
        {
            if (page == 1 && backPage == 5)
            {
                picked = priorWindow;
                period = priorPeriod;
            }
            if (page == 3)
                historyY = scroller.VerticalOffset;
            if (page == 5)
                dayY = scroller.VerticalOffset;
            ResetSearch();
        }
        if (index == 5)
            dailyDirty = true;
        page = index;
        Header();
        Sidebar();
        Render(true);
        if (index == 3)
            RestoreScroll(historyY);
        if (index == 5)
            RestoreScroll(dayY);
    }
    void SetWindow(Limit? value)
    {
        picked = value;
        period = 0;
        ResetSearch();
        Go(0);
    }
    void ReturnHistory()
    {
        picked = null;
        period = 0;
        ResetSearch();
        Go(3);
    }
    void ResetSearch()
    {
        query = "";
        filter = 0;
        detailPage = requestPage = 0;
        inspect = null;
        zoomStart = zoomEnd = null;
        focusGroup = null;
        focusName = null;
        backPage = -1;
        priorWindow = null;
        priorPeriod = 0;
        fromOverviewDetail = false;
    }
    void SelectPeriod(int idx)
    {
        if (period == idx)
            return;
        if (page == 1 && zoomStart != null)
        {
            zoomStart = zoomEnd = null;
            priorWindow = null;
            backPage = -1;
        }
        period = idx;
        detailPage = requestPage = 0;
        Render(true);
    }
    Border? periodBar;
    TextBlock? periodDate;
    Border? periodStrip;
    bool barDark;
    void RegularToolbar()
    {
        if (container.Child == periodBar && periodBar != null && periodStrip != null && barDark == Dark && periodDate != null)
        {
            SetOption(periodStrip, period);
            periodDate.Text = SpanLabel;
            periodDate.ToolTip = SpanHint;
            return;
        }
        barDark = Dark;
        periodDate = Tip(Txt(SpanLabel, 12.5, Sub), SpanHint);
        periodStrip = Switcher(Periods, period, SelectPeriod);
        var bar = Col("a * a", periodStrip,
            Pad(Col("a *", Pad(Icon("cal", Dim, 15), 0, 0, 7), periodDate), 15, 0, 6),
            Row(ShareTools(), ActionButton(T("导出明细", "Export"), Export, "save", true)));
        periodBar = new Border { Child = bar, Padding = Sp(22, 13, 22, 13) };
        container.Child = periodBar;
    }
    string SpanHint => SpanLabel + (AccountCalendar ? T("\n按本地自然日，合并当前账号已归属的周期。", "\nIncludes cycles assigned to the current account, in local time.") : T("\n按当前选择的额度周期统计。", "\nBased on the selected cycle."));
    FrameworkElement ShareTools() => Row(
        Pad(Tool("photo", T("保存匿名用量图", "Save anonymous image"), SaveCard), 0, 0, 3), Pad(Tool("copy", T("复制本页摘要", "Copy summary"), CopyStats), 0, 0, 9));
    void Toolbar()
    {
        measureDuration = null;
        if (page == 7)
        {
            MonitorToolbar();
            return;
        }
        if (page == 8)
        {
            ReportsToolbar();
            return;
        }
        if (page == 9)
        {
            JobsToolbar();
            return;
        }
        if (page == 6)
        {
            AccountTools();
            return;
        }
        if (page == 5)
        {
            DailyTools();
            return;
        }
        if (page < 3 && picked == null && (CheckingIdentity || AwaitingPrimary || disconnected))
        {
            container.Child = null;
            return;
        }
        if (page < 3 && ViewConflict)
        {
            var action = picked != null ? (returnAccounts ? ActionButton(T("账号用量", "Accounts"), ShowAccounts, "back") : ActionButton(T("周期列表", "History"), ReturnHistory, "back")) : ActionButton(T("重新同步", "Retry"), Manual, "refresh");
            container.Child = Pad(Col("a *", action, Pad(Txt(T("等待确认归属，已暂停导出和分享", "Sharing and export paused until ownership is verified"), 12.5, Warm), 14)), 22, 13, 22, 13);
            return;
        }
        if (page < 3 && MeasuringHere)
        {
            MeasureToolbar();
            return;
        }
        if (page == 3)
        {
            HistoryTools();
            return;
        }
        if (page == 4)
        {
            SettingsToolbar();
            return;
        }
        if (picked == null)
        {
            RegularToolbar();
            return;
        }
        var back = returnAccounts ? ActionButton(T("账号用量", "Accounts"), ShowAccounts, "back") : ActionButton(T("周期列表", "History"), ReturnHistory, "back");
        var actions = Row(back);
        if (!HistoryOnly && Active() != null)
            actions.Children.Add(Pad(ActionButton(T("当前周期", "Current cycle"), () => { returnAccounts = false; SetWindow(null); }), 7));
        var caption = picked.Title + "   ·   " + SpanLabel;
        container.Child = Pad(Col("a * a", actions, Pad(Tip(Txt(caption, 12.5, Sub), caption), 12, 0, 6),
            Row(ShareTools(), ActionButton(T("导出明细", "Export"), Export, "save", true))), 22, 13, 22, 13);
    }
    void Render(bool force = false)
    {
        if (closing)
            return;
        if (!IsVisible && preview == null && !force)
        {
            tableDirty = true;
            return;
        }
        if (!force && ready && lastPaint != 0 && (mini || viewing?.Same(picked ?? Active()) == true) &&
           (Mouse.Captured != null || Mouse.LeftButton == MouseButtonState.Pressed))
        {
            tableDirty = true;
            return;
        }
        tableDirty = false;
        if (mini)
        {
            Mini();
            lastPaint = Now;
            return;
        }
        if (ready)
            Compute();
        if (!force && page == 4)
        {
            UpdateStatus();
            return;
        }
        var restorePageDraft = PreservePageDraft(force);
        var focused = Keyboard.FocusedElement as RadioButton;
        clock = null;
        Toolbar();
        UpdateStatus();
        if (!force && !ViewConflict && (picked != null || accountId > 0 && !AwaitingPrimary) && ready && page == 1 && viewing != null && inspect == null && sessionRefresh != null && sessionSearch?.IsLoaded == true)
        {
            sessionRefresh();
            UpdateStatus();
            FollowSegment(focused);
            restorePageDraft();
            return;
        }
        if (!force && !ViewConflict && (picked != null || accountId > 0 && !AwaitingPrimary) && ready && page == 0 && overviewRefresh != null && viewing != null && body.Child?.IsVisible == true)
        {
            overviewRefresh();
            FollowSegment(focused);
            return;
        }
        overviewRefresh = null;
        overviewResize = null;
        metricBar = null;
        sessionRefresh = null;
        sessionSearch = null;
        pageField = null;
        double y = force ? 0 : scroller.VerticalOffset;
        if (page < 3 && picked == null && CheckingIdentity)
        {
            exportList = new();
            body.Child = IdentityPanel();
        }
        else if (page < 3 && picked == null && AwaitingPrimary)
        {
            exportList = new();
            string state = live is { } balance ? OtherQuotaLabel(balance) + " · " + ResetLabel(balance) :
                T("额度周期已结束", "The last window has ended");
            var guide = PanelCard(Stack(Txt(PendingForecast.Title, 17, Ink, true), Pad(AccountNote(state), 0, 8),
                Pad(AccountNote(T("等待新周期额度确认后再显示本轮用量，历史记录仍可查看。",
                    "This cycle will appear after its balance is verified. History remains available.")), 0, 7, 0, 15),
                Row(ActionButton(T("重新同步", "Sync again"), Manual, "refresh", true),
                    Pad(ActionButton(T("周期历史", "History"), ReturnHistory, "clock"), 10))), 22);
            guide.VerticalAlignment = VerticalAlignment.Top;
            body.Child = Pad(guide, 0, 16);
        }
        else if ((!ready && page != 4) || (page is 0 or 1 or 2 && disconnected && waitingLive))
        {
            var title = HistoryOnly ? T("正在读取本机历史", "Reading local history") : Active() == null ? (IsSample ? T("正在加载演示数据", "Loading sample data") : !prefs.LocalAccess ? T("等待选择数据来源", "Choose a data source") : T("正在连接 Codex", "Connecting to Codex")) : T($"{Active()!.Title}  ·  剩余 {Active()!.Left:0.#}%", $"{Active()!.Title}  ·  {Active()!.Left:0.#}% left");
            body.Child = PanelCard(Stack(Txt(title, 20, Ink, true), Pad(Txt(fetchFailed ? T("暂时无法读取日志，正在重试…", "Unable to read logs. Retrying…") : ready ? T("正在确认当前额度周期…", "Checking the current quota cycle…") : T("正在建立本机用量索引…", "Indexing local usage…"), 13, Sub), 0, 14), Pad(new ProgressBar { IsIndeterminate = true, Height = 4, Foreground = B(Purple), Background = B(Light) }, 0, 18)), 29);
        }
        else if (page is 0 or 1 or 2 && disconnected)
        {
            exportList = new();
            body.Child = Pad(EmptyGuide(false), 0, 16);
        }
        else if (page < 3 && ViewConflict && viewing is { } colliding)
        {
            exportList = new();
            body.Child = PanelCard(Stack(Txt(picked == null ? T($"当前账号剩余 {colliding.Left:0.#}%", $"{colliding.Left:0.#}% left on this account") : T("无法区分这个周期的账号", "Ambiguous cycle ownership"), 18, Ink, true),
                Pad(AccountNote(T("多个账号的额度周期重合，无法区分本机用量。已暂停该周期的分账号统计和导出。", "Multiple accounts share a cycle. Per-account usage and export are paused for this cycle.")), 0, 11),
                Pad(Row(ActionButton(T("查看账号用量", "View accounts"), ShowAccounts, "people", true)), 0, 16)), 26);
        }
        else
        {
            body.Child = page switch
            {
                0 => Overview(),
                1 => Sessions(),
                2 => Expenses(),
                3 => History(),
                5 => Daily(),
                6 => AccountsView(),
                7 => MonitoringView(),
                8 => ReportsView(),
                9 => JobsView(),
                _ => Settings()
            };
        }
        scroller.ScrollToVerticalOffset(y);
        UpdateStatus();
        FollowSegment(focused);
        restorePageDraft();
    }
    void Zoom(long a, long b, Limit? dayCycle = null)
    {
        int source = page;
        groupOriginY = scroller.VerticalOffset;
        ResetSearch();
        if (source == 5)
        {
            // Save the original scope after clearing the previous drilldown.
            priorWindow = picked;
            priorPeriod = period;
            if (dayCycle != null)
                picked = SameView(dayCycle, Active()) ? null : dayCycle;
            period = 0;
        }
        backPage = source;
        page = 1;
        zoomStart = a;
        zoomEnd = b;
        Header();
        Sidebar();
        Render(true);
    }
    void ChangeMetric(int k)
    {
        if (metric == k)
            return;
        metric = k;
        if (page == 0 && overviewRefresh != null && metricBar != null)
        {
            SetOption(metricBar, new[] { 0, 2, 3, 1 }[metric]);
            overviewRefresh();
        }
        else
            Render(true);
    }
    void OpenSession(string id)
    {
        if (page != 1)
        {
            overviewOriginY = scroller.VerticalOffset;
            ResetSearch();
            fromOverviewDetail = page == 0;
            page = 1;
            Sidebar();
            Header();
        }
        EnterSession(id);
    }
}
