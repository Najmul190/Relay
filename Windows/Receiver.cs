using System.Net;
using System.Net.Sockets;

// Leave the first connection in the OS backlog until HTTPS can take over the same socket.
sealed class Receiver : IDisposable, IAsyncDisposable
{
    readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    readonly object gate = new();
    WebApplication? app;
    bool closed;
    public IPEndPoint Endpoint => (IPEndPoint)socket.LocalEndPoint!;

    public Receiver(Hub hub, bool local, Action<Exception> report)
    {
        socket.ExclusiveAddressUse = true;
        socket.Bind(local ? new IPEndPoint(IPAddress.Loopback, 0) : new IPEndPoint(IPAddress.Any, Hub.Port));
        socket.Listen(32);
        new Thread(() =>
        {
            try
            {
                socket.Poll(-1, SelectMode.SelectRead);
                WebApplication? started = null;
                lock (gate)
                {
                    if (closed) return;
                    started = hub.Server(socket);
                    app = started;
                }
                started.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                lock (gate) { if (closed) return; }
                report(ex);
            }
        }) { IsBackground = true, Name = "Relay listener" }.Start();
    }

    public async ValueTask DisposeAsync()
    {
        WebApplication? running;
        lock (gate)
        {
            if (closed) return;
            closed = true;
            running = app;
            app = null;
        }
        if (running != null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await running.StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
            try { await running.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        try { socket.Dispose(); } catch { }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
