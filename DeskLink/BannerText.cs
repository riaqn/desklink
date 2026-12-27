using DeskLink.Api;

namespace DeskLink;

internal static class BannerText
{
    internal static string Format(ForegroundTask task, int seconds, bool restoring = false)
    {
        // The one-second cooldown is independent of the remaining lease.
        if (restoring) return Strings.ResumeBanner;

        // The dialog always shows the original intent.
        var intent = task.Intent;
        var prefix = Strings.RedundantTaskPrefix;
        if (prefix.Length > 0 && intent.Length > prefix.Length && intent.StartsWith(prefix, StringComparison.Ordinal))
            intent = intent[prefix.Length..].TrimStart();

        int h = seconds / 3600, m = seconds / 60 % 60, s = seconds % 60;
        var parts = new List<string>(3);
        if (h > 0) parts.Add(string.Format(Strings.Hours, h));
        if (m > 0) parts.Add(string.Format(s == 0 ? Strings.Minutes : Strings.MinutesBeforeSeconds, m));
        if (s > 0 || seconds == 0) parts.Add(string.Format(Strings.Seconds, s));
        return string.Format(Strings.TaskBanner, task.Name, intent, string.Join(Strings.TimeSeparator, parts));
    }
}
