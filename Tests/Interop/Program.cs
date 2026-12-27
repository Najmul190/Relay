using System.Net;
using System.Net.Sockets;

const int ChunkSize = 4 * 1024 * 1024;
const int UploadSize = ChunkSize + 17;
const int DownloadSize = ChunkSize + 23;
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
    var bytes = new byte[DownloadSize];
    Array.Fill(bytes, (byte)0x41);
    File.WriteAllBytes(source, bytes);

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
    var expected = new byte[UploadSize];
    Array.Fill(expected, (byte)0x53);
    if (!File.ReadAllBytes(upload).AsSpan().SequenceEqual(expected))
        throw new InvalidOperationException("The upload received by the server differs from the simulator's file.");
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
    Console.WriteLine("The server verified upload bytes, one download receipt, and all three connection-loss recoveries.");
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
    var secondOffset = ChunkSize.ToString();
    var missingRange = $"bytes={ChunkSize}-{DownloadSize - 1}";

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
        bool secondRange = delivery && HttpMethods.IsGet(request.Method) && request.Headers.Range == missingRange;
        if (secondRange && Interlocked.Exchange(ref downloadDropped, 1) == 0)
        {
            // The first range already reached the phone. The next request must
            // repeat only the missing range after the socket closes.
            Record("download-range-lost");
            context.Abort();
            return;
        }

        await next();
        if (context.Response.StatusCode is < 200 or >= 300) return;

        if (upload && HttpMethods.IsPut(request.Method) && request.Query["offset"] == "0" &&
            Interlocked.Exchange(ref uploadDropped, 1) == 0)
        {
            // The real endpoint has written the chunk and returned OK. Lose only the reply.
            Record("upload-response-lost");
            context.Abort();
        }
        else if (upload && HttpMethods.IsGet(request.Method) && Volatile.Read(ref uploadDropped) != 0)
            Record("upload-offset-checked");
        else if (upload && HttpMethods.IsPut(request.Method) && request.Query["offset"] == secondOffset)
            Record("upload-resumed");
        else if (secondRange)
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
