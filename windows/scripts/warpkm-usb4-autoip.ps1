# WarpKM USB4 / Thunderbolt 4 Direct P2P Auto-IP Provisioner (Windows)
# Assigns a link-local point-to-point /30 address (no default gateway) to the active USB4/TB4 P2P
# adapter when connected directly to a peer machine (default peer: 10.99.99.1/30, local: 10.99.99.2/30).
# Safe to run repeatedly on cable plug/unplug, port swaps (Ethernet 4 <-> Ethernet 5), or at boot.
param(
    [string]$LocalIp = $(if ($env:WARPKM_USB4_LOCAL_IP) { $env:WARPKM_USB4_LOCAL_IP } else { '10.99.99.2' }),
    [int]$PrefixLength = 30,
    [string]$PeerIp = $(if ($env:WARPKM_USB4_PEER_IP) { $env:WARPKM_USB4_PEER_IP } else { '10.99.99.1' }),
    [int]$InterfaceMetric = 15
)

$ErrorActionPreference = 'SilentlyContinue'
$logPath = Join-Path $env:ProgramData 'WarpKM\usb4-autoip.log'
New-Item -ItemType Directory -Force -Path (Split-Path $logPath) | Out-Null

function Write-Log([string]$msg) {
    $ts = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    Add-Content -Path $logPath -Value "[$ts] $msg"
}

$allUsb4 = @(Get-NetAdapter -IncludeHidden | Where-Object {
    ($_.InterfaceDescription -match 'USB4|Thunderbolt|P2P Network') -or ($_.Name -match 'USB4|Thunderbolt')
})

if ($allUsb4.Count -eq 0) {
    exit 0
}

# Prefer active 'Up' USB4/TB4 P2P adapters; fall back to a single present adapter if link is still negotiating.
$activeNics = @($allUsb4 | Where-Object { $_.Status -eq 'Up' })
if ($activeNics.Count -eq 0) {
    $presentNics = @($allUsb4 | Where-Object { $_.Status -ne 'Not Present' })
    if ($presentNics.Count -eq 1) {
        $activeNics = $presentNics
    } else {
        exit 0
    }
}

$targetNic = $activeNics[0]
$alias = $targetNic.Name
$ifIdx = $targetNic.ifIndex

# 1. Clear stale duplicate $LocalIp bindings from any OTHER USB4/TB4 adapters (e.g. after switching ports).
foreach ($other in $allUsb4) {
    if ($other.ifIndex -eq $ifIdx) { continue }
    $staleActive = @(Get-NetIPAddress -InterfaceIndex $other.ifIndex -AddressFamily IPv4 -PolicyStore ActiveStore | Where-Object { $_.IPAddress -eq $LocalIp })
    $stalePersist = @(Get-NetIPAddress -InterfaceIndex $other.ifIndex -AddressFamily IPv4 -PolicyStore PersistentStore | Where-Object { $_.IPAddress -eq $LocalIp })
    if ($staleActive.Count -gt 0 -or $stalePersist.Count -gt 0) {
        $staleActive | Remove-NetIPAddress -Confirm:$false
        $stalePersist | Remove-NetIPAddress -Confirm:$false
        Write-Log "Cleared stale $LocalIp from inactive USB4 adapter '$($other.Name)' (ifIndex=$($other.ifIndex))"
    }
}

# 2. Configure clean static $LocalIp/$PrefixLength with DHCP disabled and no default gateway.
$currentIps = @(Get-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 -PolicyStore ActiveStore)
$hasExact = ($currentIps.Count -eq 1 -and $currentIps[0].IPAddress -eq $LocalIp -and $currentIps[0].PrefixLength -eq $PrefixLength)

if (-not $hasExact) {
    Get-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 -PolicyStore ActiveStore | Remove-NetIPAddress -Confirm:$false
    Get-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 -PolicyStore PersistentStore | Remove-NetIPAddress -Confirm:$false
    Set-NetIPInterface -InterfaceIndex $ifIdx -AddressFamily IPv4 -Dhcp Disabled -InterfaceMetric $InterfaceMetric | Out-Null
    $newIp = New-NetIPAddress -InterfaceIndex $ifIdx -IPAddress $LocalIp -PrefixLength $PrefixLength -ErrorAction SilentlyContinue
    if ($newIp) {
        Write-Log "Configured '$alias' (ifIndex=$ifIdx) -> $LocalIp/$PrefixLength (metric=$InterfaceMetric)"
    } else {
        Write-Log "WARN: Failed to assign $LocalIp/$PrefixLength on '$alias' (ifIndex=$ifIdx)"
    }
} else {
    $iface = Get-NetIPInterface -InterfaceIndex $ifIdx -AddressFamily IPv4
    if ($iface -and ($iface.Dhcp -ne 'Disabled' -or $iface.InterfaceMetric -ne $InterfaceMetric)) {
        Set-NetIPInterface -InterfaceIndex $ifIdx -AddressFamily IPv4 -Dhcp Disabled -InterfaceMetric $InterfaceMetric | Out-Null
    }
}

# 3. Ensure Private network profile so Windows Firewall WarpKM UDP 48890 / TCP 48891 rules apply cleanly.
for ($attempt = 0; $attempt -lt 4; $attempt++) {
    $prof = Get-NetConnectionProfile -InterfaceIndex $ifIdx
    if ($prof) {
        if ($prof.NetworkCategory -ne 'Private') {
            Set-NetConnectionProfile -InterfaceIndex $ifIdx -NetworkCategory Private
            Write-Log "Set '$alias' NetworkCategory -> Private"
        }
        break
    }
    Start-Sleep -Milliseconds 500
}

# 4. Flush any stale/incomplete ARP neighbor entry for $PeerIp so WKM1 beacons immediately re-resolve L2.
if ($PeerIp) {
    $staleNbr = @(Get-NetNeighbor -InterfaceIndex $ifIdx -AddressFamily IPv4 | Where-Object {
        $_.IPAddress -eq $PeerIp -and ($_.State -eq 'Incomplete' -or $_.State -eq 'Unreachable')
    })
    if ($staleNbr.Count -gt 0) {
        $staleNbr | Remove-NetNeighbor -Confirm:$false
        Write-Log "Flushed stale ARP entry for $PeerIp on '$alias' (ifIndex=$ifIdx)"
    }
}
