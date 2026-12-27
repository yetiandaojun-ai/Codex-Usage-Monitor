using System;
using System.Windows;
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
        var headline = PrefHeading(T("悬浮窗设置", "Floating window"), "mini", Chip(T("自动保存", "Auto-save"), Teal, Aqua));
        var modeNote = PrefNote(T("也可直接在悬浮窗中切换。", "You can also switch views in the floating window."));
        Border modes = null!;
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
        modes = Switcher(new[] { T("实时监控", "Live"), T("极简", "Compact"), T("多账号", "Accounts") }, prefs.MiniMulti ? 2 : prefs.MiniCompact ? 1 : 0, i => Change(() =>
        {
            prefs.MiniCompact = i == 1;
            prefs.MiniMulti = i == 2;
        }, true));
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
        var fields = Stack(Col("a *", Txt(T("实时监控数据", "Live metrics"), 13.5, Ink, true), End(PrefNote(T("按需显示", "Choose what to show")))),
            Pad(Col("* 28 *", Slot(T("Token 用量", "Tokens"), prefs.ShowMiniTokens, b => prefs.ShowMiniTokens = b), new Grid(),
                Slot(T("API 等值", "Est. API cost"), prefs.ShowMiniCost, b => prefs.ShowMiniCost = b)), 0, 4),
            Col("* 28 *", Slot(T("消耗速度", "Usage rate"), prefs.ShowMiniSpeed, b => prefs.ShowMiniSpeed = b), new Grid(),
                Slot(T("耗尽预测", "Forecast"), prefs.ShowMiniForecast, b => prefs.ShowMiniForecast = b)));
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
        var hover = Toggle(T("悬停展开", "Expand on hover"), prefs.FloatHover, b => Change(() =>
        {
            prefs.FloatHover = b;
            if (b)
            {
                prefs.MiniCompact = true;
                prefs.MiniMulti = false;
                SetOption(modes, 1);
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
        floatExpanded = floatPass = false;
        RevealFloat();
        SyncFloatStyle();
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
    }
}
