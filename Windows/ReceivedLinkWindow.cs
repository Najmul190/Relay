static class ReceivedLinkWindow
{
    public static bool Confirm(IWin32Window owner, Uri address)
    {
        using var window = new Form
        {
            Text = "Received link · Relay",
            ClientSize = new Size(480, 200),
            MinimumSize = new Size(420, 230),
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            MaximizeBox = false,
            MinimizeBox = false,
            AutoScaleMode = AutoScaleMode.Dpi
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var host = new Label { Text = address.IdnHost, AutoEllipsis = true, Dock = DockStyle.Top, Height = 22, AccessibleName = "Destination host" };
        var url = new TextBox
        {
            Text = address.AbsoluteUri, Multiline = true, ReadOnly = true, AccessibleName = "Web address",
            Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical
        };
        var open = new Button { Text = "&Open link", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "&Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.AddRange([cancel, open]);
        layout.Controls.Add(host, 0, 0);
        layout.Controls.Add(url, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        window.Controls.Add(layout);
        window.CancelButton = cancel;
        window.Shown += (_, _) =>
        {
            RelayTheme.Apply(window, RelayTheme.Current(), host, open);
            window.ActiveControl = cancel;
        };
        return window.ShowDialog(owner) == DialogResult.OK;
    }
}
