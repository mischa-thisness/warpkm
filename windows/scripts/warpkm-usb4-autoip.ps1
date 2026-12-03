# WarpKM USB4 / Thunderbolt Direct P2P Auto-IP Provisioner (Windows)
# Assigns a point-to-point /30 address (no default gateway) to ONE USB4/Thunderbolt P2P networking
# adapter when this PC is cabled directly to a peer (default peer: 10.99.99.1/30, local: 10.99.99.2/30).
#
# Run elevated. It only touches an adapter whose driver description is exactly the Windows USB4 P2P
# or Thunderbolt Networking adapter (dock Ethernet NICs are never matched), or the adapter named by
# -InterfaceAlias. It never changes the network category (Public/Private) of any connection: instead it
# adds one inbound firewall rule for UDP 48890 limited to that adapter and its /30 subnet.
#
#   .\warpkm-usb4-autoip.ps1                       # configure the P2P adapter
#   .\warpkm-usb4-autoip.ps1 -InterfaceAlias 'Ethernet 5'
#   .\warpkm-usb4-autoip.ps1 -Remove               # undo: drop the address and rule, restore DHCP
#
# Log and saved adapter state: %ProgramData%\WarpKM\usb4-autoip.log / usb4-autoip-state.json
# (directory ACL: Administrators and SYSTEM only).
param(
    [string]$LocalIp = $(if ($env:WARPKM_USB4_LOCAL_IP) { $env:WARPKM_USB4_LOCAL_IP } else { '10.99.99.2' }),
    [ValidateRange(8, 32)]
    [int]$PrefixLength = 30,
    [string]$InterfaceAlias = $env:WARPKM_USB4_INTERFACE,
    [switch]$SkipFirewallRule,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$WarpUdpPort = 48890
$FirewallRuleName = 'WarpKM-USB4-P2P-UDP-48890'
# Exact driver descriptions of the inbox USB4 P2P and Thunderbolt Networking adapters ("#2" etc. when
# Windows numbers duplicates). Dock Ethernet NICs report their own vendor description and never match.
$P2PDescriptionPattern = '^(USB4(\(TM\))? P2P Network Adapter|Thunderbolt(\(TM\))? Networking)( #\d+)?$'

$dataDir = Join-Path $env:ProgramData 'WarpKM'
$logPath = Join-Path $dataDir 'usb4-autoip.log'
$statePath = Join-Path $dataDir 'usb4-autoip-state.json'
$trustedOwnerSids = @('S-1-5-32-544', 'S-1-5-18', [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value)

function Write-Log([string]$msg) {
    $line = '[{0}] {1}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $msg
    Write-Host $line
    try { Add-Content -LiteralPath $logPath -Value $line } catch { Write-Warning "Cannot write $logPath : $($_.Exception.Message)" }
}

function Test-IsAdministrator {
    $principal = New-Object System.Security.Principal.WindowsPrincipal([System.Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

# A standard user can pre-create %ProgramData%\WarpKM or plant a link at the log path. Take the folder
# over (Administrators owner, protected ACL for Administrators and SYSTEM only) and drop any log/state
# file that is a link or is not owned by an administrator before appending to it.
function Initialize-DataDirectory {
    if (Test-Path -LiteralPath $dataDir) {
        $item = Get-Item -LiteralPath $dataDir -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            throw "$dataDir is not a plain directory; remove it and run again."
        }
    } else {
        New-Item -ItemType Directory -Path $dataDir | Out-Null
    }
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $propagate = [System.Security.AccessControl.PropagationFlags]::None
    foreach ($sid in @('S-1-5-32-544', 'S-1-5-18')) {
        $identity = New-Object System.Security.Principal.SecurityIdentifier($sid)
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($identity, 'FullControl', $inherit, $propagate, 'Allow')
        $acl.AddAccessRule($rule)
    }
    $acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')))
    Set-Acl -LiteralPath $dataDir -AclObject $acl

    # Enumerate the directory rather than Test-Path each name: Test-Path follows links and reports a
    # dangling symlink as absent, which would let Add-Content create the link's target as admin.
    $names = @((Split-Path -Leaf $logPath), (Split-Path -Leaf $statePath))
    foreach ($file in @(Get-ChildItem -LiteralPath $dataDir -Force | Where-Object { $names -contains $_.Name })) {
        if ($file.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            # Delete the link itself, never what it points to.
            if ($file.PSIsContainer) { [System.IO.Directory]::Delete($file.FullName) } else { [System.IO.File]::Delete($file.FullName) }
            continue
        }
        if ($file.PSIsContainer) { throw "$($file.FullName) is a directory; remove it and run again." }
        $ownerSid = (Get-Acl -LiteralPath $file.FullName).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
        if ($trustedOwnerSids -notcontains $ownerSid) { [System.IO.File]::Delete($file.FullName) }
    }
}

function Get-NetworkCidr([string]$ip, [int]$prefix) {
    $bytes = ([System.Net.IPAddress]::Parse($ip)).GetAddressBytes()
    [Array]::Reverse($bytes)
    $value = [uint64][BitConverter]::ToUInt32($bytes, 0)
    $all = [uint64]4294967295
    $mask = ($all -shl (32 - $prefix)) -band $all
    $network = [BitConverter]::GetBytes([uint32]($value -band $mask))
    [Array]::Reverse($network)
    return '{0}/{1}' -f ([System.Net.IPAddress]::new($network)).ToString(), $prefix
}

function Find-P2PAdapter {
    if ($InterfaceAlias) {
        # Get-NetAdapter -Name takes wildcards: 'Ethernet*' or '*' would select dock and LAN NICs too.
        # Accept only a literal name that matches exactly one adapter.
        if ([System.Management.Automation.WildcardPattern]::ContainsWildcardCharacters($InterfaceAlias)) {
            throw "InterfaceAlias '$InterfaceAlias' contains wildcard characters; give the exact adapter name."
        }
        $nic = @(Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $InterfaceAlias })
        if ($nic.Count -ne 1) { throw "Expected exactly one network adapter named '$InterfaceAlias', found $($nic.Count)." }
        if ($nic[0].InterfaceDescription -notmatch $P2PDescriptionPattern) {
            Write-Log "WARNING: '$InterfaceAlias' ($($nic[0].InterfaceDescription)) is not a USB4/Thunderbolt P2P adapter; configuring it because -InterfaceAlias names it."
        }
        return $nic[0]
    }
    $found = @(Get-NetAdapter | Where-Object { $_.InterfaceDescription -match $P2PDescriptionPattern } | Sort-Object ifIndex)
    if ($found.Count -eq 0) { return $null }
    if ($found.Count -gt 1) {
        $names = ($found | ForEach-Object { "'$($_.Name)' ($($_.InterfaceDescription))" }) -join ', '
        Write-Log "WARNING: several P2P adapters found: $names. Configuring only '$($found[0].Name)'; pass -InterfaceAlias to pick another."
    }
    return $found[0]
}

function Set-WarpFirewallRule([string]$alias, [string]$remoteCidr) {
    Get-NetFirewallRule -Name $FirewallRuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -Name $FirewallRuleName -DisplayName "WarpKM UDP $WarpUdpPort (USB4/Thunderbolt P2P)" `
        -Direction Inbound -Action Allow -Protocol UDP -LocalPort $WarpUdpPort `
        -InterfaceAlias $alias -RemoteAddress $remoteCidr -Profile Any | Out-Null
    Write-Log "Firewall rule '$FirewallRuleName': inbound UDP $WarpUdpPort on '$alias' from $remoteCidr only"
}

function Invoke-Configure {
    $parsed = $null
    if (-not [System.Net.IPAddress]::TryParse($LocalIp, [ref]$parsed) -or $parsed.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork) {
        throw "LocalIp '$LocalIp' is not an IPv4 address."
    }
    $nic = Find-P2PAdapter
    if (-not $nic) { Write-Log 'No USB4/Thunderbolt P2P network adapter present; nothing to do.'; return }
    $alias = $nic.Name
    $ifIdx = $nic.ifIndex

    $elsewhere = @(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $LocalIp -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceIndex -ne $ifIdx })
    if ($elsewhere.Count -gt 0) {
        throw "$LocalIp is already assigned to interface index $($elsewhere[0].InterfaceIndex); refusing to assign it twice."
    }

    $current = @(Get-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 -ErrorAction SilentlyContinue)
    $existing = @($current | Where-Object { $_.IPAddress -eq $LocalIp -and $_.PrefixLength -eq $PrefixLength })
    if ($existing.Count -eq 0) {
        $ipIf = Get-NetIPInterface -InterfaceIndex $ifIdx -AddressFamily IPv4
        if (-not (Test-Path -LiteralPath $statePath)) {
            [pscustomobject]@{
                InterfaceAlias  = $alias
                InterfaceIndex  = $ifIdx
                Description     = $nic.InterfaceDescription
                Dhcp            = [string]$ipIf.Dhcp
                InterfaceMetric = $ipIf.InterfaceMetric
                AutomaticMetric = [string]$ipIf.AutomaticMetric
                PriorAddresses  = @($current | ForEach-Object { '{0}/{1}' -f $_.IPAddress, $_.PrefixLength })
            } | ConvertTo-Json | Set-Content -LiteralPath $statePath -Encoding UTF8
        }
        # Clear stale APIPA/old IPv4 addresses on this P2P adapter only.
        $current | Remove-NetIPAddress -Confirm:$false
        Set-NetIPInterface -InterfaceIndex $ifIdx -AddressFamily IPv4 -Dhcp Disabled -InterfaceMetric 15
        New-NetIPAddress -InterfaceIndex $ifIdx -AddressFamily IPv4 -IPAddress $LocalIp -PrefixLength $PrefixLength | Out-Null
        Write-Log "Configured '$alias' (ifIndex=$ifIdx, $($nic.InterfaceDescription)) -> $LocalIp/$PrefixLength"
    } else {
        Write-Log "'$alias' (ifIndex=$ifIdx) already has $LocalIp/$PrefixLength"
    }

    if (-not $SkipFirewallRule) {
        Set-WarpFirewallRule $alias (Get-NetworkCidr $LocalIp $PrefixLength)
    }
}

function Invoke-Remove {
    $state = $null
    if (Test-Path -LiteralPath $statePath) {
        $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    }
    $nic = $null
    if ($state) { $nic = Get-NetAdapter -InterfaceIndex $state.InterfaceIndex -ErrorAction SilentlyContinue }
    if (-not $nic) { $nic = Find-P2PAdapter }
    if ($nic) {
        Get-NetIPAddress -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -IPAddress $LocalIp -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false
        if ($state -and $state.AutomaticMetric -eq 'Enabled') {
            Set-NetIPInterface -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -AutomaticMetric Enabled
        } elseif ($state) {
            Set-NetIPInterface -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -InterfaceMetric $state.InterfaceMetric
        }
        # Without saved state assume the Windows default (DHCP on) for a P2P adapter.
        if (-not $state -or $state.Dhcp -eq 'Enabled') {
            Set-NetIPInterface -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -Dhcp Enabled
        }
        Write-Log "Removed $LocalIp from '$($nic.Name)' (ifIndex=$($nic.ifIndex)) and restored its DHCP setting"
    } else {
        Write-Log 'No P2P adapter found; only removing the firewall rule.'
    }
    Get-NetFirewallRule -Name $FirewallRuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    if (Test-Path -LiteralPath $statePath) { Remove-Item -LiteralPath $statePath -Force }
    Write-Log "Removed firewall rule '$FirewallRuleName'"
}

if (-not (Test-IsAdministrator)) {
    Write-Error 'warpkm-usb4-autoip.ps1 must run elevated (Run as administrator).' -ErrorAction Continue
    exit 1
}

try {
    Initialize-DataDirectory
    if ($Remove) { Invoke-Remove } else { Invoke-Configure }
    exit 0
} catch {
    Write-Log "FAILED: $($_.Exception.Message)"
    exit 1
}
