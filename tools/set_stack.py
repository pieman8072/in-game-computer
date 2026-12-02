"""Give a Windows .exe an 8 MiB main-thread stack (SizeOfStackReserve in its PE header).

Chromium's renderer and GPU code expect the 8 MiB stack Chrome's own exe has; a .NET apphost has 1 MiB, so on
JavaScript-heavy pages the renderer crashed (ProcessCrashed, page frozen). CefGlue does the same with editbin.
Usage: python3 tools/set_stack.py <exe> [<bytes>]
"""
import struct, sys

path = sys.argv[1]
size = int(sys.argv[2]) if len(sys.argv) > 2 else 8 * 1024 * 1024
data = bytearray(open(path, "rb").read())
pe = struct.unpack_from("<I", data, 0x3C)[0]
if data[pe:pe + 4] != b"PE\0\0":
    sys.exit(f"{path}: not a PE file")
opt = pe + 24
magic = struct.unpack_from("<H", data, opt)[0]
if magic == 0x20B:      # PE32+
    struct.pack_into("<Q", data, opt + 72, size)
elif magic == 0x10B:    # PE32
    struct.pack_into("<I", data, opt + 72, size)
else:
    sys.exit(f"{path}: unknown optional header magic {magic:#x}")
open(path, "wb").write(data)
print(f"{path}: stack reserve set to {size} bytes")
