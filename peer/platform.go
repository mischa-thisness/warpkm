package main

// ScreenBounds is the local virtual screen in platform pixels.
type ScreenBounds struct {
	X, Y, W, H int32
}

// hostEventHandler receives the input that host mode captures on this machine.
type hostEventHandler struct {
	onEnter func(edge uint8, normY uint16)
	onRel   func(dx, dy int16)
	onBtn   func(btn uint8, down bool)
	onWheel func(dx, dy int16, flags uint8)
	onKey   func(hid uint16, down bool)

	// onRelease runs when the local panic chord ends capture (Windows host mode only).
	onRelease func()
	// canEnter reports whether a capture may start now: a configured peer answered recently and
	// accepts control (COR-2). nil means always (Windows host mode only).
	canEnter func() bool
}

// Platform is everything the agent needs from the machine it runs on: screen geometry, cursor
// and input injection, the clipboard and host-mode capture. Agent calls it instead of the
// build-tagged functions directly, so tests can substitute a recorder (see fakePlatform in
// platform_test.go) and observe what handlePacket injects.
type Platform interface {
	OSCode() uint8
	ScreenBounds() ScreenBounds
	// EdgeDisplaySize is the size of the local display adjoining edge (the outermost one on that
	// side), or of the primary display for EdgeUnknown. HELLO advertises it (COR-32).
	EdgeDisplaySize(edge uint8) (w, h int32)
	CursorPos() (x, y int32, ok bool)
	SetCursorPos(x, y int32)
	InjectMouseRel(dx, dy int16) bool
	TrackMouseBtn(btn uint8, down bool)
	InjectMouseWheel(dx, dy int16, flags uint8)
	InjectKey(hid uint16, down bool)
	ReleaseAllInjected()
	SetClipboardText(text string)
	ClipboardText() string
	StartHostCapture(edge uint8, cb hostEventHandler)
	StopHostCapture()
	HostReleaseToLocal(edge uint8, normPos uint16)
	// EntryInset is how far inside the entry edge an ENTER places the cursor.
	EntryInset() int32
	// ReturnPush is how many pixels the cursor must push past the return edge to hand back.
	ReturnPush() int32
	// VirtualGain scales relative motion for the virtual cursor estimate.
	VirtualGain(dx, dy int16, dtSec float64) float64
	// OnClientLeave runs after control returns to the host.
	OnClientLeave()
}

// nativePlatform is the implementation for this build. Exactly one of win32_windows.go,
// android_uhid.go and stub_other.go is compiled in, selected by build tags; each defines the
// functions it forwards to.
type nativePlatform struct{}

// newPlatform returns the Platform of the machine this binary was built for.
func newPlatform() Platform { return nativePlatform{} }

func (nativePlatform) OSCode() uint8 {
	return platformOSCode()
}

func (nativePlatform) ScreenBounds() ScreenBounds {
	return getScreenBounds()
}

func (nativePlatform) EdgeDisplaySize(edge uint8) (int32, int32) {
	return edgeDisplaySize(edge)
}

func (nativePlatform) CursorPos() (int32, int32, bool) {
	return getCursorPos()
}

func (nativePlatform) SetCursorPos(x, y int32) {
	setCursorPos(x, y)
}

func (nativePlatform) InjectMouseRel(dx, dy int16) bool {
	return injectMouseRel(dx, dy)
}

func (nativePlatform) TrackMouseBtn(btn uint8, down bool) {
	trackMouseBtn(btn, down)
}

func (nativePlatform) InjectKey(hid uint16, down bool) {
	injectKey(hid, down)
}

func (nativePlatform) ReleaseAllInjected() {
	releaseAllInjected()
}

func (nativePlatform) SetClipboardText(text string) {
	setClipboardText(text)
}

func (nativePlatform) ClipboardText() string {
	return getClipboardText()
}

func (nativePlatform) StopHostCapture() {
	stopHostCapture()
}

func (nativePlatform) EntryInset() int32 {
	return platformEntryInset()
}

func (nativePlatform) ReturnPush() int32 {
	return platformReturnPush()
}

func (nativePlatform) OnClientLeave() {
	onClientLeaveHook()
}

func (nativePlatform) HostReleaseToLocal(e uint8, n uint16) {
	hostReleaseToLocal(e, n)
}

func (nativePlatform) InjectMouseWheel(dx, dy int16, flags uint8) {
	injectMouseWheel(dx, dy, flags)
}

func (nativePlatform) StartHostCapture(edge uint8, cb hostEventHandler) {
	startHostCapture(edge, cb)
}

func (nativePlatform) VirtualGain(dx, dy int16, dtSec float64) float64 {
	return platformVirtualGain(dx, dy, dtSec)
}

// platform returns the agent's Platform; an Agent built without one uses this build's.
func (a *Agent) platform() Platform {
	if a.plat != nil {
		return a.plat
	}
	return nativePlatform{}
}

// outermostOnEdge picks, from the displays in rects, the one adjoining edge: the leftmost for
// EdgeLeft, the rightmost for EdgeRight and so on, the first one on a tie. This is the display the
// macOS and Windows apps advertise in HELLO and enter on for that edge.
func outermostOnEdge(rects []ScreenBounds, edge uint8) (ScreenBounds, bool) {
	if len(rects) == 0 || edge > EdgeBottom {
		return ScreenBounds{}, false
	}
	best := rects[0]
	for _, r := range rects[1:] {
		var better bool
		switch edge {
		case EdgeLeft:
			better = r.X < best.X
		case EdgeRight:
			better = r.X+r.W > best.X+best.W
		case EdgeTop:
			better = r.Y < best.Y
		case EdgeBottom:
			better = r.Y+r.H > best.Y+best.H
		}
		if better {
			best = r
		}
	}
	return best, true
}
