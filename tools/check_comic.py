"""Compare Comic HD exports on deterministic synthetic 2x restoration charts.

Run on Windows with numpy, Pillow and onnxruntime-directml:
    python tools/check_comic.py previous.onnx candidate.onnx
Values are mean absolute errors in 8-bit luminance near reference strokes.
The reader's actual scaling, tiling and color handling are tested in Go.
"""
import io
from pathlib import Path
import sys

import numpy as np
import onnxruntime as ort
from PIL import Image, ImageDraw, ImageFilter, ImageFont


def chart(paper, ink, lettering):
    page = Image.new("L", (1536, 1536), paper)
    draw = ImageDraw.Draw(page)
    if lettering:
        y = 12
        for i, size in enumerate([40, 56, 78, 98, 64, 48] * 3):
            face = ["msyh.ttc", "simsun.ttc", "msyhbd.ttc"][i % 3]
            font = ImageFont.truetype(face, size)
            draw.text((16, y), "雨停了。你听见海浪的声音吗？ 第 12 话 · 07:35", ink, font)
            y += size + 16
    else:
        for i in range(21):
            y = 65 + i * 70
            width = 3 + i % 11
            draw.arc((21, y - 48, 673, y + 79), 189, 348, ink, width)
            draw.line([(728, y), (983, y - 42), (1508, y + 17)], ink, width)
    return page.resize((768, 768), Image.Resampling.LANCZOS)


def samples():
    for paper, ink, kind in [(248, 11, "dark"), (28, 226, "reversed"), (207, 135, "faint")]:
        for lettering in (True, False):
            target = chart(paper, ink, lettering)
            reference = np.asarray(target, dtype=np.float32)
            mask = np.abs(reference - paper) > abs(paper - ink) * .13
            # Include paper around the strokes so thickening and halos count.
            mask = np.asarray(Image.fromarray(mask.astype("uint8")).filter(ImageFilter.MaxFilter(7))) != 0
            for blur, codec, quality in [(.4, "JPEG", 39), (.85, "WEBP", 65), (1.1, "JPEG", 75)]:
                low = target.resize((384, 384), Image.Resampling.BICUBIC)
                with io.BytesIO() as data:
                    low.filter(ImageFilter.GaussianBlur(blur)).save(data, codec, quality=quality)
                    low = Image.open(data).convert("L")
                base = np.asarray(low.resize(target.size, Image.Resampling.BILINEAR), dtype=np.int32)
                tile = np.pad(np.asarray(low), 24, mode="reflect")[None, None]
                name = kind + (" text" if lettering else " lines")
                yield name, tile, base, reference, mask


def directml_session(model):
    options = ort.SessionOptions()
    options.enable_mem_pattern = False
    options.intra_op_num_threads = 1
    session = ort.InferenceSession(model, options, providers=["DmlExecutionProvider"])
    if "DmlExecutionProvider" not in session.get_providers():
        raise RuntimeError("DirectML unavailable")
    return session


def evaluate(path, cases):
    session = directml_session(str(path))
    scores = {}
    last_tile = None
    for name, tile, base, reference, mask in cases:
        # Mixed pages have several masks for the same input.
        if tile is not last_tile:
            output, = session.run(["enhanced"], {"pixels": tile})
            if output.dtype != np.uint8 or output.shape != (1, 1, 768, 768):
                raise ValueError("unexpected Comic HD output")
            delta = output[0, 0].astype(np.int32) - 128
            last_tile = tile
        result = base + np.clip(delta, -(base * 3 // 4), (255 - base) * 3 // 4)
        scores.setdefault(name, []).append(np.abs(result - reference)[mask].mean())
    return {name: np.mean(values) for name, values in scores.items()}


if __name__ == "__main__":
    paths = sys.argv[1:] or [Path(__file__).resolve().parents[1] / "src/PAPERLEAP/Assets/comic-hd.onnx"]
    cases = list(samples())
    for path in paths:
        print(path)
        for name, value in evaluate(path, cases).items():
            print(f"  {name:16s} {value:6.2f}")
