//go:build !windows || !amd64

package reader

import "errors"

func newTileRunner(string, []byte) (tileRunner, error) {
	return nil, errors.New("DirectML requires Windows x64")
}
