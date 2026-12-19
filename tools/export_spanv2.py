"""Rebuild the embedded graph from a local Amazingren/NTIRE2026_ESR checkout.

Run python tools/export_spanv2.py <checkout> <output.onnx> with PyTorch 2.10,
ONNX 1.17 and CUDA. The application uses the committed graph directly.
"""
import hashlib
from pathlib import Path
import sys

import torch
import torch.nn.functional as F


def avg(x, kernel=3):
    return F.avg_pool2d(x, kernel, 1, kernel // 2, count_include_pad=False)


def sat(x):
    return x.clamp(0, 1)


def cubic(x):
    # DirectML can execute Conv + DepthToSpace without a CPU bicubic resize.
    def kernel(distance):
        a = -0.75
        d = abs(distance)
        if d <= 1:
            return ((a + 2) * d - (a + 3)) * d * d + 1
        if d < 2:
            return ((a * d - 5 * a) * d + 8 * a) * d - 4 * a
        return 0

    phases = (-0.25, 0.25)
    weights = [[[kernel(i - r) * kernel(j - s) for j in range(-2, 3)]
                for i in range(-2, 3)] for r in phases for s in phases]
    w = torch.tensor(weights, device=x.device, dtype=x.dtype)
    return F.pixel_shuffle(F.conv2d(x, w[:, None], padding=2), 2)


class Mono(torch.nn.Module):
    def __init__(self, net):
        super().__init__()
        self.net = net

    def forward(self, pixels):
        x = pixels.half()
        delta = avg(x) - x
        v = (x + delta * sat(1 - delta.abs() / 42) ** 2).mul(1 / 255)
        rgb = F.avg_pool2d(self.net(torch.cat((v, v, v), 1)), 2)
        luma = rgb[:, :1] * .299 + rgb[:, 1:2] * .587 + rgb[:, 2:] * .114
        y = luma.mul(255).clamp(0, 255).round()

        # Prefer the source texture in midtones and low-contrast regions.
        gray = avg(sat((x - 215) / 32) + sat((38 - x) / 32), 9)
        contrast = F.max_pool2d(x, 7, 1, 3) + F.max_pool2d(-x, 7, 1, 3)
        guard = sat((contrast - 12) / 65) + sat((x - 245) / 8) + sat((9 - x) / 8)
        mask = F.interpolate(sat((gray - .42) * 3) * sat(guard), scale_factor=2,
                             mode="bilinear", align_corners=False)
        b = cubic(x).clamp(0, 255)
        z = y * .45 + avg(y) * .36 + b * .19

        # Protect thin strokes supported by nearby horizontal or vertical ink.
        dark = 255 - z
        support = torch.maximum(
            F.avg_pool2d(dark, (1, 5), 1, (0, 2), count_include_pad=False),
            F.avg_pool2d(dark, (5, 1), 1, (2, 0), count_include_pad=False))
        ramp = sat((support - 22) / 54)
        gain = 1.32 + .55 * ramp * sat((135 - dark) / 70)
        ink = 255 - ((dark - 27) * gain + ramp * 18).clamp(0, 255)
        result = (b * .72 + y * .28) * (1 - mask) + (ink * .88 + z * .12) * mask
        return result[:, :, 48:-48, 48:-48].round().clamp(0, 255).byte()


def export(root, destination):
    weights = root / "model_zoo/team22_spanv2_c2.pth"
    if hashlib.sha256(weights.read_bytes()).hexdigest() != (
            "fca2743272b8a7fb32931ed3287454173c7d209f204cb2f58084ee868414d371"):
        raise ValueError("Unexpected SPANV2 checkpoint")
    sys.path.insert(0, str(root / "models"))
    from team22_SPANV2_ESR import SPANV2_ESR
    net = SPANV2_ESR(3, 3, 32, use_span_attn=False)
    state = torch.load(weights, map_location="cpu", weights_only=True)
    for key in ("model", "state_dict", "params", "params_ema"):
        if key in state:
            state = state[key]
            break
    net.load_state_dict(state)
    example = torch.zeros(1, 1, 432, 432, device="cuda", dtype=torch.uint8)
    torch.onnx.export(Mono(net.half().cuda()).eval(), example, destination,
                      input_names=["pixels"], output_names=["enhanced"],
                      dynamo=False, opset_version=17)


if __name__ == "__main__":
    export(Path(sys.argv[1]), sys.argv[2])
