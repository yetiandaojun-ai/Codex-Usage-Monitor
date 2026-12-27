using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace UsageDesk;

internal static class WindowLayout
{
    public const double NormalWidth = 858;
    public const double NormalHeight = 590;

    internal static Size Minimum(Rect area) =>
        new(Math.Min(NormalWidth, Math.Max(1, area.Width)), Math.Min(NormalHeight, Math.Max(1, area.Height)));

    internal static double Scale(double width, double height, int percent)
    {
        // Inputs are the usable client size in WPF DIPs, after border and maximized insets.
        double requested = Math.Clamp(percent, 85, 140) / 100d;
        return Math.Max(.1, Math.Min(requested, Math.Min(width / 856d, height / 565d)));
    }

    internal static bool Valid(Rect bounds) => !bounds.IsEmpty &&
        double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) &&
        double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top) && bounds.Width > 0 && bounds.Height > 0;
}

public partial class Dashboard
{
    Size ContentSize
    {
        get
        {
            var b = Frame.BorderThickness;
            var m = Frame.Margin;
            var w = ActualWidth > 0 ? ActualWidth : Width;
            var h = ActualHeight > 0 ? ActualHeight : Height;
            return new Size(Math.Max(1, w - b.Left - b.Right - m.Left - m.Right), Math.Max(1, h - b.Top - b.Bottom - m.Top - m.Bottom));
        }
    }
    double ViewWidth => ContentSize.Width / displayScale;
    double ViewHeight => ContentSize.Height / displayScale;
    bool resizingMode;
    DispatcherOperation? pendingLayout;
    void QueueLayout()
    {
        if (!started || closing || mini || resizingMode || WindowState == WindowState.Minimized ||
            pendingLayout?.Status == DispatcherOperationStatus.Pending)
            return;
        pendingLayout = Dispatcher.InvokeAsync(() =>
        {
            if (closing || mini || resizingMode || !IsVisible || WindowState == WindowState.Minimized)
                return;
            ApplyWindowScale();
            FitNavigation();
            if (page == 0)
                overviewResize?.Invoke();
        }, DispatcherPriority.Render);
    }
    void UseNormalMinimum(Rect area)
    {
        var min = WindowLayout.Minimum(area);
        MinWidth = min.Width;
        MinHeight = min.Height;
    }
    void AdjustForDisplay()
    {
        if (closing || preview != null || resizingMode)
            return;
        if (!mini)
            UseNormalMinimum(FloatArea());
        if (WindowState == WindowState.Normal)
            MoveInsideWorkArea(Left, Top, Width, Height, mini);
        QueueLayout();
    }
    bool BringDialogForward()
    {
        var dialog = OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible);
        if (dialog == null)
            return false;
        if (dialog.WindowState == WindowState.Minimized)
            dialog.WindowState = WindowState.Normal;
        dialog.Activate();
        return true;
    }
}
