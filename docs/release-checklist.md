# Relay release checklist

## Current preview acceptance

Use Windows `1.0.0-preview.93` and iPhone `0.1.0` build `105`. Both runs built `1c227846aeca6364233077f7312f00ad9d6ac4fa`. The run summaries list the SHA-256 for each package.

| Check | Result |
| --- | --- |
| Windows transfer, UI, firewall rule configuration, update and rollback tests | Passed. The 32 MiB loopback upload measured 76.6 MiB/s. The tray used 11.9 MiB of private memory while idle, with 0.0 ms CPU recorded in the 10-second idle sample. [Windows run](https://github.com/Najmul190/Relay/actions/runs/52117459247) |
| iPhone packaging and simulator tests | Both IPAs built. All 40 tests passed, including pairing and interrupted HTTPS transfers. [iPhone run](https://github.com/Najmul190/Relay/actions/runs/52117458121) |
| Existing Windows installation and iPhone on the same LAN | The maintainer confirmed a small file sent and opened successfully in both directions using the existing pairing after correcting Windows Firewall. Installed build numbers and IPA variant still need confirmation. |
| Physical SideStore, Share Sheet, Photos, and transfer recovery | Pending. Record the tested iPhone model, iOS version, each IPA variant, and the results below. |
| Production Windows signing | Pending. Verify the signed candidate on an independent Windows PC. [Signing guide](windows-signing.md) |

If the timeout returns, start with the installed `Relay.exe` and the read-only `Inspect-RelayInstallation.ps1` in the **Relay-Windows** artifact. Record the executable path, whether it owns the listener on TCP `48731`, and whether the firewall rule applies to that executable and the active network profile. Compare the PC address with the one in Relay on iPhone, then record whether Safari on the same phone reaches the HTTPS listener. Keep the existing pairing in place during these checks. [Connection timeout steps](../README.md#if-connecting-times-out)

## Hosted checks

- Run **Build and test Windows**. Verify the transfer self-test, including upload resume and download ranges beyond 4 GiB on a sparse fixture, recovery across receiver restarts, and recovery after cancellation partway through a request body. Check the transfer-window smoke test, packaging and signing preflight, in-place update and rollback, and the 32 MiB benchmark. Compare private memory and idle CPU on equivalent hardware and builds.
- Run **Build iPhone packages** with simulator tests enabled. Verify the first-run screen and the real HTTPS round trip against the shared Relay server code on the hosted Mac. The test checks pairing, a mismatched certificate, and 64 MiB plus a short final chunk in each direction. It recreates the client after cancelling a partial download, drops an accepted upload chunk's response, a download range request and the final acknowledgement response, then verifies the saved files byte for byte. Download both the LiveContainer and SideStore artifacts from that run.
- Check the automated storage-failure recovery tests. Windows should return an insufficient-storage response and retain accepted bytes. On iPhone, retrying the same file should reuse the upload after displaying how to free space. A local iPhone download write error should direct the user to free space and check for deliveries again.
- Check that an iPhone storage error during upload preparation keeps the confirmed batch count, advises freeing space on the iPhone and removes the temporary copies.
- Confirm the hosted HTTPS run saves one zero-byte file in each direction under its original name and acknowledges the iPhone delivery.
- Confirm the hosted HTTPS run saves the original and a second file with the same name in both directions. Their contents must match their sources and the second file should have a numbered suffix.
- Check the simulator regression for a duplicate filename near the iPhone’s filesystem limit. The shortened filename should keep its extension and numbered suffix, and the previously saved files must remain intact.
- Check the Windows self-test for an upload at the 255 UTF-16 code-unit filename limit. A duplicate should keep the extension, receive a valid numbered filename without splitting the emoji and leave earlier files intact.
- Check the Windows folder ZIP test for nested paths, a Unicode filename, duplicate basenames in different folders, a zero-byte file and an empty directory. Confirm the hosted iPhone receives and acknowledges an intact folder ZIP.
- Check the Windows transfer-window smoke test for upload failures. A storage or checksum failure should show recovery instructions and leave other active uploads visible.
- Check the Windows send-queue diagnostics and retry tests. They cover the low-storage message and replacing a read-only staged copy left by an interrupted attempt.
- Check that clearing Windows history leaves an actively preparing send alone. After Relay stops during preparation, the send should appear in History and **Retry selected** should queue it for the original iPhone once.
- Check the Windows queue test with unreadable metadata, a missing staged file and a truncated staged copy. A healthy delivery should still be visible and downloadable, and Windows should count and preserve the unavailable entries.
- For an unavailable delivery with a readable record, check that Windows shows its filename and recipient. Restore the copy and verify the selection survives. Cancel an unavailable delivery and verify the original file and the rest of the queue remain intact.
- Verify that **Restore from file** rejects a same-size file with different contents and restores an identical file under the original delivery ID. Check that the iPhone can request the rest of the file from its saved offset and that a cancelled delivery cannot be restored.
- For a same-size staged file that fails verification on iPhone, check that Windows offers **Restore from file** on the queued row and that an identical replacement can be downloaded under the existing delivery ID.
- Check that a file which becomes locked or unavailable after the iPhone lists the queue does not block later deliveries. The iPhone should keep any bytes it already has for the skipped file and report that the PC could not provide it.
- Refresh the queue while the Windows copy is still unavailable. Verify the iPhone preserves the partial, discards staging for cancelled deliveries, and resumes at the saved offset after the copy is restored. Check that the original queue response remains compatible with older clients.
- Check that a download with a mismatched checksum is discarded on the iPhone while the next delivery succeeds. A later delivery check should retry the unverified file from the start.
- Check that a verification report flags only the affected phone’s delivery as **Check copy** on Windows. Verify that restoring the staged copy clears the flag and that an older Windows build can still serve other deliveries.
- In the hosted HTTPS run, verify that the simulator reports a same-size corrupt copy, receives the next file, and saves the repaired file from the original delivery after the PC clears the flag.
- Check the Windows startup cleanup test. Finished staged copies should be removed once unlocked, with original files, delivery history and uncertain copies preserved.
- Check that **Clear history** keeps receipts still needed for cleanup and reports how many remain. Once a locked copy becomes available, verify that cleanup can reclaim it and that clearing history again can remove its receipt.
- Check the Windows HTTPS acknowledgement test with a locked staged copy. The first file should move to Sent once, the next file should still download, and cleanup should reclaim the first copy after it unlocks.
- Check that the Windows transfer window can still show received files and healthy history alongside a damaged history record. When all history records are unreadable, verify that **Clear history** remains available.
- Compare the build commits in the Windows and iPhone workflow summaries before physical testing. Compare SHA-256 for the extracted `Relay-Windows.zip`, `Relay.ipa` or `Relay-LiveContainer.ipa` with its workflow summary. On Windows, use `Get-FileHash -Algorithm SHA256` with the package path. On macOS, run `shasum -a 256 -c` on the matching `.sha256` file from the directory containing the package.
- After installing an iPhone preview, compare the Relay version and build number in **Connection** with the iPhone workflow summary. Both IPA variants from the same run use the same build number.
- On Windows, open **About Relay** from the tray. Compare the preview version and commit with the Windows workflow summary and confirm the executable path matches the updated installation.

## Existing installation on a Windows PC and iPhone

- Follow the [migration guide](windows-migration.md). Check the original and new executable paths, and confirm the new rule uses Private networks, TCP 48731 and the local subnet. Verify that existing pairing, pending deliveries and received files survive.
- On a trusted Private network, open **Allow Relay through Windows Firewall** from the tray and verify it recognizes the existing local subnet rule. If a new executable path needs a rule, verify the confirmation names that executable and that declining either prompt leaves firewall policy intact. After approval, confirm the new rule is limited to the executable, Private profile, TCP 48731, and the local subnet.
- Apply an in-place update, then restore the previous program. Verify that the executable path, firewall rule, startup command, pairing and pending deliveries survive both operations.
- Sign out and back in with startup enabled. Send from the phone without opening Relay on Windows. Check Explorer integration with a file and a folder.
- Keep the Windows transfer window open and send a file from Explorer. Verify that the new delivery appears while Explorer still has focus and that the previous transfer selection is preserved.
- In the Windows transfer window, select a received file with spaces and a comma in its name. Verify that **Show in Explorer**, Enter and double-click each open its containing folder with that file selected.
- Send two notes from iPhone. Select the earlier note in the Windows transfer list, use **Copy text** and Ctrl+C, and paste into Notepad to verify the selected content.
- Use **Send clipboard** and Ctrl+Shift+V in the Windows transfer window to send a note and a URL to the intended iPhone. Check that the shortcut leaves normal paste behavior available while the filename search box is focused.
- Switch among the Windows transfer filters and use Ctrl+F to find a file by part of its name. Check that the filter still applies, then press Escape in the search field to restore the selected view.
- Send a web address from iPhone. In the Windows list, right-click its row and choose **Open web link**. Verify the host and URL, cancel once, then reopen the prompt and verify that **Open link** hands the address to the default browser.
- Exercise drag and drop, keyboard navigation and display scaling. Open the recipient chooser, paired iPhones window and pairing QR in Windows light, dark and high-contrast modes. Check that keyboard focus starts on the selection field, Escape closes the dialog, and the QR remains legible. Cancel an offline delivery and confirm it disappears without affecting the source. Cause a file or folder send to fail, restart Relay, then retry after restoring access. Verify the original iPhone is still the destination.
- Install an update of the currently paired IPA variant. Check system light and dark appearance and large text on the iPhone. Verify Files imports, Photos imports, file preview, sharing and text copy.
- Check Relay’s mint and white arrow icon on the Home Screen after installing with SideStore and in the LiveContainer guest list after importing the LiveContainer IPA.
- On SideStore, verify the app and Share Sheet both use the same pairing. On LiveContainer, check Files with Fix File Picker enabled.
- After a first QR pairing and after **Check previous pairing**, verify that Relay checks for deliveries automatically. Cancel the first pickup if a file is queued, then verify the pairing still works and the next check resumes it.
- Send a single web address and a plain-text note from Windows. On iPhone, verify that tapping the address shows its destination before opening it and that tapping the note opens its preview. Check **Copy text** and **Preview file** on the link’s row.
- Send files with distinct names, including one with an accented filename. Check their dates and sizes under **Received**, including a zero-byte file. Search using part of a name without accents, check the matching file’s preview, then clear the search and confirm the full list returns.
- Test with a small file, a large video, two files with the same name and an empty file. Compare file sizes and SHA-256 checksums after transfer. Disconnect Wi-Fi midway through a large transfer in each direction, reconnect it within a few seconds, and verify that the current transfer resumes. Repeat with a longer outage and verify that selecting the same file or checking deliveries resumes the saved partial without creating a duplicate.
- Transfer a file larger than 4 GiB in both directions over Wi-Fi. Verify its size and checksum.
- Cancel a download on the iPhone after it has made progress, force-quit Relay, then reopen it. Verify that the transfer resumes and the verified file appears once.
- Queue a small file and then a large video on the PC. Check that the first file appears under **Received** while the video is still downloading. Stop the download and check that Relay reports the saved file and offers to check for deliveries again. Resume and verify both files appear once.
- Cancel a second download on the iPhone after it has made progress, then cancel its delivery on the PC. On the next successful delivery check, verify that the cancelled delivery stays gone and previously saved files remain accessible.
- Send three items from Files, Photos and the SideStore Share Sheet. Use a large second item so you can cancel after the first is confirmed. Verify the PC confirmation count, then select the second and third items again. Check that the first file appears only once in the Windows inbox.
- Send a large video in the app and from the SideStore Share Sheet. Verify that **Checking** reports progress before upload begins. Cancel during that phase and verify that the PC does not receive the file.
- In the SideStore Share Sheet, try a long filename and a failed send with the largest text size. Verify that the message scrolls, that Cancel or Close stays reachable, and that VoiceOver can read the transfer phase and percentage.
- With a large iCloud-backed file still loading in Photos or the SideStore Share Sheet, cancel before it is available. Verify Relay releases the waiting transfer and that a late file-provider reply cannot start an upload.
- Check that cancelling during a delayed Share Sheet text or link import also releases the transfer. Verify ordinary text and URL shares still stage the correct contents.
- Queue a PC file while the iPhone is unavailable. Open Relay on the phone. Verify the result before checking that the Windows queue cleared.
- Return to Relay while an outgoing iPhone transfer is still finishing or a file picker is open. Verify that Relay checks incoming deliveries once it is ready and that an empty check leaves the last send result visible. Cancel a pickup, briefly interrupt Relay with Control Center, and verify it stays stopped. After opening Relay from the background, verify that it checks again.
- Change the Windows IPv4 address while keeping both devices on the same LAN. Check for deliveries without editing the address and verify that Relay reconnects and shows the new address. Test sending from the SideStore Share Sheet and from LiveContainer after another address change. Turn off local discovery on the network and verify that manual address entry still works. Verify revocation using a disposable pairing after the other checks.
- On the iPhone, check the **Last reached** time after a successful send or delivery check. Turn off the PC, wait until the next minute, and check again. Verify the failure is shown and the last successful contact time stays visible.
- Send twice from separate SideStore Share Sheet sessions after a PC address change. Verify that the second send still works with multicast discovery unavailable after the first send has found the new address.

- Pair two phones and name them. Use the transfer window, the tray and Explorer to verify that a send goes only to the selected iPhone. Change one phone to Send to PC only and verify its queue pauses while uploads still work. Restore receiving and check that queued items arrive. Change the other phone to Receive from PC only and check that sending from the app and Share Sheet gives a permissions message. Remove a phone with a file still queued for it. Save a local copy from the Undelivered row, open the saved file, then discard the staged copy. Verify that the other iPhone stays paired and keeps its own queue.
- Upload two files with the same name from two iPhones. Verify that the Windows progress display identifies the sending phone, and that progress stays visible for the remaining upload when the first one finishes.

### Large transfer fixture

Use an existing disposable file over 4 GiB or create one with the following
PowerShell commands from a writable folder outside Relay's inbox and program
directory. Leave space for the source, the queued copy, and the copies received
on both devices. The command uses a new filename and stops if that name already
exists.

```powershell
$path = Join-Path (Get-Location).ProviderPath 'Relay-large-transfer.bin'
$file = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
try {
    $file.SetLength(4GB + 256MB + 17)
    $file.WriteByte(0x52)
    $file.Position = 4GB - 1
    $file.WriteByte(0x4C)
    $file.WriteByte(0x59)
    $file.Position = $file.Length - 1
    $file.WriteByte(0x21)
} finally {
    $file.Dispose()
}
Get-Item -LiteralPath $path | Select-Object Name, Length
Get-FileHash -Algorithm SHA256 -LiteralPath $path
```

Send this file through Relay and return the copy from the iPhone without
exporting it through an app that changes file contents. For recovery beyond
4 GiB, interrupt the transfer after it passes that point, resume, and confirm
the final bytes arrive. Use a larger file if your network makes the remaining
256 MiB transfer too quickly to interrupt. Record the results in each direction
and compare the returned file's length and SHA-256 with the source. The
generated fixture's length is 4,563,402,769 bytes.

## Remaining product work

- Sign an approved Windows candidate with the maintainer’s authorized certificate, then verify it on an independent Windows machine using the [signing guide](windows-signing.md).
