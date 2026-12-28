using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UsageDesk;

static class Paths
{
    public static bool LocalEnabled
    {
        get; private set;
    }
    static string? home;
    static InvalidDataException? homeError;

    // Capture once so a process cannot change roots after consent.
    public static void EnableLocal()
    {
        if (LocalEnabled)
            return;
        try
        {
            home = NormalizeHome(Environment.GetEnvironmentVariable("CODEX_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        catch (InvalidDataException ex) { homeError = ex; }
        LocalEnabled = true;
    }

    static void RequireLocal()
    {
        if (!LocalEnabled)
            throw new InvalidOperationException("A sample run cannot access the local profile.");
    }

    internal static string NormalizeHome(string? configured, string profile)
    {
        var path = string.IsNullOrWhiteSpace(configured) ? Path.Combine(profile, ".codex") : configured.Trim();
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            path.Contains('*') || path.Contains('?') || path.AsSpan(2).Contains(':'))
            throw new InvalidDataException(T("CODEX_HOME 应为完整目录路径。", "CODEX_HOME requires an absolute directory path."));
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            throw new InvalidDataException(T("CODEX_HOME 无效，请检查目录配置。", "Invalid CODEX_HOME path."), ex);
        }
    }

    public static string Home
    {
        get
        {
            RequireLocal();
            return home ?? throw homeError!;
        }
    }

    internal static string IdFor(string normalizedHome) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedHome.ToUpperInvariant())));

    public static string ProfileId => IdFor(Home);

    internal static string LegacyRoot
    {
        get
        {
            RequireLocal();
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(appData))
                throw new InvalidDataException(T("无法定位本机应用数据目录。", "Local application data is unavailable."));
            return Path.Combine(appData, "CodexUsageMonitor");
        }
    }

    internal static string ProfileFolder(string root, string id) => Path.Combine(root, "profiles", id);
    // An invalid root must still be able to reach the welcome screen. It has no valid profile ID.
    public static string Local => ProfileFolder(LegacyRoot, home == null ? "invalid" : ProfileId);
    public static string Cache => Path.Combine(Local, "cache-v2");
    public static string Cli()
    {
        RequireLocal();
        return CliLocator.Resolve();
    }

    const string Settings = "settings-v2.json", Accounts = "accounts-v1.json",
        Trail = "quota-trail-v3.json", Months = "months-v1.json";
    static readonly string[] LegacyFiles = { Settings, Accounts, Trail, Months };

    internal static bool HasLegacy => LegacyFiles.Any(name => File.Exists(Path.Combine(LegacyRoot, name)));

    // Only after a user attests that the *entire* old profile belongs to this home.
    // Never copy a session index or carry over unbound read, CLI or network permissions.
    internal static bool TryImportLegacy(string root, string id, string executable, string language)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit))
            return false;
        var destination = ProfileFolder(root, id);
        var stage = destination + ".import-" + Guid.NewGuid().ToString("N");
        try
        {
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
                return false;
            Directory.CreateDirectory(stage);
            string Staged(string name) => Path.Combine(stage, name);
            foreach (string name in LegacyFiles)
            {
                string source = Path.Combine(root, name);
                if (File.Exists(source + ".new") || Directory.Exists(source))
                    return false;
                try
                {
                    if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                        return false;
                }
                catch (FileNotFoundException) when (name != Settings) { continue; }
                File.Copy(source, Staged(name));
            }

            string input = File.ReadAllText(Staged(Settings));
            using var json = JsonDocument.Parse(input);
            var p = Preferences.ReadLegacy(Staged(Settings));
            var ledger = AccountLedger.Load(Staged(Accounts));
            var archive = MeterArchive.Open(Staged(Trail));
            bool MissingOwner(int account) => account <= 0 || ledger.Find(account) == null;
            bool InvalidTask(Measurement task) =>
                task.Start <= 0 || task.Start >= task.Reset || task.Reset >= 20000000000L ||
                task.End != 0 && (task.End < task.Start || task.End > task.Reset) ||
                task.Plan == null || task.Minutes < 1 || MissingOwner(task.Account);
            if (p.SaveBlocked || !json.RootElement.TryGetProperty(nameof(Preferences.LocalAccess), out _) ||
                !string.IsNullOrEmpty(p.ProfileId) || ledger.SaveFailed || archive.Failed ||
                !string.IsNullOrEmpty(p.LedgerGeneration) || !string.IsNullOrEmpty(archive.Generation) ||
                !new MonthStore(Staged(Months)).CanImport ||
                archive.Reads.Any(r => ledger.Find(r.Owner) == null) ||
                p.SurgeLog == null || p.SurgeLog.Any(r => r == null || MissingOwner(r.Account)) ||
                p.Jobs == null || p.Jobs.Any(j => j?.Meter == null || j.Values == null ||
                    InvalidTask(j.Meter) || j.Meter.Running || string.IsNullOrWhiteSpace(j.Meter.Id)) ||
                p.Spot != null && InvalidTask(p.Spot))
                return false;

            p.LegacyImported = true;
            p.Language = language;
            p.ShowTitles = p.StartMini = p.SurgeNotify = false;
            p.LowLimit = 0;
            p.DailyBudget = 0;
            p.Alerts = new();
            p.FxSource = FxRates.Card;
            p.Approve(id, executable);
            File.WriteAllText(Staged(Settings), JsonSerializer.Serialize(p));
            // Directory.Delete without recursion refuses to remove even one new file.
            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: false);
            Directory.Move(stage, destination);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stage))
                {
                    foreach (var name in LegacyFiles)
                        File.Delete(Path.Combine(stage, name));
                    Directory.Delete(stage, recursive: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
