using System.Net;
using DeskLink.Api;

namespace DeskLink;

internal sealed class SettingsDialog : Form
{
    private readonly ComboBox address = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly NumericUpDown port = new() { Minimum = 1, Maximum = 65535, Width = 112 };
    private readonly TextBox token = new() { UseSystemPasswordChar = true, Dock = DockStyle.Fill };
    private readonly Label help = new() { AutoSize = true, MaximumSize = new Size(452, 0) };
    private readonly CheckBox shell = new() { Text = "Enable shell (PowerShell/cmd/pwsh) and file transfer", AutoSize = true };
    internal Settings? Result { get; private set; }

    public SettingsDialog(Preferences current, Icon icon)
    {
        Text = "DeskLink settings";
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
        void LabelFor(string text) => Add(new Label { Text = text, AutoSize = true, Margin = new(3, 10, 3, 3) });

        Add(new Label { Text = "API access is paused while settings are open.", AutoSize = true });
        LabelFor("Listening IP address");
        address.Items.AddRange(new[] { "127.0.0.1", "::1" }.Concat(Settings.LocalAddresses().Select(a => a.ToString()))
            .Append("0.0.0.0").Append("::").Distinct().ToArray());
        address.Text = current.Address;
        Add(address);
        LabelFor("Port");
        port.Value = current.Port;
        Add(port);
        LabelFor("Bearer token");
        token.Text = current.Token;
        Add(token);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        var generate = new Button { Text = "Generate new token", AutoSize = true };
        generate.Click += (_, _) => token.Text = Settings.GenerateToken();
        var show = new CheckBox { Text = "Show token", AutoSize = true, Anchor = AnchorStyles.Left };
        show.CheckedChanged += (_, _) => token.UseSystemPasswordChar = !show.Checked;
        buttons.Controls.AddRange([generate, show]);
        Add(buttons);
        help.Margin = new(3, 8, 3, 8);
        Add(help);
        shell.Checked = current.AllowShell;
        Add(shell);
        Add(new Label { AutoSize = true, MaximumSize = new Size(452,0),
            Text = "When enabled, token holders can run arbitrary PowerShell, pwsh, or cmd commands and read/write files as this Windows user." });
        address.TextChanged += (_, _) => UpdateHelp();
        UpdateHelp();
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
            Dock = DockStyle.Fill, Padding = new Padding(0, 10, 0, 0) };
        var save = new Button { Text = "Save", AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        save.Click += (_, _) =>
        {
            try
            {
                Result = new Settings(address.Text.Trim(), (int)port.Value, token.Text) { AllowShell = shell.Checked };
                DialogResult = DialogResult.OK;
            }
            catch (ArgumentException e) { MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        footer.Controls.AddRange([cancel, save]);
        Add(footer);
        AcceptButton = save;
        CancelButton = cancel;
    }

    private void UpdateHelp()
    {
        var valid = IPAddress.TryParse(address.Text.Trim(), out var ip);
        help.Text = !valid ? "Enter an IP address." : IPAddress.IsLoopback(ip!)
            ? "Local HTTP. Only clients on this PC can connect."
            : "Network HTTP. Anyone on the network with the token can control this PC. " +
              "Use only on a trusted private LAN or VPN. 0.0.0.0 and :: listen on all interfaces.";
    }
}
