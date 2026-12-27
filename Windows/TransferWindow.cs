using System.Diagnostics;

sealed class TransferWindow : Form
{
    readonly Hub hub;
    readonly Label connection = new() { AutoSize = true, Padding = new Padding(0, 8, 0, 8) };
    readonly Label feedback = new() { AutoSize = true, MaximumSize = new Size(600, 0) };
    readonly ListView transfers = new()
    {
        View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true,
        HideSelection = false, MultiSelect = false
    };
    readonly Button send = new() { Text = "Send files…", AutoSize = true };
    readonly Button folder = new() { Text = "Send folder…", AutoSize = true };
    readonly Button pair = new() { Text = "Pair iPhone…", AutoSize = true };
    readonly Button open = new() { Text = "Open received files", AutoSize = true };
    readonly Button cancel = new() { Text = "Cancel delivery", AutoSize = true };
    bool copying;

    public TransferWindow(Hub hub, Action pairPhone)
    {
        this.hub = hub;
        Text = "Relay";
        ClientSize = new Size(710, 470);
        MinimumSize = new Size(520, 360);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AllowDrop = true;
        transfers.AllowDrop = true;
        transfers.AccessibleName = "Pending deliveries and received files";
        transfers.Columns.Add("File", 280);
        transfers.Columns.Add("Status", 125);
        transfers.Columns.Add("Size", 100);
        transfers.Columns.Add("Date", 155);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 6 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var title = new Label { Text = "Relay", Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 25, FontStyle.Bold), AutoSize = true };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8) };
        actions.Controls.AddRange([send, folder, pair, open]);
        var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
        footer.Controls.Add(cancel);
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(connection, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(feedback, 0, 3);
        layout.Controls.Add(transfers, 0, 4);
        layout.Controls.Add(footer, 0, 5);
        Controls.Add(layout);

        pair.Click += (_, _) => { pairPhone(); RefreshTransfers(); };
        send.Click += async (_, _) =>
        {
            using var dialog = new OpenFileDialog { Multiselect = true };
            if (dialog.ShowDialog(this) == DialogResult.OK) await QueueFiles(dialog.FileNames);
        };
        folder.Click += async (_, _) =>
        {
            using var dialog = new FolderBrowserDialog();
            if (dialog.ShowDialog(this) == DialogResult.OK) await QueueFiles([dialog.SelectedPath]);
        };
        open.Click += (_, _) => OpenPath(hub.Inbox);
        transfers.SelectedIndexChanged += (_, _) => UpdateActions();
        transfers.DoubleClick += (_, _) => OpenSelection();
        transfers.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.Handled = true; OpenSelection(); }
        };
        cancel.Click += (_, _) =>
        {
            if (Selection is not Item item) return;
            if (MessageBox.Show(this, $"Remove {item.Name} from the delivery queue? The original file stays in place.",
                "Cancel delivery", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { hub.CancelDelivery(item.Id); RefreshTransfers(); }
            catch (Exception error) { feedback.Text = error.Message; }
        };
        foreach (var control in new Control[] { this, transfers })
        {
            control.DragEnter += (_, e) => e.Effect = AcceptDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            control.DragDrop += async (_, e) =>
            {
                if (AcceptDrop(e.Data) && e.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                    await QueueFiles(paths);
            };
        }
        Activated += (_, _) => RefreshTransfers();
        FormClosed += (_, _) => title.Font.Dispose();
    }

    object? Selection => transfers.SelectedItems.Count == 0 ? null : transfers.SelectedItems[0].Tag;

    bool AcceptDrop(IDataObject? data) => !copying && hub.Paired && data?.GetDataPresent(DataFormats.FileDrop) == true;

    void UpdateActions()
    {
        bool paired = hub.Paired;
        send.Enabled = folder.Enabled = paired && !copying;
        pair.Visible = !paired;
        cancel.Enabled = Selection is Item;
    }

    public void RefreshTransfers()
    {
        if (IsDisposed) return;
        var selected = Selection;
        transfers.BeginUpdate();
        try
        {
            var pending = hub.PendingItems();
            connection.Text = hub.Paired
                ? pending.Length == 0 ? "iPhone paired · Queue clear" : $"iPhone paired · {pending.Length} waiting for pickup"
                : "Pair your iPhone to start sharing over your local network.";
            if (!copying && feedback.Text.Length == 0)
                feedback.Text = "Drop files or folders here to send.";
            transfers.Items.Clear();
            foreach (var item in pending)
                AddRow(item.Name, "Waiting", item.Size, "", item);
            foreach (var file in new DirectoryInfo(hub.Inbox).EnumerateFiles()
                .OrderByDescending(file => file.CreationTimeUtc).Take(100))
                AddRow(file.Name, "Received", file.Length, file.CreationTime.ToString("g"), file.FullName);
            foreach (ListViewItem row in transfers.Items)
                if (Equals(row.Tag, selected)) { row.Selected = true; break; }
        }
        catch (Exception error) { feedback.Text = error.Message; }
        finally { transfers.EndUpdate(); UpdateActions(); }
    }

    void AddRow(string name, string status, long bytes, string date, object value)
    {
        string size = bytes >= 1024 * 1024 ? $"{bytes / 1048576d:N1} MB"
            : bytes >= 1024 ? $"{bytes / 1024d:N1} KB" : $"{bytes:N0} B";
        transfers.Items.Add(new ListViewItem([name, status, size, date]) { Tag = value });
    }

    async Task QueueFiles(string[] paths)
    {
        if (copying || paths.Length == 0) return;
        copying = true;
        UpdateActions();
        int added = 0;
        var errors = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                if (IsDisposed) break;
                feedback.Text = $"Preparing {Path.GetFileName(path)} ({added + errors.Count + 1} of {paths.Length})…";
                try { await Task.Run(() => hub.Enqueue(path)); added++; }
                catch (Exception error) { errors.Add($"{Path.GetFileName(path)}: {error.Message}"); }
            }
        }
        finally
        {
            copying = false;
            if (!IsDisposed)
            {
                feedback.Text = errors.Count == 0 ? $"Queued {added} for your iPhone."
                    : $"Queued {added}. {errors.Count} could not be added. {errors[0]}";
                RefreshTransfers();
            }
        }
    }

    void OpenSelection()
    {
        if (Selection is string path) OpenPath(path);
    }

    void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception error) { feedback.Text = error.Message; }
    }
}
