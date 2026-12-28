using DeskLink.Api;

namespace DeskLink;

internal enum InterventionChoice { Deny, Continue, AutoContinue }

internal sealed class InterventionDialog : Form
{
    private readonly TaskCompletionSource<(InterventionChoice, string?)> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const int CountdownMs = 10_000;
    private long deadline;
    private bool automatic = true;
    private readonly Label intent = new()
    {
        AutoSize = true, MaximumSize = new Size(265, 0), Margin = Padding.Empty,
        UseMnemonic = false, ForeColor = Color.FromArgb(30, 41, 59)
    };
    private readonly TextBox reason = new()
    {
        Width = 190, MaxLength = 240, AccessibleName = Strings.TakeoverReason,
        Margin = new Padding(12, 0, 12, 0), Anchor = AnchorStyles.Left,
        BorderStyle = BorderStyle.None
    };
    private readonly Button resume = new()
    {
        Text = Strings.ContinueButton, Height = 40, Margin = new Padding(0, 0, 0, 9),
        Anchor = AnchorStyles.Left | AnchorStyles.Right,
        BackColor = Color.FromArgb(21, 93, 179), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
    };

    private readonly InterventionFocus focus = new(WindowManager.GetForegroundWindow());
    // Show above the shades even if Windows declines our activation request.
    protected override bool ShowWithoutActivation => true;
    internal InterventionKeys Presses { get; }
    internal bool Answered => answer.Task.IsCompleted;
    internal bool Resuming => !deactivated && Answered && answer.Task.Result.Item1 != InterventionChoice.Deny;
    internal void OnLocalInput() => automatic = false;

    internal bool HasForeground => IsHandleCreated && Visible && WindowManager.GetForegroundWindow() == Handle;

    internal bool CanResume(InterventionChoice choice) =>
        !deactivated && IsHandleCreated && Visible &&
        focus.CanResume(WindowManager.GetForegroundWindow(), Handle, choice == InterventionChoice.AutoContinue);

    private void YieldControl() => answer.TrySetResult((InterventionChoice.Deny, null));
    private bool deactivated;

    internal void Dismiss()
    {
        answer.TrySetResult((InterventionChoice.Deny, null));
        Close();
    }

    internal async Task<(InterventionChoice Choice, string? Comment)> DecideAsync()
    {
        deadline = Environment.TickCount64 + CountdownMs;
        // A dialog which has never activated won't receive Deactivate when
        // the user switches apps. Keep checking even after countdown input.
        using var animation = new System.Windows.Forms.Timer { Interval = 33 };
        bool paintedSolid = false;
        animation.Tick += (_, _) =>
        {
            if (!focus.Observe(WindowManager.GetForegroundWindow(), Handle))
                YieldControl();
            else if (automatic && Environment.TickCount64 >= deadline)
                answer.TrySetResult((InterventionChoice.AutoContinue, null));
            else if (!paintedSolid)
            {
                resume.Invalidate();
                paintedSolid = !automatic;
            }
        };
        animation.Start();
        return await answer.Task;
    }

    private void PaintCountdown(object? sender, PaintEventArgs e)
    {
        if (!automatic || deadline == 0) return;
        var bounds = resume.ClientRectangle;
        long left = Math.Clamp(deadline - Environment.TickCount64, 0, CountdownMs);
        int width = (int)(bounds.Width * left / CountdownMs);
        using var fill = new SolidBrush(resume.BackColor);
        e.Graphics.Clear(Color.FromArgb(25, 48, 83));
        e.Graphics.FillRectangle(fill, 0, 0, width, bounds.Height);
        TextRenderer.DrawText(e.Graphics, resume.Text, resume.Font, bounds, resume.ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    internal InterventionDialog(ForegroundTask task)
    {
        SuspendLayout();
        Text = Strings.InterventionTitle;
        BackColor = Color.White;
        FormBorderStyle = FormBorderStyle.None;
        ControlBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);

        var layout = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill
        };
        Controls.Add(layout);
        var text = ForegroundText.Interruption(task);
        var headingFont = new Font(Font.FontFamily, 11.5f, FontStyle.Bold);
        var heading = new Label
        {
            Text = text.Heading, UseMnemonic = false,
            AutoSize = true, MaximumSize = new Size(388, 0), Margin = new Padding(0, 0, 0, 12),
            Font = headingFont
        };
        AccessibleDescription = heading.Text;
        heading.Disposed += (_, _) => headingFont.Dispose();
        layout.Controls.Add(heading);
        var taskRow = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 18)
        };
        taskRow.Controls.Add(new Label
        {
            Text = Strings.TaskLabel, AutoSize = true, Margin = new Padding(0, 0, 4, 0),
            ForeColor = Color.FromArgb(71, 85, 105)
        });
        var intentFont = new Font(Font, FontStyle.Bold);
        intent.Font = intentFont;
        intent.Disposed += (_, _) => intentFont.Dispose();
        intent.Text = text.Intent;
        taskRow.Controls.Add(intent);
        layout.Controls.Add(taskRow);
        layout.Controls.Add(resume);
        var refusal = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Margin = Padding.Empty, BorderStyle = BorderStyle.FixedSingle
        };
        var deny = new Button
        {
            Text = Strings.TakeOverButton, AutoSize = true, MinimumSize = new Size(174, 38),
            Margin = Padding.Empty, FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(155, 34, 39), BackColor = Color.FromArgb(255, 235, 235)
        };
        deny.FlatAppearance.BorderSize = resume.FlatAppearance.BorderSize = 0;
        resume.Paint += PaintCountdown;
        Presses = new(() => answer.TrySetResult((InterventionChoice.Continue, null)));
        resume.Click += (_, _) => Presses.RequestContinue();
        reason.PlaceholderText = reason.AccessibleName;
        deny.Click += (_, _) => answer.TrySetResult((InterventionChoice.Deny, reason.Text));
        refusal.Controls.AddRange([reason, deny]);
        layout.Controls.Add(refusal);
        layout.Controls.Add(new Label
        {
            Text = Strings.EscapeHint, AutoSize = true,
            Margin = new Padding(0, 9, 0, 0), ForeColor = Color.FromArgb(71, 85, 105)
        });
        ActiveControl = resume;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(true);
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing && !Answered) e.Cancel = true;
        };
        Activated += (_, _) =>
        {
            if (Visible) focus.Observe(WindowManager.GetForegroundWindow(), Handle);
        };
        Deactivate += (_, _) =>
        {
            // WinForms can activate and deactivate the hidden form while
            // creating the screen shades, before it ever owns foreground.
            if (!focus.WasForeground) return;
            deactivated = true;
            YieldControl();
        };
        FormClosed += (_, _) => answer.TrySetResult((InterventionChoice.Deny, null));
    }
}
