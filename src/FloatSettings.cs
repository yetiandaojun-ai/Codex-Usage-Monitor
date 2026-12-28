using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace UsageDesk;
public partial class Dashboard
{
    void FloatSettings()
    {
        if (floatDialog || closing)
            return;
        floatDialog = true;
        try
        {
            var dialog = SessionPopup(T("悬浮窗设置", "Floating window"));
            RevealFloat();
            var area = FloatArea();
            var content = FloatSettingsContent(() => dialog.DialogResult = true);
            var scroll = new ScrollViewer
            {
                Content = content,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = Math.Max(250, area.Height - 72)
            };
            dialog.Content = scroll;
            dialog.Loaded += (_, _) =>
            {
                var work = Forms.Screen.FromHandle(new WindowInteropHelper(dialog).Handle).WorkingArea;
                var dpi = VisualTreeHelper.GetDpi(dialog);
                var r = MonitorRules.Fit(new Rect(dialog.Left, dialog.Top, dialog.ActualWidth, dialog.ActualHeight),
                    new Rect(work.Left / dpi.DpiScaleX, work.Top / dpi.DpiScaleY, work.Width / dpi.DpiScaleX, work.Height / dpi.DpiScaleY));
                dialog.Left = r.Left;
                dialog.Top = r.Top;
            };
            dialog.ShowDialog();
        }
        finally
        {
            updateFloatPassToggle = null;
            floatDialog = false;
            RevealFloat();
        }
    }
    FrameworkElement FloatSettingsContent(Action close)
    {
        var body = Stack();
        bool local = HistoryOnly;
        var headline = PrefHeading(T("悬浮窗设置", "Floating window"), "mini",
            Chip(local ? T("仅本机历史", "Local history only") : T("自动保存", "Auto-save"), Teal, Aqua));
        var onlineModes = new[] { T("实时监控", "Live"), T("极简", "Compact"), T("多账号", "Accounts") };
        var labels = local ? new[] { onlineModes[1], T("账号快照", "Snapshots") } : onlineModes;
        var modeNote = PrefNote(local
            ? T($"本次运行可切换模式和悬停展开。恢复额度查询后沿用「{onlineModes[OnlineMiniMode]}」。",
                $"View and hover changes apply to this session. Reconnect to restore {onlineModes[OnlineMiniMode]}.")
            : T("也可直接在悬浮窗中切换。", "You can also switch views in the floating window."));
        void Change(Action action, bool resize = false)
        {
            action();
            if (mini && resize)
                FloatResized();
            else
            {
                Save();
                if (mini)
                    SyncFloatStyle();
            }
        }
        int offset = local ? 1 : 0;
        var modes = Switcher(labels, MiniSelection - offset, i => SetMiniMode(i + offset));
        AutomationProperties.SetAutomationId(modes, "float-view");
        var mode = Col("* a", Txt(T("显示模式", "View"), 13.5, Ink, true), modes);
        var opacity = InlineSetting(T("不透明度", "Opacity"), T("数值越大，背景越实", "Higher values are more opaque"), new[] { "50%", "65%", "80%", "90%", "100%" }, new[] { 50, 65, 80, 90, 100 },
            (int)Math.Round(prefs.FloatOpacity * 100), v => { prefs.FloatOpacity = v / 100d; SyncFloatStyle(); });
        var size = InlineSetting(T("窗口大小", "Window size"), T("仅缩放悬浮窗", "Floating window only"), new[] { "85%", "100%", "110%", "125%" }, new[] { 85, 100, 110, 125 },
            (int)Math.Round(prefs.FloatScale * 100), v => { prefs.FloatScale = v / 100d; if (mini) FloatResized(); });
        var display = PanelCard(Stack(mode, Pad(modeNote, 0, 8, 0, 12), Divider(), size, Divider(), opacity), 16);
        body.Children.Add(headline);
        body.Children.Add(Pad(display, 0, 12));
        Grid Slot(string label, bool value, Action<bool> action)
        {
            var toggle = Toggle(label, value, v => Change(() => action(v), true));
            return Col("* a", Txt(label, 13, Ink, true), toggle);
        }
        var fields = Stack(Col("a *", Txt(T("实时监控数据", "Live metrics"), 13.5, Ink, true),
                End(PrefNote(local ? T("仅本机历史 · 已暂停", "Paused in local history") : T("按需显示", "Choose what to show")))),
            Pad(Col("* 28 *", Slot(T("Token 用量", "Tokens"), prefs.ShowMiniTokens, b => prefs.ShowMiniTokens = b), new Grid(),
                Slot(T("API 等值", "Est. API cost"), prefs.ShowMiniCost, b => prefs.ShowMiniCost = b)), 0, 4),
            Col("* 28 *", Slot(T("消耗速度", "Usage rate"), prefs.ShowMiniSpeed, b => prefs.ShowMiniSpeed = b), new Grid(),
                Slot(T("耗尽预测", "Forecast"), prefs.ShowMiniForecast, b => prefs.ShowMiniForecast = b)));
        AutomationProperties.SetAutomationId(fields, "float-live-metrics");
        fields.IsEnabled = !local;
        fields.Opacity = local ? .68 : 1;
        body.Children.Add(Pad(PanelCard(fields, 16), 0, 14));
        var snap = Toggle(T("贴边吸附", "Snap to edges"), prefs.FloatSnap, b => Change(() =>
        {
            prefs.FloatSnap = b;
            if (b)
                FloatFit(true);
        }));
        var tuck = Toggle(T("贴边自动隐藏", "Hide at edges"), prefs.FloatTuck, b => Change(() =>
        {
            prefs.FloatTuck = b;
            RevealFloat();
            if (b)
                FloatFit(true);
        }));
        var hover = Toggle(T("悬停展开", "Expand on hover"), FloatHover, b => Change(() =>
        {
            if (local)
                historyFloatHover = b;
            else
                prefs.FloatHover = b;
            if (b)
            {
                ChooseMiniMode(1);
                SetOption(modes, 1 - offset);
            }
        }, true));
        var game = Toggle(T("全屏时隐藏", "Hide in full screen"), prefs.FloatFullscreen, b => Change(() => { prefs.FloatFullscreen = b; RevealFloat(); }));
        var pass = new Border();
        bool? shown = null;
        void UpdatePass()
        {
            if (pass.Child != null && shown == floatPass)
                return;
            shown = floatPass;
            var button = Toggle(T("鼠标穿透", "Mouse pass-through"), floatPass, value =>
            {
                SetFloatPass(value);
                // The OS can reject the style. Reflect the actual state on failure too.
                shown = null;
                UpdatePass();
            });
            button.IsEnabled = mini && tray?.Visible == true && preview == null;
            bool focused = pass.IsKeyboardFocusWithin;
            pass.Child = button;
            if (focused)
                button.Focus();
        }
        if (floatDialog)
            updateFloatPassToggle = UpdatePass;
        UpdatePass();
        var actions = Stack(Setting(T("贴边吸附", "Snap to edges"), T("拖到屏幕边缘附近时自动对齐。", "Align the window when dragged near an edge."), snap), Divider(),
            Setting(T("贴边自动隐藏", "Hide at edges"), T("停在边缘后收起，移到彩色边条唤回。", "Hover over the colored strip to show it again."), tuck), Divider(),
            Setting(T("悬停展开", "Expand on hover"), T("开启后进入极简模式。移入展开，移开收起。", "In compact view, hover to expand and move away to collapse."), hover), Divider(),
            Setting(T("全屏时隐藏", "Hide in full screen"), T("同一屏幕有全屏游戏或应用时暂时隐藏。", "Hide while an app on this display is full screen."), game), Divider(),
            Setting(T("鼠标穿透", "Mouse pass-through"), mini ? T("仅本次有效，单击系统托盘图标即可取消。", "This session only. Click the tray icon to turn it off.") : T("在悬浮窗中开启，单击系统托盘图标即可取消。", "Enable in the floating window. Click the tray icon to undo."), pass));
        var box = PanelCard(actions, 0);
        box.Padding = Sp(16, 5, 16, 5);
        body.Children.Add(Pad(box, 0, 14));
        body.Children.Add(Pad(Col("* a", PrefNote(T("可在托盘菜单随时打开这里。", "Also available in the tray menu.")), ActionButton(T("完成", "Done"), close, "check", true)), 0, 12));
        body.Width = English ? 460 : 436;
        return Pad(body, 17, 15, 17, 15);
    }
    void ResetFloatPreferences()
    {
        prefs.FloatScale = prefs.FloatOpacity = 1;
        prefs.ShowMiniTokens = prefs.ShowMiniCost = prefs.ShowMiniSpeed = prefs.ShowMiniForecast = true;
        prefs.FloatSnap = true;
        prefs.FloatHover = prefs.FloatTuck = prefs.FloatFullscreen = false;
        prefs.MiniCompact = prefs.MiniMulti = false;
        historyMiniMode = null;
        historyFloatHover = null;
        floatExpanded = floatPass = false;
        RevealFloat();
        SyncFloatStyle();
    }

    RadioButton[] CheckFloatSettings()
    {
        var panel = FloatSettingsContent(() => { });
        panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        panel.Arrange(new Rect(panel.DesiredSize));
        var selector = InView<Border>(panel).Single(b => AutomationProperties.GetAutomationId(b) == "float-view");
        var views = InView<RadioButton>(selector).ToArray();
        var metrics = InView<StackPanel>(panel).Single(b => AutomationProperties.GetAutomationId(b) == "float-live-metrics");
        StateTests.Check(views.Length == (HistoryOnly ? 2 : 3) &&
            views[MiniSelection - (HistoryOnly ? 1 : 0)].IsChecked == true &&
            selector.ActualWidth > 0 && selector.ActualWidth < panel.ActualWidth, "float settings show the selected view");
        StateTests.Check(InView<Button>(metrics).Count(b => b.IsEnabled == !HistoryOnly) == 4, "live metric options follow quota access");
        return views;
    }

    // Unshown, synthetic WPF controls. No Loaded event, timer, login or tray.
    internal static void CheckFloatingViews()
    {
        if (Paths.LocalEnabled)
            throw new InvalidOperationException("Requires synthetic data");
        bool english = English;
        try
        {
            foreach (bool en in new[] { false, true })
            {
                var now = Now;
                var demo = SampleWorkspace.Create(now);
                using var journal = new Journal(demo);
                var d = new Dashboard("float-self-test", englishDemo: en) { book = journal, ready = true, syncComplete = true, mini = true };
                var fixture = (ExampleUsageSource)d.source;
                var week = demo.Active;
                d.SetActiveQuota(week, "sample-a");
                d.SyncCurrent(true);
                d.FitMiniView();
                d.CheckFloatSettings();
                d.refreshPending = true;
                d.UpdateMiniSync();
                StateTests.Check(d.miniForecast.Text == PendingForecast.Title && d.miniUsageRate.Text == "" &&
                    Equals(d.miniForecastBlock.ToolTip, PendingForecast.Detail) && d.miniAmount.Text == "—", "reset pauses mini forecast and tooltip");
                d.offline = true;
                d.UpdateMiniSync();
                StateTests.Check(d.miniStatus.Text == T("离线", "Offline") && d.miniForecast.Text == PendingForecast.Title,
                    "offline retry is not a running sync");
                d.SetMiniMode(2);
                var slot = d.ResourceSlots().Single();
                StateTests.Check(slot is { RefreshPending: true, SignedIn: false, IsCurrent: false, TokensLeft: null, ValueLeft: null } &&
                    d.miniAggregate.Text == PendingForecast.Detail && d.miniSlots[0].Primary.Value.Text == "—", "no estimated availability before a fresh reading");
                var cap = new Limit(now + 1800, 300, 100, week.Plan, week.Stamp);
                d.SetActiveQuota(week, "sample-a", new() { week, cap });
                var other = demo.Periods[1].Window with
                {
                    Used = 100
                };
                d.SetActiveQuota(other, "sample-b");
                d.Mini();
                var saved = d.ResourceSlots().Single(s => s.Person.Identity == "sample-a");
                StateTests.Check(saved.Blocked && !saved.IsCurrent && saved.Effective == cap && saved.Period.Window.Minutes == week.Minutes &&
                    saved.ValueLeft == 0 && d.miniAggregate.Text == RemainingTokens(0), "switching accounts preserves the saved short cap");
                d.loginUnverified = true;
                d.Mini();
                StateTests.Check(d.ResourceSlots().All(s => !s.SignedIn && s.TokensLeft == 0) && d.miniAggregate.Text == RemainingTokens(0),
                    "unverified login retains only saved constraints");
                d.loginUnverified = false;
                d.SetMiniMode(0);
                fixture.LocalOnly = true;
                d.prefs.FloatScale = .85;
                d.FitMiniView();
                var modes = d.CheckFloatSettings();
                StateTests.Check(d.MiniMode == 2 && d.miniAggregate.Text == RemainingTokens(0) && modes[1].IsChecked == true,
                    "local history defaults to saved accounts");
                modes[0].IsChecked = true;
                StateTests.Check(d.MiniMode == 1 && d.Height == d.MiniHeight && d.miniStage.Child == d.miniSingle, "local compact view at 85 percent");
                d.prefs.FloatScale = 1.25;
                d.ToggleMiniSize();
                StateTests.Check(d.MiniMode == 2 && d.Width == d.MiniWidth && d.miniPanel.Child == d.miniOther,
                    "expand to snapshots at 125 percent");
                d.CheckFloatSettings()[0].IsChecked = true;
                fixture.LocalOnly = false;
                d.FitMiniView();
                StateTests.Check(d.MiniMode == 0 && d.CheckFloatSettings()[0].IsChecked == true,
                    "reconnect restores the selected live view");
            }
        }
        finally { UiStyle.Apply(new Preferences(), false); I18n.English = english; }
    }
}

internal static class FloatTests
{
    public static void Run()
    {
        void Check(bool valid, string label)
        {
            if (!valid)
                throw new InvalidOperationException("Float: " + label);
        }
        var a = new Rect(-1920, 0, 1920, 1040);
        var r = new Rect(-1912, 490, 340, 200);
        var snap = FloatRules.Snap(r, a, 16);
        Check(snap.Left == -1920 && snap.Top == 490 && FloatRules.Edge(snap, a) == FloatEdge.Left, "negative monitor");
        Check(FloatRules.Edge(FloatRules.Snap(r, a, 0), a) == FloatEdge.None, "snap disabled");
        Check(FloatRules.Edge(FloatRules.Snap(new Rect(-345, 600, 340, 60), a, 16), a) == FloatEdge.Right, "right grip");
        Check(FloatRules.Edge(FloatRules.Snap(new Rect(-600, 8, 340, 60), a, 16), a) == FloatEdge.Top, "top grip");
        Check(FloatRules.Edge(FloatRules.Snap(new Rect(-600, 1200, 340, 60), a, 16), a) == FloatEdge.Bottom, "bottom grip");
        var corner = new Rect(-340, 997, 340, 43);
        var expanded = FloatRules.ResizeAtEdge(corner, new Size(420, 260), a);
        Check(expanded.Right == a.Right && expanded.Bottom == a.Bottom, "expanded corner stays docked");
        Check(FloatRules.ResizeAtEdge(expanded, corner.Size, a) == corner, "compact corner restored");
        var list = new Rect(-730, 450, 392, 316);
        var page = FloatRules.ResizeAtEdge(list, new Size(392, 175), a, true);
        Check(list.Bottom == page.Bottom && list.Left == page.Left, "keep pagination under pointer");
        Check(FloatRules.ResizeAtEdge(page, list.Size, a, true) == list, "restore full page without drift");
        var top = new Rect(-1920, 0, 392, 316);
        Check(FloatRules.ResizeAtEdge(top, page.Size, a, true).TopLeft == top.TopLeft, "keep top-left anchor");
        Check(a.Contains(FloatRules.ResizeAtEdge(new Rect(50, 50, 390, 200), page.Size, a)), "fit after display change");
        var screen = new System.Drawing.Rectangle(0, 0, 1920, 1080);
        const int popup = unchecked((int)0x90000000);
        Check(FloatRules.Fullscreen(screen, screen, screen, popup), "fullscreen");
        Check(!FloatRules.Fullscreen(new System.Drawing.Rectangle(0, 0, 1920, 1040), screen, screen, popup), "visible taskbar");
        Check(!FloatRules.Fullscreen(screen, screen, new System.Drawing.Rectangle(1920, 0, 1920, 1080), popup), "other display");
        var test = new Preferences { FloatOpacity = -2, FloatScale = double.NaN };
        Check(test.FloatOpacity == .5 && test.FloatScale == 1, "invalid stored settings");
        test.FloatScale = 2;
        Check(test.FloatScale == 1.25, "max scale");
        Dashboard.CheckFloatingViews();
    }
}
