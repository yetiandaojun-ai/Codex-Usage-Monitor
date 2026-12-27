using System;
using System.IO;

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
    }
}
