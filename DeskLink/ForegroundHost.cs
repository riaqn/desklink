using System.Runtime.InteropServices;
using DeskLink.Api;

namespace DeskLink;

internal sealed partial class ForegroundHost : IForegroundHost, IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const uint LlmhfInjected = 0x01;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;
    private const uint WdaExcludeFromCapture = 0x11;

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public PointStruct Pt;
        public uint MouseData, Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdllHookStruct
    {
        public uint VkCode, ScanCode, Flags, Time;
        public nuint Extra;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private readonly HookProc mouseProc;
    private readonly HookProc keyProc;
    private readonly WinEventProc desktopProc;
    private readonly List<OverlayForm> overlays = [];
    private System.Windows.Forms.Timer? countdown;
    private Control? marshal;
    private ForegroundGate? gate;
    private ForegroundTask? currentTask;
    private nint mouseHook;
    private nint keyHook;
    private DialogEscape escape = new();
    private nint desktopHook;
    // Only the guard thread touches this. Remember a release even if its
    // callback runs before the matching activation reaches the UI queue.
    private long generation;
    private volatile bool disposed;

    public ForegroundHost()
    {
        mouseProc = OnMouse;
        keyProc = OnKey;
        desktopProc = (hook, _, _, _, _, _, _) =>
        {
            if (hook == desktopHook && intervention != null) gate!.Deny(intervention);
        };
        thread = new Thread(RunLoop) { Name = "Foreground guard", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
    }

    public void Attach(ForegroundGate owner) => gate = owner;

    private void RunLoop()
    {
        var anchor = new Control();
        _ = anchor.Handle;
        marshal = anchor;
        ready.Set();
        try
        {
            Application.Run();
        }
        finally
        {
            TeardownOnUiThread();
            anchor.Dispose();
        }
    }

    private Control Guard => !disposed && marshal is { IsHandleCreated: true } target
        ? target : throw ApiError.Conflict("The foreground guard is unavailable.");

    public bool IsInputHeld()
    {
        for (int key = 1; key <= 0xFE; key++)
            if (GetAsyncKeyState(key) < 0) return true;
        return false;
    }

    public bool TryAcquire(long gen, ForegroundTask task) =>
        Guard.Invoke(() => ActivateOnUiThread(gen, task));

    public void OnTaskChanged(long gen, ForegroundTask task)
    {
        Guard.Invoke(() =>
        {
            if (gen != generation || currentTask == null) return;
            currentTask = task;
            foreach (var overlay in overlays) overlay.SetTask(task);
        });
    }

    public void OnReleased(long gen)
    {
        if (disposed || marshal is not { IsHandleCreated: true } target) return;
        try { target.BeginInvoke(() => TeardownIfCurrent(gen)); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private bool ActivateOnUiThread(long gen, ForegroundTask task)
    {
        if (gen <= generation) throw ApiError.Conflict("The foreground session ended.");
        generation = gen;
        TeardownOnUiThread();
        // Show the banner only after all hooks are listening.
        var seconds = gate!.BannerSeconds(gen);
        foreach (var screen in Screen.AllScreens)
            overlays.Add(new OverlayForm(screen.Bounds, task, seconds));
        foreach (var form in overlays) _ = form.Handle;
        var module = GetModuleHandle(null);
        mouseHook = SetWindowsHookEx(WhMouseLl, mouseProc, module, 0);
        keyHook = SetWindowsHookEx(WhKeyboardLl, keyProc, module, 0);
        desktopHook = SetWinEventHook(DesktopSwitch, DesktopSwitch, 0, desktopProc, 0, 0, 0);
        if (mouseHook == 0 || keyHook == 0 || desktopHook == 0)
        {
            TeardownOnUiThread();
            throw ApiError.Conflict("Windows could not install foreground input hooks.");
        }
        // A press can arrive between the gate's probe and hook installation.
        // The gate also tracks presses that arrive after this second scan.
        if (IsInputHeld())
        {
            TeardownOnUiThread();
            return false;
        }
        currentTask = task;
        Input.StartHold();
        escape = new();
        for (int i = 0; i < overlays.Count; i++) overlays[i].Show();
        // Only the gate owns the deadline. Sample it for all displays together,
        // including after the client extends or refreshes its current lease.
        countdown = new System.Windows.Forms.Timer { Interval = 200 };
        countdown.Tick += (_, _) =>
        {
            int remaining = gate.BannerSeconds(gen);
            if (remaining == 0) return;
            foreach (var overlay in overlays) overlay.SetRemaining(remaining);
        };
        countdown.Start();
        return true;
    }

    private void TeardownIfCurrent(long gen)
    {
        if (gen < generation) return;
        generation = gen;
        TeardownOnUiThread();
    }

    private void TeardownOnUiThread()
    {
        currentTask = null;
        countdown?.Dispose();
        countdown = null;
        if (mouseHook != 0) { UnhookWindowsHookEx(mouseHook); mouseHook = 0; }
        if (keyHook != 0) { UnhookWindowsHookEx(keyHook); keyHook = 0; }
        if (desktopHook != 0) { UnhookWinEvent(desktopHook); desktopHook = 0; }
        CloseIntervention();
        foreach (var form in overlays)
        {
            try { form.Close(); form.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        overlays.Clear();
    }

    private nint OnMouse(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
            var own = (info.Flags & LlmhfInjected) != 0 && info.Extra == Input.Tag;
            if (own)
            {
                if ((uint)wParam != 0x0200) Input.Observed();
            }
            else
            {
                bool pressed = (uint)wParam is 0x0201 or 0x0204 or 0x0207 or 0x020B; // left, right, middle or X
                if (InterceptInput("mouse", pressed, out var active)) return 1;
                if (active != null)
                {
                    // Scrolling can affect an inactive window. Only the guard
                    // thread owns the dialog, its menus and the shades.
                    if ((uint)wParam is 0x020A or 0x020E) return 1;
                    if (pressed && intervention is { } pending &&
                        !WindowManager.SameThreadAt(new Point(info.Pt.X, info.Pt.Y), active.Handle))
                        gate!.Deny(pending);
                    else active.Presses.ObserveMouse((uint)wParam, info.MouseData);
                }
            }
        }
        return CallNextHookEx(mouseHook, code, wParam, lParam);
    }

    private nint OnKey(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KbdllHookStruct>(lParam);
            var own = (info.Flags & LlkhfInjected) != 0 && info.Extra == Input.Tag;
            if (own) Input.Observed();
            else
            {
                bool up = (info.Flags & LlkhfUp) != 0;
                bool blocked = InterceptInput("keyboard", !up, out var active);
                if (info.VkCode == (uint)Keys.Escape)
                {
                    // Observe even blocked presses during setup and cooldown.
                    if (escape.Intercept(up, gate!, active == null ? null : intervention)) return 1;
                }
                else if (active != null)
                {
                    bool focused = active.HasForeground;
                    if (!up && InterventionKeys.TakesOver(info.VkCode, focused)) gate!.Deny(intervention!);
                    else if (!active.Presses.AllowKey(info.VkCode, up, focused)) return 1;
                }
                if (blocked) return 1;
            }
        }
        return CallNextHookEx(keyHook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (marshal is { IsHandleCreated: true } target)
        {
            try { target.BeginInvoke(Application.ExitThread); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
        thread.Join(TimeSpan.FromSeconds(2));
        ready.Dispose();
    }

    // During a decision a non-activating shade absorbs clicks outside the dialog.
    private abstract class GuardForm : Form
    {
        private const int WsExLayered = 0x00080000;
        private const int WsExTransparent = 0x00000020;
        private const int WsExTopMost = 0x00000008;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;
        protected readonly Rectangle screenBounds;

        private readonly bool passThrough;

        protected GuardForm(Rectangle screenBounds, bool passThrough = true)
        {
            this.screenBounds = screenBounds;
            this.passThrough = passThrough;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= WsExLayered | WsExTopMost | WsExNoActivate | WsExToolWindow;
                if (passThrough) p.ExStyle |= WsExTransparent;
                return p;
            }
        }

        protected abstract void PositionForCurrentDpi();

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            PositionForCurrentDpi();
            SetWindowDisplayAffinity(Handle, WdaExcludeFromCapture);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            PositionForCurrentDpi();
        }
    }

    private sealed class ScreenTintForm : GuardForm
    {
        public ScreenTintForm(Rectangle screenBounds) : base(screenBounds, passThrough: false)
        {
            BackColor = Color.FromArgb(69, 12, 12);
            // Establish z-order behind the dialog without tinting during startup.
            Opacity = 0;
            Bounds = screenBounds;
        }

        protected override void PositionForCurrentDpi() => Bounds = screenBounds;

        public void ShowTint() => Opacity = 0.38;

        protected override void WndProc(ref Message m)
        {
            // Let the shade receive clicks without activating or taking capture.
            if (m.Msg == 0x0021) m.Result = 3; // WM_MOUSEACTIVATE → MA_NOACTIVATE
            else if (m.Msg is < 0x0201 or > 0x020E) base.WndProc(ref m);
        }
    }

    private sealed class OverlayForm : GuardForm
    {
        private readonly Label task = new()
        {
            AutoSize = true, UseMnemonic = false, Margin = Padding.Empty,
            TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White,
            BackColor = Color.FromArgb(52, 16, 20)
        };

        private ForegroundTask banner;
        private bool restoring;
        private int remaining;

        public OverlayForm(Rectangle screenBounds, ForegroundTask banner, int seconds) : base(screenBounds)
        {
            this.banner = banner;
            remaining = seconds;
            BackColor = Color.FromArgb(239, 68, 68);
            SetPaused(false);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
            task.Font = font;
            task.Disposed += (_, _) => font.Dispose();
            Controls.Add(task);
            SizeChanged += (_, _) => CenterBanner();
            PositionForCurrentDpi();
            RenderText();
        }

        // Showing a hidden WinForms window can raise a foreground event even
        // with WS_EX_NOACTIVATE. Keep this click-through window in place.
        public void SetPaused(bool paused) => Opacity = paused ? 0 : 0.92;

        public void SetTask(ForegroundTask banner, bool restoring = false)
        {
            this.banner = banner;
            this.restoring = restoring;
            RenderText();
        }

        public void SetRemaining(int seconds)
        {
            if (remaining == seconds) return;
            remaining = seconds;
            RenderText();
        }

        private void RenderText() => task.Text = ForegroundText.Banner(banner, remaining, restoring);

        protected override void PositionForCurrentDpi()
        {
            var border = LogicalToDeviceUnits(2);
            Padding = new Padding(border);
            task.Location = new Point(border, border);
            task.Padding = new Padding(LogicalToDeviceUnits(26), LogicalToDeviceUnits(9),
                LogicalToDeviceUnits(26), LogicalToDeviceUnits(9));
            task.MaximumSize = new Size(screenBounds.Width - Padding.Horizontal, 0);
            CenterBanner();
        }

        private void CenterBanner() => Location = new Point(
            screenBounds.Left + (screenBounds.Width - Width) / 2, screenBounds.Top + LogicalToDeviceUnits(14));
    }
}
