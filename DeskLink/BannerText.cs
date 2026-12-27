namespace DeskLink;

internal static class BannerText
{
    internal static string Format(string intent, int seconds, bool restoring = false)
    {
        // The one-second cooldown is independent of the remaining lease.
        if (restoring) return "1 秒后继续操作";

        // The banner already says 正在. Keep the original intent in the dialog.
        if (intent.Length > 2 && intent.StartsWith("正在", StringComparison.Ordinal))
            intent = intent[2..].TrimStart();

        int h = seconds / 3600, m = seconds / 60 % 60, s = seconds % 60;
        string hours = h > 0 ? $"{h}小时" : "";
        string minutes = m == 0 ? "" : s == 0 ? $"{m}分钟" : $"{m}分";
        string duration = s > 0 || seconds == 0 ? $"{hours}{minutes}{s}秒" : hours + minutes;
        return $"AI 助手正在操作电脑：{intent} · 还需 {duration}";
    }
}
