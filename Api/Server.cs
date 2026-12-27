using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DeskLink.Api;

public sealed class Server : IAsyncDisposable
{
    private const string LeaseHeader = "X-DeskLink-Lease";
    private const string RemainingHeader = "X-DeskLink-Remaining-Seconds";
    private sealed record AcquireBody(string Intent, int Seconds);
    private sealed record ExtendBody(int Seconds);
    private sealed record ShellBody(string Command, string? WorkingDirectory = null);
    private sealed record Grant(string LeaseId, int GrantedSeconds)
    {
        public bool Held => true;
        public int RemainingSeconds => GrantedSeconds;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false
    };
    private readonly WebApplication app;
    private readonly IDesktop desktop;
    private readonly ForegroundGate foreground;
    private readonly Guid streamSource = Guid.NewGuid();
    private readonly bool allowShell;
    private readonly byte[] credential;
    private readonly Lock sync = new();
    private CancellationTokenSource? access;

    public ForegroundGate Foreground => foreground;

    public Server(Settings settings, IDesktop desktop, ForegroundGate? foreground = null)
    {
        this.desktop = desktop;
        this.foreground = foreground ?? new ForegroundGate();
        allowShell = settings.AllowShell;
        credential = SHA256.HashData(Encoding.ASCII.GetBytes(settings.Token));

        // Only the explicit listener below is allowed. Ignore appsettings, URL and Kestrel environment variables.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 65536;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            options.Listen(settings.Address, settings.Port, listen =>
            {
                listen.Protocols = HttpProtocols.Http1;
            });
        });
        app = builder.Build();
        app.Run(Handle);
    }

    public Task StartAsync() => app.StartAsync();

    public void Resume()
    {
        lock (sync) access ??= new CancellationTokenSource();
    }

    public void Pause()
    {
        CancellationTokenSource? current;
        lock (sync) { current = access; access = null; }
        current?.Cancel();
        foreground.Reset();
    }

    private bool Authorized(HttpRequest request)
    {
        var values = request.Headers.Authorization;
        if (values.Count != 1 || values[0] is not { } header ||
            !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        return CryptographicOperations.FixedTimeEquals(credential,
            SHA256.HashData(Encoding.UTF8.GetBytes(header[7..])));
    }

    private async Task StreamForeground(HttpResponse response, ForegroundGate.Watch watch, Grant grant)
    {
        // Pause ends the watch via Reset. Keep the connection available to
        // deliver its terminal event unless the client itself disconnects.
        var cancel = response.HttpContext.RequestAborted;
        try
        {
            response.ContentType = "text/event-stream";
            // The same client can receive events on different connections in reverse order.
            await response.WriteAsync($"event: acquired\nid: {streamSource:N}:{watch.Generation}\ndata: {JsonSerializer.Serialize(grant, Json)}\n\n", cancel);
            await response.Body.FlushAsync(cancel);
            var (name, takeover) = await watch.End.Task.WaitAsync(cancel);
            var data = JsonSerializer.Serialize(new { reason = takeover?.Reason, comment = takeover?.Comment }, Json);
            await response.WriteAsync($"event: {name}\ndata: {data}\n\n", cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        finally
        {
            if (!watch.End.Task.IsCompleted) await foreground.DisconnectedAsync(watch);
        }
    }

    private static string? LeaseId(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(LeaseHeader, out var values)) return null;
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Contains(','))
            throw ApiError.Bad("Supply a single lease ID.");
        return values[0];
    }

    private static async Task<T> ReadBody<T>(HttpRequest request, CancellationToken cancel)
    {
        if (!request.HasJsonContentType()) throw new ApiError(415, "Use application/json.");
        return await JsonSerializer.DeserializeAsync<T>(request.Body, Json, cancel)
            ?? throw ApiError.Bad("Expected a JSON object.");
    }

    private async Task Acquire(HttpContext context, ForegroundGate.Snapshot start, string? leaseId,
        bool tryOnly, CancellationTokenSource timeout)
    {
        var request = context.Request;
        var response = context.Response;
        var cancel = timeout.Token;
        var body = await ReadBody<AcquireBody>(request, cancel);
        string intent = BannerIntent(body.Intent);
        bool streaming = request.GetTypedHeaders().Accept?.Any(media =>
            media.MediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) &&
            media.Quality is null or > 0) == true;
        var watch = streaming ? new ForegroundGate.Watch() : null;
        // The caller controls how long to wait. Only body parsing uses the
        // ordinary request deadline. Disconnect and Pause still cancel admission.
        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        var (id, remainingSeconds) = await foreground.AcquireAsync(intent, body.Seconds, watch, cancel, leaseId, tryOnly, start);
        if (id == null)
        {
            await response.WriteAsJsonAsync(new { held = false, remainingSeconds }, Json, cancel);
            return;
        }
        var grant = new Grant(id, remainingSeconds);
        if (watch != null)
            await StreamForeground(response, watch, grant);
        else
            await response.WriteAsJsonAsync(grant, Json, cancel);
    }

    private static string BannerIntent(string? text)
    {
        // JSON Schema maxLength counts Unicode code points, including emoji.
        if (text == null || text.EnumerateRunes().Count() > 120 ||
            text.All(c => char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) ||
            text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw ApiError.Bad("intent must be one nonempty line of up to 120 characters.");
        return text.Trim();
    }

    private async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        CancellationToken active = default;
        string? leaseId = null;
        var path = request.Path.Value;
        bool gui = path != null && (path.StartsWith("/v1/user32/", StringComparison.Ordinal) ||
            path.StartsWith("/v1/uia/", StringComparison.Ordinal) || path.StartsWith("/v1/wgc/", StringComparison.Ordinal));
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        try
        {
            if (!Authorized(request))
            {
                response.Headers.WWWAuthenticate = "Bearer";
                throw new ApiError(401, "A valid Bearer token is required.");
            }
            if (request.Headers.ContainsKey("Origin") || request.Headers.ContainsKey("Sec-Fetch-Site"))
                throw new ApiError(403, "Browser requests are disabled.");
            CancellationTokenSource timeout;
            lock (sync)
            {
                active = access?.Token ?? throw new ApiError(503, "Desktop access is paused.");
                timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, active);
            }
            using var _ = timeout;
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var cancel = timeout.Token;

            if (request.Method == "GET" && path == "/v1/openapi.json")
            {
                if (request.Query.Count != 0) throw ApiError.Bad("Unexpected query parameter.");
                response.ContentType = "application/json";
                using var spec = typeof(Server).Assembly.GetManifestResourceStream("openapi.json")!;
                await spec.CopyToAsync(response.Body, cancel);
                return;
            }
            var start = foreground.Capture();
            if (path is "/v1/foreground" or "/v1/foreground/acquire" or "/v1/foreground/try_acquire"
                or "/v1/foreground/extend" or "/v1/foreground/release")
            {
                if (request.Query.Count != 0) throw ApiError.Bad("Unexpected query parameter.");
                leaseId = LeaseId(request);
                if (request.Method == "POST" && path is "/v1/foreground/acquire" or "/v1/foreground/try_acquire")
                {
                    await Acquire(context, start, leaseId, path == "/v1/foreground/try_acquire", timeout);
                    return;
                }
                object fgResult = (request.Method, path) switch
                {
                    ("GET", "/v1/foreground") => await foreground.StatusAsync(cancel, leaseId),
                    ("POST", "/v1/foreground/release") => await foreground.ReleaseAsync(leaseId, cancel),
                    ("POST", "/v1/foreground/extend") => new
                    {
                        held = true,
                        remainingSeconds = foreground.Extend(leaseId, (await ReadBody<ExtendBody>(request, cancel)).Seconds, cancel)
                    },
                    _ => throw ApiError.Missing("Unknown method or path.")
                };
                await response.WriteAsJsonAsync(fgResult, Json, cancel);
                return;
            }
            if (path is "/v1/powershell" or "/v1/cmd" or "/v1/pwsh" or "/v1/fs" && !allowShell)
                throw new ApiError(403, "Shell and file access is disabled in DeskLink settings.");
            if (request.Method == "PUT" && path == "/v1/fs")
            {
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } limitFeature)
                    limitFeature.MaxRequestBodySize = null;
            }

            if (gui) leaseId = LeaseId(request);
            var command = await Parse(request, cancel);
            if (command is RunShellCommand)
            {
                // No server-side timeout for shell: canceled on client disconnect (RequestAborted) or tray Pause.
                using var shellCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, active);
                var shellCancel = shellCts.Token;
                shellCancel.ThrowIfCancellationRequested();
                var shellResult = await desktop.ExecuteAsync(command, shellCancel).WaitAsync(shellCancel);
                shellCancel.ThrowIfCancellationRequested();
                await response.WriteAsJsonAsync(shellResult, Json, shellCancel);
                return;
            }
            if (command is ReadFileCommand or WriteFileCommand)
            {
                // Streamed file transfer with no size cap and no arbitrary server-side timeout;
                // canceled immediately on client disconnect (RequestAborted) or tray Pause.
                using var fsCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, active);
                var fsCancel = fsCts.Token;
                fsCancel.ThrowIfCancellationRequested();
                var fsResult = await desktop.ExecuteAsync(command, fsCancel).WaitAsync(fsCancel);
                fsCancel.ThrowIfCancellationRequested();
                if (fsResult is StreamResult streamRes)
                {
                    await using (streamRes)
                    {
                        response.ContentType = streamRes.ContentType;
                        if (streamRes.ContentLength is long len) response.ContentLength = len;
                        await streamRes.Stream.CopyToAsync(response.Body, 65536, fsCancel);
                    }
                }
                else if (fsResult is BinaryResult bin)
                {
                    response.ContentType = bin.ContentType;
                    response.ContentLength = bin.Data.Length;
                    await response.Body.WriteAsync(bin.Data, fsCancel);
                }
                else await response.WriteAsJsonAsync(fsResult, Json, fsCancel);
                return;
            }

            // The request deadline includes time spent waiting for the user.
            // Expiring one request does not release the foreground session.
            var result = await foreground.ExecuteAsync(desktop, command, leaseId, cancel, start);
            var remaining = ReportRemaining();
            if (result is byte[] png)
            {
                response.ContentType = "image/png";
                response.ContentLength = png.Length;
                await response.Body.WriteAsync(png, cancel);
            }
            else
            {
                var json = JsonSerializer.SerializeToNode(result, Json)!.AsObject();
                json["remainingSeconds"] = remaining;
                await response.WriteAsJsonAsync(json, Json, cancel);
            }
        }
        catch (Exception ex) when (!response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            var error = ex switch
            {
                ApiError e => e,
                Microsoft.AspNetCore.Http.BadHttpRequestException e => new ApiError(e.StatusCode, "Invalid HTTP request or body too large."),
                JsonException => ApiError.Bad("Invalid JSON body, missing fields or unexpected properties."),
                OperationCanceledException when active.IsCancellationRequested => new ApiError(503, "Desktop access is paused."),
                OperationCanceledException => new ApiError(503, "The operation timed out. Check desktop state before retrying."),
                _ => new ApiError(500, "The desktop operation failed.")
            };
            response.StatusCode = error.Status;
            object payload = error.Code != null && error.Reason != null
                ? new { error = error.Message, code = error.Code, reason = error.Reason, comment = error.Comment }
                : error.Code != null
                    ? new { error = error.Message, code = error.Code }
                    : new { error = error.Message };
            if (gui)
            {
                var json = JsonSerializer.SerializeToNode(payload, Json)!.AsObject();
                json["remainingSeconds"] = ReportRemaining();
                payload = json;
            }
            await response.WriteAsJsonAsync(payload, Json);
        }

        int ReportRemaining()
        {
            // Early rejections must not expose another client's lease balance.
            int remaining = leaseId == null ? 0 : foreground.RemainingSeconds(leaseId);
            response.Headers[RemainingHeader] = remaining.ToString(CultureInfo.InvariantCulture);
            return remaining;
        }
    }

    private static async Task<Command> Parse(HttpRequest request, CancellationToken cancel)
    {
        string? Query(string key)
        {
            if (!request.Query.TryGetValue(key, out var v)) return null;
            if (v.Count != 1 || string.IsNullOrWhiteSpace(v[0])) throw ApiError.Bad($"Invalid {key}.");
            return v[0];
        }
        int? Number(string key) => Query(key) is not { } s ? null :
            int.TryParse(s, out var n) ? n : throw ApiError.Bad($"Invalid {key}.");
        bool? Bool(string key) => Query(key) is not { } s ? null :
            bool.TryParse(s, out var b) ? b : throw ApiError.Bad($"Invalid {key}.");
        long? WindowId() => Query("window") is not { } s ? null :
            long.TryParse(s, out var n) && n != 0 ? n : throw ApiError.Bad("Invalid window.");
        void Only(params string[] names)
        {
            if (request.Query.Keys.Except(names, StringComparer.OrdinalIgnoreCase).Any())
                throw ApiError.Bad("Unexpected query parameter.");
        }
        async Task<T> Body<T>()
        {
            Only();
            return await ReadBody<T>(request, cancel);
        }
        async Task<RunShellCommand> ShellCommand(string shell)
        {
            var body = await Body<ShellBody>();
            if (string.IsNullOrWhiteSpace(body.Command) || body.Command.Length > 8192)
                throw ApiError.Bad("Command must be 1–8192 characters.");
            if (body.WorkingDirectory != null &&
                (string.IsNullOrWhiteSpace(body.WorkingDirectory) || body.WorkingDirectory.Length > 1024))
                throw ApiError.Bad("Invalid workingDirectory.");
            return new RunShellCommand(shell, body.Command, body.WorkingDirectory);
        }

        switch (request.Method, request.Path.Value)
        {
            case ("POST", "/v1/powershell"): return await ShellCommand("powershell");
            case ("POST", "/v1/cmd"): return await ShellCommand("cmd");
            case ("POST", "/v1/pwsh"): return await ShellCommand("pwsh");
            case ("GET", "/v1/fs"):
                Only("path");
                var readPath = Query("path") ?? throw ApiError.Bad("Missing path.");
                if (readPath.Length > 1024) throw ApiError.Bad("Path too long.");
                return new ReadFileCommand(readPath);
            case ("PUT", "/v1/fs"):
                Only("path");
                var writePath = Query("path") ?? throw ApiError.Bad("Missing path.");
                if (writePath.Length > 1024) throw ApiError.Bad("Path too long.");
                return new WriteFileCommand(writePath, request.Body);
            case ("GET", "/v1/user32/windows"): Only(); return new ListWindows();
            case ("POST", "/v1/user32/windows/action"): return await Body<WindowAction>();
            case ("GET", "/v1/user32/displays"): Only(); return new Displays();
            case ("POST", "/v1/user32/input/text"): return await Body<TypeText>();
            case ("POST", "/v1/user32/input/keys"): return await Body<KeyChord>();
            case ("POST", "/v1/user32/input/mouse"): return await Body<Mouse>();
            case ("GET", "/v1/wgc/screenshot"):
                Only("window", "display", "foreground", "cursor");
                var shot = new Screenshot(Number("display"), WindowId(), Bool("foreground") ?? false, Bool("cursor") ?? true);
                var targets = (shot.Display != null ? 1 : 0) + (shot.Window != null ? 1 : 0) + (shot.Foreground ? 1 : 0);
                if (shot.Display < 0 || targets > 1)
                    throw ApiError.Bad("Specify at most one of display, window, or foreground=true.");
                return shot;
            case ("GET", "/v1/uia/tree"):
                Only("window", "element", "depth", "limit");
                var tree = new Tree(WindowId(), Query("element"), Number("depth") ?? 5, Number("limit") ?? 250);
                if (tree.Depth is < 0 or > 15 || tree.Limit is < 1 or > 1000 ||
                    (tree.Window != null && tree.Element != null))
                    throw ApiError.Bad("Use one root, depth 0–15 and limit 1–1000.");
                return tree;
            case ("GET", "/v1/uia/point"):
                Only("x", "y");
                return new AtPoint(Number("x") ?? throw ApiError.Bad("Missing x."),
                    Number("y") ?? throw ApiError.Bad("Missing y."));
            case ("GET", "/v1/uia/focused"): Only(); return new Focused();
            case ("POST", "/v1/uia/action"): return await Body<UiAction>();
            default: throw ApiError.Missing("Unknown method or path.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Pause();
        try { await app.StopAsync(TimeSpan.FromSeconds(2)); }
        finally { await app.DisposeAsync(); }
    }
}
