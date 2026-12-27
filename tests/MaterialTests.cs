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
        var mix = MaterialRules.Mix(Colors.White, Colors.Black, .2, 108);
        Verify(mix.A == 108 && mix.R == 204 && mix.G == 204 && mix.B == 204, "tint and opacity");
    }
}
