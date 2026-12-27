using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using FormsApp = System.Windows.Forms.Application;
using WpfApp = System.Windows.Application;

static class WindowsIntegration
{
    public static void Enable()
    {
        var exe = "\"" + Environment.ProcessPath + "\"";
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
        }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        Receiver? old;
        lock (gate)
        {
            old = current;
            current = null;
        }
        old?.Dispose();
        StateChanged?.Invoke();
    }

    public void Restart()
    {
        Stop();
        Start();
    }

    public void Dispose() => Stop();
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

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--test")) { Tests.Run().GetAwaiter().GetResult(); return; }
        ApplicationConfiguration.Initialize();
        try { Start(args); }
        catch (Exception e) { System.Windows.Forms.MessageBox.Show(e.Message, "Relay"); }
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

        var settings = AppSettings.Load(root);
        var hub = new Hub(root, settings.ResolveInbox());
        if (args.Length > 0 && args[0] != "--background")
        {
            foreach (var file in args) hub.Enqueue(file);
            return;
        }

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

        void Quit()
        {
            wpfApp.Dispatcher.Invoke(() =>
            {
                window?.PrepareForShutdown();
                window?.Close();
                wpfApp.Shutdown();
            });
        }

        void OpenWindow()
        {
            wpfApp.Dispatcher.BeginInvoke(() =>
            {
                window ??= new RelayWindow(hub, settings, receiverController, Quit);
                window.ShowAndFocus();
            });
        }

        using var tray = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Relay",
            Visible = true
        };
        var menu = new ContextMenuStrip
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
            {
                try { System.Windows.Clipboard.SetText(msg.Text); } catch { }
            }
            MessageDialog.ShowMessage(hub, msg);
        });

        hub.Received += name => wpfApp.Dispatcher.BeginInvoke(() =>
        {
            var fullPath = Path.Combine(hub.Inbox, name);
            if (settings.AutoCopyReceivedText && window == null &&
                name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            {
                try
                {
                    if (new FileInfo(fullPath).Length <= 1024 * 1024)
                        System.Windows.Clipboard.SetText(File.ReadAllText(fullPath));
                }
                catch { }
            }
            if (settings.ShowReceivedImmediately && File.Exists(fullPath))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true }); }
                catch { }
            }
            if (settings.NotificationsEnabled)
            {
                tray.ShowBalloonTip(2500, "Saved to Relay", name, ToolTipIcon.Info);
            }
        });
        tray.BalloonTipClicked += (_, _) => Process.Start(new ProcessStartInfo(hub.Inbox) { UseShellExecute = true });

        var status = menu.Items.Add("Relay");
        status.Enabled = false;
        status.ForeColor = Color.FromArgb(161, 168, 165);
        var pauseItem = new ToolStripMenuItem("Pause receiver");
        pauseItem.Click += (_, _) =>
        {
            if (receiverController.IsRunning) receiverController.Stop();
            else receiverController.Start();
        };

        menu.Opening += (_, _) =>
        {
            status.Text = !receiverController.IsRunning
                ? "Receiver paused"
                : hub.Paired ? $"iPhone paired · {hub.Pending()} pending" : "Ready to pair";
            pauseItem.Text = receiverController.IsRunning ? "Pause receiver" : "Resume receiver";
        };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open Relay", null, (_, _) => OpenWindow());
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

        var stopWake = new CancellationTokenSource();
        new Thread(() =>
        {
            var handles = new WaitHandle[] { wakeSignal, stopWake.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0) OpenWindow();
        }) { IsBackground = true, Name = "Relay wake listener" }.Start();

        if (args.Length == 0)
        {
            wpfApp.Startup += (_, _) =>
            {
                OpenWindow();
                _ = LanFirewall.OfferAccess(automatic: true);
            };
        }

        wpfApp.Run();
        stopWake.Cancel();
        tray.Visible = false;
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
