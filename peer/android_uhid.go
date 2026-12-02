//go:build android_uhid

package main

import (
	"bufio"
	_ "embed"
	"encoding/base64"
	"encoding/binary"
	"io"
	"log"
	"math"
	"os"
	"os/exec"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

//go:embed warpkm_clip.dex
var embeddedClipDex []byte

type ScreenBounds struct {
	X, Y, W, H int32
}

type hostEventHandler struct {
	onEnter func(edge uint8, normY uint16)
	onRel   func(dx, dy int16)
	onBtn   func(btn uint8, down bool)
	onWheel func(dx, dy int16)
	onKey   func(hid uint16, down bool)
}

// Linux UHID UAPI constants (include/uapi/linux/uhid.h)
const (
	uhidDestroy = 1
	uhidCreate2 = 11
	uhidInput2  = 12

	uhidEventSize = 4376 // 4 (type) + 4372 (uhid_create2_req)
	busUSB        = 0x03 // BUS_USB -> Android marks IsExternal=true (native cursor + external kbd)
)

// 5-button mouse + 16-bit signed relative X/Y + 8-bit vertical wheel + 8-bit horizontal AC Pan wheel (7-byte report)
var mouseReportDescriptor = []byte{
	0x05, 0x01, // Usage Page (Generic Desktop)
	0x09, 0x02, // Usage (Mouse)
	0xA1, 0x01, // Collection (Application)
	0x09, 0x01, //   Usage (Pointer)
	0xA1, 0x00, //   Collection (Physical)
	// 5 buttons
	0x05, 0x09, //     Usage Page (Button)
	0x19, 0x01, //     Usage Minimum (1)
	0x29, 0x05, //     Usage Maximum (5)
	0x15, 0x00, //     Logical Minimum (0)
	0x25, 0x01, //     Logical Maximum (1)
	0x95, 0x05, //     Report Count (5)
	0x75, 0x01, //     Report Size (1)
	0x81, 0x02, //     Input (Data,Var,Abs)
	// 3 padding bits
	0x95, 0x01, //     Report Count (1)
	0x75, 0x03, //     Report Size (3)
	0x81, 0x03, //     Input (Const,Var,Abs)
	// Relative X, Y (16-bit signed)
	0x05, 0x01, //     Usage Page (Generic Desktop)
	0x09, 0x30, //     Usage (X)
	0x09, 0x31, //     Usage (Y)
	0x16, 0x01, 0x80, // Logical Minimum (-32767)
	0x26, 0xFF, 0x7F, // Logical Maximum (32767)
	0x75, 0x10, //     Report Size (16)
	0x95, 0x02, //     Report Count (2)
	0x81, 0x06, //     Input (Data,Var,Rel)
	// Vertical Wheel (8-bit signed)
	0x09, 0x38, //     Usage (Wheel)
	0x15, 0x81, //     Logical Minimum (-127)
	0x25, 0x7F, //     Logical Maximum (127)
	0x75, 0x08, //     Report Size (8)
	0x95, 0x01, //     Report Count (1)
	0x81, 0x06, //     Input (Data,Var,Rel)
	// Horizontal AC Pan Wheel (8-bit signed)
	0x05, 0x0C, //     Usage Page (Consumer)
	0x0A, 0x38, 0x02, // Usage (AC Pan)
	0x15, 0x81, //     Logical Minimum (-127)
	0x25, 0x7F, //     Logical Maximum (127)
	0x75, 0x08, //     Report Size (8)
	0x95, 0x01, //     Report Count (1)
	0x81, 0x06, //     Input (Data,Var,Rel)
	0xC0, //   End Collection
	0xC0, // End Collection
}

// Standard USB Boot Keyboard (8-byte report: [mods, 0, k0..k5])
var keyboardReportDescriptor = []byte{
	0x05, 0x01, // Usage Page (Generic Desktop)
	0x09, 0x06, // Usage (Keyboard)
	0xA1, 0x01, // Collection (Application)
	// Modifier keys (0xE0..0xE7)
	0x05, 0x07, //   Usage Page (Keyboard/Keypad)
	0x19, 0xE0, //   Usage Minimum (Left Control)
	0x29, 0xE7, //   Usage Maximum (Right GUI)
	0x15, 0x00, //   Logical Minimum (0)
	0x25, 0x01, //   Logical Maximum (1)
	0x75, 0x01, //   Report Size (1)
	0x95, 0x08, //   Report Count (8)
	0x81, 0x02, //   Input (Data,Var,Abs)
	// Reserved byte
	0x95, 0x01, //   Report Count (1)
	0x75, 0x08, //   Report Size (8)
	0x81, 0x01, //   Input (Const)
	// 6-key rollover array
	0x95, 0x06, //   Report Count (6)
	0x75, 0x08, //   Report Size (8)
	0x15, 0x00, //   Logical Minimum (0)
	0x25, 0x73, //   Logical Maximum (0x73)
	0x05, 0x07, //   Usage Page (Keyboard/Keypad)
	0x19, 0x00, //   Usage Minimum (0)
	0x29, 0x73, //   Usage Maximum (0x73)
	0x81, 0x00, //   Input (Data,Array)
	0xC0, // End Collection
}

type uhidDev struct {
	fd   int
	name string
	done chan struct{}
}

func openUHID(name, uniq string, product uint32, rdesc []byte) (*uhidDev, error) {
	fd, err := syscall.Open("/dev/uhid", syscall.O_RDWR|syscall.O_CLOEXEC, 0)
	if err != nil {
		return nil, err
	}

	var ev [uhidEventSize]byte
	binary.LittleEndian.PutUint32(ev[0:4], uhidCreate2)
	copy(ev[4:132], name)
	copy(ev[132:196], "warpkm/uhid")
	copy(ev[196:260], uniq)
	binary.LittleEndian.PutUint16(ev[260:262], uint16(len(rdesc)))
	binary.LittleEndian.PutUint16(ev[262:264], busUSB)
	binary.LittleEndian.PutUint32(ev[264:268], 0x18D1) // Google vendor ID
	binary.LittleEndian.PutUint32(ev[268:272], product)
	binary.LittleEndian.PutUint32(ev[272:276], 1)
	binary.LittleEndian.PutUint32(ev[276:280], 0)
	copy(ev[280:], rdesc)

	if _, err := syscall.Write(fd, ev[:]); err != nil {
		_ = syscall.Close(fd)
		return nil, err
	}

	dev := &uhidDev{fd: fd, name: name, done: make(chan struct{})}
	// Drain kernel UHID events (START/OPEN/OUTPUT/STOP) so ring never stalls
	go func() {
		buf := make([]byte, uhidEventSize)
		for {
			select {
			case <-dev.done:
				return
			default:
			}
			_, err := syscall.Read(fd, buf)
			if err != nil {
				return
			}
		}
	}()
	return dev, nil
}

func (d *uhidDev) sendReport(report []byte) bool {
	if d == nil || d.fd < 0 {
		return false
	}
	var ev [32]byte
	binary.LittleEndian.PutUint32(ev[0:4], uhidInput2)
	binary.LittleEndian.PutUint16(ev[4:6], uint16(len(report)))
	copy(ev[6:], report)
	_, err := syscall.Write(d.fd, ev[:6+len(report)])
	return err == nil
}

func (d *uhidDev) close() {
	if d == nil || d.fd < 0 {
		return
	}
	close(d.done)
	var ev [4]byte
	binary.LittleEndian.PutUint32(ev[0:4], uhidDestroy)
	_, _ = syscall.Write(d.fd, ev[:])
	_ = syscall.Close(d.fd)
	d.fd = -1
}

var (
	hidMu        sync.Mutex
	mouseDev     *uhidDev
	kbdDev       *uhidDev
	mouseButtons uint8
	kbdMods      uint8
	kbdKeys      = make([]uint8, 0, 6)

	boundsMu          sync.Mutex
	cachedBounds      = ScreenBounds{0, 0, 1080, 2404}
	cachedCursorScale = 1.219 // Pixel 10 Pro XL default: 390 dpi / 320.0 (auto-parsed from dumpsys input)
	lastBoundsAt      time.Time
	lastParkedAt      time.Time

	wheelAccumV float64
	wheelAccumH float64
)

func platformOSCode() uint8    { return 4 } // Android (Pixel)
func platformEntryInset() int32 { return 24 }
func platformReturnPush() int32 { return 16 }

func getCursorScale() float64 {
	boundsMu.Lock()
	s := cachedCursorScale
	boundsMu.Unlock()
	if s < 0.5 || s > 4.0 {
		return 1.219
	}
	return s
}

// Calibrated virtual cursor gain matching Android CursorInputMapper (XScale = densityDpi/320)
// plus mild velocity-control boost so virtX/virtY stays locked to the visible Android pointer.
func platformVirtualGain(dx, dy int16, dtSec float64) float64 {
	scale := getCursorScale()
	if dtSec > 0.0005 && dtSec < 0.15 {
		dist := math.Hypot(float64(dx), float64(dy))
		speed := dist / dtSec
		if speed > 300.0 {
			extra := (speed - 300.0) / 2600.0
			if extra > 0.65 {
				extra = 0.65
			}
			scale *= (1.0 + extra)
		}
	}
	return scale
}

func parkCursorAtOrigin() {
	b := getScreenBounds()
	hidMu.Lock()
	sendMouseReportLocked(int16(-b.W-600), int16(-b.H-600), 0, 0)
	lastParkedAt = time.Now()
	hidMu.Unlock()
}

func onClientLeaveHook() {
	// Park Android's real cursor at (0,0) when leaving Pixel so Android's 200ms VelocityControl
	// timer resets cleanly before the next ENTER (eliminating single-packet entry overshoot!).
	parkCursorAtOrigin()
}

func platformInit() func() {
	refreshAndroidBounds()

	var err error
	mouseDev, err = openUHID("WarpKM Mouse", "warpkm-mouse-01", 0x4F01, mouseReportDescriptor)
	if err != nil {
		log.Fatalf("[uhid] failed to create virtual mouse: %v", err)
	}
	kbdDev, err = openUHID("WarpKM Keyboard", "warpkm-kbd-01", 0x4F02, keyboardReportDescriptor)
	if err != nil {
		mouseDev.close()
		log.Fatalf("[uhid] failed to create virtual keyboard: %v", err)
	}
	// Give Android InputReader ~200ms to register both virtual HID devices, then park at (0,0)
	time.Sleep(200 * time.Millisecond)
	parkCursorAtOrigin()
	log.Printf("[uhid] Registered WarpKM Mouse & WarpKM Keyboard on /dev/uhid (screen=%dx%d scale=%.3f)", cachedBounds.W, cachedBounds.H, getCursorScale())

	startAndroidClipBridge()

	return func() {
		stopAndroidClipBridge()
		releaseAllInjected()
		mouseDev.close()
		kbdDev.close()
	}
}

var (
	wmSizeRe   = regexp.MustCompile(`(\d+)x(\d+)`)
	xScaleRe   = regexp.MustCompile(`XScale:\s*([0-9]+\.[0-9]+)`)
	vpDpiRe    = regexp.MustCompile(`ViewportDensityDpi:\s*(\d+)`)
)

func refreshAndroidBounds() {
	out, err := exec.Command("/system/bin/wm", "size").Output()
	if err != nil {
		return
	}
	// Prefer Override size if present, else Physical size
	lines := strings.Split(strings.TrimSpace(string(out)), "\n")
	var w, h int32
	for _, ln := range lines {
		m := wmSizeRe.FindStringSubmatch(ln)
		if len(m) == 3 {
			wi, _ := strconv.Atoi(m[1])
			hi, _ := strconv.Atoi(m[2])
			if wi > 0 && hi > 0 {
				w, h = int32(wi), int32(hi)
			}
		}
	}
	if w > 0 && h > 0 {
		scale := 0.0
		// Check orientation (rotation 1 or 3 swaps W/H) & exact WarpKM Mouse XScale
		if rotOut, err := exec.Command("/system/bin/dumpsys", "input").Output(); err == nil {
			txt := string(rotOut)
			if strings.Contains(txt, "orientation=1") || strings.Contains(txt, "orientation=3") {
				w, h = h, w
			}
			if idx := strings.Index(txt, "WarpKM Mouse"); idx >= 0 {
				sub := txt[idx:]
				if len(sub) > 2500 {
					sub = sub[:2500]
				}
				if sm := xScaleRe.FindStringSubmatch(sub); len(sm) == 2 {
					if v, perr := strconv.ParseFloat(sm[1], 64); perr == nil && v >= 0.5 && v <= 4.0 {
						scale = v
					}
				} else if dm := vpDpiRe.FindStringSubmatch(sub); len(dm) == 2 {
					if dpi, perr := strconv.Atoi(dm[1]); perr == nil && dpi >= 120 && dpi <= 800 {
						scale = float64(dpi) / 320.0
					}
				}
			}
		}
		boundsMu.Lock()
		cachedBounds = ScreenBounds{0, 0, w, h}
		if scale > 0 {
			cachedCursorScale = scale
		}
		lastBoundsAt = time.Now()
		boundsMu.Unlock()
	}
}

func getScreenBounds() ScreenBounds {
	boundsMu.Lock()
	b := cachedBounds
	stale := time.Since(lastBoundsAt) > 15*time.Second
	boundsMu.Unlock()
	if stale {
		go refreshAndroidBounds()
	}
	return b
}

// Android shell cannot directly query cursor coordinates; returning posOK=false lets
// Agent's virtual cursor tracker accurately track screen position & edge return!
func getCursorPos() (int32, int32, bool) {
	return 0, 0, false
}

func sendMouseReportLocked(dx, dy int16, wheelV, wheelH int8) bool {
	var rep [7]byte
	rep[0] = mouseButtons
	binary.LittleEndian.PutUint16(rep[1:3], uint16(dx))
	binary.LittleEndian.PutUint16(rep[3:5], uint16(dy))
	rep[5] = byte(wheelV)
	rep[6] = byte(wheelH)
	return mouseDev.sendReport(rep[:])
}

func setCursorPos(x, y int32) {
	b := getScreenBounds()
	scale := getCursorScale()
	cx := int16(math.Round(float64(x) / scale))
	cy := int16(math.Round(float64(y) / scale))

	hidMu.Lock()
	// If cursor was parked at (0,0) >= 220ms ago (the normal case after LEAVE),
	// Android's VelocityControl has already reset to 0 velocity, so a single scaled
	// report lands accurately at (x,y) without any velocity-curve overshoot!
	if lastParkedAt.IsZero() || time.Since(lastParkedAt) < 220*time.Millisecond {
		sendMouseReportLocked(int16(-b.W-600), int16(-b.H-600), 0, 0)
		// Dampen immediate re-entry step slightly when VelocityControl is still warm
		cx = int16(math.Round(float64(cx) / 1.4))
		cy = int16(math.Round(float64(cy) / 1.4))
	}
	sendMouseReportLocked(cx, cy, 0, 0)
	lastParkedAt = time.Time{}
	hidMu.Unlock()
}

func injectMouseRel(dx, dy int16) bool {
	hidMu.Lock()
	ok := sendMouseReportLocked(dx, dy, 0, 0)
	hidMu.Unlock()
	return ok
}

func trackMouseBtn(btn uint8, down bool) {
	if btn > 4 {
		return
	}
	mask := uint8(1 << btn)
	hidMu.Lock()
	if down {
		mouseButtons |= mask
	} else {
		mouseButtons &^= mask
	}
	sendMouseReportLocked(0, 0, 0, 0)
	hidMu.Unlock()
}

func injectMouseWheel(dx, dy int16, flags uint8) {
	hidMu.Lock()
	var wv, wh int8
	if (flags & 1) != 0 {
		// Continuous trackpad pixel deltas: smooth down into discrete HID wheel ticks
		wheelAccumV += float64(dy) / 18.0
		wheelAccumH += float64(dx) / 18.0
		if wheelAccumV >= 1.0 || wheelAccumV <= -1.0 {
			step := int(wheelAccumV)
			wheelAccumV -= float64(step)
			if step > 127 {
				step = 127
			} else if step < -127 {
				step = -127
			}
			wv = int8(step)
		}
		if wheelAccumH >= 1.0 || wheelAccumH <= -1.0 {
			step := int(wheelAccumH)
			wheelAccumH -= float64(step)
			if step > 127 {
				step = 127
			} else if step < -127 {
				step = -127
			}
			wh = int8(step)
		}
	} else {
		// Discrete mouse wheel notches
		if dy > 127 {
			wv = 127
		} else if dy < -127 {
			wv = -127
		} else {
			wv = int8(dy)
		}
		if dx > 127 {
			wh = 127
		} else if dx < -127 {
			wh = -127
		} else {
			wh = int8(dx)
		}
	}
	if wv != 0 || wh != 0 {
		sendMouseReportLocked(0, 0, wv, wh)
	}
	hidMu.Unlock()
}

func sendKeyboardReportLocked() {
	var rep [8]byte
	rep[0] = kbdMods
	rep[1] = 0
	for i := 0; i < len(kbdKeys) && i < 6; i++ {
		rep[2+i] = kbdKeys[i]
	}
	kbdDev.sendReport(rep[:])
}

func injectKey(hidUsage uint16, down bool) {
	// Media & volume shortcuts synthesized via Android input keyevent
	switch hidUsage {
	case 0x7F, 0x80, 0x81, 0xE8, 0xE9, 0xEA:
		if down {
			var kc string
			switch hidUsage {
			case 0x7F:
				kc = "164" // KEYCODE_VOLUME_MUTE
			case 0x80:
				kc = "24" // KEYCODE_VOLUME_UP
			case 0x81:
				kc = "25" // KEYCODE_VOLUME_DOWN
			case 0xE8:
				kc = "85" // KEYCODE_MEDIA_PLAY_PAUSE
			case 0xE9:
				kc = "87" // KEYCODE_MEDIA_NEXT
			case 0xEA:
				kc = "88" // KEYCODE_MEDIA_PREVIOUS
			}
			go func(code string) {
				_ = exec.Command("/system/bin/input", "keyevent", code).Run()
			}(kc)
		}
		return
	}

	hidMu.Lock()
	defer hidMu.Unlock()

	if hidUsage >= 0xE0 && hidUsage <= 0xE7 {
		bit := uint8(1 << (hidUsage - 0xE0))
		if down {
			kbdMods |= bit
		} else {
			kbdMods &^= bit
		}
		sendKeyboardReportLocked()
		return
	}

	if hidUsage == 0 || hidUsage > 0x73 {
		return
	}
	code := uint8(hidUsage)
	idx := -1
	for i, k := range kbdKeys {
		if k == code {
			idx = i
			break
		}
	}
	if down {
		if idx == -1 {
			if len(kbdKeys) >= 6 {
				kbdKeys = kbdKeys[1:]
			}
			kbdKeys = append(kbdKeys, code)
		}
	} else {
		if idx != -1 {
			kbdKeys = append(kbdKeys[:idx], kbdKeys[idx+1:]...)
		}
	}
	sendKeyboardReportLocked()
}

func releaseAllInjected() {
	hidMu.Lock()
	mouseButtons = 0
	kbdMods = 0
	kbdKeys = kbdKeys[:0]
	wheelAccumV = 0
	wheelAccumH = 0
	sendMouseReportLocked(0, 0, 0, 0)
	sendKeyboardReportLocked()
	hidMu.Unlock()
}

var (
	clipBridgeMu      sync.Mutex
	clipBridgeStdin   io.WriteCloser
	clipBridgeCmd     *exec.Cmd
	clipBridgeStop    chan struct{}
	clipBridgeStarted bool
	clipValCh         chan string
	localClipCb       func(string)
)

const androidClipDexPath = "/data/local/tmp/warpkm-clip.dex"

func setLocalClipboardCallback(cb func(string)) {
	clipBridgeMu.Lock()
	localClipCb = cb
	clipBridgeMu.Unlock()
}

func startAndroidClipBridge() {
	clipBridgeMu.Lock()
	if clipBridgeStarted {
		clipBridgeMu.Unlock()
		return
	}
	clipBridgeStarted = true
	clipBridgeStop = make(chan struct{})
	clipValCh = make(chan string, 1)
	stopCh := clipBridgeStop
	clipBridgeMu.Unlock()

	if len(embeddedClipDex) > 0 {
		_ = os.Remove(androidClipDexPath)
		if err := os.WriteFile(androidClipDexPath, embeddedClipDex, 0444); err != nil {
			log.Printf("[clip-android] failed to write %s: %v", androidClipDexPath, err)
			return
		}
	}

	go func() {
		for {
			select {
			case <-stopCh:
				return
			default:
			}
			runAndroidClipBridgeOnce(stopCh)
			select {
			case <-stopCh:
				return
			case <-time.After(2 * time.Second):
			}
		}
	}()
}

func runAndroidClipBridgeOnce(stopCh <-chan struct{}) {
	appProc := "/system/bin/app_process64"
	if _, err := os.Stat(appProc); err != nil {
		appProc = "/system/bin/app_process"
	}
	cmd := exec.Command(appProc, "/system/bin", "WarpKMClipBridge")
	cmd.Env = append(os.Environ(), "CLASSPATH="+androidClipDexPath)
	stdin, err := cmd.StdinPipe()
	if err != nil {
		log.Printf("[clip-android] stdin pipe error: %v", err)
		return
	}
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		_ = stdin.Close()
		log.Printf("[clip-android] stdout pipe error: %v", err)
		return
	}
	if err := cmd.Start(); err != nil {
		_ = stdin.Close()
		log.Printf("[clip-android] app_process start error: %v", err)
		return
	}

	clipBridgeMu.Lock()
	clipBridgeCmd = cmd
	clipBridgeStdin = stdin
	clipBridgeMu.Unlock()

	scanner := bufio.NewScanner(stdout)
	// Allow up to 6 MiB base64 line (~4 MiB UTF-8 clipboard text)
	scanner.Buffer(make([]byte, 64*1024), 6*1024*1024)
	for scanner.Scan() {
		line := scanner.Text()
		if line == "READY" {
			log.Printf("[clip-android] WarpKMClipBridge ready (Android IClipboard background listener active)")
		} else if strings.HasPrefix(line, "CLIP ") {
			raw, decErr := base64.StdEncoding.DecodeString(strings.TrimSpace(line[5:]))
			if decErr == nil && len(raw) > 0 {
				text := string(raw)
				clipBridgeMu.Lock()
				cb := localClipCb
				clipBridgeMu.Unlock()
				if cb != nil {
					go cb(text)
				}
			}
		} else if strings.HasPrefix(line, "VAL ") {
			raw, decErr := base64.StdEncoding.DecodeString(strings.TrimSpace(line[4:]))
			val := ""
			if decErr == nil {
				val = string(raw)
			}
			select {
			case clipValCh <- val:
			default:
			}
		} else if strings.HasPrefix(line, "ERR ") {
			log.Printf("[clip-android] bridge %s", line)
		}
	}

	_ = cmd.Wait()
	clipBridgeMu.Lock()
	if clipBridgeCmd == cmd {
		clipBridgeCmd = nil
		clipBridgeStdin = nil
	}
	clipBridgeMu.Unlock()
	select {
	case <-stopCh:
	default:
		log.Printf("[clip-android] WarpKMClipBridge exited; restarting in 2s")
	}
}

func stopAndroidClipBridge() {
	clipBridgeMu.Lock()
	if !clipBridgeStarted {
		clipBridgeMu.Unlock()
		return
	}
	clipBridgeStarted = false
	close(clipBridgeStop)
	stdin := clipBridgeStdin
	cmd := clipBridgeCmd
	clipBridgeStdin = nil
	clipBridgeCmd = nil
	clipBridgeMu.Unlock()

	if stdin != nil {
		_, _ = io.WriteString(stdin, "QUIT\n")
		_ = stdin.Close()
	}
	if cmd != nil && cmd.Process != nil {
		_ = cmd.Process.Kill()
	}
}

func setClipboardText(text string) {
	if text == "" {
		return
	}
	b64 := base64.StdEncoding.EncodeToString([]byte(text))
	clipBridgeMu.Lock()
	stdin := clipBridgeStdin
	if stdin != nil {
		_, err := io.WriteString(stdin, "SET "+b64+"\n")
		clipBridgeMu.Unlock()
		if err == nil {
			return
		}
	} else {
		clipBridgeMu.Unlock()
	}
	// Fallback if bridge is still booting
	go func(s string) {
		_ = exec.Command("/system/bin/content", "call",
			"--uri", "content://com.mobilerun.portal/",
			"--method", "set_clipboard",
			"--arg", s,
		).Run()
	}(text)
}

func getClipboardText() string {
	clipBridgeMu.Lock()
	stdin := clipBridgeStdin
	ch := clipValCh
	if stdin == nil || ch == nil {
		clipBridgeMu.Unlock()
		return ""
	}
	// Drain any stale value
	select {
	case <-ch:
	default:
	}
	_, err := io.WriteString(stdin, "GET\n")
	clipBridgeMu.Unlock()
	if err != nil {
		return ""
	}
	select {
	case val := <-ch:
		return val
	case <-time.After(1200 * time.Millisecond):
		return ""
	}
}

func startHostCapture(edge uint8, cb hostEventHandler) {
	// Android peer operates in Client mode only
}
func stopHostCapture()                              {}
func hostReleaseToLocal(edge uint8, normPos uint16) {}

func init() {
	// Keep os import cleanly used for future debug env checks
	_ = os.Getenv("WARPKM_ANDROID_DEBUG")
}
