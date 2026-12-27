using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using DRect = System.Drawing.Rectangle;

namespace UsageDesk;

internal static class MaterialRules
{
    // DWM_SYSTEMBACKDROP_TYPE, Windows 11 build 22621 and later.
    internal static int Kind(string? value) => value switch
    {
        "mica" => 2,       // DWMSBT_MAINWINDOW
        "acrylic" => 3,    // DWMSBT_TRANSIENTWINDOW
        _ => 0
    };

    internal static bool Supported(int build, bool highContrast, bool transparency, bool composition) =>
        build >= 22621 && !highContrast && transparency && composition;

    // Both rectangles are in physical pixels. Free dragging across monitors must
    // preserve the complete window; only the invisible maximized border is clipped.
    internal static DRect SurfaceBounds(DRect window, DRect workArea, bool maximized)
    {
        if (window.Width <= 0 || window.Height <= 0)
            return DRect.Empty;
        if (!maximized)
            return window;
        var clipped = DRect.Intersect(window, workArea);
        return clipped.Width > 0 && clipped.Height > 0 ? clipped : DRect.Empty;
    }

    internal static Color Mix(Color surface, Color accent, double fraction, byte alpha)
    {
        double amount = Math.Clamp(fraction, 0, 1);
        byte Blend(byte from, byte to) => (byte)Math.Round(from * (1 - amount) + to * amount);
        return Color.FromArgb(alpha, Blend(surface.R, accent.R), Blend(surface.G, accent.G),
            Blend(surface.B, accent.B));
    }
}

// The main HWND is permanently per-pixel layered for the floating window.
// Use a non-layered, non-activating DWM surface directly behind it. This is
// deliberately not an owned popup: Windows would place one above its owner.
internal sealed class MaterialHost : IDisposable
{
    const uint NoActivate = 0x0010, Show = 0x0040, NoOwnerOrder = 0x0200;
    const int ToolWindow = 0x80, NoActivateStyle = 0x08000000, Transparent = 0x20;
    const int DisabledPopup = unchecked((int)0x88000000);
    const int UseDark = 20, Cloaked = 14, Backdrop = 38;
    readonly HwndSource surface;
    bool positioning;

    [StructLayout(LayoutKind.Sequential)]
    struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmIsCompositionEnabled(out int enabled);
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int name, ref int value, int size);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr hwnd, int name, out int value, int size);
    [DllImport("dwmapi.dll")]
    static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hwnd, int command);

    internal static bool Supported()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            bool transparency = key?.GetValue("EnableTransparency") is not 0;
            return MaterialRules.Supported(Environment.OSVersion.Version.Build, SystemParameters.HighContrast,
                transparency, DwmIsCompositionEnabled(out var enabled) == 0 && enabled != 0);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException
            or System.IO.IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal MaterialHost()
    {
        var p = new HwndSourceParameters("Codex Usage Monitor · DWM", 1, 1)
        {
            WindowStyle = DisabledPopup,
            ExtendedWindowStyle = ToolWindow | NoActivateStyle | Transparent,
            UsesPerPixelOpacity = false,
            HwndSourceHook = IgnoreInput
        };
        surface = new HwndSource(p);
    }

    static IntPtr IgnoreInput(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0084) // WM_NCHITTEST
        {
            handled = true;
            return new IntPtr(-1); // HTTRANSPARENT
        }
        return IntPtr.Zero;
    }

    internal bool Configure(int kind, bool dark)
    {
        if (surface.IsDisposed || surface.CompositionTarget == null)
            return false;
        var hwnd = surface.Handle;
        int darkMode = dark ? 1 : 0;
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        surface.CompositionTarget.BackgroundColor = Colors.Transparent;
        return DwmSetWindowAttribute(hwnd, UseDark, ref darkMode, sizeof(int)) == 0 &&
            DwmExtendFrameIntoClientArea(hwnd, ref margins) == 0 &&
            DwmSetWindowAttribute(hwnd, Backdrop, ref kind, sizeof(int)) == 0;
    }

    internal void Hide()
    {
        if (!surface.IsDisposed && IsWindowVisible(surface.Handle))
            ShowWindow(surface.Handle, 0);
    }

    static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, Cloaked, out int value, sizeof(int)) == 0 && value != 0;

    static DRect BoundsFor(IntPtr main)
    {
        if (!FloatNative.GetWindowRect(main, out var bounds))
            return DRect.Empty;
        var window = DRect.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        bool maximized = IsZoomed(main);
        var work = maximized ? System.Windows.Forms.Screen.FromHandle(main).WorkingArea : DRect.Empty;
        return MaterialRules.SurfaceBounds(window, work, maximized);
    }

    // A DPI or working-area change may finish after the original window message.
    // Recover missed updates without constantly changing the Z order.
    internal bool NeedsVisibilitySync(IntPtr main)
    {
        if (surface.IsDisposed)
            return true;
        bool visible = IsWindowVisible(surface.Handle);
        if (visible != (IsWindowVisible(main) && !IsIconic(main) && !IsCloaked(main)))
            return true;
        if (!visible)
            return false;
        if (IsCloaked(surface.Handle) || !FloatNative.GetWindowRect(surface.Handle, out var actual))
            return true;
        return BoundsFor(main) != DRect.FromLTRB(actual.Left, actual.Top, actual.Right, actual.Bottom);
    }

    internal bool Align(IntPtr main)
    {
        if (surface.IsDisposed || main == IntPtr.Zero)
            return false;
        if (positioning)
            return true;
        positioning = true;
        try
        {
            if (!IsWindowVisible(main) || IsIconic(main) || IsCloaked(main))
            {
                Hide();
                return true;
            }
            var r = BoundsFor(main);
            if (r.IsEmpty)
            {
                // During minimize and monitor reconfiguration the HWND can have
                // no usable bounds for one frame. Keep its material for recovery.
                Hide();
                return true;
            }
            if (IsWindowVisible(surface.Handle) && IsCloaked(surface.Handle))
                return false;
            // Use physical pixels from the same DPI context. Inserting after the
            // dashboard also follows its topmost band without activating a window.
            return SetWindowPos(surface.Handle, main, r.Left, r.Top, r.Width,
                r.Height, Show | NoActivate | NoOwnerOrder);
        }
        finally { positioning = false; }
    }

    public void Dispose()
    {
        Hide();
        if (!surface.IsDisposed)
            surface.Dispose();
    }
}

public partial class Dashboard
{
    MaterialHost? materialHost;
    HwndSource? materialSource;
    DispatcherOperation? pendingMaterial;
    bool materialChanging, materialClosed;

    string MaterialStatus
    {
        get
        {
            if (MaterialRules.Kind(prefs.Material) == 0)
                return T("使用当前主题的纯色背景。", "Solid background in the current theme.");
            if (SystemParameters.HighContrast)
                return T("高对比度模式下使用纯色。", "High contrast uses a solid background.");
            if (preview != null)
                return T("预览使用主题渐变。", "Previews use a themed gradient.");
            return materialHost == null
                ? T("当前使用主题渐变，系统材质需要 Windows 11 22H2 或更新版本并开启透明效果。",
                    "Using a gradient. Native effects need Windows 11 22H2 or later with transparency enabled.")
                : T("已请求系统材质，实际效果由 Windows 决定。",
                    "System material requested. Windows controls the final effect.");
        }
    }

    Brush MaterialSurface()
    {
        if (MaterialRules.Kind(prefs.Material) == 0 || SystemParameters.HighContrast)
            return B(Card);
        var color = ((SolidColorBrush)B(Card)).Color;
        color.A = materialHost == null ? (byte)205 : (byte)156;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    Brush MaterialFill()
    {
        int kind = MaterialRules.Kind(prefs.Material);
        if (kind == 0 || SystemParameters.HighContrast)
            return B(Bg);
        var baseColor = ((SolidColorBrush)B(Bg)).Color;
        var accent = ((SolidColorBrush)B(Purple)).Color;
        bool acrylic = kind == 3, native = materialHost != null;
        Color Shade(double fraction, int opacity) => MaterialRules.Mix(baseColor, accent,
            fraction * (acrylic ? 1.0 : 0.64), native ? (byte)opacity : (byte)255);
        var fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops = new GradientStopCollection
            {
                new(Shade(Dark ? .18 : .22, acrylic ? 104 : 88), 0),
                new(Shade(.025, acrylic ? 136 : 117), .48),
                new(Shade(.125, acrylic ? 98 : 80), 1)
            }
        };
        fill.Freeze();
        return fill;
    }

    void PaintMaterial()
    {
        if (mini || closing || materialClosed)
            return;
        Background = materialHost == null ? B(Bg) : Brushes.Transparent;
        Frame.Background = MaterialFill();
        nav.Background = MaterialSurface();
        header.Background = MaterialSurface();
    }

    void ReleaseMaterialHost()
    {
        var old = materialHost;
        materialHost = null;
        old?.Dispose();
    }

    void ApplyMaterial()
    {
        if (materialChanging || materialClosed || closing)
            return;
        materialChanging = true;
        try
        {
            int kind = MaterialRules.Kind(prefs.Material);
            if (!mini && kind != 0 && preview == null &&
                PresentationSource.FromVisual(this) is HwndSource hwnd && !hwnd.IsDisposed)
            {
                if (materialSource == null)
                {
                    materialSource = hwnd;
                    hwnd.AddHook(MaterialHook);
                    IsVisibleChanged += MaterialVisibility;
                    timer.Tick += MonitorMaterialVisibility;
                }
                if (MaterialHost.Supported())
                {
                    try
                    {
                        materialHost ??= new MaterialHost();
                        if (materialHost.Configure(kind, Dark) && materialHost.Align(hwnd.Handle))
                            return;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                        or ExternalException or ArgumentException or DllNotFoundException or EntryPointNotFoundException)
                    {
                        // The theme remains usable even when DWM refuses this surface.
                    }
                }
            }
            ReleaseMaterialHost();
        }
        finally
        {
            materialChanging = false;
            PaintMaterial();
        }
    }

    void MaterialVisibility(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (IsVisible)
            SyncMaterialPosition();
        else
            materialHost?.Hide();
    }

    void MonitorMaterialVisibility(object? sender, EventArgs args)
    {
        if (materialHost != null && materialSource is { IsDisposed: false } && IsVisible &&
            materialHost.NeedsVisibilitySync(materialSource.Handle))
            SyncMaterialPosition();
    }

    void SyncMaterialPosition()
    {
        if (materialChanging || materialHost == null)
            return;
        if (mini || closing || !IsVisible || materialSource == null || materialSource.IsDisposed)
        {
            materialHost.Hide();
            return;
        }
        if (!materialHost.Align(materialSource.Handle))
        {
            ReleaseMaterialHost();
            PaintMaterial();
        }
    }

    IntPtr MaterialHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (materialClosed || materialChanging)
            return IntPtr.Zero;
        switch (msg)
        {
            case 0x0018 when wParam == IntPtr.Zero: // WM_SHOWWINDOW
            case 0x0005 when wParam == new IntPtr(1): // SIZE_MINIMIZED
            case 0x0002: // WM_DESTROY
                materialHost?.Hide();
                break;
            case 0x0047: // WM_WINDOWPOSCHANGED
            case 0x02E0: // WM_DPICHANGED
            case 0x0006: // WM_ACTIVATE
                SyncMaterialPosition();
                break;
            case 0x001A: // WM_SETTINGCHANGE
            case 0x031A: // WM_THEMECHANGED
            case 0x031E: // WM_DWMCOMPOSITIONCHANGED
                if (pendingMaterial?.Status != DispatcherOperationStatus.Pending)
                    pendingMaterial = Dispatcher.InvokeAsync(ApplyMaterial, DispatcherPriority.Background);
                break;
        }
        return IntPtr.Zero;
    }

    void DisposeMaterial()
    {
        materialClosed = true;
        pendingMaterial?.Abort();
        IsVisibleChanged -= MaterialVisibility;
        timer.Tick -= MonitorMaterialVisibility;
        if (materialSource is { IsDisposed: false })
            materialSource.RemoveHook(MaterialHook);
        materialSource = null;
        ReleaseMaterialHost();
    }
}
