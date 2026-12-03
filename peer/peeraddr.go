package main

import (
	"net/netip"
	"strings"
)

// normalizePeerIP is the strict check for peer route fields (SEC-5). The desktop
// apps hand these values to adb and to the shell command adb runs on the phone,
// so only plain IP literals are stored. It returns the canonical address, "" for
// blank input, and ok=false for anything else: host names, IPv4 shorthand or
// leading zeros, IPv6 zones, or any character other than hex digits, '.' and ':'.
// Same rules as PeerAddress.cs, PeerAddress.swift and peer_ip_or_none() in
// mcp/warpkm_mcp.py.
func normalizePeerIP(value string) (string, bool) {
	v := strings.TrimSpace(value)
	if v == "" {
		return "", true
	}
	if len(v) > 45 {
		return "", false
	}
	for _, c := range v {
		isHex := (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')
		if !isHex && c != '.' && c != ':' {
			return "", false
		}
	}
	addr, err := netip.ParseAddr(v)
	if err != nil || addr.Zone() != "" {
		return "", false
	}
	if addr.Is4() && addr.String() != v {
		return "", false
	}
	return addr.String(), true
}
