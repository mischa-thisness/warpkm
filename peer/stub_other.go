//go:build !windows && !android_uhid

package main

import "log"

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

// platformCanInject is false: this build has no input injection yet (Linux is build-only, COR-21),
// so the agent refuses ENTER and advertises that it does not accept control.
func platformCanInject() bool { return false }

// platformClipboardCapability reports what clipboard sync can do on this build: nothing yet.
func platformClipboardCapability() (read, write bool, note string) {
	return false, false, "no clipboard access on this platform yet"
}

func platformEntryInset() int32                               { return 14 }
func platformReturnPush() int32                               { return 10 }
func platformVirtualGain(dx, dy int16, dtSec float64) float64 { return 1.0 }
func onClientLeaveHook()                                      {}

func edgeDisplaySize(edge uint8) (int32, int32) {
	b := getScreenBounds()
	return b.W, b.H
}
