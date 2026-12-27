using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace DeskLink.Api;

public sealed class Settings
{
    public sealed class ValidationException(string message, string paramName) : ArgumentException(message, paramName) { }

    public IPAddress Address { get; }
    public int Port { get; }
    public string Token { get; }
    public bool AllowShell { get; init; } = true;
    public string Url => new UriBuilder("http", Address.ToString(), Port)
        .Uri.GetLeftPart(UriPartial.Authority);

    public Settings(string address, int port, string token)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.IsIPv4MappedToIPv6 ||
            ip.IsIPv6Multicast || ip.IsIPv6LinkLocal || ip.Equals(IPAddress.Broadcast) ||
            (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId != 0))
            throw new ValidationException("Enter an IPv4 or non-link-local IPv6 listening address.", nameof(address));
        if (port is < 1 or > 65535) throw new ValidationException("Port must be between 1 and 65535.", nameof(port));
        if (token is null || token.Length is < 32 or > 128 ||
            !token.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c)))
            throw new ValidationException("Use 32–128 letters, digits or - . _ ~ + / = for the token.", nameof(token));
        Address = ip;
        Port = port;
        Token = token;
    }

    public static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static IEnumerable<IPAddress> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(u => u.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork ||
            (a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal && a.ScopeId == 0))
        .Distinct();
}
