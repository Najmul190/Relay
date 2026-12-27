using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;
using QRCoder;
using FormsApp = System.Windows.Forms.Application;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if(args.Contains("--test")) { Tests.Run().GetAwaiter().GetResult(); return; }
        ApplicationConfiguration.Initialize();
        try { Start(args); }
        catch(Exception e) { MessageBox.Show(e.Message,"Relay"); }
    }
    static void Start(string[] args)
    {
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Relay");
        var inbox=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","Relay");
        var hub=new Hub(root,inbox);
        if(args.Length>0 && args[0]!="--background")
        {
            foreach(var file in args) hub.Enqueue(file);
            return;
        }
        using var mutex=new Mutex(true,@"Local\RelayDesktop",out var first);
        if(!first) {MessageBox.Show("Relay is running. Open its icon in the system tray.");return;}
        var app=hub.Server();
        app.StartAsync().GetAwaiter().GetResult();
        using var tray=new NotifyIcon {Icon=SystemIcons.Application,Text="Relay",Visible=true};
        var menu=tray.ContextMenuStrip=new ContextMenuStrip();
        void Pair()
        {
            if(hub.Paired) {MessageBox.Show("Your iPhone is paired. Use Forget iPhone to replace it.");return;}
            using var window=new Form {Text="Pair iPhone · Relay",ClientSize=new Size(400,470),StartPosition=FormStartPosition.CenterScreen};
            var addresses=new ComboBox {Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList};
            var picture=new PictureBox {Dock=DockStyle.Fill,SizeMode=PictureBoxSizeMode.Zoom};
            var label=new Label {Text="Choose your local Wi-Fi or Ethernet address.\nScan in Relay on iPhone within 3 minutes.",Height=55,Dock=DockStyle.Bottom,TextAlign=ContentAlignment.MiddleCenter};
            window.Controls.AddRange([picture,addresses,label]);
            addresses.SelectedIndexChanged+=(_,_)=>{
                var json=hub.Invite(addresses.Text);
                using var data=QRCodeGenerator.GenerateQrCode(json,QRCodeGenerator.ECCLevel.M);
                using var code=new PngByteQRCode(data);
                using var stream=new MemoryStream(code.GetGraphic(8));
                using var bitmap=Image.FromStream(stream);
                picture.Image?.Dispose();
                picture.Image=new Bitmap(bitmap);
            };
            foreach(var ip in Dns.GetHostAddresses(Dns.GetHostName()).Where(ip=>ip.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)))
                addresses.Items.Add(ip.ToString());
            if(addresses.Items.Count==0) {MessageBox.Show("Connect to a local network first.");return;}
            addresses.SelectedIndex=0;
            using var timer=new System.Windows.Forms.Timer {Interval=500};
            timer.Tick+=(_,_)=>{if(hub.Paired) window.Close();};
            timer.Start();
            window.ShowDialog();
            hub.Cancel();
            picture.Image?.Dispose();
        }
        void Attempt(Action action)
        {
            try {action();} catch(Exception ex){MessageBox.Show(ex.Message,"Relay");}
        }
        menu.Items.Add("Pair iPhone…",null,(_,_)=>Pair());
        menu.Items.Add("Open received files",null,(_,_)=>Process.Start(new ProcessStartInfo(inbox){UseShellExecute=true}));
        menu.Items.Add("Send files…",null,async (_,_)=>{
            using var dialog=new OpenFileDialog {Multiselect=true};
            if(dialog.ShowDialog()==DialogResult.OK)
                await Task.Run(()=>Attempt(()=>{foreach(var path in dialog.FileNames) hub.Enqueue(path);}));
        });
        menu.Items.Add("Send folder as ZIP…",null,async (_,_)=>{
            using var dialog=new FolderBrowserDialog();
            if(dialog.ShowDialog()==DialogResult.OK)
            {
                var source=dialog.SelectedPath;
                await Task.Run(()=>Attempt(()=>hub.Enqueue(source)));
            }
        });
        menu.Items.Add("Copy latest received text",null,(_,_)=>Attempt(()=>{
            var file=new DirectoryInfo(inbox).GetFiles("*.txt").OrderByDescending(f=>f.LastWriteTimeUtc).FirstOrDefault();
            if(file==null || file.Length>1024*1024) throw new Exception("No recent text file under 1 MB.");
            Clipboard.SetText(File.ReadAllText(file.FullName));
        }));
        menu.Items.Add("Send clipboard text",null,(_,_)=>Attempt(()=>{
            if(!Clipboard.ContainsText()) throw new Exception("Copy text or a link first.");
            var path=Path.Combine(root,"Clipboard.txt");
            File.WriteAllText(path,Clipboard.GetText());
            hub.Enqueue(path,"text");
            File.Delete(path);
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
        menu.Items.Add("Forget iPhone",null,(_,_)=>{
            if(MessageBox.Show("Revoke this iPhone? Pending files will no longer be available.","Relay",MessageBoxButtons.YesNo)==DialogResult.Yes) hub.Forget();
        });
        menu.Items.Add("Quit",null,(_,_)=>FormsApp.Exit());
        tray.DoubleClick+=(_,_)=>Pair();
        if(!hub.Paired && args.Length==0) Pair();
        FormsApp.Run();
        tray.Visible=false;
        app.StopAsync().GetAwaiter().GetResult();
    }
}
