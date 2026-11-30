# WarpKM USB4 / Thunderbolt 4 Direct P2P Auto-IP Provisioner (Windows)
# Assigns a link-local point-to-point /30 address (no default gateway) to the USB4/TB4 P2P adapter
# when connected directly to a peer machine (default peer: 10.99.99.1/30, local: 10.99.99.2/30).
param(
    [string]$LocalIp = $(if ($env:WARPKM_USB4_LOCAL_IP) { $env:WARPKM_USB4_LOCAL_IP } else { '10.99.99.2' }),
    [int]$PrefixLength = 30
)

$ErrorActionPreference = 'SilentlyContinue'
$logPath = Join-Path $env:ProgramData 'WarpKM\usb4-autoip.log'
New-Item -ItemType Directory -Force -Path (Split-Path $logPath) | Out-Null

function Write-Log($msg) {
    $ts = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    Add-Content -Path $logPath -Value "[$ts] $msg"
}

$nics = Get-NetAdapter | Where-Object {
    ($_.InterfaceDescription -match 'USB4|Thunderbolt|P2P Network') -or ($_.Name -match 'USB4|Thunderbolt')
}

if (-not $nics) {
    exit 0
}

foreach ($nic in $nics) {
    $alias = $nic.Name
    $ifIdx = $nic.ifIndex
    $existing = Get-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 | Where-Object { $_.IPAddress -eq $LocalIp -and $_.PrefixLength -eq $PrefixLength }
    if (-not $existing) {
        # Clear any stale APIPA/old IPv4 addresses on the P2P NIC only
        Get-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 | Remove-NetIPAddress -Confirm:$false
        Set-NetIPInterface -InterfaceIndex $ifIdx -Dhcp Disabled -InterfaceMetric 15
        New-NetIPAddress -InterfaceIndex $ifIdx -IPAddress $LocalIp -PrefixLength $PrefixLength | Out-Null
        Write-Log "Configured '$alias' (ifIndex=$ifIdx) -> $LocalIp/$PrefixLength"
    }
    # Ensure Private profile so Windows Firewall WarpKM UDP 48890 rule applies cleanly
    $prof = Get-NetConnectionProfile -InterfaceIndex $ifIdx
    if ($prof -and $prof.NetworkCategory -ne 'Private') {
        Set-NetConnectionProfile -InterfaceIndex $ifIdx -NetworkCategory Private
        Write-Log "Set '$alias' NetworkCategory -> Private"
    }
}
