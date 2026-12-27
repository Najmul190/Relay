using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

record Item(Guid Id, string Name, long Size, string Kind, string? Sha256 = null);
record QueuedEntry(Guid Id, string Name, long Size, string Kind, Guid DeviceId, string DeviceName, string? Sha256 = null);
record DeviceRecord(Guid Id, string Name, string KeyDigest, DateTime PairedUtc, DateTime LastSeenUtc);
record ReceivedMessage(Guid Id, string Text, DateTime ReceivedUtc, string? SavedPath = null, string? FromDevice = null);
record ReceivedFileRecord(string FullPath, string Name, DateTime ReceivedUtc, string? LinkUrl = null, string? FromDevice = null);
record TransferProgress(string Direction, string FileName, long TransferredBytes, long TotalBytes, double BytesPerSecond, bool Done);
record StorageStats(long QueueBytes, int QueueCount, long StagingBytes, int StagingCount);

class Hub
{
    public const int Port = 48731;
    public const long MaxInlineTextBytes = 8192;
    const int MaxUploadChunkBytes = 8 * 1024 * 1024;
    const int MaxPairFailuresPerMinute = 10;
    const int MaxFailuresPerTicket = 5;

    record UploadMeta(string Name, long Size, string Kind);

    public readonly string Root, Queue;
    public string Inbox { get; private set; }
    readonly string legacyTrust, devicesFile, messagesFile, receivedFile;
    public event Action<string>? Received;
    public event Action<ReceivedMessage>? MessageReceived;
    public event Action? StateChanged;
    public event Action<TransferProgress>? TransferProgressChanged;

    readonly object gate = new();
    readonly SemaphoreSlim writer = new(1);
    readonly Lazy<X509Certificate2> identity;
    readonly List<DeviceRecord> devices = [];
    readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<string>>> sseChannels = new();
    readonly Queue<DateTime> pairFailures = new();

    public X509Certificate2 Certificate => identity.Value;
    string? ticket;
    DateTime expiry;
    int ticketFailures;

    public bool Paired { get { lock (gate) return devices.Count > 0; } }

    public Hub(string root, string inbox)
    {
        Root = Directory.CreateDirectory(root).FullName;
        Inbox = Directory.CreateDirectory(inbox).FullName;
        Queue = Directory.CreateDirectory(Path.Combine(root, "queue")).FullName;
        legacyTrust = Path.Combine(root, "phone");
        devicesFile = Path.Combine(root, "devices.json");
        messagesFile = Path.Combine(root, "messages.json");
        receivedFile = Path.Combine(root, "received.json");
        identity = new Lazy<X509Certificate2>(() => OpenIdentity(Root));
        LoadDevicesLocked();
        PruneStaleFiles();
    }

    #region DPAPI Identity Protection

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr hMem);

    const int CryptProtectUiForbidden = 0x1;

    static byte[]? ProtectBytes(byte[] plain)
    {
        var input = new DataBlob { cbData = plain.Length, pbData = Marshal.AllocHGlobal(plain.Length) };
        try
        {
            Marshal.Copy(plain, 0, input.pbData, plain.Length);
            if (!CryptProtectData(ref input, "Relay TLS Identity", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                return null;
            try
            {
                var encrypted = new byte[output.cbData];
                Marshal.Copy(output.pbData, encrypted, 0, output.cbData);
                return encrypted;
            }
            finally { LocalFree(output.pbData); }
        }
        finally { Marshal.FreeHGlobal(input.pbData); }
    }

    static byte[]? UnprotectBytes(byte[] encrypted)
    {
        var input = new DataBlob { cbData = encrypted.Length, pbData = Marshal.AllocHGlobal(encrypted.Length) };
        try
        {
            Marshal.Copy(encrypted, 0, input.pbData, encrypted.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var output))
                return null;
            try
            {
                var plain = new byte[output.cbData];
                Marshal.Copy(output.pbData, plain, 0, output.cbData);
                return plain;
            }
            finally { LocalFree(output.pbData); }
        }
        finally { Marshal.FreeHGlobal(input.pbData); }
    }

    static X509Certificate2 OpenIdentity(string root)
    {
        var dpapiPath = Path.Combine(root, "identity.pfx.dpapi");
        var legacyPath = Path.Combine(root, "identity.pfx");

        X509Certificate2? loaded = null;
        if (File.Exists(dpapiPath))
        {
            try
            {
                var plain = UnprotectBytes(File.ReadAllBytes(dpapiPath));
                if (plain != null)
                    loaded = new X509Certificate2(plain);
            }
            catch { }
        }
        else if (File.Exists(legacyPath))
        {
            try
            {
                var raw = File.ReadAllBytes(legacyPath);
                loaded = new X509Certificate2(raw);
                var encrypted = ProtectBytes(raw);
                if (encrypted != null)
                {
                    var tmp = dpapiPath + ".tmp";
                    File.WriteAllBytes(tmp, encrypted);
                    File.Move(tmp, dpapiPath, true);
                    try { File.Delete(legacyPath); } catch { }
                }
            }
            catch { }
        }

        if (loaded != null && loaded.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(30))
            return loaded;

        loaded?.Dispose();
        using var key = RSA.Create(3072);
        var req = new CertificateRequest("CN=Relay", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        var pfxBytes = cert.Export(X509ContentType.Pfx);
        var protectedPfx = ProtectBytes(pfxBytes);
        if (protectedPfx != null)
        {
            var tmp = dpapiPath + ".tmp";
            File.WriteAllBytes(tmp, protectedPfx);
            File.Move(tmp, dpapiPath, true);
            try { if (File.Exists(legacyPath)) File.Delete(legacyPath); } catch { }
        }
        else
        {
            File.WriteAllBytes(legacyPath, pfxBytes);
        }
        return new X509Certificate2(pfxBytes);
    }

    #endregion

    void LoadDevicesLocked()
    {
        devices.Clear();
        if (File.Exists(devicesFile))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<DeviceRecord[]>(File.ReadAllText(devicesFile));
                if (loaded != null) devices.AddRange(loaded);
            }
            catch { }
        }

        if (devices.Count == 0 && File.Exists(legacyTrust))
        {
            try
            {
                var digest = File.ReadAllText(legacyTrust).Trim();
                if (!string.IsNullOrEmpty(digest))
                {
                    var created = File.GetCreationTimeUtc(legacyTrust);
                    devices.Add(new DeviceRecord(Guid.NewGuid(), "iPhone", digest, created, DateTime.UtcNow));
                    SaveDevicesLocked();
                    try { File.Delete(legacyTrust); } catch { }
                }
            }
            catch { }
        }
    }

    void SaveDevicesLocked()
    {
        var tmp = devicesFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(devices, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, devicesFile, true);
    }

    static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    DeviceRecord? FindDeviceByDigestLocked(string digest)
    {
        DeviceRecord? match = null;
        foreach (var d in devices)
        {
            if (FixedTimeEquals(d.KeyDigest, digest)) match = d;
        }
        return match;
    }

    public DeviceRecord[] ListDevices()
    {
        lock (gate) return devices.ToArray();
    }

    public string Invite(string host)
    {
        lock (gate)
        {
            ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            expiry = DateTime.UtcNow.AddMinutes(3);
            ticketFailures = 0;
            return JsonSerializer.Serialize(new { host, pin = Certificate.GetCertHashString(HashAlgorithmName.SHA256), ticket });
        }
    }

    public void Cancel() { lock (gate) { ticket = null; ticketFailures = 0; } }

    public void Forget()
    {
        string[] digests;
        lock (gate)
        {
            ticket = null;
            ticketFailures = 0;
            digests = devices.Select(d => d.KeyDigest).ToArray();
            devices.Clear();
            SaveDevicesLocked();
            try { if (File.Exists(legacyTrust)) File.Delete(legacyTrust); } catch { }
        }
        foreach (var d in digests) CleanupOwnerArtifacts(d);
        StateChanged?.Invoke();
    }

    public bool ForgetDevice(Guid deviceId)
    {
        string? digest = null;
        lock (gate)
        {
            var idx = devices.FindIndex(d => d.Id == deviceId);
            if (idx < 0) return false;
            digest = devices[idx].KeyDigest;
            devices.RemoveAt(idx);
            SaveDevicesLocked();
        }
        if (digest != null) CleanupOwnerArtifacts(digest);
        StateChanged?.Invoke();
        return true;
    }

    void CleanupOwnerArtifacts(string ownerDigest)
    {
        try
        {
            foreach (var meta in Directory.EnumerateFiles(Queue, "*." + ownerDigest + ".json").ToArray())
            {
                var dataPath = meta[..^(ownerDigest.Length + 6)];
                try { File.Delete(meta); } catch { }
                try { if (File.Exists(dataPath)) File.Delete(dataPath); } catch { }
            }
        }
        catch { }

        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, ownerDigest + ".*").ToArray())
            {
                if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".done", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }

        if (sseChannels.TryRemove(ownerDigest, out var subs))
        {
            foreach (var ch in subs.Values) ch.Writer.TryComplete();
        }
    }

    public int PruneStaleFiles()
    {
        int removed = 0;
        HashSet<string> activeDigests;
        lock (gate) activeDigests = devices.Select(d => d.KeyDigest).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var now = DateTime.UtcNow;
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root))
            {
                var name = Path.GetFileName(file);
                var dot = name.IndexOf('.');
                if (dot <= 0) continue;
                var owner = name[..dot];
                if (file.EndsWith(".done", StringComparison.OrdinalIgnoreCase))
                {
                    if (!activeDigests.Contains(owner) || now - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(24))
                    {
                        try { File.Delete(file); removed++; } catch { }
                    }
                }
                else if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                         file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    if (!activeDigests.Contains(owner) || now - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(7))
                    {
                        try { File.Delete(file); removed++; } catch { }
                    }
                }
            }
        }
        catch { }

        try
        {
            var referencedData = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var meta in Directory.EnumerateFiles(Queue, "*.json").ToArray())
            {
                var fileName = Path.GetFileName(meta);
                var parts = fileName.Split('.');
                if (parts.Length == 3 && activeDigests.Contains(parts[1]))
                {
                    referencedData.Add(parts[0]);
                }
                else
                {
                    try { File.Delete(meta); removed++; } catch { }
                }
            }
            foreach (var f in Directory.EnumerateFiles(Queue).ToArray())
            {
                if (f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!referencedData.Contains(Path.GetFileName(f)))
                {
                    try { File.Delete(f); removed++; } catch { }
                }
            }
        }
        catch { }
        return removed;
    }

    public StorageStats GetStorageStats()
    {
        long queueBytes = 0, stagingBytes = 0;
        int queueCount = 0, stagingCount = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(Queue))
            {
                var fi = new FileInfo(f);
                if (!fi.Exists) continue;
                queueBytes += fi.Length;
                if (f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) queueCount++;
            }
        }
        catch { }
        try
        {
            foreach (var f in Directory.EnumerateFiles(Root))
            {
                if (f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".done", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    var fi = new FileInfo(f);
                    if (!fi.Exists) continue;
                    stagingBytes += fi.Length;
                    stagingCount++;
                }
            }
        }
        catch { }
        return new StorageStats(queueBytes, queueCount, stagingBytes, stagingCount);
    }

    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public int Pending(Guid? deviceId = null)
    {
        DeviceRecord[] targets;
        lock (gate) targets = deviceId == null ? devices.ToArray() : devices.Where(d => d.Id == deviceId).ToArray();
        int total = 0;
        foreach (var d in targets)
            total += Directory.EnumerateFiles(Queue, "*." + d.KeyDigest + ".json").Count();
        return total;
    }

    public Item[] ListPending() => ListPendingEntries().Select(e => new Item(e.Id, e.Name, e.Size, e.Kind, e.Sha256)).ToArray();

    public QueuedEntry[] ListPendingEntries(Guid? deviceId = null)
    {
        DeviceRecord[] targets;
        lock (gate) targets = deviceId == null ? devices.ToArray() : devices.Where(d => d.Id == deviceId).ToArray();
        if (targets.Length == 0) return [];

        var results = new List<(DateTime Created, QueuedEntry Entry)>();
        foreach (var device in targets)
        {
            foreach (var meta in Directory.EnumerateFiles(Queue, "*." + device.KeyDigest + ".json"))
            {
                try
                {
                    var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(meta));
                    if (item != null)
                        results.Add((File.GetCreationTimeUtc(meta), new QueuedEntry(item.Id, item.Name, item.Size, item.Kind, device.Id, device.Name, item.Sha256)));
                }
                catch { }
            }
        }
        return results.OrderByDescending(r => r.Created).Select(r => r.Entry).ToArray();
    }

    public void SetInbox(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Inside(full, Root) || Inside(Root, full))
            throw new InvalidOperationException("Choose an output folder separate from Relay's app data.");
        var created = Directory.CreateDirectory(full).FullName;
        lock (gate) Inbox = created;
        StateChanged?.Invoke();
    }

    public int ClearPending(Guid? deviceId = null)
    {
        int removed = 0;
        DeviceRecord[] targets;
        lock (gate) targets = deviceId == null ? devices.ToArray() : devices.Where(d => d.Id == deviceId).ToArray();

        foreach (var d in targets)
        {
            foreach (var meta in Directory.EnumerateFiles(Queue, "*." + d.KeyDigest + ".json").ToArray())
            {
                var dataPath = meta[..^(d.KeyDigest.Length + 6)];
                try { File.Delete(meta); removed++; } catch { }
                try { if (File.Exists(dataPath)) File.Delete(dataPath); } catch { }
            }
        }
        if (removed > 0) StateChanged?.Invoke();
        return removed;
    }

    public ReceivedMessage[] ListMessages()
    {
        lock (gate)
        {
            if (!File.Exists(messagesFile)) return [];
            try { return JsonSerializer.Deserialize<ReceivedMessage[]>(File.ReadAllText(messagesFile)) ?? []; }
            catch { return []; }
        }
    }

    void SaveMessagesLocked(List<ReceivedMessage> list)
    {
        var tmp = messagesFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list.Take(30).ToArray()));
        File.Move(tmp, messagesFile, true);
    }

    public string SaveMessageAsText(Guid id)
    {
        ReceivedMessage? target;
        string inboxCopy;
        lock (gate)
        {
            target = ListMessages().FirstOrDefault(m => m.Id == id);
            inboxCopy = Inbox;
        }
        if (target == null) throw new InvalidOperationException("Message not found.");
        if (!string.IsNullOrEmpty(target.SavedPath) && File.Exists(target.SavedPath))
            return target.SavedPath;

        var baseName = $"Message-{target.ReceivedUtc.ToLocalTime():yyyyMMdd-HHmmss}.txt";
        var dest = Path.Combine(inboxCopy, baseName);
        for (int i = 2; File.Exists(dest) || Directory.Exists(dest); i++)
            dest = Path.Combine(inboxCopy, $"{Path.GetFileNameWithoutExtension(baseName)} ({i}).txt");
        File.WriteAllText(dest, target.Text, Encoding.UTF8);
        var linkUrl = RelayHelpers.ExtractSingleHttpUrl(target.Text);

        lock (gate)
        {
            var list = ListMessages().Select(m => m.Id == id ? m with { SavedPath = dest } : m).ToList();
            SaveMessagesLocked(list);
            TrackReceivedLocked(dest, linkUrl, target.FromDevice);
        }
        StateChanged?.Invoke();
        return dest;
    }

    public ReceivedFileRecord[] ListReceived()
    {
        lock (gate)
        {
            if (!File.Exists(receivedFile)) return [];
            try
            {
                var items = JsonSerializer.Deserialize<ReceivedFileRecord[]>(File.ReadAllText(receivedFile)) ?? [];
                return items.Where(r => File.Exists(r.FullPath)).ToArray();
            }
            catch { return []; }
        }
    }

    void TrackReceivedLocked(string fullPath, string? linkUrl = null, string? fromDevice = null)
    {
        ReceivedFileRecord[] existing = [];
        if (File.Exists(receivedFile))
        {
            try { existing = JsonSerializer.Deserialize<ReceivedFileRecord[]>(File.ReadAllText(receivedFile)) ?? []; }
            catch { existing = []; }
        }
        var updated = existing
            .Where(r => !string.Equals(r.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            .Prepend(new ReceivedFileRecord(fullPath, Path.GetFileName(fullPath), DateTime.UtcNow, linkUrl, fromDevice))
            .Take(100)
            .ToArray();
        var tmp = receivedFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(updated));
        File.Move(tmp, receivedFile, true);
    }

    public void UntrackReceived(string fullPath)
    {
        lock (gate)
        {
            if (!File.Exists(receivedFile)) return;
            try
            {
                var existing = JsonSerializer.Deserialize<ReceivedFileRecord[]>(File.ReadAllText(receivedFile)) ?? [];
                var updated = existing.Where(r => !string.Equals(r.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)).ToArray();
                var tmp = receivedFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(updated));
                File.Move(tmp, receivedFile, true);
            }
            catch { }
        }
        StateChanged?.Invoke();
    }

    public void DeleteMessage(Guid id)
    {
        lock (gate)
        {
            var list = ListMessages().Where(m => m.Id != id).ToList();
            SaveMessagesLocked(list);
        }
        StateChanged?.Invoke();
    }

    public bool RemovePending(Guid id)
    {
        bool removed = false;
        DeviceRecord[] targets;
        lock (gate) targets = devices.ToArray();

        var path = Path.Combine(Queue, id.ToString());
        foreach (var d in targets)
        {
            var meta = path + "." + d.KeyDigest + ".json";
            if (File.Exists(meta))
            {
                try { File.Delete(meta); removed = true; } catch { }
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
        if (removed) StateChanged?.Invoke();
        return removed;
    }

    public void Enqueue(string source, string kind = "file", Guid? targetDeviceId = null, CancellationToken cancellationToken = default)
    {
        DeviceRecord[] targets;
        lock (gate)
        {
            if (devices.Count == 0) throw new InvalidOperationException("Pair your phone first.");
            targets = targetDeviceId == null
                ? devices.ToArray()
                : devices.Where(d => d.Id == targetDeviceId).ToArray();
            if (targets.Length == 0) throw new InvalidOperationException("The selected device is no longer paired.");
        }

        // Stage once per target device so independent deletes never break other devices.
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnqueueForOwner(source, kind, target.KeyDigest, cancellationToken);
        }
        StateChanged?.Invoke();
    }

    void EnqueueForOwner(string source, string kind, string owner, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var dst = Path.Combine(Queue, id.ToString());
        try
        {
            string displayName;
            string sha256;
            long size;
            if (Directory.Exists(source))
            {
                source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
                if (Inside(source, Root) || Inside(Root, source))
                    throw new InvalidOperationException("Select a folder separate from Relay's app data.");
                using (var archive = System.IO.Compression.ZipFile.Open(dst, System.IO.Compression.ZipArchiveMode.Create))
                    AddFolder(archive, new DirectoryInfo(source), "", ct);
                displayName = Path.GetFileName(source) + ".zip";
                size = new FileInfo(dst).Length;
                sha256 = ComputeFileSha256(dst, ct);
            }
            else
            {
                var fullSource = Path.GetFullPath(source);
                if (Inside(Root, fullSource)) throw new InvalidOperationException("Relay app data is private.");
                var fi = new FileInfo(fullSource);
                if (!fi.Exists) throw new FileNotFoundException("File not found.", fullSource);
                EnsureFreeSpace(Queue, fi.Length);
                displayName = fi.Name;
                sha256 = CopyAndHashFile(fullSource, dst, ct);
                size = fi.Length;
            }

            var item = new Item(id, displayName, size, kind, sha256);
            File.WriteAllText(dst + ".tmp", JsonSerializer.Serialize(item));
            lock (gate)
            {
                if (FindDeviceByDigestLocked(owner) == null)
                    throw new InvalidOperationException("The paired device changed.");
                File.Move(dst + ".tmp", dst + "." + owner + ".json");
            }
            NotifySse(owner, "queue");
        }
        catch
        {
            try { if (File.Exists(dst + ".tmp")) File.Delete(dst + ".tmp"); } catch { }
            try { if (File.Exists(dst)) File.Delete(dst); } catch { }
            throw;
        }
    }

    static string CopyAndHashFile(string src, string dst, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024);
        using var output = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            hasher.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    static string ComputeFileSha256(string path, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hasher.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    static void EnsureFreeSpace(string directoryPath, long neededBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < neededBytes + 32L * 1024 * 1024)
                throw new IOException($"Not enough free disk space on {drive.Name}.");
        }
        catch (IOException) { throw; }
        catch { }
    }

    static bool Inside(string parent, string path)
    {
        var relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar);
    }

    static void AddFolder(System.IO.Compression.ZipArchive archive, DirectoryInfo folder, string prefix, CancellationToken ct)
    {
        // Block true symlinks/junctions (LinkTarget != null) while allowing OneDrive cloud placeholders.
        if (folder.LinkTarget != null)
            throw new IOException($"Cannot archive linked folder {folder.Name}.");
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.LinkTarget != null)
                throw new IOException($"Cannot archive linked item {entry.Name}.");
            var name = prefix + entry.Name;
            if (entry is DirectoryInfo sub)
            {
                archive.CreateEntry(name + "/");
                AddFolder(archive, sub, name + "/", ct);
            }
            else
            {
                System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive, entry.FullName, name,
                    System.IO.Compression.CompressionLevel.Fastest);
            }
        }
    }

    void NotifySse(string owner, string eventType)
    {
        if (sseChannels.TryGetValue(owner, out var subs))
        {
            foreach (var ch in subs.Values)
                ch.Writer.TryWrite(eventType);
        }
    }

    public WebApplication Server(System.Net.Sockets.Socket listener)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.UseSockets(options =>
        {
            options.IOQueueCount = 1;
            options.CreateBoundListenSocket = _ => listener;
        });
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxConcurrentConnections = 24;
            k.Limits.MaxRequestBodySize = MaxUploadChunkBytes;
            k.Listen((System.Net.IPEndPoint)listener.LocalEndPoint!, listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = Certificate;
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            }));
        });
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            var remote = ctx.Connection.RemoteIpAddress;
            if (remote?.IsIPv4MappedToIPv6 == true) remote = remote.MapToIPv4();
            var ip = remote?.GetAddressBytes();
            if (ip is not ([10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _] or [127, _, _, _]))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            if (ctx.Request.Path != "/pair")
            {
                var header = ctx.Request.Headers.Authorization.ToString();
                var owner = Digest(header.Length == 71 && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "");
                DeviceRecord? matched;
                lock (gate)
                {
                    matched = FindDeviceByDigestLocked(owner);
                    if (matched != null && DateTime.UtcNow - matched.LastSeenUtc > TimeSpan.FromMinutes(1))
                    {
                        var idx = devices.FindIndex(d => d.Id == matched.Id);
                        if (idx >= 0)
                        {
                            devices[idx] = matched with { LastSeenUtc = DateTime.UtcNow };
                            SaveDevicesLocked();
                        }
                    }
                }
                if (matched == null) { ctx.Response.StatusCode = 401; return; }
                ctx.Items["owner"] = owner;
                ctx.Items["deviceName"] = matched.Name;
            }
            await next();
        });

        app.MapPost("/pair", (HttpRequest r) =>
        {
            lock (gate)
            {
                var now = DateTime.UtcNow;
                while (pairFailures.Count > 0 && now - pairFailures.Peek() > TimeSpan.FromMinutes(1))
                    pairFailures.Dequeue();
                if (pairFailures.Count >= MaxPairFailuresPerMinute)
                    return Results.StatusCode(429);

                var key = r.Headers["X-Key"].ToString();
                var providedTicket = r.Headers["X-Ticket"].ToString();
                if (ticket == null || now >= expiry ||
                    !FixedTimeEquals(providedTicket, ticket) ||
                    !Regex.IsMatch(key, @"\A[0-9A-Fa-f]{64}\z"))
                {
                    pairFailures.Enqueue(now);
                    ticketFailures++;
                    if (ticketFailures >= MaxFailuresPerTicket)
                    {
                        ticket = null;
                        ticketFailures = 0;
                    }
                    return Results.Unauthorized();
                }

                var rawName = r.Headers["X-Device-Name"].ToString().Trim();
                if (string.IsNullOrEmpty(rawName) || RelayHelpers.HasDangerousCharacters(rawName))
                    rawName = "iPhone";
                if (rawName.Length > 48) rawName = rawName[..48];

                var digest = Digest(key);
                if (FindDeviceByDigestLocked(digest) == null)
                {
                    devices.Add(new DeviceRecord(Guid.NewGuid(), rawName, digest, now, now));
                    SaveDevicesLocked();
                }
                ticket = null;
                ticketFailures = 0;
            }
            StateChanged?.Invoke();
            return Results.Ok();
        });

        app.MapGet("/health", () => Results.Text("ok"));

        app.MapGet("/events", async (HttpContext c, IHostApplicationLifetime lifetime) =>
        {
            using var stopLinked = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, lifetime.ApplicationStopping);
            var ct = stopLinked.Token;
            var owner = c.Items["owner"]!.ToString()!;
            c.Response.Headers.ContentType = "text/event-stream";
            c.Response.Headers.CacheControl = "no-cache";
            await c.Response.WriteAsync(": connected\n\n", ct);
            await c.Response.Body.FlushAsync(ct);

            var subId = Guid.NewGuid();
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest });
            var ownerSubs = sseChannels.GetOrAdd(owner, _ => new ConcurrentDictionary<Guid, Channel<string>>());
            ownerSubs[subId] = channel;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var pingTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pingTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                    try
                    {
                        if (await channel.Reader.WaitToReadAsync(pingTimeout.Token))
                        {
                            while (channel.Reader.TryRead(out var evt))
                            {
                                await c.Response.WriteAsync($"event: {evt}\ndata: refresh\n\n", ct);
                                await c.Response.Body.FlushAsync(ct);
                            }
                        }
                        else break;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await c.Response.WriteAsync(": ping\n\n", ct);
                        await c.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (sseChannels.TryGetValue(owner, out var map)) map.TryRemove(subId, out _);
            }
        });

        app.MapGet("/queue", (HttpContext c) =>
        {
            var owner = c.Items["owner"]!.ToString()!;
            var items = new List<(DateTime Created, Item Item)>();
            foreach (var f in Directory.EnumerateFiles(Queue, "*." + owner + ".json"))
            {
                try
                {
                    var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(f));
                    if (item != null) items.Add((File.GetCreationTimeUtc(f), item));
                }
                catch { }
            }
            return items.OrderBy(i => i.Created).Select(i => i.Item).ToArray();
        });

        app.MapGet("/queue/{id:guid}", (Guid id, HttpContext c) =>
        {
            var owner = c.Items["owner"]!.ToString()!;
            var path = Path.Combine(Queue, id.ToString());
            var meta = path + "." + owner + ".json";
            if (!File.Exists(meta) || !File.Exists(path)) return Results.NotFound();
            return Results.File(path, "application/octet-stream", enableRangeProcessing: true);
        });

        app.MapDelete("/queue/{id:guid}", (Guid id, HttpContext c) =>
        {
            var owner = c.Items["owner"]!.ToString()!;
            var path = Path.Combine(Queue, id.ToString());
            var meta = path + "." + owner + ".json";
            if (File.Exists(meta))
            {
                try { File.Delete(meta); } catch { }
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                StateChanged?.Invoke();
            }
            return Results.Ok();
        });

        app.MapGet("/upload/{id:guid}", (Guid id, HttpContext c) =>
        {
            var path = Path.Combine(Root, c.Items["owner"] + "." + id);
            return Results.Text(File.Exists(path + ".done") ? "done" : File.Exists(path + ".part") ? new FileInfo(path + ".part").Length.ToString() : "0");
        });

        app.MapPut("/upload/{id:guid}", Upload);
        return app;
    }

    async Task<IResult> Upload(Guid id, long offset, long size, string name, string? kind, HttpRequest request)
    {
        if (!RelayHelpers.IsValidFileName(name) || size < 0 || offset < 0 || offset > size ||
            request.ContentLength is not long length || length > MaxUploadChunkBytes || length > size - offset)
            return Results.BadRequest();

        var normalizedKind = string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase) ? "text" : "file";
        var owner = request.HttpContext.Items["owner"]!.ToString()!;
        var deviceName = request.HttpContext.Items["deviceName"]?.ToString() ?? "iPhone";
        var path = Path.Combine(Root, owner + "." + id);
        var partPath = path + ".part";
        var metaPath = path + ".meta";
        var donePath = path + ".done";

        using var keepAwake = RelayHelpers.AcquireKeepAwake();
        await writer.WaitAsync(request.HttpContext.RequestAborted);
        try
        {
            if (File.Exists(donePath)) return Results.Ok();

            if (File.Exists(metaPath))
            {
                try
                {
                    var existingMeta = JsonSerializer.Deserialize<UploadMeta>(File.ReadAllText(metaPath));
                    if (existingMeta == null || existingMeta.Size != size ||
                        !string.Equals(existingMeta.Name, name, StringComparison.Ordinal) ||
                        !string.Equals(existingMeta.Kind, normalizedKind, StringComparison.Ordinal))
                        return Results.Conflict();
                }
                catch { return Results.Conflict(); }
            }
            else if (offset == 0)
            {
                try { EnsureFreeSpace(Root, size); }
                catch (IOException) { return Results.StatusCode(507); }
                File.WriteAllText(metaPath, JsonSerializer.Serialize(new UploadMeta(name, size, normalizedKind)));
            }
            else if (!File.Exists(partPath))
            {
                return Results.Conflict();
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await using (var file = File.Open(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                if (file.Length != offset) return Results.Conflict();
                file.Position = offset;
                await request.Body.CopyToAsync(file, request.HttpContext.RequestAborted);
                var currentLen = file.Length;
                var speed = sw.Elapsed.TotalSeconds > 0.001 ? length / sw.Elapsed.TotalSeconds : 0;
                TransferProgressChanged?.Invoke(new TransferProgress("in", name, currentLen, size, speed, currentLen == size));
                if (currentLen != size) return Results.Ok();
            }

            // Optional end-to-end SHA-256 verification when client supplies X-SHA256 on final chunk.
            var expectedSha = request.Headers["X-SHA256"].ToString().Trim().ToUpperInvariant();
            if (!string.IsNullOrEmpty(expectedSha))
            {
                var actualSha = ComputeFileSha256(partPath, request.HttpContext.RequestAborted);
                if (!FixedTimeEquals(actualSha, expectedSha))
                {
                    try { File.Delete(partPath); } catch { }
                    try { File.Delete(metaPath); } catch { }
                    TransferProgressChanged?.Invoke(new TransferProgress("in", name, 0, size, 0, true));
                    return Results.UnprocessableEntity("Checksum mismatch.");
                }
            }

            if (normalizedKind == "text" && size <= MaxInlineTextBytes)
            {
                var text = await File.ReadAllTextAsync(partPath, Encoding.UTF8, request.HttpContext.RequestAborted);
                ReceivedMessage msg;
                lock (gate)
                {
                    if (FindDeviceByDigestLocked(owner) == null) return Results.Unauthorized();
                    msg = new ReceivedMessage(id, text, DateTime.UtcNow, null, deviceName);
                    var list = ListMessages().Prepend(msg).ToList();
                    SaveMessagesLocked(list);
                }
                try { File.Delete(partPath); } catch { }
                try { File.Delete(metaPath); } catch { }
                File.WriteAllText(donePath, "");
                MessageReceived?.Invoke(msg);
                StateChanged?.Invoke();
                return Results.Ok();
            }

            string inboxCopy;
            lock (gate)
            {
                if (FindDeviceByDigestLocked(owner) == null) return Results.Unauthorized();
                inboxCopy = Inbox;
            }

            // Reserve a unique destination path and move OUTSIDE lock(gate) so cross-drive copies never block UI/HTTP.
            Directory.CreateDirectory(inboxCopy);
            var dest = ReserveUniqueDestination(inboxCopy, name);
            try
            {
                File.Move(partPath, dest, overwrite: true);
                try { File.WriteAllText(dest + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
                catch { /* Non-NTFS volumes (exFAT/FAT32/network) do not support ADS. */ }
            }
            catch
            {
                try { if (File.Exists(dest) && new FileInfo(dest).Length == 0) File.Delete(dest); } catch { }
                throw;
            }

            var linkUrl = name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) && size <= MaxInlineTextBytes
                ? RelayHelpers.TryExtractSingleUrlFromFile(dest)
                : null;

            try { File.Delete(metaPath); } catch { }
            File.WriteAllText(donePath, "");

            lock (gate)
            {
                TrackReceivedLocked(dest, linkUrl, deviceName);
            }
            Received?.Invoke(Path.GetFileName(dest));
            StateChanged?.Invoke();
            return Results.Ok();
        }
        finally
        {
            writer.Release();
        }
    }

    static string ReserveUniqueDestination(string inbox, string name)
    {
        for (int i = 1; i < 10_000; i++)
        {
            var candidate = i == 1
                ? Path.Combine(inbox, name)
                : Path.Combine(inbox, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
            if (Directory.Exists(candidate)) continue;
            try
            {
                using var _ = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return candidate;
            }
            catch (IOException) { continue; }
        }
        return Path.Combine(inbox, $"{Guid.NewGuid():N}-{name}");
    }
}
