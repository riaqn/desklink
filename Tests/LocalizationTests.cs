using System.Collections;
using System.Globalization;
using System.Text;
using DeskLink;
using DeskLink.Api;

internal static class LocalizationTests
{
    public static void Run(Action<bool, string> check)
    {
        // Check the Chinese satellite directly so English fallback cannot hide missing translations.
        var english = Strings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        var chinese = Strings.ResourceManager.GetResourceSet(CultureInfo.GetCultureInfo("zh"), true, false)!;
        foreach (DictionaryEntry entry in english)
        {
            string key = (string)entry.Key;
            check(chinese.GetString(key) is { } text &&
                CompositeFormat.Parse(text).MinimumArgumentCount == CompositeFormat.Parse((string)entry.Value!).MinimumArgumentCount,
                $"Chinese resource and format arguments for {key}");
        }

        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            foreach (var (seconds, time) in new[]
            {
                (0, "0秒"), (1, "1秒"), (60, "1分钟"), (330, "5分30秒"), (3599, "59分59秒"),
                (3600, "1小时"), (3605, "1小时5秒"), (3720, "1小时2分钟"), (3723, "1小时2分3秒"),
                (86400, "24小时"), (int.MaxValue, "596523小时14分7秒")
            })
                check(BannerText.Format(new("Atlas", "检查打印机"), seconds) == $"Atlas 正在操作电脑：检查打印机 · 还需 {time}",
                    $"Chinese countdown {time}");
            check(BannerText.Format(new("助手甲", "正在 检查打印机"), 330) == "助手甲 正在操作电脑：检查打印机 · 还需 5分30秒",
                "Chinese banner uses the supplied name and avoids repeating 正在");
            check(BannerText.Format(new("Atlas", "检查打印机"), 330, restoring: true) == "1 秒后继续操作",
                "Chinese cooldown is independent of the lease");
            check(Strings.SettingsMenu == "设置…" && Strings.Exit == "退出" && Strings.ContinueButton == "让 AI 继续操作",
                "Chinese tray and interruption dialog");
            CheckTrayTooltip(check, "正在监听", "离线");
            check(Strings.StartAtSignIn == "登录时自动启动 DeskLink" && Strings.Apply == "应用",
                "Chinese startup setting and apply button");
            check(Strings.RegenerateAndCopy == "重新生成并复制" && Strings.RestartToApply == "重启并应用更改",
                "Chinese settings actions");
            CheckValidation(check);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-TW");
            check(Strings.TakeOverButton == "停止 AI 操作并接管电脑", "regional Chinese falls back to zh");

            // qaa is a private-use language code with no DeskLink translation.
            foreach (var language in new[] { "en-US", "qaa", "" })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                check(Strings.SettingsMenu == "Settings…" && Strings.Exit == "Exit" && Strings.ContinueButton == "Let AI continue",
                    $"English UI for '{language}'");
                check(BannerText.Format(new("Atlas", "Check printer"), 3723) == "Atlas is using this PC · Check printer · 1h 2m 3s left",
                    $"English countdown for '{language}'");
            }
            check(BannerText.Format(new("R&D {2}", "正在检查 {0}"), 5) == "R&D {2} is using this PC · 正在检查 {0} · 5s left",
                "English UI preserves the name and intent literally");
            check(BannerText.Format(new("Atlas", "Check"), 120, restoring: true) == "Resuming in 1 second",
                "English cooldown is independent of the lease");
            CheckTrayTooltip(check, "Listening", "Offline");
            check(Strings.StartAtSignIn == "Start DeskLink when I sign in" && Strings.Apply == "Apply",
                "English startup setting and apply button");
            check(Strings.RegenerateAndCopy == "Regenerate and copy" && Strings.RestartToApply == "Restart to apply changes",
                "English settings actions");
            CheckValidation(check);
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    private static void CheckTrayTooltip(Action<bool, string> check, string listening, string offline)
    {
        var local = new Settings("127.0.0.1", 47831, Settings.GenerateToken());
        check(string.Format(Strings.TrayStatus, Strings.Listening, local.Url) == $"DeskLink · {listening} · http://127.0.0.1:47831",
            $"Tray tooltip shows {listening} and the full URL");
        const string address = "2001:db80:1234:5678:9abc:def0:1234:5678";
        var ipv6 = new Settings(address, 65535, local.Token);
        var tooltip = string.Format(Strings.TrayStatus, Strings.Offline, ipv6.Url);
        check(tooltip == $"DeskLink · {offline} · http://[{address}]:65535" && tooltip.Length <= 127,
            $"Tray tooltip fits {offline} and the full IPv6 URL");
    }

    private static void CheckValidation(Action<bool, string> check)
    {
        var token = Settings.GenerateToken();
        foreach (var (ip, port, secret, message) in new[]
        {
            ("invalid", 80, token, Strings.InvalidAddress),
            ("127.0.0.1", 0, token, Strings.InvalidPort),
            ("127.0.0.1", 80, "short", Strings.InvalidToken)
        })
        {
            try { _ = new Settings(ip, port, secret); throw new Exception("Expected invalid settings"); }
            catch (Settings.ValidationException e)
            {
                check(UiErrors.Describe(e) == message, $"localized {e.ParamName} error");
            }
        }
        var unrelated = new ArgumentException("Unrelated startup error", "address");
        check(UiErrors.Describe(new InvalidOperationException("Startup failed", unrelated)) == unrelated.Message,
            "unrelated errors with matching parameter names keep their original details");
    }
}
