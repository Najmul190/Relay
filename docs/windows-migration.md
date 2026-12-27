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
For a connection timeout, check that a Relay process owns the TCP listener on port
48731 and that the Wi-Fi or Ethernet connection category matches the firewall rule.
For an already paired installation, stop here if the identity file is missing or the script reports neither a legacy pairing nor additional paired phones and investigate under which account Relay has been running.
The script reports presence only because those files are sensitive.

## Stage and switch

1. Download `Relay-Windows` from a successful **Build and test Windows** run.
   Extract the inner `Relay-Windows.zip` into a dedicated directory such as
   `%LOCALAPPDATA%\Programs\Relay`. Keep the entire publish output together.
   Install the .NET 8 Desktop and ASP.NET Core runtimes if needed.
2. Wait for active transfers to finish. Quit Relay from its tray menu and check
   that the old process has exited. Keep its executable directory intact.
3. Start the new `Relay.exe` under your usual Windows account. The tray should
   show the existing paired iPhones. If it asks you to pair, quit and inspect the
   profile paths before proceeding.
4. When Relay asks for Windows Firewall access, confirm the displayed executable
   path and approve the Windows administrator prompt. Relay adds an inbound
   allow rule for that executable on TCP 48731, scoped to the Private profile
   and Local subnet. To retry later, use **Allow Relay through Windows Firewall**
   in the tray. Keep the old rule until the switch is verified.
5. If you use sign-in startup or Explorer integration, choose **Enable sign-in
   startup and Explorer menu** from the new tray icon to repoint both entries.
   Run the inspection script again and confirm the new paths and the scoped rule.
6. Transfer a small file each way using the existing iPhone pairing. Check that
   the files open and that collected deliveries leave the Windows queue. If you
   enabled startup, sign out and back in and repeat a transfer with Relay in
   the tray. Once verified, disable the original firewall rule.

## Roll back or update

The original Windows pairing remains compatible with older Relay executables. Devices added through the new **Paired iPhones** screen and their queues are available in builds that support multiple iPhones. Removing the original phone revokes it in both versions. An older build cannot use a pairing while it is restricted to one transfer direction. Its pending items stay in place until you return to a compatible build.

To roll back, quit the new tray, re-enable the original rule if needed, and start
the original executable. Restore the integration settings from that tray if you
use them. Disable the new rule while using the original executable. Leave the
Relay profile and inbox in place throughout.

### Apply a Windows update at the same path

1. Download the Windows artifact from the intended successful GitHub Actions run.
   Extract the outer artifact into a directory outside the installed program.
   Keep `Relay-Windows.zip` and `Update-RelayInstallation.ps1` together there.
2. Get the expected SHA-256 for the **inner** `Relay-Windows.zip` from that run's
   summary. The artifact also includes a checksum file for reference. Use the
   trusted Actions summary to verify the package.
3. Finish any transfers and quit Relay. Open PowerShell in the artifact directory
   under your usual Windows account. Substitute the actual physical installation
   path and the expected hash.

   ```powershell
   .\Update-RelayInstallation.ps1 `
       -InstallDirectory "$env:LOCALAPPDATA\Programs\Relay" `
       -PackagePath .\Relay-Windows.zip `
       -ExpectedSha256 '<64-character SHA-256 from the run summary>'
   ```

   Add `-WhatIf` to preview the target and source paths. The updater verifies
   the ZIP during the update, stages a complete copy and retains the previous
   program in a sibling directory ending in `.previous`. Later updates keep
   older backups as `.backup-*`. A signed installation requires a replacement
   with valid timestamped signatures on both Relay binaries from the same certificate. See the [signing guide](windows-signing.md) for maintainer instructions.

4. Start Relay from the same executable path and test both transfer directions.
   Keeping the path lets the existing startup commands and firewall rule
   continue to apply.

### Restore the previous program

Quit Relay and run the following from outside the install directory. This also
recovers the executable path if the computer shut down between the two directory
renames. If a current program exists, the script retains it in a sibling
directory ending in `.replaced-*`.

```powershell
.\Update-RelayInstallation.ps1 -InstallDirectory "$env:LOCALAPPDATA\Programs\Relay" -Rollback
```

The updater leaves the profile, inbox, firewall and startup settings in place.
Windows preview packages are unsigned. If PowerShell policy prevents the helper
from running, follow your organization's policy and use a manual program-folder
backup and swap at the same executable path.
