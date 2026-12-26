"""Isolate the bundled Wuffs symbols in relocatable WebAssembly objects.

LLVM objcopy cannot rename wasm symbols. Function imports carry names in the
import section, while the linker reads definitions and data symbols from its
linking section. An equal-length prefix keeps section and relocation offsets
intact. Leave executable code and runtime data (including error strings) alone.
"""
from pathlib import Path
import sys


def rename(path):
    data = bytearray(path.read_bytes())
    if data[:8] != b"\0asm\x01\0\0\0":
        sys.exit(f"Expected a WebAssembly object in {path}")
    pos = 8
    changed = False
    while pos < len(data):
        kind = data[pos]
        pos += 1
        # WebAssembly section sizes are unsigned LEB128, sometimes padded.
        size = 0
        for shift in range(0, 35, 7):
            byte = data[pos]
            pos += 1
            size |= (byte & 127) << shift
            if byte < 128:
                break
        end = pos + size
        if end > len(data):
            sys.exit(f"Invalid WebAssembly section in {path}")
        if kind == 2 or (kind == 0 and data.startswith(b"\x07linking", pos)):
            section = data[pos:end]
            changed |= b"wuffs_" in section
            data[pos:end] = section.replace(b"wuffs_", b"fujuw_")
        pos = end
    if not changed:
        sys.exit(f"No Wuffs symbols in {path}")
    path.write_bytes(data)


for file in sys.argv[1:]:
    rename(Path(file))
