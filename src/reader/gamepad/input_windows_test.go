package gamepad

import (
	"slices"
	"testing"
	"time"
	"unsafe"
)

func TestMappingsAndRepeatIntervals(t *testing.T) {
	for command, sample := range map[Command]state{
		Back: {buttons: bButton}, FullScreen: {buttons: menu}, Toolbar: {buttons: view},
		Retry: {buttons: xButton}, ReaderMode: {buttons: yButton}, Confirm: {buttons: aButton},
		Previous: {buttons: lb}, Next: {buttons: rb}, Left: {buttons: left},
		Right: {buttons: right}, Up: {buttons: up}, Down: {buttons: down},
		ZoomOut: {lt: 31}, ZoomIn: {rt: 255},
	} {
		var p Poller
		p.process(true, 1, state{}, time.UnixMilli(0))
		check := func(ms int64, want bool) {
			t.Helper()
			got := p.process(true, 1, sample, time.UnixMilli(ms))
			if !got.Connected || (want && !slices.Equal(got.Commands, []Command{command})) || (!want && len(got.Commands) != 0) {
				t.Errorf("%d at %dms: %+v", command, ms, got)
			}
		}
		check(100, true)
		check(549, false)
		check(550, command >= Previous)
		check(749, false)
		check(750, command >= Previous)
		check(10000, command >= Previous)
		check(10001, false)
		p.process(true, 1, state{}, time.UnixMilli(10100))
		check(10200, true)
	}
}

func TestInputRequiresNeutralOnConnectRefocusAndSwitch(t *testing.T) {
	var p Poller
	pressed := state{buttons: rb}
	now := time.Now()
	sample := func(active bool, id int, s state, want ...Command) {
		t.Helper()
		now = now.Add(time.Second)
		got := p.process(active, id, s, now)
		if got.Connected != (id != 0) || !slices.Equal(got.Commands, want) || got.ScrollX != 0 || got.ScrollY != 0 {
			t.Fatalf("unexpected sample: %+v", got)
		}
	}
	sample(true, 1, pressed)
	sample(true, 1, state{lx: 32767, rx: -32767})
	sample(true, 1, pressed)
	sample(true, 1, state{})
	sample(true, 1, pressed, Next)
	sample(false, 1, pressed)
	sample(true, 1, pressed)
	sample(true, 1, state{})
	sample(true, 100, pressed)
	sample(true, 100, state{})
	p.Reset()
	sample(true, 100, pressed)
	sample(true, 100, state{})
	sample(true, 100, state{buttons: lb | rb | left | right | up | down, lt: 255, rt: 255})
	sample(true, 100, state{buttons: lb}, Previous)
	sample(true, 100, state{buttons: bButton | rb | menu}, Back)
	sample(true, 100, pressed)
	sample(true, 0, state{})
}

func TestStickDeadZonesAndBoundedDisplacement(t *testing.T) {
	var p Poller
	p.process(true, 1, state{}, time.UnixMilli(0))
	drift := p.process(true, 1, state{lx: 7849, ly: -7849, rx: 8689, ry: -8689, lt: 30, rt: 30}, time.UnixMilli(33))
	if len(drift.Commands) != 0 || drift.ScrollX != 0 || drift.ScrollY != 0 {
		t.Fatal(drift)
	}
	full := p.process(true, 1, state{lx: 32767, ly: -32768, rx: 32767, ry: -32768}, time.UnixMilli(133))
	if full.ScrollX != 90 || full.ScrollY != 90 {
		t.Fatal(full)
	}
	late := p.process(true, 1, state{lx: -32768, ly: 32767}, time.UnixMilli(10000))
	if late.ScrollX != -90 || late.ScrollY != -90 {
		t.Fatal(late)
	}
}

func TestBluetoothXboxLayoutAndNativeSizes(t *testing.T) {
	if unsafe.Sizeof(xinputState{}) != 16 || unsafe.Sizeof(joyInfo{}) != 52 || unsafe.Sizeof(joyCaps{}) != 728 {
		t.Fatal("native layout changed")
	}
	c := joyCaps{vendor: 0x045e, product: 0x0b13, axes: 4, buttons: 15, flags: 0x13, xMax: 65535, yMax: 65535, zMax: 65535, rMax: 65535}
	if !c.supported() {
		t.Fatal("Xbox controller not recognized")
	}
	s := translate(joyInfo{x: 65535, r: 65535, pov: 31500, buttons: (1 << 12) - 1}, c)
	if s.buttons != (left|up|aButton|bButton|xButton|yButton|lb|rb|view|menu) || s.lt != 255 || s.rt != 255 ||
		s.lx != 32767 || s.ly != 32767 || s.rx != -32768 || s.ry != -32768 {
		t.Fatal(s)
	}
	if s := translate(joyInfo{pov: 0xffff}, c); s.buttons != 0 {
		t.Fatal("neutral POV must be ignored")
	}
	c.vendor = 0x01
	if c.supported() {
		t.Fatal("unrelated joystick accepted")
	}
}
