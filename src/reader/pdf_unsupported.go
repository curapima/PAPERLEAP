//go:build !windows || !amd64

package reader

import "fmt"

func OpenPDF(path, dllPath string) (Document, error) {
	return OpenPDFWithPassword(path, dllPath, "")
}

func OpenPDFWithPassword(path, dllPath, password string) (Document, error) {
	return nil, fmt.Errorf("pdfium: requires Windows x64")
}
