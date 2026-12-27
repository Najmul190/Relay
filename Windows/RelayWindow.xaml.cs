using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using QRCoder;

sealed record QueueRow(Guid Id, string Name, string Meta);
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
    Visibility CopyVisibility,
    string? LinkUrl,
    Visibility LinkVisibility);

public partial class RelayWindow : Window
{
    readonly Hub hub;
    readonly AppSettings settings;
    readonly ReceiverController receiverController;
    readonly Action quitApp;
    readonly DispatcherTimer qrTimer;
    FileSystemWatcher? inboxWatcher;
    ReceivedRow[] allReceived = [];
    DateTime qrExpiresAt;
    bool showingSettings;
    bool allowClose;
    bool busy;
    string? primaryIp;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal RelayWindow(Hub hub, AppSettings settings, ReceiverController receiverController, Action quitApp)
    {
        this.hub = hub;
        this.settings = settings;
        this.receiverController = receiverController;
        this.quitApp = quitApp;
        InitializeComponent();

        hub.StateChanged += () => Dispatcher.BeginInvoke(RefreshAll);
        receiverController.StateChanged += () => Dispatcher.BeginInvoke(UpdateReceiverStatus);
        hub.Received += name => Dispatcher.BeginInvoke(() =>
        {
            RefreshReceived();
            var fullPath = Path.Combine(hub.Inbox, name);
            if (settings.AutoCopyReceivedText && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            {
                try
                {
                    if (new FileInfo(fullPath).Length <= 1024 * 1024)
                    {
                        System.Windows.Clipboard.SetText(File.ReadAllText(fullPath));
                        ShowBanner($"Received and copied {name}.", isError: false);
                        return;
                    }
                }
                catch { }
            }
            ShowBanner($"Received {name}.", isError: false);
        });

        qrTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        qrTimer.Tick += (_, _) => UpdateQrCountdown();

        ResetInboxWatcher();
        RefreshAll();
    }

    void ResetInboxWatcher()
    {
        inboxWatcher?.Dispose();
        inboxWatcher = null;
        try
        {
            inboxWatcher = new FileSystemWatcher(hub.Inbox) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            inboxWatcher.Created += (_, _) => Dispatcher.BeginInvoke(RefreshReceived);
            inboxWatcher.Deleted += (_, _) => Dispatcher.BeginInvoke(RefreshReceived);
            inboxWatcher.Renamed += (_, _) => Dispatcher.BeginInvoke(RefreshReceived);
            inboxWatcher.EnableRaisingEvents = true;
        }
        catch { }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        int captionColor = 0x00100F0E; // #0E0F10 in BGR
        DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
    }

    public void ShowAndFocus()
    {
        RefreshAll();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void PrepareForShutdown()
    {
        allowClose = true;
        qrTimer.Stop();
        inboxWatcher?.Dispose();
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        qrTimer.Stop();
        if (!hub.Paired) hub.Cancel();
        Hide();
    }

    async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (showingSettings)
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

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control &&
            !showingSettings && hub.Paired && NoteTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await SendTypedNoteAsync();
            return;
        }

        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control &&
            !showingSettings && hub.Paired && !ReceivedSearchBox.IsKeyboardFocusWithin && !NoteTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await SendSmartClipboardAsync();
        }
    }

    void RefreshAll()
    {
        var paired = hub.Paired;
        StatusDot.Fill = (SolidColorBrush)FindResource(paired && receiverController.IsRunning ? "AccentSignalBrush" : "ControlBorderBrush");
        StatusText.Text = !receiverController.IsRunning ? "Paused" : paired ? "Paired" : "Not paired";
        ForgetButton.IsEnabled = paired;
        DeviceStatusDetail.Text = paired
            ? "An iPhone is paired with this PC over HTTPS on TCP 48731. Forgetting it revokes access immediately."
            : "No iPhone paired yet. Open Transfer to scan the pairing QR code.";

        InboxPathText.Text = hub.Inbox;
        ResetInboxButton.IsEnabled = !string.Equals(hub.Inbox, AppSettings.DefaultInbox, StringComparison.OrdinalIgnoreCase);

        UpdateLocalIpSummary();
        UpdateReceiverStatus();
        UpdateFirewallStatus();
        UpdatePreferenceLabels();
        UpdateIntegrationStatus();
        RefreshQueue();
        RefreshMessages();
        RefreshReceived();
        UpdateActiveTab();

        if (!paired && !showingSettings)
        {
            EnsureAddressesLoaded();
        }
        else
        {
            qrTimer.Stop();
            if (paired) hub.Cancel();
        }
    }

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
        PairingView.Visibility = !showingSettings && !hub.Paired ? Visibility.Visible : Visibility.Collapsed;
        TransferView.Visibility = !showingSettings && hub.Paired ? Visibility.Visible : Visibility.Collapsed;
    }

    void TransferTab_Click(object sender, RoutedEventArgs e)
    {
        showingSettings = false;
        RefreshAll();
    }

    void SettingsTab_Click(object sender, RoutedEventArgs e)
    {
        showingSettings = true;
        RefreshAll();
    }

    static string[] GetLocalIpv4Addresses()
    {
        try
        {
            var all = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                .ToArray();
            var lan = all.Where(ip =>
            {
                var b = ip.GetAddressBytes();
                return !(b[0] == 169 && b[1] == 254);
            }).Select(ip => ip.ToString()).Distinct().ToArray();
            return lan.Length > 0 ? lan : all.Select(ip => ip.ToString()).Distinct().ToArray();
        }
        catch
        {
            return [];
        }
    }

    void UpdateLocalIpSummary()
    {
        var ips = GetLocalIpv4Addresses();
        primaryIp = ips.FirstOrDefault();
        LocalIpText.Text = ips.Length > 0 ? $"{string.Join(", ", ips)}  (port {Hub.Port})" : "No local IPv4 network detected";
        CopyIpButton.IsEnabled = primaryIp != null;
    }

    void UpdateReceiverStatus()
    {
        var running = receiverController.IsRunning;
        ReceiverStatusText.Text = running ? $"Listening on TCP {Hub.Port}." : "Paused. Incoming transfers and pairing are stopped.";
        ToggleReceiverButton.Content = running ? "Pause" : "Resume";
        StatusDot.Fill = (SolidColorBrush)FindResource(hub.Paired && running ? "AccentSignalBrush" : "ControlBorderBrush");
        StatusText.Text = !running ? "Paused" : hub.Paired ? "Paired" : "Not paired";
    }

    void UpdatePreferenceLabels()
    {
        ShowImmediateStatusText.Text = settings.ShowReceivedImmediately
            ? "On. Explorer opens and highlights each received file as soon as it arrives."
            : "Off. Open Explorer highlighting each received file as soon as it arrives.";
        ToggleShowImmediateButton.Content = settings.ShowReceivedImmediately ? "Turn off" : "Turn on";

        AutoCopyStatusText.Text = settings.AutoCopyReceivedText
            ? "On. Received .txt files under 1 MB are copied to your clipboard automatically."
            : "Off. Automatically copy received .txt files to your Windows clipboard.";
        ToggleAutoCopyButton.Content = settings.AutoCopyReceivedText ? "Turn off" : "Turn on";

        NotificationsStatusText.Text = settings.NotificationsEnabled
            ? "On. Show a tray notification when a file arrives from iPhone."
            : "Off. Tray notifications for incoming files are muted.";
        ToggleNotificationsButton.Content = settings.NotificationsEnabled ? "Turn off" : "Turn on";
    }

    void UpdateFirewallStatus()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                FirewallStatusText.Text = "Could not identify executable path.";
                return;
            }
            var access = LanFirewall.Check(exe);
            FirewallStatusText.Text = access switch
            {
                LanFirewall.Access.Allowed => $"Allowed on Private networks (TCP {Hub.Port}).",
                LanFirewall.Access.ApprovalRequired => $"Approval needed for inbound TCP {Hub.Port} on Private networks.",
                LanFirewall.Access.NoPrivateNetwork => "Current network is not set to Private. Switch to Private to allow LAN transfers.",
                LanFirewall.Access.Blocked => "Blocked by Windows Firewall policy. Review inbound rules as administrator.",
                _ => "Check Windows Firewall settings."
            };
            FirewallButton.Content = access == LanFirewall.Access.Allowed ? "Check firewall" : "Allow firewall";
        }
        catch
        {
            FirewallStatusText.Text = $"Allow inbound TCP {Hub.Port} on your Private network.";
            FirewallButton.Content = "Allow firewall";
        }
    }

    async void AllowFirewall_Click(object sender, RoutedEventArgs e)
    {
        await LanFirewall.OfferAccess(automatic: false);
        UpdateFirewallStatus();
    }

    void EnsureAddressesLoaded()
    {
        var ips = GetLocalIpv4Addresses();
        var current = AddressCombo.SelectedItem as string;
        AddressCombo.ItemsSource = ips;
        if (ips.Length == 0)
        {
            NoNetworkState.Visibility = Visibility.Visible;
            QrContainer.Visibility = Visibility.Collapsed;
            qrTimer.Stop();
            return;
        }

        NoNetworkState.Visibility = Visibility.Collapsed;
        QrContainer.Visibility = Visibility.Visible;
        if (current != null && ips.Contains(current))
        {
            AddressCombo.SelectedItem = current;
            if (QrImage.Source == null) GenerateQr(current);
        }
        else
        {
            AddressCombo.SelectedIndex = 0;
        }
    }

    void AddressCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddressCombo.SelectedItem is string ip && !hub.Paired)
            GenerateQr(ip);
    }

    void RefreshAddresses_Click(object sender, RoutedEventArgs e)
    {
        UpdateLocalIpSummary();
        EnsureAddressesLoaded();
        if (AddressCombo.SelectedItem is string ip) GenerateQr(ip);
    }

    void RegenerateQr_Click(object sender, RoutedEventArgs e)
    {
        if (AddressCombo.SelectedItem is string ip) GenerateQr(ip);
    }

    void GenerateQr(string ip)
    {
        try
        {
            var json = hub.Invite(ip);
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
        if (hub.Paired) { qrTimer.Stop(); return; }
        var remaining = qrExpiresAt - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            QrExpiryText.Text = "Code expired";
            qrTimer.Stop();
            return;
        }
        QrExpiryText.Text = $"Valid for {(int)remaining.TotalMinutes}:{remaining.Seconds:D2}";
    }

    void RefreshQueue()
    {
        var items = hub.ListPending();
        QueueHeading.Text = items.Length > 0 ? $"Waiting for iPhone ({items.Length})" : "Waiting for iPhone";
        ClearQueueButton.Visibility = items.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        QueueEmptyText.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueList.ItemsSource = items.Select(i => new QueueRow(i.Id, i.Name, $"{FormatSize(i.Size)} · {FormatKind(i.Kind, i.Name)}")).ToArray();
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
            var trimmed = m.Text.Trim();
            string? link = null;
            if (trimmed.Length is > 0 and <= 2048 && !trimmed.Any(char.IsWhiteSpace) &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                link = uri.AbsoluteUri;
            var hasSaved = !string.IsNullOrEmpty(m.SavedPath) && File.Exists(m.SavedPath);
            var meta = hasSaved
                ? $"{m.ReceivedUtc.ToLocalTime():g} · Saved as {Path.GetFileName(m.SavedPath)}"
                : $"{m.ReceivedUtc.ToLocalTime():g}";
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
                System.Windows.Clipboard.SetText(msg.Text);
                ShowBanner("Copied message to clipboard.", isError: false);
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

    void RefreshReceived()
    {
        try
        {
            var files = hub.ListReceived()
                .Select(r => new FileInfo(r.FullPath))
                .Where(f => f.Exists)
                .Take(50)
                .ToArray();

            ReceivedHeading.Text = files.Length > 0 ? $"Received from iPhone ({files.Length})" : "Received from iPhone";
            ReceivedSearchBar.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var hasText = files.Any(f => f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && f.Length <= 1024 * 1024);
            CopyLatestTextButton.IsEnabled = hasText;

            allReceived = files.Select(f =>
            {
                var isText = f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && f.Length <= 1024 * 1024;
                string? link = isText ? TryExtractSingleUrl(f.FullName) : null;
                var meta = link != null
                    ? $"{FormatSize(f.Length)} · {f.LastWriteTime:g} · {new Uri(link).Host}"
                    : $"{FormatSize(f.Length)} · {f.LastWriteTime:g}";
                return new ReceivedRow(
                    f.FullName,
                    f.Name,
                    meta,
                    isText ? Visibility.Visible : Visibility.Collapsed,
                    link,
                    link != null ? Visibility.Visible : Visibility.Collapsed
                );
            }).ToArray();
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

    static string? TryExtractSingleUrl(string path)
    {
        try
        {
            var text = File.ReadAllText(path).Trim();
            if (text.Length is 0 or > 2048 || text.Any(char.IsWhiteSpace)) return null;
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return uri.AbsoluteUri;
        }
        catch { }
        return null;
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

        SetBusy(true);
        try
        {
            await Task.Run(() =>
            {
                foreach (var path in paths) hub.Enqueue(path);
            });
            ShowBanner(paths.Length == 1
                ? $"Queued {Path.GetFileName(paths[0])} for iPhone."
                : $"Queued {paths.Length} items for iPhone.", isError: false);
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

    async Task SendSmartClipboardAsync()
    {
        if (busy) return;
        if (!hub.Paired)
        {
            ShowBanner("Pair your iPhone before sending from clipboard.", isError: true);
            return;
        }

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
                    SetBusy(true);
                    await Task.Run(() => hub.Enqueue(path, "file"));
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
            SetBusy(true);
            try
            {
                await Task.Run(() =>
                {
                    var tempText = Directory.CreateTempSubdirectory("RelayText");
                    var path = Path.Combine(tempText.FullName, "Clipboard.txt");
                    try
                    {
                        File.WriteAllText(path, text);
                        hub.Enqueue(path, "text");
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
        var text = NoteTextBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;

        var isUrl = !text.Any(char.IsWhiteSpace) &&
            Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        var fileName = $"{(isUrl ? "Link" : "Note")}-{DateTime.Now:yyyyMMdd-HHmmss}.txt";

        SetBusy(true);
        try
        {
            await Task.Run(() =>
            {
                var tempDir = Directory.CreateTempSubdirectory("RelayNote");
                var path = Path.Combine(tempDir.FullName, fileName);
                try
                {
                    File.WriteAllText(path, text);
                    hub.Enqueue(path, "text");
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

    void SetBusy(bool value)
    {
        busy = value;
        BusyBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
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
        }
    }

    void ClearQueue_Click(object sender, RoutedEventArgs e)
    {
        var removed = hub.ClearPending();
        if (removed > 0) ShowBanner($"Cleared {removed} queued items.", isError: false);
        RefreshQueue();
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
            System.Windows.Clipboard.SetText(File.ReadAllText(file.FullName));
            ShowBanner($"Copied {file.Name} to clipboard.", isError: false);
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
                System.Windows.Clipboard.SetText(File.ReadAllText(path));
                ShowBanner($"Copied {Path.GetFileName(path)} to clipboard.", isError: false);
            }
            catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
        }
    }

    void OpenReceivedFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string path })
        {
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

    void ToggleReceiver_Click(object sender, RoutedEventArgs e)
    {
        if (receiverController.IsRunning)
        {
            receiverController.Stop();
            ShowBanner("Receiver paused.", isError: false);
        }
        else
        {
            receiverController.Start();
            ShowBanner($"Receiver listening on TCP {Hub.Port}.", isError: false);
        }
    }

    void RestartReceiver_Click(object sender, RoutedEventArgs e)
    {
        receiverController.Restart();
        ShowBanner($"Receiver restarted on TCP {Hub.Port}.", isError: false);
    }

    void CopyIp_Click(object sender, RoutedEventArgs e)
    {
        if (primaryIp == null) return;
        System.Windows.Clipboard.SetText(primaryIp);
        ShowBanner($"Copied {primaryIp} to clipboard.", isError: false);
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

    void ForgetIphone_Click(object sender, RoutedEventArgs e)
    {
        var confirmed = StudioDialog.Confirm(
            "Forget iPhone",
            "Revoke this iPhone? Pending files will no longer be available and you will need to scan a new QR code to pair again.",
            confirmLabel: "Forget iPhone",
            cancelLabel: "Cancel",
            destructive: true);
        if (confirmed)
        {
            hub.Forget();
            showingSettings = false;
            ShowBanner("iPhone forgotten. Scan a new QR code to pair again.", isError: false);
            RefreshAll();
        }
    }

    void QuitRelay_Click(object sender, RoutedEventArgs e) => quitApp();

    void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (hub.Paired && !showingSettings && e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            DropZoneBorder.BorderBrush = (SolidColorBrush)FindResource("AccentSignalBrush");
            DropHintText.Text = "Release to queue for your iPhone.";
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    void Window_DragLeave(object sender, System.Windows.DragEventArgs e) => ResetDropZoneStyle();

    async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        ResetDropZoneStyle();
        if (hub.Paired && !showingSettings && e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths)
            await EnqueuePathsAsync(paths);
    }

    void ResetDropZoneStyle()
    {
        DropZoneBorder.BorderBrush = (SolidColorBrush)FindResource("HairlineBrush");
        DropHintText.Text = "Drop files or folders anywhere here, or press Ctrl+V to send copied files, screenshots, or text.";
    }

    static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    static string FormatKind(string kind, string name)
    {
        if (kind == "text") return "Text";
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return "ZIP";
        return "File";
    }
}
