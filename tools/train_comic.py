"""Train the small 2x luminance restoration network used by the reader.

Developer tool only. Run python tools/train_comic.py <output-directory> on
Windows with CUDA, PyTorch 2.10, Pillow, NumPy and ONNX 1.17. No book files
or network access are required. Use --regions-only to keep comic.pt and
retrain the classifier, or --export-only to reuse both checkpoints.
Only the exported ONNX is shipped.
"""
import argparse
import io
import math
from pathlib import Path
import random
import time

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont
import torch
from torch import nn
import torch.nn.functional as F

from train_regions import RegionNet, region_example, region_loss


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
    if random.random() < .22:
        light = random.randint(96, 215)
    # Faint ink also occurs on midtones, including reversed lettering.
    if random.random() < .16:
        dark = light - random.randint(36, 94)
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
    elif kind < .64:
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
    elif kind < .78:
        # Tapered curves, e.g. hair and pen hatching.
        for _ in range(random.randint(5, 24)):
            start, control, end = point(), point(), point()
            previous = start
            for i in range(1, 33):
                t = i / 32
                current = tuple(round((1-t)**2*a + 2*t*(1-t)*b + t*t*c)
                                for a, b, c in zip(start, control, end))
                draw.line([previous, current], dark, width=max(1, round(weight*(1-t))))
                previous = current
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
    # Include a second resize and mild scan noise before final compression.
    if random.random() < .24:
        side = random.randint(106, 164)
        low = low.resize((side, side), Image.Resampling.BICUBIC).resize((128, 128), Image.Resampling.LANCZOS)
    if random.random() < .18:
        noise = np.random.normal(0, random.uniform(.6, 3), (128, 128))
        low = Image.fromarray(np.clip(np.asarray(low) + noise, 0, 255).round().astype("uint8"))
    compression = random.random()
    if compression < .91:
        buffer = io.BytesIO()
        low.save(buffer, format="WEBP" if compression < .4 else "JPEG", quality=random.randint(24, 95))
        low = Image.open(buffer).convert("L")
    return np.asarray(low), np.asarray(target)


def mixed_example():
    # Replay plain charts during fine tuning to retain isolated stroke detail.
    return example() if random.random() < .35 else region_example(restore=True)


def restoration_loss(*, mixed=False):
    sample, count = (mixed_example, 2048) if mixed else (example, 4096)
    pairs = zip(*(sample() for _ in range(count)))
    inputs, targets = (torch.from_numpy(np.stack(batch)).cuda() for batch in pairs)
    size = 40
    batch = 32

    def loss(model):
        n = torch.randint(len(inputs), (batch, 1, 1), device="cuda")
        y, x = torch.randint(128 - size + 1, (2, batch, 1, 1), device="cuda")

        def crop(src, scale):
            index = torch.arange(size * scale, device="cuda")
            values = src[n, y*scale + index[:, None], x*scale + index]
            return values[:, None].float() / 255 - .5

        # Nine 3x3 convolutions need nine input pixels of real context.
        error = (model(crop(inputs, 1)) - crop(targets, 2))[:, :, 18:-18, 18:-18]
        return error.abs().mean() + .15 * (error.diff(dim=2).abs().mean()
                                           + error.diff(dim=3).abs().mean())

    return loss


def train(path, network, make_loss, steps, *, initial=None, seed=1234, maximum=.001, minimum=.00005):
    random.seed(seed)
    np.random.seed(seed)
    torch.manual_seed(seed)
    model = network()
    if initial is not None:
        model.load_state_dict(torch.load(initial, map_location="cpu", weights_only=True))
    model = model.cuda().to(memory_format=torch.channels_last)
    rate = torch.tensor(maximum, device="cuda")
    optimizer = torch.optim.AdamW(model.parameters(), lr=rate, fused=True, capturable=True)
    criterion = make_loss()
    print(path.name, "charts ready", flush=True)

    def step():
        optimizer.zero_grad(set_to_none=True)
        with torch.autocast("cuda", dtype=torch.float16):
            loss = criterion(model)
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
    for i in range(1, steps+1):
        if i % 100 == 0:
            rate.fill_(minimum + (maximum - minimum) * .5 * (1 + math.cos(math.pi * i / steps)))
        graph.replay()
        if i % 1000 == 0 or i == 100:
            print(i, loss.detach().item(), round(time.monotonic() - start, 1), flush=True)
            torch.save(model.state_dict(), path)


class Tile(nn.Module):
    def __init__(self, model, regions):
        super().__init__()
        # The reader supplies the base image. Export only the learned
        # residual, avoiding a half-precision add/subtract of the base.
        self.residual = model.layers
        self.regions = regions

    def forward(self, pixels):
        x = pixels.half()
        normalized = x / 255 - .5
        residual = self.residual(normalized) * 255
        probabilities = self.regions(normalized).softmax(dim=1)
        paper, text, line, tone = F.avg_pool2d(probabilities, 3, 1, 1).split(1, dim=1)

        def up(v):
            return F.interpolate(v, scale_factor=2, mode="bilinear", align_corners=False)

        def peak(v, size):
            # Separable max pooling keeps the wide screen detector cheap.
            v = F.max_pool2d(v, (1, size), 1, (0, size//2))
            return F.max_pool2d(v, (size, 1), 1, (size//2, 0))

        def extent(v, size):
            return peak(v, size) + peak(-v, size)

        # Repeated dots have appreciable high-frequency energy over the entire
        # patch. A soft stroke on paper has a wider range and quieter neighbors.
        contrast = extent(x, 9)
        detail = (x - F.avg_pool2d(x, 3, 1, 1)).abs()
        energy = F.avg_pool2d(detail, 9, 1, 4)
        density = energy / (contrast + 1)
        quiet = -peak(-energy, 19)
        screen = ((quiet / (peak(energy, 19) + 1) - .32) / .22).clamp(0, 1)

        high = peak(detail, 9)
        jump = torch.maximum((x[:, :, 1:, 1:] - x[:, :, :-1, 1:]).abs(),
                             (x[:, :, 1:, 1:] - x[:, :, 1:, :-1]).abs())
        steep = peak(F.pad(jump, (1, 0, 1, 0)), 7)
        # A sharp gray edge can have a smaller jump than a blurred black
        # stroke. Measure how much of the range is crossed in one pixel.
        slope = steep / contrast.clamp_min(1)
        diffuse = ((.72 - slope) / .24).clamp(0, 1)
        # Lower the contrast floor from 46 to 18 only for gradual edges.
        stroke = ((contrast - 46 + 28 * diffuse) / (48 - 20 * diffuse)).clamp(0, 1)
        texture = ((.155 - density) / .055 + (contrast.clamp_min(66) - 118) / 82).clamp(0, 1)
        soft = 1 - torch.maximum((high - 96) / 29, (steep - 161) / 41).clamp(0, 1)
        soft *= ((1 - slope) / .24).clamp(0, 1)

        # Dense lettering can resemble a screen. Only override texture
        # suppression on a confident stroke, never the sharp-edge guard.
        foreground = ((text + line - .5) * 2).clamp(0, 1)
        foreground = foreground * ((.92 - slope) / .30).clamp(0, 1)
        texture = texture + (1 - texture) * foreground
        screen = torch.maximum(screen * (1 - foreground), (tone * 1.2 + paper * .25).clamp(0, 1))
        mask = F.avg_pool2d(stroke * texture * (1 - screen) * soft, 3, 1, 1)

        # Preserve gaps between letters. Smooth the correction more along
        # drawn contours to avoid jagged strands and isolated dark specks.
        local = ((extent(x, 3) - 7) / (36 - 12 * diffuse)).clamp(0, 1)
        gain = 1.08 - .17 * diffuse + (.10 - .09 * diffuse) * text + .10 * line
        mix = up(mask * local * gain)
        blur = up(.22 + .34 * diffuse - .095 * text + .045 * line)
        smooth = F.avg_pool2d(residual, 3, 1, 1)
        filtered = residual + blur * (smooth - residual)
        limit = up(contrast * .66)
        delta = torch.clamp(filtered, -limit, limit).clamp(-76, 69) * mix
        return (delta[:, :, 48:-48, 48:-48] + 128).round().byte()


def export(folder):
    model = Restore()
    regions = RegionNet()
    model.load_state_dict(torch.load(folder / "comic.pt", map_location="cpu", weights_only=True))
    regions.load_state_dict(torch.load(folder / "regions.pt", map_location="cpu", weights_only=True))
    example = torch.zeros(1, 1, 432, 432, device="cuda", dtype=torch.uint8)
    torch.onnx.export(Tile(model, regions).half().cuda().eval(), example, folder / "comic-hd.onnx",
                      input_names=["pixels"], output_names=["enhanced"],
                      dynamo=False, opset_version=17)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--export-only", action="store_true")
    mode.add_argument("--regions-only", action="store_true")
    mode.add_argument("--base", type=Path, help="start mixed-page fine tuning from a Restore checkpoint")
    args = parser.parse_args()
    output = args.output
    output.mkdir(parents=True, exist_ok=True)
    if not args.export_only:
        if not args.regions_only:
            base = args.base or output / "base.pt"
            if not args.base:
                train(base, Restore, restoration_loss, 64000)
            train(output / "comic.pt", Restore, lambda: restoration_loss(mixed=True), 16000,
                  initial=base, seed=8126, maximum=.00015, minimum=.00001)
        train(output / "regions.pt", RegionNet, region_loss, 50000)
    export(output)
