# Relay release checklist

## Hosted checks

- Run **Build and test Windows**. Verify the transfer self-test, including upload resume and download ranges beyond 4 GiB on a sparse fixture, recovery across receiver restarts, and recovery after cancellation partway through a request body. Check the transfer-window smoke test, packaging and signing preflight, in-place update and rollback, and the 32 MiB benchmark. Compare private memory and idle CPU on equivalent hardware and builds.
- Run **Build iPhone packages** with simulator tests enabled. Verify the first-run screen and the real HTTPS round trip against the shared Relay server code on the hosted Mac. The test checks pairing, a mismatched certificate, and 64 MiB plus a short final chunk in each direction. It recreates the client after cancelling a partial download, drops an accepted upload chunk's response, a download range request and the final acknowledgement response, then verifies the saved files byte for byte. Download both the LiveContainer and SideStore artifacts from that run.
- Check the automated storage-failure recovery tests. Windows should return an insufficient-storage response and retain accepted bytes. On iPhone, retrying the same file should reuse the upload after displaying how to free space. A local iPhone download write error should direct the user to free space and check for deliveries again.
- Confirm the hosted HTTPS run saves one zero-byte file in each direction under its original name and acknowledges the iPhone delivery.
- Confirm the hosted HTTPS run saves the original and a second file with the same name in both directions. Their contents must match their sources and the second file should have a numbered suffix.
- Check the simulator regression for a duplicate filename near the iPhone’s filesystem limit. The shortened filename should keep its extension and numbered suffix, and the previously saved files must remain intact.
- Check the Windows self-test for an upload at the 255 UTF-16 code-unit filename limit. A duplicate should keep the extension, receive a valid numbered filename without splitting the emoji and leave earlier files intact.
- Check the Windows folder ZIP test for nested paths, a Unicode filename, duplicate basenames in different folders, a zero-byte file and an empty directory. Confirm the hosted iPhone receives and acknowledges an intact folder ZIP.
- Check the Windows transfer-window smoke test for upload failures. A storage or checksum failure should show recovery instructions and leave other active uploads visible.
- Check the Windows send-queue diagnostics and retry tests. They cover the low-storage message and replacing a read-only staged copy left by an interrupted attempt.
- Compare the build commits in the Windows and iPhone workflow summaries before physical testing. Compare SHA-256 for the extracted `Relay-Windows.zip`, `Relay.ipa` or `Relay-LiveContainer.ipa` with its workflow summary. On Windows, use `Get-FileHash -Algorithm SHA256` with the package path. On macOS, run `shasum -a 256 -c` on the matching `.sha256` file from the directory containing the package.
- After installing an iPhone preview, compare the Relay version and build number in **Connection** with the iPhone workflow summary. Both IPA variants from the same run use the same build number.
- On Windows, open **About Relay** from the tray. Compare the preview version and commit with the Windows workflow summary and confirm the executable path matches the updated installation.

## Existing installation on a Windows PC and iPhone

- Follow the [migration guide](windows-migration.md). Check the original and new executable paths, and confirm the new rule uses Private networks, TCP 48731 and the local subnet. Verify that existing pairing, pending deliveries and received files survive.
- Apply an in-place update, then restore the previous program. Verify that the executable path, firewall rule, startup command, pairing and pending deliveries survive both operations.
- Sign out and back in with startup enabled. Send from the phone without opening Relay on Windows. Check Explorer integration with a file and a folder.
- In the Windows transfer window, select a received file with spaces and a comma in its name. Verify that **Show in Explorer**, Enter and double-click each open its containing folder with that file selected.
- Send two notes from iPhone. Select the earlier note in the Windows transfer list, use **Copy text** and Ctrl+C, and paste into Notepad to verify the selected content.
- Switch among the Windows transfer filters and use Ctrl+F to find a file by part of its name. Check that the filter still applies, then press Escape in the search field to restore the selected view.
- Send a web address from iPhone. In the Windows list, right-click its row and choose **Open web link**. Verify the host and URL, cancel once, then reopen the prompt and verify that **Open link** hands the address to the default browser.
- Exercise drag and drop, keyboard navigation and display scaling. Open the recipient chooser, paired iPhones window and pairing QR in Windows light, dark and high-contrast modes. Check that keyboard focus starts on the selection field, Escape closes the dialog, and the QR remains legible. Cancel an offline delivery and confirm it disappears without affecting the source. Cause a file or folder send to fail, restart Relay, then retry after restoring access. Verify the original iPhone is still the destination.
- Install an update of the currently paired IPA variant. Check system light and dark appearance and large text on the iPhone. Verify Files imports, Photos imports, file preview, sharing and text copy.
- Check Relay’s mint and white arrow icon on the Home Screen after installing with SideStore and in the LiveContainer guest list after importing the LiveContainer IPA.
- On SideStore, verify the app and Share Sheet both use the same pairing. On LiveContainer, check Files with Fix File Picker enabled.
- Send a single web address and a plain-text note from Windows. On iPhone, verify that tapping the address shows its destination before opening it and that tapping the note opens its preview. Check **Copy text** and **Preview file** on the link’s row.
- Send files with distinct names, including one with an accented filename. Check their dates and sizes under **Received**, including a zero-byte file. Search using part of a name without accents, check the matching file’s preview, then clear the search and confirm the full list returns.
- Test with a small file, a large video, two files with the same name and an empty file. Compare file sizes and SHA-256 checksums after transfer. Disconnect Wi-Fi midway through a large transfer in each direction, reconnect it within a few seconds, and verify that the current transfer resumes. Repeat with a longer outage and verify that selecting the same file or checking deliveries resumes the saved partial without creating a duplicate.
- Transfer a file larger than 4 GiB in both directions over Wi-Fi. Verify its size and checksum.
- Cancel a download on the iPhone after it has made progress, force-quit Relay, then reopen it. Verify that the transfer resumes and the verified file appears once.
- Cancel a second download on the iPhone after it has made progress, then cancel its delivery on the PC. On the next successful delivery check, verify that the cancelled delivery stays gone and previously saved files remain accessible.
- Send three items from Files, Photos and the SideStore Share Sheet. Use a large second item so you can cancel after the first is confirmed. Verify the PC confirmation count, then select the second and third items again. Check that the first file appears only once in the Windows inbox.
- Queue a PC file while the iPhone is unavailable. Open Relay on the phone. Verify the result before checking that the Windows queue cleared.
- Change the Windows IPv4 address while keeping both devices on the same LAN. Check for deliveries without editing the address and verify that Relay reconnects and shows the new address. Test sending from the SideStore Share Sheet and from LiveContainer after another address change. Turn off local discovery on the network and verify that manual address entry still works. Verify revocation using a disposable pairing after the other checks.
- Send twice from separate SideStore Share Sheet sessions after a PC address change. Verify that the second send still works with multicast discovery unavailable after the first send has found the new address.

- Pair two phones and name them. Use the transfer window, the tray and Explorer to verify that a send goes only to the selected iPhone. Change one phone to Send to PC only and verify its queue pauses while uploads still work. Restore receiving and check that queued items arrive. Change the other phone to Receive from PC only and check that sending from the app and Share Sheet gives a permissions message. Remove a phone with a file still queued for it. Save a local copy from the Undelivered row, open the saved file, then discard the staged copy. Verify that the other iPhone stays paired and keeps its own queue.
- Upload two files with the same name from two iPhones. Verify that the Windows progress display identifies the sending phone, and that progress stays visible for the remaining upload when the first one finishes.

## Remaining product work

- Sign an approved Windows candidate with the maintainer’s authorized certificate, then verify it on an independent Windows machine using the [signing guide](windows-signing.md).
