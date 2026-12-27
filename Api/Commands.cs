namespace DeskLink.Api;

public sealed class ApiError(int status, string message, string? code = null, string? reason = null, string? comment = null) : Exception(message)
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
    public string? Reason { get; } = reason;
    public string? Comment { get; } = comment;
    public static ApiError Bad(string message) => new(400, message);
    public static ApiError Missing(string message) => new(404, message);
    public static ApiError Conflict(string message, string? code = null, string? reason = null) => new(409, message, code, reason);
}

public abstract record Command;
public sealed record ListWindows : Command;
public sealed record RunShellCommand(string Command, string? WorkingDirectory = null) : Command
{
    public string Shell => "powershell";
}
public sealed record ReadFileCommand(string Path) : Command;
public sealed record WriteFileCommand(string Path, Stream Body) : Command;
public sealed record BinaryResult(string ContentType, byte[] Data);
public sealed record StreamResult(string ContentType, Stream Stream, long? ContentLength = null) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}
public sealed record Displays : Command;
public sealed record Screenshot(int? Display, long? Window, bool Foreground = false, bool Cursor = true) : Command;
public sealed record Tree(long? Window, string? Element, int Depth, int Limit) : Command;
public sealed record AtPoint(int X, int Y) : Command;
public sealed record Focused : Command;
public sealed record UiAction(string Element, string Action, string? Value = null,
    double? Horizontal = null, double? Vertical = null) : Command;
public sealed record WindowAction(long Window, string Action, int? X = null, int? Y = null,
    int? Width = null, int? Height = null) : Command;
public sealed record TypeText(string Text) : Command;
public sealed record KeyChord(string[] Keys) : Command;
public sealed record Mouse(string Action, int X, int Y, string? Button = null,
    int? ToX = null, int? ToY = null, int? Delta = null, int? DurationMs = null) : Command;

public interface IDesktop
{
    Task<object> ExecuteAsync(Command command, CancellationToken cancel);
}
