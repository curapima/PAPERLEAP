"""Mixed-page checks independent of the training generator.

Use the same environment as check_comic.py. The optional --verify check
requires onnx and tests the classifier in the last model, even without
the training checkpoints. Example:
    python tools/check_comic_regions.py --verify old.onnx new.onnx
"""
import argparse
import io
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

from check_comic import directml_session, evaluate


def chart(face, pitch, angle):
    # Draw separate masks at 4x input resolution. Both the dialogue and the
    # portrait straddle the division between plain paper and a field of dots.
    text = Image.new("L", (1536, 1536))
    draw = ImageDraw.Draw(text)
    for y, size, phrase in [(42, 86, "一阵风吹过，树上的叶子全都醒了。"),
                            (164, 59, "快看，那边有只小鸟！  06:30   我们一起过去吧。")]:
        draw.text((58, y), phrase, 255, ImageFont.truetype(face, size))

    lines = Image.new("L", text.size)
    draw = ImageDraw.Draw(lines)
    draw.line([(362, 812), (416, 1164), (525, 1294), (752, 1436),
               (991, 1302), (1114, 1158), (1168, 808)], 255, 10, joint="curve")
    for x in (556, 956):
        draw.arc((x-139, 714, x+139, 842), 208, 331, 255, 9)
        draw.arc((x-121, 816, x+121, 1029), 181, 348, 255, 17)
        draw.arc((x-113, 803, x+113, 1017), 36, 141, 255, 5)
        draw.ellipse((x-55, 832, x+55, 1000), 255)
        draw.ellipse((x-28, 865, x+6, 901), 0)
        draw.ellipse((x+11, 959, x+30, 974), 0)
    draw.line([(751, 1020), (732, 1118), (764, 1131)], 255, 6)
    draw.arc((668, 1127, 852, 1247), 29, 155, 255, 7)
    for side in (-1, 1):
        for i in range(13):
            start = 774 + side * (15 + 8*i), 294 + 10*(12-i)
            bend = 774 + side * (114 + 42*i), 337 + 5*i
            end = 766 + side * (45 + 37*i), 716 + 4*i*i + (i % 3)*21
            points = [tuple(round(a*(1-t)**2 + 2*b*t*(1-t) + c*t*t)
                            for a, b, c in zip(start, bend, end))
                      for t in np.linspace(0, 1, 28)]
            draw.line(points, 255, 4 + (i % 4)*3, joint="curve")

    y, x = np.mgrid[:1536, :768].astype("f")
    c, s = np.cos(angle), np.sin(angle)
    u = (x*c + y*s) % pitch - pitch/2
    v = (y*c - x*s) % pitch - pitch/2
    page = Image.new("L", text.size, 245)
    page.paste(Image.fromarray(np.where(u*u + v*v < (.26*pitch)**2, 105, 245).astype("uint8")),
               (768, 0))
    page.paste(19, mask=text)
    page.paste(27, mask=lines)
    return tuple(im.resize((768, 768), Image.Resampling.LANCZOS) for im in (page, text, lines))


def samples():
    for face, pitch, angle, blur, codec, quality in [
            ("msyh.ttc", 17, .31, .4, "JPEG", 48),
            ("simsun.ttc", 23, .73, .7, "WEBP", 61),
            ("simhei.ttf", 28, .48, .9, "JPEG", 72)]:
        page, text, lines = chart(face, pitch, angle)
        low = page.resize((384, 384), Image.Resampling.BICUBIC)
        with io.BytesIO() as data:
            low.filter(ImageFilter.GaussianBlur(blur)).save(data, codec, quality=quality)
            low = Image.open(data).convert("L")
        tile = np.pad(np.asarray(low), 24, mode="reflect")[None, None]
        base = np.asarray(low.resize(page.size, Image.Resampling.BILINEAR), dtype=np.int32)
        yield tile, base, np.asarray(page, dtype=np.float32), text, lines


def masks(text, lines, classify):
    # Score classification on stroke cores, restoration also on nearby paper
    # to count ringing and thickening. Ignore ambiguous borders of pure tones.
    if classify:
        text, lines = (im.resize((384, 384), Image.Resampling.BOX) for im in (text, lines))
    areas = []
    for mask in (text, lines):
        if not classify:
            mask = mask.filter(ImageFilter.MaxFilter(7))
        areas.append(np.asarray(mask) > 64)
    right = np.arange(text.width) >= text.width//2
    clear = Image.fromarray(np.maximum(np.asarray(text), np.asarray(lines)))
    clear = np.asarray(clear.filter(ImageFilter.MaxFilter(9 if classify else 17))) < 16
    margin = 8 if classify else 16
    clear[:, text.width//2-margin:text.width//2+margin] = False
    yield "text", 1, areas[0]
    yield "line art", 2, areas[1]
    yield "text over tone", 1, areas[0] & right
    yield "lines over tone", 2, areas[1] & right
    yield "tone", 3, clear & right
    yield "paper", 0, clear & ~right


def verify_classifier(path, cases):
    import onnx

    # Expose the internal probabilities only on a temporary in-memory graph.
    # The reader must still receive just the original Gray8 correction.
    model = onnx.load(path)
    if [output.name for output in model.graph.output] != ["enhanced"]:
        raise ValueError("unexpected model outputs")
    softmax, = [node for node in model.graph.node if node.op_type == "Softmax"]
    name = softmax.output[0]
    model.graph.output.append(onnx.helper.make_tensor_value_info(
        name, onnx.TensorProto.FLOAT16, [1, 4, 432, 432]))
    session = directml_session(model.SerializeToString())
    scores = {}
    for tile, _, _, text, lines in cases:
        probs, = session.run([name], {"pixels": tile})
        labels = probs.argmax(1)[0, 24:-24, 24:-24]
        for region, label, mask in masks(text, lines, True):
            scores.setdefault(region, []).append((labels[mask] == label).mean())
    print(path, "mean pixel recall")
    for region, values in scores.items():
        print(f"  {region:16s} {np.mean(values):7.1%}")
        if np.mean(values) < .8:
            raise ValueError(f"poor separation of {region} on mixed pages")


def regions(cases):
    for tile, base, reference, text, lines in cases:
        for name, label, mask in masks(text, lines, False):
            yield name, tile, base, reference, mask
            if label == 3:
                yield "tone change", tile, base, base, mask


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verify", action="store_true")
    parser.add_argument("models", nargs="*")
    args = parser.parse_args()
    models = args.models or [Path(__file__).resolve().parents[1] / "src/PAPERLEAP/Assets/comic-hd.onnx"]
    cases = list(samples())
    if args.verify:
        verify_classifier(models[-1], cases)
    tests = list(regions(cases))
    for path in models:
        print(path, "luma MAE (tone change relative to input)")
        for name, value in evaluate(path, tests).items():
            print(f"  {name:16s} {value:7.3f}")
