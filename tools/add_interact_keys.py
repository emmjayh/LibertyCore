"""Attach the captured NPC interaction key to zone-20000 rows of world_npcs.json.

Input: hex dump of [S2C] 0x12347179 from --dump-opcode (payload #2 = entity id, #8 = key string).
Retail sends this reply when the player interacts with an NPC, for example
"10 E6 6C 42 11 44 5F 47 5F 4D 5F 59 5F 47 75 61 72 64 5F 30 30 38" -> "D_G_M_Y_Guard_008".
"""
from __future__ import annotations

import json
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


def parse(buf: bytes) -> dict[int, bytes]:
    out: dict[int, bytes] = {}
    pos = 0
    while pos < len(buf):
        key, pos = read_varint(buf, pos)
        field_no, wire = key >> 3, key & 7
        if wire == 0:
            value, pos = read_varint(buf, pos)
            out[field_no] = value  # type: ignore[assignment]
        elif wire == 2:
            length, pos = read_varint(buf, pos)
            out[field_no] = buf[pos : pos + length]  # type: ignore[assignment]
            pos += length
        elif wire == 5:
            pos += 4
        elif wire == 1:
            pos += 8
        else:
            break
    return out


def main() -> int:
    dump = Path(sys.argv[1])
    path = Path(sys.argv[2]) if len(sys.argv) > 2 else Path("tools/data/world_npcs.json")

    keys: dict[int, str] = {}
    lines = dump.read_text(encoding="utf-8", errors="ignore").splitlines()
    for index in range(0, len(lines) - 1, 2):
        if not lines[index].startswith("["):
            continue
        payload = lines[index + 1].strip()
        try:
            fields = parse(bytes.fromhex(payload))
        except ValueError:
            continue
        entity, raw = fields.get(2), fields.get(8)
        if isinstance(entity, int) and isinstance(raw, bytes):
            try:
                keys[entity] = raw.decode("ascii")
            except UnicodeDecodeError:
                continue

    data = json.loads(path.read_text(encoding="utf-8"))
    applied = 0
    for record in data["records"]:
        key = keys.get(record["entity_id"])
        if key:
            record["interact_key"] = key
            applied += 1

    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    print(f"keys={len(keys)} rows_updated={applied}")
    for entity, key in list(keys.items())[:5]:
        print(f"  {entity} -> {key}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
