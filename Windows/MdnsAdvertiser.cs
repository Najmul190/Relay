using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

// Lightweight zero-dependency RFC 6762 / 6763 mDNS responder advertising _relay._tcp.local.
// Lets paired iPhones rediscover the PC automatically when its LAN IP changes.
sealed class MdnsAdvertiser : IDisposable
{
    static readonly IPAddress MulticastAddress = IPAddress.Parse("224.0.0.251");
    static readonly IPEndPoint MulticastEndpoint = new(MulticastAddress, 5353);
    const string ServiceType = "_relay._tcp.local";
    const string ServicesEnum = "_services._dns-sd._udp.local";

    readonly string instanceName;
    readonly string hostFqdn;
    readonly string pinPrefix;
    readonly int port;
    readonly CancellationTokenSource cts = new();
    UdpClient? udp;
    Thread? thread;
    bool disposed;

    public MdnsAdvertiser(string certPinHex, int port)
    {
        this.port = port;
        pinPrefix = certPinHex.Length >= 16 ? certPinHex[..16].ToUpperInvariant() : certPinHex.ToUpperInvariant();
        var rawHost = SanitizeLabel(Environment.MachineName);
        hostFqdn = $"{rawHost}.local";
        instanceName = $"{rawHost}-{pinPrefix[..Math.Min(6, pinPrefix.Length)]}.{ServiceType}";

        try
        {
            var client = new UdpClient();
            client.ExclusiveAddressUse = false;
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            client.JoinMulticastGroup(MulticastAddress);
            client.MulticastLoopback = true;
            udp = client;

            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            thread = new Thread(ListenLoop) { IsBackground = true, Name = "Relay mDNS" };
            thread.Start();
            Task.Run(SendStartupBurstAsync);
        }
        catch
        {
            // mDNS is best-effort; manual IP & QR pairing remain unaffected if port 5353 is unavailable.
            udp?.Dispose();
            udp = null;
        }
    }

    static string SanitizeLabel(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-') sb.Append(ch);
            else if (ch == ' ' || ch == '_') sb.Append('-');
        }
        var result = sb.ToString().Trim('-');
        if (result.Length == 0) result = "RelayPC";
        return result.Length > 40 ? result[..40] : result;
    }

    async Task SendStartupBurstAsync()
    {
        try
        {
            Announce(ttl: 120);
            await Task.Delay(1000, cts.Token);
            Announce(ttl: 120);
        }
        catch { }
    }

    void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (!disposed) Announce(ttl: 120);
    }

    void ListenLoop()
    {
        var client = udp;
        if (client == null) return;
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = client.Receive(ref remote);
                if (data.Length < 12) continue;
                var flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2, 2));
                if ((flags & 0x8000) != 0) continue; // Ignore responses (QR=1)

                var qdCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
                int offset = 12;
                bool relevant = false;
                for (int i = 0; i < qdCount && offset < data.Length; i++)
                {
                    var qname = ReadDnsName(data, ref offset);
                    if (offset + 4 > data.Length) break;
                    offset += 4; // QTYPE + QCLASS
                    if (qname.Equals(ServiceType, StringComparison.OrdinalIgnoreCase) ||
                        qname.Equals(ServicesEnum, StringComparison.OrdinalIgnoreCase) ||
                        qname.Equals(instanceName, StringComparison.OrdinalIgnoreCase) ||
                        qname.Equals(hostFqdn, StringComparison.OrdinalIgnoreCase))
                    {
                        relevant = true;
                        break;
                    }
                }
                if (relevant) Announce(ttl: 120);
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (cts.IsCancellationRequested) { break; }
            catch { }
        }
    }

    void Announce(uint ttl)
    {
        var client = udp;
        if (client == null || disposed) return;
        try
        {
            var adapters = RelayHelpers.GetLocalIpv4Adapters();
            var ips = adapters.Where(a => a.IsPhysical).Select(a => IPAddress.Parse(a.Ip)).ToArray();
            if (ips.Length == 0)
                ips = adapters.Select(a => IPAddress.Parse(a.Ip)).Take(4).ToArray();
            if (ips.Length == 0) return;

            var packet = BuildResponsePacket(ips, ttl);
            client.Send(packet, packet.Length, MulticastEndpoint);
        }
        catch { }
    }

    byte[] BuildResponsePacket(IPAddress[] ips, uint ttl)
    {
        using var ms = new MemoryStream(512);
        ushort answerCount = (ushort)(4 + ips.Length);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[0..2], 0);      // ID = 0
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x8400); // QR=1, AA=1
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 0);      // QDCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(header[6..8], answerCount);
        BinaryPrimitives.WriteUInt16BigEndian(header[8..10], 0);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..12], 0);
        ms.Write(header);

        // 1. PTR _services._dns-sd._udp.local -> _relay._tcp.local
        WriteRecord(ms, ServicesEnum, 12, 0x0001, ttl, EncodeDnsName(ServiceType));
        // 2. PTR _relay._tcp.local -> <instance>._relay._tcp.local
        WriteRecord(ms, ServiceType, 12, 0x0001, ttl, EncodeDnsName(instanceName));
        // 3. SRV <instance>._relay._tcp.local -> 0 0 port <host>.local
        using (var srv = new MemoryStream())
        {
            Span<byte> srvHead = stackalloc byte[6];
            BinaryPrimitives.WriteUInt16BigEndian(srvHead[0..2], 0);
            BinaryPrimitives.WriteUInt16BigEndian(srvHead[2..4], 0);
            BinaryPrimitives.WriteUInt16BigEndian(srvHead[4..6], (ushort)port);
            srv.Write(srvHead);
            var hostBytes = EncodeDnsName(hostFqdn);
            srv.Write(hostBytes);
            WriteRecord(ms, instanceName, 33, 0x8001, ttl, srv.ToArray());
        }
        // 4. TXT <instance>._relay._tcp.local -> pin=<prefix>, v=2
        WriteRecord(ms, instanceName, 16, 0x8001, ttl, EncodeTxt($"pin={pinPrefix}", "v=2"));
        // 5. A <host>.local -> IPv4(s)
        foreach (var ip in ips)
            WriteRecord(ms, hostFqdn, 1, 0x8001, ttl, ip.GetAddressBytes());

        return ms.ToArray();
    }

    static void WriteRecord(MemoryStream ms, string name, ushort type, ushort cls, uint ttl, byte[] rdata)
    {
        var encodedName = EncodeDnsName(name);
        ms.Write(encodedName);
        Span<byte> meta = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(meta[0..2], type);
        BinaryPrimitives.WriteUInt16BigEndian(meta[2..4], cls);
        BinaryPrimitives.WriteUInt32BigEndian(meta[4..8], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(meta[8..10], (ushort)rdata.Length);
        ms.Write(meta);
        ms.Write(rdata);
    }

    static byte[] EncodeDnsName(string name)
    {
        using var ms = new MemoryStream();
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)Math.Min(bytes.Length, 63));
            ms.Write(bytes, 0, Math.Min(bytes.Length, 63));
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    static byte[] EncodeTxt(params string[] entries)
    {
        using var ms = new MemoryStream();
        foreach (var entry in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(entry);
            ms.WriteByte((byte)Math.Min(bytes.Length, 255));
            ms.Write(bytes, 0, Math.Min(bytes.Length, 255));
        }
        return ms.ToArray();
    }

    static string ReadDnsName(byte[] data, ref int offset)
    {
        var labels = new List<string>();
        int pos = offset;
        bool jumped = false;
        int guard = 0;
        while (pos < data.Length && guard++ < 64)
        {
            byte len = data[pos];
            if (len == 0)
            {
                if (!jumped) offset = pos + 1;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= data.Length) break;
                if (!jumped) offset = pos + 2;
                pos = ((len & 0x3F) << 8) | data[pos + 1];
                jumped = true;
                continue;
            }
            pos++;
            if (pos + len > data.Length) break;
            labels.Add(Encoding.UTF8.GetString(data, pos, len));
            pos += len;
            if (!jumped) offset = pos;
        }
        return string.Join('.', labels);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        try { Announce(ttl: 0); } catch { } // Goodbye packet
        cts.Cancel();
        try { udp?.Dispose(); } catch { }
        cts.Dispose();
    }
}
