using System.Runtime.InteropServices;
using DeskLink.Api;

namespace DeskLink;

internal sealed partial class ForegroundHost
{
    // Accessed only on the guard's STA. The hooks never wait for the worker,
    // create windows or run a nested modal message loop.
    private ForegroundGate.Intervention? intervention;
    private InterventionDialog? dialog;
    private readonly List<ScreenTintForm> shades = [];

    private const uint DesktopSwitch = 0x0020; // EVENT_SYSTEM_DESKTOPSWITCH
    private delegate void WinEventProc(nint hook, uint evt, nint window, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(
        uint first, uint last, nint module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);

    private bool InterceptInput(string input, bool pressed, out InterventionDialog? active)
    {
        // Only route events to a live dialog. A released hold can still
        // have a visible form while teardown is queued on the guard.
        active = null;
        if (intervention is { } pending)
        {
            if (pending.IsFinished) return false;
            if (dialog == null) return true;
            if (dialog.Answered) return dialog.Resuming;
            active = dialog;
            active.OnLocalInput();
            return false;
        }
        var decision = gate?.Intervene(generation, input, pressed);
        if (decision == null) return false;
        intervention = decision;
        try { Guard.BeginInvoke(() => _ = ShowDecisionAsync(decision)); }
        catch (Exception) { gate!.Deny(decision); }
        return true;
    }

    private async Task ShowDecisionAsync(ForegroundGate.Intervention decision)
    {
        if (decision != intervention || decision.IsFinished) return;
        bool resume = false;
        string? comment = null;
        InterventionDialog? form = null;
        try
        {
            // A native batch can already be in Windows, e.g. a drag. Do not
            // expose a button to its final mouse-up. Limit how long we block local input.
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            {
                await decision.Ready.WaitAsync(deadline.Token);
                if (decision.IsFinished) return;
                await Input.WaitForDrainAsync(deadline.Token);
            }
            if (decision.IsFinished || currentTask == null || !WindowManager.GetCursorPos(out var cursor)) return;
            // Prepare the dialog before replacing the banners with shades.
            form = new InterventionDialog(currentTask);
            SetWindowDisplayAffinity(form.Handle, WdaExcludeFromCapture);
            if (decision.IsFinished) return;
            foreach (var banner in overlays) banner.SetPaused(true);
            foreach (var screen in Screen.AllScreens)
            {
                var shade = new ScreenTintForm(screen.Bounds);
                shades.Add(shade);
                shade.Show();
            }
            if (decision.IsFinished) return;
            form.Show();
            if (decision.IsFinished) return;
            form.ClaimForeground();
            foreach (var shade in shades) shade.ShowTint();
            dialog = form;
            var (choice, note) = await form.DecideAsync();
            if (decision != intervention || decision.IsFinished) return;
            if (choice == InterventionChoice.Deny)
            {
                comment = note;
                return;
            }
            // Block input through teardown and cursor restoration. Check focus
            // right before dismissal, since disposing a shade can dispatch events.
            RemoveShades();
            if (decision.IsFinished) return;
            if (!form.CanResume(choice)) return;
            dialog = null;
            form.Dismiss();
            if (decision.IsFinished) return;
            Input.MouseAction(new DeskLink.Api.Mouse("move", cursor.X, cursor.Y), CancellationToken.None);
            if (choice == InterventionChoice.Continue)
            {
                ShowBanners(restoring: true);
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            else await Task.Yield();
            if (decision.IsFinished) return;
            if (!WindowManager.GetCursorPos(out var restored) || restored != cursor) return;
            ShowBanners(restoring: false);
            resume = true;
        }
        catch (Exception)
        {
            // Timeout, missing display, activation failure or shutdown: yield.
        }
        finally
        {
            if (decision == intervention)
            {
                CloseIntervention();
                if (resume) gate!.Continue(decision);
                else gate!.Deny(decision, comment);
            }
            form?.Dispose();
        }
    }

    private void ShowBanners(bool restoring)
    {
        if (currentTask == null) return;
        foreach (var banner in overlays)
        {
            banner.SetTask(currentTask, restoring);
            banner.SetPaused(false);
        }
    }

    private void RemoveShades()
    {
        foreach (var shade in shades) shade.Dispose();
        shades.Clear();
    }

    private void CloseIntervention()
    {
        intervention = null;
        RemoveShades();
        if (dialog is { IsDisposed: false }) dialog.Dismiss();
        dialog = null;
    }
}
