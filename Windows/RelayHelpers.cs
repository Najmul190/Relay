using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

sealed record NetworkAdapterOption(string Ip, string InterfaceName, string DisplayLabel, bool IsPhysical);

static class RelayHelpers
{
    static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".msc", ".msi", ".msp", ".scr",
        ".pif", ".hta", ".cpl", ".lnk", ".reg", ".inf", ".jar", ".appref-ms"
    };

    static readonly string[] VirtualHints =
    [
        "vethernet", "wsl", "hyper-v", "docker", "virtualbox", "vmware",
        "vbox", "tailscale", "zerotier", "wireguard", "nordlynx", "openvpn",
        "tap-windows", "wintun", "hamachi", "loopback", "bluetooth", "teredo"
    ];

    static readonly Regex ReservedDosName = new(
        @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint SetThreadExecutionState(uint esFlags);

    const uint EsContinuous = 0x80000000;
    const uint EsSystemRequired = 0x00000001;
    static int activeKeepAwakeCount;

    public static void ApplyDarkTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            int captionColor = 0x00100F0E; // #0E0F10 in BGR
            DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
        }
        catch { }
    }

    public static IDisposable AcquireKeepAwake()
    {
        if (Interlocked.Increment(ref activeKeepAwakeCount) == 1)
        {
            try { SetThreadExecutionState(EsContinuous | EsSystemRequired); } catch { }
        }
        return new KeepAwakeLease();
    }

    sealed class KeepAwakeLease : IDisposable
    {
        int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (Interlocked.Decrement(ref activeKeepAwakeCount) == 0)
            {
                try { SetThreadExecutionState(EsContinuous); } catch { }
            }
        }
    }

    public static bool HasDangerousCharacters(string name)
    {
        foreach (var ch in name)
        {
            if (char.IsControl(ch)) return true;
            // Reject Unicode BiDi override/isolate controls that can spoof file extensions (e.g., U+202E)
            if (ch is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u200E' or '\u200F' or '\u061C')
                return true;
        }
        return false;
    }

    public static bool IsValidFileName(string name)
    {
        if (name.Length is 0 or > 180) return false;
        if (HasDangerousCharacters(name)) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (name.TrimEnd(' ', '.') != name) return false;
        if (name is "." or "..") return false;
        if (ReservedDosName.IsMatch(name)) return false;
        return true;
    }

    public static bool IsExecutableExtension(string path) =>
        DangerousExtensions.Contains(Path.GetExtension(path));

    public static bool IsImageExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tiff" or ".tif" or ".ico";

    public static string? ExtractSingleHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.Length is 0 or > 2048 || trimmed.Any(char.IsWhiteSpace)) return null;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(uri.Host))
            return uri.AbsoluteUri;
        return null;
    }

    public static string? TryExtractSingleUrlFromFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > 8192) return null;
            return ExtractSingleHttpUrl(File.ReadAllText(path));
        }
        catch { return null; }
    }

    public static bool TrySetClipboardText(string text, out string? error)
    {
        error = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (COMException ex)
            {
                error = ex.Message;
                Thread.Sleep(25);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        error ??= "Windows clipboard is busy. Try again.";
        return false;
    }

    public static bool TrySetClipboardImage(string imagePath, out string? error)
    {
        error = null;
        try
        {
            var bmp = new BitmapImage();
            using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = fs;
                bmp.EndInit();
                bmp.Freeze();
            }
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetImage(bmp);
                    return true;
                }
                catch (COMException ex)
                {
                    error = ex.Message;
                    Thread.Sleep(25);
                }
            }
            error ??= "Windows clipboard is busy. Try again.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static NetworkAdapterOption[] GetLocalIpv4Adapters()
    {
        try
        {
            var candidates = new List<(NetworkAdapterOption Option, int Score)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(System.Net.IPAddress.Any));

                var combined = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                var isVirtual = VirtualHints.Any(h => combined.Contains(h));
                var isWirelessOrEth = nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet;

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = uni.Address.GetAddressBytes();
                    if (bytes[0] == 127) continue;
                    var isApipa = bytes[0] == 169 && bytes[1] == 254;
                    var isPrivate = bytes[0] == 10 ||
                                    (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                                    (bytes[0] == 192 && bytes[1] == 168);

                    int score = 0;
                    if (!isVirtual) score += 100;
                    if (hasGateway) score += 60;
                    if (isWirelessOrEth) score += 40;
                    if (isPrivate) score += 20;
                    if (isApipa) score -= 80;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 10;

                    var ip = uni.Address.ToString();
                    var label = $"{nic.Name} — {ip}";
                    candidates.Add((new NetworkAdapterOption(ip, nic.Name, label, !isVirtual && !isApipa), score));
                }
            }

            return candidates
                .GroupBy(c => c.Option.Ip)
                .Select(g => g.OrderByDescending(x => x.Score).First())
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Option.InterfaceName, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Option)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }
}
