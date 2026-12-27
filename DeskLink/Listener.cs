using DeskLink.Api;

namespace DeskLink;

// The tray serializes these calls on its UI thread.
internal sealed class Listener(Settings initial, IDesktop desktop, ForegroundGate foreground, Action<Settings> save) : IDisposable
{
    private Server? server;
    internal Settings Current { get; private set; } = initial;
    internal bool IsRunning => server != null;

    internal void Start() => Open(Current, persist: false);

    internal void Apply(Settings? next)
    {
        if (next == null || (Current.Address.Equals(next.Address) && Current.Port == next.Port &&
            Current.AllowShell == next.AllowShell && Current.Token == next.Token)) return;

        var wasRunning = IsRunning;
        Stop();
        try { Open(next, persist: true); }
        catch
        {
            if (wasRunning) Start();
            throw;
        }
    }

    private void Open(Settings settings, bool persist)
    {
        var candidate = new Server(settings, desktop, foreground);
        try
        {
            Task.Run(candidate.StartAsync).GetAwaiter().GetResult();
            // Bind first, then save before accepting requests with the new credentials.
            if (persist) save(settings);
            candidate.Resume();
        }
        catch
        {
            Close(candidate);
            throw;
        }
        server = candidate;
        Current = settings;
    }

    private static void Close(Server server) =>
        Task.Run(async () => await server.DisposeAsync()).GetAwaiter().GetResult();

    private void Stop()
    {
        var old = server;
        server = null;
        if (old != null) Close(old);
    }

    public void Dispose() => Stop();
}
