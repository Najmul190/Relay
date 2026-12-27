using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Buffers;
using System.Globalization;

record Item(Guid Id, string Name, long Size, string Kind, string? Sha256 = null);
record PendingDelivery(Item Item, TrustedPhone Phone, bool IsAvailable = true, bool VerificationReported = false)
{
    public bool CanRestore => Item.Sha256 is { Length: 64 } digest && digest.All(Uri.IsHexDigit);
}
record UndeliveredCopy(Item Item, string FormerOwner, DateTime QueuedUtc);
record DeliveryRecord(Item Item, string Status, DateTime FinishedUtc, string PhoneName);
readonly record struct IncomingTransfer(string OwnerId, Guid UploadId);
record ReceiveProgress(IncomingTransfer Transfer, string Name, long Completed, long Total, double BytesPerSecond);
record ReceivedFile(IncomingTransfer Transfer, string Name);
enum ReceiveFailureReason { ChecksumMismatch, StorageFull }
record ReceiveFailure(IncomingTransfer Transfer, string Name, ReceiveFailureReason Reason);
class Hub
{
    public const int Port = 48731;
    const int MaxFileNameLength = 255;
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromMinutes(3);
    public readonly string Root, Inbox, Queue;
    internal string FailedSendDirectory => Path.Combine(Root, "failed");
    readonly PhoneRegistry phones;
    readonly string history;
    readonly FailedSends failedSends;
    public event Action<ReceivedFile>? Received;
    public event Action<ReceiveFailure>? ReceiveFailed;
    public event Action? QueueChanged;
    public event Action<ReceiveProgress>? Receiving;
    readonly object gate = new();
    readonly SemaphoreSlim writer = new(1);
    readonly Lazy<X509Certificate2> identity;
    public X509Certificate2 Certificate => identity.Value;
    string? ticket;
    DateTime expiry;
    public bool InviteAccepted { get { lock (gate) return inviteAccepted; } }
    bool inviteAccepted;
    public TrustedPhone[] Phones() { lock (gate) return phones.List(); }
    public bool HasPairedPhones() => Phones().Length != 0;
    public Hub(string root, string inbox)
    {
        Root = Directory.CreateDirectory(root).FullName;
        Inbox = Directory.CreateDirectory(inbox).FullName;
        Queue = Directory.CreateDirectory(Path.Combine(root,"queue")).FullName;
        phones = new PhoneRegistry(Root);
        history = Path.Combine(Root, "history");
        failedSends = new FailedSends(FailedSendDirectory);
        identity=new Lazy<X509Certificate2>(()=>OpenIdentity(Path.Combine(root,"identity.pfx")));
    }
    static X509Certificate2 OpenIdentity(string path)
    {
        if (!File.Exists(path))
        {
            using var key = RSA.Create(3072);
            var req = new CertificateRequest("CN=Relay",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddYears(5));
            File.WriteAllBytes(path,cert.Export(X509ContentType.Pfx));
        }
        return new X509Certificate2(path);
    }
    public string Invite(string host)
    {
        lock(gate)
        {
            inviteAccepted = false;
            ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            expiry = DateTime.UtcNow + InviteLifetime;
            return JsonSerializer.Serialize(new { host, pin=Certificate.GetCertHashString(HashAlgorithmName.SHA256), ticket });
        }
    }
    public static bool IsLocalAddress(System.Net.IPAddress? address) =>
        address?.GetAddressBytes() is [10, _, _, _] or [172, >=16 and <=31, _, _] or
            [192, 168, _, _] or [169, 254, _, _] or [127, _, _, _];
    public void Cancel() { lock(gate) ticket=null; }
    public void Revoke(TrustedPhone phone)
    {
        lock (gate) phones.Revoke(phone.Id);
        QueueChanged?.Invoke();
    }

    public void Rename(TrustedPhone phone, string name)
    {
        lock (gate) phones.Rename(phone.Id, name);
        QueueChanged?.Invoke();
    }

    public void SetAccess(TrustedPhone phone, PhoneAccess access)
    {
        lock (gate) phones.SetAccess(phone.Id, access);
        QueueChanged?.Invoke();
    }

    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public PendingDelivery[] PendingDeliveries() => PendingDeliveries(out _);

    public PendingDelivery[] PendingDeliveries(out int unavailable, bool includeUnavailable = false)
    {
        lock (gate)
        {
            unavailable = 0;
            var deliveries = new List<PendingDelivery>();
            foreach (var phone in phones.List())
            {
                var unavailableItems = includeUnavailable ? new List<Item>() : null;
                var items = PendingItems(phone.Id, out int skipped, unavailableItems: unavailableItems);
                unavailable += skipped;
                deliveries.AddRange(items.Select(item => new PendingDelivery(item, phone,
                    VerificationReported: File.Exists(VerificationNotice(item.Id, phone.Id)))));
                if (unavailableItems != null)
                    deliveries.AddRange(unavailableItems.Select(item => new PendingDelivery(item, phone, IsAvailable: false)));
            }
            return deliveries.ToArray();
        }
    }

    Item[] PendingItems(string owner, out int unavailable, List<Guid>? unavailableIds = null, List<Item>? unavailableItems = null)
    {
        unavailable = 0;
        var items = new List<Item>();
        foreach (var path in Directory.EnumerateFiles(Queue, "*." + owner + ".json").OrderBy(File.GetCreationTimeUtc))
        {
            Item? validated = null;
            try
            {
                var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(path));
                if (item != null && item.Name is { Length: > 0 } name && name is not ("." or "..") &&
                    !name.Contains('/') && !name.Contains('\0') && item.Size >= 0 &&
                    string.Equals(Path.GetFileName(path), $"{item.Id}.{owner}.json", StringComparison.OrdinalIgnoreCase))
                {
                    validated = item;
                    if (new FileInfo(Path.Combine(Queue, item.Id.ToString())).Length == item.Size)
                    {
                        items.Add(item);
                        continue;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // Preserve the record and any bytes so the owner can recover them.
            }
            unavailable++;
            if (validated != null) unavailableItems?.Add(validated);
            if (unavailableIds != null && Guid.TryParseExact(
                Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(path)), "D", out var id))
                unavailableIds.Add(id);
        }
        return items.ToArray();
    }

    public UndeliveredCopy[] UndeliveredCopies()
    {
        lock (gate)
        {
            var paired = phones.List().Select(phone => phone.Id).ToHashSet(StringComparer.Ordinal);
            var copies = new List<UndeliveredCopy>();
            foreach (var path in Directory.EnumerateFiles(Queue, "*.json"))
            {
                var parts = Path.GetFileNameWithoutExtension(path).Split('.');
                if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "D", out var id) ||
                    !PhoneRegistry.ValidId(parts[1]) || paired.Contains(parts[1])) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(path));
                    if (item?.Id == id && File.Exists(Path.Combine(Queue, id.ToString())))
                        copies.Add(new UndeliveredCopy(item, parts[1], File.GetCreationTimeUtc(path)));
                }
                catch (FileNotFoundException) { /* The record may have changed while Relay was open. */ }
                catch (JsonException) { /* Leave unreadable records on disk for manual recovery. */ }
            }
            return copies.OrderByDescending(copy => copy.QueuedUtc).ToArray();
        }
    }

    public string SaveUndeliveredCopy(UndeliveredCopy copy, string folder)
    {
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder) || Inside(Root, folder))
            throw new IOException("Choose an existing destination outside Relay's app data.");
        if (!PhoneRegistry.ValidId(copy.FormerOwner))
            throw new InvalidOperationException("This queued copy has an invalid owner.");

        Item item;
        string payload;
        lock (gate)
        {
            if (phones.Contains(copy.FormerOwner))
                throw new InvalidOperationException("This iPhone is paired again. Its copy stays in the active queue.");
            var meta = Path.Combine(Queue, $"{copy.Item.Id}.{copy.FormerOwner}.json");
            if (!File.Exists(meta))
                throw new InvalidOperationException("This queued copy is no longer available.");
            item = JsonSerializer.Deserialize<Item>(File.ReadAllText(meta))
                ?? throw new IOException("Relay could not read the queued file details.");
            if (item.Id != copy.Item.Id || !ValidFileName(item.Name))
                throw new IOException("The queued file has invalid metadata.");
            payload = Path.Combine(Queue, item.Id.ToString());
            if (File.GetAttributes(payload).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Relay cannot export a linked queue file.");
        }

        var staged = Path.Combine(folder, $".relay-recovery-{Guid.NewGuid():N}.tmp");
        using (File.Open(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            // Use the platform copy so it can preserve alternate data streams,
            // including Mark of the Web on Windows destinations that support it.
            File.Copy(payload, staged, overwrite: true);
            using (var saved = File.OpenRead(staged))
            {
                if (saved.Length != item.Size)
                    throw new IOException("The staged file size does not match its delivery record.");
                if (item.Sha256 != null &&
                    !string.Equals(Convert.ToHexString(SHA256.HashData(saved)), item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The staged copy failed its integrity check.");
            }

            return MoveToFreeName(staged, folder, item.Name);
        }
        finally
        {
            if (File.Exists(staged))
            {
                File.SetAttributes(staged, FileAttributes.Normal);
                File.Delete(staged);
            }
        }
    }

    public void DiscardUndeliveredCopy(UndeliveredCopy copy)
    {
        if (!PhoneRegistry.ValidId(copy.FormerOwner) ||
            !FinishDelivery(copy.Item.Id, copy.FormerOwner, "Cancelled", paired: false))
            throw new InvalidOperationException("This copy is no longer in the unpaired queue.");
        QueueChanged?.Invoke();
    }

    public void CancelDelivery(PendingDelivery delivery)
    {
        if (FinishDelivery(delivery.Item.Id, delivery.Phone.Id, "Cancelled")) QueueChanged?.Invoke();
    }

    public void RestoreDelivery(PendingDelivery delivery, string source)
    {
        if (!delivery.CanRestore || !PhoneRegistry.ValidId(delivery.Phone.Id))
            throw new InvalidOperationException("This delivery does not have a checksum Relay can use to restore it.");
        source = Path.GetFullPath(source);
        if (Inside(Root, source)) throw new IOException("Choose the original file from outside Relay’s app data.");
        if (new FileInfo(source).Length != delivery.Item.Size)
            throw new IOException("The selected file size does not match the queued copy. Choose the original file.");

        var payload = Path.Combine(Queue, delivery.Item.Id.ToString());
        var metadata = $"{payload}.{delivery.Phone.Id}.json";
        var staged = Path.Combine(Queue, $"{Guid.NewGuid():N}.restore.tmp");
        try
        {
            File.Copy(source, staged);
            using (var stream = File.OpenRead(staged))
            {
                if (stream.Length != delivery.Item.Size || !string.Equals(
                    Convert.ToHexString(SHA256.HashData(stream)), delivery.Item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The selected file does not match the queued copy. Choose the original file.");
            }

            lock (gate)
            {
                if (!phones.Contains(delivery.Phone.Id) || !File.Exists(metadata) ||
                    JsonSerializer.Deserialize<Item>(File.ReadAllText(metadata)) != delivery.Item)
                    throw new InvalidOperationException("This delivery is no longer available to restore.");
                var attributes = File.Exists(payload) ? File.GetAttributes(payload) : FileAttributes.Normal;
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Relay cannot replace a linked staged copy.");
                // A copy with the correct size can still be corrupt. Only the
                // verified replacement is installed, under the same delivery ID.
                bool readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
                if (readOnly) File.SetAttributes(payload, attributes & ~FileAttributes.ReadOnly);
                try { File.Move(staged, payload, overwrite: true); }
                catch
                {
                    if (readOnly && File.Exists(payload)) File.SetAttributes(payload, attributes);
                    throw;
                }
                ClearVerificationNotice(delivery.Item.Id, delivery.Phone.Id);
            }
        }
        finally
        {
            try { DeleteStagedPayload(staged); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        QueueChanged?.Invoke();
    }

    public void RecoverFinishedDeliveries()
    {
        lock (gate)
        {
            if (!Directory.Exists(history)) return;
            FileInfo[] payloads;
            try { payloads = new DirectoryInfo(Queue).GetFiles(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            foreach (var payload in payloads)
            {
                if (!Guid.TryParseExact(payload.Name, "D", out var id)) continue;
                try
                {
                    // A delivery still present in any phone's queue takes precedence.
                    if (payload.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                        Directory.EnumerateFiles(Queue, $"{id}.*.json").Any()) continue;
                    foreach (var record in new DirectoryInfo(history).EnumerateFiles($"{id}.*.json"))
                    {
                        if (ReadFinishedRecord(record, id)?.Size == payload.Length)
                        {
                            DeleteStagedPayload(payload.FullName);
                            break;
                        }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Keep uncertain or locked copies, and continue with other deliveries.
                }
            }
        }
    }

    static Guid? FinishedRecordId(FileInfo record)
    {
        var parts = record.Name.Split('.');
        return parts.Length == 4 && Guid.TryParseExact(parts[0], "D", out var id) &&
            PhoneRegistry.ValidId(parts[1]) && parts[2] is ("Sent" or "Cancelled") ? id : null;
    }

    static Item? ReadFinishedRecord(FileInfo record, Guid id)
    {
        if (FinishedRecordId(record) != id || record.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        try
        {
            var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(record.FullName));
            return item is { Size: >= 0 } && item.Id == id ? item : null;
        }
        catch (JsonException) { return null; }
    }

    public DeliveryRecord[] DeliveryHistory(int limit, Func<string, bool>? matchesName = null)
    {
        lock (gate)
        {
            if (limit <= 0 || !Directory.Exists(history)) return [];
            var names = phones.List().ToDictionary(phone => phone.Id, phone => phone.Name);
            var deliveries = new List<DeliveryRecord>();
            foreach (var file in new DirectoryInfo(history).EnumerateFiles("*.json").OrderByDescending(file => file.LastWriteTimeUtc))
            {
                try
                {
                    if (FinishedRecordId(file) is not Guid id ||
                        ReadFinishedRecord(file, id) is not { Name.Length: > 0 } item ||
                        (matchesName != null && !matchesName(item.Name))) continue;
                    var parts = file.Name.Split('.');
                    deliveries.Add(new DeliveryRecord(item, parts[2], file.LastWriteTimeUtc,
                        names.GetValueOrDefault(parts[1], "Former iPhone")));
                    if (deliveries.Count == limit) break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Preserve records that cannot be read and keep showing the rest of the history.
                }
            }
            return deliveries.ToArray();
        }
    }

    public bool HasDeliveryHistory()
    {
        lock (gate)
            return Directory.Exists(history) && Directory.EnumerateFiles(history, "*.json").Any();
    }

    public int ClearHistory()
    {
        int retained = 0;
        lock (gate)
        {
            // Drop retry metadata before clearing proof that a delivery was committed.
            foreach (var id in failedSends.Ids())
                TryWithSendLock(id, () => failedSends.Remove(id));
            if (Directory.Exists(history))
            {
                RecoverFinishedDeliveries();
                foreach (var record in new DirectoryInfo(history).EnumerateFiles("*.json"))
                {
                    if (FinishedRecordId(record) is Guid id && Directory.EnumerateFiles(Queue, id.ToString()).Any() &&
                        !Directory.EnumerateFiles(Queue, $"{id}.*.json").Any() && ReadFinishedRecord(record, id) != null)
                    {
                        // Startup still needs this receipt to reclaim the staged copy safely.
                        retained++;
                        continue;
                    }
                    record.Delete();
                }
            }
        }
        QueueChanged?.Invoke();
        return retained;
    }

    bool FinishDelivery(Guid id, string owner, string status, bool paired = true)
    {
        var path = Path.Combine(Queue, id.ToString());
        lock (gate)
        {
            if (phones.Contains(owner) != paired) return false;
            var meta = path + "." + owner + ".json";
            if (!File.Exists(meta)) return false;
            failedSends.Remove(id);
            Directory.CreateDirectory(history);
            File.SetLastWriteTimeUtc(meta, DateTime.UtcNow);
            var archived = Path.Combine(history, $"{id}.{owner}.{status}.json");
            File.Move(meta, archived, overwrite: true);
            try
            {
                DeleteStagedPayload(path);
            }
            catch (Exception error) when (status == "Sent" && error is (IOException or UnauthorizedAccessException))
            {
                // The phone has saved the delivery and the receipt is committed.
                // Startup or Clear history can reclaim the locked copy later.
            }
            catch
            {
                // Local cancellation or discard can be retried from its queue row.
                if (File.Exists(path)) File.Move(archived, meta);
                throw;
            }
            ClearVerificationNotice(id, owner);
        }
        return true;
    }

    string VerificationNotice(Guid id, string owner) => Path.Combine(Queue, $"{id}.{owner}.verify");

    void ClearVerificationNotice(Guid id, string owner)
    {
        try { File.Delete(VerificationNotice(id, owner)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    bool WasQueued(Guid id, string owner) =>
        File.Exists(Path.Combine(Queue, $"{id}.{owner}.json")) ||
        File.Exists(Path.Combine(history, $"{id}.{owner}.Sent.json")) ||
        File.Exists(Path.Combine(history, $"{id}.{owner}.Cancelled.json"));

    public FailedSend[] SendFailures(int limit, Func<string, bool>? matchesName = null)
    {
        lock (gate)
            return failedSends.Recent()
                .Where(failure => (matchesName == null || matchesName(Path.GetFileName(failure.Source))) &&
                    (!failure.Preparing || TryWithSendLock(failure.Id, () => { })) &&
                    !WasQueued(failure.Id, failure.PhoneId))
                .Take(limit).ToArray();
    }

    public void DismissFailure(Guid id)
    {
        WithSendLock(id, () => { lock (gate) failedSends.Remove(id); });
        QueueChanged?.Invoke();
    }

    public void RetryFailure(Guid id)
    {
        WithSendLock(id, () =>
        {
            FailedSend failure;
            TrustedPhone recipient;
            lock (gate)
            {
                failure = failedSends.Read(id) ?? throw new InvalidOperationException("This failed send is no longer in history.");
                if (WasQueued(id, failure.PhoneId)) throw new InvalidOperationException("This delivery was already queued.");
                recipient = phones.List().FirstOrDefault(phone => phone.Id == failure.PhoneId)
                    ?? throw new InvalidOperationException("The original iPhone is no longer paired. Start a new send to choose another device.");
            }
            EnqueueAttempt(id, failure.Source, recipient, "file");
        });
    }

    static void WithSendLock(Guid id, Action action)
    {
        if (!TryWithSendLock(id, action))
            throw new InvalidOperationException("Relay is already preparing this delivery.");
    }

    static bool TryWithSendLock(Guid id, Action action)
    {
        using var retry = new Mutex(false, @"Local\RelayRetry-" + id.ToString("N"));
        bool acquired;
        try { acquired = retry.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return false;
        try { action(); }
        finally { retry.ReleaseMutex(); }
        return true;
    }

    public void Enqueue(string source, TrustedPhone recipient, string kind = "file")
    {
        var id = Guid.NewGuid();
        source = Path.GetFullPath(source);
        if (kind == "file") WithSendLock(id, () => EnqueueAttempt(id, source, recipient, kind));
        else EnqueueAttempt(id, source, recipient, kind);
    }

    public void EnqueueClipboardText(string text, TrustedPhone recipient)
    {
        var temp = Directory.CreateTempSubdirectory("RelayText");
        try
        {
            var path = Path.Combine(temp.FullName, "Clipboard.txt");
            File.WriteAllText(path, text);
            Enqueue(path, recipient, "text");
        }
        finally { temp.Delete(true); }
    }

    void EnqueueAttempt(Guid id, string source, TrustedPhone recipient, string kind)
    {
        try
        {
            // The original source and recipient are enough to restart staging
            // after an interrupted process. Temporary clipboard files cannot be retried.
            if (kind == "file")
                lock (gate)
                    failedSends.Write(new FailedSend(id, source, recipient.Id, recipient.Name,
                        "Relay stopped while preparing this delivery.", DateTime.UtcNow, Preparing: true));
            CopyToQueue(id, source, recipient.Id, kind);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            string reason = DescribeSendFailure(error);
            // Clipboard sources are temporary. Their contents and paths should
            // never remain in failed history after the attempt ends.
            if (kind == "file")
            {
                try
                {
                    lock (gate)
                        failedSends.Write(new FailedSend(id, source, recipient.Id, recipient.Name, reason, DateTime.UtcNow));
                }
                catch (Exception historyError) when (historyError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"{reason} Relay couldn’t save a retry entry. Select the source and iPhone again when you’re ready to retry.", error);
                }
                QueueChanged?.Invoke();
            }
            if (reason != error.Message) throw new IOException(reason, error);
            throw;
        }

        // Once the queue metadata is published the delivery has been submitted.
        // A stale failed entry is hidden by the commit check even if its cleanup
        // temporarily fails.
        try { lock (gate) failedSends.Remove(id); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        QueueChanged?.Invoke();
    }

    internal static string DescribeSendFailure(Exception error) =>
        error is IOException io && IsStorageFull(io)
            ? "Windows ran out of space while preparing the delivery. Free space on the drive where Relay stores its queue, then retry."
            : error.Message;

    static void DeleteStagedPayload(string path)
    {
        if (File.Exists(path))
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
        File.Delete(path);
    }

    void RequireReceiver(string owner)
    {
        var access = phones.Access(owner) ?? throw new InvalidOperationException("This iPhone is no longer paired.");
        if (access == PhoneAccess.SendOnly)
            throw new InvalidOperationException("This iPhone is only allowed to send. Allow it to receive under Paired iPhones.");
    }

    void CopyToQueue(Guid id, string source, string owner, string kind)
    {
        lock (gate) RequireReceiver(owner);
        var dst = Path.Combine(Queue, id.ToString());
        try
        {
            // A process interrupted before publishing queue metadata may have
            // left a payload with this attempt ID. Rebuild it from the source.
            File.Delete(dst + ".tmp");
            DeleteStagedPayload(dst);
            // Large copies must not block authentication, tray actions or incoming files.
            if (Directory.Exists(source))
            {
                source = Path.TrimEndingDirectorySeparator(source);
                if (Inside(source, Root) || Inside(Root, source))
                    throw new InvalidOperationException("Select a folder separate from Relay's app data.");
                using var archive = System.IO.Compression.ZipFile.Open(dst, System.IO.Compression.ZipArchiveMode.Create);
                AddFolder(archive, new DirectoryInfo(source), "");
                source += ".zip";
            }
            else
            {
                if (Inside(Root, source)) throw new InvalidOperationException("Relay app data is private.");
                File.Copy(source, dst);
            }
            using var payload = File.OpenRead(dst);
            var item = new Item(id, Path.GetFileName(source), payload.Length, kind, Convert.ToHexString(SHA256.HashData(payload)));
            payload.Close();
            File.WriteAllText(dst + ".tmp", JsonSerializer.Serialize(item));
            lock (gate)
            {
                RequireReceiver(owner);
                File.Move(dst + ".tmp", dst + "." + owner + ".json");
            }
        }
        catch
        {
            try { File.Delete(dst + ".tmp"); DeleteStagedPayload(dst); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
    static bool Inside(string parent,string path)
    {
        var relative=Path.GetRelativePath(parent,path);
        return !Path.IsPathRooted(relative) && relative!=".." && !relative.StartsWith(".."+Path.DirectorySeparatorChar);
    }
    static void AddFolder(System.IO.Compression.ZipArchive archive,DirectoryInfo folder,string prefix)
    {
        if(folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Cannot archive linked folder {folder.Name}.");
        foreach(var entry in folder.EnumerateFileSystemInfos())
        {
            if(entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Cannot archive linked item {entry.Name}.");
            var name=prefix+entry.Name;
            if(entry is DirectoryInfo sub)
            {
                archive.CreateEntry(name+"/");
                AddFolder(archive,sub,name+"/");
            }
            else System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(archive,entry.FullName,name,
                System.IO.Compression.CompressionLevel.Fastest);
        }
    }
    public WebApplication Server(System.Net.Sockets.Socket listener)
    {
        var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath=AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.UseSockets(options => {
            options.IOQueueCount=1;
            options.CreateBoundListenSocket=_=>listener;
        });
        builder.WebHost.ConfigureKestrel(k => {
            k.Limits.MaxConcurrentConnections=12;
            k.Limits.MaxRequestBodySize=8*1024*1024;
            k.Listen((System.Net.IPEndPoint)listener.LocalEndPoint!, listen => listen.UseHttps(Certificate));
        });
        var app=builder.Build();
        app.Use(async (ctx,next) => {
            if(!IsLocalAddress(ctx.Connection.RemoteIpAddress))
            {
                ctx.Response.StatusCode=403;
                return;
            }
            if (ctx.Request.Path!="/pair")
            {
                var header=ctx.Request.Headers.Authorization.ToString();
                var owner=Digest(header.Length==71 && header.StartsWith("Bearer ") ? header[7..] : "");
                lock(gate)
                {
                    if(!phones.Contains(owner)) {ctx.Response.StatusCode=401;return;}
                }
                ctx.Items["owner"]=owner;
            }
            await next();
        });
        app.MapPost("/pair",(HttpRequest r) => {
            lock(gate)
            {
                var key=r.Headers["X-Key"].ToString();
                if(ticket==null || DateTime.UtcNow>=expiry || r.Headers["X-Ticket"].ToString()!=ticket ||
                   !Regex.IsMatch(key,@"\A[0-9A-Fa-f]{64}\z")) return Results.Unauthorized();
                if (!phones.Add(Digest(key))) return Results.Conflict();
                ticket = null;
                inviteAccepted = true;
            }
            QueueChanged?.Invoke();
            return Results.Ok();
        });
        app.MapGet("/health", () => Results.NoContent());
        app.MapGet("/queue", (HttpContext c) => {
            var owner = (string)c.Items["owner"]!;
            lock (gate)
            {
                if (CheckAccess(owner, upload: false) is { } denied) return denied;
                if (c.Request.Query["includeUnavailable"] != "1") return Results.Json(PendingItems(owner, out _));
                var unavailable = new List<Guid>();
                var files = PendingItems(owner, out _, unavailable);
                return Results.Json(new { files, unavailable });
            }
        });
        app.MapPost("/queue/verification-failed", (Guid[] ids, HttpContext c) => {
            var owner = (string)c.Items["owner"]!;
            bool changed = false;
            lock (gate)
            {
                if (CheckAccess(owner, upload: false) is { } denied) return denied;
                foreach (var id in ids)
                {
                    if (!File.Exists(Path.Combine(Queue, $"{id}.{owner}.json"))) continue;
                    var notice = VerificationNotice(id, owner);
                    if (File.Exists(notice)) continue;
                    using (File.Open(notice, FileMode.CreateNew, FileAccess.Write)) { }
                    changed = true;
                }
            }
            if (changed) QueueChanged?.Invoke();
            return Results.NoContent();
        });
        app.MapGet("/queue/{id:guid}",(Guid id,HttpContext c) => {
            var path=Path.Combine(Queue,id.ToString());
            lock (gate)
            {
                var owner = (string)c.Items["owner"]!;
                if (CheckAccess(owner, upload: false) is { } denied) return denied;
                var metadata = path + "." + owner + ".json";
                if (!File.Exists(metadata)) return Results.NotFound();
                // Acknowledgement and local cancellation can remove a queued file
                // while an already-started response still holds its read handle.
                FileStream? payload = null;
                try
                {
                    var item = JsonSerializer.Deserialize<Item>(File.ReadAllText(metadata));
                    if (item?.Id == id)
                    {
                        payload = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        if (payload.Length == item.Size)
                            return Results.Stream(payload, "application/octet-stream", enableRangeProcessing: true);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    // The queue record may still be usable once the staged file is restored or unlocked.
                }
                payload?.Dispose();
                return Results.Text("delivery-unavailable", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
        app.MapDelete("/queue/{id:guid}",(Guid id,HttpContext c) => {
            var owner = (string)c.Items["owner"]!;
            bool changed;
            lock (gate)
            {
                if (CheckAccess(owner, upload: false) is { } denied) return denied;
                changed = FinishDelivery(id, owner, "Sent");
            }
            if (changed) QueueChanged?.Invoke();
            return Results.Ok();
        });
        app.MapGet("/upload/{id:guid}", async (Guid id,HttpContext c) => {
            var owner = (string)c.Items["owner"]!;
            // A retry can query the offset while the previous connection is
            // still finishing its last chunk. Report the result of that write.
            await writer.WaitAsync(c.RequestAborted);
            try
            {
                lock (gate)
                {
                    if (CheckAccess(owner, upload: true) is { } denied) return denied;
                    var path = Path.Combine(Root, owner + "." + id);
                    if (UploadCommitted(path)) return Results.Text("done");
                    var partial = new FileInfo(path + ".part");
                    return Results.Text(partial.Exists ? partial.Length.ToString() : "0");
                }
            }
            finally { writer.Release(); }
        });
        app.MapPut("/upload/{id:guid}",Upload);
        return app;
    }
    IResult? CheckAccess(string owner, bool upload)
    {
        var access = phones.Access(owner);
        if (access == null) return Results.Unauthorized();
        if (upload && access == PhoneAccess.ReceiveOnly) return Results.Text("send-disabled", statusCode: 403);
        if (!upload && access == PhoneAccess.SendOnly) return Results.Text("receive-disabled", statusCode: 403);
        return null;
    }

    // A marker is written only after the partial is complete and flushed. A
    // missing partial after that point means it has already left staging.
    static bool UploadCommitted(string path) =>
        File.Exists(path + ".done") || (File.Exists(path + ".commit") && !File.Exists(path + ".part"));

    static async Task<string> UploadDigest(string path, string name, CancellationToken cancellation)
    {
        await using var source = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(name));
        hash.AppendData([0]);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(), cancellation)) != 0)
                hash.AppendData(buffer, 0, count);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray:true); }
    }

    static bool ValidFileName(string? name) =>
        name is { Length: > 0 and <= MaxFileNameLength } && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        name.TrimEnd(' ','.') == name && !Regex.IsMatch(name,
            @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(\.|$)", RegexOptions.IgnoreCase);

    static string MoveToFreeName(string staged, string folder, string name)
    {
        for (int copy = 1; ; copy++)
        {
            string fileName = copy == 1 ? name : NumberedFileName(name, copy);
            var destination = Path.Combine(folder, fileName);
            if (File.Exists(destination) || Directory.Exists(destination)) continue;
            try
            {
                File.Move(staged, destination);
                return destination;
            }
            catch (IOException) when (File.Exists(staged) && (File.Exists(destination) || Directory.Exists(destination)))
            {
                // Another application claimed the name after the check.
            }
        }
    }

    static string NumberedFileName(string name, int copy)
    {
        string suffix = FormattableString.Invariant($" ({copy})");
        string extension = Path.GetExtension(name);
        string stem = Path.GetFileNameWithoutExtension(name);
        if (extension.Length + suffix.Length >= MaxFileNameLength)
        {
            extension = "";
            stem = name;
        }
        int limit = MaxFileNameLength - suffix.Length - extension.Length;
        if (stem.Length > limit)
        {
            int end = 0;
            while (end < limit)
            {
                int next = end + StringInfo.GetNextTextElementLength(stem.AsSpan(end));
                if (next > limit) break;
                end = next;
            }
            stem = end == 0 ? "_" : stem[..end];
        }
        return stem + suffix + extension;
    }

    // Windows reports exhausted disk space or disk quota through these HRESULTs.
    static bool IsStorageFull(IOException error) =>
        unchecked((uint)error.HResult) is 0x80070027 or 0x80070070 or 0x8007050F;

    async Task<IResult> Upload(Guid id,long offset,long size,string name,string? digest,HttpRequest request)
    {
        if (!ValidFileName(name)
            || (digest != null && !Regex.IsMatch(digest,@"\A[0-9A-Fa-f]{64}\z"))
            || size<0 || offset<0 || offset>size || request.ContentLength is not long length ||
            length>8*1024*1024 || length>size-offset) return Results.BadRequest();
        if (request.HttpContext.Items["owner"] is not string owner) return Results.Unauthorized();
        var transfer = new IncomingTransfer(owner, id);
        var path=Path.Combine(Root,owner+"."+id);
        await writer.WaitAsync(request.HttpContext.RequestAborted);
        try
        {
            lock (gate)
                if (CheckAccess(owner, upload: true) is { } denied) return denied;
            if(UploadCommitted(path)) return Results.Ok();
            await using(var file=File.Open(path+".part",FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read))
            {
                if(file.Length!=offset) return Results.Conflict();
                file.Position=offset;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                await request.Body.CopyToAsync(file,request.HttpContext.RequestAborted);
                if (Receiving is { } report)
                {
                    var seconds = Math.Max(0.001, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
                    report(new ReceiveProgress(transfer, name, file.Length, size,
                        (file.Length - offset) / seconds));
                }
                if(file.Length!=size) return Results.Ok();
                file.Flush(flushToDisk: true);
            }
            if (digest != null && !string.Equals(digest,
                await UploadDigest(path + ".part", name, request.HttpContext.RequestAborted), StringComparison.OrdinalIgnoreCase))
            {
                // Discard mismatched data so selecting the same file can retry from zero.
                File.Delete(path + ".commit");
                File.Delete(path + ".part");
                ReceiveFailed?.Invoke(new ReceiveFailure(transfer, name, ReceiveFailureReason.ChecksumMismatch));
                return Results.UnprocessableEntity();
            }
            lock(gate)
            {
                if (CheckAccess(owner, upload: true) is { } blocked) return blocked;
                File.WriteAllText(path+".part:Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
                using (var marker = File.Create(path + ".commit")) marker.Flush(flushToDisk: true);
                var destination = MoveToFreeName(path + ".part", Inbox, name);
                using (var receipt = File.Create(path + ".done")) receipt.Flush(flushToDisk: true);
                File.Delete(path + ".commit");
                Received?.Invoke(new ReceivedFile(transfer, Path.GetFileName(destination)));
            }
            return Results.Ok();
        }
        catch (IOException error) when (IsStorageFull(error))
        {
            // Leave the partial and any commit marker in place for the next attempt.
            ReceiveFailed?.Invoke(new ReceiveFailure(transfer, name, ReceiveFailureReason.StorageFull));
            return Results.StatusCode(StatusCodes.Status507InsufficientStorage);
        }
        finally {writer.Release();}
    }
}

