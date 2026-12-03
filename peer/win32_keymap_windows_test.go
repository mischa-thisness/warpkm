//go:build windows

package main

import "testing"

// The Windows host maps the main Return key to HID Return and only the extended one to KP Enter,
// whatever the map iteration order (COR-23); right Ctrl/Alt/Shift come from the flags and scan code.
func TestHookKeyToHID(t *testing.T) {
	cases := []struct {
		vk, scan, flags uint32
		want            uint16
	}{
		{0x0D, 0x1C, 0, 0x28},              // Return
		{0x0D, 0x1C, LLKHF_EXTENDED, 0x58}, // KP Enter
		{0x11, 0x1D, 0, 0xE0},              // Left Ctrl (generic VK)
		{0x11, 0x1D, LLKHF_EXTENDED, 0xE4}, // Right Ctrl (generic VK)
		{0x12, 0x38, LLKHF_EXTENDED, 0xE6}, // Right Alt (generic VK)
		{0x10, 0x36, 0, 0xE5},              // Right Shift (generic VK)
		{0xA2, 0x1D, 0, 0xE0},              // VK_LCONTROL
		{0x41, 0x1E, 0, 0x04},              // A
	}
	for _, c := range cases {
		got, ok := hookKeyToHID(c.vk, c.scan, c.flags)
		if !ok || got != c.want {
			t.Errorf("vk %#x flags %#x: got %#x (ok=%v), want %#x", c.vk, c.flags, got, ok, c.want)
		}
	}
	if hid := winVKToHID[0x0D]; hid != 0x28 {
		t.Fatalf("winVKToHID[VK_RETURN] = %#x, want 0x28", hid)
	}
}
