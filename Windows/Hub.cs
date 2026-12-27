using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

record Item(Guid Id, string Name, long Size, string Kind);
record ReceivedMessage(Guid Id, string Text, DateTime ReceivedUtc, string? SavedPath = null);
record ReceivedFileRecord(string FullPath, string Name, DateTime ReceivedUtc);
class Hub
{
    public const int Port = 48731;
    public const long MaxInlineTextBytes = 8192;
    public readonly string Root, Queue;
    public string Inbox { get; private set; }
    readonly string trust, messagesFile, receivedFile;
    public event Action<string>? Received;
    public event Action<ReceivedMessage>? MessageReceived;
    public event Action? StateChanged;
    readonly object gate = new();
    readonly SemaphoreSlim writer = new(1);
    readonly Lazy<X509Certificate2> identity;
    public X509Certificate2 Certificate => identity.Value;
    string? ticket;
    DateTime expiry;
    public bool Paired => File.Exists(trust);
    public Hub(string root, string inbox)
    {
        Root = Directory.CreateDirectory(root).FullName;
        Inbox = Directory.CreateDirectory(inbox).FullName;
        Queue = Directory.CreateDirectory(Path.Combine(root,"queue")).FullName;
        trust = Path.Combine(root,"phone");
        messagesFile = Path.Combine(root,"messages.json");
        receivedFile = Path.Combine(root,"received.json");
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
            ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            expiry = DateTime.UtcNow.AddMinutes(3);
            return JsonSerializer.Serialize(new { host, pin=Certificate.GetCertHashString(HashAlgorithmName.SHA256), ticket });
        }
    }
    public void Cancel() { lock(gate) ticket=null; }
    public void Forget()
    {
        lock(gate) { ticket=null; File.Delete(trust); }
        StateChanged?.Invoke();
    }
    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public int Pending()
    {
        lock(gate) return Paired ? Directory.EnumerateFiles(Queue,"*."+File.ReadAllText(trust)+".json").Count() : 0;
    }
    public Item[] ListPending()
    {
        string owner;
        lock(gate)
        {
            if (!Paired) return [];
            owner = File.ReadAllText(trust);
        }
        return Directory.EnumerateFiles(Queue, "*." + owner + ".json")
            .OrderByDescending(File.GetCreationTimeUtc)
            .Select(f => { try { return JsonSerializer.Deserialize<Item>(File.ReadAllText(f)); } catch { return null; } })
            .Where(item => item != null)
            .Cast<Item>()
            .ToArray();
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
    public int ClearPending()
    {
        int removed = 0;
        lock (gate)
        {
            if (!Paired) return 0;
            var owner = File.ReadAllText(trust);
            foreach (var meta in Directory.EnumerateFiles(Queue, "*." + owner + ".json").ToArray())
            {
                var dataPath = meta[..^(owner.Length + 6)];
                File.Delete(meta);
                if (File.Exists(dataPath)) File.Delete(dataPath);
                removed++;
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

        lock (gate)
        {
            var list = ListMessages().Select(m => m.Id == id ? m with { SavedPath = dest } : m).ToList();
            SaveMessagesLocked(list);
            TrackReceivedLocked(dest);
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
    void TrackReceivedLocked(string fullPath)
    {
        var existing = File.Exists(receivedFile)
            ? (JsonSerializer.Deserialize<ReceivedFileRecord[]>(File.ReadAllText(receivedFile)) ?? [])
            : [];
        var updated = existing
            .Where(r => !string.Equals(r.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            .Prepend(new ReceivedFileRecord(fullPath, Path.GetFileName(fullPath), DateTime.UtcNow))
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
        lock(gate)
        {
            if (!Paired) return false;
            var owner = File.ReadAllText(trust);
            var path = Path.Combine(Queue, id.ToString());
            var meta = path + "." + owner + ".json";
            if (File.Exists(meta))
            {
                File.Delete(meta);
                if (File.Exists(path)) File.Delete(path);
                removed = true;
            }
        }
        if (removed) StateChanged?.Invoke();
        return removed;
    }
    public void Enqueue(string source, string kind="file")
    {
        string owner;
        lock(gate)
        {
            if (!Paired) throw new InvalidOperationException("Pair your phone first.");
            owner=File.ReadAllText(trust);
        }
        var id=Guid.NewGuid();
        var dst=Path.Combine(Queue,id.ToString());
        try
        {
            // Large copies must not block authentication, tray actions or incoming files.
            if(Directory.Exists(source))
            {
                source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
                if (Inside(source,Root) || Inside(Root,source))
                    throw new InvalidOperationException("Select a folder separate from Relay's app data.");
                using var archive=System.IO.Compression.ZipFile.Open(dst,System.IO.Compression.ZipArchiveMode.Create);
                AddFolder(archive,new DirectoryInfo(source),"");
                source+=".zip";
            }
            else
            {
                if(Inside(Root,Path.GetFullPath(source))) throw new InvalidOperationException("Relay app data is private.");
                File.Copy(source,dst);
            }
            var item=new Item(id,Path.GetFileName(source),new FileInfo(dst).Length,kind);
            File.WriteAllText(dst+".tmp",JsonSerializer.Serialize(item));
            lock(gate)
            {
                if(!Paired || File.ReadAllText(trust)!=owner) throw new InvalidOperationException("The paired device changed.");
                File.Move(dst+".tmp",dst+"."+owner+".json");
            }
            StateChanged?.Invoke();
        }
        catch
        {
            File.Delete(dst+".tmp");
            File.Delete(dst);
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
            var ip=ctx.Connection.RemoteIpAddress?.GetAddressBytes();
            if(ip is not ([10,_,_,_] or [172,>=16 and <=31,_,_] or [192,168,_,_] or [169,254,_,_] or [127,_,_,_]))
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
                    if(!Paired || File.ReadAllText(trust)!=owner) {ctx.Response.StatusCode=401;return;}
                }
                ctx.Items["owner"]=owner;
            }
            await next();
        });
        app.MapPost("/pair",(HttpRequest r) => {
            lock(gate)
            {
                var key=r.Headers["X-Key"].ToString();
                if(ticket==null || Paired || DateTime.UtcNow>=expiry || r.Headers["X-Ticket"].ToString()!=ticket ||
                   !Regex.IsMatch(key,@"\A[0-9A-Fa-f]{64}\z")) return Results.Unauthorized();
                File.WriteAllText(trust,Digest(key));
                ticket=null;
            }
            StateChanged?.Invoke();
            return Results.Ok();
        });
        app.MapGet("/health", () => Results.Text("ok"));
        app.MapGet("/queue",(HttpContext c) => Directory.GetFiles(Queue,"*."+c.Items["owner"]+".json")
            .Select(f=>JsonSerializer.Deserialize<Item>(File.ReadAllText(f))).ToArray());
        app.MapGet("/queue/{id:guid}",(Guid id,HttpContext c) => {
            var path=Path.Combine(Queue,id.ToString());
            return File.Exists(path+"."+c.Items["owner"]+".json") ?
                Results.File(path,"application/octet-stream",enableRangeProcessing:true) : Results.NotFound();
        });
        app.MapDelete("/queue/{id:guid}",(Guid id,HttpContext c) => {
            var path=Path.Combine(Queue,id.ToString());
            var meta=path+"."+c.Items["owner"]+".json";
            if(File.Exists(meta)) {File.Delete(meta);File.Delete(path);StateChanged?.Invoke();}
            return Results.Ok();
        });
        app.MapGet("/upload/{id:guid}",(Guid id,HttpContext c) => {
            var path=Path.Combine(Root,c.Items["owner"]+"."+id);
            return Results.Text(File.Exists(path+".done") ? "done" : File.Exists(path+".part") ? new FileInfo(path+".part").Length.ToString() : "0");
        });
        app.MapPut("/upload/{id:guid}",Upload);
        return app;
    }
    async Task<IResult> Upload(Guid id,long offset,long size,string name,string? kind,HttpRequest request)
    {
        if (name.Length is 0 or >180 || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
            name.TrimEnd(' ','.')!=name || Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM\d|LPT\d)(\.|$)",RegexOptions.IgnoreCase)
            || size<0 || offset<0 || offset>size || request.ContentLength is not long length ||
            length>8*1024*1024 || length>size-offset) return Results.BadRequest();
        var owner=request.HttpContext.Items["owner"]!.ToString();
        var path=Path.Combine(Root,owner+"."+id);
        await writer.WaitAsync(request.HttpContext.RequestAborted);
        try
        {
            if(File.Exists(path+".done")) return Results.Ok();
            await using(var file=File.Open(path+".part",FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read))
            {
                if(file.Length!=offset) return Results.Conflict();
                file.Position=offset;
                await request.Body.CopyToAsync(file,request.HttpContext.RequestAborted);
                if(file.Length!=size) return Results.Ok();
            }
            if (string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase) && size <= MaxInlineTextBytes)
            {
                var text = File.ReadAllText(path + ".part", Encoding.UTF8);
                ReceivedMessage msg;
                lock (gate)
                {
                    if (!Paired || File.ReadAllText(trust) != owner) return Results.Unauthorized();
                    msg = new ReceivedMessage(id, text, DateTime.UtcNow);
                    var list = ListMessages().Prepend(msg).ToList();
                    SaveMessagesLocked(list);
                    File.Delete(path + ".part");
                    File.WriteAllText(path + ".done", "");
                }
                MessageReceived?.Invoke(msg);
                StateChanged?.Invoke();
                return Results.Ok();
            }
            lock(gate)
            {
                if(!Paired || File.ReadAllText(trust)!=owner) return Results.Unauthorized();
                var dest=Path.Combine(Inbox,name);
                for(int i=2; File.Exists(dest)||Directory.Exists(dest); i++)
                    dest=Path.Combine(Inbox,$"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                File.WriteAllText(path+".part:Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
                File.Move(path+".part",dest);
                File.WriteAllText(path+".done","");
                TrackReceivedLocked(dest);
                Received?.Invoke(Path.GetFileName(dest));

            }
            return Results.Ok();
        }
        finally {writer.Release();}
    }
}

