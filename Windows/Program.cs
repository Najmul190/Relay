using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using FormsApp = System.Windows.Forms.Application;
using WpfApp = System.Windows.Application;

static class WindowsIntegration
{
    public static void Enable()
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Relay could not identify its executable.");
        if (!string.Equals(Path.GetFileName(processPath), "Relay.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Launch Relay.exe directly to enable startup and Explorer integration.");

        var exe = "\"" + processPath + "\"";
        using var startup = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        startup.SetValue("Relay", exe + " --background");
        using var folder = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Directory\shell\Send to iPhone via Relay\command");
        folder.SetValue("", exe + " \"%1\"");
        using var command = Registry.CurrentUser.CreateSubKey(@"Software\Classes\*\shell\Send to iPhone via Relay\command");
        command.SetValue("", exe + " \"%1\"");
    }

    public static void Disable()
    {
        using var startup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
        startup?.DeleteValue("Relay", false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Directory\shell\Send to iPhone via Relay", false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\*\shell\Send to iPhone via Relay", false);
    }
}

sealed class ReceiverController : IDisposable
{
    readonly Hub hub;
    readonly Action<Exception> report;
    readonly object gate = new();
    Receiver? current;
    MdnsAdvertiser? mdns;

    public event Action? StateChanged;
    public bool IsRunning { get { lock (gate) return current != null; } }

    public ReceiverController(Hub hub, Action<Exception> report)
    {
        this.hub = hub;
        this.report = report;
        Start();
    }

    public void Start()
    {
        lock (gate)
        {
            if (current != null) return;
            current = new Receiver(hub, false, report);
            try
            {
                var pin = hub.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
                mdns = new MdnsAdvertiser(pin, Hub.Port);
            }
            catch { }
        }
        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        Receiver? old;
        MdnsAdvertiser? oldMdns;
        lock (gate)
        {
            old = current;
            current = null;
            oldMdns = mdns;
            mdns = null;
        }
        oldMdns?.Dispose();
        if (old != null) await old.DisposeAsync().ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    public async Task RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        Start();
    }

    public void Dispose()
    {
        Receiver? old;
        MdnsAdvertiser? oldMdns;
        lock (gate)
        {
            old = current;
            current = null;
            oldMdns = mdns;
            mdns = null;
        }
        oldMdns?.Dispose();
        old?.Dispose();
    }
}

sealed class DarkTrayColorTable : ProfessionalColorTable
{
    public override Color MenuBorder => Color.FromArgb(42, 46, 49);
    public override Color MenuItemBorder => Color.FromArgb(42, 46, 49);
    public override Color MenuItemSelected => Color.FromArgb(30, 33, 35);
    public override Color MenuItemSelectedGradientBegin => Color.FromArgb(30, 33, 35);
    public override Color MenuItemSelectedGradientEnd => Color.FromArgb(30, 33, 35);
    public override Color ToolStripDropDownBackground => Color.FromArgb(22, 24, 25);
    public override Color ImageMarginGradientBegin => Color.FromArgb(22, 24, 25);
    public override Color ImageMarginGradientMiddle => Color.FromArgb(22, 24, 25);
    public override Color ImageMarginGradientEnd => Color.FromArgb(22, 24, 25);
    public override Color SeparatorDark => Color.FromArgb(42, 46, 49);
    public override Color SeparatorLight => Color.FromArgb(42, 46, 49);
}

static class Program
{
    const string WakeEventName = @"Local\RelayDesktopWake";
    const string IpcPipeName = "RelayDesktopIPC";

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--test")) { Tests.Run().GetAwaiter().GetResult(); return; }
        ApplicationConfiguration.Initialize();
        try { Start(args); }
        catch (Exception e) { System.Windows.Forms.MessageBox.Show(e.Message, "Relay"); }
    }

    static bool TrySendPathsViaIpc(string[] paths)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", IpcPipeName, PipeDirection.Out);
            pipe.Connect(1500);
            using var writer = new StreamWriter(pipe, Encoding.UTF8) { AutoFlush = true };
            foreach (var p in paths) writer.WriteLine(p);
            return true;
        }
        catch { return false; }
    }

    static void Start(string[] args)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Relay");
        var warm = args is ["--measure-transfer"];
        var measure = warm || args is ["--measure-idle"];
        if (measure)
        {
            RunMeasure(warm);
            return;
        }

        // Handle Explorer "Send to iPhone via Relay" or CLI file arguments.
        if (args.Length > 0 && args[0] != "--background")
        {
            var paths = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
            if (paths.Length == 0)
                throw new InvalidOperationException($"Unknown option: {args[0]}");

            if (TrySendPathsViaIpc(paths))
                return;

            // Relay isn't currently running: enqueue directly using a cross-process mutex.
            using var cliMutex = new Mutex(false, @"Local\RelayDesktopQueue");
            cliMutex.WaitOne(TimeSpan.FromSeconds(10));
            try
            {
                var cliSettings = AppSettings.Load(root);
                var cliHub = new Hub(root, cliSettings.ResolveInbox());
                foreach (var path in paths) cliHub.Enqueue(path);
            }
            finally { try { cliMutex.ReleaseMutex(); } catch { } }
            return;
        }

        var settings = AppSettings.Load(root);
        var hub = new Hub(root, settings.ResolveInbox());

        using var mutex = new Mutex(true, @"Local\RelayDesktop", out var first);
        if (!first)
        {
            try
            {
                using var wake = EventWaitHandle.OpenExisting(WakeEventName);
                wake.Set();
            }
            catch
            {
                System.Windows.Forms.MessageBox.Show("Relay is running. Open its icon in the system tray.", "Relay");
            }
            return;
        }

        using var wakeSignal = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        using var receiverController = new ReceiverController(hub, ex => StudioDialog.Info("Relay failed to start", ex.Message));

        var wpfApp = new WpfApp { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        RelayWindow? window = null;
        GlobalHotkeyManager? hotkeyManager = null;
        NotifyIcon? tray = null;
        ContextMenuStrip? menu = null;
        var stopCts = new CancellationTokenSource();
        int quitting = 0;

        void Quit()
        {
            if (Interlocked.Exchange(ref quitting, 1) != 0) return;
            // BeginInvoke lets WinForms ContextMenuStrip finish dismissing before tearing down the WPF loop.
            wpfApp.Dispatcher.BeginInvoke(() =>
            {
                try { stopCts.Cancel(); } catch { }
                try { hotkeyManager?.Dispose(); } catch { }
                try
                {
                    if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
                    menu?.Dispose();
                    menu = null;
                }
                catch { }
                try { window?.PrepareForShutdown(); } catch { }
                foreach (var w in wpfApp.Windows.OfType<System.Windows.Window>().ToArray())
                {
                    try { w.Close(); } catch { }
                }
                wpfApp.Shutdown(0);
            });
        }

        void OpenWindow()
        {
            wpfApp.Dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref quitting) != 0) return;
                window ??= new RelayWindow(hub, settings, receiverController, hotkeyManager!, Quit);
                window.ShowAndFocus();
            });
        }

        hotkeyManager = new GlobalHotkeyManager(OpenWindow);
        hotkeyManager.Apply(settings);

        tray = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Relay",
            Visible = true
        };

        void UpdateTrayTooltip()
        {
            try
            {
                if (tray == null || Volatile.Read(ref quitting) != 0) return;
                var devices = hub.ListDevices();
                var text = !receiverController.IsRunning
                    ? "Relay · Paused"
                    : devices.Length == 0
                        ? "Relay · Ready to pair"
                        : $"Relay · {devices.Length} paired · {hub.Pending()} pending";
                tray.Text = text.Length <= 63 ? text : text[..63];
            }
            catch { }
        }
        UpdateTrayTooltip();

        hub.StateChanged += () => wpfApp.Dispatcher.BeginInvoke(UpdateTrayTooltip);
        receiverController.StateChanged += () => wpfApp.Dispatcher.BeginInvoke(UpdateTrayTooltip);

        menu = new ContextMenuStrip
        {
            Renderer = new ToolStripProfessionalRenderer(new DarkTrayColorTable()),
            BackColor = Color.FromArgb(22, 24, 25),
            ForeColor = Color.FromArgb(242, 244, 243),
            ShowImageMargin = false
        };
        tray.ContextMenuStrip = menu;

        hub.MessageReceived += msg => wpfApp.Dispatcher.BeginInvoke(() =>
        {
            if (settings.AutoCopyReceivedText)
                RelayHelpers.TrySetClipboardText(msg.Text, out _);
            MessageDialog.ShowMessage(hub, msg);
        });

        hub.Received += name => wpfApp.Dispatcher.BeginInvoke(() =>
        {
            var fullPath = Path.Combine(hub.Inbox, name);
            bool copied = false;
            if (settings.AutoCopyReceivedText &&
                name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            {
                try
                {
                    if (new FileInfo(fullPath).Length <= 1024 * 1024)
                        copied = RelayHelpers.TrySetClipboardText(File.ReadAllText(fullPath), out _);
                }
                catch { }
            }
            if (settings.ShowReceivedImmediately && File.Exists(fullPath))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true }); }
                catch { }
            }
            if (settings.NotificationsEnabled && tray != null)
            {
                var subtitle = copied ? $"{name} (copied to clipboard)" : name;
                tray.ShowBalloonTip(2500, "Saved to Relay", subtitle, ToolTipIcon.Info);
            }
        });
        tray.BalloonTipClicked += (_, _) => Process.Start(new ProcessStartInfo(hub.Inbox) { UseShellExecute = true });

        var status = menu.Items.Add("Relay");
        status.Enabled = false;
        status.ForeColor = Color.FromArgb(161, 168, 165);
        var pauseItem = new ToolStripMenuItem("Pause receiver");
        pauseItem.Click += async (_, _) =>
        {
            try
            {
                if (receiverController.IsRunning) await receiverController.StopAsync();
                else receiverController.Start();
            }
            catch (Exception ex) { StudioDialog.Info("Relay", ex.Message); }
        };

        var openItem = new ToolStripMenuItem("Open Relay", null, (_, _) => OpenWindow());

        menu.Opening += (_, _) =>
        {
            var count = hub.ListDevices().Length;
            status.Text = !receiverController.IsRunning
                ? "Receiver paused"
                : count == 0
                    ? "Ready to pair"
                    : count == 1
                        ? $"iPhone paired · {hub.Pending()} pending"
                        : $"{count} devices paired · {hub.Pending()} pending";
            pauseItem.Text = receiverController.IsRunning ? "Pause receiver" : "Resume receiver";
            openItem.Text = settings.GlobalHotkeyEnabled && hotkeyManager.IsRegistered
                ? $"Open Relay ({GlobalHotkeyManager.Format(settings.GlobalHotkeyModifiers, settings.GlobalHotkeyVirtualKey)})"
                : "Open Relay";
        };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add("Open received files", null, (_, _) => Process.Start(new ProcessStartInfo(hub.Inbox) { UseShellExecute = true }));
        menu.Items.Add("Send files…", null, async (_, _) =>
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog { Multiselect = true };
            if (dialog.ShowDialog() == DialogResult.OK)
                await Task.Run(() =>
                {
                    try { foreach (var path in dialog.FileNames) hub.Enqueue(path); }
                    catch (Exception ex) { StudioDialog.Info("Relay", ex.Message); }
                });
        });
        menu.Items.Add("Send clipboard", null, (_, _) =>
        {
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsFileDropList())
                {
                    foreach (string? path in System.Windows.Forms.Clipboard.GetFileDropList())
                        if (path != null) hub.Enqueue(path);
                }
                else if (System.Windows.Forms.Clipboard.ContainsImage())
                {
                    using var img = System.Windows.Forms.Clipboard.GetImage();
                    if (img == null) throw new Exception("Clipboard image could not be read.");
                    var tempDir = Directory.CreateTempSubdirectory("RelayShot");
                    var path = Path.Combine(tempDir.FullName, $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
                    try
                    {
                        img.Save(path, ImageFormat.Png);
                        hub.Enqueue(path, "file");
                    }
                    finally { tempDir.Delete(true); }
                }
                else if (System.Windows.Forms.Clipboard.ContainsText())
                {
                    var tempText = Directory.CreateTempSubdirectory("RelayText");
                    var path = Path.Combine(tempText.FullName, "Clipboard.txt");
                    try
                    {
                        File.WriteAllText(path, System.Windows.Forms.Clipboard.GetText());
                        hub.Enqueue(path, "text");
                    }
                    finally { tempText.Delete(true); }
                }
                else
                {
                    throw new Exception("Copy files, a screenshot, or text first.");
                }
            }
            catch (Exception ex) { StudioDialog.Info("Relay", ex.Message); }
        });
        menu.Items.Add(pauseItem);
        menu.Items.Add("Allow Relay through Windows Firewall", null, async (_, _) => await LanFirewall.OfferAccess(automatic: false));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());

        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenWindow(); };
        tray.DoubleClick += (_, _) => OpenWindow();

        new Thread(() =>
        {
            var handles = new WaitHandle[] { wakeSignal, stopCts.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0) OpenWindow();
        }) { IsBackground = true, Name = "Relay wake listener" }.Start();

        // Named pipe server so Explorer right-click sends enqueue cleanly in the running instance.
        Task.Run(async () =>
        {
            while (!stopCts.Token.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(IpcPipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(stopCts.Token);
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    var incoming = new List<string>();
                    while (await reader.ReadLineAsync(stopCts.Token) is { } line)
                    {
                        if (!string.IsNullOrWhiteSpace(line)) incoming.Add(line);
                    }
                    if (incoming.Count > 0)
                    {
                        try
                        {
                            foreach (var p in incoming) hub.Enqueue(p);
                            if (settings.NotificationsEnabled)
                            {
                                var msg = incoming.Count == 1
                                    ? $"Queued {Path.GetFileName(incoming[0])} for iPhone."
                                    : $"Queued {incoming.Count} items for iPhone.";
                                _ = wpfApp.Dispatcher.BeginInvoke(() => tray?.ShowBalloonTip(2000, "Relay", msg, ToolTipIcon.Info));
                            }
                        }
                        catch (Exception ex)
                        {
                            _ = wpfApp.Dispatcher.BeginInvoke(() => StudioDialog.Info("Relay", ex.Message));
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, stopCts.Token); }
            }
        });

        if (args.Length == 0)
        {
            wpfApp.Startup += (_, _) =>
            {
                OpenWindow();
                _ = LanFirewall.OfferAccess(automatic: true);
            };
        }

        wpfApp.Run();
        try { stopCts.Cancel(); } catch { }
        try { hotkeyManager.Dispose(); } catch { }
        try
        {
            if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
            menu?.Dispose();
        }
        catch { }
        try { Task.Run(() => receiverController.StopAsync()).Wait(TimeSpan.FromMilliseconds(1500)); } catch { }
        try { mutex.ReleaseMutex(); } catch { }
        Environment.Exit(0);
    }

    static void RunMeasure(bool warm)
    {
        var temp = Directory.CreateTempSubdirectory("RelayProbe");
        var root = temp.FullName;
        var inbox = Path.Combine(root, "inbox");
        var hub = new Hub(root, inbox);
        using var receiver = new Receiver(hub, true, ex => System.Windows.Forms.MessageBox.Show(ex.Message, "Relay failed to start"));
        using var tray = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!), Text = "Relay", Visible = true };
        using var probe = new System.Windows.Forms.Timer { Interval = 4000 };
        var process = Process.GetCurrentProcess();
        if (warm)
        {
            var info = Path.Combine(Path.GetTempPath(), $"Relay-{process.Id}.json");
            var invite = System.Text.Json.JsonDocument.Parse(hub.Invite("127.0.0.1")).RootElement;
            File.WriteAllText(info + ".tmp", System.Text.Json.JsonSerializer.Serialize(new { invite, port = receiver.Endpoint.Port, inbox }));
            File.Move(info + ".tmp", info, true);
            probe.Interval = 9000;
        }
        TimeSpan? start = null;
        probe.Tick += (_, _) =>
        {
            process.Refresh();
            if (start == null) { start = process.TotalProcessorTime; probe.Interval = 10000; return; }
            var cpu = (process.TotalProcessorTime - start.Value).TotalMilliseconds;
            File.WriteAllText(Path.Combine(Path.GetTempPath(), $"Relay-{process.Id}.txt"),
                $"private {process.PrivateMemorySize64 / 1048576.0:F1} MiB, working set {process.WorkingSet64 / 1048576.0:F1} MiB, CPU {cpu:F1} ms/10s, threads {process.Threads.Count}");
            FormsApp.Exit();
        };
        probe.Start();
        FormsApp.Run();
        tray.Visible = false;
        receiver.Dispose();
        temp.Delete(true);
    }
}
