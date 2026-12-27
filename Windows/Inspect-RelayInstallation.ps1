# Run as the Windows user who normally runs Relay. This script reads settings only.
[CmdletBinding()]
param()

$root = Join-Path $env:LOCALAPPDATA Relay
$startup = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$explorer = 'HKCU:\Software\Classes'
$processes = @(Get-Process -Name Relay -ErrorAction SilentlyContinue)

[pscustomobject]@{
    RunningExecutables = if ($processes.Count) { ($processes | ForEach-Object {
        if ($_.Path) { $_.Path } else { "Path unavailable for PID $($_.Id)" }
    }) -join [Environment]::NewLine } else { '(none)' }
    StartupCommand = Get-ItemPropertyValue -LiteralPath $startup -Name Relay -ErrorAction SilentlyContinue
    ExplorerFiles = Get-ItemPropertyValue -LiteralPath "$explorer\*\shell\Send to iPhone via Relay\command" -Name '(default)' -ErrorAction SilentlyContinue
    ExplorerFolders = Get-ItemPropertyValue -LiteralPath "$explorer\Directory\shell\Send to iPhone via Relay\command" -Name '(default)' -ErrorAction SilentlyContinue
    ProfileDirectory = $root
    AdditionalPairedPhones = @(Get-ChildItem -LiteralPath (Join-Path $root phones) -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.txt', '.send', '.receive' }).Count
    LegacyPairingPresent = Test-Path -LiteralPath (Join-Path $root phone) -PathType Leaf
    IdentityFilePresent = Test-Path -LiteralPath (Join-Path $root identity.pfx) -PathType Leaf
} | Format-List

$relayProcessIds = @($processes | Select-Object -ExpandProperty Id)
try {
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop |
        Where-Object LocalPort -EQ 48731)
    if ($listeners.Count) {
        $listeners | Select-Object LocalAddress, LocalPort, OwningProcess,
            @{ Name = 'OwnedByRelay'; Expression = { $_.OwningProcess -in $relayProcessIds } } |
            Format-Table -AutoSize
    }
    else {
        Write-Output 'No TCP listener was found on port 48731.'
    }
}
catch {
    Write-Warning "TCP listener inspection for port 48731 is unavailable. $($_.Exception.Message)"
}

$profiles = @(Get-NetConnectionProfile -ErrorAction SilentlyContinue)
if ($profiles.Count) {
    $profiles | Select-Object InterfaceAlias, NetworkCategory, IPv4Connectivity | Format-Table -AutoSize
}

try {
    $applications = @(Get-NetFirewallApplicationFilter -PolicyStore ActiveStore -ErrorAction Stop |
        Where-Object { $_.Program -match '(^|[\\/])Relay\.exe$' })
    if (!$applications.Count) {
        Write-Output 'No active-store firewall rules tied to Relay.exe were found.'
    }
    foreach ($application in $applications) {
        $rule = $application | Get-NetFirewallRule -ErrorAction Stop
        $port = $rule | Get-NetFirewallPortFilter -ErrorAction Stop
        $address = $rule | Get-NetFirewallAddressFilter -ErrorAction Stop
        [pscustomobject]@{
            DisplayName = $rule.DisplayName
            RuleName = $rule.Name
            Program = $application.Program
            Enabled = $rule.Enabled
            Direction = $rule.Direction
            Action = $rule.Action
            Profile = $rule.Profile
            Protocol = $port.Protocol
            LocalPort = $port.LocalPort -join ', '
            RemoteAddress = $address.RemoteAddress -join ', '
        } | Format-List
    }
}
catch {
    Write-Warning "Firewall rule inspection is unavailable. $($_.Exception.Message)"
}
