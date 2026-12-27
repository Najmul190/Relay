static class PhoneWindows
{
    sealed record AccessChoice(PhoneAccess Access, string Label)
    {
        public override string ToString() => Label;
    }

    public static TrustedPhone? Select(Hub hub, IWin32Window? owner = null)
    {
        var paired = hub.Phones();
        var phones = paired.Where(phone => phone.CanReceiveFromPc).ToArray();
        if (phones.Length == 1) return phones[0];
        if (phones.Length == 0)
        {
            var message = paired.Length == 0 ? "Pair an iPhone in Relay to send to it."
                : "Allow an iPhone to receive under Paired iPhones to send to it.";
            MessageBox.Show(owner, message, "Relay");
            return null;
        }

        using var window = Create("Choose an iPhone", out var layout);
        using var choices = ChoiceList();
        choices.Items.AddRange(phones);
        var send = new Button { Text = "Queue delivery", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        choices.SelectedIndexChanged += (_, _) => send.Enabled = choices.SelectedItem is TrustedPhone;
        layout.Controls.Add(new Label { Text = "Send to", AutoSize = true });
        layout.Controls.Add(choices);
        layout.Controls.Add(Actions(send, cancel));
        window.AcceptButton = send;
        window.CancelButton = cancel;
        return window.ShowDialog(owner) == DialogResult.OK ? choices.SelectedItem as TrustedPhone : null;
    }

    public static void Manage(Hub hub, Action pair, IWin32Window? owner = null)
    {
        using var window = Create("Paired iPhones", out var layout);
        using var choices = ChoiceList();
        var name = new TextBox { Dock = DockStyle.Fill, AccessibleName = "iPhone name", MaxLength = 40 };
        var rename = new Button { Text = "Save name", AutoSize = true };
        var revoke = new Button { Text = "Remove iPhone", AutoSize = true };
        var access = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Transfer permissions" };
        access.Items.AddRange([
            new AccessChoice(PhoneAccess.Both, "Send to PC and receive from PC"),
            new AccessChoice(PhoneAccess.SendOnly, "Send to PC only"),
            new AccessChoice(PhoneAccess.ReceiveOnly, "Receive from PC only")
        ]);
        var saveAccess = new Button { Text = "Save permissions", AutoSize = true };
        var add = new Button { Text = "Pair another iPhone…", AutoSize = true };
        var done = new Button { Text = "Done", AutoSize = true, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(new Label { Text = "Manage a paired iPhone", AutoSize = true });
        layout.Controls.Add(choices);
        layout.Controls.Add(name);
        layout.Controls.Add(Actions(rename, revoke));
        layout.Controls.Add(new Label { Text = "This iPhone can", AutoSize = true });
        layout.Controls.Add(access);
        layout.Controls.Add(Actions(saveAccess));
        layout.Controls.Add(Actions(add, done));
        window.CancelButton = done;

        void Update()
        {
            var current = choices.SelectedItem as TrustedPhone;
            name.Text = current?.Name ?? "";
            name.Enabled = rename.Enabled = revoke.Enabled = current != null;
            access.Enabled = current != null;
            access.SelectedItem = access.Items.Cast<AccessChoice>().FirstOrDefault(choice => choice.Access == current?.Access);
            saveAccess.Enabled = false;
        }
        void Refresh(string? select = null)
        {
            var devices = hub.Phones();
            add.Text = devices.Length == 0 ? "Pair iPhone…" : "Pair another iPhone…";
            choices.Items.Clear();
            choices.Items.AddRange(devices);
            var index = Array.FindIndex(devices, phone => phone.Id == select);
            if (devices.Length > 0) choices.SelectedIndex = Math.Max(0, index);
            Update();
        }
        void Run(Action action)
        {
            try { action(); }
            catch (Exception error) { MessageBox.Show(window, error.Message, "Relay"); }
        }

        choices.SelectedIndexChanged += (_, _) => Update();
        access.SelectedIndexChanged += (_, _) =>
            saveAccess.Enabled = access.SelectedItem is AccessChoice choice &&
                choices.SelectedItem is TrustedPhone phone && choice.Access != phone.Access;
        saveAccess.Click += (_, _) => Run(() =>
        {
            if (access.SelectedItem is not AccessChoice choice || choices.SelectedItem is not TrustedPhone phone) return;
            hub.SetAccess(phone, choice.Access);
            Refresh(phone.Id);
        });
        rename.Click += (_, _) => Run(() =>
        {
            if (choices.SelectedItem is not TrustedPhone phone) return;
            hub.Rename(phone, name.Text);
            Refresh(phone.Id);
        });
        revoke.Click += (_, _) => Run(() =>
        {
            if (choices.SelectedItem is not TrustedPhone phone) return;
            if (MessageBox.Show(window, $"Remove {phone.Name}? It will lose access to its queue. Other iPhones will stay paired.",
                "Remove iPhone", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            hub.Revoke(phone);
            Refresh();
        });
        add.Click += (_, _) => Run(() => { pair(); Refresh(); });
        Refresh();
        window.ShowDialog(owner);
    }

    static ComboBox ChoiceList() => new()
    {
        Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Paired iPhones"
    };

    static Form Create(string title, out TableLayoutPanel layout)
    {
        var window = new Form
        {
            Text = title + " · Relay", ClientSize = new Size(420, 180), AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(18), ColumnCount = 1 };
        window.Controls.Add(layout);
        return window;
    }

    static FlowLayoutPanel Actions(params Button[] buttons)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        row.Controls.AddRange(buttons);
        return row;
    }
}
