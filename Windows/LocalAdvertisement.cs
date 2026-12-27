using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

sealed class LocalAdvertisement(SynchronizationContext ui) : IDisposable
{
    internal const string ServiceType = "_relaydrop._tcp.local";
    // Random for this process. Neither the Windows name nor any pairing material
    // needs to be included in multicast DNS.
    readonly string name = "Relay-" + Guid.NewGuid().ToString("N")[..12];
    readonly Dictionary<(uint Interface, IPAddress Address), CancellationTokenSource> active = new();
    bool enabled;
    bool disposed;

    public void SetEnabled(bool value)
    {
        if (disposed || value == enabled) return;
        enabled = value;
        if (enabled) NetworkChange.NetworkAddressChanged += AddressesChanged;
        else NetworkChange.NetworkAddressChanged -= AddressesChanged;
        Refresh();
    }

    void AddressesChanged(object? sender, EventArgs e) => ui.Post(_ => Refresh(), null);

    void Refresh()
    {
        HashSet<(uint Interface, IPAddress Address)> current;
        try { current = enabled ? Bindings().ToHashSet() : []; }
        catch (NetworkInformationException)
        {
            // The network may be changing. The next address event retries
            // and direct address entry stays available.
            return;
        }
        foreach (var binding in active.Keys.Except(current).ToArray())
        {
            active[binding].Cancel();
            active[binding].Dispose();
            active.Remove(binding);
        }
        foreach (var binding in current.Except(active.Keys))
        {
            var lifetime = new CancellationTokenSource();
            active.Add(binding, lifetime);
            _ = PublishBinding(binding, lifetime);
        }
    }

    static IEnumerable<(uint Interface, IPAddress Address)> Bindings()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var properties = adapter.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties();
            if (ipv4 == null) continue;
            foreach (var entry in properties.UnicastAddresses)
                if (entry.Address.AddressFamily == AddressFamily.InterNetwork &&
                    Hub.IsLocalAddress(entry.Address) && !IPAddress.IsLoopback(entry.Address))
                    yield return ((uint)ipv4.Index, entry.Address);
        }
    }

    async Task PublishBinding((uint Interface, IPAddress Address) binding, CancellationTokenSource lifetime)
    {
        try { await Publish(binding.Interface, binding.Address, lifetime.Token); }
        finally
        {
            ui.Post(_ =>
            {
                if (active.GetValueOrDefault(binding) != lifetime) return;
                active.Remove(binding);
                lifetime.Dispose();
            }, null);
        }
    }

    async Task<(int Register, int? Remove)> Publish(uint index, IPAddress address, CancellationToken lifetime)
    {
        nint instance = 0;
        nint registered = 0;
        try
        {
            // DNSAPI expects the IPv4 address in network byte order in memory.
            uint ipv4 = BitConverter.ToUInt32(address.GetAddressBytes());
            string label = ServiceLabel(name, index, address);
            instance = Construct(label + "." + ServiceType, label + ".local",
                ref ipv4, 0, Hub.Port, 0, 0, 0, 0, 0);
            if (instance == 0) return (-1, null);

            var registration = await ChangeRegistration(index, instance, remove: false).ConfigureAwait(false);
            registered = registration.Instance;
            if (registration.Status != 0) return (registration.Status, null);
            try { await Task.Delay(Timeout.Infinite, lifetime).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }

            var removal = await ChangeRegistration(index, registered != 0 ? registered : instance, remove: true)
                .ConfigureAwait(false);
            if (removal.Instance != 0 && removal.Instance != instance && removal.Instance != registered)
                Free(removal.Instance);
            return (registration.Status, removal.Status);
        }
        catch (EntryPointNotFoundException)
        {
            // Direct transfer remains available on Windows without DNS-SD.
            return (-2, null);
        }
        finally
        {
            if (registered != 0 && registered != instance) Free(registered);
            if (instance != 0) Free(instance);
        }
    }

    internal static async Task<string> CheckRegistration()
    {
        var binding = Bindings().FirstOrDefault();
        if (binding.Address == null) return "Bonjour registration skipped: no active private IPv4 interface.";
        using var advertisement = new LocalAdvertisement(new SynchronizationContext());
        try
        {
            var result = await advertisement.Publish(binding.Interface, binding.Address,
                new CancellationToken(canceled: true)).WaitAsync(TimeSpan.FromSeconds(8));
            return result is (0, 0) ? "Windows DNS-SD registration and removal passed."
                : $"Windows DNS-SD registration not verified. Register status {result.Register}, removal status {result.Remove}.";
        }
        catch (TimeoutException) { return "Windows DNS-SD registration not verified. Native callback timed out."; }
    }

    // Distinct A records allow a machine with Ethernet and Wi-Fi to advertise
    // only addresses that are reachable on the interface receiving the query.
    internal static string ServiceLabel(string name, uint index, IPAddress address) =>
        $"{name}-{index}-{Convert.ToHexString(address.GetAddressBytes()).ToLowerInvariant()}";

    public void Dispose()
    {
        SetEnabled(false);
        disposed = true;
    }

    const int RequestPending = 9506;
    readonly record struct Completion(int Status, nint Instance);

    [StructLayout(LayoutKind.Sequential)]
    struct Request
    {
        public uint Version;
        public uint InterfaceIndex;
        public nint Instance;
        public nint Callback;
        public nint Context;
        public nint Credentials;
        public int Unicast;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void RegistrationCallback(int status, nint context, nint instance);

    static readonly RegistrationCallback Callback = Complete;
    static readonly nint CallbackPointer = Marshal.GetFunctionPointerForDelegate(Callback);

    static void Complete(int status, nint context, nint instance)
    {
        var handle = GCHandle.FromIntPtr(context);
        var completion = (TaskCompletionSource<Completion>)handle.Target!;
        completion.SetResult(new Completion(status, instance));
    }

    static async Task<Completion> ChangeRegistration(uint index, nint instance, bool remove)
    {
        var completion = new TaskCompletionSource<Completion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<Request>());
        var handle = GCHandle.Alloc(completion);
        var request = new Request
        {
            Version = 1, InterfaceIndex = index, Instance = instance,
            Callback = CallbackPointer, Context = GCHandle.ToIntPtr(handle)
        };
        try
        {
            Marshal.StructureToPtr(request, buffer, false);
            int status = remove ? Deregister(buffer, 0) : Register(buffer, 0);
            return status == RequestPending ? await completion.Task.ConfigureAwait(false) : new Completion(status, 0);
        }
        finally
        {
            handle.Free();
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsServiceConstructInstance", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern nint Construct(string service, string host, ref uint ipv4, nint ipv6, ushort port,
        ushort priority, ushort weight, uint properties, nint keys, nint values);

    [DllImport("dnsapi.dll", EntryPoint = "DnsServiceRegister", ExactSpelling = true)]
    static extern int Register(nint request, nint cancel);

    [DllImport("dnsapi.dll", EntryPoint = "DnsServiceDeRegister", ExactSpelling = true)]
    static extern int Deregister(nint request, nint cancel);

    [DllImport("dnsapi.dll", EntryPoint = "DnsServiceFreeInstance", ExactSpelling = true)]
    static extern void Free(nint instance);
}
