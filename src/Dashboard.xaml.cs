using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Forms = System.Windows.Forms;
using Path = System.IO.Path;
namespace UsageDesk;

public partial class Dashboard : Window
{
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static long Unix(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();
    static string Clock(long t) => t <= 0 ? "—" : t.Local().ToString("HH:mm:ss");
    static string DateLabel(long t) => t <= 0 ? "—" : t.Local().ToString(T("MM/dd HH:mm", "MMM d HH:mm"), US);
    static string When(long t) => t <= 0 ? "—" : t.Local().ToString(T("MM 月 dd 日  HH:mm", "MMM d  HH:mm"), US);
    static string Duration(long seconds)
    {
        var d = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return (d.Days > 0 ? d.Days + T(" 天 ", "d ") : "") + d.ToString(@"hh\:mm\:ss");
    }
    static string[] Pages => English ?
        new[] { "Overview", "Sessions", "Costs", "History", "Settings", "Daily usage", "Accounts", "Quota tracker", "Reports", "Timers" } :
        new[] { "用量概览", "会话明细", "费用分析", "周期历史", "偏好设置", "每日用量", "账号用量", "额度监测", "统计报告", "计量历史" };
    static string[] Periods => English ? new[] { "Cycle", "Today", "Yesterday", "Past hour" } : new[] { "本轮", "今天", "昨天", "近 1 小时" };
    Journal book = null!;
    readonly IUsageSource source;
    internal bool IsSample => source is ExampleUsageSource;
    internal bool PreviewFailed
    {
        get; private set;
    }
    Tariff tariff;
    Preferences prefs;
    readonly string? preview;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly CancellationTokenSource shutdown = new();
    EventWaitHandle? wake; RegisteredWaitHandle? waiter;
    Forms.NotifyIcon? tray;
    bool closing, getting, reading, offline, started, ready, mini, fetchFailed, ratesBad, tableDirty;
    long nextPoll, nextScan, lastCheck, lastPaint, renderTime, lastRequestFetch;
    int page, period, metric, errors, unknown, group, historyPage;
    Limit? live, latest, viewing, picked;
    List<Entry> usage = new(), range = new(), exportList = new();
    List<Limit> windows = new();
    Dictionary<string, string> titles = new();
    Totals whole = new(), stats = new();
    long from, to;
    long? zoomStart, zoomEnd;
    Dictionary<string, Totals> historyStats = new();
    TextBlock? clock, footer, netStatus, plan, statusMsg;
    Border container = new(), body = new(), header = new(), nav = new();
    ScrollViewer scroller = new();
    double normalX, normalY, normalW, normalH;
    bool maximized;
    double expandedScroll;
    string? notice; long noticeUntil;
    public Dashboard(string? path, bool demo = false, bool englishDemo = false)
    {
        InitializeComponent();
        preview = path;
        source = demo || path != null ? new ExampleUsageSource(Now) : new LocalUsageSource();
        tariff = IsSample ? Tariff.Embedded() : Tariff.Load();
        Title = IsSample ? T("Codex Usage Monitor · 演示", "Codex Usage Monitor · Demo") : "Codex Usage Monitor";
        // No persistent history may be opened or updated before profile consent.
        archive = MeterArchive.Open(null);
        accounts = AccountLedger.Load(null);
        if (IsSample)
            accounts.Salt = "offline-sample-31";
        ratesBad = tariff.Warning != null;
        prefs = IsSample ? new() : Preferences.Read();
        if (englishDemo && IsSample)
            prefs.Language = "en-US";
        systemDark = preview == null && ReadTheme();
        LoadAppearance();
        appliedEnglish = English;
        ConfigureSetup();
        tariff = tariff with
        {
            UsdCny = InitialRate(tariff)
        };
        if (path != null)
        {
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -12000;
            Top = -12000;
        }
        else
        {
            wake = new EventWaitHandle(false, EventResetMode.AutoReset, Program.WakeName(demo));
            waiter = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, -1, false);
            WindowStartupLocation = WindowStartupLocation.Manual;
            MoveInsideWorkArea(prefs.X, prefs.Y, prefs.Width, prefs.Height, false);
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemThemeChanged;
            Topmost = prefs.Pinned;
        }
        EnableAdaptiveLayout();
        Loaded += async (_, _) =>
        {
            if (started)
                return;
            started = true;
            if (preview == null)
                MoveInsideWorkArea(prefs.X, prefs.Y, prefs.Width, prefs.Height, false);
            if (preview == null && Environment.GetCommandLineArgs().Contains("--daily"))
                page = 5;
            if (preview == null && Environment.GetCommandLineArgs().Contains("--accounts"))
                page = 6;
            Build();
            if (!RecoverSettings() || !ShowWelcomeIfNeeded() || !InitializeProfile())
            {
                closing = true;
                Close();
                return;
            }
            try
            {
                book = source.OpenJournal();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, T("无法创建本地索引，请检查目录权限。", "Could not open the local index. Check folder permissions."), Title);
                closing = true;
                Close();
                return;
            }
            loginVersion = HistoryOnly ? 0 : source.LoginVersion();
            if (preview == null)
                SetupTray();
            if (preview != null)
            {
                try
                {
                    await Task.WhenAll(Scan(), Poll());
                    await RunPreview(preview);
                }
                catch (Exception ex)
                {
                    PreviewFailed = true;
                    try
                    {
                        File.WriteAllText(preview + ".error.txt", ex.ToString());
                    }
                    catch (IOException) { }
                }
                closing = true;
                Close();
                return;
            }
            if (HistoryOnly)
            {
                syncComplete = true;
                if (page == 0)
                    page = 3;
                Header();
                Sidebar();
                Render(true);
            }
            if (prefs.StartMini && !HistoryOnly)
                ToggleMini();
            timer.Tick += (_, _) => Tick();
            timer.Start();
            Tick();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Maximized)
            {
                Frame.Margin = new Thickness(7);
            }
            else
                Frame.Margin = new Thickness(0);
            if (started && !mini && !resizingMode)
            {
                Header();
                QueueLayout();
            }
        };
        Closing += (_, e) =>
        {
            if (preview == null && !closing && prefs.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            if (!IsSample && prefs.LocalAccess && profileReady && !prefs.SaveBlocked)
            {
                SaveBounds();
                prefs.Save();
            }
        };
        Closed += (_, _) =>
        {
            DisposeMaterial();
            CancelFxRequest();
            if (preview == null)
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
            FloatClose();
            if (ready && !IsSample)
                SyncMonths(true);
            closing = true;
            shutdown.Cancel();
            timer.Stop();
            book?.Dispose();
            if (preview == null)
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            waiter?.Unregister(null);
            wake?.Dispose();
            if (tray != null)
            {
                tray.Visible = false;
                tray.ContextMenuStrip?.Dispose();
                tray.Dispose();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5)
            {
                Manual();
                e.Handled = true;
            }
            if (e.Key == Key.Escape)
            {
                if (e.OriginalSource == pageField || pageField?.IsKeyboardFocusWithin == true)
                    return;
                if (CancelPreferenceInput())
                {
                    e.Handled = true;
                    return;
                }
                if (Keyboard.FocusedElement is UsageChart chart && chart.HasDetail)
                    return;
                if (mini)
                    ToggleMini();
                else if (page == 8 && BackReport())
                {
                }
                else if (page == 6 && pendingOnly)
                    ExitPendingList();
                else if (page == 6 && accountFocus != null)
                    FocusAccount(null);
                else if (page == 1 && inspect != null)
                    ReturnToList();
                else if (page == 1 && !string.IsNullOrEmpty(query))
                {
                    query = "";
                    detailPage = 0;
                    Render(true);
                }
                else if (page == 1 && (zoomStart != null || focusGroup != null))
                    BackFromGroup();
                else if (page == 5 && daySelected.HasValue)
                    CloseDay();
                else if (page is 0 or 1 or 2 && returnAccounts)
                    ShowAccounts();
                else if (page is 0 or 1 or 2 && picked != null)
                    ReturnHistory();
                else if (page != 0)
                    Go(0);
                e.Handled = true;
            }
            if (!mini && Keyboard.FocusedElement is not TextBox &&
                (Keyboard.Modifiers == ModifierKeys.Control || Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) &&
                e.Key is Key.Add or Key.Subtract or Key.OemPlus or Key.OemMinus or Key.D0 or Key.NumPad0)
            {
                var target = e.Key is Key.D0 or Key.NumPad0 ? 100 : prefs.UiPercent + (e.Key is Key.OemPlus or Key.Add ? 5 : -5);
                ChangeScale(target);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (e.Key == Key.B && !mini)
                {
                    SwitchNav();
                    e.Handled = true;
                }
                if (e.Key == Key.M)
                {
                    ToggleMini();
                    e.Handled = true;
                }
                if (e.Key == Key.F && !mini && ready)
                {
                    if (page != 1)
                        Go(1);
                    if (inspect != null)
                    {
                        fromOverviewDetail = false;
                        ReturnToList();
                    }
                    sessionSearch?.Focus();
                    sessionSearch?.SelectAll();
                    e.Handled = true;
                }
                if (e.Key == Key.E && !mini && page == 8)
                {
                    ExportReport();
                    e.Handled = true;
                }
                if (e.Key == Key.E && !mini && (page < 3 || page == 5 || page == 6 && accountFocus.HasValue))
                {
                    Export();
                    e.Handled = true;
                }
            }
        };
    }
    void LocalizeTray()
    {
        if (tray == null)
            return;
        var old = tray.ContextMenuStrip;
        tray.ContextMenuStrip = TrayMenu();
        tray.Text = T("Codex 用量助手", "Codex Usage Monitor");
        old?.Dispose();
        RefreshTray();
    }
    Forms.ContextMenuStrip TrayMenu()
    {
        var m = new Forms.ContextMenuStrip();
        m.Opening += (_, e) => { if (BringDialogForward()) e.Cancel = true; };
        m.Items.Add(T("打开用量助手", "Open monitor"), null, (_, _) => ShowWindow());
        m.Items.Add(T("账号用量", "Accounts"), null, (_, _) => { ShowWindow(); ShowAccounts(); });
        m.Items.Add(T("切换迷你窗口", "Toggle floating window"), null, (_, _) => { ShowWindow(); ToggleMini(); });
        m.Items.Add(T("窗口置顶 / 取消", "Toggle always on top"), null, (_, _) => Pin());
        FloatTray(m);
        m.Items.Add(T("刷新额度", "Refresh quota"), null, (_, _) => Manual());
        m.Items.Add(T("退出", "Exit"), null, (_, _) => { closing = true; Close(); });
        return m;
    }
    void SetupTray()
    {
        var m = TrayMenu();
        tray = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!), ContextMenuStrip = m, Visible = true, Text = T("Codex 用量助手", "Codex Usage Monitor") };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
    }
    void ShowWindow()
    {
        if (BringDialogForward())
            return;
        Show();
        FloatWake();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (DateTime.Today != shownDate)
        {
            daySelected = null;
            dailyDirty = true;
        }
        Render();
    }
    Rect NormalBounds()
    {
        if (WindowState != WindowState.Normal && WindowLayout.Valid(RestoreBounds))
            return RestoreBounds;
        return new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
    }
    void SaveBounds()
    {
        if (mini)
        {
            if (WindowState == WindowState.Normal)
                SaveFloatBounds();
            return;
        }
        var bounds = NormalBounds();
        if (!WindowLayout.Valid(bounds))
            return;
        prefs.X = bounds.X;
        prefs.Y = bounds.Y;
        prefs.Width = bounds.Width;
        prefs.Height = bounds.Height;
    }
    void ToggleMini()
    {
        if (resizingMode || closing)
            return;
        if (mini)
            FloatWake();
        if (preview == null)
            SaveBounds();
        resizingMode = true;
        try
        {
            if (!mini)
            {
                expandedScroll = scroller.VerticalOffset;
                maximized = WindowState == WindowState.Maximized;
                var prior = NormalBounds();
                normalX = prior.Left;
                normalY = prior.Top;
                normalW = prior.Width;
                normalH = prior.Height;
                WindowState = WindowState.Normal;
                MinWidth = 160;
                MinHeight = 28;
                Width = MiniWidth;
                Height = MiniHeight;
                ResizeMode = ResizeMode.NoResize;
                MoveInsideWorkArea(prefs.MiniX, prefs.MiniY, MiniWidth, MiniHeight, true);
            }
            else
            {
                ResizeMode = ResizeMode.CanResize;
                MinWidth = WindowLayout.NormalWidth;
                MinHeight = WindowLayout.NormalHeight;
                Width = normalW;
                Height = normalH;
                Left = normalX;
                Top = normalY;
                MoveInsideWorkArea(normalX, normalY, Width, Height, false);
                if (maximized)
                    WindowState = WindowState.Maximized;
            }
            mini = !mini;
            if (!mini)
                LoadAppearance();
            Build();
            FloatChanged();
            if (!mini)
                RestoreScroll(expandedScroll);
        }
        finally
        {
            resizingMode = false;
            QueueLayout();
        }
    }
    void Pin()
    {
        prefs.Pinned = Topmost = !Topmost;
        Save();
        if (mini)
            Mini();
        else
            Header();
    }
    void StyleToggle()
    {
        prefs.Dark = !Dark;
        prefs.FollowSystem = false;
        RefreshAppearance();
    }
    bool Save()
    {
        if (IsSample || (prefs.LocalAccess && !prefs.SaveBlocked && prefs.Save()))
            return true;
        Notify(T("无法保存偏好，设置仅在本次生效", "Couldn't save preferences. Changes apply to this session."));
        return false;
    }
    void Notify(string text)
    {
        notice = text;
        noticeUntil = Now + 4;
        UpdateStatus();
    }
    void UpdateStatus()
    {
        if (mini)
        {
            UpdateMiniSync();
            return;
        }
        var q = Active();
        if (headerAccount != null)
        {
            var caption = ViewAccountLabel();
            if (caption != headerAccount.Text)
            {
                headerAccount.Text = caption;
                headerAccount.ToolTip = caption;
            }
        }
        if (plan != null)
            plan.Text = q?.Title ?? "Codex";
        if (meterLabel != null)
            meterLabel.Text = MeasurementText;
        if (measureButton != null && compactNav)
            measureButton.ToolTip = MeasurementText;
        if (measureDuration != null && CurrentMeasurement is { Running: true } p)
            measureDuration.Text = T("计量中  ·  ", "Running  ·  ") + p.Elapsed(Now);
        UpdateSettingsStatus();
        if (netStatus != null)
        {
            netStatus.Text = HistoryOnly ? T("仅本机历史", "Local only") : IsSample ? T("演示模式", "Demo") : getting ? T("同步中…", "Syncing…") : q == null ? T("额度未同步", "No quota") : fallback ? T("上次快照", "Snapshot") : T("已连接", "Connected");
            netStatus.Foreground = B(offline || q == null ? Warm : Teal);
            if (syncDot != null)
                syncDot.Fill = B(getting ? Blue : offline || q == null ? Gold : Sea);
        }
        if (footer != null)
            footer.Text = IsSample ? T("演示模式  ·  未连接本机账号", "Demo  ·  No local account connected") : !ready ? T("本机统计准备中", "Preparing local usage") : T($"本机 {Clock(lastCheck)}    额度 {Clock(live?.Stamp ?? 0)}", $"Local {Clock(lastCheck)}    Quota {Clock(live?.Stamp ?? 0)}") + (fallback && q != null ? T("（上次同步）", " (cached)") : "");

        if (clock != null)
            clock.Text = q == null ? T("等待额度数据", "Waiting for quota") : Duration(q.Reset - Now);
        if (statusMsg != null)
        {
            string msg = noticeUntil > Now ? notice! : fetchFailed ? T("读取失败，正在重试", "Read failed, retrying") : offline ? T("额度查询失败，点击查看", "Quota unavailable") : ratesBad ? T("价格已回退，点击查看", "Using fallback prices") : alertError ?? (errors > 0 ? T($"{errors} 处读取异常", $"{errors} read errors") : stats.Unpriced > 0 ? T($"{stats.Unpriced} 笔未定价", $"{stats.Unpriced} unpriced") : unknown > 0 ? T($"{unknown} 笔待确认", $"{unknown} pending") : IsSample ? T("模拟数据", "Sample data") : T("用量已同步", "Synced"));
            if (prefs.SaveBlocked)
                msg = T("设置只读，请重新打开以恢复", "Settings read-only. Reopen to recover.");
            else if (HistoryOnly && noticeUntil <= Now)
                msg = T("仅本地记录，未查询账号", "Local history only");
            else if (accountId == 0 && live != null && noticeUntil <= Now)
                msg = T("身份未确认，已隔离账号统计", "Unverified account. Usage isolated.");
            else if (accountOverlap && picked == null && page < 3 && noticeUntil <= Now)
                msg = T("周期归属冲突，未计入用量", "Cycle conflict. Usage excluded.");
            statusMsg.Text = msg;
            statusMsg.ToolTip = msg;
            statusMsg.Foreground = B(offline || fetchFailed || errors > 0 || ratesBad || stats.Unpriced > 0 ? Warm : Sub);
        }
    }
}
