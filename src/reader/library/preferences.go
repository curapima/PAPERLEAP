package library

import (
	"encoding/json"
	"math"
	"strings"

	"paperleap/reader"
)

// Preferences holds window dimensions in DIPs and the fullscreen inset as
// a percentage of the viewport height. A zero size lets MyGo pick a default.
type Preferences struct {
	Order                     reader.ReadingOrder
	Fit                       reader.FitMode
	Filters                   reader.Flags
	Theme                     int // paper, sepia, night
	Margin                    float64
	ChapterDescending         bool
	DisableUpdateCheck        bool
	WindowWidth, WindowHeight float64
	WindowLeft, WindowTop     *float64
	IsMaximized               bool
}

// Preserve the original Windows JSON schema, including string enum values.
// New installations enable ComicHD. Existing profiles without a ComicHd
// member retain the processing mode they had before that option was added.
type settings struct {
	ReaderMode, FitMode, ReaderTheme      string
	RightToLeft, KeepCoverSingle          bool
	EnhanceMonochrome, AiDenoise, ComicHd bool
	FullScreenMarginPercent               float64
	FullScreenMargin                      string `json:",omitempty"`
	ChapterDescending                     bool
	DisableUpdateCheck                    bool
	WindowWidth, WindowHeight             *float64
	WindowLeft, WindowTop                 *float64
	IsMaximized                           bool
}

var (
	fitModes = []string{"FitPage", "FitWidth", "ActualSize"}
	themes   = []string{"Light", "Sepia", "Dark"}
)

func enumIndex(value string, names []string) int {
	for i, name := range names {
		if strings.EqualFold(value, name) {
			return i
		}
	}
	return 0
}

func size(v *float64, low, high float64) float64 {
	if v != nil && *v >= low && *v <= high {
		return *v
	}
	return 0
}

func cloneNumber(v *float64) *float64 {
	if v == nil || math.IsNaN(*v) || math.IsInf(*v, 0) {
		return nil
	}
	n := *v
	return &n
}

func (p Preferences) normalized() Preferences {
	switch {
	case p.Filters&reader.ComicHD != 0:
		p.Filters = reader.ComicHD
	case p.Filters&reader.AIDenoise != 0:
		p.Filters = reader.AIDenoise
	default:
		p.Filters &= reader.Monochrome
	}
	if p.Fit > reader.ActualSize {
		p.Fit = reader.FitPage
	}
	if p.Theme < 0 || p.Theme >= len(themes) {
		p.Theme = 0
	}
	if math.IsNaN(p.Margin) || math.IsInf(p.Margin, 0) {
		p.Margin = 0
	}
	p.Margin = math.RoundToEven(min(15, max(0, p.Margin))*2) / 2
	p.WindowWidth = size(&p.WindowWidth, 960, 7680)
	p.WindowHeight = size(&p.WindowHeight, 600, 4320)
	p.WindowLeft, p.WindowTop = cloneNumber(p.WindowLeft), cloneNumber(p.WindowTop)
	return p
}

func (v settings) preferences() Preferences {
	p := Preferences{
		Order: reader.ReadingOrder{
			Double: !strings.EqualFold(v.ReaderMode, "SinglePage"),
			RTL:    v.RightToLeft, CoverSingle: v.KeepCoverSingle,
		},
		Fit:               reader.FitMode(enumIndex(v.FitMode, fitModes)),
		Theme:             enumIndex(v.ReaderTheme, themes),
		Margin:            v.FullScreenMarginPercent,
		ChapterDescending: v.ChapterDescending, IsMaximized: v.IsMaximized,
		DisableUpdateCheck: v.DisableUpdateCheck,
		WindowWidth:        size(v.WindowWidth, 960, 7680),
		WindowHeight:       size(v.WindowHeight, 600, 4320),
		WindowLeft:         v.WindowLeft, WindowTop: v.WindowTop,
	}
	switch v.FullScreenMargin {
	case "Small":
		p.Margin = 1.5
	case "Standard":
		p.Margin = 3
	}
	if v.ComicHd {
		p.Filters |= reader.ComicHD
	}
	if v.AiDenoise {
		p.Filters |= reader.AIDenoise
	}
	if v.EnhanceMonochrome {
		p.Filters |= reader.Monochrome
	}
	return p.normalized()
}

func (p Preferences) settings() settings {
	v := settings{
		ReaderMode: "SinglePage", FitMode: fitModes[p.Fit], ReaderTheme: themes[p.Theme],
		RightToLeft: p.Order.RTL, KeepCoverSingle: p.Order.CoverSingle,
		EnhanceMonochrome:       p.Filters&reader.Monochrome != 0,
		AiDenoise:               p.Filters&reader.AIDenoise != 0,
		ComicHd:                 p.Filters&reader.ComicHD != 0,
		FullScreenMarginPercent: p.Margin, ChapterDescending: p.ChapterDescending,
		DisableUpdateCheck: p.DisableUpdateCheck,
		WindowLeft:         p.WindowLeft, WindowTop: p.WindowTop, IsMaximized: p.IsMaximized,
	}
	if p.Order.Double {
		v.ReaderMode = "DoublePage"
	}
	if p.WindowWidth != 0 {
		v.WindowWidth = &p.WindowWidth
	}
	if p.WindowHeight != 0 {
		v.WindowHeight = &p.WindowHeight
	}
	return v
}

// Only replace settings that this build knows how to edit.
func (s *Store) settingsJSON(p Preferences) ([]byte, error) {
	b, err := json.Marshal(p.settings())
	if err != nil {
		return nil, err
	}
	fields := make(map[string]json.RawMessage)
	if err := json.Unmarshal(b, &fields); err != nil {
		return nil, err
	}
	known := map[string]bool{"fullscreenmargin": true}
	for key := range fields {
		known[strings.ToLower(key)] = true
	}
	for key, value := range s.savedSettings {
		if !known[strings.ToLower(key)] {
			fields[key] = value
		}
	}
	return json.MarshalIndent(fields, "", "  ")
}
