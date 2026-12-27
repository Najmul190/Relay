using System.Net;
using System.Net.Sockets;

const int ChunkSize = 4 * 1024 * 1024;
const int FullChunks = 16;
const int UploadTail = 17;
const int DownloadTail = 23;
const int InterruptionOffset = (FullChunks / 2) * ChunkSize;
const string DownloadName = "from-pc.bin";
const string UploadName = "from-phone.bin";

// Isolated loopback fixture using the same Hub that the Windows tray runs.
// Nothing here reads an installed profile or listens on a LAN interface.
if (args is ["serve", var workspace, var invitationFile])
{
    if (Directory.Exists(workspace)) throw new InvalidOperationException("Use a new fixture workspace.");
    Directory.CreateDirectory(workspace);
    var hub = new Hub(Path.Combine(workspace, "profile"), Path.Combine(workspace, "inbox"));
    var source = Path.Combine(workspace, DownloadName);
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
    var upload = Path.Combine(resultWorkspace, "inbox", UploadName);
    if (Directory.GetFiles(Path.Combine(resultWorkspace, "inbox")).Length != 1)
        throw new InvalidOperationException("Expected exactly one received upload.");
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
    if (Directory.EnumerateFiles(Path.Combine(resultWorkspace, "profile", "history"), "*.Sent.json").Count() != 1)
        throw new InvalidOperationException("Expected exactly one completed delivery receipt.");
    string[] expectedTrace = [
        "upload-response-lost", "upload-offset-checked", "upload-resumed",
        "download-range-lost", "download-range-retried",
        "acknowledgement-response-lost", "acknowledgement-retried"
    ];
    var tracePath = Path.Combine(resultWorkspace, "recovery.txt");
    string[] trace = File.Exists(tracePath) ? File.ReadAllLines(tracePath) : [];
    if (!trace.SequenceEqual(expectedTrace))
        throw new InvalidOperationException($"Expected all seven recovery events. Observed: {string.Join(", ", trace)}");
    Console.WriteLine("The server verified the 64 MiB upload and its tail, one download receipt, and all three connection-loss recoveries.");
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
