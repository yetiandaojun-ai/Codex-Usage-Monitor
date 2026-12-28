using System;
using System.IO;
using System.Text.Json;

namespace UsageDesk;

internal static class CliTests
{
    public static void Run(string temp)
    {
        static void Check(bool ok, string message)
        {
            if (!ok)
                throw new InvalidDataException("CLI resolution: " + message);
        }

        string Fixture(string parent, string name = "codex.exe")
        {
            var dir = Directory.CreateDirectory(Path.Combine(temp, "cli", parent)).FullName;
            var target = Path.Combine(dir, name);
            File.WriteAllText(target, "Fixture for path discovery only.");
            return target;
        }

        var explicitChoice = Fixture("测试 安装");
        var bundled = Fixture("bundle");
        var inPath = Fixture("bin", "CODEX.EXE");
        var untrusted = Fixture("current");
        var shim = Fixture("bin", "codex.cmd");
        var cwd = Path.GetDirectoryName(untrusted)!;
        var search = $";.;{cwd};..;relative;\"{Path.GetDirectoryName(inPath)}\"";
        var none = Array.Empty<string>();
        Check(CliLocator.Find(explicitChoice, new[] { bundled }, search, cwd) == explicitChoice,
            "use the selected executable first");
        Check(CliLocator.Find("", new[] { bundled }, search, cwd) == bundled,
            "known folder before PATH");
        Check(string.Equals(CliLocator.Find(null, none, search, cwd), inPath, StringComparison.OrdinalIgnoreCase),
            "quoted absolute PATH entries support spaces and mixed case");
        Check(CliLocator.Find("", none, $".;..;{cwd};{cwd}\\;{cwd}\\.;", cwd) == null,
            "ignore the current directory and relative paths");
        Check(CliLocator.Find(shim, new[] { bundled }, search, cwd) == null,
            "reject command shims even when valid alternatives exist");
        Check(CliLocator.Find(Path.Combine(temp, "absent", "codex.exe"), new[] { bundled }, search, cwd) == null,
            "no silent fallback after an explicit choice");
        Check(!CliLocator.IsExecutable("codex.exe") && !CliLocator.IsExecutable(explicitChoice + " --other")
            && !CliLocator.IsExecutable(@"\\remote\folder\codex.exe"), "reject relative, command and network strings");
        Check(CliLocator.Find("", none, null, cwd) == null, "missing CLI is a normal state");
        static bool Refused()
        {
            try
            {
                _ = CliLocator.Resolve();
                return false;
            }
            catch (FileNotFoundException) { return true; }
        }
        string prior = CliLocator.Selected;
        try
        {
            CliLocator.Selected = "";
            Check(CliLocator.Find("", new[] { bundled }, search, cwd) != null && Refused(),
                "a new candidate does not authorize execution");
            CliLocator.Selected = explicitChoice;
            Check(CliLocator.Find("", new[] { bundled }, search, cwd) == bundled && CliLocator.Resolve() == explicitChoice,
                "a different suggestion never replaces the approved path");
            File.Delete(explicitChoice);
            Check(Refused(), "an unavailable approved file requires reapproval");
        }
        finally { CliLocator.Selected = prior; }

        string Id(string? home) => Paths.IdFor(Paths.NormalizeHome(home, temp));
        var a = Id(null);
        var b = Id(Path.Combine(temp, "other"));
        Check(a == Id(" ") && a == Id(Path.Combine(temp, "folder", "..", ".CODEX") + "\\") && a != b,
            "equivalent Windows roots share settings, distinct roots do not");
        var first = new Dashboard.SetupSelection(bundled);
        var confirmed = new Dashboard.SetupSelection(bundled, a);
        Check(!first.Imports(a) && !first.Imports(null) && confirmed.Imports(Id(Path.Combine(temp, ".CODEX"))),
            "a welcome redraw only restores an explicit import for the same profile");
        Check(!confirmed.Imports(b) && !confirmed.Imports(null) && !confirmed.Imports(""),
            "a changed or invalid target clears the import choice");
        try
        {
            Id("relative");
            throw new Exception("relative CODEX_HOME accepted");
        }
        catch (InvalidDataException) { }
        var old = new Preferences
        {
            LocalAccess = true,
            ShowTitles = true,
            CodexExecutable = bundled,
            FxSource = FxRates.Online,
            DailyBudget = 10,
            LowLimit = 5,
            SurgeNotify = true
        };
        Check(!old.ApprovedFor(a) && !Dashboard.ProfileApproved(old), "unbound settings never consent");
        var root = Directory.CreateDirectory(Path.Combine(temp, "monitor")).FullName;
        var legacy = Path.Combine(root, "settings-v2.json");
        old.Jobs.Add(new(new(100, 200, "pro", 300, 60, 1, "fixture", "test"),
            new(1, 10, 2, 1, 0, 1), "test"));
        // 3.2.1 wrote an unversioned file without any profile binding fields.
        var preProfile = JsonSerializer.SerializeToNode(old)!.AsObject();
        foreach (string field in new[] { "Schema", "ProfileId", "HistoryOnly", "LegacyImported", "LedgerGeneration" })
            preProfile.Remove(field);
        var original = preProfile.ToJsonString();
        File.WriteAllText(legacy, original);
        Check(Preferences.Read(legacy).SaveBlocked, "unversioned settings require the explicit legacy import");
        var target = Paths.ProfileFolder(root, a);
        var months = Path.Combine(root, "months-v1.json");
        File.WriteAllText(months, "{");
        Check(!Paths.TryImportLegacy(root, a, "", "en-US") && !Directory.Exists(target), "reject partial import");
        File.WriteAllText(months, """{"Version":1,"Days":[]}""");
        Check(!Paths.TryImportLegacy(root, a, "", "en-US") && !Directory.Exists(target),
            "never assign a legacy task to a fresh account with the same number");
        var ledger = new AccountLedger();
        ledger.People.Add(new(1, "fixture-id", "fixture"));
        File.WriteAllText(Path.Combine(root, "accounts-v1.json"), JsonSerializer.Serialize(ledger));
        File.WriteAllText(Path.Combine(root, "quota-trail-v3.json"), """{"Reads":[]}""");
        File.WriteAllText(legacy, """{"LocalAccess":true}""");
        Check(!Paths.TryImportLegacy(root, a, "", "en-US") && !Directory.Exists(target), "reject incomplete legacy settings");
        preProfile["Schema"] = int.MaxValue;
        File.WriteAllText(legacy, preProfile.ToJsonString());
        Check(!Paths.TryImportLegacy(root, a, "", "en-US") && !Directory.Exists(target), "reject newer settings schema");
        File.WriteAllText(legacy, original);
        Directory.CreateDirectory(target);
        Check(Paths.TryImportLegacy(root, a, "", "en-US"), "valid confirmed legacy import");
        var prefs = Preferences.Read(Path.Combine(target, "settings-v2.json"));
        Check(!prefs.SaveBlocked && prefs.ApprovedFor(a) && !prefs.ApprovedFor(b) && prefs.LegacyImported && prefs.HistoryOnly &&
            !prefs.ShowTitles && prefs.FxSource != FxRates.Online && prefs.CodexExecutable == "" &&
            prefs.DailyBudget == 0 && prefs.LowLimit == 0 && !prefs.SurgeNotify && prefs.Jobs.Count == 1 &&
            File.Exists(Path.Combine(target, "accounts-v1.json")) && File.Exists(Path.Combine(target, "quota-trail-v3.json")) &&
            File.Exists(Path.Combine(target, "months-v1.json")) && !Directory.Exists(Paths.ProfileFolder(root, b)),
            "history-only consent is isolated and does not reuse legacy grants");
        Check(!Paths.TryImportLegacy(root, a, bundled, "en-US") && File.ReadAllText(legacy) == original,
            "do not overwrite a profile or modify legacy settings");
    }
}
