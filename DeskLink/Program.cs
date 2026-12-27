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
    private readonly Listener listener;
    private readonly ContextMenuStrip menu = new();
    private readonly Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
    private readonly NotifyIcon tray;
    private bool editing;
    private bool exiting;

    internal Tray()
    {
        var foreground = new ForegroundGate(foregroundHost);
        foregroundHost.Attach(foreground);
        static void Save(Settings settings) => Preferences.Prepare(settings).Save();
        Listener CreateListener(Settings settings) => new(settings, desktop, foreground, Save);
        menu.Items.Add(Strings.SettingsMenu, null, (_, _) => Configure());
        menu.Items.Add(Strings.Exit, null, (_, _) => ExitThread());
        menu.Opening += (_, args) => { args.Cancel = editing || exiting; };
        tray = new NotifyIcon { ContextMenuStrip = menu, Icon = icon, Text = Strings.Starting, Visible = true };
        tray.DoubleClick += (_, _) => Configure();
        try
        {
            listener = CreateListener(Preferences.Load().Validate());
            Save(listener.Current);
            listener.Start();
        }
        catch (Exception e)
        {
            listener ??= CreateListener(Preferences.Default().Validate());
            tray.ShowBalloonTip(5000, "DeskLink", string.Format(Strings.ApiOffline, UiErrors.Describe(e)), ToolTipIcon.Warning);
        }
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var state = listener.IsRunning ? Strings.Listening : Strings.Offline;
        tray.Text = string.Format(Strings.TrayStatus, state, listener.Current.Url);
        tray.Icon = listener.IsRunning ? icon : SystemIcons.Warning;
    }

    private void Configure()
    {
        if (editing || exiting) return;
        editing = true;
        try
        {
            using var dialog = new SettingsDialog(listener.Current, icon);
            listener.Apply(dialog.ShowDialog() == DialogResult.OK ? dialog.Result : null);
        }
        catch (Exception e)
        {
            MessageBox.Show(string.Format(Strings.ApplyFailed, UiErrors.Describe(e)),
                "DeskLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            editing = false;
            UpdateStatus();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !exiting)
        {
            exiting = true;
            tray.Visible = false;
            listener.Dispose();
            foregroundHost.Dispose();
            desktop.Dispose();
            tray.Dispose();
            menu.Dispose();
            icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
