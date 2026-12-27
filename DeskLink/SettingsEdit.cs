using System.Net;
using DeskLink.Api;

namespace DeskLink;

internal sealed class SettingsEdit(Settings current)
{
    private string? replacement;

    internal void RegenerateAndCopy(Action<string> copy)
    {
        var next = Settings.GenerateToken();
        copy(next);
        // Only stage a token the user successfully copied.
        replacement = next;
    }

    internal bool HasChanges(string address, string port, bool allowShell) =>
        replacement != null || allowShell != current.AllowShell ||
        !int.TryParse(port, out var number) || number != current.Port ||
        !IPAddress.TryParse(address.Trim(), out var ip) || !current.Address.Equals(ip);

    internal Settings Build(string address, int port, bool allowShell) =>
        new(address.Trim(), port, replacement ?? current.Token) { AllowShell = allowShell };
}
