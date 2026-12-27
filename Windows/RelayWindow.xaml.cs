using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using QRCoder;

sealed record QueueRow(Guid Id, string Name, string Meta);
sealed record DeviceRow(Guid Id, string Name, string Meta);
sealed record TargetDeviceOption(Guid? DeviceId, string Label);
sealed record MessageRow(
    Guid Id,
    string Preview,
    string Meta,
    string? LinkUrl,
    Visibility LinkVisibility,
    string? SavedPath,
    Visibility SaveVisibility,
    Visibility OpenLocationVisibility);
sealed record ReceivedRow(
    string FullPath,
    string Name,
    string Meta,
    Visibility CopyTextVisibility,
    Visibility CopyImageVisibility,
    string? LinkUrl,
    Visibility LinkVisibility,
    BitmapSource? Thumbnail,
    Visibility ThumbnailVisibility);

public partial class RelayWindow : Window
{
    readonly Hub hub;
    readonly AppSettings settings;
    readonly ReceiverController receiverController;
    readonly GlobalHotkeyManager hotkeyManager;
    readonly Action quitApp;
    readonly DispatcherTimer qrTimer;
    readonly DispatcherTimer inboxDebounceTimer;
    readonly DispatcherTimer transferClearTimer;
    readonly DispatcherTimer dragLeaveTimer;
    readonly Dictionary<string, BitmapSource?> thumbnailCache = new(StringComparer.OrdinalIgnoreCase);

    FileSystemWatcher? inboxWatcher;
    CancellationTokenSource? busyCts;
    ReceivedRow[] allReceived = [];
    DateTime qrExpiresAt;
    string? currentInviteJson;
    bool showingSettings;
    bool addingDevice;
    bool allowClose;
    bool busy;
    bool firewallCheckInFlight;
    bool recordingHotkey;
    bool recordingIncludeWin;
    bool dropOverlayVisible;
    string? primaryIp;

    internal RelayWindow(Hub hub, AppSettings settings, ReceiverController receiverController, GlobalHotkeyManager hotkeyManager, Action quitApp)
    {
        this.hub = hub;
        this.settings = settings;
        this.receiverController = receiverController;
        this.hotkeyManager = hotkeyManager;
        this.quitApp = quitApp;
        InitializeComponent();

        hub.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (addingDevice && hub.ListDevices().Length > 0 && currentInviteJson == null)
                addingDevice = false;
            RefreshAll();
        });
        receiverController.StateChanged += () => Dispatcher.BeginInvoke(UpdateReceiverStatus);
        hub.TransferProgressChanged += progress => Dispatcher.BeginInvoke(() => HandleTransferProgress(progress));
        hub.Received += name => Dispatcher.BeginInvoke(() =>
        {
            RefreshReceived();
            ShowBanner($"Received {name}.", isError: false);
        });

        qrTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        qrTimer.Tick += (_, _) => UpdateQrCountdown();

        inboxDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        inboxDebounceTimer.Tick += (_, _) =>
        {
            inboxDebounceTimer.Stop();
            RefreshReceived();
        };

        transferClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        transferClearTimer.Tick += (_, _) =>
        {
            transferClearTimer.Stop();
            if (!busy) TransferStrip.Visibility = Visibility.Collapsed;
        };

        dragLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        dragLeaveTimer.Tick += (_, _) =>
        {
            dragLeaveTimer.Stop();
            HideDropOverlay();
        };

        ResetInboxWatcher();
        RefreshAll();
    }

    void HandleTransferProgress(TransferProgress progress)
    {
        transferClearTimer.Stop();
        var pct = progress.TotalBytes > 0 ? Math.Clamp(progress.TransferredBytes * 100.0 / progress.TotalBytes, 0, 100) : 100;
        var speedText = progress.BytesPerSecond > 1024
            ? $" · {RelayHelpers.FormatSize((long)progress.BytesPerSecond)}/s"
            : "";
        var verb = progress.Direction == "in" ? "Receiving" : "Sending";
        TransferStripText.Text = $"{verb} {progress.FileName} · {(int)pct}%{speedText}";
        TransferStripProgress.IsIndeterminate = false;
        TransferStripProgress.Value = pct;
        CancelBusyButton.Visibility = Visibility.Collapsed;
        TransferStrip.Visibility = Visibility.Visible;
        if (progress.Done) transferClearTimer.Start();
    }

    void ResetInboxWatcher()
    {
        inboxWatcher?.Dispose();
        inboxWatcher = null;
        try
        {
            inboxWatcher = new FileSystemWatcher(hub.Inbox) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            void ScheduleRefresh(object _, FileSystemEventArgs __) => Dispatcher.BeginInvoke(() =>
            {
                inboxDebounceTimer.Stop();
                inboxDebounceTimer.Start();
            });
            inboxWatcher.Created += ScheduleRefresh;
            inboxWatcher.Deleted += ScheduleRefresh;
            inboxWatcher.Renamed += (s, e) => ScheduleRefresh(s, e);
            inboxWatcher.EnableRaisingEvents = true;
        }
        catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        RelayHelpers.ApplyDarkTitleBar(this);
    }

    public void ShowAndFocus()
    {
        RefreshAll();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Topmost = true;
        Topmost = false;
        Activate();
        Focus();
    }

    public void PrepareForShutdown()
    {
        allowClose = true;
        busyCts?.Cancel();
        qrTimer.Stop();
        inboxDebounceTimer.Stop();
        transferClearTimer.Stop();
        dragLeaveTimer.Stop();
        inboxWatcher?.Dispose();
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        CancelHotkeyRecording();
        HideDropOverlay();
        qrTimer.Stop();
        addingDevice = false;
        hub.Cancel();
        Hide();
    }

    void Window_Deactivated(object? sender, EventArgs e)
    {
        HideDropOverlay();
        if (recordingHotkey) CancelHotkeyRecording();
    }

    async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (recordingHotkey)
        {
            HandleHotkeyCaptureKeyDown(e);
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (addingDevice)
            {
                addingDevice = false;
                hub.Cancel();
                RefreshAll();
                e.Handled = true;
            }
            else if (showingSettings)
            {
                showingSettings = false;
                UpdateActiveTab();
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(ReceivedSearchBox.Text))
            {
                ReceivedSearchBox.Text = "";
                e.Handled = true;
            }
            else
            {
                Close();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !showingSettings && !addingDevice && hub.Paired)
        {
            if (ReceivedSearchBar.Visibility == Visibility.Visible)
            {
                ReceivedSearchBox.Focus();
                ReceivedSearchBox.SelectAll();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control && !showingSettings && !addingDevice && hub.Paired)
        {
            NoteTextBox.Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control &&
            !showingSettings && !addingDevice && hub.Paired && NoteTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await SendTypedNoteAsync();
            return;
        }

        if (e.Key == Key.V && (Keyboard.Modifiers == ModifierKeys.Control || Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) &&
            !showingSettings && !addingDevice && hub.Paired && !ReceivedSearchBox.IsKeyboardFocusWithin && !NoteTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await SendSmartClipboardAsync();
        }
    }

    void RefreshAll()
    {
        var devices = hub.ListDevices();
        var paired = devices.Length > 0;
        if (!paired) addingDevice = false;

        StatusDot.Fill = (SolidColorBrush)FindResource(paired && receiverController.IsRunning ? "AccentSignalBrush" : "ControlBorderBrush");
        StatusText.Text = !receiverController.IsRunning
            ? "Paused"
            : !paired
                ? "Not paired"
                : devices.Length == 1 ? "Paired" : $"{devices.Length} devices";

        ForgetButton.IsEnabled = paired;
        DeviceStatusDetail.Text = paired
            ? $"{devices.Length} {(devices.Length == 1 ? "device" : "devices")} paired over pinned HTTPS on TCP {Hub.Port}. Forgetting revokes access and cleans queued items immediately."
            : "No iPhone paired yet. Open Transfer to scan the pairing QR code.";

        DevicesList.ItemsSource = devices.Select(d =>
        {
            var pending = hub.Pending(d.Id);
            var meta = $"Paired {d.PairedUtc.ToLocalTime():d} · Last seen {d.LastSeenUtc.ToLocalTime():g} · {pending} pending";
            return new DeviceRow(d.Id, d.Name, meta);
        }).ToArray();

        RefreshTargetDevices(devices);

        InboxPathText.Text = hub.Inbox;
        ResetInboxButton.IsEnabled = !string.Equals(hub.Inbox, AppSettings.DefaultInbox, StringComparison.OrdinalIgnoreCase);

        UpdateLocalIpSummary();
        UpdateReceiverStatus();
        UpdatePreferenceLabels();
        UpdateHotkeyStatus();
        UpdateIntegrationStatus();
        UpdateStorageStats();
        RefreshQueue();
        RefreshMessages();
        RefreshReceived();
        UpdateActiveTab();

        if (showingSettings)
            _ = UpdateFirewallStatusAsync();

        if ((!paired || addingDevice) && !showingSettings)
        {
            PairingTitleText.Text = addingDevice ? "Pair another device" : "Pair your iPhone";
            CancelAddDeviceButton.Visibility = addingDevice ? Visibility.Visible : Visibility.Collapsed;
            EnsureAddressesLoaded();
        }
        else
        {
            qrTimer.Stop();
            hub.Cancel();
        }
    }

    void RefreshTargetDevices(DeviceRecord[] devices)
    {
        if (devices.Length <= 1)
        {
            TargetDevicePanel.Visibility = Visibility.Collapsed;
            TargetDeviceCombo.ItemsSource = null;
            return;
        }

        var prevId = (TargetDeviceCombo.SelectedItem as TargetDeviceOption)?.DeviceId;
        var options = new List<TargetDeviceOption> { new(null, $"All devices ({devices.Length})") };
        options.AddRange(devices.Select(d => new TargetDeviceOption(d.Id, d.Name)));
        TargetDeviceCombo.ItemsSource = options;
        TargetDeviceCombo.SelectedItem = options.FirstOrDefault(o => o.DeviceId == prevId) ?? options[0];
        TargetDevicePanel.Visibility = Visibility.Visible;
    }

    Guid? SelectedTargetDeviceId() =>
        TargetDevicePanel.Visibility == Visibility.Visible
            ? (TargetDeviceCombo.SelectedItem as TargetDeviceOption)?.DeviceId
            : null;

    void UpdateActiveTab()
    {
        var activeBg = (SolidColorBrush)FindResource("HoverBg");
        var activeFg = (SolidColorBrush)FindResource("PrimaryTextBrush");
        var mutedFg = (SolidColorBrush)FindResource("SecondaryTextBrush");

        TransferTabButton.Background = showingSettings ? System.Windows.Media.Brushes.Transparent : activeBg;
        TransferTabButton.Foreground = showingSettings ? mutedFg : activeFg;
        SettingsTabButton.Background = showingSettings ? activeBg : System.Windows.Media.Brushes.Transparent;
        SettingsTabButton.Foreground = showingSettings ? activeFg : mutedFg;

        SettingsView.Visibility = showingSettings ? Visibility.Visible : Visibility.Collapsed;
        PairingView.Visibility = !showingSettings && (!hub.Paired || addingDevice) ? Visibility.Visible : Visibility.Collapsed;
        TransferView.Visibility = !showingSettings && hub.Paired && !addingDevice ? Visibility.Visible : Visibility.Collapsed;
    }

    void TransferTab_Click(object sender, RoutedEventArgs e)
    {
        CancelHotkeyRecording();
        showingSettings = false;
        RefreshAll();
    }

    void SettingsTab_Click(object sender, RoutedEventArgs e)
    {
        showingSettings = true;
        addingDevice = false;
        RefreshAll();
    }

    void PairAnotherDevice_Click(object sender, RoutedEventArgs e)
    {
        addingDevice = true;
        showingSettings = false;
        QrImage.Source = null;
        RefreshAll();
    }

    void CancelAddDevice_Click(object sender, RoutedEventArgs e)
    {
        addingDevice = false;
        hub.Cancel();
        RefreshAll();
    }

    void UpdateLocalIpSummary()
    {
        var adapters = RelayHelpers.GetLocalIpv4Adapters();
        primaryIp = adapters.FirstOrDefault()?.Ip;
        LocalIpText.Text = adapters.Length > 0
            ? $"{string.Join(", ", adapters.Take(3).Select(a => a.DisplayLabel))}  (port {Hub.Port})"
            : "No local IPv4 network detected";
        CopyIpButton.IsEnabled = primaryIp != null;
    }

    void UpdateReceiverStatus()
    {
        var running = receiverController.IsRunning;
        var count = hub.ListDevices().Length;
        ReceiverStatusText.Text = running
            ? $"Listening on TCP {Hub.Port} · Bonjour active."
            : "Paused. Incoming transfers, Bonjour, and pairing are stopped.";
        ToggleReceiverButton.Content = running ? "Pause" : "Resume";
        StatusDot.Fill = (SolidColorBrush)FindResource(count > 0 && running ? "AccentSignalBrush" : "ControlBorderBrush");
        StatusText.Text = !running ? "Paused" : count == 0 ? "Not paired" : count == 1 ? "Paired" : $"{count} devices";
    }

    void UpdateStorageStats()
    {
        var stats = hub.GetStorageStats();
        StorageStatsText.Text = $"Queue: {RelayHelpers.FormatSize(stats.QueueBytes)} ({stats.QueueCount} items) · Staging/temp: {RelayHelpers.FormatSize(stats.StagingBytes)} ({stats.StagingCount} files)";
    }

    void UpdatePreferenceLabels()
    {
        ShowImmediateStatusText.Text = settings.ShowReceivedImmediately
            ? "On. Explorer opens and highlights each received file as soon as it arrives."
            : "Off. Open Explorer highlighting each received file as soon as it arrives.";
        ToggleShowImmediateButton.Content = settings.ShowReceivedImmediately ? "Turn off" : "Turn on";

        AutoCopyStatusText.Text = settings.AutoCopyReceivedText
            ? "On. Received messages and .txt files under 1 MB are copied to your clipboard automatically."
            : "Off. Automatically copy received messages and .txt files to your Windows clipboard.";
        ToggleAutoCopyButton.Content = settings.AutoCopyReceivedText ? "Turn off" : "Turn on";

        NotificationsStatusText.Text = settings.NotificationsEnabled
            ? "On. Show a tray notification when a file arrives from iPhone."
            : "Off. Tray notifications for incoming files are muted.";
        ToggleNotificationsButton.Content = settings.NotificationsEnabled ? "Turn off" : "Turn on";
    }

    async Task UpdateFirewallStatusAsync()
    {
        if (firewallCheckInFlight) return;
        firewallCheckInFlight = true;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                FirewallStatusText.Text = "Could not identify executable path.";
                return;
            }
            var access = await LanFirewall.CheckAsync(exe);
            FirewallStatusText.Text = access switch
            {
                LanFirewall.Access.Allowed => $"Allowed on Private networks (TCP {Hub.Port}).",
                LanFirewall.Access.ApprovalRequired => $"Approval needed for inbound TCP {Hub.Port} on Private networks.",
                LanFirewall.Access.NoPrivateNetwork => "Current network is not set to Private. Switch to Private to allow LAN transfers.",
                LanFirewall.Access.Blocked => "Blocked by Windows Firewall policy. Review inbound rules as administrator.",
                LanFirewall.Access.Unknown => $"Could not query Windows Firewall. Verify inbound TCP {Hub.Port} if connections time out.",
                _ => "Check Windows Firewall settings."
            };
            FirewallButton.Content = access == LanFirewall.Access.Allowed ? "Check firewall" : "Allow firewall";
        }
        catch
        {
            FirewallStatusText.Text = $"Allow inbound TCP {Hub.Port} on your Private network.";
            FirewallButton.Content = "Allow firewall";
        }
        finally
        {
            firewallCheckInFlight = false;
        }
    }

    async void AllowFirewall_Click(object sender, RoutedEventArgs e)
    {
        await LanFirewall.OfferAccess(automatic: false);
        await UpdateFirewallStatusAsync();
    }

    void EnsureAddressesLoaded()
    {
        var adapters = RelayHelpers.GetLocalIpv4Adapters();
        var currentIp = (AddressCombo.SelectedItem as NetworkAdapterOption)?.Ip;
        AddressCombo.ItemsSource = adapters;
        if (adapters.Length == 0)
        {
            NoNetworkState.Visibility = Visibility.Visible;
            QrContainer.Visibility = Visibility.Collapsed;
            qrTimer.Stop();
            return;
        }

        NoNetworkState.Visibility = Visibility.Collapsed;
        QrContainer.Visibility = Visibility.Visible;
        var match = currentIp != null ? adapters.FirstOrDefault(a => a.Ip == currentIp) : null;
        if (match != null)
        {
            AddressCombo.SelectedItem = match;
            if (QrImage.Source == null) GenerateQr(match.Ip);
        }
        else
        {
            AddressCombo.SelectedIndex = 0;
        }
    }

    void AddressCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddressCombo.SelectedItem is NetworkAdapterOption opt && (!hub.Paired || addingDevice))
            GenerateQr(opt.Ip);
    }

    void RefreshAddresses_Click(object sender, RoutedEventArgs e)
    {
        UpdateLocalIpSummary();
        EnsureAddressesLoaded();
        if (AddressCombo.SelectedItem is NetworkAdapterOption opt) GenerateQr(opt.Ip);
    }

    void RegenerateQr_Click(object sender, RoutedEventArgs e)
    {
        if (AddressCombo.SelectedItem is NetworkAdapterOption opt) GenerateQr(opt.Ip);
    }

    void CopyPairingCode_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(currentInviteJson)) return;
        if (RelayHelpers.TrySetClipboardText(currentInviteJson, out var err))
            ShowBanner("Copied pairing code. Paste it in Relay on iPhone (Enter code manually).", isError: false);
        else
            ShowBanner(err ?? "Could not copy pairing code.", isError: true);
    }

    void GenerateQr(string ip)
    {
        try
        {
            var json = hub.Invite(ip);
            currentInviteJson = json;
            using var data = QRCodeGenerator.GenerateQrCode(json, QRCodeGenerator.ECCLevel.M);
            using var code = new PngByteQRCode(data);
            var bytes = code.GetGraphic(8);
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
            }
            QrImage.Source = bmp;
            qrExpiresAt = DateTime.UtcNow.AddMinutes(3);
            UpdateQrCountdown();
            qrTimer.Start();
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, isError: true);
        }
    }

    void UpdateQrCountdown()
    {
        if (hub.Paired && !addingDevice) { qrTimer.Stop(); return; }
        var remaining = qrExpiresAt - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            QrExpiryText.Text = "Code expired";
            currentInviteJson = null;
            qrTimer.Stop();
            return;
        }
        QrExpiryText.Text = $"Valid for {(int)remaining.TotalMinutes}:{remaining.Seconds:D2}";
    }

    void RefreshQueue()
    {
        var items = hub.ListPendingEntries();
        var multiDevice = hub.ListDevices().Length > 1;
        QueueHeading.Text = items.Length > 0 ? $"Waiting for iPhone ({items.Length})" : "Waiting for iPhone";
        ClearQueueButton.Visibility = items.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        QueueEmptyText.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueList.ItemsSource = items.Select(i =>
        {
            var deviceSuffix = multiDevice ? $" · For {i.DeviceName}" : "";
            return new QueueRow(i.Id, i.Name, $"{RelayHelpers.FormatSize(i.Size)} · {FormatKind(i.Kind, i.Name)}{deviceSuffix}");
        }).ToArray();
    }

    void RefreshMessages()
    {
        var messages = hub.ListMessages();
        MessagesSection.Visibility = messages.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MessagesHeading.Text = $"Messages from iPhone ({messages.Length})";
        MessagesList.ItemsSource = messages.Select(m =>
        {
            var firstLine = m.Text.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? m.Text;
            var preview = firstLine.Length > 100 ? firstLine[..100] + "…" : firstLine;
            var link = RelayHelpers.ExtractSingleHttpUrl(m.Text);
            var hasSaved = !string.IsNullOrEmpty(m.SavedPath) && File.Exists(m.SavedPath);
            var fromPrefix = !string.IsNullOrWhiteSpace(m.FromDevice) ? $"{m.FromDevice} · " : "";
            var meta = hasSaved
                ? $"{fromPrefix}{m.ReceivedUtc.ToLocalTime():g} · Saved as {Path.GetFileName(m.SavedPath)}"
                : $"{fromPrefix}{m.ReceivedUtc.ToLocalTime():g}";
            return new MessageRow(
                m.Id,
                preview,
                meta,
                link,
                link != null ? Visibility.Visible : Visibility.Collapsed,
                m.SavedPath,
                hasSaved ? Visibility.Collapsed : Visibility.Visible,
                hasSaved ? Visibility.Visible : Visibility.Collapsed);
        }).ToArray();
    }

    void ViewMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid id })
        {
            var msg = hub.ListMessages().FirstOrDefault(m => m.Id == id);
            if (msg != null) MessageDialog.ShowMessage(hub, msg);
        }
    }

    void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid id })
        {
            var msg = hub.ListMessages().FirstOrDefault(m => m.Id == id);
            if (msg != null)
            {
                if (RelayHelpers.TrySetClipboardText(msg.Text, out var err))
                    ShowBanner("Copied message to clipboard.", isError: false);
                else
                    ShowBanner(err ?? "Could not copy message.", isError: true);
            }
        }
    }

    void SaveMessageTxt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid id })
        {
            try
            {
                var path = hub.SaveMessageAsText(id);
                ShowBanner($"Saved as {Path.GetFileName(path)}.", isError: false);
                RefreshMessages();
                RefreshReceived();
            }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void DeleteMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid id })
        {
            hub.DeleteMessage(id);
            RefreshMessages();
        }
    }

    BitmapSource? LoadThumbnailCached(string fullPath)
    {
        if (thumbnailCache.TryGetValue(fullPath, out var cached))
            return cached;
        if (thumbnailCache.Count > 48)
            thumbnailCache.Clear();

        try
        {
            var bmp = new BitmapImage();
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 92;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            thumbnailCache[fullPath] = bmp;
            return bmp;
        }
        catch
        {
            thumbnailCache[fullPath] = null;
            return null;
        }
    }

    void RefreshReceived()
    {
        try
        {
            var records = hub.ListReceived().Take(50).ToArray();
            var rows = new List<ReceivedRow>(records.Length);
            bool hasText = false;

            foreach (var r in records)
            {
                var fi = new FileInfo(r.FullPath);
                if (!fi.Exists) continue;
                var isText = fi.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && fi.Length <= 1024 * 1024;
                if (isText) hasText = true;
                var isImage = RelayHelpers.IsImageExtension(fi.FullName) && fi.Length <= 25 * 1024 * 1024;
                var thumb = isImage ? LoadThumbnailCached(fi.FullName) : null;
                var link = r.LinkUrl;
                var fromSuffix = !string.IsNullOrWhiteSpace(r.FromDevice) ? $" · {r.FromDevice}" : "";
                var hostSuffix = link != null && Uri.TryCreate(link, UriKind.Absolute, out var u) ? $" · {u.Host}" : "";
                var meta = $"{RelayHelpers.FormatSize(fi.Length)} · {fi.LastWriteTime:g}{hostSuffix}{fromSuffix}";
                rows.Add(new ReceivedRow(
                    fi.FullName,
                    fi.Name,
                    meta,
                    isText ? Visibility.Visible : Visibility.Collapsed,
                    isImage ? Visibility.Visible : Visibility.Collapsed,
                    link,
                    link != null ? Visibility.Visible : Visibility.Collapsed,
                    thumb,
                    thumb != null ? Visibility.Visible : Visibility.Collapsed
                ));
            }

            ReceivedHeading.Text = rows.Count > 0 ? $"Received from iPhone ({rows.Count})" : "Received from iPhone";
            ReceivedSearchBar.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            CopyLatestTextButton.IsEnabled = hasText;
            allReceived = rows.ToArray();
        }
        catch
        {
            allReceived = [];
            ReceivedSearchBar.Visibility = Visibility.Collapsed;
            CopyLatestTextButton.IsEnabled = false;
        }
        ApplyReceivedFilter();
    }

    void ApplyReceivedFilter()
    {
        var query = ReceivedSearchBox.Text.Trim();
        ReceivedSearchPlaceholder.Visibility = string.IsNullOrEmpty(ReceivedSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

        var filtered = string.IsNullOrEmpty(query)
            ? allReceived
            : allReceived.Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        ReceivedList.ItemsSource = filtered;
        if (allReceived.Length == 0)
        {
            ReceivedEmptyText.Text = "No files received yet. Share photos, links, or files from Relay on your iPhone.";
            ReceivedEmptyText.Visibility = Visibility.Visible;
        }
        else if (filtered.Length == 0)
        {
            ReceivedEmptyText.Text = $"No received files match \"{query}\".";
            ReceivedEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            ReceivedEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    void ReceivedSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyReceivedFilter();
    void ClearSearch_Click(object sender, RoutedEventArgs e) => ReceivedSearchBox.Text = "";

    async Task EnqueuePathsAsync(string[] paths)
    {
        if (busy || paths.Length == 0) return;
        if (!hub.Paired)
        {
            ShowBanner("Pair your iPhone before sending files.", isError: true);
            return;
        }

        var targetId = SelectedTargetDeviceId();
        busyCts = new CancellationTokenSource();
        var ct = busyCts.Token;
        SetBusy(true, paths.Length == 1 ? $"Staging {Path.GetFileName(paths[0])}…" : $"Staging {paths.Length} items…");
        try
        {
            await Task.Run(() =>
            {
                for (int i = 0; i < paths.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (paths.Length > 1)
                    {
                        var label = $"Staging {i + 1} of {paths.Length}: {Path.GetFileName(paths[i])}…";
                        Dispatcher.BeginInvoke(() => TransferStripText.Text = label);
                    }
                    hub.Enqueue(paths[i], "file", targetId, ct);
                }
            }, ct);
            ShowBanner(paths.Length == 1
                ? $"Queued {Path.GetFileName(paths[0])} for iPhone."
                : $"Queued {paths.Length} items for iPhone.", isError: false);
        }
        catch (OperationCanceledException)
        {
            ShowBanner("Cancelled staging.", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, isError: true);
        }
        finally
        {
            busyCts?.Dispose();
            busyCts = null;
            SetBusy(false);
            RefreshQueue();
            UpdateStorageStats();
        }
    }

    void CancelBusy_Click(object sender, RoutedEventArgs e) => busyCts?.Cancel();

    async Task SendSmartClipboardAsync()
    {
        if (busy) return;
        if (!hub.Paired)
        {
            ShowBanner("Pair your iPhone before sending from clipboard.", isError: true);
            return;
        }

        var targetId = SelectedTargetDeviceId();

        if (System.Windows.Clipboard.ContainsFileDropList())
        {
            var files = System.Windows.Clipboard.GetFileDropList();
            var paths = new string[files.Count];
            files.CopyTo(paths, 0);
            await EnqueuePathsAsync(paths);
            return;
        }

        if (System.Windows.Clipboard.ContainsImage())
        {
            var image = System.Windows.Clipboard.GetImage();
            if (image != null)
            {
                var name = $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png";
                var tempDir = Directory.CreateTempSubdirectory("RelayShot");
                var path = Path.Combine(tempDir.FullName, name);
                try
                {
                    using (var fs = File.Create(path))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        encoder.Save(fs);
                    }
                    SetBusy(true, $"Staging {name}…");
                    await Task.Run(() => hub.Enqueue(path, "file", targetId));
                    ShowBanner($"Queued screenshot ({name}) for iPhone.", isError: false);
                }
                catch (Exception ex)
                {
                    ShowBanner(ex.Message, isError: true);
                }
                finally
                {
                    SetBusy(false);
                    try { tempDir.Delete(true); } catch { }
                    RefreshQueue();
                }
                return;
            }
        }

        if (System.Windows.Clipboard.ContainsText())
        {
            var text = System.Windows.Clipboard.GetText();
            SetBusy(true, "Staging clipboard text…");
            try
            {
                await Task.Run(() =>
                {
                    var tempText = Directory.CreateTempSubdirectory("RelayText");
                    var path = Path.Combine(tempText.FullName, "Clipboard.txt");
                    try
                    {
                        File.WriteAllText(path, text);
                        hub.Enqueue(path, "text", targetId);
                    }
                    finally { tempText.Delete(true); }
                });
                ShowBanner("Queued clipboard text for iPhone.", isError: false);
            }
            catch (Exception ex)
            {
                ShowBanner(ex.Message, isError: true);
            }
            finally
            {
                SetBusy(false);
                RefreshQueue();
            }
            return;
        }

        ShowBanner("Copy files, a screenshot, or text first.", isError: true);
    }

    void NoteTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrWhiteSpace(NoteTextBox.Text);
        NotePlaceholder.Visibility = string.IsNullOrEmpty(NoteTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        SendNoteButton.IsEnabled = !busy && hasText;
    }

    async void SendNote_Click(object sender, RoutedEventArgs e) => await SendTypedNoteAsync();

    async Task SendTypedNoteAsync()
    {
        if (busy) return;
        if (!hub.Paired)
        {
            ShowBanner("Pair your iPhone before sending a note.", isError: true);
            return;
        }
        var text = NoteTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        var isUrl = RelayHelpers.ExtractSingleHttpUrl(text) != null;
        var fileName = $"{(isUrl ? "Link" : "Note")}-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
        var targetId = SelectedTargetDeviceId();

        SetBusy(true, $"Staging {fileName}…");
        try
        {
            await Task.Run(() =>
            {
                var tempDir = Directory.CreateTempSubdirectory("RelayNote");
                var path = Path.Combine(tempDir.FullName, fileName);
                try
                {
                    File.WriteAllText(path, isUrl ? text.Trim() : text);
                    hub.Enqueue(path, "text", targetId);
                }
                finally { tempDir.Delete(true); }
            });
            NoteTextBox.Text = "";
            ShowBanner($"Queued {fileName} for iPhone.", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, isError: true);
        }
        finally
        {
            SetBusy(false);
            RefreshQueue();
        }
    }

    void SetBusy(bool value, string? label = null)
    {
        busy = value;
        BusyBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        if (value && !string.IsNullOrEmpty(label))
        {
            transferClearTimer.Stop();
            TransferStripText.Text = label;
            TransferStripProgress.IsIndeterminate = true;
            CancelBusyButton.Visibility = busyCts != null ? Visibility.Visible : Visibility.Collapsed;
            TransferStrip.Visibility = Visibility.Visible;
        }
        else if (!value)
        {
            CancelBusyButton.Visibility = Visibility.Collapsed;
            TransferStrip.Visibility = Visibility.Collapsed;
        }
        SendFilesButton.IsEnabled = !value;
        SendFolderButton.IsEnabled = !value;
        SendClipboardButton.IsEnabled = !value;
        SendNoteButton.IsEnabled = !value && !string.IsNullOrWhiteSpace(NoteTextBox.Text);
    }

    void ShowBanner(string message, bool isError)
    {
        BannerText.Text = message;
        BannerText.Foreground = (SolidColorBrush)FindResource(isError ? "DestructiveTextBrush" : "PrimaryTextBrush");
        BannerBorder.Visibility = Visibility.Visible;
    }

    void DismissBanner_Click(object sender, RoutedEventArgs e) => BannerBorder.Visibility = Visibility.Collapsed;

    async void SendFiles_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.OpenFileDialog { Multiselect = true, Title = "Send files to iPhone" };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            await EnqueuePathsAsync(dialog.FileNames);
    }

    async void SendFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "Choose a folder to zip and send to iPhone" };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            await EnqueuePathsAsync([dialog.SelectedPath]);
    }

    async void SendClipboard_Click(object sender, RoutedEventArgs e) => await SendSmartClipboardAsync();

    void RemoveQueued_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid id })
        {
            hub.RemovePending(id);
            RefreshQueue();
            UpdateStorageStats();
        }
    }

    void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        var removed = hub.ClearPending();
        if (removed > 0) ShowBanner($"Cleared {removed} queued items.", isError: false);
        RefreshQueue();
        UpdateStorageStats();
    }

    void CopyLatestText_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = hub.ListReceived()
                .Select(r => new FileInfo(r.FullPath))
                .FirstOrDefault(f => f.Exists && f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && f.Length <= 1024 * 1024);
            if (file == null)
            {
                ShowBanner("No recent received text file under 1 MB.", isError: true);
                return;
            }
            if (RelayHelpers.TrySetClipboardText(File.ReadAllText(file.FullName), out var err))
                ShowBanner($"Copied {file.Name} to clipboard.", isError: false);
            else
                ShowBanner(err ?? "Could not copy text.", isError: true);
        }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    void OpenReceivedLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string url })
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void CopyReceivedFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string path })
        {
            try
            {
                if (RelayHelpers.TrySetClipboardText(File.ReadAllText(path), out var err))
                    ShowBanner($"Copied {Path.GetFileName(path)} to clipboard.", isError: false);
                else
                    ShowBanner(err ?? "Could not copy text.", isError: true);
            }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void CopyReceivedImage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string path })
        {
            if (RelayHelpers.TrySetClipboardImage(path, out var err))
                ShowBanner($"Copied image {Path.GetFileName(path)} to clipboard.", isError: false);
            else
                ShowBanner(err ?? "Could not copy image.", isError: true);
        }
    }

    void OpenReceivedFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string path })
        {
            if (RelayHelpers.IsExecutableExtension(path))
            {
                var ok = StudioDialog.Confirm(
                    "Open executable file?",
                    "This received file can run code on your PC. Only open executables or scripts you explicitly sent and trust.",
                    confirmLabel: "Open anyway",
                    cancelLabel: "Cancel",
                    detail: Path.GetFileName(path),
                    destructive: true);
                if (!ok) return;
            }
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void RevealReceivedFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string path })
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void DeleteReceivedFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string path })
        {
            try
            {
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                thumbnailCache.Remove(path);
                hub.UntrackReceived(path);
                ShowBanner($"Moved {Path.GetFileName(path)} to Recycle Bin.", isError: false);
                RefreshReceived();
            }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void OpenInbox_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(hub.Inbox) { UseShellExecute = true }); }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    void ChangeInbox_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose where received iPhone files are saved",
            InitialDirectory = hub.Inbox
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        try
        {
            hub.SetInbox(dialog.SelectedPath);
            settings.InboxFolder = hub.Inbox;
            settings.Save(hub.Root);
            ResetInboxWatcher();
            RefreshAll();
            ShowBanner($"Output folder changed to {hub.Inbox}.", isError: false);
        }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    void ResetInbox_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            hub.SetInbox(AppSettings.DefaultInbox);
            settings.InboxFolder = null;
            settings.Save(hub.Root);
            ResetInboxWatcher();
            RefreshAll();
            ShowBanner($"Output folder reset to {hub.Inbox}.", isError: false);
        }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    void ToggleShowImmediate_Click(object sender, RoutedEventArgs e)
    {
        settings.ShowReceivedImmediately = !settings.ShowReceivedImmediately;
        settings.Save(hub.Root);
        UpdatePreferenceLabels();
    }

    void ToggleAutoCopy_Click(object sender, RoutedEventArgs e)
    {
        settings.AutoCopyReceivedText = !settings.AutoCopyReceivedText;
        settings.Save(hub.Root);
        UpdatePreferenceLabels();
    }

    void ToggleNotifications_Click(object sender, RoutedEventArgs e)
    {
        settings.NotificationsEnabled = !settings.NotificationsEnabled;
        settings.Save(hub.Root);
        UpdatePreferenceLabels();
    }

    async void ToggleReceiver_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (receiverController.IsRunning)
            {
                await receiverController.StopAsync();
                ShowBanner("Receiver paused.", isError: false);
            }
            else
            {
                receiverController.Start();
                ShowBanner($"Receiver listening on TCP {Hub.Port}.", isError: false);
            }
        }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    async void RestartReceiver_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await receiverController.RestartAsync();
            ShowBanner($"Receiver restarted on TCP {Hub.Port}.", isError: false);
        }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    void CopyIp_Click(object sender, RoutedEventArgs e)
    {
        if (primaryIp == null) return;
        if (RelayHelpers.TrySetClipboardText(primaryIp, out var err))
            ShowBanner($"Copied {primaryIp} to clipboard.", isError: false);
        else
            ShowBanner(err ?? "Could not copy IP.", isError: true);
    }

    void CleanupStorage_Click(object sender, RoutedEventArgs e)
    {
        var pruned = hub.PruneStaleFiles();
        UpdateStorageStats();
        ShowBanner(pruned > 0 ? $"Cleaned up {pruned} temporary files." : "No stale temporary files to clean up.", isError: false);
    }

    static bool IsIntegrationEnabled()
    {
        using var startup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
        return startup?.GetValue("Relay") != null;
    }

    void UpdateIntegrationStatus()
    {
        var enabled = IsIntegrationEnabled();
        IntegrationStatusText.Text = enabled
            ? "On. Relay starts at sign-in and appears in Explorer right-click menus (Show more options on Windows 11)."
            : "Off. Start Relay at sign-in and add Send to iPhone via Relay to right-click menus.";
        ToggleIntegrationButton.Content = enabled ? "Disable" : "Enable";
    }

    void ToggleIntegration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (IsIntegrationEnabled())
            {
                WindowsIntegration.Disable();
                ShowBanner("Disabled sign-in startup and Explorer menu.", isError: false);
            }
            else
            {
                WindowsIntegration.Enable();
                ShowBanner("Enabled startup and Explorer menu. On Windows 11, check Show more options.", isError: false);
            }
            UpdateIntegrationStatus();
        }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
    }

    void ForgetSingleDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: Guid deviceId }) return;
        var device = hub.ListDevices().FirstOrDefault(d => d.Id == deviceId);
        if (device == null) return;

        var confirmed = StudioDialog.Confirm(
            $"Forget {device.Name}?",
            $"Revoke {device.Name}? Pending files for this device will be removed and it will need to scan a new QR code to pair again.",
            confirmLabel: "Forget device",
            cancelLabel: "Cancel",
            destructive: true);
        if (confirmed)
        {
            hub.ForgetDevice(deviceId);
            if (!hub.Paired) showingSettings = false;
            ShowBanner($"Forgot {device.Name}.", isError: false);
            RefreshAll();
        }
    }

    void ForgetIphone_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = StudioDialog.Confirm(
            "Forget all paired devices",
            "Revoke all paired devices? Pending files will be removed and devices will need to scan a new QR code to pair again.",
            confirmLabel: "Forget all",
            cancelLabel: "Cancel",
            destructive: true);
        if (confirmed)
        {
            hub.Forget();
            addingDevice = false;
            showingSettings = false;
            ShowBanner("All devices forgotten. Scan a new QR code to pair again.", isError: false);
            RefreshAll();
        }
    }

    void UpdateHotkeyStatus()
    {
        var shortcut = GlobalHotkeyManager.Format(settings.GlobalHotkeyModifiers, settings.GlobalHotkeyVirtualKey);
        if (recordingHotkey)
        {
            HotkeyValueText.Text = recordingIncludeWin ? "Win + …" : "Press keys…";
            HotkeyStatusText.Text = recordingIncludeWin
                ? "Listening with Win modifier enabled — press any key (or Shift/Ctrl/Alt + key). Press Esc to cancel."
                : "Press a shortcut using Ctrl, Alt, or Win + a key (or click + Win if Windows blocks it). Press Esc to cancel.";
            RecordHotkeyButton.Content = "Cancel";
            ToggleWinModifierButton.Visibility = Visibility.Visible;
            ToggleWinModifierButton.Style = (Style)FindResource(recordingIncludeWin ? "AccentRowButton" : "QuietRowButton");
            ToggleWinModifierButton.Content = recordingIncludeWin ? "Win: On" : "+ Win";
            ToggleHotkeyButton.IsEnabled = false;
            ResetHotkeyButton.IsEnabled = false;
            return;
        }

        HotkeyValueText.Text = settings.GlobalHotkeyEnabled ? shortcut : "Disabled";
        if (!settings.GlobalHotkeyEnabled)
        {
            HotkeyStatusText.Text = "Off. Enable to open Relay from anywhere in Windows with a keyboard shortcut.";
        }
        else if (hotkeyManager.IsRegistered)
        {
            HotkeyStatusText.Text = $"Active globally. Press {shortcut} anywhere in Windows to open Relay.";
        }
        else
        {
            HotkeyStatusText.Text = hotkeyManager.LastError
                ?? $"{shortcut} could not be registered. Rebind it to another shortcut.";
        }

        RecordHotkeyButton.Content = "Change shortcut";
        ToggleWinModifierButton.Visibility = Visibility.Collapsed;
        ToggleHotkeyButton.IsEnabled = true;
        ToggleHotkeyButton.Content = settings.GlobalHotkeyEnabled ? "Turn off" : "Turn on";
        ResetHotkeyButton.IsEnabled = !settings.GlobalHotkeyEnabled
            || settings.GlobalHotkeyModifiers != GlobalHotkeyManager.DefaultModifiers
            || settings.GlobalHotkeyVirtualKey != GlobalHotkeyManager.DefaultVirtualKey;
    }

    void RecordHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (recordingHotkey)
        {
            CancelHotkeyRecording();
            return;
        }
        recordingHotkey = true;
        recordingIncludeWin = false;
        hotkeyManager.Unregister();
        UpdateHotkeyStatus();
    }

    void ToggleWinModifier_Click(object sender, RoutedEventArgs e)
    {
        if (!recordingHotkey) return;
        recordingIncludeWin = !recordingIncludeWin;
        UpdateHotkeyStatus();
    }

    void CancelHotkeyRecording()
    {
        if (!recordingHotkey) return;
        recordingHotkey = false;
        recordingIncludeWin = false;
        hotkeyManager.Apply(settings);
        UpdateHotkeyStatus();
    }

    void HandleHotkeyCaptureKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CancelHotkeyRecording();
            return;
        }
        if (GlobalHotkeyManager.IsModifierKey(key))
            return;

        uint mods = 0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= GlobalHotkeyManager.ModControl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= GlobalHotkeyManager.ModAlt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= GlobalHotkeyManager.ModShift;
        if (recordingIncludeWin || GlobalHotkeyManager.IsWinKeyDown()) mods |= GlobalHotkeyManager.ModWin;

        var isFunctionKey = key is >= Key.F1 and <= Key.F24;
        if (mods == 0 && !isFunctionKey)
        {
            ShowBanner("Include at least one modifier (Win, Ctrl, or Alt) or use a function key (F1–F24).", isError: true);
            return;
        }
        if (mods == GlobalHotkeyManager.ModShift && !isFunctionKey)
        {
            ShowBanner("Shift alone cannot be a global shortcut. Add Win, Ctrl, or Alt.", isError: true);
            return;
        }

        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
        {
            ShowBanner("Unsupported key for a global shortcut.", isError: true);
            return;
        }

        var prevEnabled = settings.GlobalHotkeyEnabled;
        var prevMods = settings.GlobalHotkeyModifiers;
        var prevVk = settings.GlobalHotkeyVirtualKey;

        settings.GlobalHotkeyEnabled = true;
        settings.GlobalHotkeyModifiers = mods;
        settings.GlobalHotkeyVirtualKey = vk;

        recordingHotkey = false;
        recordingIncludeWin = false;

        if (hotkeyManager.Apply(settings))
        {
            settings.Save(hub.Root);
            ShowBanner($"Global shortcut set to {GlobalHotkeyManager.Format(mods, vk)}.", isError: false);
        }
        else
        {
            var conflictMsg = hotkeyManager.LastError ?? "Could not register that shortcut.";
            settings.GlobalHotkeyEnabled = prevEnabled;
            settings.GlobalHotkeyModifiers = prevMods;
            settings.GlobalHotkeyVirtualKey = prevVk;
            hotkeyManager.Apply(settings);
            ShowBanner(conflictMsg + " Previous shortcut kept.", isError: true);
        }
        UpdateHotkeyStatus();
    }

    void ToggleHotkey_Click(object sender, RoutedEventArgs e)
    {
        settings.GlobalHotkeyEnabled = !settings.GlobalHotkeyEnabled;
        var ok = hotkeyManager.Apply(settings);
        settings.Save(hub.Root);
        UpdateHotkeyStatus();
        if (!ok && settings.GlobalHotkeyEnabled)
            ShowBanner(hotkeyManager.LastError ?? "Could not register shortcut.", isError: true);
    }

    void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        settings.GlobalHotkeyEnabled = true;
        settings.GlobalHotkeyModifiers = GlobalHotkeyManager.DefaultModifiers;
        settings.GlobalHotkeyVirtualKey = GlobalHotkeyManager.DefaultVirtualKey;
        var ok = hotkeyManager.Apply(settings);
        settings.Save(hub.Root);
        UpdateHotkeyStatus();
        if (ok)
            ShowBanner($"Global shortcut reset to {GlobalHotkeyManager.Format(settings.GlobalHotkeyModifiers, settings.GlobalHotkeyVirtualKey)}.", isError: false);
        else
            ShowBanner(hotkeyManager.LastError ?? "Default shortcut is reserved by another app. Choose another shortcut.", isError: true);
    }

    void QuitRelay_Click(object sender, RoutedEventArgs e) => quitApp();

    void ShowDropOverlay()
    {
        dragLeaveTimer.Stop();
        if (dropOverlayVisible) return;
        dropOverlayVisible = true;
        DropOverlay.Visibility = Visibility.Visible;
    }

    void HideDropOverlay()
    {
        dragLeaveTimer.Stop();
        if (!dropOverlayVisible) return;
        dropOverlayVisible = false;
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    void Window_PreviewDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            return;

        if (hub.Paired && !showingSettings && !addingDevice)
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            ShowDropOverlay();
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
            HideDropOverlay();
        }
        e.Handled = true;
    }

    void Window_PreviewDragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (!dropOverlayVisible) return;
        dragLeaveTimer.Stop();
        dragLeaveTimer.Start();
    }

    async void Window_PreviewDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            return;

        HideDropOverlay();
        e.Handled = true;
        if (hub.Paired && !showingSettings && !addingDevice &&
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths)
        {
            await EnqueuePathsAsync(paths);
        }
    }

    static string FormatKind(string kind, string name)
    {
        if (kind == "text") return "Text";
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return "ZIP";
        return "File";
    }
}
