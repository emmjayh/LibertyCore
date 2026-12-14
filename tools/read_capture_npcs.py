"""Build an NPC list from a retail capture's 0x12346F68 ZoneNpcSpawnNotify frames.

Input: the hex dump written by
  dotnet run --project tests/LibertyCore.World.Tests -- --dump-opcode 0x12346F68 <capture.pcapng>
Output: tools/data/world_npcs_capture.json with entity id, template id and world position.
Only values from the capture are written.
"""
from __future__ import annotations

import json
import re
import struct
import sys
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


def vector3(buf: bytes):
    fields = decode(buf)
    x = struct.unpack("<f", fields[1][0])[0]
    y = struct.unpack("<f", fields[2][0])[0]
    z = struct.unpack("<f", fields[3][0])[0]
    return x, y, z


def main() -> int:
    dump = Path(sys.argv[1])
    out = Path(sys.argv[2]) if len(sys.argv) > 2 else Path("tools/data/world_npcs_capture.json")
    lines = dump.read_text(encoding="utf-8", errors="ignore").splitlines()

    records = []
    for index in range(0, len(lines) - 1, 2):
        if not lines[index].startswith("["):
            continue
        hex_line = lines[index + 1].strip()
        if not re.fullmatch(r"[0-9A-Fa-f]+", hex_line):
            continue
        frame = decode(bytes.fromhex(hex_line))
        transform = decode(frame.get(12, [b""])[0])
        try:
            x, y, z = vector3(transform[1][0])
        except (KeyError, IndexError, struct.error):
            continue
        records.append(
            {
                "entity_id": frame.get(3, [0])[0],
                "npc_id": frame.get(4, [0])[0],
                "zone_npc_id": frame.get(32, [0])[0],
                "level": frame.get(27, [0])[0],
                "max_hp": frame.get(6, [b""])[0] and decode(frame[6][0]).get(1, [0])[0],
                "pos_x": round(x, 3),
                "pos_y": round(y, 3),
                "pos_z": round(z, 3),
                "is_hostile": False,
                "patrol_waypoints": [],
            }
        )

    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps({"probe": "CaptureNpcReader", "schema_version": 1, "records": records}, indent=2) + "\n", encoding="utf-8")

    templates = {}
    for record in records:
        templates[record["npc_id"]] = templates.get(record["npc_id"], 0) + 1
    print(f"records={len(records)} distinct_templates={len(templates)}")
    if records:
        xs = [r["pos_x"] for r in records]
        ys = [r["pos_y"] for r in records]
        print(f"x range {min(xs):.0f}..{max(xs):.0f}  y range {min(ys):.0f}..{max(ys):.0f}")
        for record in records[:3]:
            print("  ", record)
    print(f"written -> {out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
