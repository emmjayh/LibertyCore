"""Count world-frame opcodes in a PacketLogger tcp_11000_*.log file.

Each entry looks like:
    [C2S] +126398ms (16 bytes)
      0000  D2 4D 6C B0 78 4C 34 12  ...  |....|
Byte 0-3 = declared length (XOR 0xB06C4A01), byte 4-7 = opcode (little endian).
"""
from __future__ import annotations

import re
import struct
import sys
from collections import Counter
from pathlib import Path

HEADER = re.compile(r"^\[(C2S|S2C)\] \+(\d+)ms \((\d+) bytes\)")
ROW = re.compile(r"^\s+[0-9A-F]{4}\s+((?:[0-9A-F]{2} ?)+)")


def main() -> int:
    path = Path(sys.argv[1])
    direction = sys.argv[2] if len(sys.argv) > 2 else None
    counts: Counter = Counter()
    sizes: dict[int, int] = {}
    current = None
    buffer = bytearray()

    def flush() -> None:
        nonlocal current, buffer
        if current is not None and len(buffer) >= 8:
            opcode = struct.unpack_from("<I", buffer, 4)[0]
            counts[opcode] += 1
            sizes.setdefault(opcode, len(buffer))
        current, buffer = None, bytearray()

    for line in path.read_text(encoding="utf-8", errors="ignore").splitlines():
        header = HEADER.match(line)
        if header:
            flush()
            if direction is None or header.group(1) == direction:
                current = header.group(1)
            continue
        row = ROW.match(line)
        if row and current is not None:
            buffer.extend(bytes.fromhex(row.group(1).replace(" ", "")))

    flush()

    for opcode, count in counts.most_common():
        print(f"0x{opcode:08X} count={count} first_size={sizes[opcode]}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
