"""Train the small 2x luminance restoration network used by the reader.

Developer tool only. Run python tools/train_comic.py <output-directory> on
Windows with CUDA, PyTorch 2.10, Pillow, NumPy and ONNX 1.17. No book files
or network access are required. Only the exported ONNX is shipped.
"""
import io
import math
from pathlib import Path
import random
import sys
import time

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont
import torch
from torch import nn
import torch.nn.functional as F


class Restore(nn.Module):
    def __init__(self):
        super().__init__()
        layers = []
        for i in range(8):
            layers.extend([nn.Conv2d(1 if i == 0 else 32, 32, 3, padding=1),
                           nn.LeakyReLU(.1)])
        self.layers = nn.Sequential(*layers, nn.Conv2d(32, 4, 3, padding=1),
                                    nn.PixelShuffle(2))

    def forward(self, x):
        return F.interpolate(x, scale_factor=2, mode="bilinear", align_corners=False) + self.layers(x)


def example():
    # Each chart spans 128 source pixels, drawn at 4x for subpixel line coverage.
    light = random.randint(215, 255)
    dark = random.randint(0, 45)
    if random.random() < .25:
        light = random.randint(96, 215)
    if random.random() < .38:
        light, dark = dark, light
    chart = Image.new("L", (512, 512), light)
    draw = ImageDraw.Draw(chart)
    point = lambda: (random.randrange(-64, 576), random.randrange(-64, 576))
    weight = random.choice([2, 3, 4, 5, 6, 8, 12, 20])
    kind = random.random()
    if kind < .54:
        face = random.choice(["msyh.ttc", "msyhbd.ttc", "simhei.ttf", "simsun.ttc",
                              "simkai.ttf", "msjh.ttc", "arial.ttf"])
        size = random.randint(38, 91)
        font = ImageFont.truetype(face, size)
        for y in range(-size // 2, 512, int(size * 1.24)):
            line = "".join(chr(random.randrange(33, 127) if face == "arial.ttf"
                               else random.randrange(0x4e00, 0x9fa0)) for _ in range(16))
            draw.text((random.randint(-size, 0), y), line, fill=dark, font=font)
    elif kind < .66:
        y, x = np.mgrid[:512, :512].astype("f")
        angle = random.random() * math.pi
        c, s = math.cos(angle), math.sin(angle)
        pitch = random.uniform(8, 36)
        u = (x*c + y*s) % pitch - pitch/2
        v = (y*c - x*s) % pitch - pitch/2
        mask = (u*u + v*v < (pitch * random.uniform(.15, .51))**2
                if kind < .61 else abs(u) < pitch * random.uniform(.05, .3))
        chart = Image.fromarray(np.where(mask, random.randint(30, 193), light).astype("uint8"))
        draw = ImageDraw.Draw(chart)
        draw.line([point(), point()], dark, width=weight)
    else:
        for _ in range(random.randrange(6, 28)):
            ink = random.choice([dark, dark, light, random.randrange(256)])
            width = random.randint(2, weight + 2)
            x, y = point()
            bounds = (x, y, x + random.randint(10, 400), y + random.randint(10, 400))
            shape = random.randrange(5)
            if shape == 0:
                draw.ellipse(bounds, random.choice([None, light, ink]), ink, width)
            elif shape == 1:
                draw.rectangle(bounds, random.choice([None, light, ink]), ink, width)
            elif shape == 2:
                draw.arc(bounds, random.randrange(180), random.randrange(180, 360), ink, width)
            else:
                draw.line([(x, y), point(), point()], ink, width=width)
    target = chart.resize((256, 256), Image.Resampling.LANCZOS)
    low = target.resize((128, 128), random.choice([Image.Resampling.LANCZOS,
                        Image.Resampling.BICUBIC, Image.Resampling.BOX]))
    if random.random() < .88:
        radius = random.uniform(.15, 1.23)
        low = low.filter(ImageFilter.GaussianBlur(radius))
        if radius > .95:
            target = target.filter(ImageFilter.GaussianBlur(.55))
    compression = random.random()
    if compression < .91:
        buffer = io.BytesIO()
        low.save(buffer, format="WEBP" if compression < .4 else "JPEG", quality=random.randint(24, 95))
        low = Image.open(buffer).convert("L")
    return np.asarray(low), np.asarray(target)


def data():
    inputs, targets = zip(*(example() for _ in range(2048)))
    return [torch.from_numpy(np.stack(batch)).cuda() for batch in (inputs, targets)]


def train(folder):
    random.seed(1234)
    torch.manual_seed(1234)
    model = Restore().cuda().to(memory_format=torch.channels_last)
    rate = torch.tensor(.001, device="cuda")
    optimizer = torch.optim.AdamW(model.parameters(), lr=rate, fused=True, capturable=True)
    inputs, targets = data()
    print("Charts ready", flush=True)
    size = 32
    batch = 48

    def step():
        optimizer.zero_grad(set_to_none=True)
        n = torch.randint(len(inputs), (batch, 1, 1), device="cuda")
        y, x = torch.randint(128 - size, (2, batch, 1, 1), device="cuda")

        def crop(src, scale):
            index = torch.arange(size * scale, device="cuda")
            values = src[n, y*scale + index[:, None], x*scale + index]
            return values[:, None].float() / 255 - .5

        with torch.autocast("cuda", dtype=torch.float16):
            error = (model(crop(inputs, 1)) - crop(targets, 2))[:, :, 8:-8, 8:-8]
            loss = error.abs().mean() + .15 * (error.diff(dim=2).abs().mean()
                                                + error.diff(dim=3).abs().mean())
        (loss * 128).backward()
        optimizer.step()
        return loss

    stream = torch.cuda.Stream()
    stream.wait_stream(torch.cuda.current_stream())
    with torch.cuda.stream(stream):
        for _ in range(10):
            step()
    torch.cuda.current_stream().wait_stream(stream)
    graph = torch.cuda.CUDAGraph()
    with torch.cuda.graph(graph):
        loss = step()
    start = time.monotonic()
    steps = 42000
    for i in range(1, steps+1):
        if i % 100 == 0:
            rate.fill_(.00005 + .000475 * (1 + math.cos(math.pi * i / steps)))
        graph.replay()
        if i % 1000 == 0 or i == 100:
            print(i, loss.detach().item(), round(time.monotonic() - start, 1), flush=True)
            torch.save(model.state_dict(), folder / "comic.pt")


class Tile(nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, pixels):
        x = pixels.half()
        result = (self.model(x / 255 - .5) + .5) * 255

        def up(v):
            return F.interpolate(v, scale_factor=2, mode="bilinear", align_corners=False)

        def extent(v, size):
            return F.max_pool2d(v, size, 1, size//2) + F.max_pool2d(-v, size, 1, size//2)

        # Repeated dots have appreciable high-frequency energy over the entire
        # patch. A soft stroke on paper has a wider range and quieter neighbors.
        contrast = extent(x, 9)
        detail = (x - F.avg_pool2d(x, 3, 1, 1)).abs()
        density = F.avg_pool2d(detail, 9, 1, 4) / (contrast + 1)
        stroke = ((contrast - 46) / 48).clamp(0, 1)
        texture = ((.155 - density) / .055 + (contrast - 118) / 82).clamp(0, 1)
        # Preserve screens where even the quietest nearby patch has the
        # same contrast as the surrounding field of dots.
        quiet = -F.max_pool2d(-extent(x, 7), 11, 1, 5)
        screen = ((quiet / (extent(x, 17) + 1) - .34) / .22).clamp(0, 1)
        screen *= ((185 - contrast) / 48).clamp(0, 1)
        peak = F.max_pool2d(detail, 9, 1, 4)
        jump = torch.maximum((x[:, :, 1:, 1:] - x[:, :, :-1, 1:]).abs(),
                             (x[:, :, 1:, 1:] - x[:, :, 1:, :-1]).abs())
        steep = F.max_pool2d(F.pad(jump, (1, 0, 1, 0)), 7, 1, 3)
        soft = 1 - torch.maximum((peak - 96) / 29, (steep - 170) / 41).clamp(0, 1)
        mask = F.avg_pool2d(stroke * texture * (1 - screen) * soft, 3, 1, 1)
        mix = up(mask * ((extent(x, 3) - 9) / 43).clamp(0, 1))

        # Signed correction, zero encoded as 128. The reader resizes it separately
        # so a protected area retains the same samples as the unfiltered page.
        detail = result - up(x)
        filtered = .58 * detail + .42 * F.avg_pool2d(detail, 3, 1, 1)
        delta = filtered.clamp(-66, 59) * mix * .85
        return (delta[:, :, 48:-48, 48:-48] + 128).round().byte()


def export(folder):
    model = Restore()
    model.load_state_dict(torch.load(folder / "comic.pt", weights_only=True))
    example = torch.zeros(1, 1, 432, 432, device="cuda", dtype=torch.uint8)
    torch.onnx.export(Tile(model.half().cuda()).eval(), example, folder / "comic-hd.onnx",
                      input_names=["pixels"], output_names=["enhanced"],
                      dynamo=False, opset_version=17)


if __name__ == "__main__":
    output = Path(sys.argv[1])
    output.mkdir(parents=True, exist_ok=True)
    if "--export-only" not in sys.argv:
        train(output)
    export(output)
