using System.Runtime.InteropServices;
using DeskLink.Api;

namespace DeskLink;

internal sealed class SettingsDialog : Form
{
    private readonly ComboBox address = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly NumericUpDown port = new() { Minimum = 1, Maximum = 65535, Width = 112 };
    private readonly CheckBox shell = new() { Text = Strings.EnableShell, AutoSize = true, MaximumSize = new Size(452, 0) };
    internal Settings? Result { get; private set; }
    internal bool? StartupChange { get; private set; }

    public SettingsDialog(Settings current, Icon icon, StartupRegistration startup)
    {
        var edit = new SettingsEdit(current);
        Text = Strings.SettingsTitle;
        Icon = icon;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MaximizeBox = MinimizeBox = false;
        var layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(18),
            ColumnCount = 1, Dock = DockStyle.Fill
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 460));
        Controls.Add(layout);
        void Add(Control control)
        {
            var row = layout.RowCount++;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, row);
        }
        static Label LabelFor(string text) => new() { Text = text, AutoSize = true, Margin = new(3, 10, 3, 3) };

        address.Items.AddRange(new[] { "127.0.0.1", "::1" }.Concat(Settings.LocalAddresses().Select(a => a.ToString()))
            .Append("0.0.0.0").Append("::").Distinct().ToArray());
        address.Text = current.Address.ToString();
        port.Value = current.Port;
        var endpoint = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty
        };
        endpoint.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        endpoint.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        endpoint.Controls.Add(LabelFor(Strings.ListeningAddress), 0, 0);
        endpoint.Controls.Add(LabelFor(Strings.Port), 1, 0);
        endpoint.Controls.Add(address, 0, 1);
        endpoint.Controls.Add(port, 1, 1);
        Add(endpoint);

        var tokenRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new(0, 7, 0, 7) };
        tokenRow.Controls.Add(new Label { Text = Strings.BearerToken, AutoSize = true, Anchor = AnchorStyles.Left });
        var regenerate = new Button { Text = Strings.RegenerateAndCopy, AutoSize = true };
        tokenRow.Controls.Add(regenerate);
        Add(tokenRow);

        var startAtSignIn = new CheckBox { Text = Strings.StartAtSignIn, AutoSize = true, MaximumSize = new Size(452, 0) };
        try { startAtSignIn.Checked = startup.IsEnabled(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            startAtSignIn.Enabled = false;
            startAtSignIn.Text = Strings.StartupUnavailable;
        }
        var originalStartup = startAtSignIn.Checked;
        Add(startAtSignIn);

        shell.Checked = current.AllowShell;
        Add(shell);
        Add(new Label { Text = Strings.ShellWarning, AutoSize = true, MaximumSize = new Size(452, 0) });
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
            Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0) };
        var apply = new Button { Text = Strings.RestartToApply, AutoSize = true, Enabled = false };
        var cancel = new Button { Text = Strings.Cancel, DialogResult = DialogResult.Cancel, AutoSize = true };
        void UpdateChanges(object? sender, EventArgs e)
        {
            // Reading Value here would commit a partially typed port.
            var restart = edit.HasChanges(address.Text, port.Text, shell.Checked);
            var startupChanged = startAtSignIn.Checked != originalStartup;
            apply.Text = startupChanged && !restart ? Strings.Apply : Strings.RestartToApply;
            apply.Enabled = restart || startupChanged;
        }
        address.TextChanged += UpdateChanges;
        port.TextChanged += UpdateChanges;
        startAtSignIn.CheckedChanged += UpdateChanges;
        shell.CheckedChanged += UpdateChanges;
        regenerate.Click += (sender, e) =>
        {
            try
            {
                edit.RegenerateAndCopy(Clipboard.SetText);
                UpdateChanges(sender, e);
            }
            catch (ExternalException) { MessageBox.Show(this, Strings.ClipboardBusy, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        apply.Click += (_, _) =>
        {
            try
            {
                if (edit.HasChanges(address.Text, port.Text, shell.Checked))
                    Result = edit.Build(address.Text, (int)port.Value, shell.Checked);
                StartupChange = startAtSignIn.Checked != originalStartup ? startAtSignIn.Checked : null;
                DialogResult = DialogResult.OK;
            }
            catch (ArgumentException e) { MessageBox.Show(this, UiErrors.Describe(e), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        footer.Controls.AddRange([cancel, apply]);
        Add(footer);
        AcceptButton = apply;
        CancelButton = cancel;
    }
}
