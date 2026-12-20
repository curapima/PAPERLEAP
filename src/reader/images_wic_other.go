//go:build !windows || !amd64

package reader

import (
	"context"
	"image"
)

func reducedJPEG(context.Context, []byte, image.Point, image.Point) image.Image       { return nil }
func decodeNativeImage(context.Context, []byte, image.Point, image.Point) image.Image { return nil }
