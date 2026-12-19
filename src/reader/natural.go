package reader

import (
	"cmp"
	"strings"
	"unicode"
	"unicode/utf8"
)

// NaturalCompare uses the file name only, as the desktop reader does even
// for nested archive entries. Equal names keep their original archive order.
func NaturalCompare(a, b string) int {
	a = a[strings.LastIndexAny(a, "/\\:")+1:]
	b = b[strings.LastIndexAny(b, "/\\:")+1:]
	originalA, originalB := a, b
	for len(a) > 0 && len(b) > 0 {
		ar, an := utf8.DecodeRuneInString(a)
		br, bn := utf8.DecodeRuneInString(b)
		if base := decimalBase(ar); base >= 0 && base == decimalBase(br) {
			// Compare significant digits without converting to a bounded integer.
			x, y := digitRun(a, base), digitRun(b, base)
			a, b = a[len(x):], b[len(y):]
			x, y = strings.TrimLeft(x, "0"), strings.TrimLeft(y, "0")
			if c := cmp.Compare(utf8.RuneCountInString(x), utf8.RuneCountInString(y)); c != 0 {
				return c
			}
			if c := strings.Compare(x, y); c != 0 {
				return c
			}
			continue
		}
		if c := cmp.Compare(unicode.ToUpper(ar), unicode.ToUpper(br)); c != 0 {
			return c
		}
		a, b = a[an:], b[bn:]
	}
	if len(a) != 0 || len(b) != 0 {
		return cmp.Compare(len(a), len(b))
	}
	return cmp.Compare(utf8.RuneCountInString(originalA), utf8.RuneCountInString(originalB))
}

// Only compare numbers written in the same digit range. Mixing ASCII and
// full-width digits numerically but comparing letters by code point would
// create a cycle such as 10 < A < ３ < 10.
func decimalBase(r rune) rune {
	if r < utf8.RuneSelf {
		if r >= '0' && r <= '9' {
			return '0'
		}
		return -1
	}
	if !unicode.IsDigit(r) {
		return -1
	}
	for unicode.IsDigit(r - 1) {
		r--
	}
	return r
}

func digitRun(s string, base rune) string {
	for i, r := range s {
		if decimalBase(r) != base {
			return s[:i]
		}
	}
	return s
}
