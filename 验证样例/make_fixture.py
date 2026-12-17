"""构造 DllTrace 手动验证样例。

产物 (F:\\Desktop\\DllTrace\\验证样例\\):
  1. 验证程序.exe  — 手工构造的 PE32+, 导入清单完全已知:
       静态导入: KERNEL32.dll / USER32.dll / GHOSTMODULE.dll (不存在, 应报缺失)
       延迟导入: BARDELAY.dll (不存在, 应报缺失且标注延迟加载)
  2. msimg32.dll   — 真实系统 DLL 副本, 依赖闭包小 (42 个), 适合逐项核对
  3. 预期结果.txt  — 标准答案, 供人工比对

注意: 验证程序.exe 仅用于分析验证, 不可执行 (其依赖的 GHOSTMODULE.dll 故意不存在)。
"""
import struct
from pathlib import Path
import shutil

OUT = Path(r"F:\Desktop\DllTrace\验证样例")
OUT.mkdir(exist_ok=True)

peOff, optOff = 0x40, 0x40 + 4 + 20          # 0x40 / 0x74
optSize = 240                                 # PE32+ OptionalHeader
secOff = optOff + optSize                     # 0x164
rawPtr = 0x400
base = 0x1000                                 # 导入数据起始 RVA

total = rawPtr + 0x4000
b = bytearray(total)

def w32(off, v):
    b[off:off + 4] = struct.pack("<I", v)

def w16(off, v):
    b[off:off + 2] = struct.pack("<H", v)

def rz(off, s):
    """写入以 0 结尾的 ASCII 字符串, 返回下一个可写偏移。"""
    for c in s.encode():
        b[off] = c
        off += 1
    b[off] = 0
    return off + 1

def rva2off(rva):
    return rawPtr + (rva - base)

# ---- DOS 头 / PE 头 / COFF ----
b[0:2] = b"MZ"
w32(0x3C, peOff)
w32(peOff, 0x00004550)
w16(peOff + 4, 0x8664)          # AMD64
w16(peOff + 6, 1)               # NumberOfSections
w16(optOff - 4, optSize)
w16(optOff - 2, 0x0022)

# ---- OptionalHeader (PE32+) ----
w16(optOff, 0x020B)
w32(optOff + 108, 16)           # NumberOfRvaAndSizes
# 数据目录[1] 导入表: 4 描述符 (3 实 + 终止) = 80 字节
w32(optOff + 112 + 1 * 8, base)
w32(optOff + 112 + 1 * 8 + 4, 80)
# 数据目录[13] 延迟导入表: 2 描述符 (1 实 + 终止) = 64 字节
w32(optOff + 112 + 13 * 8, base + 0x100)
w32(optOff + 112 + 13 * 8 + 4, 64)

# ---- 节表: .text, VA=0x1000, raw=0x4000 @ rawPtr ----
sec = secOff
for c in b".text\x00\x00\x00":
    b[sec] = c
    sec += 1
w32(secOff + 8, 0x4000)         # VirtualSize
w32(secOff + 12, 0x1000)        # VirtualAddress
w32(secOff + 16, 0x4000)        # SizeOfRawData
w32(secOff + 20, rawPtr)        # PointerToRawData

# ---- 布局常量 (RVA) ----
DESC = base                     # 静态导入描述符区
DELAY = base + 0x100            # 延迟导入描述符区
NAME_K32 = base + 0x200
NAME_U32 = base + 0x215
NAME_GHOST = base + 0x228
NAME_DELAY = base + 0x248
INT_K32 = base + 0x270
INT_U32 = base + 0x280
INT_GHOST = base + 0x290
HN_K32 = base + 0x2A0           # Hint/Name
HN_U32 = base + 0x2C0
HN_GHOST = base + 0x2E0

# ---- 静态导入描述符 ×3 + 终止 ----
imports = [
    ("KERNEL32.dll", NAME_K32, INT_K32, HN_K32, "K32Module"),
    ("USER32.dll", NAME_U32, INT_U32, HN_U32, "U32Module"),
    ("GHOSTMODULE.dll", NAME_GHOST, INT_GHOST, HN_GHOST, "GhostModule"),
]
for i, (name, nameRva, intRva, hnRva, func) in enumerate(imports):
    d = DESC + 20 * i
    w32(rva2off(d), intRva)              # OriginalFirstThunk
    w32(rva2off(d) + 12, nameRva)        # Name
    w32(rva2off(d) + 16, intRva + 0x10)  # FirstThunk
    # INT: 1 项 (指向 Hint/Name) + 终止
    w32(rva2off(intRva), hnRva)
    # Hint/Name: 2 字节 Hint + 函数名
    w16(rva2off(hnRva), 0)
    rz(rva2off(hnRva) + 2, func)
    # 名称字符串
    rz(rva2off(nameRva), name)
# 终止描述符 (全零) 位于 DESC + 60, 构造时默认为 0 ✓

# ---- 延迟导入描述符 ×1 + 终止 ----
w32(rva2off(DELAY), 1)                       # grAttrs = 1 (RVA 模式)
w32(rva2off(DELAY) + 4, NAME_DELAY)          # szName
rz(rva2off(NAME_DELAY), "BARDELAY.dll")

(OUT / "验证程序.exe").write_bytes(bytes(b))
print(f"已生成: {OUT / '验证程序.exe'} ({total} 字节)")

# ---- 复制真实系统 DLL 样例 ----
src = Path(r"C:\Windows\System32\msimg32.dll")
shutil.copy2(src, OUT / "msimg32.dll")
print(f"已复制: {OUT / 'msimg32.dll'} ({src.stat().st_size} 字节)")
