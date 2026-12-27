using System.Net;
using System.Net.Sockets;

const int ChunkSize = 4 * 1024 * 1024;
const int FullChunks = 16;
const int UploadTail = 17;
const int DownloadTail = 23;
const int InterruptionOffset = (FullChunks / 2) * ChunkSize;
const string DownloadName = "from-pc.bin";
const string UploadName = "from-phone.bin";
const string EmptyDownloadName = "empty-from-pc.bin";
const string EmptyUploadName = "empty-from-phone.bin";
const string DuplicateUploadName = "from-phone (2).bin";
const string DuplicateUploadText = "Second file from the phone";
const string DuplicateDownloadText = "Second file from the PC";
const string FolderTrigger = "request-folder.txt";
const string VerificationTrigger = "request-verification.txt";
const string RestoreTrigger = "restore-verification.txt";
const string VerificationFile = "verification-from-pc.txt";
const string HealthyFile = "healthy-from-pc.txt";

// Isolated loopback fixture using the same Hub that the Windows tray runs.
// Nothing here reads an installed profile or listens on a LAN interface.
if (args is ["serve", var workspace, var invitationFile])
{
    if (Directory.Exists(workspace)) throw new InvalidOperationException("Use a new fixture workspace.");
    Directory.CreateDirectory(workspace);
    var hub = new Hub(Path.Combine(workspace, "profile"), Path.Combine(workspace, "inbox"));
    var source = Path.Combine(workspace, DownloadName);
    var empty = Path.Combine(workspace, EmptyDownloadName);
    var verificationSource = Path.Combine(workspace, VerificationFile);
    var healthySource = Path.Combine(workspace, HealthyFile);
    File.WriteAllText(verificationSource, "original");
    File.WriteAllText(healthySource, "healthy delivery");
    var duplicateFolder = Directory.CreateDirectory(Path.Combine(workspace, "duplicate"));
    var duplicate = Path.Combine(duplicateFolder.FullName, DownloadName);
    File.WriteAllText(duplicate, DuplicateDownloadText);
    File.WriteAllBytes(empty, []);
    var folder = Path.Combine(workspace, "Example folder");
    var nested = Path.Combine(folder, "nested");
    Directory.CreateDirectory(Path.Combine(nested, "empty"));
    File.WriteAllText(Path.Combine(folder, "README.txt"), "Relay folder fixture");
    File.WriteAllText(Path.Combine(nested, "résumé.txt"), "Nested content");
    using (var output = File.Create(source))
    {
        var block = new byte[ChunkSize];
        for (int index = 0; index <= FullChunks; index++)
        {
            int count = index == FullChunks ? DownloadTail : ChunkSize;
            Array.Fill(block, (byte)(0x41 + index), 0, count);
            output.Write(block, 0, count);
        }
    }

    int seeded = 0;
    hub.QueueChanged += () =>
    {
        if (hub.InviteAccepted && Interlocked.Exchange(ref seeded, 1) == 0)
            hub.Enqueue(source, hub.Phones().Single());
    };
    hub.Received += file =>
    {
        if (file.Name == EmptyUploadName)
            hub.Enqueue(empty, hub.Phones().Single());
        else if (file.Name == DuplicateUploadName)
            hub.Enqueue(duplicate, hub.Phones().Single());
        else if (file.Name == FolderTrigger)
            hub.Enqueue(folder, hub.Phones().Single());
        else if (file.Name == VerificationTrigger)
        {
            var phone = hub.Phones().Single();
            hub.Enqueue(verificationSource, phone);
            var pending = hub.PendingDeliveries().Single(delivery => delivery.Item.Name == VerificationFile);
            // Keep the length valid so the iPhone detects the bad bytes during verification.
            File.WriteAllText(Path.Combine(hub.Queue, pending.Item.Id.ToString()), "corrupt!");
            hub.Enqueue(healthySource, phone);
        }
        else if (file.Name == RestoreTrigger)
        {
            var pending = hub.PendingDeliveries().Single();
            if (pending.Item.Name != VerificationFile || !pending.VerificationReported)
                throw new InvalidOperationException("The iPhone did not report the unverified delivery to the PC.");
            hub.RestoreDelivery(pending, verificationSource);
            var restored = hub.PendingDeliveries().Single();
            if (restored.Item.Id != pending.Item.Id || restored.VerificationReported)
                throw new InvalidOperationException("Restoration must keep the delivery ID and clear its verification flag.");
        }
    };

    using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    listener.Bind(new IPEndPoint(IPAddress.Loopback, Hub.Port));
    await using var app = hub.Server(listener);
    InjectConnectionLoss(app, workspace);
    await app.StartAsync();
    // Publish the invitation only once HTTPS is ready. Xcode copies it into
    // the test bundle, never into the app or its share extension.
    var temporary = invitationFile + ".tmp";
    File.WriteAllText(temporary, hub.Invite("127.0.0.1"));
    File.Move(temporary, invitationFile);
    await app.WaitForShutdownAsync();
}
else if (args is ["verify", var resultWorkspace])
{
    var inbox = Path.Combine(resultWorkspace, "inbox");
    var upload = Path.Combine(inbox, UploadName);
    var empty = Path.Combine(inbox, EmptyUploadName);
    if (Directory.GetFiles(inbox).Length != 7 || new[] { FolderTrigger, VerificationTrigger, RestoreTrigger }
        .Any(name => File.ReadAllText(Path.Combine(inbox, name)) != name))
        throw new InvalidOperationException("Expected seven uploads, including the folder, verification and restoration requests.");
    if (File.ReadAllText(Path.Combine(inbox, "Does it fit_.txt")) != "Name adapted for Windows")
        throw new InvalidOperationException("The adapted filename was not received with the original contents.");
    if (new FileInfo(empty).Length != 0)
        throw new InvalidOperationException("The empty upload was not saved as a zero-byte file.");
    if (!File.ReadAllBytes(Path.Combine(inbox, DuplicateUploadName)).AsSpan()
        .SequenceEqual(System.Text.Encoding.UTF8.GetBytes(DuplicateUploadText)))
        throw new InvalidOperationException("The second upload was not saved with its own name and bytes.");
    using (var input = File.OpenRead(upload))
    {
        if (input.Length != FullChunks * ChunkSize + UploadTail)
            throw new InvalidOperationException("The upload received by the server has the wrong length.");
        var block = new byte[ChunkSize];
        for (int index = 0; index <= FullChunks; index++)
        {
            int count = index == FullChunks ? UploadTail : ChunkSize;
            input.ReadExactly(block, 0, count);
            if (block.AsSpan(0, count).IndexOfAnyExcept((byte)(0x53 + index)) >= 0)
                throw new InvalidOperationException($"Upload block {index + 1} differs from the simulator’s file.");
        }
    }
    if (Directory.EnumerateFileSystemEntries(Path.Combine(resultWorkspace, "profile", "queue")).Any())
        throw new InvalidOperationException("The simulator did not acknowledge the download.");
    if (Directory.EnumerateFiles(Path.Combine(resultWorkspace, "profile", "history"), "*.Sent.json").Count() != 6)
        throw new InvalidOperationException("Expected one completed delivery receipt for each download.");
    string[] expectedTrace = [
        "upload-response-lost", "upload-offset-checked", "upload-resumed",
        "download-range-lost", "download-range-retried",
        "acknowledgement-response-lost", "acknowledgement-retried"
    ];
    var tracePath = Path.Combine(resultWorkspace, "recovery.txt");
    string[] trace = File.Exists(tracePath) ? File.ReadAllLines(tracePath) : [];
    if (!trace.SequenceEqual(expectedTrace))
        throw new InvalidOperationException($"Expected all seven recovery events. Observed: {string.Join(", ", trace)}");
    Console.WriteLine("The server verified seven uploads, six download receipts, and recovery from connection loss and a checksum mismatch.");
}
else
{
    throw new ArgumentException("Use 'serve <fresh workspace> <invitation file>' or 'verify <workspace>'.");
}

static void InjectConnectionLoss(WebApplication app, string workspace)
{
    var tracePath = Path.Combine(workspace, "recovery.txt");
    var recorded = new HashSet<string>(StringComparer.Ordinal);
    int uploadDropped = 0, downloadDropped = 0, acknowledgementDropped = 0;
    var lostUploadOffset = FormattableString.Invariant($"{InterruptionOffset}");
    var resumedUploadOffset = FormattableString.Invariant($"{InterruptionOffset + ChunkSize}");
    var missingRange = FormattableString.Invariant($"bytes={InterruptionOffset}-{InterruptionOffset + ChunkSize - 1}");

    void Record(string step)
    {
        lock (recorded)
            if (recorded.Add(step)) File.AppendAllText(tracePath, step + Environment.NewLine);
    }

    app.Use(async (context, next) =>
    {
        var request = context.Request;
        bool upload = request.Path.StartsWithSegments("/upload");
        bool delivery = request.Path.StartsWithSegments("/queue", out var remainder) && remainder.HasValue;
        bool interruptedRange = delivery && HttpMethods.IsGet(request.Method) && request.Headers.Range == missingRange;
        if (interruptedRange && Interlocked.Exchange(ref downloadDropped, 1) == 0)
        {
            // Earlier ranges already reached the phone. The next request must
            // repeat only the missing range after the socket closes.
            Record("download-range-lost");
            context.Abort();
            return;
        }

        await next();
        if (context.Response.StatusCode is < 200 or >= 300) return;

        if (upload && HttpMethods.IsPut(request.Method) && request.Query["offset"] == lostUploadOffset &&
            Interlocked.Exchange(ref uploadDropped, 1) == 0)
        {
            // The real endpoint has written the chunk and returned OK. Lose only the reply.
            Record("upload-response-lost");
            context.Abort();
        }
        else if (upload && HttpMethods.IsGet(request.Method) && Volatile.Read(ref uploadDropped) != 0)
            Record("upload-offset-checked");
        else if (upload && HttpMethods.IsPut(request.Method) && request.Query["offset"] == resumedUploadOffset)
            Record("upload-resumed");
        else if (interruptedRange)
            Record("download-range-retried");
        else if (delivery && HttpMethods.IsDelete(request.Method))
        {
            if (Interlocked.Exchange(ref acknowledgementDropped, 1) == 0)
            {
                // The real endpoint has removed the delivery and recorded its receipt.
                Record("acknowledgement-response-lost");
                context.Abort();
            }
            else
                Record("acknowledgement-retried");
        }
    });
}
