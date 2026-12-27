using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DeskLink;

internal sealed class StartupRegistration(RegistryKey user, string executable)
{
    private const string Name = "DeskLink";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approval = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    internal static bool Matches(object? value, string path) =>
        value is string command && (command.Trim().Equals(path, StringComparison.OrdinalIgnoreCase) ||
            command.Trim().Equals($"\"{path}\"", StringComparison.OrdinalIgnoreCase));

    // Windows can disable a Run entry without removing it. Leave that override to Windows.
    internal static bool DisabledByWindows(object? approval) =>
        approval is byte[] bytes && bytes is [3 or 7, 0, 0, 0, ..];

    [SupportedOSPlatform("windows")]
    private bool IsDisabledByWindows()
    {
        using var approval = user.OpenSubKey(Approval);
        return DisabledByWindows(approval?.GetValue(Name));
    }

    [SupportedOSPlatform("windows")]
    internal bool IsEnabled()
    {
        using var run = user.OpenSubKey(Run);
        return Matches(run?.GetValue(Name), executable) && !IsDisabledByWindows();
    }

    [SupportedOSPlatform("windows")]
    internal void SetEnabled(bool enabled)
    {
        using var run = enabled ? user.CreateSubKey(Run) : user.OpenSubKey(Run, writable: true);
        if (run == null) return;
        // Recheck ownership in case the entry changed while the dialog was open.
        var existing = run.GetValue(Name);
        if (existing != null && !Matches(existing, executable))
            throw new InvalidOperationException(Strings.StartupConflict);
        if (!enabled)
        {
            run.DeleteValue(Name, throwOnMissingValue: false);
            return;
        }

        var command = $"\"{executable}\"";
        if (command.Length > 260) throw new InvalidOperationException(Strings.StartupPathTooLong);
        var disabled = IsDisabledByWindows();
        // Windows only lists the app in Startup settings if it has a Run entry.
        if (existing == null) run.SetValue(Name, command, RegistryValueKind.String);
        if (disabled) throw new InvalidOperationException(Strings.StartupDisabledByWindows);
    }
}
