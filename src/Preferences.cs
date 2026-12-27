using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Linq;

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
    public const int CurrentSchema = 2;
    public int Schema { get; set; } = CurrentSchema;
    public string LedgerGeneration { get; set; } = "";
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional
    {
        get; set;
    }
    [JsonIgnore]
    public bool SaveBlocked
    {
        get; private set;
    }
    [JsonIgnore]
    public bool HistoryIsolated
    {
        get; private set;
    }
    [JsonIgnore] public bool CanRestore => target != null && File.Exists(target + ".bak") && !Read(target + ".bak").SaveBlocked;
    string? target;
    string? signature;
    public static string FileName => Path.Combine(Paths.Local, "settings-v2.json");
    public static Preferences Read() => Read(FileName);
    static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    static Preferences Decode(byte[] bytes)
    {
        var text = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var p = JsonSerializer.Deserialize<Preferences>(text) ?? throw new InvalidDataException("Settings");
        if (p.Schema < 1 || p.Schema > CurrentSchema || p.Jobs == null || p.MonthlySpend == null ||
            p.Jobs.Any(j => j?.Meter == null || j.Values == null || j.Meter.Plan == null || j.Meter.Start <= 0 || j.Meter.Reset > 20_000_000_000 ||
                j.Meter.End < j.Meter.Start || j.Meter.End > j.Meter.Reset || string.IsNullOrWhiteSpace(j.Meter.Id)))
            throw new InvalidDataException("Incompatible settings format");
        p.Schema = CurrentSchema;
        p.ScanSeconds = Math.Clamp(p.ScanSeconds, 2, 60);
        p.SyncSeconds = Math.Clamp(p.SyncSeconds, 60, 900);
        if (p.Exchange is < 0 or > 1000)
            p.Exchange = 0;
        p.Alerts ??= new();
        p.Alerts.RemoveAll(m => m == null || m.Reset <= 0 || m.Reset > 20_000_000_000);
        p.SurgeLog ??= new();
        p.SurgeLog.RemoveAll(m => m == null);
        if (p.DailyBudget < 0 || p.DailyBudget > 1000000)
            p.DailyBudget = 0;
        p.Width = Math.Clamp(p.Width, 480, 32768);
        p.Height = Math.Clamp(p.Height, 360, 32768);
        p.NormalizeAppearance();
        return p;
    }
    internal static Preferences Read(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var prefs = Decode(bytes);
            prefs.target = path;
            prefs.signature = Digest(bytes);
            return prefs;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing primary with an existing backup is a recovery case.
            return new Preferences { target = path, SaveBlocked = File.Exists(path + ".bak") && !path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidDataException or ArgumentException)
        {
            return new Preferences { target = path, SaveBlocked = true };
        }
    }
    internal bool RestorePrevious()
    {
        if (!SaveBlocked || target == null || !CanRestore)
            return false;
        try
        {
            var previous = File.ReadAllBytes(target + ".bak");
            _ = Decode(previous);
            // A transient lock might have cleared while the dialog was open.
            if (!Read(target).SaveBlocked)
                return false;
            return WriteAtomically(target, previous, target + ".unreadable-" + Guid.NewGuid().ToString("N") + ".bak");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException) { return false; }
    }
    static bool WriteAtomically(string path, byte[] bytes, string backup)
    {
        var next = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (File.Exists(path))
                File.Replace(next, path, backup, true);
            else
                File.Move(next, path, false);
            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(next))
                    File.Delete(next);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
    // The local numeric account ID is meaningful only within one account ledger.
    internal bool BindLedger(AccountLedger ledger, bool trustedImport = false)
    {
        if (SaveBlocked)
            return false;
        bool fresh = LedgerGeneration != ledger.Generation || !ledger.IsAvailable;
        if (!fresh)
            return true;
        bool trusted = trustedImport && string.IsNullOrEmpty(LedgerGeneration) && ledger.IsAvailable;
        bool Orphan(int owner) => !trusted || owner <= 0 || ledger.Find(owner) == null;
        var any = Jobs.Any(j => Orphan(j.Meter.Account)) || Spot != null && Orphan(Spot.Account) ||
            Alerts.Any(a => Orphan(a.Account)) || SurgeLog.Any(m => Orphan(m.Account));
        if (any)
        {
            if (target != null && signature != null)
            {
                try
                {
                    var data = File.ReadAllBytes(target);
                    if (Digest(data) != signature)
                        throw new IOException();
                    var isolated = target + ".isolated-" + Guid.NewGuid().ToString("N") + ".bak";
                    using var keep = new FileStream(isolated, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    keep.Write(data);
                    keep.Flush(true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SaveBlocked = true;
                    return false;
                }
            }
            HistoryIsolated = true;
            Jobs.RemoveAll(j => Orphan(j.Meter.Account));
            if (Spot != null && Orphan(Spot.Account))
                Spot = null;
            Alerts.RemoveAll(a => Orphan(a.Account));
            SurgeLog.RemoveAll(m => Orphan(m.Account));
        }
        LedgerGeneration = ledger.Generation;
        return true;
    }
    public bool Save()
    {
        if (SaveBlocked || target == null)
            return false;
        try
        {
            // Do not replace a newer copy or a damaged file with stale in-memory state.
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
            if (signature == null ? File.Exists(target) : !File.Exists(target) || Digest(File.ReadAllBytes(target)) != signature)
            {
                SaveBlocked = true;
                return false;
            }
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(this);
            if (Digest(data) == signature)
                return true;
            if (!WriteAtomically(target, data, target + ".bak"))
                return false;
            signature = Digest(data);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return false;
        }
    }
}
