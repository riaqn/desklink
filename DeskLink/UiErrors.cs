using DeskLink.Api;

namespace DeskLink;

internal static class UiErrors
{
    internal static string Describe(Exception error) => error.GetBaseException() switch
    {
        Settings.ValidationException { ParamName: "address" } => Strings.InvalidAddress,
        Settings.ValidationException { ParamName: "port" } => Strings.InvalidPort,
        Settings.ValidationException { ParamName: "token" } => Strings.InvalidToken,
        var other => other.Message
    };
}
