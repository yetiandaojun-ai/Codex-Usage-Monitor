using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace UsageDesk;

// Resolve to a single executable before Process.Start. Never dispatch a shell,
// a .cmd shim or a name relative to the directory from which the GUI was run.
internal static class CliLocator
{
    private static string selected = "";
    internal static string Selected
    {
        get => Volatile.Read(ref selected);
        set => Volatile.Write(ref selected, value ?? "");
    }

    internal static bool IsExecutable(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
            return false;
        if (candidate.Length < 4 || !char.IsAsciiLetter(candidate[0]) ||
            candidate[1] != ':' || candidate.AsSpan(2).Contains(':') ||
            !Path.GetFileName(candidate).Equals("codex.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        return File.Exists(candidate);
    }

    // Explicit choices never fall back silently to a different installation.
    internal static string? Find(string? preferred, IEnumerable<string> known,
        string? searchPath, string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
            return IsExecutable(preferred) ? Path.GetFullPath(preferred) : null;

        foreach (var path in known)
            if (IsExecutable(path))
                return Path.GetFullPath(path);

        foreach (var item in (searchPath ?? "").Split(Path.PathSeparator))
        {
            var folder = item.Trim().Trim('"');
            if (folder.Length < 3 || !Path.IsPathFullyQualified(folder) ||
                !char.IsAsciiLetter(folder[0]) || folder[1] != ':')
                continue;
            try
            {
                var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (dir.Equals(Path.TrimEndingDirectorySeparator(workingDirectory), StringComparison.OrdinalIgnoreCase))
                    continue;
                var path = Path.Combine(dir, "codex.exe");
                if (IsExecutable(path))
                    return path;
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
            {
                // One malformed PATH component must not disable the remaining candidates.
            }
        }
        return null;
    }

    private static IEnumerable<string> Installed()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roam = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles))
        {
            var store = Path.Combine(programFiles, "WindowsApps", "OpenAI.Codex_");
            foreach (var name in new[] { "ChatGPT", "Codex" })
            {
                var candidates = new List<string>();
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    using (proc)
                    {
                        try
                        {
                            var main = proc.MainModule?.FileName;
                            if (main != null && main.StartsWith(store, StringComparison.OrdinalIgnoreCase))
                                candidates.Add(Path.Combine(Path.GetDirectoryName(main)!, "resources", "codex.exe"));
                        }
                        catch (Exception ex) when (ex is InvalidOperationException
                            or System.ComponentModel.Win32Exception or NotSupportedException)
                        {
                            // The process may have exited or belong to another session.
                        }
                    }
                }
                foreach (var path in candidates)
                    yield return path;
            }
        }
        foreach (var root in new[] { Path.Combine(local, "Programs"), programFiles })
        {
            yield return Path.Combine(root, "OpenAI", "Codex", "bin", "codex.exe");
            yield return Path.Combine(root, "OpenAI", "Codex", "resources", "codex.exe");
        }

        var npm = Path.Combine(roam, "npm", "node_modules", "@openai", "codex");
        foreach (var folder in new[] { npm, Path.Combine(npm, "node_modules", "@openai", "codex-win32-x64") })
            yield return Path.Combine(folder, "vendor", "x86_64-pc-windows-msvc", "codex", "codex.exe");
    }

    internal static string? Detect(string? preferred)
    {
        try
        {
            return Find(preferred, Installed(), Environment.GetEnvironmentVariable("PATH"), Environment.CurrentDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Even a restricted Windows session should be able to reach the setup dialog.
            return null;
        }
    }

    // Discovery is only a UI suggestion. An empty launch path never triggers a search.
    internal static string Resolve()
    {
        var approved = Selected;
        if (!IsExecutable(approved))
            throw new FileNotFoundException(T("已确认的 codex.exe 不可用，请在「连接设置」中重新确认。", "The approved codex.exe is unavailable. Confirm a path in Connection settings."));
        return Path.GetFullPath(approved);
    }
}
