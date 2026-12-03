//go:build windows

package main

import (
	"fmt"
	"log"
	"runtime"
	"sync"
	"syscall"
	"unicode/utf16"
	"unsafe"
)

var (
	user32   = syscall.NewLazyDLL("user32.dll")
	kernel32 = syscall.NewLazyDLL("kernel32.dll")
	winmm    = syscall.NewLazyDLL("winmm.dll")

	procSendInput                   = user32.NewProc("SendInput")
	procGetCursorPos                = user32.NewProc("GetCursorPos")
	procSetCursorPos                = user32.NewProc("SetCursorPos")
	procGetSystemMetrics            = user32.NewProc("GetSystemMetrics")
	procSetProcessDpiAwarenessCtx   = user32.NewProc("SetProcessDpiAwarenessContext")
	procOpenClipboard               = user32.NewProc("OpenClipboard")
	procCloseClipboard              = user32.NewProc("CloseClipboard")
	procEmptyClipboard              = user32.NewProc("EmptyClipboard")
	procGetClipboardData            = user32.NewProc("GetClipboardData")
	procSetClipboardData            = user32.NewProc("SetClipboardData")
	procGlobalAlloc                 = kernel32.NewProc("GlobalAlloc")
	procGlobalLock                  = kernel32.NewProc("GlobalLock")
	procGlobalUnlock                = kernel32.NewProc("GlobalUnlock")
	procGlobalSize                  = kernel32.NewProc("GlobalSize")
	procGetCurrentProcess           = kernel32.NewProc("GetCurrentProcess")
	procSetPriorityClass            = kernel32.NewProc("SetPriorityClass")
	procTimeBeginPeriod             = winmm.NewProc("timeBeginPeriod")
	procTimeEndPeriod               = winmm.NewProc("timeEndPeriod")
	procSetWindowsHookExW           = user32.NewProc("SetWindowsHookExW")
	procUnhookWindowsHookEx         = user32.NewProc("UnhookWindowsHookEx")
	procCallNextHookEx              = user32.NewProc("CallNextHookEx")
	procGetMessageW                 = user32.NewProc("GetMessageW")
	procPostThreadMessageW          = user32.NewProc("PostThreadMessageW")
	procGetCurrentThreadId          = kernel32.NewProc("GetCurrentThreadId")
)

var (
	procEnumDisplayMonitors = user32.NewProc("EnumDisplayMonitors")
	procGetMonitorInfoW     = user32.NewProc("GetMonitorInfoW")
)

const (
	INPUT_MOUSE    = 0
	INPUT_KEYBOARD = 1

	MOUSEEVENTF_MOVE       = 0x0001
	MOUSEEVENTF_LEFTDOWN   = 0x0002
	MOUSEEVENTF_LEFTUP     = 0x0004
	MOUSEEVENTF_RIGHTDOWN  = 0x0008
	MOUSEEVENTF_RIGHTUP    = 0x0010
	MOUSEEVENTF_MIDDLEDOWN = 0x0020
	MOUSEEVENTF_MIDDLEUP   = 0x0040
	MOUSEEVENTF_XDOWN      = 0x0080
	MOUSEEVENTF_XUP        = 0x0100
	MOUSEEVENTF_WHEEL      = 0x0800
	MOUSEEVENTF_HWHEEL     = 0x01000

	XBUTTON1 = 0x0001
	XBUTTON2 = 0x0002

	KEYEVENTF_EXTENDEDKEY = 0x0001
	KEYEVENTF_KEYUP       = 0x0002
	KEYEVENTF_SCANCODE    = 0x0008

	SM_XVIRTUALSCREEN  = 76
	SM_YVIRTUALSCREEN  = 77
	SM_CXVIRTUALSCREEN = 78
	SM_CYVIRTUALSCREEN = 79

	CF_UNICODETEXT      = 13
	GMEM_MOVEABLE       = 0x0002
	HIGH_PRIORITY_CLASS = 0x00000080

	WH_KEYBOARD_LL = 13
	WH_MOUSE_LL    = 14
	WM_MOUSEMOVE   = 0x0200
	WM_LBUTTONDOWN = 0x0201
	WM_LBUTTONUP   = 0x0202
	WM_RBUTTONDOWN = 0x0204
	WM_RBUTTONUP   = 0x0205
	WM_MBUTTONDOWN = 0x0207
	WM_MBUTTONUP   = 0x0208
	WM_MOUSEWHEEL  = 0x020A
	WM_XBUTTONDOWN = 0x020B
	WM_XBUTTONUP   = 0x020C
	WM_MOUSEHWHEEL = 0x020E
	WM_KEYDOWN     = 0x0100
	WM_KEYUP       = 0x0101
	WM_SYSKEYDOWN  = 0x0104
	WM_SYSKEYUP    = 0x0105
	WM_QUIT        = 0x0012
	LLMHF_INJECTED = 0x00000001
	LLKHF_INJECTED = 0x00000010
	LLKHF_EXTENDED = 0x00000001
)

type POINT struct {
	X int32
	Y int32
}

// 40-byte amd64 Windows INPUT struct (MOUSEINPUT variant)
type mouseInputWin struct {
	Type        uint32
	_pad0       uint32
	Dx          int32
	Dy          int32
	MouseData   uint32
	DwFlags     uint32
	Time        uint32
	_pad1       uint32
	DwExtraInfo uintptr
}

// 40-byte amd64 Windows INPUT struct (KEYBDINPUT variant)
type keybdInputWin struct {
	Type        uint32
	_pad0       uint32
	WVk         uint16
	WScan       uint16
	DwFlags     uint32
	Time        uint32
	_pad1       uint32
	DwExtraInfo uintptr
	_pad2       uint64
}

type msllHookStruct struct {
	Pt          POINT
	MouseData   uint32
	Flags       uint32
	Time        uint32
	DwExtraInfo uintptr
}

type kbdllHookStruct struct {
	VkCode      uint32
	ScanCode    uint32
	Flags       uint32
	Time        uint32
	DwExtraInfo uintptr
}

type msgWin struct {
	Hwnd    uintptr
	Message uint32
	WParam  uintptr
	LParam  uintptr
	Time    uint32
	Pt      POINT
	LPriv   uint32
}

func init() {
	if unsafe.Sizeof(mouseInputWin{}) != 40 {
		panic(fmt.Sprintf("mouseInputWin size=%d want 40", unsafe.Sizeof(mouseInputWin{})))
	}
	if unsafe.Sizeof(keybdInputWin{}) != 40 {
		panic(fmt.Sprintf("keybdInputWin size=%d want 40", unsafe.Sizeof(keybdInputWin{})))
	}
}

func platformOSCode() uint8 { return 2 } // Windows

// platformCanInject is true: SendInput injects keyboard and mouse input.
func platformCanInject() bool { return true }

// platformClipboardCapability reports what clipboard sync can do: read and write CF_UNICODETEXT.
func platformClipboardCapability() (read, write bool, note string) {
	return true, true, ""
}

func platformInit() func() {
	// Per-Monitor DPI Aware v2 (-4 as HANDLE)
	dpiAwareV2 := ^uintptr(3) // -4
	procSetProcessDpiAwarenessCtx.Call(dpiAwareV2)
	procTimeBeginPeriod.Call(1)
	hProc, _, _ := procGetCurrentProcess.Call()
	procSetPriorityClass.Call(hProc, HIGH_PRIORITY_CLASS)
	return func() {
		procTimeEndPeriod.Call(1)
	}
}

func getScreenBounds() ScreenBounds {
	x, _, _ := procGetSystemMetrics.Call(SM_XVIRTUALSCREEN)
	y, _, _ := procGetSystemMetrics.Call(SM_YVIRTUALSCREEN)
	w, _, _ := procGetSystemMetrics.Call(SM_CXVIRTUALSCREEN)
	h, _, _ := procGetSystemMetrics.Call(SM_CYVIRTUALSCREEN)
	if int32(w) <= 0 {
		w = 1920
	}
	if int32(h) <= 0 {
		h = 1080
	}
	return ScreenBounds{X: int32(x), Y: int32(y), W: int32(w), H: int32(h)}
}

const (
	SM_CXSCREEN = 0
	SM_CYSCREEN = 1
)

type rectWin struct {
	Left, Top, Right, Bottom int32
}

type monitorInfoWin struct {
	CbSize    uint32
	RcMonitor rectWin
	RcWork    rectWin
	DwFlags   uint32
}

var (
	monitorEnumMu   sync.Mutex
	monitorEnumOnce sync.Once
	monitorEnumCB   uintptr
	monitorRects    []ScreenBounds
)

// listMonitors returns the desktop rectangle of every active monitor, in virtual-screen pixels.
func listMonitors() []ScreenBounds {
	monitorEnumOnce.Do(func() {
		monitorEnumCB = syscall.NewCallback(func(hMonitor, hdc, lprc, lparam uintptr) uintptr {
			mi := monitorInfoWin{CbSize: uint32(unsafe.Sizeof(monitorInfoWin{}))}
			if r, _, _ := procGetMonitorInfoW.Call(hMonitor, uintptr(unsafe.Pointer(&mi))); r != 0 {
				rc := mi.RcMonitor
				if rc.Right > rc.Left && rc.Bottom > rc.Top {
					monitorRects = append(monitorRects, ScreenBounds{X: rc.Left, Y: rc.Top, W: rc.Right - rc.Left, H: rc.Bottom - rc.Top})
				}
			}
			return 1
		})
	})
	monitorEnumMu.Lock()
	defer monitorEnumMu.Unlock()
	monitorRects = monitorRects[:0]
	procEnumDisplayMonitors.Call(0, 0, monitorEnumCB, 0)
	return append([]ScreenBounds(nil), monitorRects...)
}

// edgeDisplaySize is the size of the monitor adjoining edge, or of the primary monitor for
// EdgeUnknown, as HELLO advertises it (COR-32). The virtual-screen union is not used: a peer
// derives the remote display's aspect from this size for its physical portal presets.
func edgeDisplaySize(edge uint8) (int32, int32) {
	if d, ok := outermostOnEdge(listMonitors(), edge); ok {
		return d.W, d.H
	}
	w, _, _ := procGetSystemMetrics.Call(SM_CXSCREEN)
	h, _, _ := procGetSystemMetrics.Call(SM_CYSCREEN)
	if int32(w) <= 0 || int32(h) <= 0 {
		b := getScreenBounds()
		return b.W, b.H
	}
	return int32(w), int32(h)
}

func getCursorPos() (int32, int32, bool) {
	var pt POINT
	r, _, _ := procGetCursorPos.Call(uintptr(unsafe.Pointer(&pt)))
	return pt.X, pt.Y, r != 0
}

func setCursorPos(x, y int32) {
	procSetCursorPos.Call(uintptr(x), uintptr(y))
}

func injectMouseRel(dx, dy int16) bool {
	inp := mouseInputWin{
		Type:    INPUT_MOUSE,
		Dx:      int32(dx),
		Dy:      int32(dy),
		DwFlags: MOUSEEVENTF_MOVE,
	}
	r, _, _ := procSendInput.Call(1, uintptr(unsafe.Pointer(&inp)), 40)
	return r == 1
}

func injectMouseBtn(btn uint8, down bool) {
	var flags uint32
	var mdata uint32
	switch btn {
	case BtnLeft:
		if down {
			flags = MOUSEEVENTF_LEFTDOWN
		} else {
			flags = MOUSEEVENTF_LEFTUP
		}
	case BtnRight:
		if down {
			flags = MOUSEEVENTF_RIGHTDOWN
		} else {
			flags = MOUSEEVENTF_RIGHTUP
		}
	case BtnMiddle:
		if down {
			flags = MOUSEEVENTF_MIDDLEDOWN
		} else {
			flags = MOUSEEVENTF_MIDDLEUP
		}
	case BtnX1:
		mdata = XBUTTON1
		if down {
			flags = MOUSEEVENTF_XDOWN
		} else {
			flags = MOUSEEVENTF_XUP
		}
	case BtnX2:
		mdata = XBUTTON2
		if down {
			flags = MOUSEEVENTF_XDOWN
		} else {
			flags = MOUSEEVENTF_XUP
		}
	default:
		return
	}
	inp := mouseInputWin{
		Type:      INPUT_MOUSE,
		MouseData: mdata,
		DwFlags:   flags,
	}
	procSendInput.Call(1, uintptr(unsafe.Pointer(&inp)), 40)
}

func injectMouseWheel(dx, dy int16, flags uint8) {
	// dy > 0 scrolls up in Windows WHEEL_DELTA (120 per notch).
	// If flags&1 == 1 (hi-res pixel deltas from macOS trackpad/scroll), scale gently; else notch*120.
	if dy != 0 {
		delta := int32(dy)
		if flags&1 != 0 {
			delta = delta * 8
		} else {
			delta = delta * 120
		}
		inp := mouseInputWin{
			Type:      INPUT_MOUSE,
			MouseData: uint32(delta),
			DwFlags:   MOUSEEVENTF_WHEEL,
		}
		procSendInput.Call(1, uintptr(unsafe.Pointer(&inp)), 40)
	}
	if dx != 0 {
		delta := int32(dx)
		if flags&1 != 0 {
			delta = -delta * 8
		} else {
			delta = -delta * 120
		}
		inp := mouseInputWin{
			Type:      INPUT_MOUSE,
			MouseData: uint32(delta),
			DwFlags:   MOUSEEVENTF_HWHEEL,
		}
		procSendInput.Call(1, uintptr(unsafe.Pointer(&inp)), 40)
	}
}

type winKeySpec struct {
	scan uint16
	ext  bool
	vk   uint16
}

// Complete USB HID Usage Page 0x07 -> Windows AT Set-1 ScanCode + Extended flag + VK table
var hidToWinKey = map[uint16]winKeySpec{
	// Letters A-Z (0x04..0x1D)
	0x04: {0x1E, false, 0x41}, 0x05: {0x30, false, 0x42}, 0x06: {0x2E, false, 0x43},
	0x07: {0x20, false, 0x44}, 0x08: {0x12, false, 0x45}, 0x09: {0x21, false, 0x46},
	0x0A: {0x22, false, 0x47}, 0x0B: {0x23, false, 0x48}, 0x0C: {0x17, false, 0x49},
	0x0D: {0x24, false, 0x4A}, 0x0E: {0x25, false, 0x4B}, 0x0F: {0x26, false, 0x4C},
	0x10: {0x32, false, 0x4D}, 0x11: {0x31, false, 0x4E}, 0x12: {0x18, false, 0x4F},
	0x13: {0x19, false, 0x50}, 0x14: {0x10, false, 0x51}, 0x15: {0x13, false, 0x52},
	0x16: {0x1F, false, 0x53}, 0x17: {0x14, false, 0x54}, 0x18: {0x16, false, 0x55},
	0x19: {0x2F, false, 0x56}, 0x1A: {0x11, false, 0x57}, 0x1B: {0x2D, false, 0x58},
	0x1C: {0x15, false, 0x59}, 0x1D: {0x2C, false, 0x5A},
	// Digits 1-0 (0x1E..0x27)
	0x1E: {0x02, false, 0x31}, 0x1F: {0x03, false, 0x32}, 0x20: {0x04, false, 0x33},
	0x21: {0x05, false, 0x34}, 0x22: {0x06, false, 0x35}, 0x23: {0x07, false, 0x36},
	0x24: {0x08, false, 0x37}, 0x25: {0x09, false, 0x38}, 0x26: {0x0A, false, 0x39},
	0x27: {0x0B, false, 0x30},
	// Control & punctuation
	0x28: {0x1C, false, 0x0D}, // Return
	0x29: {0x01, false, 0x1B}, // Escape
	0x2A: {0x0E, false, 0x08}, // Backspace
	0x2B: {0x0F, false, 0x09}, // Tab
	0x2C: {0x39, false, 0x20}, // Space
	0x2D: {0x0C, false, 0xBD}, // -
	0x2E: {0x0D, false, 0xBB}, // =
	0x2F: {0x1A, false, 0xDB}, // [
	0x30: {0x1B, false, 0xDD}, // ]
	0x31: {0x2B, false, 0xDC}, // \
	0x33: {0x27, false, 0xBA}, // ;
	0x34: {0x28, false, 0xDE}, // '
	0x35: {0x29, false, 0xC0}, // `
	0x36: {0x33, false, 0xBC}, // ,
	0x37: {0x34, false, 0xBE}, // .
	0x38: {0x35, false, 0xBF}, // /
	0x39: {0x3A, false, 0x14}, // CapsLock
	// F1-F12
	0x3A: {0x3B, false, 0x70}, 0x3B: {0x3C, false, 0x71}, 0x3C: {0x3D, false, 0x72},
	0x3D: {0x3E, false, 0x73}, 0x3E: {0x3F, false, 0x74}, 0x3F: {0x40, false, 0x75},
	0x40: {0x41, false, 0x76}, 0x41: {0x42, false, 0x77}, 0x42: {0x43, false, 0x78},
	0x43: {0x44, false, 0x79}, 0x44: {0x57, false, 0x7A}, 0x45: {0x58, false, 0x7B},
	// Nav keys (extended)
	0x46: {0x37, true, 0x2C},  // PrintScreen
	0x49: {0x52, true, 0x2D},  // Insert
	0x4A: {0x47, true, 0x24},  // Home
	0x4B: {0x49, true, 0x21},  // PageUp
	0x4C: {0x53, true, 0x2E},  // Delete
	0x4D: {0x4F, true, 0x23},  // End
	0x4E: {0x51, true, 0x22},  // PageDown
	0x4F: {0x4D, true, 0x27},  // RightArrow
	0x50: {0x4B, true, 0x25},  // LeftArrow
	0x51: {0x50, true, 0x28},  // DownArrow
	0x52: {0x48, true, 0x26},  // UpArrow
	// Numpad (full-size and southpaw keyboards)
	0x53: {0x45, true, 0x90},  // NumLock
	0x54: {0x35, true, 0x6F},  // KP /
	0x55: {0x37, false, 0x6A}, // KP *
	0x56: {0x4A, false, 0x6D}, // KP -
	0x57: {0x4E, false, 0x6B}, // KP +
	0x58: {0x1C, true, 0x0D},  // KP Enter
	0x59: {0x4F, false, 0x61}, 0x5A: {0x50, false, 0x62}, 0x5B: {0x51, false, 0x63},
	0x5C: {0x4B, false, 0x64}, 0x5D: {0x4C, false, 0x65}, 0x5E: {0x4D, false, 0x66},
	0x5F: {0x47, false, 0x67}, 0x60: {0x48, false, 0x68}, 0x61: {0x49, false, 0x69},
	0x62: {0x52, false, 0x60}, 0x63: {0x53, false, 0x6E},
	// ISO Non-US Backslash & Context Menu / Apps
	0x64: {0x56, false, 0xE2}, // VK_OEM_102
	0x65: {0x5D, true, 0x5D},  // VK_APPS
	// F13-F20
	0x68: {0x64, false, 0x7C}, 0x69: {0x65, false, 0x7D}, 0x6A: {0x66, false, 0x7E},
	0x6B: {0x67, false, 0x7F}, 0x6C: {0x68, false, 0x80}, 0x6D: {0x69, false, 0x81},
	0x6E: {0x6A, false, 0x82}, 0x6F: {0x6B, false, 0x83},
	// Media / Audio keys
	0x7F: {0x00, false, 0xAD}, // VK_VOLUME_MUTE
	0x80: {0x00, false, 0xAF}, // VK_VOLUME_UP
	0x81: {0x00, false, 0xAE}, // VK_VOLUME_DOWN
	0xE8: {0x00, false, 0xB3}, // VK_MEDIA_PLAY_PAUSE
	0xE9: {0x00, false, 0xB0}, // VK_MEDIA_NEXT_TRACK
	0xEA: {0x00, false, 0xB1}, // VK_MEDIA_PREV_TRACK
	// Modifiers (0xE0..0xE7)
	0xE0: {0x1D, false, 0xA2}, // Left Ctrl
	0xE1: {0x2A, false, 0xA0}, // Left Shift
	0xE2: {0x38, false, 0xA4}, // Left Alt
	0xE3: {0x5B, true, 0x5B},  // Left GUI (Win)
	0xE4: {0x1D, true, 0xA3},  // Right Ctrl
	0xE5: {0x36, false, 0xA1}, // Right Shift
	0xE6: {0x38, true, 0xA5},  // Right Alt
	0xE7: {0x5C, true, 0x5C},  // Right GUI (Win)
}

var (
	heldKeysMu sync.Mutex
	heldKeys   = make(map[uint16]bool)
	heldBtns   = make(map[uint8]bool)
)

func injectKey(hidUsage uint16, down bool) {
	spec, ok := hidToWinKey[hidUsage]
	if !ok {
		return
	}
	heldKeysMu.Lock()
	if down {
		heldKeys[hidUsage] = true
	} else {
		delete(heldKeys, hidUsage)
	}
	heldKeysMu.Unlock()

	var flags uint32 = KEYEVENTF_SCANCODE
	if spec.ext {
		flags |= KEYEVENTF_EXTENDEDKEY
	}
	if !down {
		flags |= KEYEVENTF_KEYUP
	}
	// Modifiers, Apps, F13-F20, and Media keys use VK directly for reliable Windows dispatch
	var vk uint16 = 0
	switch hidUsage {
	case 0xE0, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7,
		0x65, 0x68, 0x69, 0x6A, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F,
		0x7F, 0x80, 0x81, 0xE8, 0xE9, 0xEA:
		vk = spec.vk
		flags &^= KEYEVENTF_SCANCODE
	}
	inp := keybdInputWin{
		Type:    INPUT_KEYBOARD,
		WVk:     vk,
		WScan:   spec.scan,
		DwFlags: flags,
	}
	procSendInput.Call(1, uintptr(unsafe.Pointer(&inp)), 40)
}

func trackMouseBtn(btn uint8, down bool) {
	heldKeysMu.Lock()
	if down {
		heldBtns[btn] = true
	} else {
		delete(heldBtns, btn)
	}
	heldKeysMu.Unlock()
	injectMouseBtn(btn, down)
}

func releaseAllInjected() {
	heldKeysMu.Lock()
	keys := make([]uint16, 0, len(heldKeys))
	for k := range heldKeys {
		keys = append(keys, k)
	}
	btns := make([]uint8, 0, len(heldBtns))
	for b := range heldBtns {
		btns = append(btns, b)
	}
	heldKeys = make(map[uint16]bool)
	heldBtns = make(map[uint8]bool)
	heldKeysMu.Unlock()

	for _, k := range keys {
		injectKey(k, false)
	}
	for _, b := range btns {
		injectMouseBtn(b, false)
	}
}

func setClipboardText(text string) {
	if text == "" {
		return
	}
	u16 := utf16.Encode([]rune(text))
	u16 = append(u16, 0)
	byteLen := uintptr(len(u16) * 2)

	r, _, _ := procOpenClipboard.Call(0)
	if r == 0 {
		return
	}
	defer procCloseClipboard.Call()
	procEmptyClipboard.Call()

	hMem, _, _ := procGlobalAlloc.Call(GMEM_MOVEABLE, byteLen)
	if hMem == 0 {
		return
	}
	ptr, _, _ := procGlobalLock.Call(hMem)
	if ptr == 0 {
		return
	}
	dst := unsafe.Slice((*uint16)(unsafe.Pointer(ptr)), len(u16))
	copy(dst, u16)
	procGlobalUnlock.Call(hMem)
	procSetClipboardData.Call(CF_UNICODETEXT, hMem)
}

func getClipboardText() string {
	r, _, _ := procOpenClipboard.Call(0)
	if r == 0 {
		return ""
	}
	defer procCloseClipboard.Call()
	hMem, _, _ := procGetClipboardData.Call(CF_UNICODETEXT)
	if hMem == 0 {
		return ""
	}
	ptr, _, _ := procGlobalLock.Call(hMem)
	if ptr == 0 {
		return ""
	}
	defer procGlobalUnlock.Call(hMem)
	// Another process owns this block and need not NUL-terminate it: never read past
	// GlobalSize (SEC-27), and keep the existing 4096-unit cap.
	size, _, _ := procGlobalSize.Call(hMem)
	n := int(size / 2)
	if n > maxClipboardReadUnits {
		n = maxClipboardReadUnits
	}
	if n == 0 {
		return ""
	}
	src := unsafe.Slice((*uint16)(unsafe.Pointer(ptr)), n)
	end := 0
	for end < n && src[end] != 0 {
		end++
	}
	return string(utf16.Decode(src[:end]))
}

// maxClipboardReadUnits caps how many UTF-16 units getClipboardText reads from CF_UNICODETEXT.
const maxClipboardReadUnits = 4096

// Win32 Host Mode (when PC acts as Host -> Mac as Client)
// Uses WH_MOUSE_LL + WH_KEYBOARD_LL on a dedicated OS-locked thread.
var (
	winHostMu        sync.Mutex
	winHostActive    bool
	winHostCapturing bool
	winHostEdge      uint8 = EdgeRight
	winHostAnchorX   int32
	winHostAnchorY   int32
	winHostCallbacks hostEventHandler
	winHostThreadID  uint32
)

// winVKToHID maps a virtual-key code to its HID usage. It is built once, before the first hook
// thread starts, and only read afterwards: rebuilding it on a second startHostCapture while the
// hooks read it was a concurrent map write. Where several HID usages share a VK (VK_RETURN is
// both Return and KP Enter) the non-extended key wins, so the result does not depend on map
// iteration order; hookKeyToHID tells the extended twin apart by LLKHF_EXTENDED.
var (
	winVKToHIDOnce sync.Once
	winVKToHID     map[uint32]uint16
)

func initWinVKToHID() {
	winVKToHIDOnce.Do(func() {
		m := make(map[uint32]uint16, len(hidToWinKey)+3)
		for hid, spec := range hidToWinKey {
			if spec.vk == 0 {
				continue
			}
			vk := uint32(spec.vk)
			prev, exists := m[vk]
			if !exists {
				m[vk] = hid
				continue
			}
			prevExt := hidToWinKey[prev].ext
			if (prevExt && !spec.ext) || (prevExt == spec.ext && hid < prev) {
				m[vk] = hid
			}
		}
		// Standard VK overrides
		m[0x10] = 0xE1 // VK_SHIFT
		m[0x11] = 0xE0 // VK_CONTROL
		m[0x12] = 0xE2 // VK_MENU
		winVKToHID = m
	})
}

// hookKeyToHID maps a WH_KEYBOARD_LL event to its HID usage. VK_RETURN, VK_CONTROL and VK_MENU
// are told apart by LLKHF_EXTENDED and VK_SHIFT by its scan code, as the C# host's
// WkmProto.TryWinToHid does: the main Return key is 0x28 and only the extended one KP Enter.
func hookKeyToHID(vk, scan, flags uint32) (uint16, bool) {
	ext := flags&LLKHF_EXTENDED != 0
	switch vk {
	case 0x0D: // VK_RETURN
		if ext {
			return 0x58, true
		}
		return 0x28, true
	case 0x10: // VK_SHIFT
		if scan == 0x36 {
			return 0xE5, true
		}
		return 0xE1, true
	case 0x11: // VK_CONTROL
		if ext {
			return 0xE4, true
		}
		return 0xE0, true
	case 0x12: // VK_MENU
		if ext {
			return 0xE6, true
		}
		return 0xE2, true
	}
	initWinVKToHID()
	hid, ok := winVKToHID[vk]
	return hid, ok
}

func startHostCapture(edge uint8, cb hostEventHandler) {
	initWinVKToHID()
	winHostMu.Lock()
	if winHostActive {
		winHostEdge = edge
		winHostCallbacks = cb
		winHostMu.Unlock()
		return
	}
	winHostActive = true
	winHostEdge = edge
	winHostCallbacks = cb
	winHostMu.Unlock()

	go func() {
		runtime.LockOSThread()
		defer runtime.UnlockOSThread()
		tid, _, _ := procGetCurrentThreadId.Call()
		winHostMu.Lock()
		winHostThreadID = uint32(tid)
		winHostMu.Unlock()

		mouseCB := syscall.NewCallback(func(nCode int32, wParam uintptr, lParam uintptr) uintptr {
			if nCode >= 0 {
				info := (*msllHookStruct)(unsafe.Pointer(lParam))
				if info.Flags&LLMHF_INJECTED == 0 {
					winHostMu.Lock()
					capturing := winHostCapturing
					hEdge := winHostEdge
					ax, ay := winHostAnchorX, winHostAnchorY
					hcb := winHostCallbacks
					winHostMu.Unlock()

					if !capturing && wParam == WM_MOUSEMOVE {
						b := getScreenBounds()
						hit := false
						var norm uint16
						switch hEdge {
						case EdgeRight:
							if info.Pt.X >= b.X+b.W-1 {
								hit = true
								norm = clampNorm(info.Pt.Y-b.Y, b.H)
							}
						case EdgeLeft:
							if info.Pt.X <= b.X {
								hit = true
								norm = clampNorm(info.Pt.Y-b.Y, b.H)
							}
						case EdgeTop:
							if info.Pt.Y <= b.Y {
								hit = true
								norm = clampNorm(info.Pt.X-b.X, b.W)
							}
						case EdgeBottom:
							if info.Pt.Y >= b.Y+b.H-1 {
								hit = true
								norm = clampNorm(info.Pt.X-b.X, b.W)
							}
						}
						// Start capturing only toward a peer that answered recently and accepts
						// control; otherwise the edge stays an edge (COR-2).
						if hit && (hcb.canEnter == nil || hcb.canEnter()) {
							cx, cy := b.X+b.W/2, b.Y+b.H/2
							winHostMu.Lock()
							winHostCapturing = true
							winHostAnchorX = cx
							winHostAnchorY = cy
							winHostMu.Unlock()
							setCursorPos(cx, cy)
							if hcb.onEnter != nil {
								hcb.onEnter(hEdge, norm)
							}
							return 1
						}
					} else if capturing {
						switch wParam {
						case WM_MOUSEMOVE:
							dx := int16(info.Pt.X - ax)
							dy := int16(info.Pt.Y - ay)
							if dx != 0 || dy != 0 {
								if hcb.onRel != nil {
									hcb.onRel(dx, dy)
								}
							}
							return 1
						case WM_LBUTTONDOWN:
							if hcb.onBtn != nil { hcb.onBtn(BtnLeft, true) }
							return 1
						case WM_LBUTTONUP:
							if hcb.onBtn != nil { hcb.onBtn(BtnLeft, false) }
							return 1
						case WM_RBUTTONDOWN:
							if hcb.onBtn != nil { hcb.onBtn(BtnRight, true) }
							return 1
						case WM_RBUTTONUP:
							if hcb.onBtn != nil { hcb.onBtn(BtnRight, false) }
							return 1
						case WM_MBUTTONDOWN:
							if hcb.onBtn != nil { hcb.onBtn(BtnMiddle, true) }
							return 1
						case WM_MBUTTONUP:
							if hcb.onBtn != nil { hcb.onBtn(BtnMiddle, false) }
							return 1
						case WM_MOUSEWHEEL:
							// Sub-notch touchpad deltas go out as hi-res pixel deltas (COR-24).
							if d, fl := wheelToWire(int16(info.MouseData>>16), false); d != 0 && hcb.onWheel != nil {
								hcb.onWheel(0, d, fl)
							}
							return 1
						case WM_MOUSEHWHEEL:
							if d, fl := wheelToWire(int16(info.MouseData>>16), true); d != 0 && hcb.onWheel != nil {
								hcb.onWheel(d, 0, fl)
							}
							return 1
						}
					}
				}
			}
			r, _, _ := procCallNextHookEx.Call(0, uintptr(nCode), wParam, lParam)
			return r
		})

		// Physical modifier state for the panic chord. Keys swallowed while capturing never
		// reach GetAsyncKeyState, so the hook tracks them itself (this thread only).
		heldMods := map[uint32]bool{}
		kbdCB := syscall.NewCallback(func(nCode int32, wParam uintptr, lParam uintptr) uintptr {
			if nCode >= 0 {
				info := (*kbdllHookStruct)(unsafe.Pointer(lParam))
				if info.Flags&LLKHF_INJECTED == 0 {
					winHostMu.Lock()
					capturing := winHostCapturing
					hcb := winHostCallbacks
					winHostMu.Unlock()
					down := (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN)
					switch info.VkCode {
					case 0x11, 0xA2, 0xA3, 0x12, 0xA4, 0xA5, 0x5B, 0x5C: // Ctrl, Alt, Win (generic, left, right)
						heldMods[info.VkCode] = down
					}
					// Panic chord Ctrl+Alt+Win+Esc always hands input back to this machine, even
					// when the peer has gone away (SEC-7).
					if capturing && down && info.VkCode == 0x1B &&
						(heldMods[0x11] || heldMods[0xA2] || heldMods[0xA3]) &&
						(heldMods[0x12] || heldMods[0xA4] || heldMods[0xA5]) &&
						(heldMods[0x5B] || heldMods[0x5C]) {
						winHostMu.Lock()
						winHostCapturing = false
						winHostMu.Unlock()
						log.Printf("[host] Panic unlock (Ctrl+Alt+Win+Esc): capture released")
						if hcb.onRelease != nil {
							hcb.onRelease()
						}
						return 1
					}
					if capturing {
						if hid, ok := hookKeyToHID(info.VkCode, info.ScanCode, info.Flags); ok && hcb.onKey != nil {
							hcb.onKey(hid, down)
						}
						return 1
					}
				}
			}
			r, _, _ := procCallNextHookEx.Call(0, uintptr(nCode), wParam, lParam)
			return r
		})

		hMouse, _, _ := procSetWindowsHookExW.Call(WH_MOUSE_LL, mouseCB, 0, 0)
		hKbd, _, _ := procSetWindowsHookExW.Call(WH_KEYBOARD_LL, kbdCB, 0, 0)
		log.Printf("[host] Win32 LL hooks installed (mouse=%v kbd=%v)", hMouse != 0, hKbd != 0)

		var msg msgWin
		for {
			ret, _, _ := procGetMessageW.Call(uintptr(unsafe.Pointer(&msg)), 0, 0, 0)
			if int32(ret) <= 0 {
				break
			}
		}
		if hMouse != 0 {
			procUnhookWindowsHookEx.Call(hMouse)
		}
		if hKbd != 0 {
			procUnhookWindowsHookEx.Call(hKbd)
		}
		winHostMu.Lock()
		winHostActive = false
		winHostCapturing = false
		winHostThreadID = 0
		winHostMu.Unlock()
	}()
}

func stopHostCapture() {
	winHostMu.Lock()
	tid := winHostThreadID
	winHostCapturing = false
	winHostMu.Unlock()
	if tid != 0 {
		procPostThreadMessageW.Call(uintptr(tid), WM_QUIT, 0, 0)
	}
}

func hostReleaseToLocal(edge uint8, normPos uint16) {
	winHostMu.Lock()
	winHostCapturing = false
	winHostMu.Unlock()
	b := getScreenBounds()
	x, y := edgeEntryPoint(b, edge, normPos, 6)
	setCursorPos(x, y)
}

func platformEntryInset() int32                               { return 14 }
func platformReturnPush() int32                               { return 10 }
func platformVirtualGain(dx, dy int16, dtSec float64) float64 { return 1.0 }
func onClientLeaveHook()                                      {}
