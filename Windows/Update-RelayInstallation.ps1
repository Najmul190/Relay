<#
.SYNOPSIS
Installs a verified Relay ZIP at an existing executable path or restores its backup.

.DESCRIPTION
Run from outside the installation after quitting Relay. The package hash must
come from a trusted source, such as the summary of the corresponding GitHub run.
This script changes program directories only. Relay's profile, inbox and Windows
integration are left in place.
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'Update')]
param(
    [Parameter(Mandatory)]
    [string] $InstallDirectory,

    [Parameter(Mandatory, ParameterSetName = 'Update')]
    [string] $PackagePath,

    [Parameter(Mandatory, ParameterSetName = 'Update')]
    [ValidatePattern('\A[0-9A-Fa-f]{64}\z')]
    [string] $ExpectedSha256,

    [Parameter(Mandatory, ParameterSetName = 'Rollback')]
    [switch] $Rollback
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-RelayFileSystemPath([string] $Path) {
    $provider = $null
    $drive = $null
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path, [ref] $provider, [ref] $drive)
    if ($provider.Name -ne 'FileSystem') { throw 'Use a local Windows file path.' }
    return [IO.Path]::GetFullPath($resolved)
}

function Test-RelayPathOverlap([string] $First, [string] $Second) {
    $firstPrefix = $First.TrimEnd('\') + '\'
    $secondPrefix = $Second.TrimEnd('\') + '\'
    return $firstPrefix.StartsWith($secondPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        $secondPrefix.StartsWith($firstPrefix, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-RelayPhysicalPath([string] $Path) {
    $item = Get-Item -LiteralPath $Path -Force
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Use the physical path. '$($item.FullName)' is a junction, link or other reparse point."
        }
        if ($item -is [IO.DirectoryInfo]) { $item = $item.Parent } else { $item = $item.Directory }
    }
}

function Assert-RelayApplication([string] $Directory) {
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
        throw "Relay program directory is missing at '$Directory'."
    }
    Assert-RelayPhysicalPath $Directory
    foreach ($file in @('Relay.exe', 'Relay.dll', 'Relay.deps.json', 'Relay.runtimeconfig.json')) {
        $path = Join-Path $Directory $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "'$Directory' is missing $file. Use a complete Relay Windows publish directory."
        }
        Assert-RelayPhysicalPath $path
    }
}

function Assert-RelayStopped {
    if (Get-Process -Name Relay -ErrorAction SilentlyContinue) {
        throw 'Quit Relay from the Windows tray and wait for any transfers to finish before continuing.'
    }
}

function Assert-RelayPublisher([string] $Installed, [string] $Replacement) {
    $current = Get-AuthenticodeSignature -LiteralPath (Join-Path $Installed Relay.exe)
    $candidate = Get-AuthenticodeSignature -LiteralPath (Join-Path $Replacement Relay.exe)
    if ($candidate.Status -notin @('Valid', 'NotSigned')) {
        throw "The replacement executable's signature is $($candidate.Status)."
    }
    if ($candidate.Status -eq 'Valid') {
        $library = Get-AuthenticodeSignature -LiteralPath (Join-Path $Replacement Relay.dll)
        if ($library.Status -ne 'Valid' -or
            $library.SignerCertificate.Thumbprint -ne $candidate.SignerCertificate.Thumbprint -or
            $null -eq $library.TimeStamperCertificate -or $null -eq $candidate.TimeStamperCertificate) {
            throw 'A signed replacement requires Relay.exe and Relay.dll to have valid timestamped signatures from the same certificate.'
        }
    }
    if ($current.Status -eq 'NotSigned') { return }
    if ($current.Status -ne 'Valid' -or
        $candidate.Status -ne 'Valid' -or
        $candidate.SignerCertificate.Thumbprint -ne $current.SignerCertificate.Thumbprint) {
        throw 'A signed installation requires a verified replacement from the same signing certificate.'
    }
}

function Expand-RelayVerifiedPackage([string] $ArchivePath, [string] $Sha256, [string] $Destination) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $package = [IO.File]::Open($ArchivePath, 'Open', 'Read', 'Read')
    try {
        $algorithm = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($algorithm.ComputeHash($package)).Replace('-', '') }
        finally { $algorithm.Dispose() }
        if ($actual -ne $Sha256) { throw 'The Windows ZIP does not match the expected SHA-256.' }
        $package.Position = 0
        $zip = [IO.Compression.ZipArchive]::new($package, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($entry in $zip.Entries) {
                $name = $entry.FullName.Replace('\', '/')
                $relative = $name.TrimEnd('/')
                foreach ($part in $relative.Split('/')) {
                    if ($part.Length -eq 0 -or $part.TrimEnd(' ', '.') -ne $part -or
                        $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
                        $part -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9\u00B9\u00B2\u00B3]|LPT[0-9\u00B9\u00B2\u00B3]) *(\.|$)') {
                        throw "Unsupported path in the Windows ZIP. Entry '$name'."
                    }
                }
                if (-not $seen.Add($relative)) {
                    throw "Duplicate path in the Windows ZIP. Entry '$name'."
                }
                $output = Join-Path $Destination ($relative.Replace('/', '\'))
                if ($name.EndsWith('/')) {
                    [void] [IO.Directory]::CreateDirectory($output)
                } else {
                    [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $output)
                }
            }
        } finally { $zip.Dispose() }
    } finally { $package.Dispose() }
}

$install = (ConvertTo-RelayFileSystemPath $InstallDirectory).TrimEnd('\')
$parent = [IO.Path]::GetDirectoryName($install)
if ([string]::IsNullOrWhiteSpace($parent) -or $install.StartsWith('\\')) {
    throw 'Choose a dedicated Relay directory on a local Windows drive.'
}
$profile = Join-Path $env:LOCALAPPDATA Relay
$inbox = Join-Path $env:USERPROFILE 'Downloads\Relay'
foreach ($dataDirectory in @($profile, $inbox)) {
    if (Test-RelayPathOverlap $install $dataDirectory) {
        throw 'Choose the program directory. The Relay profile and Downloads folder are protected.'
    }
}
if (Test-RelayPathOverlap $PSCommandPath $install) {
    throw 'Run the update script from outside the Relay program directory.'
}
$location = Get-Location
if ($location.Provider.Name -eq 'FileSystem' -and
    ($location.ProviderPath.TrimEnd('\') + '\').StartsWith($install + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Change to a directory outside the Relay program directory before running the updater.'
}
Assert-RelayPhysicalPath $parent
if (Test-Path -LiteralPath $install) { Assert-RelayApplication $install }
elseif (-not $Rollback) { throw 'The installation is absent. Use -Rollback if a previous update was interrupted.' }

$previous = "$install.previous"
if ($Rollback) {
    Assert-RelayApplication $previous
    $operation = "Restore the previous Relay program from '$previous'"
} else {
    $packageFile = ConvertTo-RelayFileSystemPath $PackagePath
    if (Test-RelayPathOverlap $packageFile $install) { throw 'Keep the ZIP outside the Relay program directory.' }
    $operation = "Replace Relay program files using '$packageFile' and retain the previous program"
}
if (-not $PSCmdlet.ShouldProcess($install, $operation)) { return }

$lockPath = "$install.update.lock"
if (Test-Path -LiteralPath $lockPath) { Assert-RelayPhysicalPath $lockPath }
try { $updateLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
catch [IO.IOException] { throw "Could not lock '$install' for updating. Close any other Relay updater and check write access." }
try {
    Assert-RelayStopped
    $suffix = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N')
    if ($Rollback) {
        Assert-RelayApplication $previous
        $retained = "$install.replaced-$suffix"
        $movedCurrent = $false
        if (Test-Path -LiteralPath $install) {
            Assert-RelayApplication $install
            Assert-RelayPublisher $install $previous
            [IO.Directory]::Move($install, $retained)
            $movedCurrent = $true
        }
        try { [IO.Directory]::Move($previous, $install) }
        catch {
            if ($movedCurrent -and -not (Test-Path -LiteralPath $install)) {
                [IO.Directory]::Move($retained, $install)
            }
            throw
        }
        Write-Output "Restored Relay at '$install'."
        if ($movedCurrent) { Write-Output "The replaced program is available at '$retained'." }
    } else {
        Assert-RelayApplication $install
        $stage = "$install.staging-$suffix"
        if (Test-Path -LiteralPath $stage) { throw "Update staging path already exists at '$stage'." }
        [void] [IO.Directory]::CreateDirectory($stage)
        try {
            Expand-RelayVerifiedPackage $packageFile $ExpectedSha256 $stage
            Assert-RelayApplication $stage
            Assert-RelayPublisher $install $stage
            Assert-RelayStopped
            Assert-RelayApplication $install
            if (Test-Path -LiteralPath $previous) {
                Assert-RelayApplication $previous
                [IO.Directory]::Move($previous, "$install.backup-$suffix")
            }
            [IO.Directory]::Move($install, $previous)
            try { [IO.Directory]::Move($stage, $install) }
            catch {
                if (-not (Test-Path -LiteralPath $install)) {
                    [IO.Directory]::Move($previous, $install)
                }
                throw
            }
            Write-Output "Updated Relay at '$install'. The previous program is available at '$previous'."
        } finally {
            if (Test-Path -LiteralPath $stage -PathType Container) {
                [IO.Directory]::Delete($stage, $true)
            }
        }
    }
} finally { $updateLock.Dispose() }

Write-Output 'Start Relay from its existing path under the same Windows account.'
