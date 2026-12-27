[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackagePath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-UpdaterTest([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-UpdaterRejection([scriptblock] $Action, [string] $ExpectedMessage) {
    try { & $Action }
    catch {
        if ($_.Exception.Message.Contains($ExpectedMessage)) { return }
        throw
    }
    throw "Expected rejection containing '$ExpectedMessage'."
}

$updater = Join-Path $PSScriptRoot Update-RelayInstallation.ps1
$root = Join-Path ([IO.Path]::GetTempPath()) ('RelayUpdaterTest-' + [Guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'Relay Program'
$previous = "$install.previous"
$package = (Resolve-Path -LiteralPath $PackagePath).Path
try {
    [void] [IO.Directory]::CreateDirectory($root)
    Expand-Archive -LiteralPath $package -DestinationPath $install
    Set-Content -LiteralPath (Join-Path $install 'old-file.txt') -Value 'old program'
    $sideData = Join-Path $root 'pairing-sentinel.txt'
    Set-Content -LiteralPath $sideData -Value 'device state'
    $hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash

    & $updater -InstallDirectory $install -PackagePath $package -ExpectedSha256 $hash -WhatIf
    Assert-UpdaterTest (-not (Test-Path -LiteralPath "$install.update.lock")) 'WhatIf created an update lock.'
    Assert-UpdaterRejection {
        & $updater -InstallDirectory $install -PackagePath $package -ExpectedSha256 ('0' * 64)
    } 'does not match the expected SHA-256'
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $install 'old-file.txt')) 'Wrong checksum modified the existing program.'
    Assert-UpdaterTest (-not (Test-Path -LiteralPath $previous)) 'Wrong checksum created a backup.'

    $incomplete = Join-Path $root incomplete.zip
    $dummy = Join-Path $root 'readme.txt'
    Set-Content -LiteralPath $dummy -Value 'no program'
    Compress-Archive -LiteralPath $dummy -DestinationPath $incomplete
    Assert-UpdaterRejection {
        & $updater -InstallDirectory $install -PackagePath $incomplete -ExpectedSha256 (Get-FileHash -LiteralPath $incomplete).Hash
    } 'is missing Relay.exe'
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $install 'old-file.txt')) 'An incomplete package modified the existing program.'

    Assert-UpdaterRejection {
        & $updater -InstallDirectory (Join-Path $env:LOCALAPPDATA Relay) -PackagePath $package -ExpectedSha256 $hash -WhatIf
    } 'profile and Downloads folder are protected'

    & $updater -InstallDirectory $install -PackagePath $package -ExpectedSha256 $hash
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $install Relay.exe)) 'Update did not leave a runnable path.'
    Assert-UpdaterTest (-not (Test-Path -LiteralPath (Join-Path $install 'old-file.txt'))) 'Stale program files remained after update.'
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $previous 'old-file.txt')) 'Update did not retain the old program.'

    Set-Content -LiteralPath (Join-Path $install 'first-update.txt') -Value 'first update'
    & $updater -InstallDirectory $install -PackagePath $package -ExpectedSha256 $hash
    $archives = @(Get-ChildItem -LiteralPath $root -Directory -Filter 'Relay Program.backup-*')
    Assert-UpdaterTest ($archives.Count -eq 1) 'Repeat update did not retain the older backup.'
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $archives[0].FullName 'old-file.txt')) 'The oldest program was lost.'
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $previous 'first-update.txt')) 'The immediate previous program was lost.'

    & $updater -InstallDirectory $install -Rollback
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $install 'first-update.txt')) 'Rollback restored the wrong program.'
    Assert-UpdaterTest (-not (Test-Path -LiteralPath $previous)) 'Rollback left a stale previous directory.'

    # Simulate an interrupted update between the two directory renames.
    [IO.Directory]::Move($install, $previous)
    & $updater -InstallDirectory $install -Rollback
    Assert-UpdaterTest (Test-Path -LiteralPath (Join-Path $install Relay.exe)) 'Rollback could not recover the missing program directory.'
    Assert-UpdaterTest ((Get-Content -LiteralPath $sideData -Raw).Trim() -eq 'device state') 'Update changed data outside the program directory.'
    Assert-UpdaterTest (@(Get-ChildItem -LiteralPath $root -Directory -Filter 'Relay Program.staging-*').Count -eq 0) 'Updater left staging files after a handled failure.'
    Write-Output 'Windows updater checks passed.'
} finally {
    if (Test-Path -LiteralPath $root -PathType Container) { [IO.Directory]::Delete($root, $true) }
}
