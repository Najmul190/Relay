using System.Net;
using System.Net.Sockets;

// Leave the first connection in the OS backlog until HTTPS can take over the same socket.
sealed class Receiver : IDisposable
{
    readonly Socket socket = new(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
    readonly object gate=new();
    WebApplication? app;
    bool closed;
    public IPEndPoint Endpoint => (IPEndPoint)socket.LocalEndPoint!;

    public Receiver(Hub hub, bool local, Action<Exception> report)
    {
        socket.ExclusiveAddressUse=true;
        socket.Bind(local ? new IPEndPoint(IPAddress.Loopback,0) : new IPEndPoint(IPAddress.Any,Hub.Port));
        socket.Listen(32);
        new Thread(() => {
            try
            {
                socket.Poll(-1,SelectMode.SelectRead);
                lock(gate)
                {
                    if(closed) return;
                    app=hub.Server(socket);
                    app.StartAsync().GetAwaiter().GetResult();
                }
            }
            catch(Exception ex)
            {
                lock(gate) { if(closed) return; }
                report(ex);
            }
        }) { IsBackground=true,Name="Relay listener" }.Start();
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(closed) return;
            closed=true;
            if(app!=null)
            {
                app.StopAsync().GetAwaiter().GetResult();
                app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            socket.Dispose();
        }
    }
}
