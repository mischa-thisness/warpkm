#!/usr/bin/env bash
# WarpKM USB4 / Thunderbolt 4 Direct P2P Auto-IP & Route Guard (macOS)
# Symmetric companion to windows/scripts/warpkm-usb4-autoip.ps1:
#   - Ensures the macOS "Thunderbolt Bridge" network service is enabled and configured to static /30
#     (default local: 10.99.99.1 / 255.255.255.252, no router; default peer: 10.99.99.2).
#   - Applies jumbo MTU (9000) and net.inet.tcp.tso=0 to eliminate the macOS bridge0 asymmetric TX bug.
#   - Guards the 10.99.99.0/30 route onto bridge0 when active (preventing Tailscale exit-node
#     LAN-bypass route hijacks and clearing stale static UHLS self-MAC host routes).
#
# Usage:
#   ./warpkm-usb4-autoip.sh --status      # Read-only status check (no sudo required)
#   sudo ./warpkm-usb4-autoip.sh          # One-shot enable + configure + route guard
#   sudo ./warpkm-usb4-autoip.sh --install    # Install persistent LaunchDaemon + run now
#   sudo ./warpkm-usb4-autoip.sh --uninstall  # Remove persistent LaunchDaemon
set -euo pipefail

LOCAL_IP="${WARPKM_USB4_LOCAL_IP:-10.99.99.1}"
PEER_IP="${WARPKM_USB4_PEER_IP:-10.99.99.2}"
NETMASK="${WARPKM_USB4_NETMASK:-255.255.255.252}"
SUBNET="${WARPKM_USB4_SUBNET:-10.99.99.0/30}"
SERVICE="${WARPKM_USB4_SERVICE:-Thunderbolt Bridge}"
IFACE="${WARPKM_USB4_IFACE:-bridge0}"
MTU="${WARPKM_USB4_MTU:-9000}"
DISABLE_TSO="${WARPKM_USB4_DISABLE_TSO:-1}"

INSTALL_BIN="/usr/local/sbin/warpkm-usb4-autoip.sh"
PLIST_DEST="/Library/LaunchDaemons/dev.warpkm.usb4-autoip.plist"
LOG_FILE="/var/log/warpkm-usb4-autoip.log"

log_msg() {
  local ts
  ts="$(/bin/date '+%Y-%m-%d %H:%M:%S')"
  echo "[$ts] $*"
  if [[ -w "$(dirname "$LOG_FILE")" || -w "$LOG_FILE" ]]; then
    echo "[$ts] $*" >> "$LOG_FILE" 2>/dev/null || true
  fi
}

require_root() {
  if [[ "${EUID:-$(id -u)}" -ne 0 ]]; then
    echo "Error: root privileges required. Re-run with sudo:" >&2
    echo "  sudo $0 $*" >&2
    exit 1
  fi
}

cmd_status() {
  echo "=== WarpKM macOS USB4 / Thunderbolt Bridge Status ==="
  local enabled_state
  enabled_state="$(/usr/sbin/networksetup -getnetworkserviceenabled "$SERVICE" 2>&1 || true)"
  echo "Service '$SERVICE': $enabled_state"
  /usr/sbin/networksetup -getinfo "$SERVICE" 2>&1 | /usr/bin/sed 's/^/  /' || true
  echo "--- Interface ($IFACE) ---"
  /sbin/ifconfig "$IFACE" 2>&1 | /usr/bin/grep -E "^${IFACE}:|inet |status:|member:" | /usr/bin/sed 's/^/  /' || true
  echo "--- Route to $PEER_IP ---"
  /sbin/route -n get "$PEER_IP" 2>&1 | /usr/bin/grep -E 'route to:|destination:|gateway:|interface:|flags:' | /usr/bin/sed 's/^/  /' || true
  echo "--- ARP Neighbor ($PEER_IP) ---"
  /usr/sbin/arp -an 2>&1 | /usr/bin/grep -F "($PEER_IP)" | /usr/bin/sed 's/^/  /' || echo "  (none)"
  echo "--- TCP TSO ---"
  /usr/sbin/sysctl net.inet.tcp.tso 2>&1 | /usr/bin/sed 's/^/  /' || true
}

cmd_provision() {
  require_root

  # 1. Verify network service exists
  if ! /usr/sbin/networksetup -listallnetworkservices 2>/dev/null | /usr/bin/sed 's/^\*//' | /usr/bin/grep -Fxq "$SERVICE"; then
    log_msg "WARN: Network service '$SERVICE' not found in networksetup."
    exit 0
  fi

  # 2. Ensure Thunderbolt Bridge service is enabled
  local enabled_state
  enabled_state="$(/usr/sbin/networksetup -getnetworkserviceenabled "$SERVICE" 2>/dev/null || echo "Disabled")"
  if [[ "$enabled_state" != "Enabled" ]]; then
    /usr/sbin/networksetup -setnetworkserviceenabled "$SERVICE" on
    log_msg "Enabled network service '$SERVICE'"
  fi

  # 3. Ensure static /30 IPv4 with NO router (never hijacks default gateway)
  local info cur_ip cur_mask cur_router
  info="$(/usr/sbin/networksetup -getinfo "$SERVICE" 2>/dev/null || true)"
  cur_ip="$(printf '%s\n' "$info" | /usr/bin/awk -F': ' '/^IP address:/{print $2; exit}')"
  cur_mask="$(printf '%s\n' "$info" | /usr/bin/awk -F': ' '/^Subnet mask:/{print $2; exit}')"
  cur_router="$(printf '%s\n' "$info" | /usr/bin/awk -F': ' '/^Router:/{print $2; exit}')"

  if [[ "$cur_ip" != "$LOCAL_IP" || "$cur_mask" != "$NETMASK" || ( -n "$cur_router" && "$cur_router" != "(null)" && "$cur_router" != "none" ) ]]; then
    /usr/sbin/networksetup -setmanual "$SERVICE" "$LOCAL_IP" "$NETMASK"
    log_msg "Configured '$SERVICE' -> static $LOCAL_IP ($NETMASK), no router"
  fi

  # 4. Disable TCP TSO for bridge0 -> Windows USB4Net throughput stability (optional)
  if [[ "$DISABLE_TSO" == "1" ]]; then
    local cur_tso
    cur_tso="$(/usr/sbin/sysctl -n net.inet.tcp.tso 2>/dev/null || echo 1)"
    if [[ "$cur_tso" != "0" ]]; then
      /usr/sbin/sysctl -w net.inet.tcp.tso=0 >/dev/null 2>&1 || true
      log_msg "Set net.inet.tcp.tso=0"
    fi
  fi

  # 5. Align jumbo MTU on bridge0 and member Thunderbolt interfaces
  if [[ -n "$MTU" && "$MTU" =~ ^[0-9]+$ ]]; then
    local members iface_i
    members="$(/sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/awk '/member:/{print $2}')"
    for iface_i in $members "$IFACE"; do
      /sbin/ifconfig "$iface_i" mtu "$MTU" >/dev/null 2>&1 || true
    done
  fi

  # 6. Guard 10.99.99.0/30 route onto bridge0 when link is active
  if /sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/grep -q 'status: active'; then
    # Wait briefly for configd to publish the IPv4 address if just enabled
    local i
    for i in 1 2 3 4 5; do
      if /sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/grep -q "inet ${LOCAL_IP} "; then
        break
      fi
      /bin/sleep 0.3
    done

    if /sbin/ifconfig "$IFACE" 2>/dev/null | /usr/bin/grep -q "inet ${LOCAL_IP} "; then
      local route_out route_if route_flags
      route_out="$(/sbin/route -n get "$PEER_IP" 2>/dev/null || true)"
      route_if="$(printf '%s\n' "$route_out" | /usr/bin/awk '/interface:/{print $2; exit}')"
      route_flags="$(printf '%s\n' "$route_out" | /usr/bin/awk '/flags:/{print $2; exit}')"

      # Clear stale static UHLS host route (e.g., stuck self-MAC entry)
      if [[ "$route_flags" == *"STATIC"* && "$route_flags" == *"HOST"* ]]; then
        /sbin/route -n delete -host "$PEER_IP" >/dev/null 2>&1 || true
        log_msg "Cleared stale static host route for $PEER_IP"
        route_if="$(/sbin/route -n get "$PEER_IP" 2>/dev/null | /usr/bin/awk '/interface:/{print $2; exit}')"
      fi

      # Pin subnet onto bridge0 if VPN/Tailscale exit-node hijacked it
      if [[ "$route_if" != "$IFACE" ]]; then
        /sbin/route -n delete -net "$SUBNET" >/dev/null 2>&1 || true
        /sbin/route -n add -net "$SUBNET" -interface "$IFACE" >/dev/null 2>&1 || true
        log_msg "Pinned $SUBNET -> $IFACE (was ${route_if:-none})"
      fi
    fi
  fi
}

cmd_install() {
  require_root
  /bin/mkdir -p "$(dirname "$INSTALL_BIN")"
  /bin/cp "$0" "$INSTALL_BIN"
  /usr/sbin/chown root:wheel "$INSTALL_BIN"
  /bin/chmod 0755 "$INSTALL_BIN"

  cat > "$PLIST_DEST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>dev.warpkm.usb4-autoip</string>
  <key>ProgramArguments</key>
  <array>
    <string>${INSTALL_BIN}</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>WARPKM_USB4_LOCAL_IP</key>
    <string>${LOCAL_IP}</string>
    <key>WARPKM_USB4_PEER_IP</key>
    <string>${PEER_IP}</string>
    <key>WARPKM_USB4_NETMASK</key>
    <string>${NETMASK}</string>
    <key>WARPKM_USB4_SUBNET</key>
    <string>${SUBNET}</string>
  </dict>
  <key>RunAtLoad</key>
  <true/>
  <key>WatchPaths</key>
  <array>
    <string>/Library/Preferences/SystemConfiguration/preferences.plist</string>
  </array>
  <key>StartInterval</key>
  <integer>300</integer>
  <key>ThrottleInterval</key>
  <integer>5</integer>
  <key>StandardOutPath</key>
  <string>${LOG_FILE}</string>
  <key>StandardErrorPath</key>
  <string>${LOG_FILE}</string>
</dict>
</plist>
EOF
  /usr/sbin/chown root:wheel "$PLIST_DEST"
  /bin/chmod 0644 "$PLIST_DEST"

  /bin/launchctl bootout system/dev.warpkm.usb4-autoip >/dev/null 2>&1 || true
  /bin/launchctl bootstrap system "$PLIST_DEST"
  log_msg "Installed and loaded LaunchDaemon dev.warpkm.usb4-autoip ($PLIST_DEST)"
  cmd_provision
}

cmd_uninstall() {
  require_root
  /bin/launchctl bootout system/dev.warpkm.usb4-autoip >/dev/null 2>&1 || true
  /bin/rm -f "$PLIST_DEST" "$INSTALL_BIN"
  echo "Removed dev.warpkm.usb4-autoip LaunchDaemon and $INSTALL_BIN"
}

case "${1:-}" in
  --status|-s)    cmd_status ;;
  --install)      cmd_install ;;
  --uninstall)    cmd_uninstall ;;
  --help|-h)
    echo "Usage: $0 [--status | --install | --uninstall]"
    ;;
  "")             cmd_provision ;;
  *)
    echo "Unknown argument: $1 (try --help)" >&2
    exit 2
    ;;
esac
