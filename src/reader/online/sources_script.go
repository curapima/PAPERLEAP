package online

import (
	"regexp"
	"strconv"
	"strings"
	"unicode/utf16"
)

// Decode only the data literals used by the site adapters. Never evaluate
// JavaScript received from a remote source.
const literalPattern = `(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')`

var (
	literalRE  = regexp.MustCompile(literalPattern)
	dmSuffix   = regexp.MustCompile(`pix\s*\+\s*pvalue\[i\]\s*\+\s*(` + literalPattern + `)`)
	packed     = regexp.MustCompile(`}\s*\(\s*(` + literalPattern + `)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(` + literalPattern + `)(?s:(.{0,200}))`)
	packedWord = regexp.MustCompile(`\b[0-9a-zA-Z]+\b`)
	escaped    = regexp.MustCompile(`\\(u[0-9a-fA-F]{4}|x[0-9a-fA-F]{2}|(?s:.))`)
)

func stringLiteral(v string) string {
	if len(v) < 2 {
		return ""
	}
	return escaped.ReplaceAllStringFunc(v[1:len(v)-1], func(s string) string {
		switch s[1:] {
		case "n":
			return "\n"
		case "r":
			return "\r"
		case "t":
			return "\t"
		case "b":
			return "\b"
		case "f":
			return "\f"
		}
		if len(s) > 2 && (s[1] == 'u' || s[1] == 'x') {
			n, _ := strconv.ParseUint(s[2:], 16, 16)
			return string(rune(n))
		}
		return s[1:]
	})
}

func variable(text, name string) string {
	v := matchGroup(regexp.MustCompile(`\b`+regexp.QuoteMeta(name)+`\s*=\s*(`+literalPattern+`|\d+)`), text)
	if len(v) > 0 && (v[0] == '\'' || v[0] == '"') {
		return stringLiteral(v)
	}
	return v
}
func scriptArray(text, name string) []string {
	v := matchGroup(regexp.MustCompile(`\b`+regexp.QuoteMeta(name)+`\s*=\s*(\[(?:\s*`+literalPattern+`\s*,?)*\s*\])`), text)
	var list []string
	for _, item := range literalRE.FindAllString(v, 10001) {
		list = append(list, stringLiteral(item))
	}
	if len(list) > 10000 {
		return nil
	}
	return list
}

func unpackScript(text string) (string, error) {
	parts := packed.FindStringSubmatch(text)
	if parts == nil {
		return text, nil
	}
	radix, err := strconv.Atoi(parts[2])
	if err != nil || radix < 2 || radix > 62 {
		return "", errFormat
	}
	count, err := strconv.Atoi(parts[3])
	if err != nil || count > 100000 {
		return "", errFormat
	}
	payload, dict := stringLiteral(parts[1]), stringLiteral(parts[4])
	if strings.Contains(parts[5], "splic") || strings.Contains(parts[5], `\x73\x70\x6c\x69\x63`) {
		dict, err = lzString(dict)
		if err != nil {
			return "", err
		}
	}
	if strings.Count(dict, "|") > 100000 {
		return "", errFormat
	}
	words := strings.Split(dict, "|")
	const digits = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"
	// Bound the expansion before appending each replacement.
	size := len(payload)
	result := packedWord.ReplaceAllStringFunc(payload, func(token string) string {
		n := 0
		for _, ch := range token {
			d := strings.IndexRune(digits, ch)
			if d < 0 || d >= radix || n > count {
				return token
			}
			n = n*radix + d
		}
		if n >= len(words) || words[n] == "" {
			return token
		}
		size += max(0, len(words[n])-len(token))
		if size > maxDocument {
			return ""
		}
		return words[n]
	})
	if size > maxDocument {
		return "", errFormat
	}
	return result, nil
}

// LZ-string dictionaries use UTF-16 code units and little-endian codes
// packed into a stream of six-bit characters.
func lzString(input string) (string, error) {
	const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/="
	pos := 0
	failed := false
	read := func(width int) int {
		n := 0
		for i := 0; i < width; i++ {
			if pos/6 >= len(input) {
				failed = true
				return 0
			}
			ch := strings.IndexByte(alphabet, input[pos/6])
			if ch < 0 {
				failed = true
				return 0
			}
			if ch&(32>>(pos%6)) != 0 {
				n |= 1 << i
			}
			pos++
		}
		return n
	}
	first := read(2)
	if first == 2 {
		return "", nil
	}
	if first > 1 {
		return "", errFormat
	}
	prev := []uint16{uint16(read(8 + 8*first))}
	result := []uint16{prev[0]}
	dict := [][]uint16{nil, nil, nil, prev}
	width, space := 3, 4
	grow := func() {
		space--
		if space == 0 {
			space = 1 << width
			width++
		}
	}
	for !failed && len(result) <= maxDocument && len(dict) < 1_000_000 {
		code := read(width)
		if failed {
			break
		}
		if code == 2 {
			return string(utf16.Decode(result)), nil
		}
		if code < 2 {
			dict = append(dict, []uint16{uint16(read(8 + 8*code))})
			code = len(dict) - 1
			grow()
		}
		if code > len(dict) {
			return "", errFormat
		}
		first := prev[0]
		if code < len(dict) {
			first = dict[code][0]
		}
		dict = append(dict, append(prev[:len(prev):len(prev)], first))
		prev = dict[code]
		result = append(result, prev...)
		grow()
	}
	return "", errFormat
}
