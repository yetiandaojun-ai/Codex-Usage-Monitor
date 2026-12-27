using System;
using System.IO;

namespace UsageDesk;

internal static class StartupTests
{
    // No test reads or writes the Windows registry.
    private sealed class FakeSlot : IStartupSlot
    {
        public string? Value;
        public int Writes;
        public bool DenyRead;
        public bool DenyWrite;
        public bool ChangedBeforeWrite;
        public string? Read() => DenyRead ? throw new UnauthorizedAccessException() : Value;
        public bool Replace(string? expected, string? next)
        {
            if (DenyWrite)
                throw new UnauthorizedAccessException();
            if (ChangedBeforeWrite || Value != expected)
                return false;
            Writes++;
            Value = next;
            return true;
        }
    }

    internal static void Run()
    {
        static void Check(bool condition, string reason)
        {
            if (!condition)
                throw new InvalidDataException("Startup: " + reason);
        }

        const string path = @"C:\本地 工具\CodexUsageMonitor.exe";
        const string command = "\"C:\\本地 工具\\CodexUsageMonitor.exe\" --startup";
        var slot = new FakeSlot();
        var app = new StartupRegistration(slot, path);
        Check(app.Read().State == StartupState.Off && slot.Writes == 0, "default off");
        Check(app.Change(app.Read(), true) && slot.Value == command, "quoted command");
        Check(app.Read().State == StartupState.Enabled, "enabled");
        Check(app.Change(app.Read(), true) && slot.Writes == 1, "no extra writes");
        var moved = new StartupRegistration(slot, @"D:\Apps\CodexUsageMonitor.exe");
        Check(moved.Read().State == StartupState.OtherPath && slot.Writes == 1, "no automatic replacement");
        Check(moved.Change(moved.Read(), true) && moved.Read().State == StartupState.Enabled, "repair path");
        Check(moved.Change(moved.Read(), false) && slot.Value == null, "remove");
        var before = app.Read();
        slot.Value = command;
        Check(!app.Change(before, true), "stale display");
        foreach (var other in new[] { "", command + " --demo", "\"C:\\other.exe\" --startup",
            "\"C:\\bad.exe\" \"C:\\CodexUsageMonitor.exe\" --startup", @"C:\CodexUsageMonitor.exe" })
        {
            slot.Value = other;
            var state = app.Read();
            Check(state.State == StartupState.Conflict && !app.Change(state, true)
                && !app.Change(state, false) && slot.Value == other, "unrecognized command preserved");
        }
        slot.Value = null;
        slot.DenyRead = true;
        Check(app.Read().State == StartupState.Unavailable, "read denied");
        slot.DenyRead = false;
        slot.DenyWrite = true;
        Check(!app.Change(app.Read(), true) && slot.Value == null, "write denied");
        slot.DenyWrite = false;
        slot.ChangedBeforeWrite = true;
        Check(!app.Change(app.Read(), true), "changed before write");
        Check(!new StartupRegistration(slot, @"C:\Tools\dotnet.exe").Supported, "unrecognized host");
        Check(new StartupRegistration(slot, @"C:\" + new string('a', 245) + @"\CodexUsageMonitor.exe").TooLong,
            "long commands rejected");
    }
}
