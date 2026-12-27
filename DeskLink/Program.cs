using DeskLink.Api;

namespace DeskLink;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, @"Local\DeskLink.Tray.1", out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        using var context = new Tray();
        Application.Run(context);
        GC.KeepAlive(mutex);
    }
}

internal sealed class Tray : ApplicationContext
{
    private readonly Desktop desktop = new();
    private readonly ForegroundHost foregroundHost = new();
    private readonly ForegroundGate foreground;
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem status = new() { Enabled = false };
    private readonly ToolStripMenuItem pause = new(Strings.PauseAccess);
    private readonly ToolStripMenuItem copy = new(Strings.CopyToken);
    private readonly Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
    private readonly NotifyIcon tray;
    private Preferences preferences = Preferences.Default();
    private Server? server;
    private bool paused;
    private bool editing;
    private bool exiting;

    internal Tray()
    {
        foreground = new ForegroundGate(foregroundHost);
        foregroundHost.Attach(foreground);
        menu.Items.Add(status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(pause);
        menu.Items.Add(copy);
        menu.Items.Add(Strings.SettingsMenu, null, (_, _) => Configure());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Strings.Exit, null, (_, _) => ExitThread());
        menu.Opening += (_, args) => { args.Cancel = editing || exiting; };
        pause.Click += (_, _) =>
        {
            paused = !paused;
            if (paused) server?.Pause();
            else server?.Resume();
            UpdateStatus();
        };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(preferences.Token); }
            catch { Alert(Strings.ClipboardBusy); }
        };
        tray = new NotifyIcon { ContextMenuStrip = menu, Icon = icon, Text = Strings.Starting, Visible = true };
        tray.DoubleClick += (_, _) => Configure();
        try
        {
            preferences = Preferences.Load();
            var ready = Preferences.Prepare(preferences.Validate());
            ready.Save();
            preferences = ready;
            Start();
        }
        catch (Exception e) { Alert(string.Format(Strings.ApiOffline, UiErrors.Describe(e))); }
        UpdateStatus();
    }

    private void Alert(string message) =>
        tray.ShowBalloonTip(5000, "DeskLink", message, ToolTipIcon.Warning);

    private void UpdateStatus()
    {
        var state = server == null ? Strings.Offline : paused ? Strings.Paused : Strings.Listening;
        status.Text = $"{state} · {preferences.Validate().Url}";
        tray.Text = string.Format(Strings.TrayStatus, state, preferences.Port);
        tray.Icon = server == null || paused ? SystemIcons.Warning : icon;
        pause.Text = paused ? Strings.ResumeAccess : Strings.PauseAccess;
        copy.Enabled = pause.Enabled = server != null;
    }

    private void Start()
    {
        var settings = preferences.Validate();
        try
        {
            server = new Server(settings, desktop, foreground);
            Task.Run(server.StartAsync).GetAwaiter().GetResult();
            if (!paused && !editing) server.Resume();
        }
        catch { Stop(); throw; }
    }

    private void Stop()
    {
        var old = server;
        server = null;
        old?.Pause();
        if (old != null) Task.Run(async () => await old.DisposeAsync()).GetAwaiter().GetResult();
    }

    private void Configure()
    {
        if (editing || exiting) return;
        editing = true;
        server?.Pause();
        try
        {
            using var dialog = new SettingsDialog(preferences, icon);
            if (dialog.ShowDialog() != DialogResult.OK) return;
            var next = Preferences.Prepare(dialog.Result!);
            var previous = preferences;
            var restart = server != null;
            Stop();
            try
            {
                preferences = next;
                Start();
                next.Save();
            }
            catch
            {
                Stop();
                preferences = previous;
                if (restart) Start();
                throw;
            }
        }
        catch (Exception e)
        {
            MessageBox.Show(string.Format(Strings.ApplyFailed, UiErrors.Describe(e)),
                "DeskLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            editing = false;
            if (!paused) server?.Resume();
            UpdateStatus();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !exiting)
        {
            exiting = true;
            tray.Visible = false;
            Stop();
            foregroundHost.Dispose();
            desktop.Dispose();
            tray.Dispose();
            menu.Dispose();
            icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
