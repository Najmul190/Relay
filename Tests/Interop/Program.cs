using System.Net;
using System.Net.Sockets;

const int UploadSize = 4 * 1024 * 1024 + 17;
const int DownloadSize = 4 * 1024 * 1024 + 23;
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
    Console.WriteLine("The server received the exact upload and recorded one download acknowledgement.");
}
else
{
    throw new ArgumentException("Use 'serve <fresh workspace> <invitation file>' or 'verify <workspace>'.");
}
