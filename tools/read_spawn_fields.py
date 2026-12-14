"""Decode protobuf fields of the hex lines written by `--dump-opcode 0x12346F68`."""
from __future__ import annotations

import re
import sys
from collections import Counter
from pathlib import Path


def read_varint(buf: bytes, pos: int):
    shift = 0
    value = 0
    while pos < len(buf):
        byte = buf[pos]
        pos += 1
        value |= (byte & 0x7F) << shift
        if not byte & 0x80:
            return value, pos
        shift += 7
    raise ValueError("truncated varint")


def decode(buf: bytes) -> dict[int, list]:
    fields: dict[int, list] = {}
    pos = 0
    while pos < len(buf):
        key, pos = read_varint(buf, pos)
        field_no, wire = key >> 3, key & 7
        if wire == 0:
            value, pos = read_varint(buf, pos)
        elif wire == 2:
            length, pos = read_varint(buf, pos)
            value = buf[pos : pos + length]
            pos += length
        elif wire == 5:
            value = buf[pos : pos + 4]
            pos += 4
        elif wire == 1:
            value = buf[pos : pos + 8]
            pos += 8
        else:
            break
        fields.setdefault(field_no, []).append(value)
    return fields


def main() -> int:
    path = Path(sys.argv[1])
    lines = path.read_text(encoding="utf-8", errors="ignore").splitlines()
    rows = []
    for index in range(0, len(lines) - 1, 2):
        if not lines[index].startswith("["):
            continue
        hex_line = lines[index + 1].strip()
        if not re.fullmatch(r"[0-9A-Fa-f]+", hex_line):
            continue
        rows.append(decode(bytes.fromhex(hex_line)))

    print(f"decoded frames: {len(rows)}")
    templates = [frame.get(4, [0])[0] for frame in rows]
    print(f"distinct templates: {len(set(templates))}")
    print(f"most common: {Counter(templates).most_common(6)}")

    summary = Counter()
    for frame in rows:
        parts = []
        for field in (10, 18, 22, 26, 29, 30, 46):
            if field in frame:
                value = frame[field][0]
                parts.append(f"{field}={value.hex() if isinstance(value, bytes) else value}")
        summary[" ".join(parts)] += 1
    print("field patterns (10/18/22/26/29/30/46):")
    for pattern, count in summary.most_common(10):
        print(f"  {count:4d}  {pattern}")

    for frame in rows[:2]:
        print({k: (v[0] if len(v) == 1 else [x if isinstance(x, int) else x.hex() for x in v])
               for k, v in frame.items() if k not in (1, 2)})
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
