package main

import (
	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"
)

// Use the same geometry as the desktop resources in PAPERLEAP/App.xaml.
func vector(box, stroke, path string) *ui.SVG {
	return ui.MustParseSVG([]byte(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="` + box + `" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round" stroke-width="` + stroke + `"><path d="` + path + `"/></svg>`))
}

var glyphs = map[string]*ui.SVG{
	"Book":           vector("2 2 20 20", "2.4", "M4 5.5C6.7 4 9.3 4 12 5.5C14.7 4 17.3 4 20 5.5V18.5C17.3 17 14.7 17 12 18.5C9.3 17 6.7 17 4 18.5Z M12 5.5V18.5"),
	"Plus":           vector("3 3 18 18", "2.4", "M12 5.5V18.5 M5.5 12H18.5"),
	"Minus":          vector("3 3 18 18", "2.4", "M5.5 12H18.5"),
	"ChevronLeft":    vector("3 3 18 18", "2.4", "M14.5 5.5L7.5 12L14.5 18.5"),
	"ChevronRight":   vector("3 3 18 18", "2.4", "M9.5 5.5L16.5 12L9.5 18.5"),
	"ArrowLeft":      vector("3 3 18 18", "2.4", "M19 12H5 M11.5 5.5L5 12L11.5 18.5"),
	"Fullscreen":     vector("3 3 18 18", "2.4", "M8.5 4.5H4.5V8.5 M15.5 4.5H19.5V8.5 M19.5 15.5V19.5H15.5 M4.5 15.5V19.5H8.5"),
	"Check":          vector("3 3 18 18", "2.4", "M5 12.5L9.8 17L19 7"),
	"WinMin":         vector("5 5 14 14", "2.0", "M6 12H18"),
	"WinMax":         vector("5 5 14 14", "2.0", "M7 7H17V17H7Z"),
	"WinRestore":     vector("5 5 14 14", "2.0", "M9.5 9.5H17V17H9.5Z M7 14.5V7H14.5"),
	"WinClose":       vector("5 5 14 14", "2.0", "M6.5 6.5L17.5 17.5 M17.5 6.5L6.5 17.5"),
	"List":           vector("3 3 18 18", "2.4", "M5 7H19 M5 12H19 M5 17H14"),
	"Search":         vector("3 3 18 18", "2.4", "M11 5.5A5.5 5.5 0 1 0 11 16.5A5.5 5.5 0 1 0 11 5.5Z M15.2 15.2L19 19"),
	"Sun":            vector("2 2 20 20", "2.4", "M12 8.2A3.8 3.8 0 1 0 12 15.8A3.8 3.8 0 1 0 12 8.2Z M12 3.5V5.2 M12 18.8V20.5 M3.5 12H5.2 M18.8 12H20.5 M6 6L7.2 7.2 M16.8 16.8L18 18 M18 6L16.8 7.2 M7.2 16.8L6 18"),
	"Moon":           vector("3 3 18 18", "2.4", "M18.2 14.8A6.8 6.8 0 0 1 9.2 5.8A7.2 7.2 0 1 0 18.2 14.8Z"),
	"Sepia":          vector("3 3 18 18", "2.4", "M6 4.5H18A1.5 1.5 0 0 1 19.5 6V18A1.5 1.5 0 0 1 18 19.5H6A1.5 1.5 0 0 1 4.5 18V6A1.5 1.5 0 0 1 6 4.5Z M8 9H16 M8 13H14"),
	"Keyboard":       vector("2 2 20 20", "2.4", "M4 7.5H20A1.5 1.5 0 0 1 21.5 9V16.5A1.5 1.5 0 0 1 20 18H4A1.5 1.5 0 0 1 2.5 16.5V9A1.5 1.5 0 0 1 4 7.5Z M6.5 11H7.5 M10.5 11H11.5 M14.5 11H15.5 M17.5 11H18.5 M8 14.8H16"),
	"Sort":           vector("3 3 18 18", "2.4", "M7 6V18 M4.5 8.5L7 6L9.5 8.5 M17 18V6 M14.5 15.5L17 18L19.5 15.5"),
	"Refresh":        vector("3 3 18 18", "2.4", "M18.5 11.5A6.5 6.5 0 1 1 16.8 7.2 M18.5 5V9.2H14.3"),
	"ChevronDown":    vector("3 3 18 18", "2.4", "M6 9L12 15L18 9"),
	"ExitFullscreen": vector("3 3 18 18", "2.4", "M4.5 8.5H8.5V4.5 M19.5 8.5H15.5V4.5 M15.5 19.5V15.5H19.5 M8.5 19.5V15.5H4.5"),
	"Play":           vector("3 3 18 18", "2.4", "M8.5 6L17.5 12L8.5 18Z"),
	"Settings":       vector("2 2 20 20", "2.4", "M3 6H8 M12 6H21 M3 17H13 M17 17H21 M8 3V9H12V3Z M13 14V20H17V14Z"),
	"Folder":         vector("2 2 20 20", "2.4", "M3 6H10L12 8H21V19H3Z M3 10H21"),
}

func glyph(name string, size int, c s.Color) {
	if svg := glyphs[name]; svg != nil {
		ui.Icon(svg).Style(s.Width(size), s.Height(size), s.TextColor(c), s.NoShrink(true))
	}
}
func icon(name string, c s.Color) {
	switch name {
	case "folder":
		name = "Folder"
	case "book":
		name = "Book"
	case "full":
		name = "Fullscreen"
	case "left":
		name = "ChevronLeft"
	case "right":
		name = "ChevronRight"
	case "minus":
		name = "Minus"
	case "plus":
		name = "Plus"
	}
	glyph(name, 14, c)
}

func (v *viewer) outline(label string, fn func()) ui.Element {
	return ui.Row().Style(s.Padding(0, 12), s.Height(32), s.Align(s.Center), s.Justify(s.Center), s.Radius(8), s.BorderWidth(1), s.BorderColor(s.Hex("#dcdcdc")), s.Background(paper), s.Hover(s.Background(rail)), s.Cursor(s.CursorPointer)).Role(ui.RoleButton).Label(label).Focusable().OnClick(fn).Children(func() { ui.Text(label) })
}
