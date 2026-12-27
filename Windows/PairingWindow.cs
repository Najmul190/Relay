using System.Drawing.Drawing2D;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using QRCoder;

sealed class PairingWindow : Form
{
    internal sealed record Address(IPAddress Ip, string Adapter, bool HasGateway)
    {
        public override string ToString() => $"{Adapter} · {Ip}";
    }

    sealed class QrPreview : Control
    {
        Bitmap? image;
        public bool HasImage => image != null;

        public QrPreview()
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(0, 10, 0, 10);
            AccessibleName = "Pairing QR code";
            AccessibleRole = AccessibleRole.Graphic;
            TabStop = false;
            DoubleBuffered = true;
        }

        public void SetImage(Bitmap? next)
        {
            image?.Dispose();
            image = next;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (image == null) return;
            int scale = Math.Min(ClientSize.Width / image.Width, ClientSize.Height / image.Height);
            if (scale < 1) return;
            int width = image.Width * scale, height = image.Height * scale;
            var rect = new Rectangle((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            e.Graphics.DrawImage(image, rect);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                image?.Dispose();
                image = null;
            }
            base.Dispose(disposing);
        }
    }

    readonly Hub hub;
    readonly ComboBox addresses = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Windows network address" };
    readonly QrPreview picture = new();
    readonly Label status = new() { AutoSize = true, AccessibleName = "Pairing code expiration" };
    readonly Button renew = new() { Text = "Get a &new code", AutoSize = true };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    readonly Font headingFont;
    DateTime expiresAt;
    bool issued;

    internal bool HasCode => picture.HasImage;

    public static void Open(Hub hub, IWin32Window? owner = null)
    {
        var options = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter =>
            {
                var properties = adapter.GetIPProperties();
                bool hasGateway = properties.GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any));
                return properties.UnicastAddresses.Select(entry => new Address(entry.Address, adapter.Name, hasGateway));
            })
            .Where(option => Hub.IsLocalAddress(option.Ip) && !IPAddress.IsLoopback(option.Ip))
            .OrderByDescending(option => option.HasGateway)
            .ThenBy(option => option.Adapter)
            .ToArray();
        if (options.Length == 0)
        {
            MessageBox.Show(owner, "Connect to a private Wi-Fi or Ethernet network first.", "Pair iPhone");
            return;
        }
        using var window = new PairingWindow(hub, options);
        window.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
        window.Prepare();
        window.ShowDialog(owner);
    }

    internal PairingWindow(Hub hub, Address[] options)
    {
        this.hub = hub;
        Text = "Pair iPhone · Relay";
        ClientSize = new Size(450, 510);
        MinimumSize = new Size(360, 410);
        AutoScaleMode = AutoScaleMode.Dpi;
        MaximizeBox = false;
        ShowInTaskbar = false;

        headingFont = new Font(Font.FontFamily, 18, FontStyle.Bold);
        var heading = new Label { Text = "Pair iPhone", Font = headingFont, AutoSize = true };
        var instructions = new Label { Text = "On your iPhone, open Relay and tap Scan QR code.", AutoSize = true, MaximumSize = new Size(390, 0) };
        var addressLabel = new Label { Text = "&Windows network address", AutoSize = true, Margin = new Padding(3, 10, 3, 0) };
        var close = new Button { Text = "&Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        actions.Controls.AddRange([renew, close]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(22) };
        for (int row = 0; row < 7; row++)
            layout.RowStyles.Add(row == 4 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(instructions, 0, 1);
        layout.Controls.Add(addressLabel, 0, 2);
        layout.Controls.Add(addresses, 0, 3);
        layout.Controls.Add(picture, 0, 4);
        layout.Controls.Add(status, 0, 5);
        layout.Controls.Add(actions, 0, 6);
        Controls.Add(layout);

        addresses.Items.AddRange(options);
        addresses.SelectedIndexChanged += (_, _) => GenerateCode();
        renew.Click += (_, _) => GenerateCode();
        CancelButton = close;
        Shown += (_, _) => { RelayTheme.Apply(this, RelayTheme.Current(), heading, renew); ActiveControl = addresses; };
        Activated += (_, _) => RelayTheme.Apply(this, RelayTheme.Current(), heading, renew);
        timer.Tick += (_, _) => UpdateExpiry();
    }

    internal void Prepare() => addresses.SelectedIndex = 0;

    void GenerateCode()
    {
        if (addresses.SelectedItem is not Address selected) return;
        issued = true;
        var json = hub.Invite(selected.Ip.ToString());
        expiresAt = DateTime.UtcNow + Hub.InviteLifetime;
        using var data = QRCodeGenerator.GenerateQrCode(json, QRCodeGenerator.ECCLevel.M);
        using var code = new PngByteQRCode(data);
        using var stream = new MemoryStream(code.GetGraphic(1));
        using var bitmap = Image.FromStream(stream);
        picture.SetImage(new Bitmap(bitmap));
        UpdateExpiry();
        timer.Start();
    }

    void UpdateExpiry()
    {
        if (hub.InviteAccepted) { Close(); return; }
        var remaining = expiresAt - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            timer.Stop();
            status.Text = "Code expired. Get a new code to continue.";
            picture.SetImage(null);
        }
        else status.Text = $"Code expires in {remaining.Minutes}:{remaining.Seconds:00}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            timer.Dispose();
            if (issued) hub.Cancel();
            headingFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
