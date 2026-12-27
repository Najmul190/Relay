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

        using var window = Create("Choose an iPhone", owner, height: 165, out var layout, out var heading);
        using var choices = ChoiceList();
        choices.AccessibleName = "Delivery recipient";
        choices.Items.AddRange(phones);
        var send = new Button { Text = "&Queue delivery", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "&Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        choices.SelectedIndexChanged += (_, _) => send.Enabled = choices.SelectedItem is TrustedPhone;
        layout.Controls.Add(new Label { Text = "&Recipient", AutoSize = true });
        layout.Controls.Add(choices);
        layout.Controls.Add(Actions(send, cancel));
        window.AcceptButton = send;
        window.CancelButton = cancel;
        window.Shown += (_, _) =>
        {
            RelayTheme.Apply(window, RelayTheme.Current(), heading, send);
            window.ActiveControl = choices;
        };
        window.Activated += (_, _) => RelayTheme.Apply(window, RelayTheme.Current(), heading, send);
        return window.ShowDialog(owner) == DialogResult.OK ? choices.SelectedItem as TrustedPhone : null;
    }

    public static void Manage(Hub hub, Action<IWin32Window> pair, IWin32Window? owner = null)
    {
        using var window = Create("Paired iPhones", owner, height: 335, out var layout, out var heading);
        using var choices = ChoiceList();
        var name = new TextBox { Dock = DockStyle.Fill, AccessibleName = "iPhone name", MaxLength = 40 };
        var rename = new Button { Text = "Save &name", AutoSize = true };
        var revoke = new Button { Text = "Remove iPhone", AutoSize = true };
        var access = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Transfer permissions" };
        access.Items.AddRange([
            new AccessChoice(PhoneAccess.Both, "Send to PC and receive from PC"),
            new AccessChoice(PhoneAccess.SendOnly, "Send to PC only"),
            new AccessChoice(PhoneAccess.ReceiveOnly, "Receive from PC only")
        ]);
        var saveAccess = new Button { Text = "Save &permissions", AutoSize = true };
        var add = new Button { Text = "Pair another iPhone…", AutoSize = true };
        var done = new Button { Text = "&Done", AutoSize = true, DialogResult = DialogResult.Cancel };
        var feedback = new Label { AutoSize = true, AccessibleName = "Paired iPhones status" };
        layout.Controls.Add(new Label { Text = "Paired &device", AutoSize = true });
        layout.Controls.Add(choices);
        layout.Controls.Add(new Label { Text = "iPhone n&ame", AutoSize = true });
        layout.Controls.Add(name);
        layout.Controls.Add(Actions(rename, revoke));
        layout.Controls.Add(new Label { Text = "This iPhone &can", AutoSize = true });
        layout.Controls.Add(access);
        layout.Controls.Add(Actions(saveAccess));
        layout.Controls.Add(feedback);
        layout.Controls.Add(Actions(add, done));
        window.CancelButton = done;

        void Update()
        {
            var current = choices.SelectedItem as TrustedPhone;
            name.Text = current?.Name ?? "";
            name.Enabled = revoke.Enabled = current != null;
            rename.Enabled = false;
            access.Enabled = current != null;
            access.SelectedItem = access.Items.Cast<AccessChoice>().FirstOrDefault(choice => choice.Access == current?.Access);
            saveAccess.Enabled = false;
            feedback.Text = current == null ? "Pair an iPhone to send or receive files." : "";
        }
        void Refresh(string? select = null)
        {
            var devices = hub.Phones();
            add.Text = devices.Length == 0 ? "&Pair iPhone…" : "&Pair another iPhone…";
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
        name.TextChanged += (_, _) =>
            rename.Enabled = choices.SelectedItem is TrustedPhone phone && name.Text.Trim().Length > 0 && name.Text.Trim() != phone.Name;
        name.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || !rename.Enabled) return;
            e.SuppressKeyPress = true;
            rename.PerformClick();
        };
        access.SelectedIndexChanged += (_, _) =>
            saveAccess.Enabled = access.SelectedItem is AccessChoice choice &&
                choices.SelectedItem is TrustedPhone phone && choice.Access != phone.Access;
        saveAccess.Click += (_, _) => Run(() =>
        {
            if (access.SelectedItem is not AccessChoice choice || choices.SelectedItem is not TrustedPhone phone) return;
            hub.SetAccess(phone, choice.Access);
            Refresh(phone.Id);
            feedback.Text = "Permissions saved.";
        });
        rename.Click += (_, _) => Run(() =>
        {
            if (choices.SelectedItem is not TrustedPhone phone) return;
            hub.Rename(phone, name.Text);
            Refresh(phone.Id);
            feedback.Text = "Name saved.";
        });
        revoke.Click += (_, _) => Run(() =>
        {
            if (choices.SelectedItem is not TrustedPhone phone) return;
            if (MessageBox.Show(window, $"Remove {phone.Name}? It will lose access to its queue. Other iPhones will stay paired.",
                "Remove iPhone", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            hub.Revoke(phone);
            Refresh();
            feedback.Text = "iPhone removed.";
        });
        add.Click += (_, _) => Run(() => { pair(window); Refresh(); });
        Refresh();
        window.Shown += (_, _) =>
        {
            RelayTheme.Apply(window, RelayTheme.Current(), heading, add);
            window.ActiveControl = choices.Items.Count == 0 ? add : choices;
        };
        window.Activated += (_, _) => RelayTheme.Apply(window, RelayTheme.Current(), heading, add);
        window.ShowDialog(owner);
    }

    static ComboBox ChoiceList() => new()
    {
        Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Paired iPhones"
    };

    static Form Create(string title, IWin32Window? owner, int height, out TableLayoutPanel layout, out Label heading)
    {
        var window = new Form
        {
            Text = title + " · Relay", ClientSize = new Size(440, height), AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowOnly
        };
        layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(18), ColumnCount = 1 };
        var font = new Font(window.Font.FontFamily, 18, FontStyle.Bold);
        heading = new Label { Text = title, Font = font, AutoSize = true, Margin = new Padding(3, 0, 3, 8) };
        layout.Controls.Add(heading);
        window.Disposed += (_, _) => font.Dispose();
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
