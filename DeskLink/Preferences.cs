using System.Security.Cryptography;
using System.Text.Json;
using DeskLink.Api;

namespace DeskLink;

internal sealed record Preferences(string Address, int Port, string Token)
{
    public bool AllowShell { get; init; } = true;
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLink");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "settings.bin");
    internal Settings Validate() => new(Address, Port, Token) { AllowShell = AllowShell };
    internal static Preferences Default() => new("127.0.0.1", 47831, Settings.GenerateToken());

    internal static Preferences Load()
    {
        if (!File.Exists(FilePath)) return Default();
        var json = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
        try
        {
            var result = JsonSerializer.Deserialize<Preferences>(json) ?? throw new InvalidDataException();
            result.Validate();
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    internal void Save()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this);
        var tmp = Path.Combine(DirectoryPath, Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllBytes(tmp, ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser));
            File.Move(tmp, FilePath, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    internal static Preferences Prepare(Settings settings) =>
        new(settings.Address.ToString(), settings.Port, settings.Token) { AllowShell = settings.AllowShell };

    public override string ToString() => $"{Address} port {Port}";
}
