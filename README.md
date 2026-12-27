<img align="right" width="80" height="80" alt="Relay app icon" src="https://raw.githubusercontent.com/Najmul190/Relay/1a630b4e344bcb936b1c737fe1ce79a80b84de82/iOS/App/Assets.xcassets/AppIcon.appiconset/Relay.png">

# Relay

**Send files, photos, and clipboard text between Windows and iPhone over your local network.**

Pair once by scanning a QR code. After that, send to your PC from the iPhone app or Share Sheet, or queue something on Windows and pick it up the next time you open Relay on your phone. Transfers stay on your LAN without a Relay account or a cloud relay.

## Try the preview

| Platform | Download |
| --- | --- |
| **Windows** | Preview 93 · `Relay-Windows.zip` in the **Relay-Windows** artifact. [Windows build and results](https://github.com/Najmul190/Relay/actions/runs/52117459247) |
| **iPhone with SideStore** | Build 105 · `Relay.ipa` in **Relay-SideStore**. Includes the Share Sheet extension. [iPhone build and results](https://github.com/Najmul190/Relay/actions/runs/52117458121) |
| **iPhone with LiveContainer** | Build 105 · `Relay-LiveContainer.ipa` in **Relay-LiveContainer**. Runs as a standalone guest with in-app sending and receiving. [iPhone build and results](https://github.com/Najmul190/Relay/actions/runs/52117458121) |

Sign in to GitHub to download the artifacts. Both workflows built commit `1c22784` and list the package SHA-256 in their summaries. On Windows, you can check any of the three packages with `Get-FileHash -Algorithm SHA256 -LiteralPath '<package path>'`. [Preview source commit](https://github.com/Najmul190/Relay/commit/1c227846aeca6364233077f7312f00ad9d6ac4fa)

**Preview status.** Hosted Windows transfer, UI, update, and rollback checks passed, along with 40 iPhone simulator tests. The Windows ZIP is unsigned, the iPhone packages use sideloading, and physical-device acceptance and production signing are pending. GitHub Actions artifacts expire. [Release checklist](https://github.com/Najmul190/Relay/blob/codex/relay-installation/docs/release-checklist.md)

## Get started

1. **Start Relay on Windows.** Install the .NET 8 Desktop Runtime and ASP.NET Core Runtime, then extract the inner `Relay-Windows.zip` to a permanent folder and run `Relay.exe`. If prompted on a trusted Private network, approve Relay’s Windows Firewall rule for the current executable. If Relay is already installed, follow the migration guide to preserve pairing, queued transfers, and received files. [.NET 8 downloads](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) · [Windows migration guide](https://github.com/Najmul190/Relay/blob/codex/relay-installation/docs/windows-migration.md)
2. **Install Relay on iPhone.** Use iOS 17 or later. With SideStore, install `Relay.ipa` and choose **Keep App Extensions**. With LiveContainer, import the guest IPA and allow Local Network access for LiveContainer. The guest appears as **Relay · Local** and has a separate pairing. If its Files picker stalls, enable **Fix File Picker** in the guest’s settings if available.
3. **Pair on the same network.** In the Windows tray, choose **Pair iPhone** and select the PC’s Wi-Fi or Ethernet IPv4 address. In Relay on iPhone, tap **Scan QR code** and allow camera and local network access. QR scanning requires an A12 or newer iPhone. Treat the pairing QR as a credential.
4. **Send a file both ways.** Send from **Files** or **Photos and videos** in the iPhone app. On Windows, double-click the tray icon, then use **Send files** or drag a file into the transfer window. Open Relay on the phone to collect the delivery. Keep the PC awake and signed in.

Files from iPhone land in `Downloads\Relay` on Windows. SideStore saves incoming files under **Files → On My iPhone → Relay**. In LiveContainer, open a received file in Relay to export it.

## If connecting times out

1. Keep Relay running in the Windows tray. Connect both devices to the same home network and avoid guest Wi-Fi. On iPhone, open **Settings → Privacy & Security → Local Network** and allow **Relay** for SideStore or **LiveContainer** for the guest app.
2. In the Windows tray, open **Pair iPhone** and pick the IPv4 address of the Wi-Fi or Ethernet adapter on that network. If your iPhone is already paired and shows a different address, update it under **Connection** and keep the existing pairing.
3. In Windows PowerShell, run `Test-NetConnection -ComputerName <PC-IP> -Port 48731` with that IPv4 address. A failed TCP test means the PC itself could not reach the listener at that address. A successful test confirms the local listener responds, so continue checking the firewall and the path from the phone.
4. If you moved Relay to a new folder, use **About Relay** in the tray to find the executable in use. The Windows artifact includes the read-only `Inspect-RelayInstallation.ps1` diagnostic. On a trusted Private network, use **Allow Relay through Windows Firewall** in the tray. Relay asks for Windows administrator approval before adding an inbound rule for that executable on TCP `48731` from the local subnet. [Windows migration and firewall steps](https://github.com/Najmul190/Relay/blob/codex/relay-installation/docs/windows-migration.md)
5. To check the path from the phone, open `https://<PC-IP>:48731/health` in Safari using the same IPv4 address. A certificate warning indicates Safari reached an HTTPS listener. Close the page at the warning. If Safari also times out, check the firewall rule and whether the network isolates devices from each other.

## Everyday use

- **Send to several iPhones.** Name your phones and set each one’s send and receive permissions under **Paired iPhones**. Relay keeps a separate queue for each phone.
- **Send files and folders from Windows.** Use the tray, drag and drop, or enable startup and Explorer integration in the tray menu. On Windows 11, look under **Show more options** for the Explorer action. Relay stages a local copy and sends folders as ZIP files.
- **Share a note or link.** On Windows, choose **Send clipboard** or press **Ctrl+Shift+V** outside filename search. On iPhone, use **Clipboard** or share directly from another app with SideStore. Relay reads the clipboard when you ask it to send. Both apps let you review a received link before opening it.
- **Find and recover transfers.** Search received filenames on iPhone or press **Ctrl+F** in the Windows transfer window. Windows history shows sent, cancelled, and failed sends, including failed sends that you can retry from the original file.

## Recovery and privacy

- **Interrupted send:** Choose the same unchanged file again to resume an iPhone upload. Use **Check for deliveries** on iPhone to resume a download. For a large photo or video, use the in-app picker to keep the file representation consistent across attempts.
- **PC address changed:** Relay can rediscover the paired PC over Bonjour. If multicast discovery is unavailable, enter the new IPv4 address under **Connection** on the iPhone.
- **Unavailable or damaged queued copy:** On Windows, choose **Restore from file** on the delivery and select an identical copy. Relay checks it against the recorded checksum and keeps the delivery ID so pickup can resume.
- **Local access:** Relay authenticates paired phones, pins the PC’s HTTPS certificate on iPhone, and verifies transfer checksums between matching builds. Use Relay on a trusted local network and keep TCP `48731` off the public internet. Revoke a phone under **Paired iPhones** on Windows.

## Build and test

The Windows tray app uses .NET and WinForms. The iPhone app uses SwiftUI, with a UIKit Share Sheet extension. The preview source and its build workflows are on the [development branch](https://github.com/Najmul190/Relay/tree/codex/relay-installation).

From the repository root on Windows with the .NET 8 SDK:

```powershell
dotnet build Windows/Relay.csproj -c Release
dotnet Windows/bin/Release/net8.0-windows/Relay.dll --test
python Windows/measure.py
```

The benchmark transfers 32 MiB over loopback and reports throughput, private memory, and ten seconds of idle CPU. The iPhone workflow builds both packages on macOS. Enable `simulator_tests` to run the UI and HTTPS integration tests. [Windows workflow](https://github.com/Najmul190/Relay/actions/workflows/windows.yml) · [iPhone workflow](https://github.com/Najmul190/Relay/actions/workflows/iphone.yml) · [Windows signing guide](https://github.com/Najmul190/Relay/blob/codex/relay-installation/docs/windows-signing.md)
