# Move Relay to a permanent Windows location

Relay's certificate, phone pairing, pending deliveries and partial uploads live under
`%LOCALAPPDATA%\Relay`. Received files live under `%USERPROFILE%\Downloads\Relay`.
Keep both directories in place and run Relay under the same Windows account.
The executable directory can move independently.

## Inspect the working installation

From the repository root, run this as the Windows user who normally runs Relay.

```powershell
.\Windows\Inspect-RelayInstallation.ps1
```

Record the executable in use, the sign-in and Explorer commands, and the matching rule's
program path, enabled state, profile, port and remote scope. The rule can point to the
physical executable on another drive when the launch path goes through a junction.
For an already paired installation, stop here if the identity file is missing or the script reports neither a legacy pairing nor additional paired phones and investigate under which account Relay has been running.
The script reports presence only because those files are sensitive.

## Stage and switch

1. Download `Relay-Windows` from a successful **Build and test Windows** run.
   Extract the inner `Relay-Windows.zip` into a dedicated directory such as
   `%LOCALAPPDATA%\Programs\Relay`. Keep the entire publish output together.
   Install the .NET 8 Desktop and ASP.NET Core runtimes if needed.
2. In Windows Defender Firewall with Advanced Security, add an inbound Allow rule
   for the new executable with protocol TCP, local port 48731, Private profile,
   and remote address Local subnet. Use the full physical path. This step requires
   administrator privileges. Keep the old rule until the switch is verified.
3. Wait for active transfers to finish. Quit Relay from its tray menu and check
   that the old process has exited. Keep its executable directory intact.
4. Start the new `Relay.exe` under your usual Windows account. The tray should
   show the existing paired iPhones. If it asks you to pair, quit and inspect the
   profile paths before proceeding.
5. If you use sign-in startup or Explorer integration, choose **Enable sign-in
   startup and Explorer menu** from the new tray icon to repoint both entries.
   Run the inspection script again and confirm the new paths and the scoped rule.
6. Transfer a small file each way using the existing iPhone pairing. Check that
   the files open and that collected deliveries leave the Windows queue. If you
   enabled startup, sign out and back in and repeat a transfer with Relay in
   the tray. Once verified, disable the original firewall rule.

## Roll back or update

The original Windows pairing remains compatible with older Relay executables. Devices added through the new **Paired iPhones** screen and their queues are available in builds that support multiple iPhones. Removing the original phone revokes it in both versions.

To roll back, quit the new tray, re-enable the original rule if needed, and start
the original executable. Restore the integration settings from that tray if you
use them. Disable the new rule while using the original executable. Leave the
Relay profile and inbox in place throughout.

For future updates, stage the new package first. Quit Relay and back up the
current program files before swapping in the entire new publish directory at the
same executable path. Restart and repeat the transfer checks. Keeping that path
lets the existing startup commands and firewall rule continue to apply.
