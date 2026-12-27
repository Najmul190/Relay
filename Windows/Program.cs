using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;
using FormsApp = System.Windows.Forms.Application;

static class Program
{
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
            MessageBox.Show($"{failures.Length} could not be queued. {failures[0]} Open Relay to check for saved retries.", "Relay");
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
        if (!measure) hub.RecoverFinishedDeliveries();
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
            hub.Received += file => ui.Post(_ =>
            {
                tray.ShowBalloonTip(2500, "Saved to Downloads · Relay", file.Name, ToolTipIcon.Info);
                transfers?.ShowReceived(file);
            }, null);
            hub.ReceiveFailed += failure => ui.Post(_ => transfers?.ShowReceiveFailure(failure), null);
        }
        tray.BalloonTipClicked+=(_,_)=>Process.Start(new ProcessStartInfo(inbox){UseShellExecute=true});
        var status=menu.Items.Add("Relay");
        status.Enabled=false;
        menu.Opening += (_, _) =>
        {
            int devices = hub.Phones().Length;
            var pending = hub.PendingDeliveries(out int unavailable);
            status.Text = devices == 0 ? "Ready to pair" :
                $"{devices} paired · {pending.Length} pending" + (unavailable > 0 ? $" · {unavailable} unavailable" : "");
        };
        menu.Items.Add(new ToolStripSeparator());
        void Pair(IWin32Window? owner) => PairingWindow.Open(hub, owner);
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
                    if (hub.Phones().Length == 0) Pair(owner);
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
        menu.Items.Add("Pair iPhone…",null,(_,_)=>Attempt(() => Pair(null)));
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
            if(file==null) throw new InvalidOperationException("No received text files yet.");
            Clipboard.SetText(ReceivedText.Read(file.FullName));
        }));
        menu.Items.Add("Send clipboard text",null,(_,_)=>Attempt(()=>{
            var text = Clipboard.GetText();
            if (text.Length == 0) throw new InvalidOperationException("Copy text or a link first.");
            var recipient = PhoneWindows.Select(hub);
            if (recipient != null) hub.EnqueueClipboardText(text, recipient);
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
        menu.Items.Add("About Relay", null, (_, _) =>
        {
            var assembly = typeof(Program).Assembly;
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString();
            var path = Environment.ProcessPath ?? "Unavailable";
            MessageBox.Show($"Relay {version}\n\nRunning from\n{path}", "About Relay", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
        if (!measure)
        {
            var firewall = menu.Items.Add("Allow Relay through Windows Firewall…");
            async Task OfferFirewallAccess(bool automatic)
            {
                firewall.Enabled = false;
                try { await LanFirewall.OfferAccess(automatic); }
                finally { if (!firewall.IsDisposed) firewall.Enabled = true; }
            }
            firewall.Click += async (_, _) => await OfferFirewallAccess(false);
            if (args.Length == 0)
                ui.Post(async _ => await OfferFirewallAccess(true), null);
        }
        menu.Items.Add("Quit",null,(_,_)=>FormsApp.Exit());
        tray.DoubleClick += (_, _) => Attempt(OpenTransfers);
        if (!measure && args.Length == 0) OpenTransfers();
        using var probe=new System.Windows.Forms.Timer {Interval=4000};
        using var process = measure ? Process.GetCurrentProcess() : null;
        if(process != null)
        {
            long largestPrivateSample = 0;
            int sampleCount = 0;
            if(warm)
            {
                hub.Receiving += _ =>
                {
                    using var current = Process.GetCurrentProcess();
                    // The upload writer serializes these calls. Publish the
                    // measurements for the timer on the UI thread.
                    Volatile.Write(ref largestPrivateSample, Math.Max(largestPrivateSample, current.PrivateMemorySize64));
                    Interlocked.Increment(ref sampleCount);
                };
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
                int samples = Volatile.Read(ref sampleCount);
                string upload = warm
                    ? $", largest upload sample {Volatile.Read(ref largestPrivateSample) / 1048576.0:F1} MiB private across {samples} chunks"
                    : "";
                File.WriteAllText(Path.Combine(Path.GetTempPath(),$"Relay-{process.Id}.txt"),
                    $"private {process.PrivateMemorySize64/1048576.0:F1} MiB, working set {process.WorkingSet64/1048576.0:F1} MiB, CPU {cpu:F1} ms/10s, threads {process.Threads.Count}{upload}");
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
