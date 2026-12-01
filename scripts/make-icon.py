#!/usr/bin/env python3
"""生成 wslcUI 应用图标（多尺寸 .ico + 预览 PNG）。

设计：蓝→紫渐变的圆角方形底板（WSL 生态色），中央白色 **W**。
W 用变宽度描边画出：两端最粗、中段收细，读作「W + 鲸尾鳍 + 尾柄」——
W 同时是 Windows 和 WSL 的首字母，鲸尾指代容器生态。

好处是**全尺寸同一个形状**：W 在 16px 下依然清晰，
不像写实鲸鱼那样必须在 48px 以下降级成别的东西。

用法：
    python scripts/make-icon.py

输出：
    src/wslcUI/Assets/wslcUI.ico        ← exe 图标（Vista+ PNG 帧，7 个尺寸）
    src/wslcUI/Assets/wslcUI-256.png    ← 标题栏 / README 用
"""
import math
from pathlib import Path

from PIL import Image, ImageDraw

# ---- 配色：WSL 生态的蓝→紫 ----
C_TOP = (91, 124, 250)      # #5B7CFA
C_BOTTOM = (124, 58, 237)   # #7C3AED
WHITE = (255, 255, 255, 255)
SS = 4                      # 超采样倍数（抗锯齿）
MASTER = 1024

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "src" / "wslcUI" / "Assets"


def make_plate(size: int) -> Image.Image:
    """圆角方形底板 + 垂直渐变，四周透明（适配桌面 / 任务栏任意背景）。"""
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    grad = Image.new("RGB", (1, size))
    d = ImageDraw.Draw(grad)
    for y in range(size):
        t = y / max(size - 1, 1)
        d.point((0, y), tuple(round(a + (b - a) * t) for a, b in zip(C_TOP, C_BOTTOM)))
    grad = grad.resize((size, size), Image.NEAREST)

    inset = size * 0.055
    radius = size * 0.195
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        [inset, inset, size - inset - 1, size - inset - 1], radius=radius, fill=255
    )
    img.paste(grad, (0, 0), mask)
    return img


def w_vertices(cx=0.500, cy=0.490, w=0.600, h=0.360):
    """W 的 5 个顶点（归一化坐标）。"""
    x0, x1 = cx - w / 2, cx + w / 2
    q = w / 4
    top, bot = cy - h / 2, cy + h / 2
    return [
        (x0, top),
        (x0 + q, bot),
        (cx, cy - h * 0.06),   # 中尖略高于两侧下尖，才是 W 的比例
        (x1 - q, bot),
        (x1, top),
    ]


def sample_path(verts, n=520):
    """沿折线按弧长均匀采样，返回 [(x, y, t)]。"""
    segs, total = [], 0.0
    for a, b in zip(verts, verts[1:]):
        d = math.dist(a, b)
        segs.append((a, b, d))
        total += d

    out = []
    for i in range(n):
        target = total * i / (n - 1)
        acc = 0.0
        for a, b, d in segs:
            if acc + d >= target or (a, b, d) == segs[-1]:
                local = min(max((target - acc) / d, 0.0), 1.0) if d else 0.0
                out.append((a[0] + (b[0] - a[0]) * local,
                            a[1] + (b[1] - a[1]) * local,
                            i / (n - 1)))
                break
            acc += d
    return out


def stroke_radii(size: int):
    """笔画半径（归一化）：两端 r_max、中段 r_min。

    小尺寸要保底绝对像素数，否则 16px 下中段只有 1px 宽、渲染出来是断的。
    """
    r_min = max(0.038, 1.05 / size)
    r_max = max(0.086, 1.55 / size)
    return r_min, r_max


def draw_foreground(size: int) -> Image.Image:
    """变宽度 W：两端最粗（鳍），中段收细（尾柄），中间那个下尖略加厚防断。"""
    S = size * SS
    r_min, r_max = stroke_radii(size)
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    verts = [(x * S, y * S) for x, y in w_vertices()]
    for x, y, t in sample_path(verts):
        edge = abs(2 * t - 1) ** 2.5
        r = (r_min + (r_max - r_min) * edge) * S
        r += 0.008 * S * max(0.0, 1 - abs(t - 0.5) / 0.12)
        d.ellipse([x - r, y - r, x + r, y + r], fill=WHITE)

    return img.resize((size, size), Image.LANCZOS)


def render(size: int, master_plate: Image.Image) -> Image.Image:
    plate = master_plate.resize((size, size), Image.LANCZOS)
    plate.alpha_composite(draw_foreground(size))
    return plate


def write_ico(frames, path: Path):
    """手写 ICO 容器：每帧独立的 PNG 数据（Vista+ 支持）。"""
    import io
    import struct

    blobs = []
    for im in frames:
        buf = io.BytesIO()
        im.save(buf, format="PNG", optimize=True)
        blobs.append((im.width, buf.getvalue()))

    header = struct.pack("<HHH", 0, 1, len(blobs))
    offset = 6 + 16 * len(blobs)
    entries, data = b"", b""
    for size, png in blobs:
        dim = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(png), offset + len(data))
        data += png
    path.write_bytes(header + entries + data)


def main():
    ASSETS.mkdir(parents=True, exist_ok=True)
    master_plate = make_plate(MASTER)

    sizes = [16, 24, 32, 48, 64, 128, 256]
    write_ico([render(s, master_plate) for s in sizes], ASSETS / "wslcUI.ico")
    render(256, master_plate).save(ASSETS / "wslcUI-256.png")

    ico = ASSETS / "wslcUI.ico"
    print(f"OK  {ico}  ({ico.stat().st_size / 1024:.1f} KB, {len(sizes)} frames: {sizes})")
    f = ASSETS / "wslcUI-256.png"
    print(f"OK  {f}  ({f.stat().st_size / 1024:.1f} KB)")


if __name__ == "__main__":
    main()
