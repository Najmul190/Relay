<img align="right" width="80" height="80" alt="Relay app icon" src="https://raw.githubusercontent.com/Najmul190/Relay/1a630b4e344bcb936b1c737fe1ce79a80b84de82/iOS/App/Assets.xcassets/AppIcon.appiconset/Relay.png">

# Relay

**Send files, photos, screenshots, and clipboard text between Windows and iPhone over your local network.**

Pair once by scanning a QR code (or pasting a pairing code). After that, send to your PC from the iPhone app or Share Sheet, or queue items on Windows for instant pickup on your phone. Transfers stay on your LAN with pinned HTTPS, SHA-256 verification, and zero cloud accounts.

## Key features

- **Multi-device pairing:** Pair multiple iPhones or iPads, target a specific device or send to all paired devices, and revoke individual devices at any time.
- **Instant foreground delivery & Bonjour auto-discovery:** Windows advertises `_relay._tcp.local.` over mDNS so iPhone automatically rediscovers your PC if its DHCP IP changes, and streams live queue events over SSE while the iPhone app is open.
- **End-to-end integrity & resumable transfers:** Chunked 4 MiB transfers with automatic transient retry, single-pass SHA-256 verification, and screen/system keep-awake during active transfers.
- **Rich clipboard, notes & media:** Send files, zipped folders (OneDrive-compatible), screenshots/images, URLs, and notes in both directions. Inline short messages open directly with one-click Copy, Open Link, and Save as `.txt`.
- **Hardened local security:** DPAPI-encrypted TLS private key on Windows, Keychain / backup-excluded credential storage on iOS, constant-time auth checks, `/pair` rate limiting, Mark-of-the-Web tagging, and executable-file open confirmation.

## Get started

1. **Start Relay on Windows.** Install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) and ASP.NET Core Runtime, extract `Relay-Windows.zip` to a permanent folder, and run `Relay.exe`. Approve the scoped Private-network Windows Firewall rule (TCP `48731`, local subnet) when prompted.
2. **Install Relay on iPhone (iOS 17+).**
   - **SideStore:** Install `Relay.ipa` and choose **Keep App Extensions** for Share Sheet support.
   - **LiveContainer:** Import `Relay-LiveContainer.ipa` and allow Local Network access for LiveContainer.
3. **Pair on the same network.** Open Relay on Windows, pick your Wi-Fi or Ethernet adapter, and scan the QR code in Relay on iPhone (or click **Copy pairing code** and choose **Enter pairing code manually** on iPhone). Treat pairing codes as credentials.
4. **Send both ways.**
   - **Windows → iPhone:** Drag and drop files/folders into Relay, use **Send files / Send folder / Send clipboard**, press **Ctrl+V** (or **Ctrl+Shift+V**), compose a quick note (**Ctrl+N** / **Ctrl+Enter**), or enable Explorer right-click integration in Settings.
   - **iPhone → Windows:** Send from **Files**, **Photos**, **Clipboard** (images, links, or text), **Quick note**, or the iOS **Share Sheet**.

Files from iPhone land in `Downloads\Relay` (customizable in Settings). On iPhone, SideStore saves incoming files under **Files → On My iPhone → Relay** and can auto-save photos/videos to your Photos library.

## Keyboard shortcuts (Windows)

| Shortcut | Action |
| --- | --- |
| `Win+Shift+O` *(rebindable)* | Open / focus Relay from anywhere in Windows |
| `Ctrl+V` / `Ctrl+Shift+V` | Send copied files, screenshots, or text from clipboard |
| `Ctrl+N` | Focus the quick note / link composer |
| `Ctrl+Enter` | Send the quick note |
| `Ctrl+F` | Filter received files by filename |
| `Esc` | Clear filter, leave Settings/Pairing, or minimize to tray |

## If connecting times out

1. Confirm Relay is running in the Windows tray and both devices are on the same home Wi-Fi/LAN (not guest Wi-Fi).
2. On iPhone, check **Settings → Privacy & Security → Local Network** and allow **Relay** (or **LiveContainer**).
3. In iPhone **Settings**, tap **Find PC** to rediscover the PC over Bonjour, or update the IPv4 address manually.
4. On Windows, verify your network profile is set to **Private** and click **Allow firewall** in Settings (or test locally with `Test-NetConnection -ComputerName <PC-IP> -Port 48731`).

## Build and test

The Windows app uses .NET 8 WPF (with a WinForms tray icon) and Kestrel HTTPS. The iPhone app uses SwiftUI with a UIKit Share Sheet extension.

From the repository root on Windows with the .NET 8 SDK:

```powershell
dotnet build Windows/Relay.csproj -c Release
dotnet Windows/bin/Release/net8.0-windows/Relay.dll --test
python Windows/measure.py
```

The iPhone workflow ([.github/workflows/iphone.yml](.github/workflows/iphone.yml)) builds both `Relay.ipa` (SideStore) and `Relay-LiveContainer.ipa` on macOS via XcodeGen. The Windows workflow ([.github/workflows/windows.yml](.github/workflows/windows.yml)) builds, runs the full integration test suite, and packages `Relay-Windows.zip`.
