using System;
using System.IO;

namespace UsageDesk;

static class Paths
{
    public static bool LocalEnabled
    {
        get; private set;
    }
    public static void EnableLocal() => LocalEnabled = true;
    static void RequireLocal()
    {
        if (!LocalEnabled)
            throw new InvalidOperationException("A sample run cannot access the local profile.");
    }
    public static string Home
    {
        get
        {
            RequireLocal();
            var path = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(path))
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            path = path.Trim();
            if (!Path.IsPathFullyQualified(path))
                throw new InvalidDataException(T("CODEX_HOME 应为完整目录路径。", "CODEX_HOME requires an absolute directory path."));
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                throw new InvalidDataException(T("CODEX_HOME 无效，请检查目录配置。", "Invalid CODEX_HOME path."), ex);
            }
        }
    }
    public static string Local
    {
        get
        {
            RequireLocal();
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUsageMonitor");
        }
    }
    public static string Cache => Path.Combine(Local, "cache-v2");
    public static string Cli()
    {
        RequireLocal();
        return CliLocator.Resolve();
    }
}
