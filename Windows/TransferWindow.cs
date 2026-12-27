using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

sealed class TransferWindow : Form
{
    const string UnavailableHelp = "Relay can’t use the staged copy. Restore it from the original file, or cancel the delivery.";
    const string UnavailableWithoutChecksum = "Relay can’t verify a replacement for this staged copy. Cancel the delivery and send the original file again.";
    const string VerificationHelp = "The iPhone couldn’t verify this download. Try again on the iPhone, or restore the staged copy from the original file.";
    enum TransferFilter { All, Pending, Received, History }
    sealed record ReceiveSample(ReceiveProgress Progress, long UpdatedAt);

    readonly Hub hub;
    readonly Label connection = new() { AutoSize = true, Padding = new Padding(0, 8, 0, 8) };
    readonly Label feedback = new() { AutoSize = true, MaximumSize = new Size(600, 0) };
    readonly Label incoming = new() { AutoSize = true, MaximumSize = new Size(640, 0), Visible = false };
    readonly ProgressBar receiveBar = new() { Dock = DockStyle.Top, Maximum = 100, Visible = false };
    readonly System.Windows.Forms.Timer staleProgress = new() { Interval = 1000 };
    readonly Dictionary<IncomingTransfer, ReceiveSample> receiving = new();
    ReceiveFailure? receiveFailure;
    readonly ListView transfers = new()
    {
        View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true,
        HideSelection = false, MultiSelect = false
    };
    readonly Button send = new() { Text = "Send files…", AutoSize = true };
    readonly Button folder = new() { Text = "Send folder…", AutoSize = true };
    readonly Button sendClipboard = new()
    {
        Text = "Send clipboard", AutoSize = true, AccessibleDescription = "Send copied text or a link. Shortcut Ctrl+Shift+V."
    };
    readonly Button pair = new() { Text = "Paired iPhones…", AutoSize = true };
    readonly Button open = new() { Text = "Open received files", AutoSize = true };
    readonly Button cancel = new() { Text = "Cancel delivery", AutoSize = true };
    readonly Button clear = new() { Text = "Clear history", AutoSize = true };
    readonly Button retry = new() { Text = "Retry selected", AutoSize = true };
    readonly Button recover = new() { Text = "Save local copy…", AutoSize = true, Visible = false };
    readonly Button reveal = new() { Text = "Show in Explorer", AutoSize = true, Visible = false };
    readonly Button copyText = new() { Text = "Copy text", AutoSize = true, Visible = false };
    readonly Label title = new() { Text = "Relay", AutoSize = true };
    readonly ComboBox filter = new()
    {
        Width = 126, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Filter transfers"
    };
    readonly TextBox search = new() { Width = 160, PlaceholderText = "Search filenames", AccessibleName = "Search filenames" };
    readonly System.Windows.Forms.Timer refreshDelay = new() { Interval = 180 };
    FileSystemWatcher? queueWatcher;
    readonly Label empty = new() { AutoSize = true, Visible = false, Margin = new Padding(10, 6, 0, 0) };
    TrustedPhone[] devices = [];
    bool copying;
    bool hasHistory;
    bool refreshing;

    public TransferWindow(Hub hub, Action<IWin32Window> managePhones, Action<string>? showInExplorer = null,
        Action<string>? setClipboardText = null, Func<string>? getClipboardText = null)
    {
        this.hub = hub;
        Action<string> revealFile = showInExplorer ?? SelectInExplorer;
        Action<string> writeClipboard = setClipboardText ?? Clipboard.SetText;
        Func<string> readClipboard = getClipboardText ?? Clipboard.GetText;
        Text = "Relay";
        ClientSize = new Size(710, 470);
        MinimumSize = new Size(520, 360);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AllowDrop = true;
        KeyPreview = true;
        transfers.AllowDrop = true;
        transfers.AccessibleName = "Transfers";
        transfers.Columns.Add("File", 280);
        transfers.Columns.Add("Status", 125);
        transfers.Columns.Add("iPhone", 130);
        transfers.Columns.Add("Size", 90);
        transfers.Columns.Add("Date", 155);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22), ColumnCount = 1, RowCount = 9 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        title.Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 25, FontStyle.Bold);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8) };
        actions.Controls.AddRange([send, folder, sendClipboard, pair, open]);
        var view = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        view.Controls.Add(new Label { Text = "Sho&w", AutoSize = true, Margin = new Padding(0, 6, 4, 0) });
        filter.Items.AddRange(Enum.GetValues<TransferFilter>().Cast<object>().ToArray());
        filter.SelectedItem = TransferFilter.All;
        view.Controls.AddRange([filter, search, empty]);
        var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
        footer.Controls.Add(cancel);
        footer.Controls.Add(retry);
        footer.Controls.Add(recover);
        footer.Controls.Add(reveal);
        footer.Controls.Add(copyText);
        footer.Controls.Add(clear);
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(connection, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(feedback, 0, 3);
        layout.Controls.Add(incoming, 0, 4);
        layout.Controls.Add(receiveBar, 0, 5);
        layout.Controls.Add(view, 0, 6);
        layout.Controls.Add(transfers, 0, 7);
        layout.Controls.Add(footer, 0, 8);
        Controls.Add(layout);

        pair.Click += (_, _) => { managePhones(this); RefreshTransfers(); };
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
        sendClipboard.Click += async (_, _) => await QueueClipboard(readClipboard);
        open.Click += (_, _) => OpenInbox();
        reveal.Click += (_, _) => OpenSelection(revealFile);
        copyText.Click += (_, _) => CopySelectedText(writeClipboard);
        filter.SelectedIndexChanged += (_, _) => RefreshTransfers();
        search.TextChanged += (_, _) =>
        {
            refreshDelay.Stop();
            if (search.TextLength == 0) RefreshTransfers();
            else refreshDelay.Start();
        };
        refreshDelay.Tick += (_, _) => RefreshTransfers();
        KeyDown += (_, e) =>
        {
            if (e.KeyData == (Keys.Control | Keys.F))
            {
                e.SuppressKeyPress = true;
                search.Focus();
                search.SelectAll();
            }
            else if (e.KeyData == Keys.Escape && search.Focused && search.TextLength > 0)
            {
                e.SuppressKeyPress = true;
                search.Clear();
            }
            else if (e.KeyData == (Keys.Control | Keys.Shift | Keys.V) && !search.Focused && sendClipboard.Enabled)
            {
                e.SuppressKeyPress = true;
                sendClipboard.PerformClick();
            }
        };
        ConfigureTransferMenu(revealFile, writeClipboard);
        transfers.SelectedIndexChanged += (_, _) =>
        {
            if (refreshing) return;
            UpdateActions();
            if (!copying && Selection is FailedSend failure) ShowFailure(failure);
            if (!copying && Selection is UndeliveredCopy)
                feedback.Text = "This iPhone is no longer paired. Save the staged file to a folder or discard the staged copy.";
            if (!copying && Selection is PendingDelivery { IsAvailable: false } unavailable)
                feedback.Text = unavailable.CanRestore ? UnavailableHelp : UnavailableWithoutChecksum;
            else if (!copying && Selection is PendingDelivery { VerificationReported: true }) feedback.Text = VerificationHelp;
            else if (feedback.Text is UnavailableHelp or UnavailableWithoutChecksum or VerificationHelp) feedback.Text = "";
        };
        transfers.DoubleClick += (_, _) => OpenSelection(revealFile);
        transfers.KeyDown += (_, e) =>
        {
            if (e.KeyData == (Keys.Control | Keys.C) && Selection is string path && ReceivedText.IsTextFile(path))
            {
                e.SuppressKeyPress = true;
                CopySelectedText(writeClipboard);
            }
            else if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                OpenSelection(revealFile);
            }
        };
        cancel.Click += (_, _) =>
        {
            try
            {
                if (Selection is FailedSend failure)
                {
                    if (MessageBox.Show(this, "Remove this failed attempt from history? The source stays in place.",
                        "Dismiss failure", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                    hub.DismissFailure(failure.Id);
                    feedback.Text = "Failed attempt dismissed.";
                }
                else if (Selection is UndeliveredCopy copy)
                {
                    if (MessageBox.Show(this, $"Discard Relay’s staged copy of {copy.Item.Name}? Save a local copy first if you need the file.",
                        "Discard queued copy", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    hub.DiscardUndeliveredCopy(copy);
                    feedback.Text = "Staged copy discarded.";
                }
                else if (Selection is PendingDelivery delivery)
                {
                    var detail = delivery.IsAvailable ? "A transfer already underway may still finish." :
                        "This removes the queued entry and any remaining staged bytes.";
                    if (MessageBox.Show(this, $"Remove {delivery.Item.Name} from the queue for {delivery.Phone.Name}? {detail} The original stays in place.",
                        "Cancel delivery", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        delivery.IsAvailable ? MessageBoxDefaultButton.Button1 : MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    hub.CancelDelivery(delivery);
                    if (!delivery.IsAvailable) feedback.Text = "Unavailable delivery cancelled.";
                }
                RefreshTransfers();
            }
            catch (Exception error) { feedback.Text = error.Message; }
        };
        clear.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Clear all sent, cancelled and failed entries? Original files, received files and pending deliveries stay in place.",
                "Clear history", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                int retained = hub.ClearHistory();
                feedback.Text = retained switch
                {
                    0 => "History cleared.",
                    1 => "Kept one delivery record. Relay still needs it to clean up its staged copy.",
                    _ => $"Kept {retained} delivery records. Relay still needs them to clean up their staged copies."
                };
                RefreshTransfers();
            }
            catch (Exception error) { feedback.Text = error.Message; }
        };
        retry.Click += async (_, _) =>
        {
            if (Selection is FailedSend failure) await RetrySend(failure);
            else if (Selection is PendingDelivery { CanRestore: true } delivery) await RestoreDelivery(delivery);
        };
        recover.Click += async (_, _) =>
        {
            if (Selection is UndeliveredCopy copy) await SaveLocalCopy(copy);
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
        transfers.Resize += (_, _) => ResizeColumns();
        transfers.DrawColumnHeader += (_, e) =>
        {
            using var background = new SolidBrush(BackColor);
            e.Graphics.FillRectangle(background, e.Bounds);
            var bounds = e.Bounds;
            bounds.Inflate(-6, 0);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text, Font, bounds, ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
        transfers.DrawItem += (_, e) => e.DrawDefault = true;
        transfers.DrawSubItem += (_, e) => e.DrawDefault = true;
        Activated += (_, _) => { ApplyTheme(); RefreshTransfers(); };
        Shown += (_, _) => { ApplyTheme(); ResizeColumns(); WatchQueue(); RefreshTransfers(); };
        staleProgress.Tick += (_, _) =>
            RenderReceiveProgress("Transfer paused. Select the same file on your iPhone to resume.");
        FormClosed += (_, _) =>
        {
            var watcher = queueWatcher;
            queueWatcher = null;
            watcher?.Dispose();
            staleProgress.Dispose();
            refreshDelay.Dispose();
            title.Font.Dispose();
        };
    }

    void WatchQueue()
    {
        // Explorer queues files in a separate Relay process. The records are
        // published by rename, so watch for changes to names, not file contents.
        var watcher = new FileSystemWatcher(hub.Root, "*.json")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName,
            SynchronizingObject = this
        };
        bool IsQueueRecord(string path)
        {
            var directory = Path.GetDirectoryName(path);
            return string.Equals(directory, hub.Queue, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(directory, hub.FailedSendDirectory, StringComparison.OrdinalIgnoreCase);
        }
        void ScheduleRefresh()
        {
            if (queueWatcher != watcher) return;
            refreshDelay.Stop();
            refreshDelay.Start();
        }
        watcher.Created += (_, e) => { if (IsQueueRecord(e.FullPath)) ScheduleRefresh(); };
        watcher.Deleted += (_, e) => { if (IsQueueRecord(e.FullPath)) ScheduleRefresh(); };
        watcher.Renamed += (_, e) =>
        {
            if (IsQueueRecord(e.FullPath) || IsQueueRecord(e.OldFullPath)) ScheduleRefresh();
        };
        watcher.Error += (_, _) => ScheduleRefresh();
        queueWatcher = watcher;
        try { watcher.EnableRaisingEvents = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            queueWatcher = null;
            watcher.Dispose();
        }
    }

    void ConfigureTransferMenu(Action<string> revealFile, Action<string> writeClipboard)
    {
        var menu = new ContextMenuStrip();
        transfers.ContextMenuStrip = menu;
        var revealItem = menu.Items.Add("Show in Explorer", null, (_, _) => OpenSelection(revealFile));
        var copy = menu.Items.Add("Copy text", null, (_, _) => CopySelectedText(writeClipboard));
        Uri? address = null;
        var web = menu.Items.Add("Open web link…", null, (_, _) =>
        {
            if (address is not Uri selected || !ReceivedLinkWindow.Confirm(this, selected)) return;
            try { Process.Start(new ProcessStartInfo(selected.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception error) { feedback.Text = $"Couldn’t open the link. {error.Message}"; }
        });
        var restore = menu.Items.Add("Restore from file…", null, async (_, _) =>
        {
            if (Selection is PendingDelivery { CanRestore: true } delivery) await RestoreDelivery(delivery);
        });
        transfers.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            if (transfers.GetItemAt(e.X, e.Y) is { } row)
            {
                row.Focused = true;
                row.Selected = true;
            }
            else transfers.SelectedItems.Clear();
        };
        menu.Opening += (_, e) =>
        {
            var path = Selection as string;
            revealItem.Available = path != null;
            copy.Available = path != null && ReceivedText.IsTextFile(path);
            address = path == null ? null : ReceivedText.ReadWebLink(path);
            web.Available = address != null;
            restore.Available = !copying && Selection is PendingDelivery { CanRestore: true };
            e.Cancel = path == null && !restore.Available;
        };
        Disposed += (_, _) => menu.Dispose();
    }

    void ResizeColumns()
    {
        incoming.MaximumSize = new Size(Math.Max(1, transfers.Width), 0);
        var width = Math.Max(400, transfers.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
        transfers.Columns[0].Width = width * 31 / 100;
        transfers.Columns[1].Width = width * 18 / 100;
        transfers.Columns[2].Width = width * 18 / 100;
        transfers.Columns[3].Width = width * 12 / 100;
        transfers.Columns[4].Width = width - transfers.Columns[0].Width - transfers.Columns[1].Width
            - transfers.Columns[2].Width - transfers.Columns[3].Width;
    }

    void ApplyTheme() => RelayTheme.Apply(this, RelayTheme.Current(), title, send, pair);

    object? Selection => transfers.SelectedItems.Count == 0 ? null : transfers.SelectedItems[0].Tag;

    bool HasReceiver => devices.Any(phone => phone.CanReceiveFromPc);
    bool AcceptDrop(IDataObject? data) => !copying && HasReceiver && data?.GetDataPresent(DataFormats.FileDrop) == true;

    void UpdateActions()
    {
        bool paired = devices.Length > 0;
        send.Enabled = folder.Enabled = sendClipboard.Enabled = HasReceiver && !copying;
        pair.Text = paired ? "Paired iPhones…" : "Pair iPhone…";
        cancel.Text = Selection switch
        {
            FailedSend => "Dismiss failure",
            UndeliveredCopy => "Discard copy",
            _ => "Cancel delivery"
        };
        cancel.Enabled = !copying && (Selection is PendingDelivery or FailedSend or UndeliveredCopy);
        recover.Visible = Selection is UndeliveredCopy;
        recover.Enabled = !copying && recover.Visible;
        reveal.Visible = Selection is string;
        copyText.Visible = Selection is string path && ReceivedText.IsTextFile(path);
        bool canRestore = Selection is PendingDelivery { CanRestore: true } delivery &&
            (!delivery.IsAvailable || delivery.VerificationReported);
        retry.Text = canRestore ? "Restore from file…" : "Retry selected";
        retry.Enabled = !copying && (canRestore ||
            (Selection is FailedSend failure && devices.Any(phone => phone.Id == failure.PhoneId && phone.CanReceiveFromPc)));
        clear.Enabled = !copying && hasHistory;
    }

    public void ShowReceiveProgress(ReceiveProgress progress)
    {
        if (IsDisposed) return;
        if (receiveFailure?.Transfer == progress.Transfer) receiveFailure = null;
        receiving[progress.Transfer] = new ReceiveSample(progress, Stopwatch.GetTimestamp());
        if (!staleProgress.Enabled) staleProgress.Start();
        RenderReceiveProgress();
    }

    void RenderReceiveProgress(string? fallback = null)
    {
        var now = Stopwatch.GetTimestamp();
        // Dictionary.Remove keeps enumeration valid on .NET 8.
        foreach (var (transfer, sample) in receiving)
            if (Stopwatch.GetElapsedTime(sample.UpdatedAt, now) >= TimeSpan.FromSeconds(25))
                receiving.Remove(transfer);

        var active = receiving.Values.MaxBy(sample => sample.UpdatedAt);
        if (active == null)
        {
            staleProgress.Stop();
            receiveBar.Visible = false;
            SetReceiveStatus(fallback);
            return;
        }

        var progress = active.Progress;
        var phone = devices.FirstOrDefault(device => device.Id == progress.Transfer.OwnerId);
        var name = phone == null ? progress.Name : $"{progress.Name} from {phone.Name}";
        var activity = receiving.Count > 1 ? $" · {receiving.Count} active" : "";
        incoming.Visible = receiveBar.Visible = true;
        receiveBar.Value = progress.Total == 0 ? 100 : Math.Clamp((int)(100d * progress.Completed / progress.Total), 0, 100);
        if (progress.Completed == progress.Total)
        {
            SetReceiveStatus($"Saving {name}…{activity}");
        }
        else
        {
            var rate = $"{progress.BytesPerSecond / 1048576:N1} MB/s";
            var remaining = (progress.Total - progress.Completed) / Math.Max(1, progress.BytesPerSecond);
            var eta = remaining <= 36000 ? $" · about {TimeSpan.FromSeconds(remaining):h\\:mm\\:ss} left" : "";
            SetReceiveStatus($"Receiving {name} · {receiveBar.Value}% · {rate}{eta}{activity}");
        }
    }

    void SetReceiveStatus(string? status)
    {
        if (receiveFailure is { } failure)
        {
            var message = failure.Reason switch
            {
                ReceiveFailureReason.StorageFull =>
                    $"Couldn’t finish {failure.Name}. Free space on this PC, then select the same file on your iPhone to resume.",
                _ => $"Couldn’t verify {failure.Name}. Select the file again on your iPhone to send a fresh copy."
            };
            status = status == null ? message : status + Environment.NewLine + message;
        }
        incoming.Visible = status != null;
        incoming.Text = status ?? "";
    }

    public void ShowReceived(ReceivedFile file)
    {
        if (IsDisposed) return;
        receiving.Remove(file.Transfer);
        if (receiveFailure?.Transfer == file.Transfer) receiveFailure = null;
        RenderReceiveProgress($"Received {file.Name}");
        RefreshTransfers();
    }

    public void ShowReceiveFailure(ReceiveFailure failure)
    {
        if (IsDisposed) return;
        receiving.Remove(failure.Transfer);
        receiveFailure = failure;
        RenderReceiveProgress();
    }

    public void RefreshTransfers()
    {
        if (IsDisposed) return;
        refreshDelay.Stop();
        var selected = Selection;
        var focused = transfers.FocusedItem?.Tag;
        refreshing = true;
        transfers.BeginUpdate();
        try
        {
            devices = hub.Phones();
            var pending = hub.PendingDeliveries(out int unavailable, includeUnavailable: true);
            connection.Text = devices.Length == 0 ? "Pair your iPhone to start sharing over your local network."
                : $"{devices.Length} paired · {pending.Count(delivery => delivery.IsAvailable)} waiting for pickup";
            if (unavailable > 0)
                connection.Text += $" · {unavailable} unavailable";
            if (!copying && feedback.Text.Length == 0 && HasReceiver)
                feedback.Text = "Drop files or folders here to send.";
            transfers.Items.Clear();
            var view = (TransferFilter)(filter.SelectedItem ?? TransferFilter.All);
            string query = search.Text.Trim();
            var compare = CultureInfo.CurrentCulture.CompareInfo;
            bool MatchesName(string name) => query.Length == 0 ||
                compare.IndexOf(name, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
            if (view is TransferFilter.All or TransferFilter.Pending)
            {
                foreach (var delivery in pending.Where(delivery => MatchesName(delivery.Item.Name)))
                    AddRow(delivery.Item.Name, !delivery.IsAvailable ? "Unavailable" : delivery.VerificationReported ? "Check copy" :
                        delivery.Phone.CanReceiveFromPc ? "Waiting" : "Paused",
                        delivery.Phone.Name, delivery.Item.Size, "", delivery);
                foreach (var copy in hub.UndeliveredCopies().Where(copy => MatchesName(copy.Item.Name)))
                    AddRow(copy.Item.Name, "Undelivered", "Unpaired iPhone", copy.Item.Size,
                        copy.QueuedUtc.ToLocalTime().ToString("g"), copy);
            }
            bool showHistory = view is TransferFilter.All or TransferFilter.History;
            Func<string, bool>? historyFilter = showHistory && query.Length > 0 ? MatchesName : null;
            FailedSend[] failures = showHistory ? hub.SendFailures(100, historyFilter) : [];
            DeliveryRecord[] history = showHistory ? hub.DeliveryHistory(100, historyFilter) : [];
            if (showHistory)
                foreach (var failure in failures)
                {
                    var recipient = devices.FirstOrDefault(phone => phone.Id == failure.PhoneId)?.Name ?? failure.PhoneName;
                    var row = new ListViewItem([Path.GetFileName(failure.Source), "Failed", recipient, "",
                        failure.FailedUtc.ToLocalTime().ToString("g")]) { Tag = failure };
                    transfers.Items.Add(row);
                }
            if (view is TransferFilter.All or TransferFilter.Received)
                foreach (var file in new DirectoryInfo(hub.Inbox).EnumerateFiles()
                    .Where(file => MatchesName(file.Name)).OrderByDescending(file => file.CreationTimeUtc).Take(100))
                    AddRow(file.Name, "Received", "", file.Length, file.CreationTime.ToString("g"), file.FullName);
            if (showHistory)
                foreach (var delivery in history)
                    AddRow(delivery.Item.Name, delivery.Status, delivery.PhoneName, delivery.Item.Size,
                        delivery.FinishedUtc.ToLocalTime().ToString("g"), delivery);
            bool hasDeliveryHistory = history.Length > 0 || hub.HasDeliveryHistory();
            hasHistory = hasDeliveryHistory || failures.Length > 0 ||
                ((!showHistory || historyFilter != null) && hub.SendFailures(1).Length > 0);
            bool isEmpty = transfers.Items.Count == 0;
            if (isEmpty)
            {
                empty.Text = query.Length > 0 ? "No matching filenames" : view switch
                {
                    TransferFilter.Pending => "No pending deliveries",
                    TransferFilter.Received => "No received files",
                    TransferFilter.History => hasDeliveryHistory ? "No readable transfer history" : "No transfer history",
                    _ => "No transfers yet"
                };
            }
            empty.Visible = isEmpty;
            foreach (ListViewItem row in transfers.Items)
            {
                if (SameRow(row.Tag, selected)) row.Selected = true;
                if (SameRow(row.Tag, focused)) row.Focused = true;
            }
        }
        catch (Exception error) { feedback.Text = error.Message; }
        finally
        {
            transfers.EndUpdate();
            refreshing = false;
            UpdateActions();
            if (feedback.Text is (UnavailableHelp or UnavailableWithoutChecksum) &&
                Selection is not PendingDelivery { IsAvailable: false }) feedback.Text = "";
            if (feedback.Text == VerificationHelp && Selection is not PendingDelivery { VerificationReported: true }) feedback.Text = "";
        }
    }

    static bool SameRow(object? current, object? previous) => (current, previous) switch
    {
        (PendingDelivery a, PendingDelivery b) => a.Item.Id == b.Item.Id && a.Phone.Id == b.Phone.Id,
        (FailedSend a, FailedSend b) => a.Id == b.Id,
        _ => Equals(current, previous)
    };

    void AddRow(string name, string status, string phone, long bytes, string date, object value)
    {
        string size = bytes >= 1024 * 1024 ? $"{bytes / 1048576d:N1} MB"
            : bytes >= 1024 ? $"{bytes / 1024d:N1} KB" : $"{bytes:N0} B";
        transfers.Items.Add(new ListViewItem([name, status, phone, size, date]) { Tag = value });
    }

    async Task QueueClipboard(Func<string> readClipboard)
    {
        if (copying || !HasReceiver) return;
        try
        {
            var text = readClipboard();
            if (text.Length == 0)
            {
                feedback.Text = "Copy text or a link first.";
                return;
            }
            var recipient = PhoneWindows.Select(hub, this);
            if (recipient == null) return;
            copying = true;
            feedback.Text = "Preparing clipboard text…";
            UpdateActions();
            await Task.Run(() => hub.EnqueueClipboardText(text, recipient));
            if (!IsDisposed) feedback.Text = $"Queued clipboard text for {recipient.Name}.";
        }
        catch (Exception error) { if (!IsDisposed) feedback.Text = error.Message; }
        finally
        {
            copying = false;
            if (!IsDisposed) RefreshTransfers();
        }
    }

    async Task QueueFiles(string[] paths)
    {
        if (copying || paths.Length == 0) return;
        TrustedPhone? recipient;
        try { recipient = PhoneWindows.Select(hub, this); }
        catch (Exception error) { feedback.Text = error.Message; return; }
        if (recipient == null) return;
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
                try
                {
                    await Task.Run(() => hub.Enqueue(path, recipient));
                    added++;
                }
                catch (Exception error)
                {
                    errors.Add($"{Path.GetFileName(path)}: {error.Message}");
                }
            }
        }
        finally
        {
            copying = false;
            if (!IsDisposed)
            {
                feedback.Text = errors.Count == 0 ? $"Queued {added} for {recipient.Name}."
                    : $"Queued {added}. {errors.Count} could not be added. {errors[0]}";
                RefreshTransfers();
            }
        }
    }

    void OpenSelection(Action<string> revealFile)
    {
        if (Selection is string path)
        {
            if (!File.Exists(path))
            {
                RefreshTransfers();
                feedback.Text = "That file has moved or been deleted.";
                return;
            }
            try { revealFile(path); }
            catch (Exception error) { feedback.Text = $"Could not show the file in Explorer. {error.Message}"; }
        }
        else if (Selection is FailedSend failure) ShowFailure(failure);
        else if (Selection is UndeliveredCopy copy) _ = SaveLocalCopy(copy);
    }

    void ShowFailure(FailedSend failure)
    {
        var phone = devices.FirstOrDefault(device => device.Id == failure.PhoneId);
        string action = phone == null ? "The original iPhone is no longer paired. Source" :
            phone.CanReceiveFromPc ? "Retry reads the source at" : "Receiving is disabled for this iPhone. Source";
        feedback.Text = $"{failure.Reason} {action} {failure.Source}";
    }

    void CopySelectedText(Action<string> writeClipboard)
    {
        if (Selection is not string path || !ReceivedText.IsTextFile(path)) return;
        try
        {
            writeClipboard(ReceivedText.Read(path));
            feedback.Text = $"Copied text from {Path.GetFileName(path)}.";
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            RefreshTransfers();
            feedback.Text = "That file has moved or been deleted.";
        }
        catch (Exception error) { feedback.Text = error.Message; }
    }

    async Task RetrySend(FailedSend failure)
    {
        if (copying) return;
        copying = true;
        feedback.Text = $"Preparing {Path.GetFileName(failure.Source)}…";
        UpdateActions();
        try
        {
            await Task.Run(() => hub.RetryFailure(failure.Id));
            if (!IsDisposed) feedback.Text = "Delivery queued for the original iPhone.";
        }
        catch (Exception error)
        {
            if (!IsDisposed) feedback.Text = error.Message;
        }
        finally
        {
            copying = false;
            if (!IsDisposed) RefreshTransfers();
        }
    }

    async Task RestoreDelivery(PendingDelivery delivery)
    {
        if (copying) return;
        using var dialog = new OpenFileDialog { Title = $"Choose the original for {delivery.Item.Name}", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string source = dialog.FileName;
        copying = true;
        feedback.Text = $"Checking {delivery.Item.Name}…";
        UpdateActions();
        try
        {
            await Task.Run(() => hub.RestoreDelivery(delivery, source));
            if (!IsDisposed) feedback.Text = $"Restored {delivery.Item.Name}. The iPhone can continue the delivery.";
        }
        catch (Exception error) { if (!IsDisposed) feedback.Text = error.Message; }
        finally
        {
            copying = false;
            if (!IsDisposed) RefreshTransfers();
        }
    }

    async Task SaveLocalCopy(UndeliveredCopy copy)
    {
        if (copying) return;
        using var dialog = new FolderBrowserDialog { Description = "Choose where to save the staged file", UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string folder = dialog.SelectedPath;
        copying = true;
        feedback.Text = $"Saving {copy.Item.Name}…";
        UpdateActions();
        try
        {
            var saved = await Task.Run(() => hub.SaveUndeliveredCopy(copy, folder));
            if (!IsDisposed) feedback.Text = $"Saved {saved}. The staged copy is still available in Relay.";
        }
        catch (Exception error)
        {
            if (!IsDisposed) feedback.Text = error.Message;
        }
        finally
        {
            copying = false;
            if (!IsDisposed) UpdateActions();
        }
    }

    void OpenInbox()
    {
        try { Process.Start(new ProcessStartInfo(hub.Inbox) { UseShellExecute = true }); }
        catch (Exception error) { feedback.Text = error.Message; }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item,
        uint requestedAttributes, IntPtr attributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHOpenFolderAndSelectItems(IntPtr item, uint childCount, IntPtr children, uint flags);

    static void SelectInExplorer(string path)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out var item, 0, IntPtr.Zero));
        try
        {
            // With no child list, the shell opens this item's parent and selects the item.
            Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0));
        }
        finally { Marshal.FreeCoTaskMem(item); }
    }
}
