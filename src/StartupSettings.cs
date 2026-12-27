using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace UsageDesk;

// The registry is the source of truth. There is no persisted setting that can
// re-create an entry after the user removes it outside this application.
internal interface IStartupSlot
{
    string? Read();
    bool Replace(string? expected, string? next);
}

internal sealed class WindowsStartupSlot : IStartupSlot
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "CodexUsageMonitor";

    private static string? Get(RegistryKey? key)
    {
        if (key == null || !key.GetValueNames().Contains(Name, StringComparer.OrdinalIgnoreCase))
            return null;
        // Other value types are never eligible for replacement or deletion.
        if (key.GetValueKind(Name) != RegistryValueKind.String)
            return "";
        return key.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    }

    public string? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key, false);
        return Get(key);
    }

    public bool Replace(string? expected, string? next)
    {
        using var key = next == null
            ? Registry.CurrentUser.OpenSubKey(Key, true)
            : Registry.CurrentUser.CreateSubKey(Key, true);
        if (key == null || Get(key) != expected)
            return false;
        if (next == null)
            key.DeleteValue(Name, false);
        else
            key.SetValue(Name, next, RegistryValueKind.String);
        return Get(key) == next;
    }
}

internal enum StartupState
{
    Off, Enabled, OtherPath, Conflict, Unavailable
}
internal readonly record struct StartupSnapshot(StartupState State, string? Command);

internal sealed class StartupRegistration
{
    private const string Suffix = "\" --startup";
    private readonly IStartupSlot slot;
    private readonly string? desired;
    public bool Supported => desired != null;
    public bool TooLong
    {
        get;
    }

    public StartupRegistration(IStartupSlot slot, string? file)
    {
        this.slot = slot;
        if (!ValidPath(file))
            return;
        string command = "\"" + file + Suffix;
        // https://learn.microsoft.com/windows/win32/setupapi/run-and-runonce-registry-keys
        TooLong = command.Length > 260;
        if (!TooLong)
            desired = command;
    }

    private static bool ValidPath(string? file) =>
        file is { Length: >= 4 } && char.IsAsciiLetter(file[0]) && file[1] == ':' && file[2] == '\\' &&
        !file.AsSpan(2).Contains(':') && !file.Contains('"') && !file.Contains('/') && !file.Any(char.IsControl) &&
        Path.GetFileName(file).Equals("CodexUsageMonitor.exe", StringComparison.OrdinalIgnoreCase);

    private static bool Owned(string value) =>
        value.Length > Suffix.Length + 1 && value[0] == '"' &&
        value.EndsWith(Suffix, StringComparison.Ordinal) && ValidPath(value[1..^Suffix.Length]);

    private static bool AccessFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or SecurityException or ArgumentException
            or NotSupportedException or InvalidOperationException;

    public StartupSnapshot Read()
    {
        try
        {
            string? command = slot.Read();
            StartupState state = command == null ? StartupState.Off :
                !Owned(command) ? StartupState.Conflict :
                command.Equals(desired, StringComparison.OrdinalIgnoreCase) ? StartupState.Enabled : StartupState.OtherPath;
            return new(state, command);
        }
        catch (Exception e) when (AccessFailure(e))
        {
            return new(StartupState.Unavailable, null);
        }
    }

    public bool Change(StartupSnapshot displayed, bool enable)
    {
        if (displayed.State is StartupState.Conflict or StartupState.Unavailable ||
            (enable && desired == null) || displayed != Read())
            return false;
        if (displayed.State == (enable ? StartupState.Enabled : StartupState.Off))
            return true;
        try
        {
            return slot.Replace(displayed.Command, enable ? desired : null);
        }
        catch (Exception e) when (AccessFailure(e))
        {
            return false;
        }
    }
}

public partial class Dashboard
{
    private FrameworkElement StartupSettingRow()
    {
        string label = T("登录 Windows 时启动", "Start at sign-in");
        if (IsSample || preview != null)
        {
            var sample = Toggle(label, false, _ => { });
            sample.IsEnabled = false;
            return Setting(label, T("演示模式不会读取或更改 Windows 启动项。",
                "Demo mode does not read or change Windows startup settings."), sample);
        }

        var registration = new StartupRegistration(new WindowsStartupSlot(), Environment.ProcessPath);
        var host = new Border();
        StartupSnapshot? shown = null;
        void Draw(bool force = false, bool failed = false)
        {
            var current = registration.Read();
            if (current == shown && !force)
                return;
            shown = current;
            bool registered = current.State is StartupState.Enabled or StartupState.OtherPath;
            bool repairable = current.State == StartupState.OtherPath && registration.Supported;
            string hint = current.State switch
            {
                StartupState.Conflict => T("同名启动项由其他程序使用，已保留。", "A different command uses this name. Its entry was left untouched."),
                StartupState.Unavailable => T("无法读取启动项，请检查系统权限。", "Cannot read the startup setting. Check Windows permissions."),
                StartupState.OtherPath when repairable => T("启动项指向另一位置。可以修复路径或关闭。", "An older path is registered. Update it or turn startup off."),
                _ when registration.TooLong => T("程序路径过长，请移至较短的目录。", "Move the app to a shorter path to enable startup."),
                _ when !registration.Supported => T("请运行本机安装目录中的 CodexUsageMonitor.exe。", "Run CodexUsageMonitor.exe from a local folder."),
                StartupState.Enabled => T("已为当前用户注册。若未启动，请检查 Windows 启动应用设置。", "Registered for this user. Check Startup Apps in Windows if it does not run."),
                _ => T("仅对当前 Windows 用户生效。", "Applies only to the current Windows user.")
            };
            if (failed)
                hint = T("更改未生效，请检查权限或重新打开此页。", "Change failed. Check permissions or reopen settings.");

            void Apply(bool enable)
            {
                bool ok = registration.Change(current, enable);
                Draw(true, !ok);
                if (ok)
                    Notify(enable ? T("已启用登录启动", "Startup enabled") : T("已关闭登录启动", "Startup disabled"));
            }
            var toggle = Toggle(label, registered, Apply);
            toggle.IsEnabled = registered || current.State == StartupState.Off && registration.Supported;
            FrameworkElement controls = toggle;
            if (repairable)
            {
                var repair = ActionButton(T("修复路径", "Update path"), () => Apply(true));
                controls = Row(Pad(repair, 0, 0, 12), toggle);
            }
            bool focus = host.IsKeyboardFocusWithin;
            host.Child = Setting(label, hint, controls);
            if (focus)
                toggle.Focus();
        }
        void OnFocus(object? sender, EventArgs args) => Draw();
        host.Loaded += (_, _) => { Activated += OnFocus; Draw(); };
        host.Unloaded += (_, _) => Activated -= OnFocus;
        Draw();
        return host;
    }

    private bool ClearStartupPreference()
    {
        if (IsSample || preview != null)
            return true;
        var registration = new StartupRegistration(new WindowsStartupSlot(), Environment.ProcessPath);
        var current = registration.Read();
        if (current.State is StartupState.Conflict or StartupState.Off)
            return true;
        return registration.Change(current, false);
    }
}
