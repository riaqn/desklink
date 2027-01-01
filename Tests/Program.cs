using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.ServerSentEvents;
using System.Text.Json;
using DeskLink.Api;

var passed = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception($"Failed: {label}");
    Console.WriteLine($"PASS {label}");
    passed++;
}
static int FreePort()
{
    using var socket = new TcpListener(IPAddress.Loopback, 0);
    socket.Start();
    return ((IPEndPoint)socket.LocalEndpoint).Port;
}

async Task<SseItem<string>> Next(IAsyncEnumerator<SseItem<string>> events, string name)
{
    Check(await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)) &&
        events.Current.EventType == name, "SSE " + name);
    return events.Current;
}

LocalizationTests.Run(Check);
StartupTests.Run(Check);

{
    var original = new Settings("::1", 47831, Settings.GenerateToken());
    var edit = new DeskLink.SettingsEdit(original);
    bool Changed() => edit.HasChanges("::1", "47831", true);
    Check(!Changed() && !edit.HasChanges(" 0:0:0:0:0:0:0:1 ", "047831", true),
        "restart disabled for unchanged or equivalent settings");
    Check(edit.HasChanges("0.0.0.0", "47831", true) && edit.HasChanges("::1", "47832", true) &&
          edit.HasChanges("::1", "47831", false) && !Changed(),
        "address, port and permissions enable restart until reverted");
    Check(edit.Build("0.0.0.0", 47832, false).Token == original.Token, "ordinary edits preserve the active token");

    void FailCopy()
    {
        try { edit.RegenerateAndCopy(_ => throw new System.Runtime.InteropServices.ExternalException()); }
        catch (System.Runtime.InteropServices.ExternalException) { return; }
        throw new Exception("Expected clipboard failure");
    }
    FailCopy();
    Check(!Changed(), "a failed copy leaves restart disabled");
    string? copied = null;
    edit.RegenerateAndCopy(value => copied = value);
    Check(Changed() && copied != original.Token && edit.Build("::1", 47831, true).Token == copied,
        "regeneration stages the copied token without changing the running settings");
    var first = copied;
    edit.RegenerateAndCopy(value => copied = value);
    FailCopy();
    Check(first != copied && edit.Build("::1", 47831, true).Token == copied,
        "only the last successful copy is staged for restart");
    Check(!new DeskLink.SettingsEdit(original).HasChanges("::1", "47831", true),
        "discarding the dialog discards its pending token");
}

{
    var original = new Settings("127.0.0.1", FreePort(), Settings.GenerateToken());
    var replacement = new Settings("127.0.0.1", original.Port, Settings.GenerateToken());
    using var client = new HttpClient { BaseAddress = new Uri(original.Url), Timeout = TimeSpan.FromSeconds(5) };
    int Status(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/foreground");
        request.Headers.Authorization = new("Bearer", token);
        using var response = client.Send(request);
        return (int)response.StatusCode;
    }

    var local = new ForegroundGate();
    var saved = original;
    int attempts = 0;
    bool failSave = false;
    using var listener = new DeskLink.Listener(original, new TestDesktop(), local, next =>
    {
        attempts++;
        Check(Status(next.Token) == 503, "the replacement listener remains paused during save");
        if (failSave) throw new IOException("Save failed");
        saved = next;
    });
    bool Active(Settings expected, string rejected) =>
        listener.IsRunning && listener.Current.Url == expected.Url && listener.Current.Token == expected.Token &&
        saved.Token == expected.Token && Status(expected.Token) == 200 && Status(rejected) == 401;

    listener.Start();
    using var acquire = new HttpRequestMessage(HttpMethod.Post, "/v1/foreground/acquire")
    {
        Content = JsonContent.Create(new { name = "Assistant", intent = "Check settings", seconds = 60 })
    };
    acquire.Headers.Authorization = new("Bearer", original.Token);
    acquire.Headers.Accept.Add(new("text/event-stream"));
    using var stream = await client.SendAsync(acquire, HttpCompletionOption.ResponseHeadersRead);
    await using var events = SseParser.Create(await stream.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    var grant = JsonSerializer.Deserialize<JsonElement>((await Next(events, "acquired")).Data);
    var leaseId = grant.GetProperty("leaseId").GetString()!;
    listener.Apply(null);
    listener.Apply(new Settings("127.0.0.1", original.Port, original.Token));
    Check(attempts == 0 && local.RemainingSeconds(leaseId) > 0 && Active(original, replacement.Token),
        "cancel and unchanged settings preserve the lease and original token without saving");
    listener.Apply(replacement);
    await Next(events, "released");
    Check(attempts == 1 && local.RemainingSeconds(leaseId) == 0 && Active(replacement, original.Token),
        "restart releases the lease and accepts only the saved replacement token");

    var rejected = Settings.GenerateToken();
    failSave = true;
    try { listener.Apply(new Settings("127.0.0.1", original.Port, rejected)); throw new Exception("Expected save failure"); }
    catch (IOException) { }
    Check(attempts == 2 && Active(replacement, rejected), "failed save restores the last working listener and token");

    failSave = false;
    using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    occupied.Start();
    var unavailable = new Settings("127.0.0.1", ((IPEndPoint)occupied.LocalEndpoint).Port, rejected);
    try { listener.Apply(unavailable); throw new Exception("Expected bind failure"); }
    catch (Exception ex) when (ex is IOException or SocketException) { }
    Check(attempts == 2 && Active(replacement, rejected), "failed bind restores the saved listener without saving");
}

{
    var local = new ForegroundGate();
    var watch = new ForegroundGate.Watch();
    await local.AcquireAsync(new("助手", "检查"), 60, watch, default);
    var escape = new DeskLink.DialogEscape();
    var decision = local.Intervene(1, "keyboard")!;
    Check(!escape.Intercept(false, local, null) && !decision.IsFinished,
        "opening Escape is handled by normal interruption");
    Check(escape.Intercept(false, local, decision) && !decision.IsFinished,
        "held Escape is swallowed without takeover on repeat");
    Check(escape.Intercept(true, local, decision) && !decision.IsFinished,
        "releasing the opening Escape leaves the choice open");
    Check(escape.Intercept(false, local, decision) && decision.IsFinished,
        "fresh Escape takes over in the dialog regardless of focus");
    var notification = await watch.End.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(notification is ("preempted", { Reason: "keyboard", Comment: null }),
        "Escape sends a takeover without a draft");
    Check(!escape.Intercept(true, local, decision), "a finished decision cannot swallow Escape during teardown");

    var leaseId = (await local.AcquireAsync(new("助手", "检查"), 60, null, default)).LeaseId;
    var next = local.Intervene(2, "mouse")!;
    Check(!escape.Intercept(false, local, null) && !next.IsFinished, "Escape cannot take over during cooldown");
    local.Continue(next);
    var again = local.Intervene(2, "keyboard")!;
    Check(escape.Intercept(false, local, again) && !again.IsFinished,
        "Escape held across cooldown cannot take over the next dialog");
    await local.ReleaseAsync(leaseId, default);
}

{
    int resumes = 0;
    var keys = new DeskLink.InterventionKeys(() => resumes++);
    void InDialog(uint key, bool up) => keys.AllowKey(key, up, hasForeground: true);
    const uint enter = 13, ctrl = 162;
    InDialog(enter, up: true);
    keys.ObserveMouse(0x200, 0);
    keys.ObserveMouse(0x20A, 0);
    keys.RequestContinue();
    Check(resumes == 1, "orphan release, mouse motion and wheel do not delay Continue");
    keys = new(() => resumes++);
    InDialog(ctrl, up: false);
    InDialog(enter, up: false);
    keys.RequestContinue();
    InDialog(enter, up: false);
    InDialog(enter, up: true);
    Check(resumes == 1, "Continue waits for all held modifiers");
    InDialog(ctrl, up: true);
    Check(resumes == 2, "repeated key-downs need only one release");
    keys = new(() => resumes++);
    keys.ObserveMouse(0x201, 0);
    keys.ObserveMouse(0x20B, 2u << 16);
    InDialog(enter, up: false);
    keys.RequestContinue();
    InDialog(enter, up: true);
    keys.ObserveMouse(0x202, 0);
    keys.ObserveMouse(0x20C, 1u << 16);
    Check(resumes == 2, "keyboard Continue waits for the mouse buttons held on a shade");
    keys.ObserveMouse(0x20C, 2u << 16);
    Check(resumes == 3, "last button release completes Continue");

    keys = new(() => resumes++);
    Check(!keys.AllowKey(enter, false, false) && !keys.AllowKey(0x09, false, false),
        "before activation ordinary keys cannot type into the previous app");
    Check(keys.AllowKey(ctrl, false, true) && keys.AllowKey(ctrl, true, false),
        "release a modifier admitted while the dialog had focus");
    keys.RequestContinue();
    Check(resumes == 4, "an admitted modifier release clears the held key");
    static bool TakesOver(uint key) => DeskLink.InterventionKeys.TakesOver(key, hasForeground: true);
    Check(new uint[] { 0x5B, 0x5C, 0xA6, 0xAD, 0xB7 }.All(TakesOver),
        "Windows and browser/media keys request takeover");
    Check(!new uint[] { ctrl, enter, 0x12, 0xA4, 0xA5 }.Any(TakesOver),
        "typing a reason with modifiers including AltGr does not trigger takeover");
    Check(new uint[] { 0x12, 0xA4, 0xA5 }.All(key => DeskLink.InterventionKeys.TakesOver(key, hasForeground: false)),
        "before activation Alt takes over so the dialog cannot swallow Alt+Tab");
}

{
    nint app = 10, dialog = 20, other = 30;
    List<uint> calls = [];
    bool SetLock(uint code) { calls.Add(code); return true; }
    var focus = new DeskLink.InterventionFocus(app, SetLock);
    Check(!focus.Deactivate() && focus.Observe(app, dialog) && focus.CanClaim && calls.Count == 0,
        "WinForms deactivation before the dialog owns focus cannot dismiss it");
    Check(!focus.CanResume(app, dialog, false) && focus.CanResume(app, dialog, true),
        "the idle countdown can resume over an unchanged app if Windows declined activation");
    Check(focus.Observe(dialog, dialog) && focus.CanResume(dialog, dialog, false) && calls is [1],
        "the dialog requests the Windows foreground lock once on activation");
    Check(focus.Observe(0, dialog) && !focus.CanClaim && !focus.CanResume(0, dialog, true) &&
        focus.CanResume(dialog, dialog, true) && calls is [1],
        "a transient unknown foreground cannot authorize resume or release the lock");
    Check(focus.Deactivate() && calls is [1, 2], "losing foreground immediately gives control to the user");
    Check(!focus.Observe(dialog, dialog) && !focus.CanClaim && !focus.CanResume(dialog, dialog, false) &&
        !focus.CanResume(dialog, dialog, true), "refocus cannot undo takeover or revive a queued Continue");
    focus.Dispose();
    Check(calls is [1, 2], "takeover releases the lock exactly once and never relocks");

    calls.Clear();
    using (var missed = new DeskLink.InterventionFocus(app, SetLock))
    {
        missed.Observe(dialog, dialog);
        Check(!missed.CanResume(app, dialog, false) && !missed.CanResume(dialog, dialog, true),
            "returning to the old app without a Deactivate event also ends the decision");
    }
    Check(calls is [1, 2], "observed focus loss unlocks once");

    calls.Clear();
    using (var refused = new DeskLink.InterventionFocus(app, code => { calls.Add(code); return false; }))
    {
        Check(refused.Observe(dialog, dialog) && !refused.Observe(other, dialog) &&
            !refused.Observe(dialog, dialog), "a refused lock still enforces takeover on app switch");
    }
    Check(calls is [1], "no unlock without a successful lock");
    calls.Clear();
    using (var delayed = new DeskLink.InterventionFocus(app, SetLock))
        Check(!delayed.Observe(other, dialog) && !delayed.CanClaim && !delayed.CanResume(dialog, dialog, false) && calls.Count == 0,
            "switching apps before activation ends the decision without claiming foreground");
    using (var accepted = new DeskLink.InterventionFocus(app, SetLock))
        Check(accepted.CanResume(dialog, dialog, false), "a focused dialog can resume normally");
    Check(calls is [1, 2], "normal dismissal releases the lock");
}

var secret = Settings.GenerateToken();
var settings = new Settings("127.0.0.1", FreePort(), secret) { AllowShell = false };
Check(secret.Length == 64 && settings.Url.StartsWith("http://") && secret != Settings.GenerateToken(), "random token and plain HTTP URL");
foreach (var (ip, port, token) in new[] { ("host", 42, secret), ("::1", 0, secret),
         ("::1", 65536, secret), ("::1", 42, "short"), ("::1", 42, secret + " ") })
{
    try { _ = new Settings(ip, port, token); throw new Exception("Accepted invalid settings"); }
    catch (ArgumentException) { passed++; }
}

var backend = new TestDesktop();
var host = new TestForegroundHost();
var clock = new ManualTimeProvider();
ForegroundGate GateInLanguage(string language)
{
    var original = CultureInfo.CurrentUICulture;
    try
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        return new ForegroundGate(host, clock);
    }
    finally { CultureInfo.CurrentUICulture = original; }
}
foreach (var (language, expected) in new[] { ("zh-TW", "zh-TW"), ("sr-Latn-RS", "sr-Latn-RS"), ("", "und") })
{
    var status = JsonSerializer.SerializeToElement(await GateInLanguage(language).StatusAsync());
    Check(status.GetProperty("language").GetString() == expected, $"PC display language '{language}' reports {expected}");
}
var gate = GateInLanguage("fr-FR");
await using (var api = new Server(settings, backend, gate))
{
    await api.StartAsync();
    using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(settings.Url) };
    const string remainingHeader = "X-DeskLink-Remaining-Seconds";
    async Task<JsonElement?> Expect(Task<HttpResponseMessage> call, int code, string label)
    {
        using var response = await call;
        Check((int)response.StatusCode == code && response.Headers.CacheControl?.NoStore == true,
              $"{label} ({(int)response.StatusCode})");
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        return null;
    }
    async Task DeniedGui(Task<HttpResponseMessage> call, int code, string label)
    {
        using var response = await call;
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Check((int)response.StatusCode == code && response.Headers.CacheControl?.NoStore == true &&
            response.Headers.GetValues(remainingHeader).Single() == "0" &&
            error.GetProperty("remainingSeconds").GetInt32() == 0 && !error.TryGetProperty("leaseId", out _),
            label + " reports zero remaining time");
    }

    await Expect(client.GetAsync("/"), 401, "root requires a bearer token");
    await Expect(client.GetAsync("/v1/foreground"), 401, "no auth");
    await DeniedGui(client.GetAsync("/v1/wgc/screenshot?token=" + secret), 401, "no query auth");
    client.DefaultRequestHeaders.Authorization = new("Bearer", Settings.GenerateToken());
    await Expect(client.GetAsync("/"), 401, "root rejects wrong token");
    await DeniedGui(client.PostAsJsonAsync("/v1/user32/input/text", new { text = "no" }), 401, "wrong token");
    client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
    await Expect(client.GetAsync("/"), 503, "root unavailable while paused");
    await Expect(client.GetAsync("/v1/foreground"), 503, "starts paused");
    await DeniedGui(client.GetAsync("/v1/uia/focused"), 503, "paused GUI access");
    api.Resume();

    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN");
    var fg = (await Expect(client.GetAsync("/v1/foreground"), 200, "valid token on /v1/foreground"))!.Value;
    client.DefaultRequestHeaders.AcceptLanguage.Clear();
    Check(fg.GetProperty("language").GetString() == "fr-FR",
        "status preserves the PC's display language despite English resource fallback and a Chinese client");
    Check(!fg.GetProperty("held").GetBoolean() && !fg.GetProperty("preempted").GetBoolean() &&
          fg.GetProperty("remainingSeconds").GetInt32() == 0 && !fg.TryGetProperty("leaseId", out _),
          "initial foreground idle");
    await Expect(client.GetAsync("/v1/status"), 404, "removed /v1/status");
    await Expect(client.GetAsync("/v1/metrics"), 404, "removed /v1/metrics");
    await Expect(client.PostAsJsonAsync("/v1/powershell", new { command = "echo hi" }), 403, "powershell disabled when AllowShell=false");
    await Expect(client.PostAsJsonAsync("/v1/cmd", new { command = "echo hi" }), 404, "removed /v1/cmd when AllowShell=false");
    await Expect(client.PostAsJsonAsync("/v1/pwsh", new { command = "echo hi" }), 404, "removed /v1/pwsh when AllowShell=false");
    await Expect(client.GetAsync("/v1/fs?path=C:\\test.txt"), 403, "fs disabled when AllowShell=false");

    await Expect(client.GetAsync("/?token=ignored"), 400, "root rejects unexpected query");
    await Expect(client.PostAsync("/", null), 404, "POST to root does not redirect");
    using var redirect = await client.GetAsync("/");
    Check(redirect.StatusCode == HttpStatusCode.TemporaryRedirect && redirect.Headers.CacheControl?.NoStore == true &&
          redirect.Headers.Location is { IsAbsoluteUri: false, OriginalString: "/v1/openapi.json" },
          "GET / redirects to the relative OpenAPI path without caching");
    var spec = (await Expect(client.GetAsync(redirect.Headers.Location), 200, "follow redirect with bearer token"))!.Value;
    var paths = spec.GetProperty("paths");
    Check(paths.EnumerateObject().Count() == 20 &&
          paths.TryGetProperty("/v1/openapi.json", out _) &&
          paths.TryGetProperty("/v1/foreground/acquire", out _) &&
          paths.TryGetProperty("/v1/foreground/try_acquire", out _) &&
          paths.TryGetProperty("/v1/foreground/extend", out _) &&
          paths.TryGetProperty("/v1/user32/windows", out _) &&
          paths.TryGetProperty("/v1/uia/tree", out _) &&
          paths.TryGetProperty("/v1/wgc/screenshot", out _) &&
          paths.TryGetProperty("/v1/powershell", out _) &&
          !paths.TryGetProperty("/v1/cmd", out _) &&
          !paths.TryGetProperty("/v1/pwsh", out _) &&
          paths.TryGetProperty("/v1/fs", out _), "OpenAPI contract (20 paths)");
    Check(paths.GetProperty("/").GetProperty("get").GetProperty("responses").GetProperty("307")
        .GetProperty("headers").TryGetProperty("Location", out _), "OpenAPI documents the root redirect location");
    var statusSchema = paths.GetProperty("/v1/foreground").GetProperty("get").GetProperty("responses")
        .GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
    Check(statusSchema.GetProperty("required").EnumerateArray().Any(p => p.GetString() == "language") &&
        statusSchema.GetProperty("properties").GetProperty("language").GetProperty("type").GetString() == "string",
        "OpenAPI requires the Windows display language in foreground status");
    var acquireSchema = spec.GetProperty("components").GetProperty("requestBodies").GetProperty("Acquire")
        .GetProperty("content").GetProperty("application/json").GetProperty("schema");
    var nameSchema = acquireSchema.GetProperty("properties").GetProperty("name");
    Check(acquireSchema.GetProperty("required").EnumerateArray().Any(p => p.GetString() == "name") &&
        nameSchema.GetProperty("type").GetString() == "string" && nameSchema.GetProperty("minLength").GetInt32() == 1 &&
        nameSchema.GetProperty("maxLength").GetInt32() == 120, "OpenAPI requires a 1–120 character agent name");
    var shells = spec.GetProperty("components").GetProperty("responses").GetProperty("ShellOutput")
        .GetProperty("content").GetProperty("application/json").GetProperty("schema")
        .GetProperty("properties").GetProperty("shell").GetProperty("enum");
    Check(shells.GetArrayLength() == 1 && shells[0].GetString() == "powershell", "OpenAPI supports only Windows PowerShell");

    await Expect(client.GetAsync("/v1/foreground?token=ignored"), 400, "unexpected query parameter");
    await Expect(client.GetAsync("/v1/uia/tree?depth=99"), 400, "depth limit");
    await Expect(client.GetAsync("/v1/uia/tree?limit=0"), 400, "node limit");
    await Expect(client.GetAsync("/v1/uia/point?x=3"), 400, "missing coordinate");
    await Expect(client.GetAsync("/v1/wgc/screenshot?window=8&display=1"), 400, "conflicting screenshot targets");
    await Expect(client.GetAsync("/v1/wgc/screenshot?foreground=true&display=0"), 400, "conflicting foreground+display");
    await Expect(client.GetAsync("/v1/wgc/screenshot?cursor=maybe"), 400, "invalid cursor bool");
    await Expect(client.GetAsync("/v1/wgc/screenshot?timeoutSeconds=10"), 400, "capture timeout belongs to the HTTP client");
    await Expect(client.GetAsync("/v1/uia/tree?window=2&window=3"), 400, "duplicate query");
    await Expect(client.PostAsync("/v1/user32/input/text", new StringContent("hello")), 415, "media type");
    await Expect(client.PostAsJsonAsync("/v1/user32/input/text", new { value = "hi" }), 400, "unknown field");
    await Expect(client.PostAsJsonAsync("/v1/user32/input/text", new { text = (string?)null }), 400, "null text");
    await Expect(client.PostAsJsonAsync("/v1/user32/input/mouse", new { action = "click" }), 400, "missing coordinates");
    await Expect(client.PostAsJsonAsync("/v1/user32/input/text", new { text = new string('a', 70000) }), 413, "body limit");
    await Expect(client.PostAsync("/v1/user32/input/text", new StringContent("""{"text":"a","text":"b"}""",
        System.Text.Encoding.UTF8, "application/json")), 400, "duplicate JSON properties");
    await Expect(client.GetAsync("/v1/user32/input/text"), 404, "wrong method");

    var guiRequests = new (string Method, string Url, object? Body)[] {
        ("GET", "/v1/user32/windows", null),
        ("GET", "/v1/user32/displays", null),
        ("POST", "/v1/user32/windows/action", new { window = 42, action = "restore" }),
        ("POST", "/v1/user32/input/text", new { text = "hi" }),
        ("POST", "/v1/user32/input/keys", new { keys = new[] { "Ctrl", "C" } }),
        ("POST", "/v1/user32/input/mouse", new { action = "move", x = 1, y = 2 }),
        ("GET", "/v1/uia/focused", null),
        ("GET", "/v1/uia/point?x=1&y=2", null),
        ("GET", "/v1/uia/tree?window=42", null),
        ("POST", "/v1/uia/action", new { element = "id", action = "read" }),
        ("GET", "/v1/wgc/screenshot?window=42", null),
        ("GET", "/v1/wgc/screenshot", null)
    };
    async Task RejectGui(string code)
    {
        foreach (var (method, url, body) in guiRequests)
        {
            var req = method == "GET" ? client.GetAsync(url) : client.PostAsJsonAsync(url, body);
            await Conflict(req, code, $"lease required for {method} {url}");
        }
        Check(backend.Last is null, "unowned GUI requests never reach desktop");
    }
    async Task Conflict(Task<HttpResponseMessage> call, string code, string label)
    {
        var err = (await Expect(call.WaitAsync(TimeSpan.FromSeconds(3)), 409, label))!.Value;
        Check(err.GetProperty("code").GetString() == code && !err.TryGetProperty("leaseId", out _),
            $"{label} reports {code} without the owner ID");
    }
    await RejectGui("foreground_not_held");

    const string acquirePath = "/v1/foreground/acquire", tryPath = "/v1/foreground/try_acquire",
        extendPath = "/v1/foreground/extend", releasePath = "/v1/foreground/release";
    const string defaultName = "打印助手", defaultIntent = "正在检查打印设置";
    var defaultTask = new ForegroundTask(defaultName, defaultIntent);
    string leaseId = "";
    async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? id, object? body = null,
        CancellationToken cancel = default, bool stream = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        if (id != null) request.Headers.Add("X-DeskLink-Lease", id);
        if (stream) request.Headers.Accept.Add(new("text/event-stream", 0.9));
        return await client.SendAsync(request,
            stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancel);
    }
    Task<HttpResponseMessage> OwnerGet(string path) => Send(HttpMethod.Get, path, leaseId);
    Task<HttpResponseMessage> OwnerPost(string path, object? body = null, CancellationToken cancel = default) =>
        Send(HttpMethod.Post, path, leaseId, body, cancel);
    string GrantId(JsonElement grant, int seconds)
    {
        var id = grant.GetProperty("leaseId").GetString();
        Check(grant.GetProperty("held").GetBoolean() && !string.IsNullOrWhiteSpace(id) &&
            grant.GetProperty("grantedSeconds").GetInt32() == seconds &&
            grant.GetProperty("remainingSeconds").GetInt32() == seconds, $"granted {seconds}s and a lease ID");
        return id!;
    }
    async Task Acquire(string label, string intent = defaultIntent, int seconds = 60, bool tryOnly = false,
        string name = defaultName)
    {
        var call = client.PostAsJsonAsync(tryOnly ? tryPath : acquirePath, new { name, intent, seconds });
        var response = (await Expect(call.WaitAsync(TimeSpan.FromSeconds(5)), 200, label))!.Value;
        var id = GrantId(response, seconds);
        Check(id != leaseId, "fresh acquisition gets a new ID");
        leaseId = id;
    }
    Task<HttpResponseMessage> OpenStream(string intent, string? id = null, int seconds = 60, bool tryOnly = false,
        string name = defaultName) =>
        Send(HttpMethod.Post, tryOnly ? tryPath : acquirePath, id, new { name, intent, seconds }, stream: true)
            .WaitAsync(TimeSpan.FromSeconds(5));
    async Task<HttpResponseMessage> Watch(string intent = defaultIntent, string? id = null, int seconds = 60,
        bool tryOnly = false, string name = defaultName)
    {
        var response = await OpenStream(intent, id, seconds, tryOnly, name);
        Check(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/event-stream",
            "acquire opens authenticated SSE");
        return response;
    }
    async Task<string> StreamId(IAsyncEnumerator<SseItem<string>> events, int seconds = 60) =>
        GrantId(JsonSerializer.Deserialize<JsonElement>((await Next(events, "acquired")).Data), seconds);

    await Expect(client.PostAsJsonAsync(acquirePath + "?turnId=a", new { name = defaultName, intent = "task", seconds = 10 }),
        400, "unexpected turnId on acquire");
    await Expect(client.GetAsync("/v1/foreground?turnId=a"), 400, "unexpected turnId on status");
    await Expect(client.PostAsync(releasePath + "?turnId=a", null), 400, "unexpected turnId on release");
    await Expect(client.GetAsync("/v1/user32/windows?turnId=a"), 400, "unexpected turnId on GUI");
    foreach (var path in new[] { acquirePath, tryPath })
    {
        await Expect(client.PostAsJsonAsync(path, new { intent = "task", seconds = 10 }), 400, "missing name");
        await Expect(client.PostAsJsonAsync(path, new { name = defaultName, seconds = 10 }), 400, "missing intent");
        await Expect(client.PostAsJsonAsync(path, new { name = defaultName, intent = "task" }), 400, "missing lease duration");
        foreach (var seconds in new object?[] { null, 0, -1, 1.5, "60", 2147483648L })
            await Expect(client.PostAsJsonAsync(path, new { name = defaultName, intent = "task", seconds }), 400, "invalid lease duration");
        foreach (var bad in new object?[] { null, 1, "", " ", " \u200B ", "\U000E0061", "a\nb", "a\tb", "a\u2028b",
            "a\u2029b", "a\u202Eb", "a\u2066b", new string('x', 121) })
        {
            await Expect(client.PostAsJsonAsync(path, new { name = bad, intent = "task", seconds = 1 }), 400, "invalid name");
            await Expect(client.PostAsJsonAsync(path, new { name = defaultName, intent = bad, seconds = 1 }), 400, "invalid intent");
        }
    }
    await Expect(client.PostAsJsonAsync("/v1/foreground/intent", new { intent = "test" }), 404,
        "removed standalone intent endpoint");
    Check(host.Acquires == 0, "invalid acquire did not activate hooks");
    host.InputHeld = true;
    foreach (var stream in new[] { false, true })
    {
        var call = Send(HttpMethod.Post, tryPath, null, new { name = defaultName, intent = defaultIntent, seconds = 1 },
            stream: stream);
        var busy = (await Expect(call.WaitAsync(TimeSpan.FromSeconds(2)), 200, "try_acquire reports held input"))!.Value;
        Check(!busy.GetProperty("held").GetBoolean() && busy.GetProperty("remainingSeconds").GetInt32() == 0 &&
            busy.GetProperty("code").GetString() == "local_input_held" && !busy.TryGetProperty("leaseId", out _) &&
            host.Acquires == 0 && gate.Capture().Current == null, "held input returns JSON without installing hooks or starting a lease");
    }
    host.InputHeld = false;
    await Acquire("acquire foreground", $" {defaultIntent} ", seconds: int.MaxValue, name: $"  {defaultName} ");
    Check(host.Acquires == 1 && host.Releases == 0, "host notified on acquire");
    Check(host.CurrentTask == defaultTask, "acquisition shows the trimmed agent name and intent");
    client.DefaultRequestHeaders.Add("Origin", "https://example.org");
    await DeniedGui(OwnerGet("/v1/user32/windows"), 403, "blocked browser with a valid lease ID");
    client.DefaultRequestHeaders.Remove("Origin");
    clock.Advance(TimeSpan.FromMilliseconds(1250));
    foreach (var id in new[] { null, "someone-else", leaseId })
    {
        var status = (await Expect(Send(HttpMethod.Get, "/v1/foreground", id), 200, "passive status"))!.Value;
        Check(status.GetProperty("language").GetString() == "fr-FR", "display language is independent of lease ownership");
        Check(status.GetProperty("held").GetBoolean() && status.GetProperty("owned").GetBoolean() == (id == leaseId) &&
            status.GetProperty("remainingSeconds").GetInt32() == int.MaxValue - 1 && !status.TryGetProperty("leaseId", out _),
            "status rounds up, identifies the owner and keeps its ID private");
    }
    await RejectGui("invalid_lease");
    foreach (var id in new[] { null, "someone-else" })
    {
        await Conflict(Send(HttpMethod.Post, releasePath, id), "invalid_lease", "non-owner release");
        await Conflict(Send(HttpMethod.Post, extendPath, id, new { seconds = 30 }), "invalid_lease", "non-owner extension");
    }
    await Conflict(Send(HttpMethod.Get, "/v1/uia/focused", "someone-else"), "invalid_lease", "wrong ID on GUI call");
    await Expect(Send(HttpMethod.Post, releasePath, $"{leaseId}, {leaseId}"), 400, "ambiguous lease header");
    foreach (var path in new[] { acquirePath, tryPath })
        await Conflict(Send(HttpMethod.Post, path, "someone-else", new { name = "Other", intent = "update", seconds = 30 }),
            "invalid_lease", "non-owner refresh");
    Check(host.CurrentTask == defaultTask, "non-owner cannot change the agent name or intent");
    host.InputHeld = true;
    foreach (var call in new[] {
        client.PostAsJsonAsync(tryPath, new { name = "Other", intent = "busy", seconds = 30 }),
        OpenStream("busy", tryOnly: true, name: "Other") })
    {
        var busy = (await Expect(call.WaitAsync(TimeSpan.FromSeconds(2)), 200, "busy try_acquire returns JSON promptly"))!.Value;
        Check(!busy.GetProperty("held").GetBoolean() && !busy.TryGetProperty("leaseId", out _) && !busy.TryGetProperty("code", out _) &&
            busy.GetProperty("remainingSeconds").GetInt32() == int.MaxValue - 1 && host.CurrentTask == defaultTask &&
            backend.Last == null && host.Releases == 0, "busy try_acquire leaves the original lease untouched");
    }
    var maxLine = new string('x', 119) + "🔎";
    await Expect(OwnerPost(acquirePath, new { name = maxLine, intent = maxLine, seconds = 60 }), 200,
        "120 Unicode code points fit both name and intent");
    var refreshed = (await Expect(OwnerPost(acquirePath, new { name = "标签助手", intent = "检查标签", seconds = 30 }), 200,
        "second acquire refreshes the task"))!.Value;
    Check(GrantId(refreshed, 30) == leaseId && host.CurrentTask is ("标签助手", "检查标签"),
        "refresh updates both fields and resets time on the same lease");
    var renamed = (await Expect(OwnerPost(tryPath, new { name = " 核对助手 ", intent = "检查标签", seconds = 20 }), 200,
        "try_acquire refreshes the agent name with unchanged intent"))!.Value;
    Check(GrantId(renamed, 20) == leaseId && host.CurrentTask is ("核对助手", "检查标签"),
        "name-only refresh trims the name and keeps the same lease");
    foreach (var path in new[] { acquirePath, tryPath })
    {
        await Expect(OwnerPost(path, new { name = " ", intent = "update", seconds = 1 }), 400, "invalid refresh name");
        await Expect(OwnerPost(path, new { name = "Other", intent = " ", seconds = 1 }), 400, "invalid refresh intent");
    }
    Check(host.CurrentTask is ("核对助手", "检查标签") && gate.RemainingSeconds(leaseId) == 20,
        "invalid acquire leaves the banner and lease duration unchanged");
    Check(host.Acquires == 1, "idempotent acquire does not re-install hooks");
    host.InputHeld = false;
    foreach (var invalid in new object[] { new { }, new { seconds = 0 }, new { seconds = -1 },
        new { seconds = 1.5 }, new { seconds = "7" }, new { seconds = 7, intent = "update" }, new { seconds = 7, name = "Other" } })
        await Expect(OwnerPost(extendPath, invalid), 400, "invalid extension");
    var extended = (await Expect(OwnerPost(extendPath, new { seconds = int.MaxValue }), 200, "extend by maximum int"))!.Value;
    Check(extended.GetProperty("held").GetBoolean() && extended.GetProperty("remainingSeconds").GetInt32() == int.MaxValue,
        "extension saturates at int.MaxValue without overflow");

    // The time reported on GUI calls includes time spent in the provider.
    async Task Gui(Task<HttpResponseMessage> call, string label)
    {
        using var response = await call;
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Check(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true &&
            result.GetProperty("ok").GetBoolean() && result.GetProperty("remainingSeconds").GetInt32() == int.MaxValue - 2 &&
            response.Headers.GetValues(remainingHeader).Single() == (int.MaxValue - 2).ToString(), label + " with remaining time");
    }
    backend.BeforeSuccess = () => clock.Advance(TimeSpan.FromSeconds(2));
    await Gui(OwnerGet("/v1/user32/windows"), "user32 windows");
    backend.BeforeSuccess = () => throw new OperationCanceledException();
    var canceledCall = (await Expect(OwnerGet("/v1/uia/focused"), 503, "provider cancellation"))!.Value;
    Check(canceledCall.GetProperty("error").GetString()!.Contains("canceled") &&
        canceledCall.GetProperty("remainingSeconds").GetInt32() == int.MaxValue - 2,
        "provider cancellation preserves the lease and reports cancellation");
    backend.BeforeSuccess = null;
    await Gui(OwnerGet("/v1/user32/displays"), "user32 displays");
    await Gui(OwnerGet("/v1/uia/focused"), "uia focused");
    await Gui(OwnerGet("/v1/uia/point?x=-10&y=4"), "uia point");
    await Gui(OwnerGet("/v1/uia/tree?window=123&depth=2"), "uia tree");
    Check(backend.Last is Tree(123, null, 2, 250), "uia tree parsing");
    using (var png = await OwnerGet("/v1/wgc/screenshot?display=1&cursor=false"))
        Check(png.Content.Headers.ContentType?.MediaType == "image/png" && backend.Last is Screenshot(1, null, false, false) &&
            png.Headers.GetValues(remainingHeader).Single() == (int.MaxValue - 2).ToString() &&
            (await png.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 137, 80, 78, 71 }),
            "wgc display screenshot cursor=false preserves PNG bytes and reports remaining time");
    using (var pngFg = await OwnerGet("/v1/wgc/screenshot?foreground=true"))
        Check(pngFg.Content.Headers.ContentType?.MediaType == "image/png" && backend.Last is Screenshot(null, null, true, true), "wgc foreground screenshot cursor=true");
    await Gui(OwnerPost("/v1/user32/input/text", new { text = "hi" }), "user32 text");
    await Gui(OwnerPost("/v1/user32/input/keys", new { keys = new[] { "Ctrl", "C" } }), "user32 keys");
    await Gui(OwnerPost("/v1/user32/input/mouse", new { action = "move", x = -20, y = 4 }), "user32 mouse");
    await Gui(OwnerPost("/v1/user32/windows/action", new { window = 42, action = "restore" }), "user32 window action");
    await Gui(OwnerPost("/v1/uia/action", new { element = "id", action = "invoke" }), "uia action");
    using (var bad = await OwnerGet("/v1/uia/tree?depth=99"))
    {
        var error = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Check(bad.StatusCode == HttpStatusCode.BadRequest && error.TryGetProperty("error", out _) &&
            error.GetProperty("remainingSeconds").GetInt32() == int.MaxValue - 2 &&
            bad.Headers.GetValues(remainingHeader).Single() == (int.MaxValue - 2).ToString(),
            "owner still sees remaining time on a GUI error");
    }

    // User preemption between calls
    gate.Preempt("mouse");
    Check(host.Releases == 1, "host released on user preemption");
    var preemptStatus = (await Expect(OwnerGet("/v1/foreground"), 200, "status reflects preemption"))!.Value;
    Check(!preemptStatus.GetProperty("held").GetBoolean() && preemptStatus.GetProperty("preempted").GetBoolean() &&
          preemptStatus.GetProperty("reason").GetString() == "mouse", "preempted=true reason=mouse");
    var preemptErr = (await Expect(OwnerPost("/v1/user32/input/mouse", new { action = "click", x = 1, y = 2 }), 409, "GUI call after preemption"))!.Value;
    Check(preemptErr.GetProperty("code").GetString() == "foreground_preempted" &&
          preemptErr.GetProperty("reason").GetString() == "mouse", "code=foreground_preempted reason=mouse");
    var relAfterPreempt = (await Expect(OwnerPost(releasePath), 200, "release after preemption is idempotent"))!.Value;
    Check(!relAfterPreempt.GetProperty("held").GetBoolean(), "held=false after release");
    Check(host.Acquires == 1 && host.CurrentTask is ("核对助手", "检查标签"), "rejected calls did not touch the host");
    var stillPreempted = (await Expect(OwnerGet("/v1/user32/windows"), 409, "release preserves preemption until acquire"))!.Value;
    Check(stillPreempted.GetProperty("code").GetString() == "foreground_preempted", "GUI still sees takeover after idle release");

    // A second acquire replaces only the stream. The old disconnect cannot release the new one.
    using var firstStream = await Watch();
    await using var firstEvents = SseParser.Create(await firstStream.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(firstEvents);
    var firstEventId = firstEvents.Current.EventId;
    Check(host.CurrentTask == defaultTask, "streaming acquisition shows the agent and intent");
    foreach (var path in new[] { acquirePath, tryPath })
        await Expect(Send(HttpMethod.Post, path, leaseId, new { intent = "update", seconds = 1 }, stream: true),
            400, "streaming refresh requires a name");
    Check(host.CurrentTask == defaultTask && gate.RemainingSeconds(leaseId) == 60,
        "missing name leaves the streaming lease unchanged");
    using var secondStream = await Watch("检查表格", leaseId, name: "表格助手");
    await using var secondEvents = SseParser.Create(await secondStream.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    await Next(firstEvents, "replaced");
    Check(await StreamId(secondEvents) == leaseId, "replacement stream keeps the lease ID");
    Check(!string.IsNullOrEmpty(firstEventId) && secondEvents.Current.EventId == firstEventId,
        "refresh preserves the hold's SSE event ID");
    Check(host.Acquires == 2 && host.Releases == 1 && host.CurrentTask is ("表格助手", "检查表格"),
        "streaming acquire updates the banner without reinstalling hooks");
    gate.Preempt("mouse");
    var mouse = await Next(secondEvents, "preempted");
    var evt = JsonSerializer.Deserialize<JsonElement>(mouse.Data);
    Check(!evt.TryGetProperty("turnId", out _) && evt.GetProperty("reason").GetString() == "mouse",
        "takeover arrives with reason and no turnId");
    await Acquire("explicit reacquire is allowed after preemption");
    await Expect(OwnerPost(releasePath), 200, "release after reacquire");

    // GUI cancellation and push delivery are tied to the hold.
    using var midStream = await Watch();
    await using var midEvents = SseParser.Create(await midStream.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(midEvents);
    Check(firstEventId?.Split(':') is [var server, var oldNumber] &&
        midEvents.Current.EventId?.Split(':') is [var sameServer, var newNumber] &&
        server == sameServer && long.Parse(newNumber) > long.Parse(oldNumber),
        "SSE event IDs order distinct holds from the same server");
    backend.ResetWait();
    var inflight = OwnerPost("/v1/user32/input/text", new { text = "wait" });
    await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Expect(OwnerGet("/v1/foreground"), 200, "status stays passive during a busy GUI op");
    await Expect(OwnerGet("/v1/user32/windows"), 409, "GUI calls cannot overlap");
    gate.Preempt("keyboard");
    Check(backend.WaitToken.IsCancellationRequested, "desktop sees cancellation synchronously on takeover");
    await Acquire("reacquire immediately after takeover");
    var takeover = JsonSerializer.Deserialize<JsonElement>((await Next(midEvents, "preempted")).Data);
    Check(takeover.GetProperty("reason").GetString() == "keyboard", "stream reports keyboard takeover");
    var inflightErr = (await Expect(inflight, 409, "preemption cancels in-flight op"))!.Value;
    Check(inflightErr.GetProperty("code").GetString() == "foreground_preempted" &&
          inflightErr.GetProperty("reason").GetString() == "keyboard", "mid-flight preemption reports keyboard");

    // Normal release sends released and allows re-acquisition
    await Expect(OwnerPost(releasePath), 200, "release before streaming test");
    using var normal = await Watch();
    await using var normalEvents = SseParser.Create(await normal.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(normalEvents);
    var relOk = (await Expect(OwnerPost(releasePath), 200, "normal release"))!.Value;
    Check(!relOk.GetProperty("held").GetBoolean(), "held=false after release");
    await Next(normalEvents, "released");
    await Acquire("normal release allows re-acquisition");
    await Expect(OwnerPost(releasePath), 200, "release after re-acquisition");

    host.Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var disconnect = await Watch())
    {
        await using var events = SseParser.Create(await disconnect.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
        leaseId = await StreamId(events);
    }
    await host.Released.Task.WaitAsync(TimeSpan.FromSeconds(6));
    await Expect(OwnerGet("/v1/user32/windows"), 409, "disconnect releases control");

    // A fractional second left on the original lease must survive an
    // extension, with no rounding added to the deadline and no stream reset.
    using var shortStream = await Watch(seconds: 2, tryOnly: true, name: "短任务助手");
    await using var shortEvents = SseParser.Create(await shortStream.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(shortEvents, 2);
    var shortGen = host.LastAcquiredGen;
    clock.Advance(TimeSpan.FromMilliseconds(1250));
    var extra = (await Expect(OwnerPost(extendPath, new { seconds = 3 }), 200, "extend live stream"))!.Value;
    Check(extra.GetProperty("held").GetBoolean() && extra.GetProperty("remainingSeconds").GetInt32() == 4 &&
        host.LastAcquiredGen == shortGen && host.CurrentTask is ("短任务助手", defaultIntent),
        "extend adds time and preserves the task from streaming try_acquire");
    var choosing = Intervene("keyboard");
    var beforeExpiry = backend.Last;
    var waiting = gate.ExecuteAsync(backend, new TypeText("never run"), leaseId, default);
    clock.Advance(TimeSpan.FromMilliseconds(3749));
    var almost = (await Expect(OwnerGet("/v1/foreground"), 200, "status during intervention"))!.Value;
    Check(almost.GetProperty("remainingSeconds").GetInt32() == 1 && gate.BannerSeconds(shortGen) == 1 &&
        !waiting.IsCompleted && !choosing.IsFinished,
        "the final millisecond rounds up while choosing");
    clock.Advance(TimeSpan.FromMilliseconds(1));
    await Next(shortEvents, "expired");
    Check(choosing.IsFinished && host.LastReleasedGen == shortGen && gate.BannerSeconds(shortGen) == 0,
        "timer expiry dismisses dialog and removes hooks");
    gate.Continue(choosing);
    try { await waiting.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("expired command ran"); }
    catch (ApiError ex)
    {
        Check(ex.Status == 409 && ex.Code == "lease_expired" && backend.Last == beforeExpiry,
            "expired queued command never reaches desktop");
    }
    var idle = (await Expect(OwnerGet("/v1/foreground"), 200, "status after expiry"))!.Value;
    Check(!idle.GetProperty("held").GetBoolean() && !idle.GetProperty("owned").GetBoolean() &&
        idle.GetProperty("remainingSeconds").GetInt32() == 0 && !idle.GetProperty("preempted").GetBoolean(),
        "expiry returns to idle without user takeover");
    await Conflict(OwnerGet("/v1/user32/windows"), "lease_expired", "expired GUI request");
    await Conflict(OwnerPost(extendPath, new { seconds = 1 }), "lease_expired", "expired extension");
    await Conflict(OwnerPost(acquirePath, new { name = "Other", intent = "stale", seconds = 1 }), "lease_expired", "expired refresh");
    await Conflict(client.GetAsync("/v1/user32/windows"), "foreground_not_held", "unowned GUI request after expiry");

    var stale = leaseId;
    await Acquire("try_acquire succeeds after expiry", seconds: 601, tryOnly: true);
    Check(gate.BannerSeconds(shortGen) == 0 && gate.BannerSeconds(host.LastAcquiredGen) == 601,
        "old banner callbacks cannot show the next owner's countdown");
    await Conflict(Send(HttpMethod.Post, releasePath, stale), "invalid_lease", "previous holder cannot release a new lease");
    await Conflict(Send(HttpMethod.Post, extendPath, stale, new { seconds = 10 }), "invalid_lease", "previous holder cannot extend");
    backend.ResetWait();
    var expiring = OwnerPost("/v1/user32/input/text", new { text = "wait" });
    await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    clock.Advance(TimeSpan.FromSeconds(601));
    await backend.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await Conflict(expiring, "lease_expired", "expiry cancels running operation");

    // Simulate a UIA provider that ignores the canceled HTTP request.
    await Acquire("acquire before a blocked operation");
    backend.ResetWait();
    using (var abort = new CancellationTokenSource())
    {
        var stalled = OwnerPost("/v1/user32/input/text", new { text = "stall" }, abort.Token);
        await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        abort.Cancel();
        try { await stalled; throw new Exception("request did not cancel"); }
        catch (OperationCanceledException) { }
        await backend.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Expect(OwnerGet("/v1/user32/windows"), 409,
            "disconnected HTTP request keeps the operation slot busy until the desktop worker finishes");
        gate.Preempt("mouse");
        backend.Continue.TrySetResult();
        await Expect(OwnerGet("/v1/user32/windows"), 409, "takeover blocks GUI calls until explicit acquire");
    }

    // A takeover can interrupt the synchronous Windows banner refresh. The
    // existing stream must deliver it, even if the replacement never opens.
    using var prior = await Watch();
    await using var priorEvents = SseParser.Create(await prior.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(priorEvents);
    host.Updating = () => gate.Preempt("mouse");
    await Expect(OpenStream("检查新的标签", leaseId), 409, "takeover interrupts the pending refresh");
    host.Updating = null;
    var duringRefresh = JsonSerializer.Deserialize<JsonElement>((await Next(priorEvents, "preempted")).Data);
    Check(duringRefresh.GetProperty("reason").GetString() == "mouse",
        "the established stream delivers takeover during refresh");
    await Expect(OwnerGet("/v1/user32/windows"), 409, "interrupted refresh cannot regain control");

    await Acquire("acquire before an immediate GUI operation");
    backend.BeforeSuccess = () => gate.Preempt("keyboard");
    var finished = (await Expect(OwnerGet("/v1/user32/windows"), 409,
        "takeover as a GUI operation completes still interrupts the request"))!.Value;
    backend.BeforeSuccess = null;
    Check(finished.GetProperty("reason").GetString() == "keyboard", "completed operation reports keyboard takeover");

    await Acquire("acquire before a provider failure");
    backend.BeforeSuccess = () => { gate.Preempt("keyboard"); throw ApiError.Missing("Element gone."); };
    var failed = (await Expect(OwnerGet("/v1/user32/windows"), 409,
        "user takeover takes precedence over a simultaneous desktop error"))!.Value;
    backend.BeforeSuccess = null;
    Check(failed.GetProperty("code").GetString() == "foreground_preempted" &&
        failed.GetProperty("reason").GetString() == "keyboard", "provider failure preserves takeover details");

    // Pause cancels in-flight op and resets mutex (503, not preemption)
    using var active = await Watch();
    await using var activeEvents = SseParser.Create(await active.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(activeEvents);
    using (var abortRefresh = new CancellationTokenSource())
    {
        host.Updating = abortRefresh.Cancel;
        try
        {
            await gate.AcquireAsync(new("另一助手", "检查打印"), 1, new ForegroundGate.Watch(), abortRefresh.Token, leaseId);
            throw new Exception("canceled banner refresh was committed");
        }
        catch (OperationCanceledException) when (abortRefresh.IsCancellationRequested) { }
        finally { host.Updating = null; }
        var priorStatus = (await Expect(OwnerGet("/v1/foreground"), 200, "state after canceled refresh"))!.Value;
        Check(priorStatus.GetProperty("owned").GetBoolean() && priorStatus.GetProperty("remainingSeconds").GetInt32() == 60 &&
            host.CurrentTask == defaultTask, "canceled refresh preserves the lease and restores the agent name and intent");
    }
    backend.ResetWait();
    var wait = OwnerPost("/v1/user32/input/text", new { text = "wait" });
    await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    api.Pause();
    await Expect(wait, 503, "pause cancels in-flight request");
    await Next(activeEvents, "released");
    await Expect(OwnerGet("/v1/user32/windows"), 503, "pause blocks access");
    api.Resume();
    var postPause = (await Expect(OwnerGet("/v1/foreground"), 200, "foreground reset after pause"))!.Value;
    Check(!postPause.GetProperty("held").GetBoolean() && !postPause.GetProperty("preempted").GetBoolean(), "pause resets mutex cleanly");

    using var live = await Watch("正在核对标签");
    await using var eventsDuringHold = SseParser.Create(await live.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(eventsDuringHold);
    var gen = host.LastAcquiredGen;
    var started = host.Acquires;
    var ends = host.Releases;
    ForegroundGate.Intervention Intervene(string source) =>
        gate.Intervene(host.LastAcquiredGen, source) ?? throw new Exception("missing hold");
    var first = Intervene("mouse");
    Check(first.Ready.IsCompletedSuccessfully && gate.Intervene(gen, "keyboard") == null, "one decision per intervention");
    var held = (await Expect(OwnerGet("/v1/foreground"), 200, "passive status while choosing"))!.Value;
    Check(held.GetProperty("held").GetBoolean() && !held.GetProperty("preempted").GetBoolean(),
        "the model sees an uninterrupted hold");
    var last = backend.Last;
    var motion = gate.ExecuteAsync(backend, new TypeText("yes"), leaseId, default);
    Check(!motion.IsCompleted && backend.Last == last, "no gesture reaches the dialog");
    gate.Continue(first);
    await motion.WaitAsync(TimeSpan.FromSeconds(2));
    Check(backend.Last is TypeText("yes") && host.LastAcquiredGen == gen && host.Acquires == started && host.Releases == ends,
        "continue runs the waiting action once on the same hold without rotating the stream");

    // An operation already inside Windows finishes exactly once. Its reply
    // stays parked until the user chooses, without canceling the worker.
    backend.ResetWait();
    var sent = OwnerPost("/v1/user32/input/text", new { text = "drain" });
    await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var second = Intervene("keyboard");
    Check(!second.Ready.IsCompleted && !backend.WaitToken.IsCancellationRequested, "prompt waits for the final native input");
    gate.Continue(second);
    Check(!second.IsFinished, "early continue cannot skip drain");
    backend.Finish.TrySetResult();
    await second.Ready.WaitAsync(TimeSpan.FromSeconds(5));
    Check(!sent.IsCompleted && !backend.WaitToken.IsCancellationRequested, "native result waits without cancellation");
    gate.Continue(second);
    await Expect(sent, 200, "continue returns the original HTTP result");
    Check(backend.Executions == 1 && host.Acquires == started && host.Releases == ends, "no replay or notification on continue");

    var third = Intervene("mouse");
    Check(gate.StatusAsync().IsCompletedSuccessfully, "status stays passive during a decision");
    var queued = gate.ExecuteAsync(backend, new TypeText("do not run"), leaseId, default);
    var refresh = gate.AcquireAsync(new("另一助手", "不应更新"), 60, null, default, leaseId);
    gate.Deny(first, "old answer");
    gate.Continue(second);
    Check(!queued.IsCompleted && !refresh.IsCompleted && !third.IsFinished,
        "stale answers cannot release a newer decision or replace its banner");
    gate.Deny(third, "  我来打印，先别动  ");
    foreach (var op in new Task[] { queued, refresh })
    {
        try { await op.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("denied work ran"); }
        catch (ApiError ex)
        {
            Check(ex.Code == "foreground_preempted" && ex.Comment == "我来打印，先别动", "waiting call receives the user's reason");
        }
    }
    var refusal = JsonSerializer.Deserialize<JsonElement>((await Next(eventsDuringHold, "preempted")).Data);
    Check(refusal.GetProperty("reason").GetString() == "mouse" &&
          refusal.GetProperty("comment").GetString() == "我来打印，先别动" && host.Releases == ends + 1 &&
          backend.Last is TypeText("drain"), "only deny notifies the original SSE listener and no blocked command was sent");
    var afterDeny = (await Expect(OwnerGet("/v1/user32/windows"), 409, "later GUI call sees preemption without comment"))!.Value;
    Check(afterDeny.GetProperty("code").GetString() == "foreground_preempted" &&
          (!afterDeny.TryGetProperty("comment", out var c) || c.ValueKind == JsonValueKind.Null),
          "comment is not repeated on later GUI calls");
    await Acquire("reacquire after denial succeeds", "检查结果");
    var canceled = Intervene("keyboard");
    using (var stop = new CancellationTokenSource())
    {
        var abandon = gate.ExecuteAsync(backend, new ListWindows(), leaseId, stop.Token);
        stop.Cancel();
        try { await abandon; throw new Exception("abandoned call ran"); }
        catch (OperationCanceledException) { }
        Check(!canceled.IsFinished && backend.Last is TypeText("drain"), "canceling a waiting caller never injects work");
    }
    gate.Deny(canceled);
    await Acquire("repeated denial still permits a new explicit acquisition");
    var closing = Intervene("mouse");
    var parked = gate.ExecuteAsync(backend, new ListWindows(), leaseId, default);
    api.Pause();
    api.Resume();
    await Acquire("acquire after pause");
    gate.Continue(closing);
    try { await parked; throw new Exception("replayed after pause"); }
    catch (ApiError) { }
    Check(closing.IsFinished && gate.Intervene(gen, "mouse") == null && backend.Last is TypeText("drain"),
        "pause dismisses pending choices and stale events cannot act on a later hold");

    using var releasing = await Watch("检查结果", leaseId);
    await using var releaseEvents = SseParser.Create(await releasing.Content.ReadAsStreamAsync()).EnumerateAsync().GetAsyncEnumerator();
    leaseId = await StreamId(releaseEvents);
    var open = Intervene("keyboard");
    var blocked = gate.ExecuteAsync(backend, new TypeText("never run"), leaseId, default);
    var released = await Expect(OwnerPost(releasePath)
        .WaitAsync(TimeSpan.FromSeconds(2)), 200, "release dismisses the dialog without waiting for an answer");
    Check(open.IsFinished && !released!.Value.GetProperty("held").GetBoolean(), "release ends the decision and the hold");
    gate.Deny(open, "unsubmitted");
    gate.Continue(open);
    var terminal = JsonSerializer.Deserialize<JsonElement>((await Next(releaseEvents, "released")).Data);
    Check(!terminal.TryGetProperty("comment", out var comment) || comment.ValueKind == JsonValueKind.Null,
        "release sends no takeover or unsubmitted reason");
    try { await blocked.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("released command ran"); }
    catch (ApiError e)
    {
        Check(e.Status == 409 && e.Code == null && backend.Last is TypeText("drain"),
            "release drops waiting actions without reporting a user interruption");
    }

    // Kestrel sends 100 Continue on the first body read. Withhold the body
    // until the old lease ends and require a response without sending another byte.
    foreach (var (path, ending) in new[] {
        ("/v1/user32/input/text", "expiry"), (acquirePath, "release"),
        (tryPath, "takeover"), (extendPath, "expiry") })
    {
        await Acquire("hold before delayed POST");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(settings.Address, settings.Port, limit.Token);
        using var stream = socket.GetStream();
        using var reader = new StreamReader(stream);
        var headers = $"POST {path} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {secret}\r\n" +
            $"X-DeskLink-Lease: {leaseId}\r\nContent-Type: application/json\r\nContent-Length: 32\r\nExpect: 100-continue\r\n\r\n";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(headers), limit.Token);
        Check(await reader.ReadLineAsync(limit.Token) == "HTTP/1.1 100 Continue" &&
            await reader.ReadLineAsync(limit.Token) == "", "server is waiting for the POST body");
        if (ending == "expiry") clock.Advance(TimeSpan.FromSeconds(60));
        else if (ending == "takeover") gate.Preempt("keyboard");
        else await Expect(OwnerPost(releasePath), 200, "release during POST");
        await Acquire("reacquire during POST", "新任务", name: "新助手");
        Check((await reader.ReadLineAsync(limit.Token))?.StartsWith("HTTP/1.1 409 ") == true &&
            host.CurrentTask is ("新助手", "新任务") && backend.Last is TypeText("drain"),
            $"{ending} ends a pending {path} body read without affecting the next lease");
        await Expect(OwnerPost(releasePath), 200, "release after delayed POST");
    }
}

await HeldInputTests.RunAsync(Check);

// Headerless acquisition waits for release or expiry. Canceling a waiter
// cannot affect the owner, and user takeover must stop all pending acquires.
{
    var time = new ManualTimeProvider();
    var banner = new TestForegroundHost();
    var local = new ForegroundGate(banner, time);
    var first = await local.AcquireAsync(new("A", "first"), 40, null, default);
    using var abort = new CancellationTokenSource();
    var canceled = local.AcquireAsync(new("X", "canceled"), 1, null, abort.Token);
    var waiting = local.AcquireAsync(new("B", "second"), 10, null, default);
    time.Advance(TimeSpan.FromSeconds(25));
    Check(!waiting.IsCompleted && !canceled.IsCompleted && banner.CurrentTask is ("A", "first"),
        "waiting acquisition leaves the current owner in control");
    abort.Cancel();
    try { await canceled.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("canceled acquire succeeded"); }
    catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
    Check(!waiting.IsCompleted && banner.Acquires == 1 && banner.Releases == 0,
        "canceling one waiter leaves the owner and other waiter intact");
    try { local.Extend(first.LeaseId, 30, abort.Token); throw new Exception("canceled extension succeeded"); }
    catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
    Check(local.RemainingSeconds(first.LeaseId) == 15, "a canceled extension cannot change the owner's deadline");
    await local.ReleaseAsync(first.LeaseId, default);
    var second = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
    Check(second.LeaseId != first.LeaseId && second.RemainingSeconds == 10 &&
        banner.CurrentTask is ("B", "second") && banner.Acquires == 2, "release hands off a fresh lease without counting wait time");

    var afterExpiry = local.AcquireAsync(new("C", "third"), 15, null, default);
    Check(!afterExpiry.IsCompleted, "another caller waits for lease expiry");
    time.Advance(TimeSpan.FromSeconds(10));
    var third = await afterExpiry.WaitAsync(TimeSpan.FromSeconds(2));
    Check(third.LeaseId != second.LeaseId && third.RemainingSeconds == 15 && banner.CurrentTask is ("C", "third"),
        "expiry wakes an acquisition with a new lease");

    var decision = local.Intervene(banner.LastAcquiredGen, "mouse")!;
    var takeover = local.AcquireAsync(new("D", "fourth"), 60, null, default);
    var busy = local.AcquireAsync(new("E", "try"), 60, null, default, tryOnly: true);
    Check(await busy.WaitAsync(TimeSpan.FromSeconds(2)) is (null, 15, false) && !takeover.IsCompleted,
        "try_acquire returns the current balance immediately during a dialog");
    local.Deny(decision, "stop");
    try { await takeover.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("waiter took control after denial"); }
    catch (ApiError ex)
    {
        Check(ex.Status == 409 && ex.Code == "foreground_preempted" && banner.Acquires == 3,
            "takeover ends the waiting acquisition without another activation");
    }
}

// The final byte of an extension may arrive just as the old lease ends.
foreach (var takeover in new[] { false, true })
{
    var time = new ManualTimeProvider();
    var local = new ForegroundGate(timeProvider: time);
    var old = await local.AcquireAsync(new("A", "old"), 10, null, default);
    var start = local.Capture();
    if (takeover) local.Deny(local.Intervene(start.Current!.Generation, "mouse")!, "stop");
    else time.Advance(TimeSpan.FromSeconds(10));
    var next = await local.AcquireAsync(new("B", "new"), 20, null, default);
    try { local.Extend(old.LeaseId, 5, default, start); throw new Exception("stale extension succeeded"); }
    catch (ApiError e)
    {
        Check(e.Status == 409 && local.RemainingSeconds(next.LeaseId) == 20 &&
            (takeover ? e is { Code: "foreground_preempted", Reason: "mouse", Comment: "stop" } : e.Code == "lease_expired"),
            $"late extension reports how its original lease ended (takeover={takeover})");
    }
}

// More than 49 days cannot fit in a single system timer interval.
{
    var time = new ManualTimeProvider();
    var local = new ForegroundGate(timeProvider: time);
    var watch = new ForegroundGate.Watch();
    var lease = await local.AcquireAsync(new("A", "long"), int.MaxValue, watch, default);
    var firstInterval = TimeSpan.FromDays(50);
    time.Advance(firstInterval);
    Check(!watch.End.Task.IsCompleted && local.RemainingSeconds(lease.LeaseId) == int.MaxValue - firstInterval.TotalSeconds,
        "a long lease outlasts a system timer interval");
    time.Advance(TimeSpan.FromSeconds(int.MaxValue) - firstInterval);
    Check((await watch.End.Task.WaitAsync(TimeSpan.FromSeconds(2))).Event == "expired",
        "a rearmed timer releases an idle long lease at its deadline");
}

// The timer callback can be delayed. Admission must still check the clock.
{
    var time = new ManualTimeProvider();
    var local = new ForegroundGate(timeProvider: time);
    var desktop = new TestDesktop();
    var lease = await local.AcquireAsync(new("A", "first"), 1, null, default);
    time.Advance(TimeSpan.FromSeconds(1), fire: false);
    try { await local.ExecuteAsync(desktop, new ListWindows(), lease.LeaseId, default); throw new Exception("expired operation ran"); }
    catch (ApiError ex)
    {
        Check(ex.Code == "lease_expired" && desktop.Last == null, "a delayed timer cannot admit stale GUI work");
    }
}

// Local input may arrive inside the synchronous banner update. Until the
// user decides, the original agent name, intent and event stream stay together.
{
    var banner = new TestForegroundHost();
    var local = new ForegroundGate(banner);
    var original = new ForegroundGate.Watch();
    var firstTask = new ForegroundTask("标签助手", "核对标签");
    var nextTask = new ForegroundTask("打印助手", "检查打印机");
    var leaseId = (await local.AcquireAsync(firstTask, 60, original, default)).LeaseId;
    ForegroundGate.Intervention? choice = null;
    void InterruptRefresh()
    {
        banner.Updating = null;
        choice = local.Intervene(banner.LastAcquiredGen, "mouse");
        Check(choice != null && !choice.Ready.IsCompleted, "the dialog waits for banner rollback");
    }
    var next = new ForegroundGate.Watch();
    banner.Updating = InterruptRefresh;
    var refresh = local.AcquireAsync(nextTask, 60, next, default, leaseId);
    Check(!refresh.IsCompleted && !original.End.Task.IsCompleted && choice!.Ready.IsCompletedSuccessfully &&
        banner.CurrentTask == firstTask, "a decision during refresh keeps the original banner and stream");
    local.Deny(choice!, "我来处理");
    try { await refresh.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("denied refresh succeeded"); }
    catch (ApiError ex)
    {
        Check(ex.Code == "foreground_preempted" && ex.Comment == "我来处理", "denied refresh receives the takeover reason");
    }
    var ended = await original.End.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(ended.Event == "preempted" && ended.Takeover?.Comment == "我来处理" && !next.End.Task.IsCompleted,
        "the established stream receives the denial");

    using var abort = new CancellationTokenSource();
    Task<object>? installing = null;
    banner.Activating = () =>
    {
        installing = local.StatusAsync();
        abort.Cancel();
    };
    try { await local.AcquireAsync(nextTask, 60, next, abort.Token); throw new Exception("canceled acquire succeeded"); }
    catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
    banner.Activating = null;
    var status = JsonSerializer.SerializeToElement(await installing!);
    Check(!status.GetProperty("held").GetBoolean() && status.GetProperty("preempted").GetBoolean() &&
        status.GetProperty("reason").GetString() == "mouse" && !status.TryGetProperty("comment", out _),
        "status during hook installation shows only the last committed takeover");
    try { await local.ExecuteAsync(new TestDesktop(), new ListWindows(), leaseId, default); throw new Exception("canceled activation erased the takeover"); }
    catch (ApiError ex)
    {
        Check(ex.Code == "foreground_preempted" && ex.Reason == "mouse", "a failed reacquire preserves the takeover");
    }

    original = new ForegroundGate.Watch();
    leaseId = (await local.AcquireAsync(firstTask, 60, original, default)).LeaseId;
    banner.Updating = InterruptRefresh;
    refresh = local.AcquireAsync(nextTask, 60, next, default, leaseId);
    local.Continue(choice!);
    await refresh.WaitAsync(TimeSpan.FromSeconds(2));
    Check((await original.End.Task.WaitAsync(TimeSpan.FromSeconds(2))).Event == "replaced" &&
        banner.CurrentTask == nextTask && !next.End.Task.IsCompleted, "Continue completes the requested refresh");

    using var pause = new CancellationTokenSource();
    banner.Updating = InterruptRefresh;
    var abandoned = local.AcquireAsync(new("另一助手", "已取消"), 60, new ForegroundGate.Watch(), pause.Token, leaseId);
    Check(banner.CurrentTask == nextTask, "rollback restores the most recently committed agent name and intent");
    pause.Cancel();
    local.Reset();
    try { await abandoned.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("refresh survived pause"); }
    catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
    var released = await next.End.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(released.Event == "released" && choice!.IsFinished,
        "pause during interrupted refresh releases the original subscriber");
}

// The hook thread may still be updating the banner when release arrives.
{
    var banner = new TestForegroundHost();
    var time = new ManualTimeProvider();
    var local = new ForegroundGate(banner, time);
    var watch = new ForegroundGate.Watch();
    var leaseId = (await local.AcquireAsync(new("助手", "检查"), 60, watch, default)).LeaseId;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var finish = new ManualResetEventSlim();
    banner.Updating = () =>
    {
        entered.SetResult();
        if (!finish.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
    };
    var refresh = Task.Run(() => local.AcquireAsync(new("另一助手", "更新"), 60, null, default, leaseId));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var queued = local.AcquireAsync(new("另一助手", "过期"), 60, null, default, leaseId);
    var desktop = new TestDesktop();
    var action = local.ExecuteAsync(desktop, new TypeText("stale"), leaseId, default);
    try
    {
        Check(!queued.IsCompleted && !action.IsCompleted, "requests queue behind a banner update");
        time.Advance(TimeSpan.FromMilliseconds(1500));
        foreach (var id in new[] { null, leaseId })
        {
            var busy = await local.AcquireAsync(new("A", "try"), 5, null, default, id, tryOnly: true)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Check(busy is (null, 59, false), "try_acquire reports the active balance during a banner update");
        }
        try
        {
            await local.AcquireAsync(new("B", "stale"), 5, null, default, "wrong", tryOnly: true)
                .WaitAsync(TimeSpan.FromSeconds(2));
            throw new Exception("stale try_acquire returned busy");
        }
        catch (ApiError ex)
        {
            Check(ex.Status == 409 && ex.Code == "invalid_lease",
                "a banner update cannot mask an invalid lease ID on try_acquire");
        }
        await local.ReleaseAsync(leaseId, default);
        Check((await watch.End.Task.WaitAsync(TimeSpan.FromSeconds(2))).Event == "released",
            "release ends the stream even during a blocked banner refresh");
    }
    finally { finish.Set(); }
    foreach (var request in new Task[] { refresh, queued, action })
    {
        try { await request.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("released request succeeded"); }
        catch (ApiError ex) when (ex.Status == 409 && ex.Code == null) { }
    }
    Check(banner.Acquires == 1 && banner.Releases == 1 && desktop.Last == null,
        "release invalidates the active refresh, queued refresh and queued GUI work");
}

// A provider can ignore cancellation and finish after the next acquisition.
// Neither new input nor a decision dialog may overlap that worker.
foreach (var takeover in new[] { false, true })
{
    var desktop = new TestDesktop();
    var local = new ForegroundGate();
    var leaseId = (await local.AcquireAsync(new("助手", "检查"), 60, null, default)).LeaseId;
    var old = local.ExecuteAsync(desktop, new TypeText("drain"), leaseId, default);
    await desktop.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    if (takeover) local.Preempt("mouse");
    else await local.ReleaseAsync(leaseId, default);
    leaseId = (await local.AcquireAsync(new("另一助手", "重新检查"), 60, null, default)).LeaseId;
    try { await old.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("ended operation succeeded"); }
    catch (ApiError ex)
    {
        Check(desktop.WaitToken.IsCancellationRequested && ex.Status == 409 &&
            ex.Code == (takeover ? "foreground_preempted" : null),
            "ending a hold cancels the old request even when the provider ignores cancellation");
    }
    try { await local.ExecuteAsync(desktop, new ListWindows(), leaseId, default); throw new Exception("overlapping work"); }
    catch (ApiError ex)
    {
        Check(ex.Status == 409 && ex.Code == null && desktop.Last is TypeText("drain"),
            "reacquiring keeps the old worker slot busy");
    }
    var decision = local.Intervene(2, "keyboard")!;
    Check(!decision.Ready.IsCompleted, "the new dialog waits for the old worker to finish");
    desktop.Finish.TrySetResult();
    await decision.Ready.WaitAsync(TimeSpan.FromSeconds(2));
    local.Continue(decision);
    await local.ExecuteAsync(desktop, new ListWindows(), leaseId, default);
    Check(desktop.Last is ListWindows && desktop.Executions == 1, "only fresh work runs after the old worker exits");
}

// Deliver two decisions before the application handles the first wakeup.
// The completed native call must stay parked, including a provider error.
{
    var desktop = new TestDesktop();
    var local = new ForegroundGate();
    var leaseId = (await local.AcquireAsync(new("助手", "检查"), 60, null, default)).LeaseId;
    ForegroundGate.Intervention? first = null;
    desktop.BeforeSuccess = () =>
    {
        first = local.Intervene(1, "mouse");
        throw ApiError.Missing("Provider failed.");
    };
    var previous = SynchronizationContext.Current;
    var context = new ManualContext();
    Task<object> result;
    try
    {
        SynchronizationContext.SetSynchronizationContext(context);
        result = local.ExecuteAsync(desktop, new ListWindows(), leaseId, default);
        local.Continue(first!);
        var again = local.Intervene(1, "keyboard")!;
        context.Drain();
        Check(!result.IsCompleted, "a new intervention keeps a previously completed error parked");
        local.Deny(again, "稍后");
        context.Drain();
    }
    finally { SynchronizationContext.SetSynchronizationContext(previous); }
    try { await result.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("provider error escaped"); }
    catch (ApiError ex)
    {
        Check(ex.Code == "foreground_preempted" && ex.Comment == "稍后", "the second decision takes precedence");
    }
}

{
    var desktop = new TestDesktop();
    var local = new ForegroundGate();
    var watch = new ForegroundGate.Watch();
    var leaseId = (await local.AcquireAsync(new("助手", "检查"), 60, watch, default)).LeaseId;
    using var abort = new CancellationTokenSource();
    var result = local.ExecuteAsync(desktop, new TypeText("wait"), leaseId, abort.Token);
    var decision = local.Intervene(1, "keyboard")!;
    abort.Cancel();
    try { await result.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("canceled work succeeded"); }
    catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
    await decision.Ready.WaitAsync(TimeSpan.FromSeconds(2));
    Check(desktop.WaitToken.IsCancellationRequested && !watch.End.Task.IsCompleted && !decision.IsFinished,
        "caller cancellation stops the worker but keeps the decision and subscription alive");

    using var cancelQueued = new CancellationTokenSource();
    var queued = local.ExecuteAsync(desktop, new TypeText("drain"), leaseId, cancelQueued.Token);
    cancelQueued.Cancel();
    try { await queued.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("canceled action succeeded"); }
    catch (OperationCanceledException) when (cancelQueued.IsCancellationRequested) { }
    var next = local.ExecuteAsync(desktop, new ListWindows(), leaseId, default);
    Check(!next.IsCompleted && desktop.Executions == 0, "a new request still waits on the same decision");
    local.Continue(decision);
    await next.WaitAsync(TimeSpan.FromSeconds(2));
    Check(desktop.Last is ListWindows && desktop.Executions == 0 && !watch.End.Task.IsCompleted,
        "Continue uses the same hold without replaying the canceled request");
    local.Deny(local.Intervene(1, "mouse")!, "请停止");
    var notification = await watch.End.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(notification.Event == "preempted" && notification.Takeover?.Comment == "请停止",
        "a later takeover reaches the original subscriber after request cancellation");
}

// PowerShell and file transfer work without a foreground lease on a non-loopback listener.
var lan = new Settings("0.0.0.0", FreePort(), secret);
Check(lan.AllowShell, "shell enabled by default");
await using (var server = new Server(lan, backend))
{
    await server.StartAsync();
    server.Resume();
    using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{lan.Port}") };
    Check((await client.PostAsJsonAsync("/v1/powershell", new { command = "whoami" })).StatusCode == HttpStatusCode.Unauthorized, "powershell requires auth");

    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
    Check((await client.PostAsJsonAsync("/v1/powershell", new { command = "Get-Date", workingDirectory = @"C:\Users" })).IsSuccessStatusCode
        && backend.Last is RunShellCommand("Get-Date", @"C:\Users") { Shell: "powershell" }, "powershell without mutex");
    foreach (var path in new[] { "/v1/cmd", "/v1/pwsh" })
    {
        using var response = await client.PostAsJsonAsync(path, new { command = "whoami" });
        Check(response.StatusCode == HttpStatusCode.NotFound && backend.Last is RunShellCommand("Get-Date", _),
            $"removed {path} returns 404 without dispatch when AllowShell=true");
    }

    // Client disconnect cancels running shell command cleanly
    backend.ResetWait();
    using (var abortCts = new CancellationTokenSource())
    {
        var pendingShell = client.PostAsJsonAsync("/v1/powershell", new { command = "wait" }, abortCts.Token);
        await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        abortCts.Cancel();
        try { await pendingShell; throw new Exception("Expected client cancel"); }
        catch (OperationCanceledException) { }
        await backend.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(true, "client disconnect cancels running shell command");
    }
    using (var getFile = await client.GetAsync("/v1/fs?path=" + Uri.EscapeDataString(@"C:\a.bin")))
        Check(getFile.IsSuccessStatusCode && getFile.Content.Headers.ContentType?.MediaType == "application/octet-stream"
            && (await getFile.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 1, 2, 3, 4 })
            && backend.Last is ReadFileCommand(@"C:\a.bin"), "fs read without mutex");
    using (var putContent = new ByteArrayContent(new byte[] { 9, 8, 7 }))
    {
        putContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var putFile = await client.PutAsync("/v1/fs?path=" + Uri.EscapeDataString(@"C:\b.bin"), putContent);
        Check(putFile.IsSuccessStatusCode && backend.Last is WriteFileCommand(@"C:\b.bin", _) &&
            backend.LastWriteBytes.SequenceEqual(new byte[] { 9, 8, 7 }), "fs write without mutex");
    }
    const long over25MiB = 26L * 1024 * 1024;
    using (var bigReq = new HttpRequestMessage(HttpMethod.Put, "/v1/fs?path=" + Uri.EscapeDataString(@"C:\big.bin")))
    {
        bigReq.Content = new StreamContent(new ZeroStream(over25MiB), 65536);
        bigReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        bigReq.Content.Headers.ContentLength = over25MiB;
        using var bigResp = await client.SendAsync(bigReq);
        Check(bigResp.IsSuccessStatusCode && backend.LastWriteLength == over25MiB, "fs write >25 MiB streams cleanly without size cap");
    }
    using (var bigGet = await client.GetAsync("/v1/fs?path=" + Uri.EscapeDataString(@"C:\big.bin"), HttpCompletionOption.ResponseHeadersRead))
    {
        await using var s = await bigGet.Content.ReadAsStreamAsync();
        long total = 0;
        byte[] buf = new byte[65536];
        int r;
        while ((r = await s.ReadAsync(buf)) > 0) total += r;
        Check(bigGet.IsSuccessStatusCode && total == over25MiB, "fs read >25 MiB streams cleanly without size cap");
    }
    Check((await client.GetAsync("/v1/fs")).StatusCode == HttpStatusCode.BadRequest, "fs missing path");

    foreach (var invalid in new object[] {
        new { command = "" }, new { command = "   " }, new { command = (string?)null },
        new { command = new string('x', 8193) },
        new { command = "echo hi", timeoutSeconds = 30 },
        new { command = "echo hi", workingDirectory = "   " },
        new { command = "echo hi", workingDirectory = new string('x', 1025) },
        new { command = "echo hi", shell = "powershell" },
        new { command = "echo hi", shell = "cmd" },
        new { command = "echo hi", shell = "pwsh" },
        new { command = "echo hi", extra = 1 } })
        Check((await client.PostAsJsonAsync("/v1/powershell", invalid)).StatusCode == HttpStatusCode.BadRequest, "reject invalid shell request");

    foreach (var path in new[] { @"C:\wait.bin", @"C:\slow-stream.bin" })
    {
        server.Resume();
        backend.ResetWait();
        var pendingRead = client.GetAsync("/v1/fs?path=" + Uri.EscapeDataString(path));
        await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        server.Pause();
        await backend.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var interrupted = await pendingRead.WaitAsync(TimeSpan.FromSeconds(5));
        Check(interrupted.StatusCode == HttpStatusCode.ServiceUnavailable &&
            (await interrupted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString() == "Desktop access is paused.",
            $"pause before the first byte returns a complete JSON error for {path}");
    }
    Check((await client.PostAsJsonAsync("/v1/powershell", new { command = "whoami" })).StatusCode == HttpStatusCode.ServiceUnavailable, "pause blocks shell");
}

Console.WriteLine($"{passed} checks passed.");

sealed class ManualContext : SynchronizationContext
{
    private readonly Queue<Action> pending = new();
    public override void Post(SendOrPostCallback callback, object? state) => pending.Enqueue(() => callback(state));
    public void Drain()
    {
        while (pending.TryDequeue(out var action)) action();
    }
}

sealed class TestForegroundHost : IForegroundHost
{
    public int Acquires, Releases;
    public long LastAcquiredGen, LastReleasedGen;
    public ForegroundTask? CurrentTask;
    public Action? Probing, Activating, Updating;
    public TaskCompletionSource? Released;
    public volatile bool InputHeld;
    public bool IsInputHeld()
    {
        Probing?.Invoke();
        return InputHeld;
    }
    public bool TryAcquire(long generation, ForegroundTask task)
    {
        if (generation <= LastAcquiredGen) throw new Exception("foreground generation did not advance");
        Acquires++;
        LastAcquiredGen = generation;
        Activating?.Invoke();
        if (InputHeld) return false;
        CurrentTask = task;
        return true;
    }
    public void OnTaskChanged(long generation, ForegroundTask task)
    {
        if (generation != LastAcquiredGen) throw new Exception("bad foreground generation");
        Updating?.Invoke();
        CurrentTask = task;
    }
    public void OnReleased(long generation) { Releases++; LastReleasedGen = generation; Released?.TrySetResult(); }
}

sealed class TestDesktop : IDesktop
{
    public Command? Last;
    public int Executions;
    public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Action? BeforeSuccess;
    public CancellationToken WaitToken;
    public byte[] LastWriteBytes = [];
    public long LastWriteLength;
    public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void ResetWait()
    {
        Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public async Task<object> ExecuteAsync(Command command, CancellationToken cancel)
    {
        Last = command;
        if (command is TypeText("drain"))
        {
            Executions++;
            WaitToken = cancel;
            Started.TrySetResult();
            await Finish.Task;
        }
        if (command is TypeText("stall"))
        {
            using var registration = cancel.Register(() => Canceled.TrySetResult());
            Started.TrySetResult();
            await Continue.Task;
        }
        if (command is TypeText("wait") or RunShellCommand("wait", _) or ReadFileCommand(@"C:\wait.bin"))
        {
            WaitToken = cancel;
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancel); }
            catch (OperationCanceledException) { Canceled.TrySetResult(); throw; }
        }
        if (command is Screenshot) return new byte[] { 137, 80, 78, 71 };
        if (command is ReadFileCommand(@"C:\slow-stream.bin"))
            return new StreamResult("application/octet-stream", new WaitingStream(Started, Canceled), 4096);
        if (command is ReadFileCommand(@"C:\big.bin"))
            return new StreamResult("application/octet-stream", new ZeroStream(26L * 1024 * 1024), 26L * 1024 * 1024);
        if (command is ReadFileCommand)
            return new StreamResult("application/octet-stream", new MemoryStream([1, 2, 3, 4]), 4);
        if (command is WriteFileCommand wf)
        {
            long total = 0;
            using var preview = new MemoryStream();
            byte[] buf = new byte[65536];
            int r;
            while ((r = await wf.Body.ReadAsync(buf, cancel)) > 0)
            {
                if (preview.Length < 1024) preview.Write(buf, 0, (int)Math.Min(r, 1024 - preview.Length));
                total += r;
            }
            LastWriteLength = total;
            LastWriteBytes = preview.ToArray();
            return new { path = wf.Path, size = total };
        }
        BeforeSuccess?.Invoke();
        return new { ok = true };
    }
}

sealed class WaitingStream(TaskCompletionSource started, TaskCompletionSource canceled) : MemoryStream
{
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        started.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, cancellationToken); }
        catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
    }
}

sealed class ZeroStream(long length) : Stream
{
    private long pos;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = (int)Math.Min(count, length - pos);
        if (n <= 0) return 0;
        Array.Clear(buffer, offset, n);
        pos += n;
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
