using System;
using System.Windows.Media;
using DRect = System.Drawing.Rectangle;

namespace UsageDesk;

internal static class MaterialTests
{
    public static void Run()
    {
        static void Verify(bool ok, string caption)
        {
            if (!ok)
                throw new InvalidOperationException("Window material: " + caption);
        }
        Verify(MaterialRules.Kind("solid") == 0 && MaterialRules.Kind(null) == 0 &&
            MaterialRules.Kind("unknown") == 0, "unsupported settings");
        Verify(MaterialRules.Kind("mica") == 2 && MaterialRules.Kind("acrylic") == 3, "DWM backdrop types");
        Verify(MaterialRules.Supported(22621, false, true, true), "first supported build");
        Verify(!MaterialRules.Supported(22620, false, true, true) &&
            !MaterialRules.Supported(26200, true, true, true) &&
            !MaterialRules.Supported(26200, false, false, true) &&
            !MaterialRules.Supported(26200, false, true, false), "OS fallback");
        var work = new DRect(-1920, 32, 1920, 1048);
        var zoomed = DRect.FromLTRB(-1932, 20, 12, 1092);
        Verify(MaterialRules.SurfaceBounds(zoomed, work, true) == work, "clamp invisible maximized border");
        var crossing = new DRect(-400, 174, 1100, 695);
        Verify(MaterialRules.SurfaceBounds(crossing, work, false) == crossing, "drag across displays");
        Verify(MaterialRules.SurfaceBounds(new DRect(0, 0, 30, 200), work, true).IsEmpty, "zero overlap");
        Verify(MaterialRules.SurfaceBounds(new DRect(12, -80, 30, 0), work, false).IsEmpty, "transient empty bounds");
        var screen = new DRect(-1920, -160, 1920, 1080);
        var overhang = DRect.Inflate(screen, 8, 8);
        var inset = new DRect(-1920, -128, 1920, 1048);
        const int popup = unchecked((int)0x90000000), frame = 0x10C40000, maximized = 0x01000000;
        Verify(!FloatRules.Fullscreen(overhang, screen, screen, frame | maximized), "maximized on secondary display");
        Verify(!FloatRules.Fullscreen(overhang, screen, screen, popup), "invisible outer margins");
        Verify(!FloatRules.Fullscreen(screen, screen, screen, frame), "normal frame");
        Verify(!FloatRules.Fullscreen(screen, screen, screen, 0x10040000), "resize border");
        Verify(!FloatRules.Fullscreen(screen, screen, screen, popup | maximized), "maximized with hidden taskbar");
        Verify(!FloatRules.Fullscreen(screen, inset, screen, popup), "client does not cover display");
        Verify(FloatRules.Fullscreen(screen, screen, screen, popup), "F11 on negative coordinates");
        Verify(!FloatRules.Fullscreen(screen, inset, screen, frame), "leave F11");
        Verify(!FloatRules.Fullscreen(screen, DRect.Empty, screen, popup), "unavailable client");
        const long now = 1800000000;
        var weekly = new Limit(now + 100000, 10080, 20, "pro", now);
        var shortCap = new Limit(now + 900, 300, 100, "pro", now);
        Verify(MiniLimits.Tightest(new[] { weekly, shortCap }, now) == shortCap, "5h exhausted despite 80% weekly");
        Verify(MiniLimits.Tightest(new[] { shortCap, weekly }, now + 900) == weekly, "ignore expired cap");
        Verify(MiniLimits.Tightest(new[] { shortCap, weekly }, weekly.Reset) == null, "no valid limits");
        Verify(MiniLimits.Tightest(new[] { shortCap, weekly with { Used = 100 } }, now)?.Reset == weekly.Reset,
            "both exhausted, last reset controls");
        Verify(MiniLimits.Tightest(new[] { weekly, shortCap with { Used = 20 } }, now)?.Reset == shortCap.Reset,
            "equal headroom, nearest reset");
        Verify(MiniLimits.Scope(shortCap) != MiniLimits.Scope(weekly), "distinguish quota windows");
        var mix = MaterialRules.Mix(Colors.White, Colors.Black, .2, 108);
        Verify(mix.A == 108 && mix.R == 204 && mix.G == 204 && mix.B == 204, "tint and opacity");
    }
}
