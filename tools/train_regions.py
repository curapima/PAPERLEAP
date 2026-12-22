"""Local content classification for Comic HD. Trained by train_comic.py."""
import io
import math
import random

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont
import torch
from torch import nn
import torch.nn.functional as F


PAPER, TEXT, LINE, SCREEN = range(4)


class RegionNet(nn.Module):
    """Per-pixel logits for paper, lettering, pen strokes and screentone."""

    def __init__(self):
        super().__init__()
        layers = []
        # Stride one avoids phase changes between tiles. The receptive field
        # is 29x29, leaving room for filtering inside the 24-pixel tile border.
        for dilation in (1, 1, 2, 3, 4, 2, 1):
            layers.extend([nn.Conv2d(16 if layers else 1, 16, 3, padding=dilation,
                                     dilation=dilation), nn.LeakyReLU(.1)])
        self.layers = nn.Sequential(*layers, nn.Conv2d(16, 4, 1))

    def forward(self, x):
        return self.layers(x)


def lettering():
    mask = Image.new("L", (512, 512))
    draw = ImageDraw.Draw(mask)
    face = random.choice(["msyh.ttc", "msyhbd.ttc", "simsun.ttc", "simhei.ttf",
                          "simkai.ttf", "msjh.ttc", "arial.ttf"])
    size = random.randint(34, 124)
    font = ImageFont.truetype(face, size)
    count = random.randint(1, max(2, 480 // size))
    vertical = face != "arial.ttf" and random.random() < .3
    start = random.randint(-size // 3, max(0, 460 - count * size))
    for i in range(count):
        pos = start + i * int(1.24 * size)
        offset = random.randint(-size, 120)
        length = random.randint(3, 12)
        alphabet = random.choice([(0x3041, 0x3096), (0x4e00, 0x9fa0), (0x4e00, 0x9fa0)])
        if face == "arial.ttf":
            alphabet = (33, 126)
        line = "".join(chr(random.randint(*alphabet)) for _ in range(length))
        if vertical:
            for j, char in enumerate(line):
                draw.text((pos, offset + j*size), char, 255, font)
        else:
            draw.text((offset, pos), line, 255, font)
    return mask


def line_art():
    mask = Image.new("L", (512, 512))
    draw = ImageDraw.Draw(mask)
    weight = random.randint(2, 12)
    if random.random() < .72:
        # Face contour, eyes with lashes, eyebrows, nose and mouth.
        cx, cy = random.randint(135, 377), random.randint(142, 310)
        r = random.randint(90, 290)
        draw.arc((cx-r, cy-r, cx+r, cy+r), 10, 170, 255, weight)
        for x in (cx-r//2, cx+r//2):
            a, b = r//4, random.randint(r//12, r//3)
            draw.arc((x-a, cy-b, x+a, cy+b), 173, 360, 255, weight+2)
            draw.arc((x-a, cy-b, x+a, cy+b), 35, 145, 255, max(2, weight//2))
            draw.ellipse((x-b*2//3, cy-b, x+b*2//3, cy+b), 255)
            draw.ellipse((x-b//4, cy-b//2, x, cy-b//4), 0)
            draw.arc((x-a, cy-b*2-20, x+a, cy-b), 210, 340, 255, weight)
        draw.line([(cx, cy), (cx-r//12, cy+r//3), (cx, cy+r//3)], 255, weight//2)
        draw.arc((cx-r//4, cy+r//2, cx+r//4, cy+2*r//3), 10, 160, 255, weight)
    # A lock of hair has a common sweep but varying spacing and weight.
    # A second kind of sample has isolated pen strokes and flyaways.
    grouped = random.random() < .65
    origin = random.randint(45, 467)
    sweep, curve = random.randint(-180, 180), random.randint(-190, 190)
    count = random.randint(6, 22)
    pitch = random.uniform(12, 36)
    spread = random.uniform(.1, 1.)
    for i in range(count):
        offset = (i - count/2)*pitch + random.uniform(-4, 4)
        x = origin + (offset*spread if grouped else random.randint(-180, 180))
        y = random.randint(-110, 110)
        length = random.randint(330 if grouped else 96, 600)
        bend = curve if grouped else random.randint(-140, 140)
        dx = sweep + offset*(1-spread) if grouped else sweep
        pen = random.randint(3, 17)
        taper = random.random()
        previous = (x, y)
        for j in range(1, 21):
            t = j / 20
            end = (round(x + t*dx + 4*t*(1-t)*bend), round(y + t*length))
            draw.line([previous, end], 255, max(1, round(pen*(1-t*taper))))
            previous = end
    return mask.rotate(random.choice([0, 0, 0, 90, 180, 270]))


def screentone():
    y, x = np.indices((512, 512), dtype=np.float32)
    angle = random.random() * math.pi
    c, s = math.cos(angle), math.sin(angle)
    pitch = random.uniform(9, 43)
    u = (x*c + y*s) % pitch - pitch/2
    v = (y*c - x*s) % pitch - pitch/2
    radius = random.uniform(.15, .5) * pitch
    dots = u*u + v*v < radius*radius if random.random() < .8 else abs(u) < radius*.6
    field = Image.new("L", (512, 512), 255)
    if random.random() < .5:
        ImageDraw.Draw(field).polygon([(0, 0), (random.randrange(512), 0),
                                       (random.randrange(512), 512), (0, 512)], 0)
    return Image.fromarray(dots & (np.asarray(field) != 0)), field


def region_example(*, restore=False):
    paper = random.randint(174, 255)
    ink = random.randint(0, 50) if random.random() < .8 else paper-random.randint(43, 128)
    page = Image.new("L", (512, 512), paper)
    labels = np.full((128, 128), PAPER, dtype=np.uint8)
    # Sample the underlying field independently so it can appear under
    # either foreground class or beneath both at a crossing.
    foreground = random.choices(["none", "line", "text", "both"], [10, 40, 38, 12])[0]
    if foreground == "none" or random.random() < .39:
        dots, field = screentone()
        page.paste(random.randint(ink, paper-24), (0, 0, 512, 512), dots)
        labels[np.asarray(field.resize((128, 128))) > 127] = SCREEN

    def overlay(mask, label):
        page.paste(ink, (0, 0, 512, 512), mask)
        # Include stroke shoulders, which also need a luminance adjustment.
        area = mask.resize((128, 128), Image.Resampling.BOX).filter(ImageFilter.MaxFilter(5))
        labels[np.asarray(area) > 20] = label

    if foreground in ("line", "both"):
        overlay(line_art(), LINE)
    if foreground in ("text", "both"):
        overlay(lettering(), TEXT)
    if random.random() < .35:
        page = page.point(lambda p: 255-p)
    if restore:
        target = page.resize((256, 256), Image.Resampling.LANCZOS)
    page = page.resize((128, 128), random.choice([Image.Resampling.LANCZOS,
                       Image.Resampling.BICUBIC, Image.Resampling.BOX]))
    if random.random() < .86:
        page = page.filter(ImageFilter.GaussianBlur(random.uniform(.15, 1.18)))
    if random.random() < .3:
        noise = np.random.normal(0, random.uniform(1, 5), (128, 128))
        page = Image.fromarray(np.clip(np.asarray(page) + noise, 0, 255).astype("uint8"))
    if random.random() < .85:
        with io.BytesIO() as data:
            page.save(data, random.choice(["JPEG", "WEBP"]), quality=random.randint(25, 95))
            page = Image.open(data).convert("L")
    return np.asarray(page), np.asarray(target) if restore else labels


def region_loss():
    pages, masks = zip(*(region_example() for _ in range(4608)))
    pages = torch.from_numpy(np.stack(pages)).cuda()
    masks = torch.from_numpy(np.stack(masks)).cuda()
    weights = torch.tensor([.4, 1., 1., .8], device="cuda")
    batch, size = 24, 48
    offsets = torch.arange(size, device="cuda")

    def loss(model):
        n = torch.randint(len(pages), (batch, 1, 1), device="cuda")
        y, x = torch.randint(129-size, (2, batch, 1, 1), device="cuda")
        index = n, y + offsets[:, None], x + offsets
        inputs = pages[index][:, None].float() / 255 - .5
        logits = model(inputs)[:, :, 14:-14, 14:-14]
        return F.cross_entropy(logits, masks[index][:, 14:-14, 14:-14].long(), weight=weights)

    return loss
