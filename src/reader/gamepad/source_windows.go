package gamepad

import (
	"math"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	xinputGetState      = windows.NewLazySystemDLL("xinput1_4.dll").NewProc("XInputGetState")
	winmm               = windows.NewLazySystemDLL("winmm.dll")
	joyGetPosEx         = winmm.NewProc("joyGetPosEx")
	joyGetDevCaps       = winmm.NewProc("joyGetDevCapsW")
	getForegroundWindow = windows.NewLazySystemDLL("user32.dll").NewProc("GetForegroundWindow")
)

// Foreground can be polled off the UI thread using a saved window handle.
func Foreground(hwnd uintptr) bool {
	active, _, _ := getForegroundWindow.Call()
	return hwnd != 0 && active == hwnd
}

type source struct {
	xid, hid       int
	nextX, nextHID time.Time
	caps           joyCaps
}

// Use distinct positive identities across the two drivers. Only scan for
// missing devices once a second. XInput always has priority.
func (s *source) read(now time.Time) (int, state) {
	if s.xid != 0 {
		if sample, ok := readXInput(s.xid - 1); ok {
			return s.xid, sample
		}
		s.xid = 0
	}
	if !now.Before(s.nextX) {
		s.nextX = now.Add(time.Second)
		for i := 0; i < 4; i++ {
			if sample, ok := readXInput(i); ok {
				s.xid = i + 1
				return s.xid, sample
			}
		}
	}
	if s.hid != 0 {
		if sample, ok := readJoystick(s.hid - 100); ok {
			return s.hid, translate(sample, s.caps)
		}
		s.hid = 0
	}
	if !now.Before(s.nextHID) {
		s.nextHID = now.Add(time.Second)
		for i := 0; i < 16; i++ {
			if sample, ok := readJoystick(i); ok {
				if caps, ok := capabilities(i); ok {
					s.hid, s.caps = i+100, caps
					return s.hid, translate(sample, caps)
				}
			}
		}
	}
	return 0, state{}
}

type xinputState struct {
	packet  uint32
	gamepad state
}

func readXInput(id int) (state, bool) {
	if xinputGetState.Find() != nil {
		return state{}, false
	}
	var s xinputState
	code, _, _ := xinputGetState.Call(uintptr(id), uintptr(unsafe.Pointer(&s)))
	s.gamepad.buttons &= 0xf33f
	return s.gamepad, code == 0
}

// JOYINFOEX and JOYCAPSW have fixed Win32 layouts on Windows x64.
type joyInfo struct {
	size, flags                uint32
	x, y, z, r, u, v           uint32
	buttons, buttonNumber, pov uint32
	reserved                   [2]uint32
}

type joyCaps struct {
	vendor, product                    uint16
	name                               [32]uint16
	xMin, xMax, yMin, yMax, zMin, zMax uint32
	buttons, periodMin, periodMax      uint32
	rMin, rMax, uMin, uMax, vMin, vMax uint32
	flags, maxAxes, axes, maxButtons   uint32
	key                                [32]uint16
	oem                                [260]uint16
}

func readJoystick(id int) (joyInfo, bool) {
	if joyGetPosEx.Find() != nil {
		return joyInfo{}, false
	}
	s := joyInfo{size: uint32(unsafe.Sizeof(joyInfo{})), flags: 0xff}
	code, _, _ := joyGetPosEx.Call(uintptr(id), uintptr(unsafe.Pointer(&s)))
	return s, code == 0
}

func capabilities(id int) (joyCaps, bool) {
	if joyGetDevCaps.Find() != nil {
		return joyCaps{}, false
	}
	var c joyCaps
	code, _, _ := joyGetDevCaps.Call(uintptr(id), uintptr(unsafe.Pointer(&c)), unsafe.Sizeof(c))
	return c, code == 0 && c.supported()
}

// Accept only known Microsoft four-axis Xbox Bluetooth layouts.
func (c joyCaps) supported() bool {
	switch c.product {
	case 0x02e0, 0x02fd, 0x0b05, 0x0b12, 0x0b13:
		return c.vendor == 0x045e && c.axes == 4 && c.buttons == 15 && c.flags&0x13 == 0x13
	}
	return false
}

func joystickAxis(v, lo, hi uint32, invert bool) int16 {
	if hi <= lo {
		return 0
	}
	fraction := float64(min(hi, max(lo, v))-lo) / float64(hi-lo)
	if invert {
		fraction = 1 - fraction
	}
	return int16(math.RoundToEven(fraction*65535 - 32768))
}

func translate(s joyInfo, c joyCaps) state {
	out := state{
		lx: joystickAxis(s.x, c.xMin, c.xMax, false),
		ly: joystickAxis(s.y, c.yMin, c.yMax, true),
		rx: joystickAxis(s.z, c.zMin, c.zMax, false),
		ry: joystickAxis(s.r, c.rMin, c.rMax, true),
	}
	// Two gaps in the button usage table, and digital triggers.
	for i, mask := range [...]uint16{aButton, bButton, 0, xButton, yButton, 0, lb, rb, 0, 0, view, menu} {
		if s.buttons&(1<<i) != 0 {
			out.buttons |= mask
		}
	}
	if s.buttons&(1<<8) != 0 {
		out.lt = 255
	}
	if s.buttons&(1<<9) != 0 {
		out.rt = 255
	}
	if s.pov < 36000 {
		// POV is measured clockwise from north in hundredths of a degree.
		directions := [...]uint16{up, up | right, right, right | down, down, down | left, left, left | up}
		out.buttons |= directions[(s.pov+2250)/4500%8]
	}
	return out
}
