"""生成 DllTrace 应用图标 (app.ico)。

流程: 裁掉生成图右下角的 AI 水印 -> 多尺寸重采样 -> 组装 ICO 容器
(每个尺寸以 PNG 数据直接内嵌, Vista+ 完整支持)。
"""
from PIL import Image
import struct
from pathlib import Path

SRC = Path(r"F:\Desktop\DllTrace\assets\appicon-2.png")
DST = Path(r"F:\Desktop\DllTrace\DllTrace\app.ico")
SIZES = [256, 128, 64, 48, 32, 24, 16]

img = Image.open(SRC).convert("RGBA")
w, h = img.size
print(f"原图: {w}x{h}")

# 裁掉右下角水印: 取中心正方形, 避开右下角 (x>920, y>940 区域)
side = 864
left = (w - side) // 2
top = (h - side) // 2
img = img.crop((left, top, left + side, top + side))

# 逐尺寸重采样 (LANCZOS, 图标缩小质量最好)
pngs = []
for size in SIZES:
    resized = img.resize((size, size), Image.LANCZOS)
    import io
    buf = io.BytesIO()
    resized.save(buf, format="PNG")
    pngs.append((size, buf.getvalue()))

# 组装 ICO: ICONDIR(6) + N*ICONDIRENTRY(16) + 数据
header = struct.pack("<HHH", 0, 1, len(pngs))
entries = []
blob = b""
offset = 6 + 16 * len(pngs)
for size, data in pngs:
    b_or_zero = 0 if size >= 256 else size
    entries.append(struct.pack(
        "<BBBBHHII",
        b_or_zero, b_or_zero, 0, 0,   # 宽/高(256 记 0), 色板数, 保留
        1, 32,                        # 平面数, 位深
        len(data), offset,
    ))
    blob += data
    offset += len(data)

DST.parent.mkdir(parents=True, exist_ok=True)
DST.write_bytes(header + b"".join(entries) + blob)
print(f"已写入: {DST} ({DST.stat().st_size} 字节, {len(pngs)} 个尺寸)")
