<#
.SYNOPSIS
Packages a tested Relay publish folder, with optional Authenticode signing.

.DESCRIPTION
Signing uses a code signing certificate in the current user's Windows certificate
store and the Windows SDK SignTool. It requires an explicit publisher thumbprint
and an HTTPS RFC 3161 timestamp service. The script does not import or export keys
and leaves the tested publish folder intact.
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Preview')]
param(
    [Parameter(Mandatory)]
    [string] $PublishDirectory,

    [Parameter(Mandatory)]
    [string] $OutputDirectory,

    [Parameter(Mandatory, ParameterSetName = 'Signed')]
    [switch] $Sign,

    [Parameter(Mandatory, ParameterSetName = 'Signed')]
    [ValidatePattern('\A[0-9A-Fa-f]{40}\z')]
    [string] $SignerThumbprint,

    [Parameter(Mandatory, ParameterSetName = 'Signed')]
    [uri] $TimestampUrl
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-RelayPackagePath([string] $Path) {
    $provider = $null
    $drive = $null
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path, [ref] $provider, [ref] $drive)
    if ($provider.Name -ne 'FileSystem') { throw 'Use a Windows file system directory.' }
    return [IO.Path]::GetFullPath($resolved).TrimEnd('\')
}

function Assert-RelayPhysicalDirectory([string] $Directory) {
    $root = Get-Item -LiteralPath $Directory -Force
    if ($root -isnot [IO.DirectoryInfo]) { throw 'Use a Windows file system directory.' }
    while ($null -ne $root) {
        if ($root.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Use a physical directory path. '$($root.FullName)' is a junction or other link."
        }
        $root = $root.Parent
    }
}

function Assert-RelayPackageSource([string] $Directory) {
    Assert-RelayPhysicalDirectory $Directory
    foreach ($file in @('Relay.exe', 'Relay.dll', 'Relay.deps.json', 'Relay.runtimeconfig.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $Directory $file) -PathType Leaf)) {
            throw "The Relay publish folder is missing $file."
        }
    }
    if (Get-ChildItem -LiteralPath $Directory -Recurse -Force |
        Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } |
        Select-Object -First 1) {
        throw 'Linked files or directories cannot be included in the Relay package.'
    }
}

function Get-RelaySigningTool {
    if (-not $TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -ne 'https' -or $TimestampUrl.UserInfo) {
        throw 'Specify an HTTPS RFC 3161 timestamp URL without credentials.'
    }
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$SignerThumbprint" -ErrorAction SilentlyContinue
    if ($null -eq $cert -or -not $cert.HasPrivateKey) {
        throw 'The requested signing certificate and its private key must be available in CurrentUser\My.'
    }
    if ($cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -le [DateTime]::Now) {
        throw 'The requested code signing certificate is outside its validity period.'
    }
    $isCodeSigning = $cert.Extensions | Where-Object {
        $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] -and
        ($_.EnhancedKeyUsages | Where-Object Value -eq '1.3.6.1.5.5.7.3.3')
    }
    if (-not $isCodeSigning) { throw 'The requested certificate lacks the Code Signing usage.' }
    $tool = Get-Command signtool.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $tool) { throw 'Run this script from a Windows SDK Developer PowerShell that can find signtool.exe.' }
    return $tool.Source
}

function Add-RelayPublisherSignature([string] $Tool, [string] $Path) {
    & $Tool sign /s My /sha1 $SignerThumbprint /fd SHA256 /tr $TimestampUrl.AbsoluteUri /td SHA256 $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "SignTool could not sign '$([IO.Path]::GetFileName($Path))'." }
    & $Tool verify /pa /all /tw $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "SignTool could not verify '$([IO.Path]::GetFileName($Path))'." }

    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.Thumbprint -ne $SignerThumbprint -or
        $null -eq $signature.TimeStamperCertificate) {
        throw "The signature on '$([IO.Path]::GetFileName($Path))' must be valid, timestamped and from the selected certificate."
    }
}

$source = Get-RelayPackagePath $PublishDirectory
$output = Get-RelayPackagePath $OutputDirectory
if ($PSCmdlet.ParameterSetName -eq 'Signed' -and -not $Sign) { throw 'Use -Sign when supplying signing parameters.' }
$comparison = [StringComparison]::OrdinalIgnoreCase
if (($source + '\').StartsWith($output + '\', $comparison) -or
    ($output + '\').StartsWith($source + '\', $comparison)) {
    throw 'Choose an output directory outside the tested Relay publish directory.'
}
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory so an existing package stays intact.' }
$parent = [IO.Path]::GetDirectoryName($output)
if ([string]::IsNullOrWhiteSpace($parent) -or -not (Test-Path -LiteralPath $parent -PathType Container)) {
    throw 'The output directory must have an existing parent.'
}
Assert-RelayPhysicalDirectory $parent
Assert-RelayPackageSource $source

$operation = if ($Sign) { 'Sign verified publisher copies and package Relay' } else { 'Package a Windows preview of Relay' }
if (-not $PSCmdlet.ShouldProcess($output, $operation)) { return }
$signingTool = if ($Sign) { Get-RelaySigningTool } else { $null }
$stage = Join-Path $parent ('.relay-package-' + [Guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage payload
$result = Join-Path $stage result
try {
    [void] [IO.Directory]::CreateDirectory($payload)
    [void] [IO.Directory]::CreateDirectory($result)
    foreach ($entry in Get-ChildItem -LiteralPath $source -Force) {
        Copy-Item -LiteralPath $entry.FullName -Destination $payload -Recurse -Force
    }
    if ($Sign) {
        foreach ($file in @('Relay.exe', 'Relay.dll')) {
            Add-RelayPublisherSignature $signingTool (Join-Path $payload $file)
        }
    }

    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
    }
    $zip = Join-Path $result 'Relay-Windows.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash
    "$hash  Relay-Windows.zip" | Set-Content -LiteralPath ($zip + '.sha256') -Encoding ascii

    # Rename only after all package checks pass. Earlier output and the tested
    # publish folder remain available if signing, timestamping or packaging fails.
    [IO.Directory]::Move($result, $output)
    [pscustomobject]@{
        ZipPath = Join-Path $output 'Relay-Windows.zip'
        Sha256 = $hash
        Signed = [bool] $Sign
        PublisherThumbprint = if ($Sign) { $SignerThumbprint.ToUpperInvariant() } else { $null }
    }
} finally {
    if (Test-Path -LiteralPath $stage -PathType Container) { [IO.Directory]::Delete($stage, $true) }
}
