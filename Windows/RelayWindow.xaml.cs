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
using Microsoft.Win32;
using QRCoder;

sealed record QueueRow(Guid Id, string Name, string Meta);
sealed record ReceivedRow(string FullPath, string Name, string Meta, Visibility CopyVisibility);

public partial class RelayWindow : Window
{
    readonly Hub hub;
    readonly Action quitApp;
    readonly DispatcherTimer qrTimer;
    readonly FileSystemWatcher? inboxWatcher;
    DateTime qrExpiresAt;
    bool showingSettings;
    bool allowClose;
    bool busy;
    string? primaryIp;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal RelayWindow(Hub hub, Action quitApp)
    {
        this.hub = hub;
        this.quitApp = quitApp;
        InitializeComponent();

        InboxPathText.Text = hub.Inbox;
        hub.StateChanged += () => Dispatcher.BeginInvoke(RefreshAll);
        hub.Received += name => Dispatcher.BeginInvoke(() => {
            RefreshReceived();
            ShowBanner($"Received {name}", isError: false);
        });

        qrTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        qrTimer.Tick += (_, _) => UpdateQrCountdown();

        try
        {
            inboxWatcher = new FileSystemWatcher(hub.Inbox) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            inboxWatcher.Created += (_, _) => Dispatcher.BeginInvoke(RefreshReceived);
            inboxWatcher.Deleted += (_, _) => Dispatcher.BeginInvoke(RefreshReceived);
            inboxWatcher.Renamed += (_, _) => Dispatcher.BeginInvoke(RefreshReceived);
            inboxWatcher.EnableRaisingEvents = true;
        }
        catch { }

        RefreshAll();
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

    void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (showingSettings)
            {
                showingSettings = false;
                UpdateActiveTab();
                e.Handled = true;
            }
            else
            {
                Close();
                e.Handled = true;
            }
        }
    }

    void RefreshAll()
    {
        var paired = hub.Paired;
        StatusDot.Fill = (SolidColorBrush)FindResource(paired ? "AccentSignalBrush" : "ControlBorderBrush");
        StatusText.Text = paired ? "Paired" : "Not paired";
        ForgetButton.IsEnabled = paired;
        DeviceStatusDetail.Text = paired
            ? "An iPhone is paired with this PC over HTTPS on TCP 48731. Forgetting it revokes access immediately."
            : "No iPhone paired yet. Open Transfer to scan the pairing QR code.";

        UpdateLocalIpSummary();
        UpdateFirewallStatus();
        UpdateIntegrationStatus();
        RefreshQueue();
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

    void UpdateLocalIpSummary()
    {
        var ips = GetLocalIpv4Addresses();
        primaryIp = ips.FirstOrDefault();
        LocalIpText.Text = ips.Length > 0 ? $"{string.Join(", ", ips)}  (port {Hub.Port})" : "No local IPv4 network detected";
        CopyIpButton.IsEnabled = primaryIp != null;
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
        QueueEmptyText.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueList.ItemsSource = items.Select(i => new QueueRow(i.Id, i.Name, $"{FormatSize(i.Size)} · {FormatKind(i.Kind, i.Name)}")).ToArray();
    }

    void RefreshReceived()
    {
        try
        {
            var files = new DirectoryInfo(hub.Inbox)
                .GetFiles()
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(30)
                .ToArray();

            ReceivedHeading.Text = files.Length > 0 ? $"Received from iPhone ({files.Length})" : "Received from iPhone";
            ReceivedEmptyText.Visibility = files.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var hasText = files.Any(f => f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && f.Length <= 1024 * 1024);
            CopyLatestTextButton.IsEnabled = hasText;

            ReceivedList.ItemsSource = files.Select(f =>
            {
                var isText = f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && f.Length <= 1024 * 1024;
                return new ReceivedRow(
                    f.FullName,
                    f.Name,
                    $"{FormatSize(f.Length)} · {f.LastWriteTime:g}",
                    isText ? Visibility.Visible : Visibility.Collapsed
                );
            }).ToArray();
        }
        catch
        {
            ReceivedList.ItemsSource = Array.Empty<ReceivedRow>();
            ReceivedEmptyText.Visibility = Visibility.Visible;
            CopyLatestTextButton.IsEnabled = false;
        }
    }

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

    void SetBusy(bool value)
    {
        busy = value;
        BusyBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        SendFilesButton.IsEnabled = !value;
        SendFolderButton.IsEnabled = !value;
        SendClipboardButton.IsEnabled = !value;
    }

    void ShowBanner(string message, bool isError)
    {
        BannerText.Text = message;
        BannerText.Foreground = (SolidColorBrush)FindResource(isError ? "DestructiveTextBrush" : "PrimaryTextBrush");
        BannerBorder.Visibility = Visibility.Visible;
    }

    void DismissBanner_Click(object sender, RoutedEventArgs e)
    {
        BannerBorder.Visibility = Visibility.Collapsed;
    }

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

    async void SendClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (!hub.Paired)
        {
            ShowBanner("Pair your iPhone before sending clipboard text.", isError: true);
            return;
        }
        if (!System.Windows.Clipboard.ContainsText())
        {
            ShowBanner("Copy text or a link first.", isError: true);
            return;
        }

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
    }

    void RemoveQueued_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Guid id })
        {
            hub.RemovePending(id);
            RefreshQueue();
        }
    }

    void CopyLatestText_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = new DirectoryInfo(hub.Inbox).GetFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (file == null || file.Length > 1024 * 1024)
            {
                ShowBanner("No recent text file under 1 MB.", isError: true);
                return;
            }
            System.Windows.Clipboard.SetText(File.ReadAllText(file.FullName));
            ShowBanner($"Copied {file.Name} to clipboard.", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner(ex.Message, isError: true);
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
            catch (Exception ex)
            {
                ShowBanner(ex.Message, isError: true);
            }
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

    void OpenInbox_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(hub.Inbox) { UseShellExecute = true }); }
        catch (Exception ex) { ShowBanner(ex.Message, isError: true); }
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
        catch (Exception ex)
        {
            ShowBanner(ex.Message, isError: true);
        }
    }

    void ForgetIphone_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            this,
            "Revoke this iPhone? Pending files will no longer be available.",
            "Forget iPhone",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer == MessageBoxResult.Yes)
        {
            hub.Forget();
            showingSettings = false;
            ShowBanner("iPhone forgotten. Scan a new QR code to pair again.", isError: false);
            RefreshAll();
        }
    }

    void QuitRelay_Click(object sender, RoutedEventArgs e)
    {
        quitApp();
    }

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

    void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        ResetDropZoneStyle();
    }

    async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        ResetDropZoneStyle();
        if (hub.Paired && !showingSettings && e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] paths)
            await EnqueuePathsAsync(paths);
    }

    void ResetDropZoneStyle()
    {
        DropZoneBorder.BorderBrush = (SolidColorBrush)FindResource("HairlineBrush");
        DropHintText.Text = "Drop files or folders anywhere on this window, or choose below. Folders are compressed as ZIP.";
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
