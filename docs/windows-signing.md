# Sign a Windows distribution

GitHub Actions builds and tests unsigned Windows preview packages. To prepare a
signed distribution, use a trusted Windows signing workstation with the Windows
SDK and an authorized code signing certificate available under
`Cert:\CurrentUser\My`. Keep the key in the certificate provider, such as its
hardware token or managed key store. Use the timestamp service supplied by that
provider.

1. Download the Windows artifact from the intended successful run. Compare
   `Get-FileHash -Algorithm SHA256 .\Relay-Windows.zip` with the hash for the inner
   ZIP in the GitHub run summary. Extract that ZIP into a separate directory.
2. From the matching source checkout, open a Windows SDK Developer PowerShell.
   Use the approved certificate's thumbprint and HTTPS RFC 3161 timestamp URL.
   Choose a new output directory outside the extracted program directory.

   ```powershell
   .\Windows\New-RelayWindowsPackage.ps1 `
       -PublishDirectory C:\RelayWork\VerifiedPublish `
       -OutputDirectory C:\RelayWork\SignedPackage `
       -Sign `
       -SignerThumbprint '<approved certificate thumbprint>' `
       -TimestampUrl '<provider HTTPS RFC 3161 URL>'
   ```

3. Verify the resulting `Relay-Windows.zip` on a separate Windows machine.
   After extraction, check that `Get-AuthenticodeSignature .\Relay.exe` and
   `Get-AuthenticodeSignature .\Relay.dll` both report `Valid`. Compare the signer
   with the authorized certificate, then repeat the install, update and transfer
   checks in the [release checklist](release-checklist.md).
4. If the candidate is approved for distribution, provide its SHA-256 through an
   authenticated release channel so users can verify the exact ZIP. The signing
   script creates the ZIP and checksum locally. It leaves publishing to the
   maintainer.

The script signs staged copies of Relay's own executable and DLL using
SignTool and SHA-256, then checks both signatures, the selected certificate and
the timestamp. Dependency files carry their original signatures, if any.
The optional PowerShell update helper is separate from the signed program ZIP
and can be obtained from the matching source checkout subject to local script
policy.

The [in-place updater](windows-migration.md#apply-a-windows-update-at-the-same-path)
keeps the executable path and expects updates to an already signed installation
to use the same signing certificate. Plan signing certificate renewal before the
previous certificate is replaced.
