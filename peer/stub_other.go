//go:build !windows && !android_uhid

package main

import "log"

type ScreenBounds struct {
	X, Y, W, H int32
}

type hostEventHandler struct {
	onEnter func(edge uint8, normY uint16)
	onRel   func(dx, dy int16)
	onBtn   func(btn uint8, down bool)
	onWheel func(dx, dy int16)
	onKey   func(hid uint16, down bool)

	// onRelease runs when the local panic chord ends capture (Windows host mode only).
	onRelease func()
	// canEnter reports whether a capture may start now: a configured peer answered recently and
	// accepts control (COR-2). nil means always (Windows host mode only).
	canEnter func() bool
}

func platformOSCode() uint8                      { return 3 } // Linux
func platformInit() func()                       { return func() {} }
func getScreenBounds() ScreenBounds              { return ScreenBounds{0, 0, 2560, 1600} }
func getCursorPos() (int32, int32, bool)         { return 1280, 800, true }
func setCursorPos(x, y int32)                    {}
func injectMouseRel(dx, dy int16) bool           { return true }
func trackMouseBtn(btn uint8, down bool)         {}
func injectMouseWheel(dx, dy int16, flags uint8) {}
func injectKey(hidUsage uint16, down bool)       {}
func releaseAllInjected()                        {}
func setClipboardText(text string)               {}
func getClipboardText() string                   { return "" }
func startHostCapture(edge uint8, cb hostEventHandler) {
	log.Println("[linux] evdev/uinput host capture ready for Phase 2 build")
}
func stopHostCapture()                              {}
func hostReleaseToLocal(edge uint8, normPos uint16) {}

func platformEntryInset() int32                               { return 14 }
func platformReturnPush() int32                               { return 10 }
func platformVirtualGain(dx, dy int16, dtSec float64) float64 { return 1.0 }
func onClientLeaveHook()                                      {}
