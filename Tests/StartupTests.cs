using DeskLink;
using Microsoft.Win32;

internal static class StartupTests
{
    private const string Exe = @"C:\Program Files\桌面\DeskLink.exe";

    internal static void Run(Action<bool, string> check)
    {
        check(StartupRegistration.Matches(Exe, Exe) && StartupRegistration.Matches($" \"{Exe.ToUpperInvariant()}\" ", Exe),
            "startup recognizes the exact executable with or without quotes");
        check(!StartupRegistration.Matches(null, Exe) && !StartupRegistration.Matches(123, Exe) &&
            !StartupRegistration.Matches(Exe + ".old", Exe) && !StartupRegistration.Matches($"\"{Exe}\" /other", Exe),
            "missing, malformed and unrelated startup commands do not match");
        check(!StartupRegistration.DisabledByWindows(null) &&
            !StartupRegistration.DisabledByWindows(new byte[] { 2, 0, 0, 0 }) &&
            StartupRegistration.DisabledByWindows(new byte[] { 3, 0, 0, 0 }) &&
            StartupRegistration.DisabledByWindows(new byte[] { 7, 0, 0, 0 }),
            "Windows startup overrides are recognized separately from the command");
        if (OperatingSystem.IsWindows()) CheckRegistry(check);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CheckRegistry(Action<bool, string> check)
    {
        // Keep every key, including the simulated Run key, inside a disposable test tree.
        var scratch = $@"Software\DeskLink.Tests.{Guid.NewGuid():N}";
        const string version = @"Software\Microsoft\Windows\CurrentVersion";
        using var user = Registry.CurrentUser.CreateSubKey(scratch);
        try
        {
            var startup = new StartupRegistration(user, Exe);
            check(!startup.IsEnabled() && user.SubKeyCount == 0, "reading startup is side-effect free and defaults to off");
            startup.SetEnabled(true);
            using var run = user.OpenSubKey(version + @"\Run", writable: true)!;
            check(startup.IsEnabled() && run.GetValue("DeskLink") as string == $"\"{Exe}\"" &&
                run.GetValueKind("DeskLink") == RegistryValueKind.String, "startup stores the quoted path in REG_SZ");
            run.SetValue("Other", "unrelated");
            startup.SetEnabled(false);
            check(!startup.IsEnabled() && run.GetValue("DeskLink") == null && run.GetValue("Other") as string == "unrelated",
                "disabling startup removes only DeskLink");
            run.SetValue("DeskLink", "something else");
            foreach (var enable in new[] { false, true })
            {
                try { startup.SetEnabled(enable); throw new Exception("Expected a conflicting startup command"); }
                catch (InvalidOperationException e) when (e.Message == Strings.StartupConflict) { }
                check(run.GetValue("DeskLink") as string == "something else", "preserve a changed startup command");
            }
            run.SetValue("DeskLink", Exe);
            using var approval = user.CreateSubKey(version + @"\Explorer\StartupApproved\Run");
            approval.SetValue("DeskLink", new byte[] { 3, 0, 0, 0 });
            check(!startup.IsEnabled(), "disabling DeskLink in Windows overrides its startup command");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(scratch); }
    }
}
