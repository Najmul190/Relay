# Relay

A local Windows and iPhone file transfer prototype. A Windows PC can pair with multiple iPhones. Each iPhone has its own delivery queue. Transfers use HTTPS on TCP 48731 with a pinned PC certificate and a random credential shared by the iPhone app and its Share Sheet extension. No account, cloud relay or external discovery service is involved in transfers.

## Windows

Choose a successful run of [Build and test Windows](https://github.com/Najmul190/Relay/actions/workflows/windows.yml) for the commit you want to test. Download the **Relay-Windows** artifact and extract its `Relay-Windows.zip` into a permanent folder. Run Relay.exe with the .NET 8 Desktop and ASP.NET Core runtimes installed. Allow Windows Firewall access only on your private home network. Keep your PC awake and signed in.

Use the [Windows migration guide](docs/windows-migration.md) to inspect and move an existing tray installation with its pairing intact. The **Build and test Windows** workflow publishes an unsigned preview ZIP. Maintainers can prepare a signed release using the [Windows signing guide](docs/windows-signing.md).

Double-click the tray icon to see pending and received files, along with sent and cancelled deliveries. Open **Paired iPhones** to add, rename, remove or set transfer permissions for a phone. You can allow sending to the PC, receiving from the PC, or both. Turning off receiving pauses existing deliveries until you re-enable it. A response already streaming can finish. When several iPhones are paired, choose a recipient for each send. Drop files or folders into the window to queue them. Failed file and folder sends remain in history after Relay restarts. Select one to retry using its current source file and original iPhone. Dismissing a failure or clearing history leaves original files, received files and pending deliveries in place.

Select a received file and choose **Show in Explorer**, or press Enter with the row focused. Explorer opens the containing folder and selects the file so you can open, move or rename it there. For a received text file up to 1 MB, choose **Copy text** or press Ctrl+C in the list. If the file contains a single web address, right-click it and choose **Open web link** to review the destination before opening it.

Use **Show** to filter the Windows list. **Pending** includes paused deliveries and staged copies from removed phones. **Received** shows files saved on the PC, and **History** shows sent, cancelled and failed attempts. Use **Search filenames** or press Ctrl+F to narrow the selected view. Clear the field to restore that view.

Choose **Send clipboard** in the transfer window to queue copied text or a link. Ctrl+Shift+V also works in the transfer window when the filename search field is out of focus.

Use the tray menu to enable startup and Explorer integration. This is opt-in and reversible from the same menu. Windows 11 lists the send action under Show more options. The PC queues a local copy of each file and turns folders into ZIPs. Allow space for the copies. Open Relay on your iPhone to collect them into Files → On My iPhone → Relay.

## iPhone

The iOS 17+ client requires an iPhone with A12 or newer for QR scanning. GitHub Actions built the app and its Share Sheet extension on a hosted Mac. SideStore signing and transfers on physical devices still need testing.

1. Sign into GitHub in Safari and open [Build iPhone packages](https://github.com/Najmul190/Relay/actions/workflows/iphone.yml). Select a successful run with the same commit as the Windows build. Download **Relay-SideStore** from Artifacts and unzip it in Files. The artifact contains `Relay.ipa` and its SHA-256 checksum. For a fresh IPA, run the workflow manually under Actions. No local Mac or Apple credentials in GitHub are needed.
2. Install that IPA directly in SideStore and choose **Keep App Extensions**. The main app and extension need the same App Group. Free developer signing generally requires refreshing within seven days. LiveContainer guest apps cannot register a Share Sheet extension.
3. Choose Pair iPhone in the Windows tray and select your PC's Wi-Fi or Ethernet IPv4 address. Scan the QR in Relay within three minutes. Grant local network and camera access. Keep the QR private.
4. In Photos, Safari or Files, share an item to Relay. Keep the Share Sheet open until delivery finishes. Received files appear under Downloads/Relay on Windows.
5. For text and links, share them as text files and use Copy latest received text on Windows. In the other direction, use Send clipboard text on Windows. Touch and hold the received file on iPhone for **Copy text** or **Preview file**. If a text file contains a single web address, tap its row to check the destination and choose **Open link**. Neither device monitors the clipboard.

Use **Search filenames** under **Received** to find a file by any part of its name. Each row shows the local file date and size when available.

When sending to a PC, Relay replaces characters that Windows blocks in filenames and adjusts reserved names such as `AUX.txt`. The file on your iPhone keeps its original name.

### LiveContainer testing

Download the Relay-LiveContainer artifact from Build iPhone packages. Extract it in Files and import the IPA into LiveContainer. The title reads “Relay · Local”. This variant uses a separate identity, keeps pairing data in its own Application Support directory and omits the inbound Share Sheet extension. Enable Local Network for LiveContainer. Use Send files to import a temporary copy or Send photos or videos to select media directly. Leave enough free space for copies of the selected files. If Open stalls in LiveContainer, long-press Relay in the guest list, open Settings and enable Fix File Picker if available. Tap a received file to export it. LiveContainer and SideStore use separate pairings and queues. Give each a distinct label under Paired iPhones before sending.

## Resource usage

The PC keeps a tray icon and a listening socket ready at sign-in. Windows queues the first connection while Relay starts HTTPS on the same socket. After that, the server stays loaded. The queue count refreshes on opening the menu. Transfers and notifications are event-driven. The app does not periodically scan your files or clipboard.

To benchmark, build Release and run `python Windows/measure.py`. This launches two short-lived tray processes on loopback with isolated temporary data. One stays idle and the other takes an authenticated 32 MiB test upload in 4 MiB chunks. The script checks every byte and reports upload throughput through the final server response, the largest private memory sample taken at a chunk boundary, and ten-second idle CPU samples. Loopback throughput measures the receiver on that machine. Measure Wi-Fi throughput on the target devices. Private memory measures process-specific committed memory. Working set includes shared runtime and system pages.

## Recovery and limitations

- If the PC changes IP address, Relay tries to find it over Bonjour on the same local network. The advertised address only takes effect after the saved certificate and existing pairing are verified. If the network blocks multicast DNS, enter the new IPv4 address under Connection or use a DHCP reservation.
- If pairing was interrupted, use **Check previous pairing** on iPhone. To revoke a pairing, remove the phone under **Paired iPhones** on Windows. Removing the PC on the phone alone leaves the Windows pairing intact.
- During an active transfer, Relay tries to reconnect and continue from the confirmed upload or download offset. If the PC stays unavailable, retry by selecting the same unchanged file with the same name from the same app or extension, or check for deliveries to resume a download. Uploads hash the file first. The Share Sheet may rename or convert media, which can prevent resume. For large files use the in-app picker. ZIP iPhone folders in Files before sending. Windows folder sends reject linked items and folders containing Relay’s private data.
- Matching current builds verify a SHA-256 checksum before saving a transfer. Earlier versions can still transfer using their original protocol.
- If Relay can’t verify an iPhone download, it discards that copy and continues with the other files. Check for deliveries to retry it. Updated Windows builds mark the reported queue entry **Check copy**. Choose **Restore from file** and select an identical copy of the original. This action requires a recorded checksum.
- Queued files stay on disk until acknowledged. If you remove a phone, select an **Undelivered** row in the Windows window and choose **Save local copy** to recover its staged file. You can then choose **Discard copy** to free the space. The phone stays revoked. Partial uploads, receipts, old queues and the PC identity live under %LOCALAPPDATA%/Relay. Keep this folder private.
- An **unavailable** queue count means Windows could not read or match a queued entry and its staged file. If the record is readable, the file and recipient appear under **Pending**. Choose **Restore from file** and select a byte-for-byte copy of the original when the delivery has a checksum. The iPhone can then resume the same delivery. For a folder, use the identical ZIP if you have it. If the copy can’t be restored, choose **Cancel delivery** and send the original again. Relay keeps unreadable records and any staged bytes in `%LOCALAPPDATA%\Relay\queue`.
- This is an early build for a trusted home LAN. Only private, link-local and loopback IPv4 clients are accepted. Do not forward the port. Startup, Explorer, camera, signing, App Group access and physical device transfers still need end-to-end verification.

## Developer checks

Run these commands from the repository root with the .NET 8 or 9 SDK.

~~~powershell
dotnet build Windows/Relay.csproj -c Release
dotnet Windows/bin/Release/net8.0-windows/Relay.dll --test
dotnet publish Windows/Relay.csproj -c Release -o dist/Relay
~~~

The self-test uses an ephemeral loopback HTTPS listener and temporary storage. It covers authorization, single-use pairing, upload offsets, name collisions, path rejection, range downloads, revocation, queue isolation, ZIP delivery and acknowledgement.

See the [release checklist](docs/release-checklist.md) for hosted and physical-device acceptance checks.

## First end-to-end test

1. Pair two devices once, with explicit approval from the owner.
2. Close the PC window, restart Windows and sign in.
3. Send a photo to the PC. Verify that the sender gets a delivery confirmation only after the complete photo is saved. No repeated PIN or foreground PC window should be required.
4. Change the sender's local IP and send another photo with the same filename. Verify that both originals survive.
5. Revoke the sender on the PC. Verify that it can no longer send, even if it uses the same name and address.

## Trust and file safety

- Bind trust to a persistent device identity. Names and network addresses are only hints for finding a device.
- Authenticate both ends and encrypt file contents and metadata in transit.
- Let the owner review and revoke devices locally. Never silently replace a paired identity.
- Keep incoming files inside the chosen destination. Preserve existing files and never execute a received file.
- Show incomplete transfers separately from delivered files. Explain failures such as low disk space or an unreachable receiver on the sending device.

