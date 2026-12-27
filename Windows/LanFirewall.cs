using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

static class LanFirewall
{
    const int PrivateProfile = 2;
    const int Inbound = 1;
    const int Tcp = 6;
    const int AnyProtocol = 256;
    const int Block = 0;
    const int Allow = 1;
    const int UacCancelled = 1223;

    internal enum Access { NoPrivateNetwork, Blocked, Allowed, ApprovalRequired, Unknown }

    internal static Access Check(string executable)
    {
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!;
            dynamic policy = Activator.CreateInstance(policyType)!;
            if ((policy.CurrentProfileTypes & PrivateProfile) == 0)
                return Access.NoPrivateNetwork;
            if (!policy.FirewallEnabled[PrivateProfile])
                return Access.Allowed;
            if (policy.BlockAllInboundTraffic[PrivateProfile])
                return Access.Blocked;

            var allowed = false;
            foreach (dynamic rule in policy.Rules)
            {
                if (!rule.Enabled || rule.Direction != Inbound || (rule.Profiles & PrivateProfile) == 0)
                    continue;
                string? application = rule.ApplicationName;
                if (string.IsNullOrEmpty(application) ||
                    !string.Equals(Environment.ExpandEnvironmentVariables(application), executable, StringComparison.OrdinalIgnoreCase))
                    continue;

                int protocol = rule.Protocol;
                if (protocol != Tcp && protocol != AnyProtocol)
                    continue;
                string? ports = protocol == Tcp ? rule.LocalPorts : null;
                if (!IncludesRelayPort(ports))
                    continue;

                if (rule.Action == Block)
                    return Access.Blocked;
                if (rule.Action == Allow && AllowsLocalSubnet((string?)rule.RemoteAddresses))
                    allowed = true;
            }
            return allowed || policy.DefaultInboundAction[PrivateProfile] == Allow ? Access.Allowed : Access.ApprovalRequired;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or COMException or Win32Exception or RuntimeBinderException)
        {
            return Access.Unknown;
        }
    }

    internal static Task<Access> CheckAsync(string executable) => Task.Run(() => Check(executable));

    static bool IncludesRelayPort(string? ports)
    {
        if (string.IsNullOrEmpty(ports) || ports == "*")
            return true;
        foreach (var port in ports.Split(',', StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(port, out int single) && single == Hub.Port)
                return true;
            var range = port.Split('-', 2);
            if (range.Length == 2 && int.TryParse(range[0], out int low) && int.TryParse(range[1], out int high)
                && low <= Hub.Port && Hub.Port <= high)
                return true;
        }
        return false;
    }

    internal static bool AllowsLocalSubnet(string? addresses) =>
        string.IsNullOrWhiteSpace(addresses) || addresses.Split(',', StringSplitOptions.TrimEntries)
            .Any(address => address == "*" || address.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase));

    internal static ProcessStartInfo CreateAllowCommand(string executable)
    {
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var argument in new[]
        {
            "advfirewall", "firewall", "add", "rule", "name=Relay (Private local network)",
            "dir=in", "action=allow", $"program={executable}", "profile=private",
            "protocol=TCP", $"localport={Hub.Port}", "remoteip=LocalSubnet", "edge=no", "enable=yes"
        })
            command.ArgumentList.Add(argument);
        return command;
    }

    public static async Task OfferAccess(bool automatic)
    {
        try
        {
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("Relay could not identify its executable.");
            if (!string.Equals(Path.GetFileName(executable), "Relay.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!automatic)
                    StudioDialog.Info("Relay firewall access", "Launch Relay.exe directly to set up its firewall access.");
                return;
            }
            var access = await CheckAsync(executable);
            if (access != Access.ApprovalRequired)
            {
                if (!automatic)
                    StudioDialog.Info("Relay firewall access", access switch
                    {
                        Access.NoPrivateNetwork => "Connect Windows to a trusted network with a Private profile, then try again.",
                        Access.Blocked => "Windows Firewall has an inbound block that may prevent Relay connections. Ask your Windows administrator to review it.",
                        Access.Unknown => "Could not inspect Windows Firewall rules with the current permissions. Verify inbound TCP 48731 manually if connections time out.",
                        _ => "Windows Firewall settings already allow this copy of Relay on Private networks. Check the connection from your iPhone."
                    });
                return;
            }

            var approved = StudioDialog.Confirm(
                "Relay firewall access",
                $"Allow this copy of Relay to receive connections from the local subnet on Private networks? Windows will ask for administrator approval for TCP port {Hub.Port}.",
                confirmLabel: "Allow access",
                cancelLabel: "Not now",
                detail: executable);
            if (!approved)
                return;

            using var process = Process.Start(CreateAllowCommand(executable))
                ?? throw new InvalidOperationException("Windows could not open firewall setup.");
            await process.WaitForExitAsync();
            var verified = await CheckAsync(executable);
            if (process.ExitCode != 0 || verified == Access.ApprovalRequired || verified == Access.Blocked)
                throw new InvalidOperationException("Windows could not confirm the Relay firewall rule. Check Windows Firewall policy and try again.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == UacCancelled)
        {
            // The action remains available after the user dismisses UAC.
        }
        catch (Exception error) when (error is UnauthorizedAccessException or COMException or Win32Exception or InvalidOperationException or RuntimeBinderException)
        {
            StudioDialog.Info("Relay firewall access", error.Message);
        }
    }
}
