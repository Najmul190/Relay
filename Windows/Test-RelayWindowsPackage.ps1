[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PublishDirectory,

    [Parameter(Mandatory)]
    [string] $PackageDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-PackagingRejected([scriptblock] $Action, [string] $Message) {
    try { & $Action }
    catch {
        if ($_.Exception.Message.Contains($Message)) { return }
        throw
    }
    throw "Expected packaging to reject this operation with '$Message'."
}

$pack = Join-Path $PSScriptRoot New-RelayWindowsPackage.ps1
$zipPath = Join-Path $PackageDirectory 'Relay-Windows.zip'
$root = Join-Path ([IO.Path]::GetTempPath()) ('RelayPackageTest-' + [Guid]::NewGuid().ToString('N'))
[void] [IO.Directory]::CreateDirectory($root)
try {
    $previewHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
    $recordedHash = (Get-Content -LiteralPath ($zipPath + '.sha256')).Split(' ')[0]
    if ($previewHash -ne $recordedHash) { throw 'Package checksum does not match the ZIP.' }

    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
    }
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $zipPath).Path)
    try {
        foreach ($file in @('Relay.exe', 'Relay.dll', 'Relay.deps.json', 'Relay.runtimeconfig.json')) {
            $entry = $zip.GetEntry($file)
            if ($null -eq $entry) { throw "Package is missing $file." }
            $bytes = $entry.Open()
            try { $packedHash = (Get-FileHash -InputStream $bytes -Algorithm SHA256).Hash }
            finally { $bytes.Dispose() }
            $sourceHash = (Get-FileHash -LiteralPath (Join-Path $PublishDirectory $file) -Algorithm SHA256).Hash
            if ($packedHash -ne $sourceHash) { throw "Preview did not preserve the tested $file." }
        }
    } finally { $zip.Dispose() }

    $output = Join-Path $root 'signing attempt'
    $parameters = @{
        PublishDirectory = $PublishDirectory
        OutputDirectory = $output
        Sign = $true
        SignerThumbprint = ('0' * 40)
    }
    Assert-PackagingRejected {
        & $pack @parameters -TimestampUrl 'http://example.invalid'
    } 'HTTPS RFC 3161 timestamp URL'
    Assert-PackagingRejected {
        & $pack @parameters -TimestampUrl 'https://example.invalid'
    } 'requested signing certificate and its private key'
    if (Test-Path -LiteralPath $output) { throw 'A failed signing attempt produced an output package.' }
    if (@(Get-ChildItem -LiteralPath $root -Force).Count -ne 0) { throw 'A failed signing attempt left staging files.' }

    Assert-PackagingRejected {
        & $pack -PublishDirectory $PublishDirectory -OutputDirectory $PackageDirectory
    } 'existing package stays intact'
    if ((Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash -ne $previewHash) {
        throw 'The original package was modified.'
    }
    Write-Output 'Windows package validation and signing preflight checks passed.'
} finally { [IO.Directory]::Delete($root, $true) }
