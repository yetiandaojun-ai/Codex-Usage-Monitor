using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace UsageDesk;

sealed partial class Preferences
{
    public Measurement? Spot
    {
        get; set;
    }
    public bool CompactNav
    {
        get; set;
    }
    public bool Dark
    {
        get; set;
    }
    public bool Pinned
    {
        get; set;
    }
    public bool ShowTitles
    {
        get; set;
    }
    public bool MiniCompact
    {
        get; set;
    }
    public bool StartMini
    {
        get; set;
    }
    public bool CloseToTray
    {
        get; set;
    }
    public int ScanSeconds { get; set; } = 3;
    public int SyncSeconds { get; set; } = 120;
    public int LowLimit { get; set; } = 0;
    public decimal Exchange
    {
        get; set;
    }
    public decimal DailyBudget
    {
        get; set;
    }
    public List<AlertMark> Alerts { get; set; } = new();
    public double X { get; set; } = -1;
    public double Y { get; set; } = -1;
    public double Width { get; set; } = 1120;
    public double Height { get; set; } = 842;
    public double MiniX { get; set; } = -1;
    public double MiniY { get; set; } = -1;
    public static string FileName => Path.Combine(Paths.Local, "settings-v2.json");
    public static Preferences Read()
    {
        try
        {
            var p = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(FileName))!;
            p.ScanSeconds = Math.Clamp(p.ScanSeconds, 2, 60);
            p.SyncSeconds = Math.Clamp(p.SyncSeconds, 60, 900);
            if (p.Exchange is < 0 or > 1000)
                p.Exchange = 0;
            p.Alerts ??= new();
            p.Alerts.RemoveAll(m => m == null || m.Reset <= 0 || m.Reset > 20000000000L);
            if (p.DailyBudget < 0 || p.DailyBudget > 1000000)
                p.DailyBudget = 0;
            return p;
        }
        catch { return new(); }
    }
    public bool Save()
    {
        try
        {
            var f = FileName;
            File.WriteAllText(f + ".new", JsonSerializer.Serialize(this));
            File.Move(f + ".new", f, true);
            return true;
        }
        catch { return false; }
    }
}
