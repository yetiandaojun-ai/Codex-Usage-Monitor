using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace UsageDesk;

internal static class Program
{
    public const string Key = "Local\\CodexUsageMonitor.3.3.";
    static string InstanceKey(bool demo) => Key + (demo ? "Demo" : "Live." + Path.GetFileName(Paths.Local));
    internal static string WakeName(bool demo) => InstanceKey(demo) + ".Show";

    [STAThread]
    static int Main(string[] args)
    {
        string? output = null;
        var mode = args.Length == 0 ? "" : args[0];
        bool test = mode is "--verify" or "--verify-live" or "--preview";
        try
        {
            if (test)
            {
                if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
                    return 64;
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
                output = Path.GetFullPath(args[1]);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                if (mode == "--verify")
                {
                    OfflineSuite.Verify(output);
                    return 0;
                }
                if (mode == "--verify-live")
                {
                    Paths.EnableLocal();
                    LiveDiagnostic.Run(output);
                    return 0;
                }
            }
            else if (args.Length > 1 || mode is not ("" or "--demo" or "--demo-en" or "--startup" or "--daily" or "--accounts"))
            {
                return 64;
            }

            bool demo = mode is "--demo" or "--demo-en";
            if (!demo && !test)
            {
                Paths.EnableLocal();
                if (mode == "--startup" && !Dashboard.ProfileApproved(Preferences.Read()))
                    return 0;
            }
            var name = test ? Key + "Preview" : InstanceKey(demo);
            using var mutex = new Mutex(true, name, out bool acquired);
            if (!acquired)
            {
                if (test)
                    return 2;
                try
                {
                    using var wake = EventWaitHandle.OpenExisting(WakeName(demo));
                    wake.Set();
                }
                catch (WaitHandleCannotBeOpenedException) { return 2; }
                return 0;
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var main = new Dashboard(output, demo, mode == "--demo-en");
            int status = app.Run(main);
            return main.PreviewFailed ? 1 : status;
        }
        catch (Exception ex)
        {
            if (test && output != null)
            {
                try
                {
                    File.WriteAllText(output + ".error.txt", ex.ToString());
                }
                catch (Exception) { /* Failure still reaches the caller through the exit status. */ }
            }
            else if (!test)
            {
                MessageBox.Show(T("无法启动用量助手。\n", "Unable to start the monitor.\n") + ex.GetBaseException().Message, "Codex Usage Monitor");
            }
            return 1;
        }
    }
}
