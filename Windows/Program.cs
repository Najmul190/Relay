using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using Microsoft.Win32;
using QRCoder;
using FormsApp = System.Windows.Forms.Application;

static class Program
{
    sealed record PairingAddress(IPAddress Address, string Adapter, bool HasGateway)
    {
        public override string ToString() => $"{Adapter} · {Address}";
    }

    [STAThread]
    static void Main(string[] args)
    {
        if(args.Contains("--test")) { Tests.Run().GetAwaiter().GetResult(); return; }
        if (args is ["--test-discovery", var resultPath])
        {
            File.WriteAllText(resultPath, LocalAdvertisement.CheckRegistration().GetAwaiter().GetResult());
            return;
        }
        ApplicationConfiguration.Initialize();
        if (args is ["--test-ui", ..]) { Tests.Window(args.Skip(1).FirstOrDefault()); return; }
        try { Start(args); }
        catch(Exception e) { MessageBox.Show(e.Message,"Relay"); }
    }
    static string[] QueueBatch(Hub hub, string[] paths, TrustedPhone recipient)
    {
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try { hub.Enqueue(path, recipient); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                errors.Add($"{Path.GetFileName(path)}: {error.Message}");
            }
        }
        return errors.ToArray();
    }

    static void ReportBatchFailures(string[] failures)
    {
        if (failures.Length != 0)
            MessageBox.Show($"{failures.Length} could not be queued. {failures[0]} Open Relay to review failed sends.", "Relay");
    }

    static void Start(string[] args)
    {
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Relay");
        var inbox=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","Relay");
        var warm=args is ["--measure-transfer"];
        var measure=warm || args is ["--measure-idle"];
        var temp=measure ? Directory.CreateTempSubdirectory("RelayProbe") : null;
        if(temp!=null) { root=temp.FullName; inbox=Path.Combine(root,"inbox"); }
        var hub=new Hub(root,inbox);
        if(!measure && args.Length>0 && args[0]!="--background")
        {
            var recipient = PhoneWindows.Select(hub);
            if (recipient != null)
                ReportBatchFailures(QueueBatch(hub, args, recipient));
            return;
        }
        using var mutex=new Mutex(true,measure ? null : @"Local\RelayDesktop",out var first);
        if(!first) {MessageBox.Show("Relay is running. Open its icon in the system tray.");return;}
        using var receiver=new Receiver(hub,measure,ex=>MessageBox.Show(ex.Message,"Relay failed to start"));
        using var tray=new NotifyIcon {Icon=Icon.ExtractAssociatedIcon(Environment.ProcessPath!),Text="Relay",Visible=true};
        var menu=tray.ContextMenuStrip=new ContextMenuStrip();
        var ui=SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        TransferWindow? transfers = null;
        using var advertisement = measure ? null : new LocalAdvertisement(ui);
        if (!measure)
        {
            advertisement!.SetEnabled(hub.HasPairedPhones());
            hub.QueueChanged += () => ui.Post(_ =>
            {
                advertisement.SetEnabled(hub.HasPairedPhones());
                transfers?.RefreshTransfers();
            }, null);
            hub.Received += name => ui.Post(_ =>
            {
                tray.ShowBalloonTip(2500, "Saved to Downloads · Relay", name, ToolTipIcon.Info);
                transfers?.ShowReceived(name);
            }, null);
        }
        tray.BalloonTipClicked+=(_,_)=>Process.Start(new ProcessStartInfo(inbox){UseShellExecute=true});
        var status=menu.Items.Add("Relay");
        status.Enabled=false;
        menu.Opening += (_, _) =>
        {
            int devices = hub.Phones().Length;
            status.Text = devices == 0 ? "Ready to pair" :
                $"{devices} paired · {hub.PendingCount()} pending";
        };
        menu.Items.Add(new ToolStripSeparator());
        void Pair()
        {
            var options = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .SelectMany(adapter =>
                {
                    var properties = adapter.GetIPProperties();
                    bool hasGateway = properties.GatewayAddresses.Any(gateway =>
                        gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any));
                    return properties.UnicastAddresses.Select(entry => new PairingAddress(entry.Address, adapter.Name, hasGateway));
                })
                .Where(option => Hub.IsLocalAddress(option.Address) && !IPAddress.IsLoopback(option.Address))
                .OrderByDescending(option => option.HasGateway)
                .ThenBy(option => option.Adapter)
                .ToArray();
            if (options.Length == 0)
            {
                MessageBox.Show("Connect to a private Wi-Fi or Ethernet network first.", "Pair iPhone");
                return;
            }
            using var window = new Form
            {
                Text = "Pair iPhone · Relay", ClientSize = new Size(440, 515),
                StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi,
                MinimumSize = new Size(400, 450), ShowInTaskbar = false
            };
            var addresses = new ComboBox { Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Windows network address" };
            var picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
                AccessibleName = "Pairing QR code", Margin = new Padding(10) };
            var instructions = new Label { Text = "On your iPhone, open Relay and tap Scan QR code.", AutoSize = true };
            var statusLabel = new Label { AutoSize = true, AccessibleName = "Pairing code expiration" };
            var renew = new Button { Text = "Get a new code", AutoSize = true };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(22) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(instructions, 0, 0);
            layout.Controls.Add(addresses, 0, 1);
            layout.Controls.Add(picture, 0, 2);
            layout.Controls.Add(statusLabel, 0, 3);
            layout.Controls.Add(renew, 0, 4);
            window.Controls.Add(layout);
            DateTime expiresAt = default;
            void GenerateCode()
            {
                if (addresses.SelectedItem is not PairingAddress selected) return;
                var json = hub.Invite(selected.Address.ToString());
                expiresAt = DateTime.UtcNow + Hub.InviteLifetime;
                using var data = QRCodeGenerator.GenerateQrCode(json, QRCodeGenerator.ECCLevel.M);
                using var code = new PngByteQRCode(data);
                using var stream = new MemoryStream(code.GetGraphic(8));
                using var bitmap = Image.FromStream(stream);
                picture.Image?.Dispose();
                picture.Image = new Bitmap(bitmap);
                statusLabel.Text = "Waiting for your iPhone";
            }
            addresses.Items.AddRange(options);
            addresses.SelectedIndexChanged += (_, _) => GenerateCode();
            renew.Click += (_, _) => GenerateCode();
            using var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) =>
            {
                if (hub.InviteAccepted) { window.Close(); return; }
                var remaining = expiresAt - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    statusLabel.Text = "Code expired. Get a new code to continue.";
                    picture.Image?.Dispose();
                    picture.Image = null;
                }
                else statusLabel.Text = $"Code expires in {remaining.Minutes}:{remaining.Seconds:00}";
            };
            try
            {
                addresses.SelectedIndex = 0;
                timer.Start();
                window.ShowDialog();
            }
            finally
            {
                hub.Cancel();
                picture.Image?.Dispose();
            }
        }
        void Attempt(Action action)
        {
            try {action();} catch(Exception ex){MessageBox.Show(ex.Message,"Relay");}
        }
        async Task QueueFromTray(string[] paths)
        {
            try
            {
                var recipient = PhoneWindows.Select(hub);
                if (recipient == null) return;
                ReportBatchFailures(await Task.Run(() => QueueBatch(hub, paths, recipient)));
            }
            catch (Exception error) { MessageBox.Show(error.Message, "Relay"); }
        }
        void OpenTransfers()
        {
            if (transfers is not { IsDisposed: false })
            {
                var window = new TransferWindow(hub, owner => Attempt(() =>
                {
                    if (hub.Phones().Length == 0) Pair();
                    else PhoneWindows.Manage(hub, Pair, owner);
                }));
                transfers = window;
                void Receive(ReceiveProgress progress) => ui.Post(_ => window.ShowReceiveProgress(progress), null);
                hub.Receiving += Receive;
                window.FormClosed += (_, _) => hub.Receiving -= Receive;
                transfers.Show();
            }
            if (transfers.WindowState == FormWindowState.Minimized)
                transfers.WindowState = FormWindowState.Normal;
            transfers.Activate();
        }
        menu.Items.Add("Open Relay", null, (_, _) => Attempt(OpenTransfers)).Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold);
        menu.Items.Add("Pair iPhone…",null,(_,_)=>Attempt(Pair));
        menu.Items.Add("Open received files",null,(_,_)=>Process.Start(new ProcessStartInfo(inbox){UseShellExecute=true}));
        menu.Items.Add("Send files…",null,async (_,_)=>{
            using var dialog=new OpenFileDialog {Multiselect=true};
            if (dialog.ShowDialog() == DialogResult.OK) await QueueFromTray(dialog.FileNames);
        });
        menu.Items.Add("Send folder as ZIP…",null,async (_,_)=>{
            using var dialog=new FolderBrowserDialog();
            if (dialog.ShowDialog() == DialogResult.OK) await QueueFromTray([dialog.SelectedPath]);
        });
        menu.Items.Add("Copy latest received text",null,(_,_)=>Attempt(()=>{
            var file=new DirectoryInfo(inbox).GetFiles("*.txt").OrderByDescending(f=>f.LastWriteTimeUtc).FirstOrDefault();
            if(file==null || file.Length>1024*1024) throw new Exception("No recent text file under 1 MB.");
            Clipboard.SetText(File.ReadAllText(file.FullName));
        }));
        menu.Items.Add("Send clipboard text",null,(_,_)=>Attempt(()=>{
            if(!Clipboard.ContainsText()) throw new Exception("Copy text or a link first.");
            var recipient = PhoneWindows.Select(hub);
            if (recipient == null) return;
            var tempText=Directory.CreateTempSubdirectory("RelayText");
            var path=Path.Combine(tempText.FullName,"Clipboard.txt");
            try
            {
                File.WriteAllText(path,Clipboard.GetText());
                hub.Enqueue(path, recipient, "text");
            }
            finally { tempText.Delete(true); }
        }));
        menu.Items.Add("Enable sign-in startup and Explorer menu",null,(_,_)=>Attempt(()=>{
            var exe="\""+Environment.ProcessPath+"\"";
            using var startup=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            startup.SetValue("Relay",exe+" --background");
            using var folder=Registry.CurrentUser.CreateSubKey(@"Software\Classes\Directory\shell\Send to iPhone via Relay\command");
            folder.SetValue("",exe+" \"%1\"");
            using var command=Registry.CurrentUser.CreateSubKey(@"Software\Classes\*\shell\Send to iPhone via Relay\command");
            command.SetValue("",exe+" \"%1\"");
            MessageBox.Show("Enabled. In Windows 11, use Show more options when right-clicking a file.");
        }));
        menu.Items.Add("Disable startup and Explorer menu",null,(_,_)=>Attempt(()=>{
            using var startup=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run",true);
            startup?.DeleteValue("Relay",false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Directory\shell\Send to iPhone via Relay",false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\*\shell\Send to iPhone via Relay",false);
        }));
        menu.Items.Add("Paired iPhones…", null, (_, _) => Attempt(() => PhoneWindows.Manage(hub, Pair)));
        menu.Items.Add("Quit",null,(_,_)=>FormsApp.Exit());
        tray.DoubleClick += (_, _) => Attempt(OpenTransfers);
        if (!measure && args.Length == 0) OpenTransfers();
        using var probe=new System.Windows.Forms.Timer {Interval=4000};
        if(measure)
        {
            var process=Process.GetCurrentProcess();
            if(warm)
            {
                var info=Path.Combine(Path.GetTempPath(),$"Relay-{process.Id}.json");
                var invite=System.Text.Json.JsonDocument.Parse(hub.Invite("127.0.0.1")).RootElement;
                File.WriteAllText(info+".tmp",System.Text.Json.JsonSerializer.Serialize(new {invite,port=receiver.Endpoint.Port,inbox}));
                File.Move(info+".tmp",info,true);
                probe.Interval=9000;
            }
            TimeSpan? start=null;
            probe.Tick+=(_,_)=>{
                process.Refresh();
                if(start==null) { start=process.TotalProcessorTime; probe.Interval=10000; return; }
                var cpu=(process.TotalProcessorTime-start.Value).TotalMilliseconds;
                File.WriteAllText(Path.Combine(Path.GetTempPath(),$"Relay-{process.Id}.txt"),
                    $"private {process.PrivateMemorySize64/1048576.0:F1} MiB, working set {process.WorkingSet64/1048576.0:F1} MiB, CPU {cpu:F1} ms/10s, threads {process.Threads.Count}");
                FormsApp.Exit();
            };
            probe.Start();
        }
        FormsApp.Run();
        tray.Visible=false;
        receiver.Dispose();
        temp?.Delete(true);
    }
}
