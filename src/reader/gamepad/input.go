// Package gamepad converts Xbox controller samples to reader actions.
package gamepad

import (
	"math"
	"sync/atomic"
	"time"
)

type Command uint8

const (
	Back Command = iota
	FullScreen
	Toolbar
	Retry
	ReaderMode
	Confirm
	Previous
	Next
	Left
	Right
	Up
	Down
	ZoomOut
	ZoomIn
)

type Input struct {
	Connected        bool
	Commands         []Command
	ScrollX, ScrollY float64
}

// Button masks match the XInput layout. The Bluetooth driver is translated
// to the same form before applying repeat and dead-zone logic.
const (
	up      = 0x0001
	down    = 0x0002
	left    = 0x0004
	right   = 0x0008
	menu    = 0x0010
	view    = 0x0020
	lb      = 0x0100
	rb      = 0x0200
	aButton = 0x1000
	bButton = 0x2000
	xButton = 0x4000
	yButton = 0x8000
)

type state struct {
	buttons        uint16
	lt, rt         byte
	lx, ly, rx, ry int16
}

// Use a single worker to Poll. Reset is safe from the UI thread when a
// dialog closes or the active surface changes.
type Poller struct {
	source source
	id     int
	mapper mapper
	reset  atomic.Bool
}

func (p *Poller) Reset() { p.reset.Store(true) }

// Poll reports connection even when inactive. The caller must suppress
// input while another window or modal dialog has focus.
func (p *Poller) Poll(active bool) Input {
	now := time.Now()
	id, s := p.source.read(now)
	return p.process(active, id, s, now)
}

func (p *Poller) process(active bool, id int, s state, now time.Time) Input {
	if p.reset.Swap(false) || p.id != id || !active {
		p.id = id
		p.mapper = mapper{}
	}
	result := Input{Connected: id != 0}
	if result.Connected && active {
		p.mapper.apply(s, now, &result)
	}
	return result
}

type mapper struct {
	armed bool
	last  time.Time
	held  [ZoomIn + 1]time.Time
}

func normalize(v int16, threshold float64) float64 {
	magnitude := max(0, math.Abs(float64(v))-threshold)
	return math.Copysign(min(1, magnitude/(32767-threshold)), float64(v))
}

func (m *mapper) apply(s state, now time.Time, input *Input) {
	lx, ly := normalize(s.lx, 7849), normalize(s.ly, 7849)
	rx, ry := normalize(s.rx, 8689), normalize(s.ry, 8689)
	b := s.buttons
	elapsed := min(0.1, max(0, now.Sub(m.last).Seconds()))
	m.last = now
	if !m.armed {
		// Reconnect and focus changes require individually neutral controls.
		m.armed = b == 0 && s.lt <= 30 && s.rt <= 30 && lx == 0 && ly == 0 && rx == 0 && ry == 0
		return
	}

	pressed := [ZoomIn + 1]bool{
		Back: b&bButton != 0, FullScreen: b&menu != 0, Toolbar: b&view != 0,
		Retry: b&xButton != 0, ReaderMode: b&yButton != 0, Confirm: b&aButton != 0,
		Previous: b&(lb|rb) == lb, Next: b&(lb|rb) == rb,
		Left: b&(left|right) == left, Right: b&(left|right) == right,
		Up: b&(up|down) == up, Down: b&(up|down) == down,
		ZoomOut: s.lt > 30 && s.rt <= 30, ZoomIn: s.rt > 30 && s.lt <= 30,
	}
	for index, down := range pressed {
		cmd := Command(index)
		switch {
		case !down:
			m.held[cmd] = time.Time{}
			continue
		case m.held[cmd].IsZero():
			m.held[cmd] = now.Add(450 * time.Millisecond)
		case cmd >= Previous && !now.Before(m.held[cmd]):
			// A delayed sample must not fire a burst of missed repeats.
			m.held[cmd] = now.Add(200 * time.Millisecond)
		default:
			continue
		}
		input.Commands = append(input.Commands, cmd)
		if cmd == Back || cmd == FullScreen || cmd == Confirm {
			// A held button must not carry an action onto the next screen.
			*m = mapper{}
			return
		}
	}
	input.ScrollX = min(1, max(-1, lx+rx)) * 900 * elapsed
	input.ScrollY = -min(1, max(-1, ly+ry)) * 900 * elapsed
}
