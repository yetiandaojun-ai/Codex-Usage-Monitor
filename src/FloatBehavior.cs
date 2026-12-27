using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using DRect = System.Drawing.Rectangle;

namespace UsageDesk;

sealed partial class Preferences
{
    double floatScale = 1, floatOpacity = 1;
    public double FloatScale
    {
        get => floatScale; set => floatScale = FloatRules.Clamp(value, .85, 1.25);
    }
    public double FloatOpacity
    {
        get => floatOpacity; set => floatOpacity = FloatRules.Clamp(value, .5, 1);
    }
    public bool FloatSnap { get; set; } = true;
    public bool FloatTuck
    {
        get; set;
    }
    public bool FloatHover
    {
        get; set;
    }
    public bool FloatFullscreen
    {
        get; set;
    }
    public bool ShowMiniSpeed { get; set; } = true;
    public bool ShowMiniForecast { get; set; } = true;
    public bool ShowMiniCost { get; set; } = true;
    public bool ShowMiniTokens { get; set; } = true;
}

internal enum FloatEdge
{
    None, Left, Top, Right, Bottom, Hidden
}
internal static class FloatRules
{
    public static double Clamp(double v, double min, double max) => double.IsFinite(v) ? Math.Clamp(v, min, max) : 1;
    internal static Rect Snap(Rect r, Rect a, double range)
    {
        var fit = MonitorRules.Fit(r, a);
        if (Math.Abs(fit.Left - a.Left) <= range)
            fit.X = a.Left;
        else if (Math.Abs(a.Right - fit.Right) <= range)
            fit.X = a.Right - fit.Width;
        if (Math.Abs(fit.Top - a.Top) <= range)
            fit.Y = a.Top;
        else if (Math.Abs(a.Bottom - fit.Bottom) <= range)
            fit.Y = a.Bottom - fit.Height;
        return fit;
    }
    // A resize must keep the occupied edge, including on displays left of the primary.
    // Keep the pager under the pointer when the last page contains fewer accounts.
    internal static Rect ResizeAtEdge(Rect before, Size size, Rect area, bool keepFooter = false)
    {
        double x = Math.Abs(before.Right - area.Right) < 2 ? area.Right - size.Width : before.Left;
        double y = Math.Abs(before.Bottom - area.Bottom) < 2 ? area.Bottom - size.Height :
            keepFooter && Math.Abs(before.Top - area.Top) >= 2 ? before.Bottom - size.Height : before.Top;
        return MonitorRules.Fit(new Rect(new Point(x, y), size), area);
    }
    internal static FloatEdge Edge(Rect r, Rect a)
    {
        if (Math.Abs(r.Left - a.Left) <= 1)
            return FloatEdge.Left;
        if (Math.Abs(r.Right - a.Right) <= 1)
            return FloatEdge.Right;
        if (Math.Abs(r.Top - a.Top) <= 1)
            return FloatEdge.Top;
        if (Math.Abs(r.Bottom - a.Bottom) <= 1)
            return FloatEdge.Bottom;
        return FloatEdge.None;
    }
    internal static bool Fullscreen(DRect window, DRect client, DRect monitor, int style)
    {
        // A maximized frame can overshoot the screen while its client fills
        // a taskbar-free monitor. Check both rectangles in screen coordinates.
        const int captionOrBorder = 0x00C00000, thickFrame = 0x00040000, maximized = 0x01000000;
        if ((style & (captionOrBorder | thickFrame | maximized)) != 0 || monitor.Width <= 0 || monitor.Height <= 0)
            return false;
        bool Matches(DRect r) => r.Width > 0 && r.Height > 0 &&
            Math.Abs((long)r.Left - monitor.Left) <= 1 && Math.Abs((long)r.Top - monitor.Top) <= 1 &&
            Math.Abs((long)r.Right - monitor.Right) <= 1 && Math.Abs((long)r.Bottom - monitor.Bottom) <= 1;
        return Matches(window) && Matches(client);
    }
}

internal static class FloatNative
{
    internal const int ExStyle = -20, Transparent = 0x20, Layered = 0x80000;
    [StructLayout(LayoutKind.Sequential)]
    internal struct Bounds
    {
        public int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ScreenPoint
    {
        public int X, Y;
    }
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr handle, out Bounds rect);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr handle, out Bounds rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr handle, ref ScreenPoint point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr handle, StringBuilder name, int count);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] internal static extern int GetStyle(IntPtr handle, int field);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)] internal static extern int SetStyle(IntPtr handle, int field, int value);
    [DllImport("gdi32.dll")] internal static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("user32.dll")] internal static extern int GetWindowRgn(IntPtr handle, IntPtr region);
    [DllImport("user32.dll")] internal static extern int SetWindowRgn(IntPtr handle, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr region);
    internal static bool Covered(IntPtr owner)
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || foreground == owner || !GetWindowRect(foreground, out var r) ||
            !GetClientRect(foreground, out var c))
            return false;
        var origin = new ScreenPoint();
        const int windowStyle = -16;
        int style = GetStyle(foreground, windowStyle);
        if (style == 0 || !ClientToScreen(foreground, ref origin))
            return false;
        var monitor = Forms.Screen.FromHandle(owner).Bounds;
        var client = new DRect(origin.X, origin.Y, c.Right - c.Left, c.Bottom - c.Top);
        if (!FloatRules.Fullscreen(DRect.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), client, monitor, style))
            return false;
        var kind = new StringBuilder(128);
        if (GetClassName(foreground, kind, kind.Capacity) == 0)
            return false;
        return kind.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }
}

public partial class Dashboard
{
    // The window region reveals a grip *inside* the work area: no spill onto adjacent monitors.
    bool floatExpanded, floatPass, floatDialog, floatResizing;
    bool FloatCompact => prefs.MiniCompact && !floatExpanded;
    long floatWakeUntil, floatAway;
    Rect? hoverOrigin;
    int floatAddedBits;
    FloatEdge floatClip;
    IntPtr floatPreviousRegion;
    Border? floatGrip;
    Forms.ToolStripMenuItem? floatPassMenu;
    Forms.ToolStripItem? floatSettingsMenu;
    bool floatEventsWired;
    bool FloatModal
    {
        get
        {
            if (floatDialog || !IsEnabled)
                return true;
            foreach (Window dialog in OwnedWindows)
                if (dialog.IsVisible)
                    return true;
            return false;
        }
    }
    Action? updateFloatPassToggle;
    void RefreshFloatMenuText()
    {
        if (floatSettingsMenu is { IsDisposed: false })
            floatSettingsMenu.Text = T("悬浮窗设置", "Floating window settings");
        if (floatPassMenu is { IsDisposed: false })
            floatPassMenu.Text = floatPass ? T("取消鼠标穿透", "Disable mouse pass-through") : T("悬浮窗鼠标穿透", "Mouse pass-through");
    }
    IntPtr FloatHandle => new WindowInteropHelper(this).Handle;
    Rect FloatArea()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var r = Forms.Screen.FromHandle(FloatHandle).WorkingArea;
        return new Rect(r.Left / dpi.DpiScaleX, r.Top / dpi.DpiScaleY, r.Width / dpi.DpiScaleX, r.Height / dpi.DpiScaleY);
    }
    void SaveFloatBounds()
    {
        if (preview != null || !mini || !double.IsFinite(Left) || !double.IsFinite(Top))
            return;
        var p = hoverOrigin?.TopLeft ?? new Point(Left, Top);
        prefs.MiniX = p.X;
        prefs.MiniY = p.Y;
    }
    void FloatFit(bool snap = false)
    {
        if (!mini || preview != null || closing || floatResizing)
            return;
        var area = FloatArea();
        Rect r = FloatRules.Snap(new Rect(Left, Top, Width, Height), area, snap && prefs.FloatSnap ? 16 : 0);
        if (Left != r.X)
            Left = r.X;
        if (Top != r.Y)
            Top = r.Y;
    }
    void FloatAfterDrag()
    {
        if (!mini || preview != null || closing)
            return;
        RevealFloat();
        FloatFit(true);
        if (floatExpanded && hoverOrigin is { } compact)
            hoverOrigin = FloatRules.ResizeAtEdge(new Rect(Left, Top, Width, Height), compact.Size, FloatArea());
        else
            hoverOrigin = null;
        SaveFloatBounds();
        Save();
    }
    void FloatResized()
    {
        if (!mini || closing)
            return;
        ResizeFloating(false, true);
    }
    void ResizeFloating(bool hover, bool persist)
    {
        if (floatResizing || closing || !mini)
            return;
        RevealFloat();
        var old = new Rect(Left, Top, Width, Height);
        var area = preview == null ? FloatArea() : Rect.Empty;
        floatResizing = true;
        try
        {
            var restore = hoverOrigin;
            hoverOrigin = hover ? old : null;
            floatExpanded = hover;
            FitMiniView();
            if (preview == null)
            {
                var r = FloatRules.ResizeAtEdge(restore ?? old, new Size(Width, Height), area);
                Left = r.Left;
                Top = r.Top;
            }
        }
        finally { floatResizing = false; }
        if (preview != null)
            return;
        FloatFit();
        SyncFloatStyle();
        if (persist)
        {
            SaveFloatBounds();
            Save();
        }
    }
    void ResizeAccountRows(bool keepFooter)
    {
        if (preview != null || floatResizing)
        {
            Height = MiniHeight;
            return;
        }
        var r = FloatRules.ResizeAtEdge(new Rect(Left, Top, Width, Height), new Size(Width, MiniHeight), FloatArea(), keepFooter);
        var hidden = floatClip == FloatEdge.Hidden;
        floatResizing = true;
        try
        {
            if (!hidden)
                RevealFloat();
            Height = r.Height;
            Left = r.Left;
            Top = r.Top;
        }
        finally { floatResizing = false; }
    }
    void FloatChanged()
    {
        hoverOrigin = null;
        floatExpanded = false;
        floatAway = 0;
        floatPass = false;
        if (preview != null)
            return;
        RevealFloat();
        SyncFloatStyle();
        if (mini)
            FloatFit(true);
    }
    void FloatClose()
    {
        floatPass = false;
        if (preview != null)
            return;
        if (floatPreviousRegion != IntPtr.Zero)
        {
            FloatNative.DeleteObject(floatPreviousRegion);
            floatPreviousRegion = IntPtr.Zero;
        }
    }
    void FloatWake()
    {
        if (preview != null || closing)
            return;
        floatPass = false;
        RevealFloat();
        SyncFloatStyle();
    }
    void RevealFloat()
    {
        floatWakeUntil = Environment.TickCount64 + 1200;
        if (floatClip != FloatEdge.None)
            ShowFloatRegion(FloatEdge.None);
    }
    void ShowFloatRegion(FloatEdge edge)
    {
        if (preview == null)
            ApplyFloatRegion(edge);
    }
    void ApplyFloatRegion(FloatEdge edge)
    {
        if (closing || edge == floatClip)
            return;
        var handle = FloatHandle;
        if (handle == IntPtr.Zero)
            return;
        if (floatClip != FloatEdge.None)
        {
            if (FloatNative.SetWindowRgn(handle, floatPreviousRegion, true) == 0)
                return;
            // SetWindowRgn transfers ownership of the saved region to USER32.
            floatPreviousRegion = IntPtr.Zero;
            if (floatGrip != null)
                Root.Children.Remove(floatGrip);
            floatGrip = null;
            floatClip = FloatEdge.None;
        }
        if (edge == FloatEdge.None || !FloatNative.GetWindowRect(handle, out var b))
            return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = edge is FloatEdge.Top or FloatEdge.Bottom ? dpi.DpiScaleY : dpi.DpiScaleX;
        int w = b.Right - b.Left, h = b.Bottom - b.Top, grip = (int)Math.Ceiling(9 * scale);
        if (w < grip || h < grip)
            return;
        var clip = edge switch
        {
            FloatEdge.Left => FloatNative.CreateRectRgn(0, 0, grip, h),
            FloatEdge.Right => FloatNative.CreateRectRgn(w - grip, 0, w, h),
            FloatEdge.Top => FloatNative.CreateRectRgn(0, 0, w, grip),
            FloatEdge.Bottom => FloatNative.CreateRectRgn(0, h - grip, w, h),
            _ => FloatNative.CreateRectRgn(0, 0, 0, 0)
        };
        if (clip == IntPtr.Zero)
            return;
        var saved = FloatNative.CreateRectRgn(0, 0, 0, 0);
        if (saved == IntPtr.Zero)
        {
            FloatNative.DeleteObject(clip);
            return;
        }
        if (FloatNative.GetWindowRgn(handle, saved) == 0)
        {
            FloatNative.DeleteObject(saved);
            saved = IntPtr.Zero;
        }
        if (FloatNative.SetWindowRgn(handle, clip, true) == 0)
        {
            FloatNative.DeleteObject(clip);
            if (saved != IntPtr.Zero)
                FloatNative.DeleteObject(saved);
            return;
        }
        floatPreviousRegion = saved;
        floatClip = edge;
        if (edge != FloatEdge.Hidden)
        {
            floatGrip = new Border { Background = Fade(UiStyle.Hex(UiStyle.Accent), MiniAccent, 60), Cursor = Cursors.Hand };
            Panel.SetZIndex(floatGrip, 100);
            Root.Children.Add(floatGrip);
        }
    }
    // Change only the assistant's own HWND. Mouse transparency is never persisted.
    void SyncFloatStyle()
    {
        if (preview == null)
            ApplyFloatStyle();
    }
    void ApplyFloatStyle()
    {
        if (closing)
            return;
        var hwnd = FloatHandle;
        if (hwnd == IntPtr.Zero)
            return;
        bool enabled = mini && IsVisible;
        floatPass &= enabled && tray?.Visible == true;
        // WPF owns WS_EX_LAYERED for this per-pixel window. Toggling the bit
        // ourselves on a non-layered HwndSource is silently undone by WPF.
        Opacity = enabled ? prefs.FloatOpacity : 1;
        int before = FloatNative.GetStyle(hwnd, FloatNative.ExStyle);
        int target = before & ~floatAddedBits;
        if (floatPass)
            target |= FloatNative.Transparent;
        if (before != target)
            FloatNative.SetStyle(hwnd, FloatNative.ExStyle, target);
        int after = FloatNative.GetStyle(hwnd, FloatNative.ExStyle);
        floatAddedBits = (floatAddedBits | (after & ~before)) & after & FloatNative.Transparent;
        if (floatPass && ((after & FloatNative.Transparent) == 0 || (after & FloatNative.Layered) == 0))
        {
            floatPass = false;
            ApplyFloatStyle();
            Notify(T("当前窗口不支持鼠标穿透", "Mouse pass-through is unavailable for this window."));
            return;
        }
        updateFloatPassToggle?.Invoke();
        if (floatPassMenu is { IsDisposed: false })
        {
            floatPassMenu.Checked = floatPass;
            floatPassMenu.Enabled = enabled;
            floatPassMenu.Text = floatPass ? T("取消鼠标穿透", "Disable mouse pass-through") : T("悬浮窗鼠标穿透", "Mouse pass-through");
        }
    }
    void SetFloatPass(bool on)
    {
        if (preview != null || !mini || closing)
            return;
        RevealFloat();
        if (on && floatExpanded)
            ResizeFloating(false, false);
        floatPass = on;
        SyncFloatStyle();
        if (floatPass)
            try
            {
                tray?.ShowBalloonTip(3500, T("悬浮窗已开启鼠标穿透", "Mouse pass-through is on"), T("单击托盘中的助手图标即可恢复操作。", "Click the monitor icon in the system tray to restore mouse input."), Forms.ToolTipIcon.Info);
            }
            catch { }
    }
    void FloatTray(Forms.ContextMenuStrip menu)
    {
        if (preview != null)
            return;
        floatPassMenu = new Forms.ToolStripMenuItem(T("悬浮窗鼠标穿透", "Mouse pass-through")) { Enabled = false };
        floatPassMenu.Click += (_, _) => { if (!FloatModal) SetFloatPass(!floatPass); };
        menu.Items.Add(floatPassMenu);
        floatSettingsMenu = menu.Items.Add(T("悬浮窗设置", "Floating window settings"), null, (_, _) => { ShowWindow(); FloatSettings(); });
        if (floatEventsWired)
            return;
        floatEventsWired = true;
        DpiChanged += (_, _) =>
        {
            if (!mini || closing || preview != null)
                return;
            // Discard any clip region measured at the previous DPI.
            if (floatClip != FloatEdge.Hidden)
                RevealFloat();
            Dispatcher.BeginInvoke(new Action(() => { if (!closing && mini && IsVisible) FloatFit(); }));
        };
        IsVisibleChanged += (_, _) =>
        {
            if (closing)
                return;
            if (!IsVisible)
                floatPass = false;
            RevealFloat();
            SyncFloatStyle();
        };
        MouseEnter += (_, _) =>
        {
            if (!mini || FloatModal || floatPass || floatResizing || floatClip == FloatEdge.Hidden)
                return;
            RevealFloat();
            floatAway = 0;
            if (prefs.FloatHover && FloatCompact && !prefs.MiniMulti)
                ResizeFloating(true, false);
        };
        MouseLeave += (_, _) => floatAway = Environment.TickCount64;
    }
    void FloatTick()
    {
        if (preview != null || closing || !mini || !IsVisible || floatResizing || FloatModal || WindowState != WindowState.Normal)
            return;
        long tick = Environment.TickCount64;
        if (tick < floatWakeUntil)
            return;
        if (prefs.FloatFullscreen && FloatNative.Covered(FloatHandle))
        {
            ShowFloatRegion(FloatEdge.Hidden);
            return;
        }
        if (floatClip == FloatEdge.Hidden)
        {
            RevealFloat();
            return;
        }
        if (floatPass || Keyboard.FocusedElement is TextBox || Mouse.Captured != null || Mouse.LeftButton == MouseButtonState.Pressed)
            return;
        if (floatClip != FloatEdge.None)
        {
            if (IsMouseOver || !prefs.FloatTuck || FloatRules.Edge(new Rect(Left, Top, Width, Height), FloatArea()) != floatClip)
                RevealFloat();
            return;
        }
        if (IsMouseOver)
        {
            floatAway = 0;
            if (prefs.FloatHover && FloatCompact && !prefs.MiniMulti)
                ResizeFloating(true, false);
            return;
        }
        if (floatAway == 0)
            floatAway = tick;
        if (tick - floatAway < 600)
            return;
        if (floatExpanded)
        {
            ResizeFloating(false, false);
            return;
        }
        if (prefs.FloatTuck)
            ShowFloatRegion(FloatRules.Edge(new Rect(Left, Top, Width, Height), FloatArea()));
    }
}
