using System.Text.Json;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

static class Tests
{
    public static void Window(string? screenshot)
    {
        TestExternalQueueUpdates();
        TestClipboardSending();
        var root = Directory.CreateTempSubdirectory("RelayWindowTest");
        try
        {
            var hub = new Hub(Path.Combine(root.FullName, "profile"), Path.Combine(root.FullName, "inbox"));
            File.WriteAllText(Path.Combine(hub.Root, "phone"), Hub.Digest(new string('a', 64)));
            var received = Path.Combine(hub.Inbox, "Received, résumé.txt");
            const string receivedText = "Résumé from Relay\r\n";
            File.WriteAllText(received, receivedText);
            hub.Enqueue(received, hub.Phones().Single());
            var revealed = new List<string>();
            var copied = new List<string>();
            using var window = new TransferWindow(hub, _ => throw new InvalidOperationException("Already paired"), revealed.Add, copied.Add);
            window.Show();
            var list = window.Controls[0].Controls.OfType<ListView>().Single();
            if (list.Items.Count != 2 || list.Items[0].SubItems[1].Text != "Waiting" ||
                list.Items[1].SubItems[1].Text != "Received")
                throw new InvalidOperationException("Expected the transfer window to display a pending and a received file.");
            var progress = window.Controls[0].Controls.OfType<ProgressBar>().Single();
            // Transfer IDs are scoped to a phone, and filenames can also match.
            var uploadId = Guid.NewGuid();
            var firstTransfer = new IncomingTransfer(hub.Phones().Single().Id, uploadId);
            var secondTransfer = new IncomingTransfer(Hub.Digest(new string('b', 64)), uploadId);
            window.ShowReceiveProgress(new ReceiveProgress(firstTransfer, "Incoming.txt", 5, 10, 1));
            if (!progress.Visible || progress.Value != 50)
                throw new InvalidOperationException("The window should display active receive progress.");
            window.ShowReceiveProgress(new ReceiveProgress(secondTransfer, "Incoming.txt", 10, 10, 1));
            if (progress.Value != 100 || !window.Controls[0].Controls.OfType<Label>()
                .Any(label => label.Text.Contains("2 active")))
                throw new InvalidOperationException("The window should surface the latest upload and the active transfer count.");
            window.ShowReceived(new ReceivedFile(secondTransfer, "Incoming (2).txt"));
            if (!progress.Visible || progress.Value != 50)
                throw new InvalidOperationException("Finishing one upload should reveal the other phone's progress.");
            window.ShowReceived(new ReceivedFile(firstTransfer, "Incoming.txt"));
            if (progress.Visible) throw new InvalidOperationException("The progress bar should hide after delivery.");
            if (screenshot != null) Capture(window, screenshot);
            window.ShowReceiveProgress(new ReceiveProgress(firstTransfer, "Continuing.txt", 5, 10, 1));
            window.ShowReceiveProgress(new ReceiveProgress(secondTransfer, "Full disk.txt", 10, 10, 1));
            window.ShowReceiveFailure(new ReceiveFailure(secondTransfer, "Full disk.txt", ReceiveFailureReason.StorageFull));
            if (!progress.Visible || progress.Value != 50 || !window.Controls[0].Controls.OfType<Label>()
                .Any(label => label.Text.Contains("Free space on this PC") && label.Text.Contains("Continuing.txt")))
                throw new InvalidOperationException("A storage failure should leave another upload's progress visible.");
            if (screenshot != null) Capture(window, DialogScreenshot(screenshot, "ReceiveFailure"));
            window.ShowReceiveProgress(new ReceiveProgress(secondTransfer, "Full disk.txt", 10, 10, 1));
            if (window.Controls[0].Controls.OfType<Label>().Any(label => label.Text.Contains("Free space on this PC")))
                throw new InvalidOperationException("Retrying an upload should clear its previous failure.");
            window.ShowReceived(new ReceivedFile(secondTransfer, "Full disk.txt"));
            window.ShowReceiveFailure(new ReceiveFailure(firstTransfer, "Continuing.txt", ReceiveFailureReason.ChecksumMismatch));
            if (progress.Visible || !window.Controls[0].Controls.OfType<Label>()
                .Any(label => label.Text.Contains("Couldn’t verify Continuing.txt")))
                throw new InvalidOperationException("A checksum failure should replace progress with retry instructions.");
            var reveal = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Show in Explorer");
            if (reveal.Visible) throw new InvalidOperationException("Explorer should need a received file selection.");
            list.Items[1].Selected = true;
            reveal.PerformClick();
            if (revealed.Count != 1 || revealed[0] != received)
                throw new InvalidOperationException("Explorer should receive the exact path of the selected file.");

            var moved = Path.Combine(hub.Inbox, "Moved.txt");
            File.WriteAllText(moved, "Moved");
            window.RefreshTransfers();
            var copy = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Copy text");
            copy.PerformClick();
            if (copied.Count != 1 || copied[0] != receivedText)
                throw new InvalidOperationException("Copy text should preserve the selected note, even when a newer note has arrived.");

            var large = Path.Combine(hub.Inbox, "Large.txt");
            using (var textFile = File.Create(large)) textFile.SetLength(1024 * 1024 + 1);
            window.RefreshTransfers();
            list.Items.Cast<ListViewItem>().Single(row => Equals(row.Tag, large)).Selected = true;
            copy.PerformClick();
            if (copied.Count != 1 || !window.Controls[0].Controls.OfType<Label>()
                .Any(label => label.Text == "Use Explorer to open text files larger than 1 MB."))
                throw new InvalidOperationException("An oversized note should leave the clipboard alone and show how to open it.");
            File.Delete(large);
            window.RefreshTransfers();

            list.Items.Cast<ListViewItem>().Single(row => Equals(row.Tag, moved)).Selected = true;
            File.Delete(moved);
            reveal.PerformClick();
            if (revealed.Count != 1 || reveal.Visible || copy.Visible || list.Items.Count != 2 ||
                !window.Controls[0].Controls.OfType<Label>().Any(label => label.Text == "That file has moved or been deleted."))
                throw new InvalidOperationException("A missing file should be removed from the list without opening Explorer.");
            TestReceivedLink(window, list, hub.Inbox);
            window.RefreshTransfers();
            var view = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .Single(panel => panel.Controls.OfType<ComboBox>().Any());
            var filter = view.Controls.OfType<ComboBox>().Single();
            void Show(string label) => filter.SelectedItem = filter.Items.Cast<object>().Single(item => item.ToString() == label);
            Show("Received");
            if (list.Items.Count != 1 || !Equals(list.Items[0].Tag, received))
                throw new InvalidOperationException("The Received filter should show the inbox and exclude queued sends.");
            var search = view.Controls.OfType<TextBox>().Single();
            var recent = Enumerable.Range(0, 100)
                .Select(index => Path.Combine(hub.Inbox, $"Recent {index}.txt")).ToArray();
            File.SetCreationTimeUtc(received, DateTime.UtcNow.AddDays(-1));
            try
            {
                foreach (var file in recent) File.WriteAllText(file, "Newer");
                window.RefreshTransfers();
                if (list.Items.Count != 100 || list.Items.Cast<ListViewItem>().Any(row => Equals(row.Tag, received)))
                    throw new InvalidOperationException("The older file should be outside the recent files display.");
                search.Text = " RESUME ";
                window.RefreshTransfers();
                if (list.Items.Count != 1 || !Equals(list.Items[0].Tag, received))
                    throw new InvalidOperationException("Search should find earlier files by partial filename without accents.");
            }
            finally
            {
                foreach (var file in recent) File.Delete(file);
            }
            Show("Pending");
            if (list.Items.Count != 1 || list.Items[0].SubItems[1].Text != "Waiting" || copy.Visible)
                throw new InvalidOperationException("The Pending filter should show queued deliveries without received-file actions.");
            search.Clear();
            Show("All");

            var original = hub.Phones().Single();
            list.Items[0].Selected = true;
            list.Items[0].Focused = true;
            hub.SetAccess(original, PhoneAccess.SendOnly);
            window.RefreshTransfers();
            var send = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Send files…");
            if (send.Enabled || list.Items[0].SubItems[1].Text != "Paused")
                throw new InvalidOperationException("A send-only phone should pause its queue and disable new sends.");
            if (!list.Items[0].Selected || !list.Items[0].Focused)
                throw new InvalidOperationException("Refreshing an existing delivery should keep its selection and keyboard focus.");
            hub.SetAccess(original, PhoneAccess.Both);
            window.RefreshTransfers();
            if (!send.Enabled || list.Items[0].SubItems[1].Text != "Waiting")
                throw new InvalidOperationException("Restoring both directions should reopen the existing queue.");
            hub.CancelDelivery(hub.PendingDeliveries().Single());
            var historyFolder = Path.Combine(hub.Root, "history");
            var validHistory = Directory.GetFiles(historyFolder, "*.Cancelled.json").Single();
            var damagedHistory = Path.Combine(historyFolder, $"{Guid.NewGuid()}.{original.Id}.Sent.json");
            File.WriteAllText(damagedHistory, "{");
            window.RefreshTransfers();
            if (list.Items.Count != 2 || list.Items[0].SubItems[1].Text != "Received" ||
                list.Items[1].SubItems[1].Text != "Cancelled")
                throw new InvalidOperationException("A damaged history record should leave received files and healthy history visible.");
            Show("History");
            if (list.Items.Count != 1 || list.Items[0].SubItems[1].Text != "Cancelled")
                throw new InvalidOperationException("The History filter should show cancelled deliveries and exclude inbox files.");
            search.Text = "NOT-FOUND";
            window.RefreshTransfers();
            if (list.Items.Count != 0 || !view.Controls.OfType<Label>()
                .Any(label => label.Visible && label.Text == "No matching filenames"))
                throw new InvalidOperationException("An empty search should explain that there are no filename matches.");
            search.Clear();
            if (list.Items.Count != 1 || list.Items[0].SubItems[1].Text != "Cancelled")
                throw new InvalidOperationException("Clearing the search should restore the selected view.");
            if (File.ReadAllText(damagedHistory) != "{")
                throw new InvalidOperationException("Reading history must preserve damaged records until the user clears them.");
            using (File.Open(validHistory, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                window.RefreshTransfers();
                var clear = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                    .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Clear history");
                if (list.Items.Count != 0 || !clear.Enabled || !view.Controls.OfType<Label>()
                    .Any(label => label.Visible && label.Text == "No readable transfer history"))
                    throw new InvalidOperationException("Unreadable history should explain the empty view and keep Clear history available.");
            }
            hub.ClearHistory();
            window.RefreshTransfers();
            if (list.Items.Count != 0 || !view.Controls.OfType<Label>()
                .Any(label => label.Visible && label.Text == "No transfer history"))
                throw new InvalidOperationException("An empty History filter should explain what is empty.");
            Show("All");
            if (list.Items.Count != 1 || !File.Exists(received))
                throw new InvalidOperationException("Clearing history should preserve received files.");
            var registry = new PhoneRegistry(hub.Root);
            var other = Hub.Digest(new string('b', 64));
            if (!registry.Add(other)) throw new InvalidOperationException("Unable to create a second phone fixture.");
            Exception? selectionError = null;
            using var choose = new System.Windows.Forms.Timer { Interval = 100 };
            choose.Tick += (_, _) =>
            {
                var chooser = Application.OpenForms.Cast<Form>().SingleOrDefault(form => form.Text == "Choose an iPhone · Relay");
                if (chooser == null) return;
                choose.Stop();
                try
                {
                    var layout = (TableLayoutPanel)chooser.Controls[0];
                    var choices = layout.Controls.OfType<ComboBox>().Single();
                    var submit = (Button)chooser.AcceptButton!;
                    if (choices.SelectedIndex != -1 || submit.Enabled)
                        throw new InvalidOperationException("Multiple phones must require an explicit recipient.");
                    if (chooser.ActiveControl != choices || chooser.CancelButton is not Button { DialogResult: DialogResult.Cancel })
                        throw new InvalidOperationException("The chooser should focus the recipient and provide an Escape action.");
                    RelayTheme.Apply(chooser, RelayAppearance.Dark, null, submit);
                    if (chooser.BackColor.GetBrightness() >= 0.4 || choices.ForeColor.GetBrightness() <= 0.6)
                        throw new InvalidOperationException("The chooser should use readable dark colors.");
                    if (screenshot != null) Capture(chooser, DialogScreenshot(screenshot, "Recipient"));
                    RelayTheme.Apply(chooser, RelayAppearance.HighContrast, null, submit);
                    if (choices.BackColor.ToArgb() != SystemColors.Window.ToArgb() ||
                        choices.ForeColor.ToArgb() != SystemColors.WindowText.ToArgb() ||
                        submit.FlatStyle != FlatStyle.System)
                        throw new InvalidOperationException("High contrast should use Windows colors and native buttons.");
                    RelayTheme.Apply(chooser, RelayTheme.Current(), null, submit);
                    choices.SelectedItem = choices.Items.Cast<TrustedPhone>().Single(phone => phone.Id == other);
                    submit.PerformClick();
                }
                catch (Exception error) { selectionError = error; chooser.Close(); }
            };
            choose.Start();
            var selected = PhoneWindows.Select(hub, window);
            if (selectionError != null) throw selectionError;
            if (selected?.Id != other) throw new InvalidOperationException("The selected iPhone should be the only destination.");
            TestPhoneDialogs(hub, window, original.Id, screenshot);
            ExpectMissing(() => hub.Enqueue(Path.Combine(root.FullName, "Missing.txt"), selected));
            Show("History");
            var failure = list.Items.Cast<ListViewItem>().Single(row => row.SubItems[1].Text == "Failed");
            failure.Selected = true;
            var retry = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Retry selected");
            if (!retry.Enabled || failure.SubItems[0].Text != "Missing.txt")
                throw new InvalidOperationException("Expected a failed send with a retry action.");
            hub.Enqueue(received, original);
            hub.Revoke(original);
            Show("Pending");
            list.Items.Cast<ListViewItem>().Single(row => row.SubItems[1].Text == "Undelivered").Selected = true;
            var recovery = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Save local copy…");
            if (!recovery.Enabled || !recovery.Visible)
                throw new InvalidOperationException("Staged files for removed phones should have a local recovery action.");
            var feedback = window.Controls[0].Controls.OfType<Label>()
                .Single(label => label.Text.StartsWith("This iPhone is no longer paired.", StringComparison.Ordinal));
            const string saved = "Saved a local copy.";
            feedback.Text = saved;
            window.RefreshTransfers();
            if (!recovery.Enabled || feedback.Text != saved)
                throw new InvalidOperationException("Refreshing a staged file should keep its recovery action and status message.");
            window.Close();
        }
        finally { root.Delete(true); }
    }

    static void TestExternalQueueUpdates()
    {
        var root = Directory.CreateTempSubdirectory("RelayQueueWindowTest");
        try
        {
            var hub = new Hub(Path.Combine(root.FullName, "profile"), Path.Combine(root.FullName, "inbox"));
            File.WriteAllText(Path.Combine(hub.Root, "phone"), Hub.Digest(new string('a', 64)));
            var phone = hub.Phones().Single();
            var first = Path.Combine(root.FullName, "First.txt");
            var explorerFile = Path.Combine(root.FullName, "From Explorer.txt");
            File.WriteAllText(first, "First file");
            File.WriteAllText(explorerFile, "Explorer file");
            hub.Enqueue(first, phone);

            using var window = new TransferWindow(hub, _ => throw new InvalidOperationException("Already paired"));
            bool shown = false;
            window.Shown += (_, _) => shown = true;
            window.Show();
            WaitForWindow(() => shown, "The transfer window did not show.");
            var list = window.Controls[0].Controls.OfType<ListView>().Single();
            list.Items[0].Selected = true;
            list.Items[0].Focused = true;

            // Explorer uses its own Hub instance and does not raise events on the window's Hub.
            var explorer = new Hub(hub.Root, hub.Inbox);
            explorer.Enqueue(explorerFile, phone);
            WaitForWindow(() => list.Items.Cast<ListViewItem>().Any(row => row.Text == "From Explorer.txt"),
                "A send from Explorer should appear without reactivating the window.");
            var original = list.Items.Cast<ListViewItem>().Single(row => row.Text == "First.txt");
            if (!original.Selected || !original.Focused)
                throw new InvalidOperationException("An Explorer send should keep the current selection and keyboard focus.");

            ExpectMissing(() => explorer.Enqueue(Path.Combine(root.FullName, "Missing from Explorer.txt"), phone));
            WaitForWindow(() => list.Items.Cast<ListViewItem>().Any(row => row.Text == "Missing from Explorer.txt" &&
                row.SubItems[1].Text == "Failed"), "A failed send from Explorer should appear in the open window.");

            var delivery = hub.PendingDeliveries().Single(entry => entry.Item.Name == "From Explorer.txt");
            var staged = Path.Combine(hub.Queue, delivery.Item.Id.ToString());
            File.Delete(staged);
            window.RefreshTransfers();
            var unavailable = list.Items.Cast<ListViewItem>().Single(row => row.Text == "From Explorer.txt");
            unavailable.Selected = true;
            var cancel = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Cancel delivery");
            if (unavailable.SubItems[1].Text != "Unavailable" || unavailable.SubItems[2].Text != phone.Name || !cancel.Enabled ||
                unavailable.Tag is not PendingDelivery { IsAvailable: false } unavailableDelivery)
                throw new InvalidOperationException("An unavailable delivery should show its recipient and offer cancellation.");
            var restore = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Restore from file…");
            if (!restore.Enabled) throw new InvalidOperationException("An unavailable file with a checksum should offer restoration.");
            hub.RestoreDelivery(unavailableDelivery, explorerFile);
            window.RefreshTransfers();
            var restored = list.Items.Cast<ListViewItem>().Single(row => row.Text == "From Explorer.txt");
            if (restored.SubItems[1].Text != "Waiting" || !restored.Selected)
                throw new InvalidOperationException("Restoring a staged file should make the same selected delivery available again.");
            var menu = list.ContextMenuStrip!;
            menu.Show(window, new Point(20, 20));
            if (!menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "Restore from file…").Available ||
                menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "Show in Explorer").Available)
                throw new InvalidOperationException("A queued delivery should offer restoration without received-file actions.");
            menu.Close();
            File.WriteAllText(staged + $".{phone.Id}.verify", "");
            window.RefreshTransfers();
            var reported = list.Items.Cast<ListViewItem>().Single(row => row.Text == "From Explorer.txt");
            if (reported.SubItems[1].Text != "Check copy" || !reported.Selected || !restore.Enabled)
                throw new InvalidOperationException("A verification report should show on the existing row and enable restoration.");
            File.Delete(staged);
            hub.CancelDelivery(unavailableDelivery);
            window.RefreshTransfers();
            if (File.ReadAllText(explorerFile) != "Explorer file" || hub.PendingDeliveries().Single().Item.Name != "First.txt" ||
                !list.Items.Cast<ListViewItem>().Any(row => row.Text == "From Explorer.txt" && row.SubItems[1].Text == "Cancelled"))
                throw new InvalidOperationException("Cancelling an unavailable delivery should preserve its source and other queued files.");
            bool rejected = false;
            try { hub.RestoreDelivery(unavailableDelivery, explorerFile); }
            catch (InvalidOperationException error) when (error.Message.Contains("no longer available")) { rejected = true; }
            if (!rejected || File.Exists(staged))
                throw new InvalidOperationException("A stale restoration action must not recreate a cancelled delivery.");
            window.Close();
        }
        finally { root.Delete(true); }
    }

    static void TestClipboardSending()
    {
        var root = Directory.CreateTempSubdirectory("RelayClipboardWindowTest");
        try
        {
            var hub = new Hub(Path.Combine(root.FullName, "profile"), Path.Combine(root.FullName, "inbox"));
            File.WriteAllText(Path.Combine(hub.Root, "phone"), Hub.Digest(new string('a', 64)));
            const string copied = "A résumé link\r\nhttps://example.test/relay";
            string clipboard = copied;
            int reads = 0;
            using var window = new TransferWindow(hub, _ => throw new InvalidOperationException("Already paired"),
                getClipboardText: () => { reads++; return clipboard; });
            window.Show();
            var sendClipboard = window.Controls[0].Controls.OfType<FlowLayoutPanel>()
                .SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Text == "Send clipboard");
            if (reads != 0 || !sendClipboard.Enabled)
                throw new InvalidOperationException("Opening the transfer window must not read the clipboard.");
            sendClipboard.PerformClick();
            clipboard = "The clipboard changed after clicking Send";
            WaitForWindow(() => sendClipboard.Enabled && hub.PendingDeliveries().Length == 1,
                "Sending clipboard text should add a queued delivery.");
            var delivery = hub.PendingDeliveries().Single();
            if (reads != 1 || delivery.Item.Name != "Clipboard.txt" || delivery.Item.Kind != "text" ||
                File.ReadAllText(Path.Combine(hub.Queue, delivery.Item.Id.ToString())) != copied ||
                delivery.Phone.Id != hub.Phones().Single().Id)
                throw new InvalidOperationException("Relay should queue the exact clipboard snapshot for the paired phone.");
            clipboard = "";
            sendClipboard.PerformClick();
            if (reads != 2 || hub.PendingDeliveries().Length != 1 || !window.Controls[0].Controls.OfType<Label>()
                .Any(label => label.Text == "Copy text or a link first."))
                throw new InvalidOperationException("An empty clipboard should show guidance without adding a delivery.");
            window.Close();
        }
        finally { root.Delete(true); }
    }

    static void WaitForWindow(Func<bool> condition, string message)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(8))
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        if (!condition()) throw new InvalidOperationException(message);
    }

    static void TestReceivedLink(TransferWindow window, ListView list, string inbox)
    {
        var file = Path.Combine(inbox, "Received link.txt");
        try
        {
            foreach (string note in new[] { "file:///C:/test.txt", "https://known.test@other.test", "https://one.test\nhttps://two.test" })
            {
                File.WriteAllText(file, note);
                if (ReceivedText.ReadWebLink(file) != null)
                    throw new InvalidOperationException("Only an unambiguous HTTP or HTTPS address should be opened.");
            }
            File.WriteAllText(file, " https://example.test:8443/a%20b?x=1#section\r\n");
            window.RefreshTransfers();
            list.Items.Cast<ListViewItem>().Single(row => Equals(row.Tag, file)).Selected = true;
            var menu = list.ContextMenuStrip!;
            using var check = new System.Windows.Forms.Timer { Interval = 100 };
            bool inspected = false;
            Exception? failure = null;
            check.Tick += (_, _) =>
            {
                var prompt = Application.OpenForms.Cast<Form>().SingleOrDefault(form => form.Text == "Received link · Relay");
                if (prompt == null) return;
                check.Stop();
                try
                {
                    var layout = prompt.Controls.OfType<TableLayoutPanel>().Single();
                    if (layout.Controls.OfType<Label>().Single().Text != "example.test" ||
                        layout.Controls.OfType<TextBox>().Single().Text != "https://example.test:8443/a%20b?x=1#section" ||
                        !ReferenceEquals(prompt.ActiveControl, prompt.CancelButton))
                        throw new InvalidOperationException("The link prompt should show its destination and default to cancel.");
                    inspected = true;
                }
                catch (Exception error) { failure = error; }
                finally { prompt.DialogResult = DialogResult.Cancel; }
            };
            menu.Show(window, new Point(20, 20));
            var action = menu.Items.Cast<ToolStripItem>().Single(item => item.Text == "Open web link…");
            if (!action.Available) throw new InvalidOperationException("The received link should have a browser action.");
            check.Start();
            action.PerformClick();
            menu.Close();
            if (failure != null) throw failure;
            if (!inspected) throw new InvalidOperationException("Expected a prompt before opening a web link.");
        }
        finally { File.Delete(file); }
    }

    static void TestPhoneDialogs(Hub hub, Form owner, string originalId, string? screenshot)
    {
        Exception? failure = null;
        using var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.Cast<Form>().SingleOrDefault(form => form.Text == "Paired iPhones · Relay");
            if (dialog == null) return;
            timer.Stop();
            try
            {
                var layout = (TableLayoutPanel)dialog.Controls[0];
                var choices = layout.Controls.OfType<ComboBox>().Single(combo => combo.AccessibleName == "Paired iPhones");
                if (dialog.ActiveControl != choices)
                    throw new InvalidOperationException("Device management should open with keyboard focus on the phone list.");
                choices.SelectedItem = choices.Items.Cast<TrustedPhone>().Single(phone => phone.Id == originalId);
                var name = layout.Controls.OfType<TextBox>().Single();
                var rename = layout.Controls.OfType<FlowLayoutPanel>().SelectMany(row => row.Controls.OfType<Button>())
                    .Single(button => button.Text == "Save &name");
                if (rename.Enabled) throw new InvalidOperationException("An unchanged name should not need saving.");
                name.Text = "Hallway iPhone";
                rename.PerformClick();
                if (hub.Phones().Single(phone => phone.Id == originalId).Name != "Hallway iPhone")
                    throw new InvalidOperationException("Saving an edited name did not update the selected phone.");
                RelayTheme.Apply(dialog, RelayAppearance.Dark);
                if (screenshot != null) Capture(dialog, DialogScreenshot(screenshot, "Devices"));
            }
            catch (Exception error) { failure = error; }
            finally { dialog.Close(); }
        };
        timer.Start();
        PhoneWindows.Manage(hub, _ => throw new InvalidOperationException("Unexpected pairing"), owner);
        if (failure != null) throw failure;

        using var pairing = new PairingWindow(hub, [new PairingWindow.Address(IPAddress.Parse("192.168.50.2"), "Test Ethernet", true)]);
        pairing.Prepare();
        pairing.Shown += (_, _) => pairing.BeginInvoke(() =>
        {
            try
            {
                if (!pairing.HasCode || pairing.ActiveControl?.AccessibleName != "Windows network address" ||
                    pairing.CancelButton is not Button { DialogResult: DialogResult.Cancel })
                    throw new InvalidOperationException("Pairing should display a QR code and support keyboard selection and Escape.");
                pairing.CancelButton.PerformClick();
            }
            catch (Exception error) { failure = error; pairing.Close(); }
        });
        pairing.ShowDialog(owner);
        if (failure != null) throw failure;
    }

    static string DialogScreenshot(string path, string name) =>
        Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path) + "-" + name + ".png");

    static void Capture(Form window, string path)
    {
        using var frame = new Bitmap(window.Width, window.Height);
        window.DrawToBitmap(frame, new Rectangle(0, 0, window.Width, window.Height));
        frame.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    static void TestFirewallSetup()
    {
        var executable = Path.Combine(Path.GetTempPath(), "Relay Firewall Test", "Relay.exe");
        var command = LanFirewall.CreateAllowCommand(executable);
        string[] expected =
        [
            "advfirewall", "firewall", "add", "rule", "name=Relay (Private local network)",
            "dir=in", "action=allow", $"program={executable}", "profile=private",
            "protocol=TCP", "localport=48731", "remoteip=LocalSubnet", "edge=no", "enable=yes"
        ];
        if (!command.UseShellExecute || command.Verb != "runas" ||
            !command.ArgumentList.SequenceEqual(expected))
            throw new InvalidOperationException("Relay must request approval for a firewall rule scoped to its executable and the private LAN.");
        if (LanFirewall.AllowsLocalSubnet("192.168.50.6") || !LanFirewall.AllowsLocalSubnet("LocalSubnet") ||
            !LanFirewall.AllowsLocalSubnet("192.168.50.6, localsubnet"))
            throw new InvalidOperationException("A rule for one address must not be reported as local subnet access.");
        _ = LanFirewall.Check(executable);
    }

    public static async Task Run()
    {
        TestFirewallSetup();
        TestFailedHistory();
        TestFinishedDeliveryCleanup();
        await TestUploadSurvivesReceiverRestart();
        var root=Directory.CreateTempSubdirectory("RelayTest");
        var hub=new Hub(Path.Combine(root.FullName,"profile"),Path.Combine(root.FullName,"inbox"));
        using var receiver=new Receiver(hub,true,ex=>throw ex);
        using var client=new HttpClient(new HttpClientHandler {
            ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert!.Equals(hub.Certificate)
        }) {BaseAddress=new Uri("https://"+receiver.Endpoint), Timeout=TimeSpan.FromSeconds(10)};
        void Check(bool ok) { if(!ok) throw new Exception("Verification failed"); }
        Check(Hub.IsLocalAddress(IPAddress.Loopback));
        Check(Hub.IsLocalAddress(IPAddress.Parse("192.168.1.5")));
        Check(Hub.IsLocalAddress(IPAddress.Parse("169.254.1.5")));
        Check(!Hub.IsLocalAddress(IPAddress.Parse("172.32.1.5")));
        Check(!Hub.IsLocalAddress(IPAddress.IPv6Loopback));
        Check(LocalAdvertisement.ServiceLabel("Relay-fixture", 12, IPAddress.Parse("192.168.1.15"))
            == "Relay-fixture-12-c0a8010f");
        async Task Pair(char ch)
        {
            var key=new string(ch,64);
            var ticket=JsonDocument.Parse(hub.Invite("127.0.0.1")).RootElement.GetProperty("ticket").GetString();
            client.DefaultRequestHeaders.Remove("X-Ticket");
            client.DefaultRequestHeaders.Remove("X-Key");
            client.DefaultRequestHeaders.Add("X-Ticket",ticket);
            client.DefaultRequestHeaders.Add("X-Key",key);
            (await client.PostAsync("/pair",null)).EnsureSuccessStatusCode();
            Check((await client.PostAsync("/pair",null)).StatusCode==HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Authorization=new("Bearer",key);
        }
        Check((await client.GetAsync("/queue")).StatusCode==HttpStatusCode.Unauthorized);
        Check((await client.GetAsync("/health")).StatusCode==HttpStatusCode.Unauthorized);
        var firstOwner = Hub.Digest(new string('a', 64));
        var originalTrust = Path.Combine(hub.Root, "phone");
        File.WriteAllText(originalTrust, firstOwner);
        client.DefaultRequestHeaders.Authorization = new("Bearer", new string('a',64));
        Check((await client.GetAsync("/health")).StatusCode==HttpStatusCode.NoContent);
        var originalPhone = hub.Phones().Single();
        Check(originalPhone.Id == firstOwner);
        hub.Rename(originalPhone, "Personal");
        Check(File.ReadAllText(originalTrust) == firstOwner);
        Check(hub.Phones().Single().Name == "Personal");
        await TestOffsetWaitsForAcceptedChunk(hub, client, firstOwner);
        await TestResumeAfterCancellingRequestBody(hub, client, firstOwner);
        await TestUploadCanFinalizeAfterStorageFailure(hub, client);
        await TestOffsetsBeyondFourGiB(hub, client, firstOwner);
        await TestEmptyUpload(hub, client);
        await TestLongUploadName(hub, client);
        for(int i=0;i<2;i++)
        {
            var path="/upload/"+Guid.NewGuid();
            var url=path+"?size=6&name=test.txt&offset=";
            (await client.PutAsync(url+"0",new StringContent("abc"))).EnsureSuccessStatusCode();
            Check(await client.GetStringAsync(path)=="3");
            Check((await client.PutAsync(url+"0",new StringContent("abc"))).StatusCode==HttpStatusCode.Conflict);
            (await client.PutAsync(url+"3",new StringContent("def"))).EnsureSuccessStatusCode();
            Check(await client.GetStringAsync(path)=="done");
        }
        var file=Path.Combine(hub.Inbox,"test (2).txt");
        Check(File.ReadAllText(file)=="abcdef");
        var digestId = Guid.NewGuid();
        var digestPath="/upload/"+digestId;
        var digestUrl=digestPath+"?size=3&offset=0&name=verified.txt&digest=";
        ReceiveFailure? checksumFailure = null;
        void RecordChecksumFailure(ReceiveFailure failure) => checksumFailure = failure;
        hub.ReceiveFailed += RecordChecksumFailure;
        try
        {
            using var badDigest = await client.PutAsync(digestUrl+new string('0',64),new StringContent("abc"));
            Check(badDigest.StatusCode == HttpStatusCode.UnprocessableEntity);
            Check(checksumFailure == new ReceiveFailure(new IncomingTransfer(firstOwner, digestId),
                "verified.txt", ReceiveFailureReason.ChecksumMismatch));
        }
        finally { hub.ReceiveFailed -= RecordChecksumFailure; }
        Check(await client.GetStringAsync(digestPath)=="0");
        Check(!File.Exists(Path.Combine(hub.Inbox,"verified.txt")));
        // Use an independently computed digest over the filename, separator and payload.
        var digest=Hub.Digest("verified.txt\0abc");
        (await client.PutAsync(digestUrl+digest,new StringContent("abc"))).EnsureSuccessStatusCode();
        Check(File.ReadAllText(Path.Combine(hub.Inbox,"verified.txt"))=="abc");
        Check(await client.GetStringAsync(digestPath)=="done");
        var recovered=Guid.NewGuid();
        File.WriteAllText(Path.Combine(hub.Root,Hub.Digest(new string('a',64))+"."+recovered+".commit"),"");
        Check(await client.GetStringAsync("/upload/"+recovered)=="done");
        Check((await client.PutAsync("/upload/"+Guid.NewGuid()+"?size=1&offset=0&name=..%5Cx",new StringContent("x"))).StatusCode==HttpStatusCode.BadRequest);
        foreach(var folder in new[] { hub.Root, hub.Queue, root.FullName })
        {
            try { hub.Enqueue(folder, originalPhone); throw new Exception("App data archive was allowed"); }
            catch(InvalidOperationException) {}
        }
        Check(!Directory.EnumerateFiles(hub.Queue).Any());
        hub.Enqueue(file, originalPhone);
        Check(hub.PendingDeliveries().Length==1);
        var item=(await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        Check(item.Sha256==Hub.Digest("abcdef"));
        await TestUnavailableQueueEntries(hub, client, firstOwner, item);
        hub.SetAccess(originalPhone, PhoneAccess.SendOnly);
        Check(!File.Exists(originalTrust));
        var restricted = new Hub(hub.Root, hub.Inbox).Phones().Single();
        Check(restricted.Access == PhoneAccess.SendOnly && restricted.Id == firstOwner && restricted.Name == "Personal");
        using (var denied = await client.GetAsync("/queue"))
            Check(denied.StatusCode == HttpStatusCode.Forbidden && await denied.Content.ReadAsStringAsync() == "receive-disabled");
        Check((await client.GetAsync("/queue/"+item.Id)).StatusCode==HttpStatusCode.Forbidden);
        Check((await client.DeleteAsync("/queue/"+item.Id)).StatusCode==HttpStatusCode.Forbidden);
        Check((await client.GetAsync("/health")).StatusCode==HttpStatusCode.NoContent);
        Check(await client.GetStringAsync("/upload/"+recovered)=="done");
        Check(hub.PendingDeliveries().Single().Item.Id == item.Id);
        bool enqueueBlocked = false;
        try { hub.Enqueue(file, originalPhone); }
        catch (InvalidOperationException error) when (error.Message.Contains("only allowed to send")) { enqueueBlocked = true; }
        Check(enqueueBlocked);
        var pausedFailure = hub.SendFailures(10).Single(failure => failure.Source == file);
        bool retryBlocked = false;
        try { hub.RetryFailure(pausedFailure.Id); }
        catch (InvalidOperationException error) when (error.Message.Contains("only allowed to send")) { retryBlocked = true; }
        Check(retryBlocked && hub.PendingDeliveries().Length == 1);
        hub.DismissFailure(pausedFailure.Id);
        hub.SetAccess(originalPhone, PhoneAccess.Both);
        Check(File.ReadAllText(originalTrust) == firstOwner);
        client.DefaultRequestHeaders.Range=new RangeHeaderValue(3,null);
        using (var ranged=await client.GetAsync("/queue/"+item.Id))
        {
            Check(ranged.StatusCode==HttpStatusCode.PartialContent);
            Check(ranged.Content.Headers.ContentRange?.ToString()=="bytes 3-5/6");
            Check(await ranged.Content.ReadAsStringAsync()=="def");
        }
        client.DefaultRequestHeaders.Range=null;
        await Pair('b');
        Check(hub.InviteAccepted);
        Check(File.ReadAllText(originalTrust) == firstOwner);
        var secondPhone = hub.Phones().Single(phone => phone.Id != firstOwner);
        var reopened = new Hub(hub.Root, hub.Inbox);
        Check(reopened.Phones().Length == 2);
        Check(reopened.Phones().Single(phone => phone.Id == firstOwner).Name == "Personal");
        Check(await client.GetStringAsync("/queue")=="[]");
        Check(await client.GetStringAsync("/upload/"+recovered)=="0");
        Check((await client.GetAsync("/queue/"+item.Id)).StatusCode==HttpStatusCode.NotFound);
        using (var foreignReport = await client.PostAsJsonAsync("/queue/verification-failed", new[] { item.Id }))
            foreignReport.EnsureSuccessStatusCode();
        Check(!hub.PendingDeliveries().Single(delivery => delivery.Item.Id == item.Id).VerificationReported);
        (await client.DeleteAsync("/queue/"+item.Id)).EnsureSuccessStatusCode();
        Check(hub.PendingDeliveries().Single().Phone.Id == firstOwner);
        var archiveSource = Path.Combine(root.FullName, "Folder to send");
        var nested = Path.Combine(archiveSource, "nested");
        Directory.CreateDirectory(Path.Combine(nested, "empty folder"));
        File.WriteAllText(Path.Combine(archiveSource, "notes.txt"), "Top-level notes");
        File.WriteAllText(Path.Combine(nested, "notes.txt"), "Nested notes");
        File.WriteAllText(Path.Combine(nested, "résumé.txt"), "Unicode filename");
        File.WriteAllBytes(Path.Combine(nested, "zero.bin"), []);
        hub.Enqueue(archiveSource, secondPhone);
        var secondId = hub.PendingDeliveries().Single(delivery => delivery.Phone.Id == secondPhone.Id).Item.Id;
        hub.SetAccess(secondPhone, PhoneAccess.ReceiveOnly);
        Check(!File.Exists(Path.Combine(hub.Root, "phones", secondPhone.Id + ".txt")));
        Check((await client.GetFromJsonAsync<Item[]>("/queue"))!.Single().Id == secondId);
        Check((await client.GetAsync("/upload/"+recovered)).StatusCode==HttpStatusCode.Forbidden);
        var blockedUpload = Guid.NewGuid();
        using (var denied = await client.PutAsync("/upload/"+blockedUpload+"?name=blocked.txt&offset=0&size=1", new StringContent("x")))
            Check(denied.StatusCode == HttpStatusCode.Forbidden && await denied.Content.ReadAsStringAsync() == "send-disabled");
        Check(!File.Exists(Path.Combine(hub.Root, secondPhone.Id + "." + blockedUpload + ".part")));
        Check(!File.Exists(Path.Combine(hub.Inbox, "blocked.txt")));
        client.DefaultRequestHeaders.Authorization=new("Bearer",new string('a',64));
        Check((await client.GetFromJsonAsync<Item[]>("/queue"))!.Single().Id == item.Id);
        Check((await client.GetAsync("/queue/"+secondId)).StatusCode==HttpStatusCode.NotFound);
        Check(hub.UndeliveredCopies().Length == 0);
        hub.Revoke(originalPhone);
        Check(!File.Exists(originalTrust));
        Check((await client.GetAsync("/queue")).StatusCode==HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Remove("X-Ticket");
        client.DefaultRequestHeaders.Remove("X-Key");
        using (var invite = JsonDocument.Parse(hub.Invite("127.0.0.1")))
        {
            client.DefaultRequestHeaders.Add("X-Ticket", invite.RootElement.GetProperty("ticket").GetString());
            client.DefaultRequestHeaders.Add("X-Key", new string('a', 64));
        }
        Check((await client.PostAsync("/pair", null)).StatusCode == HttpStatusCode.Conflict);
        Check(!hub.InviteAccepted);
        Check(hub.Phones().Single().Id == secondPhone.Id);
        client.DefaultRequestHeaders.Authorization=new("Bearer",new string('b',64));
        Check(hub.PendingDeliveries().Single().Item.Id == secondId);
        Check((await client.GetAsync("/queue/"+item.Id)).StatusCode==HttpStatusCode.NotFound);
        var unclaimed = new Hub(hub.Root, hub.Inbox).UndeliveredCopies().Single();
        Check(unclaimed.Item.Id == item.Id);
        var export = Directory.CreateDirectory(Path.Combine(root.FullName, "Recovery")).FullName;
        var existing = Path.Combine(export, item.Name);
        File.WriteAllText(existing, "An existing file");
        var saved = hub.SaveUndeliveredCopy(unclaimed, export);
        Check(saved != existing && File.ReadAllText(existing) == "An existing file");
        Check(File.ReadAllText(saved) == "abcdef");
        Check(File.ReadAllText(saved + ":Zone.Identifier").Contains("ZoneId=3"));
        Check(hub.UndeliveredCopies().Single().Item.Id == item.Id);
        var queuedPayload = Path.Combine(hub.Queue, item.Id.ToString());
        File.WriteAllText(queuedPayload, "ABCDEF");
        bool failedIntegrity = false;
        try { hub.SaveUndeliveredCopy(unclaimed, export); }
        catch (IOException error) when (error.Message.Contains("integrity check")) { failedIntegrity = true; }
        Check(failedIntegrity && Directory.GetFiles(export).Length == 2);
        using (File.Open(queuedPayload, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool locked = false;
            try { hub.DiscardUndeliveredCopy(unclaimed); }
            catch (IOException) { locked = true; }
            Check(locked && hub.UndeliveredCopies().Single().Item.Id == item.Id);
        }
        File.SetAttributes(queuedPayload, File.GetAttributes(queuedPayload) | FileAttributes.ReadOnly);
        hub.DiscardUndeliveredCopy(unclaimed);
        Check(hub.UndeliveredCopies().Length == 0 && !File.Exists(queuedPayload));
        Check(File.ReadAllText(saved) == "abcdef" && File.ReadAllText(file) == "abcdef");
        var zip=(await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        Check(zip.Name == "Folder to send.zip");
        var archiveBytes = await client.GetByteArrayAsync("/queue/" + zip.Id);
        Check(zip.Sha256 == Convert.ToHexString(SHA256.HashData(archiveBytes)));
        using (var archive = new System.IO.Compression.ZipArchive(new MemoryStream(archiveBytes)))
        {
            string[] names = ["nested/", "nested/empty folder/", "nested/notes.txt", "nested/résumé.txt",
                "nested/zero.bin", "notes.txt"];
            Check(archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).SequenceEqual(names));
            string EntryText(string name)
            {
                using var reader = new StreamReader(archive.GetEntry(name)!.Open());
                return reader.ReadToEnd();
            }
            Check(EntryText("notes.txt") == "Top-level notes");
            Check(EntryText("nested/notes.txt") == "Nested notes");
            Check(EntryText("nested/résumé.txt") == "Unicode filename");
            Check(archive.GetEntry("nested/zero.bin")!.Length == 0);
            Check(archive.GetEntry("nested/empty folder/")!.Length == 0);
        }
        (await client.DeleteAsync("/queue/"+zip.Id)).EnsureSuccessStatusCode();
        (await client.DeleteAsync("/queue/"+zip.Id)).EnsureSuccessStatusCode();
        Check(await client.GetStringAsync("/queue")=="[]");
        hub.SetAccess(secondPhone, PhoneAccess.Both);
        Check(File.Exists(Path.Combine(hub.Root, "phones", secondPhone.Id + ".txt")));
        Check(await client.GetStringAsync("/upload/"+blockedUpload)=="0");
        hub.Enqueue(file, secondPhone);
        var cancelled=hub.PendingDeliveries().Single();
        hub.CancelDelivery(cancelled);
        hub.CancelDelivery(cancelled);
        Check(hub.PendingDeliveries().Length==0 && File.Exists(file));
        Check((await client.GetAsync("/queue/"+cancelled.Item.Id)).StatusCode==HttpStatusCode.NotFound);
        var history=hub.DeliveryHistory(10);
        Check(history.Length==3 && history.Single(entry=>entry.Item.Id==zip.Id).Status=="Sent" &&
            history.Single(entry=>entry.Item.Id==item.Id).Status=="Cancelled" &&
            history.Single(entry=>entry.Item.Id==cancelled.Item.Id).Status=="Cancelled");
        hub.ClearHistory();
        Check(hub.DeliveryHistory(10).Length==0 && File.Exists(file));
        await TestAcknowledgementWithLockedCopy(hub, client, secondPhone, file);
        receiver.Dispose();
        root.Delete(true);
    }

    static async Task TestAcknowledgementWithLockedCopy(Hub hub, HttpClient client, TrustedPhone phone, string source)
    {
        hub.Enqueue(source, phone);
        var first = hub.PendingDeliveries().Single().Item;
        hub.Enqueue(source, phone);
        var next = hub.PendingDeliveries().Single(delivery => delivery.Item.Id != first.Id).Item;
        var payload = Path.Combine(hub.Queue, first.Id.ToString());
        var route = "/queue/" + first.Id;
        if (await client.GetStringAsync(route) != "abcdef")
            throw new InvalidOperationException("The phone should receive the first file before acknowledging it.");

        using (File.Open(payload, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var acknowledgement = await client.DeleteAsync(route);
            acknowledgement.EnsureSuccessStatusCode();
            using var repeated = await client.DeleteAsync(route);
            repeated.EnsureSuccessStatusCode();
            using var finished = await client.GetAsync(route);
            var manifest = await client.GetFromJsonAsync<Item[]>("/queue");
            if (finished.StatusCode != HttpStatusCode.NotFound || manifest?.Single() != next ||
                !File.Exists(payload) || hub.DeliveryHistory(10).Single() is not { Status: "Sent" } recorded || recorded.Item != first)
                throw new InvalidOperationException("Acknowledgement should record the first delivery once and leave the next in the queue.");
            if (await client.GetStringAsync("/queue/" + next.Id) != "abcdef")
                throw new InvalidOperationException("The next delivery should be available while the first staged copy is locked.");
        }

        hub.RecoverFinishedDeliveries();
        if (File.Exists(payload) || File.ReadAllText(source) != "abcdef" || hub.PendingDeliveries().Single().Item != next)
            throw new InvalidOperationException("Cleanup should remove only the acknowledged copy once it is unlocked.");
    }

    static async Task TestUploadSurvivesReceiverRestart()
    {
        var root = Directory.CreateTempSubdirectory("RelayRestartTest");
        try
        {
            var profile = Path.Combine(root.FullName, "profile");
            var inbox = Path.Combine(root.FullName, "inbox");
            var firstHub = new Hub(profile, inbox);
            using var invite = JsonDocument.Parse(firstHub.Invite("127.0.0.1"));
            var pin = invite.RootElement.GetProperty("pin").GetString();
            var key = new string('c', 64);
            var path = "/upload/" + Guid.NewGuid();
            const string name = "restart.txt";
            const string firstHalf = "before ";
            const string secondHalf = "after restart";
            string expected = firstHalf + secondHalf;
            string target = $"{path}?name={name}&size={expected.Length}&digest={Hub.Digest(name + "\0" + expected)}";
            string saved = Path.Combine(inbox, name);

            HttpClient Connect(Receiver receiver)
            {
                var client = new HttpClient(new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                        cert?.GetCertHashString(HashAlgorithmName.SHA256) == pin
                })
                {
                    BaseAddress = new Uri("https://" + receiver.Endpoint),
                    Timeout = TimeSpan.FromSeconds(10)
                };
                client.DefaultRequestHeaders.Authorization = new("Bearer", key);
                return client;
            }

            using (var first = new Receiver(firstHub, true, ex => throw ex))
            using (var client = Connect(first))
            {
                using var pairing = new HttpRequestMessage(HttpMethod.Post, "/pair");
                pairing.Headers.Add("X-Key", key);
                pairing.Headers.Add("X-Ticket", invite.RootElement.GetProperty("ticket").GetString());
                using var paired = await client.SendAsync(pairing);
                paired.EnsureSuccessStatusCode();

                using var chunk = new StringContent(firstHalf);
                using var response = await client.PutAsync(target + "&offset=0", chunk);
                response.EnsureSuccessStatusCode();
                if (File.Exists(saved)) throw new InvalidOperationException("A partial upload appeared in the inbox.");
            }

            using (var restarted = new Receiver(new Hub(profile, inbox), true, ex => throw ex))
            using (var client = Connect(restarted))
            {
                if (await client.GetStringAsync(path) != firstHalf.Length.ToString())
                    throw new InvalidOperationException("Restarting the receiver lost the original upload offset.");

                using var chunk = new StringContent(secondHalf);
                using var response = await client.PutAsync(target + "&offset=" + firstHalf.Length, chunk);
                response.EnsureSuccessStatusCode();
                if (File.ReadAllText(saved) != expected)
                    throw new InvalidOperationException("The received bytes changed after resuming the upload.");
            }

            using var reopened = new Receiver(new Hub(profile, inbox), true, ex => throw ex);
            using var retry = Connect(reopened);
            if (await retry.GetStringAsync(path) != "done")
                throw new InvalidOperationException("Restarting the receiver lost the completed upload receipt.");
            using var replay = new StringContent(secondHalf);
            using var replayed = await retry.PutAsync(target + "&offset=" + firstHalf.Length, replay);
            replayed.EnsureSuccessStatusCode();
            if (Directory.GetFiles(inbox).Length != 1 || File.ReadAllText(saved) != expected)
                throw new InvalidOperationException("Replaying a completed upload after restart changed the inbox.");
        }
        finally { root.Delete(true); }
    }

    static async Task TestOffsetWaitsForAcceptedChunk(Hub hub, HttpClient client, string owner)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var body = new HeldChunk(timeout.Token, "abc"u8.ToArray(), "def"u8.ToArray());
        var id = Guid.NewGuid();
        var path = "/upload/" + id;
        var staging = Path.Combine(hub.Root, owner + "." + id + ".part");
        var upload = client.PutAsync(path + "?size=9&name=fixture.txt&offset=0", body, timeout.Token);
        Task<string> offset;
        try
        {
            while (!File.Exists(staging)) await Task.Delay(15, timeout.Token);
            offset = client.GetStringAsync(path, timeout.Token);
            var result = await Task.WhenAny(offset, Task.Delay(200, timeout.Token));
            if (result == offset) throw new InvalidOperationException("An offset read completed before the upload chunk finished.");
        }
        finally { body.Release(); }
        using var response = await upload;
        response.EnsureSuccessStatusCode();
        if (await offset != "6") throw new InvalidOperationException("The offset read missed part of the accepted upload.");
    }

    static async Task TestResumeAfterCancellingRequestBody(Hub hub, HttpClient client, string owner)
    {
        const string name = "cancelled-chunk.bin";
        const int firstLength = 64 * 1024;
        byte[] expected = new byte[2 * firstLength];
        new Random(2025).NextBytes(expected);
        byte[] hashInput = [.. Encoding.UTF8.GetBytes(name), 0, .. expected];
        string digest = Convert.ToHexString(SHA256.HashData(hashInput));
        var id = Guid.NewGuid();
        var path = "/upload/" + id;
        var target = FormattableString.Invariant($"{path}?size={expected.Length}&name={name}&digest={digest}&offset=");
        var staging = Path.Combine(hub.Root, owner + "." + id + ".part");
        var saved = Path.Combine(hub.Inbox, name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var body = new HeldChunk(cancel.Token, expected.AsMemory(0, firstLength), expected.AsMemory(firstLength));
        var upload = client.PutAsync(target + "0", body, cancel.Token);
        try
        {
            // Confirm that the server has written some bytes before closing
            // the HTTP request. The second half is still held on the client.
            while (true)
            {
                if (File.Exists(staging))
                {
                    using var partial = File.Open(staging, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (partial.Length > 0) break;
                }
                await Task.Delay(15, deadline.Token);
            }
            cancel.Cancel();
            using var unexpected = await upload;
            throw new InvalidOperationException("The interrupted upload unexpectedly returned a response.");
        }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested && cancel.IsCancellationRequested) { }
        finally { cancel.Cancel(); }

        string offset = await client.GetStringAsync(path, deadline.Token);
        if (!int.TryParse(offset, out int written) || written <= 0 || written > firstLength || File.Exists(saved))
            throw new InvalidOperationException("The interrupted upload returned an invalid saved offset or published an incomplete file.");

        using var remainder = new ByteArrayContent(expected, written, expected.Length - written);
        using var resumed = await client.PutAsync(target + offset, remainder, deadline.Token);
        resumed.EnsureSuccessStatusCode();
        if (await client.GetStringAsync(path, deadline.Token) != "done" ||
            !File.ReadAllBytes(saved).AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Resuming the interrupted upload did not save the original contents.");
        File.Delete(saved);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, uint inputSize,
        IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    static async Task TestUploadCanFinalizeAfterStorageFailure(Hub hub, HttpClient client)
    {
        const string name = "disk-full.txt";
        var full = new IOException("Disk full", unchecked((int)0x80070070));
        var locked = new IOException("Locked file", unchecked((int)0x80070020));
        if (!Hub.DescribeSendFailure(full).Contains("Free space on the drive where Relay stores its queue") ||
            Hub.DescribeSendFailure(locked) != locked.Message)
            throw new InvalidOperationException("Queue failures should explain recovery only for storage exhaustion.");
        var id = Guid.NewGuid();
        var path = "/upload/" + id;
        var target = $"{path}?name={name}&size=3&digest={Hub.Digest(name + "\0abc")}&offset=";
        var saved = Path.Combine(hub.Inbox, name);
        // Simulate the Windows error after receiving the last bytes and
        // before committing the file without filling the runner's disk.
        void SimulateFullDisk(ReceiveProgress _) => throw new IOException("Test disk full", unchecked((int)0x80070070));
        ReceiveFailure? reported = null;
        void RecordFailure(ReceiveFailure failure) => reported = failure;
        hub.Receiving += SimulateFullDisk;
        hub.ReceiveFailed += RecordFailure;
        try
        {
            using var data = new StringContent("abc");
            using var response = await client.PutAsync(target + "0", data);
            if ((int)response.StatusCode != 507 || File.Exists(saved))
                throw new InvalidOperationException("A disk-full upload must return 507 without publishing the file.");
            if (reported is not { Reason: ReceiveFailureReason.StorageFull } || reported.Transfer.UploadId != id || reported.Name != name)
                throw new InvalidOperationException("A disk-full upload should report the affected transfer to Windows.");
        }
        finally
        {
            hub.Receiving -= SimulateFullDisk;
            hub.ReceiveFailed -= RecordFailure;
        }

        if (await client.GetStringAsync(path) != "3")
            throw new InvalidOperationException("The receiver lost accepted bytes after a storage failure.");
        using var empty = new ByteArrayContent([]);
        using var retry = await client.PutAsync(target + "3", empty);
        retry.EnsureSuccessStatusCode();
        if (await client.GetStringAsync(path) != "done" || File.ReadAllText(saved) != "abc")
            throw new InvalidOperationException("The retry did not finalize the file with its original bytes.");
        File.Delete(saved);
    }

    static async Task TestEmptyUpload(Hub hub, HttpClient client)
    {
        const string name = "zero-byte.bin";
        var path = "/upload/" + Guid.NewGuid();
        var saved = Path.Combine(hub.Inbox, name);
        using var empty = new ByteArrayContent([]);
        using var response = await client.PutAsync($"{path}?name={name}&offset=0&size=0&digest={Hub.Digest(name + "\0")}", empty);
        response.EnsureSuccessStatusCode();
        if (await client.GetStringAsync(path) != "done" || new FileInfo(saved).Length != 0)
            throw new InvalidOperationException("A zero-byte upload should save an empty file under its original name.");
        File.Delete(saved);
    }

    static async Task TestLongUploadName(Hub hub, HttpClient client)
    {
        var stem = new string('x', 246);
        var name = stem + "🚀abc.txt";
        var original = Path.Combine(hub.Inbox, name);
        var occupied = Path.Combine(hub.Inbox, stem + " (2).txt");
        var next = Path.Combine(hub.Inbox, stem + " (3).txt");
        try
        {
            async Task Send(string text)
            {
                var path = "/upload/" + Guid.NewGuid();
                var query = $"?name={Uri.EscapeDataString(name)}&offset=0&size={text.Length}&digest={Hub.Digest(name + "\0" + text)}";
                using var content = new StringContent(text);
                using var result = await client.PutAsync(path + query, content);
                result.EnsureSuccessStatusCode();
                if (await client.GetStringAsync(path) != "done")
                    throw new InvalidOperationException("The long-name upload did not commit.");
            }

            await Send("original");
            File.WriteAllText(occupied, "existing numbered file");
            await Send("third file");
            if (File.ReadAllText(original) != "original" || File.ReadAllText(occupied) != "existing numbered file" ||
                File.ReadAllText(next) != "third file")
                throw new InvalidOperationException("The long-name upload must keep earlier files and save the duplicate with a valid suffix.");
        }
        finally
        {
            File.Delete(original);
            File.Delete(occupied);
            File.Delete(next);
        }
    }

    static async Task TestOffsetsBeyondFourGiB(Hub hub, HttpClient client, string owner)
    {
        const long offset = (1L << 32) + 19;
        const string name = "large-offset.bin";
        const uint setSparse = 0x000900C4; // FSCTL_SET_SPARSE
        byte[] tail = [0x01, 0x22, 0x44, 0x88, 0xff];
        long size = offset + tail.Length;
        var uploadId = Guid.NewGuid();
        var upload = "/upload/" + uploadId;
        var partial = Path.Combine(hub.Root, $"{owner}.{uploadId}.part");
        using (var file = File.Create(partial))
        {
            if (!DeviceIoControl(file.SafeFileHandle, setSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not create the sparse transfer fixture.");
            file.SetLength(offset);
        }

        if (await client.GetStringAsync(upload) != FormattableString.Invariant($"{offset}"))
            throw new InvalidOperationException("The resume query truncated the saved upload offset.");

        using var content = new ByteArrayContent(tail);
        using var result = await client.PutAsync(FormattableString.Invariant($"{upload}?name={name}&size={size}&offset={offset}"), content);
        result.EnsureSuccessStatusCode();
        if (await client.GetStringAsync(upload) != "done")
            throw new InvalidOperationException("The resumed upload did not commit.");

        var received = Path.Combine(hub.Inbox, name);
        if (new FileInfo(received).Length != size)
            throw new InvalidOperationException("The received file size was truncated.");
        var delivery = new Item(Guid.NewGuid(), name, size, "file");
        var staged = Path.Combine(hub.Queue, delivery.Id.ToString());
        File.Move(received, staged);
        File.WriteAllText(staged + "." + owner + ".json", JsonSerializer.Serialize(delivery));
        try
        {
            var listed = (await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
            if (listed.Id != delivery.Id || listed.Size != size)
                throw new InvalidOperationException("The download manifest truncated the file size.");

            var path = "/queue/" + delivery.Id;
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Range = new RangeHeaderValue(offset - 2, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != offset - 2 ||
                range.To != size - 1 || range.Length != size || response.Content.Headers.ContentLength != tail.Length + 2)
                throw new InvalidOperationException("The range response truncated the large file offset.");
            byte[] expected = [0, 0, ..tail];
            if (!(await response.Content.ReadAsByteArrayAsync()).SequenceEqual(expected))
                throw new InvalidOperationException("The range response returned different bytes from the resumed upload.");
        }
        finally
        {
            // Keep this fixture out of normal delivery history and the inbox.
            File.Delete(staged + "." + owner + ".json");
            File.Delete(staged);
        }
    }

    sealed class HeldChunk(CancellationToken timeout, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> suffix) : HttpContent
    {
        readonly TaskCompletionSource continuation = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => continuation.TrySetResult();

        protected override bool TryComputeLength(out long length)
        {
            length = prefix.Length + (long)suffix.Length;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(prefix, timeout);
            await stream.FlushAsync(timeout);
            await continuation.Task.WaitAsync(timeout);
            await stream.WriteAsync(suffix, timeout);
        }
    }

    static async Task TestUnavailableQueueEntries(Hub hub, HttpClient client, string owner, Item healthy)
    {
        var unreadableId = Guid.NewGuid();
        var unreadable = Path.Combine(hub.Queue, $"{unreadableId}.{owner}.json");
        var missing = new Item(Guid.NewGuid(), "Missing.txt", 1, "file");
        var missingRecord = Path.Combine(hub.Queue, $"{missing.Id}.{owner}.json");
        var incomplete = new Item(Guid.NewGuid(), "Incomplete.txt", 6, "file", Hub.Digest("abcdef"));
        var partial = Path.Combine(hub.Queue, incomplete.Id.ToString());
        var incompleteRecord = partial + $".{owner}.json";
        var candidate = Path.Combine(hub.Inbox, "Replacement fixture.txt");
        try
        {
            File.WriteAllText(unreadable, "{");
            File.WriteAllText(missingRecord, JsonSerializer.Serialize(missing));
            File.WriteAllText(incompleteRecord, JsonSerializer.Serialize(incomplete));
            File.WriteAllText(partial, "abc");

            var pending = hub.PendingDeliveries(out int unavailable).Single();
            if (pending.Item != healthy || unavailable != 3)
                throw new InvalidOperationException("The Windows list should keep the healthy delivery and count the three unavailable entries.");
            var manifest = await client.GetFromJsonAsync<Item[]>("/queue");
            if (manifest?.Single() != healthy || await client.GetStringAsync("/queue/" + healthy.Id) != "abcdef")
                throw new InvalidOperationException("The phone should still be able to read the healthy delivery.");
            using var details = await client.GetFromJsonAsync<JsonDocument>("/queue?includeUnavailable=1");
            var detailedFiles = details!.RootElement.GetProperty("files").Deserialize<Item[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var unavailableIds = details.RootElement.GetProperty("unavailable").Deserialize<Guid[]>();
            if (detailedFiles?.Single() != healthy || unavailableIds?.Length != 3 ||
                !unavailableIds.ToHashSet().SetEquals([unreadableId, missing.Id, incomplete.Id]))
                throw new InvalidOperationException("The detailed manifest should identify unavailable deliveries without publishing their metadata.");
            async Task ExpectUnavailable(Guid id)
            {
                using var response = await client.GetAsync("/queue/" + id);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable ||
                    await response.Content.ReadAsStringAsync() != "delivery-unavailable")
                    throw new InvalidOperationException("An unavailable staged file should be distinguishable from a cancelled delivery.");
            }
            await ExpectUnavailable(missing.Id);
            await ExpectUnavailable(incomplete.Id);
            using (File.Open(Path.Combine(hub.Queue, healthy.Id.ToString()), FileMode.Open, FileAccess.Read, FileShare.None))
                await ExpectUnavailable(healthy.Id);
            if (await client.GetStringAsync("/queue/" + healthy.Id) != "abcdef")
                throw new InvalidOperationException("An unlocked delivery should still have its original bytes and ID.");
            if (File.ReadAllText(unreadable) != "{" || File.ReadAllText(partial) != "abc" ||
                !File.Exists(missingRecord) || !File.Exists(incompleteRecord))
                throw new InvalidOperationException("Reading the queue should preserve unavailable entries for recovery.");

            var repair = hub.PendingDeliveries(out _, includeUnavailable: true).Single(delivery => delivery.Item == incomplete);
            File.WriteAllText(candidate, "ABCDEF");
            bool wrongFile = false;
            try { hub.RestoreDelivery(repair, candidate); }
            catch (IOException error) when (error.Message.Contains("does not match")) { wrongFile = true; }
            if (!wrongFile || File.ReadAllText(partial) != "abc" || Directory.EnumerateFiles(hub.Queue, "*.restore.tmp").Any())
                throw new InvalidOperationException("A different file of the same size must leave the original staged bytes alone.");
            File.WriteAllText(candidate, "abcdef");
            hub.RestoreDelivery(repair, candidate);
            var restored = hub.PendingDeliveries(out unavailable);
            if (restored.Length != 2 || unavailable != 2 || !restored.Any(delivery => delivery.Item == incomplete))
                throw new InvalidOperationException("Restoring a staged copy should make its original delivery available again.");
            using var resume = new HttpRequestMessage(HttpMethod.Get, "/queue/" + incomplete.Id);
            resume.Headers.Range = new RangeHeaderValue(3, 5);
            using var resumed = await client.SendAsync(resume);
            if (resumed.StatusCode != HttpStatusCode.PartialContent || await resumed.Content.ReadAsStringAsync() != "def")
                throw new InvalidOperationException("The restored queue entry should serve the remaining bytes at the saved offset.");

            File.WriteAllText(partial, "ABCDEF");
            File.SetAttributes(partial, File.GetAttributes(partial) | FileAttributes.ReadOnly);
            using (var report = await client.PostAsJsonAsync("/queue/verification-failed", new[] { incomplete.Id, incomplete.Id }))
                report.EnsureSuccessStatusCode();
            var sameSize = new Hub(hub.Root, hub.Inbox).PendingDeliveries().Single(delivery => delivery.Item == incomplete);
            if (!sameSize.VerificationReported || hub.PendingDeliveries().Single(delivery => delivery.Item == healthy).VerificationReported)
                throw new InvalidOperationException("Verification reports should identify only the affected delivery and survive a restart.");
            hub.RestoreDelivery(sameSize, candidate);
            if (await client.GetStringAsync("/queue/" + incomplete.Id) != "abcdef" ||
                hub.PendingDeliveries().Single(delivery => delivery.Item.Id == incomplete.Id).VerificationReported)
                throw new InvalidOperationException("A same-size staged copy should be replaceable without changing its delivery.");
        }
        finally
        {
            File.Delete(unreadable);
            File.Delete(missingRecord);
            File.Delete(incompleteRecord);
            if (File.Exists(partial)) File.SetAttributes(partial, FileAttributes.Normal);
            File.Delete(partial);
            File.Delete(candidate);
        }
    }

    static void TestFinishedDeliveryCleanup()
    {
        var root = Directory.CreateTempSubdirectory("RelayFinishedDeliveryTest");
        try
        {
            var hub = new Hub(Path.Combine(root.FullName, "profile"), Path.Combine(root.FullName, "inbox"));
            var owner = Hub.Digest(new string('a', 64));
            var history = Directory.CreateDirectory(Path.Combine(hub.Root, "history")).FullName;
            var source = Path.Combine(root.FullName, "Original.txt");
            File.WriteAllText(source, "Original content");

            string Stage(string? status, bool pending = false, bool corrupt = false, bool wrongSize = false)
            {
                var id = Guid.NewGuid();
                var staged = Path.Combine(hub.Queue, id.ToString());
                File.Copy(source, staged);
                var item = new Item(id, "Original.txt", new FileInfo(staged).Length + (wrongSize ? 1 : 0), "file");
                var record = JsonSerializer.Serialize(item);
                if (status != null)
                    File.WriteAllText(Path.Combine(history, $"{id}.{owner}.{status}.json"), corrupt ? "{" : record);
                if (pending) File.WriteAllText(staged + $".{owner}.json", record);
                return staged;
            }

            var sent = Stage("Sent");
            var cancelled = Stage("Cancelled");
            var pending = Stage("Sent", pending: true);
            var preparing = Stage(null);
            var corrupt = Stage("Sent", corrupt: true);
            var wrongSize = Stage("Sent", wrongSize: true);
            var locked = Stage("Sent");
            File.SetAttributes(cancelled, FileAttributes.ReadOnly);
            try
            {
                using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    hub.RecoverFinishedDeliveries();
                    if (File.Exists(sent) || File.Exists(cancelled) || !File.Exists(locked) || Directory.GetFiles(history).Length != 6)
                        throw new InvalidOperationException("Startup should reclaim finished copies and leave a locked copy and all receipts.");

                    var late = Stage("Cancelled");
                    if (hub.ClearHistory() != 2 || File.Exists(late) || Directory.GetFiles(history).Length != 2 ||
                        !File.Exists(Path.Combine(history, $"{Path.GetFileName(locked)}.{owner}.Sent.json")))
                        throw new InvalidOperationException("Clear History should remove finished copies it can reclaim and keep the receipts it still needs.");
                }
                hub.RecoverFinishedDeliveries();
                if (File.Exists(locked) || new[] { pending, preparing, corrupt, wrongSize }
                    .Any(path => File.ReadAllText(path) != "Original content") || File.ReadAllText(source) != "Original content" ||
                    !File.Exists(pending + $".{owner}.json") || hub.ClearHistory() != 1 || Directory.GetFiles(history).Length != 1)
                    throw new InvalidOperationException("A later cleanup should remove the unlocked copy while preserving pending, original, and uncertain files.");
            }
            finally
            {
                if (File.Exists(cancelled)) File.SetAttributes(cancelled, FileAttributes.Normal);
            }
        }
        finally { root.Delete(true); }
    }

    static void ExpectMissing(Action send)
    {
        try { send(); }
        catch (FileNotFoundException) { return; }
        throw new InvalidOperationException("Sending a missing source should fail.");
    }

    static void TestFailedHistory()
    {
        var root = Directory.CreateTempSubdirectory("RelayFailedSendTest");
        try
        {
            var profile = Path.Combine(root.FullName, "profile");
            var inbox = Path.Combine(root.FullName, "inbox");
            var hub = new Hub(profile, inbox);
            var registry = new PhoneRegistry(profile);
            var firstId = Hub.Digest(new string('a', 64));
            var secondId = Hub.Digest(new string('b', 64));
            if (!registry.Add(firstId) || !registry.Add(secondId))
                throw new InvalidOperationException("Could not create paired-phone fixtures.");
            var first = hub.Phones().Single(phone => phone.Id == firstId);
            var source = Path.Combine(root.FullName, "Document.txt");
            ExpectMissing(() => hub.Enqueue(source, first));
            ExpectMissing(() => hub.Enqueue(source, first, "text"));

            var restarted = new Hub(profile, inbox);
            var failure = restarted.SendFailures(10).Single();
            if (failure.Source != source || failure.PhoneId != firstId)
                throw new InvalidOperationException("Failed history should preserve only the original file and recipient.");
            ExpectMissing(() => restarted.RetryFailure(failure.Id));
            if (restarted.SendFailures(10).Single().Id != failure.Id)
                throw new InvalidOperationException("A failed retry should update the original history entry.");

            // A prior process may have stopped before publishing its queue metadata.
            var stale = Path.Combine(restarted.Queue, failure.Id.ToString());
            File.WriteAllText(stale, "Old staged copy");
            File.SetAttributes(stale, FileAttributes.ReadOnly);
            File.WriteAllText(source, "Original");
            restarted.Rename(first, "Renamed iPhone");
            restarted.RetryFailure(failure.Id);
            var queued = restarted.PendingDeliveries().Single();
            if (queued.Phone.Id != firstId || queued.Item.Id != failure.Id ||
                File.ReadAllText(stale) != "Original" || File.ReadAllText(source) != "Original" ||
                restarted.SendFailures(10).Length != 0)
                throw new InvalidOperationException("Retry should publish one fresh copy for the original iPhone.");

            // Cover a stop after queue publication but before failed-history cleanup.
            var storage = new FailedSends(Path.Combine(profile, "failed"));
            storage.Write(failure);
            if (restarted.SendFailures(10).Length != 0)
                throw new InvalidOperationException("A committed send must not appear retryable.");
            bool duplicateRejected = false;
            try { restarted.RetryFailure(failure.Id); }
            catch (InvalidOperationException error) when (error.Message.Contains("already queued")) { duplicateRejected = true; }
            if (!duplicateRejected || restarted.PendingDeliveries().Length != 1)
                throw new InvalidOperationException("Retry must not duplicate a committed send.");
            restarted.CancelDelivery(queued);
            if (storage.Read(failure.Id) != null)
                throw new InvalidOperationException("Finishing a send should retire its failed history entry.");

            TestInterruptedSendPreparation(profile, inbox, source, first);

            var missing = Path.Combine(root.FullName, "Missing.txt");
            ExpectMissing(() => restarted.Enqueue(missing, first));
            var revoked = restarted.SendFailures(10).Single();
            restarted.Revoke(first);
            bool revokedRejected = false;
            try { restarted.RetryFailure(revoked.Id); }
            catch (InvalidOperationException error) when (error.Message.Contains("no longer paired")) { revokedRejected = true; }
            if (!revokedRejected || restarted.PendingDeliveries().Length != 0)
                throw new InvalidOperationException("Retries must stay blocked after recipient revocation.");
            restarted.DismissFailure(revoked.Id);
            if (restarted.SendFailures(10).Length != 0 || !File.Exists(source))
                throw new InvalidOperationException("Dismissing a failure should only change history.");
        }
        finally { root.Delete(true); }
    }

    static void TestInterruptedSendPreparation(string profile, string inbox, string source, TrustedPhone recipient)
    {
        var reader = new Hub(profile, inbox);
        var storage = new FailedSends(Path.Combine(profile, "failed"));
        var id = Guid.NewGuid();
        var payload = Path.Combine(reader.Queue, id.ToString());
        using var ready = new ManualResetEventSlim();
        using var stop = new ManualResetEventSlim();
        var staging = Task.Run(() =>
        {
            using var preparation = new Mutex(true, @"Local\RelayRetry-" + id.ToString("N"));
            try
            {
                storage.Write(new FailedSend(id, source, recipient.Id, recipient.Name,
                    "Relay stopped while preparing this delivery.", DateTime.UtcNow, Preparing: true));
                File.WriteAllText(payload, "Interrupted bytes");
                ready.Set();
                if (!stop.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The staging test did not finish.");
            }
            finally { preparation.ReleaseMutex(); }
        });
        try
        {
            if (!ready.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The staging test did not start.");
            if (reader.SendFailures(10).Length != 0)
                throw new InvalidOperationException("An active send must not appear as failed.");
            reader.ClearHistory();
            if (storage.Read(id) is not { Preparing: true })
                throw new InvalidOperationException("Clearing history must preserve preparations that are still active.");
        }
        finally
        {
            stop.Set();
            staging.GetAwaiter().GetResult();
        }

        var reopened = new Hub(profile, inbox);
        var recovered = reopened.SendFailures(10).Single();
        if (recovered.Id != id || recovered.Source != source || recovered.PhoneId != recipient.Id || !recovered.Preparing)
            throw new InvalidOperationException("Interrupted preparation must retain its source, recipient, and delivery ID.");
        reopened.RetryFailure(id);
        var delivery = reopened.PendingDeliveries().Single();
        if (delivery.Item.Id != id || delivery.Phone.Id != recipient.Id || File.ReadAllText(payload) != File.ReadAllText(source) ||
            reopened.SendFailures(10).Length != 0)
            throw new InvalidOperationException("Retry must replace interrupted bytes and queue the original delivery once.");
        reopened.CancelDelivery(delivery);
    }
}

