"""Attach the retail 0x12346F69 NPC state payload to every captured NPC.

Inputs:
  --spawns  hex dump from  --dump-opcode 0x12346F68 <capture>
  --states  hex dump from  --dump-opcode 0x12346F69 <capture>
Output: tools/data/world_npcs_capture.json with a "state_hex" field per record.
"""
from __future__ import annotations

import json
import re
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


def get_varint_field(buf: bytes, wanted: int) -> int | None:
    """First value of a top-level varint field."""
    pos = 0
    try:
        while pos < len(buf):
            key, pos = read_varint(buf, pos)
            field_no, wire = key >> 3, key & 7
            if wire == 0:
                value, pos = read_varint(buf, pos)
                if field_no == wanted:
                    return value
            elif wire == 2:
                length, pos = read_varint(buf, pos)
                pos += length
            elif wire == 5:
                pos += 4
            elif wire == 1:
                pos += 8
            else:
                return None
    except ValueError:
        return None
    return None


def field1(buf: bytes) -> int | None:
    return get_varint_field(buf, 1)


def hex_lines(path: Path):
    lines = path.read_text(encoding="utf-8", errors="ignore").splitlines()
    for index in range(0, len(lines) - 1, 2):
        if lines[index].startswith("["):
            payload = lines[index + 1].strip()
            if re.fullmatch(r"[0-9A-Fa-f]+", payload):
                yield index, bytes.fromhex(payload)


def main() -> int:
    spawns_path = Path(sys.argv[1])
    states_path = Path(sys.argv[2])
    out_path = Path(sys.argv[3]) if len(sys.argv) > 3 else Path("tools/data/world_npcs_capture.json")

    data = json.loads(out_path.read_text(encoding="utf-8"))
    records = {r["entity_id"]: r for r in data["records"]}

    states: dict[int, str] = {}
    for _, payload in hex_lines(states_path):
        entity = field1(payload)
        if entity is not None and entity not in states:
            states[entity] = payload.hex()

    spawns: dict[int, str] = {}
    for _, payload in hex_lines(spawns_path):
        entity = get_varint_field(payload, 3)  # spawn frame: #1 guid_a, #2 guid_b, #3 entity_id
        if entity is not None and entity not in spawns:
            spawns[entity] = payload.hex()

    matched = 0
    for entity, record in records.items():
        payload = states.get(entity)
        if payload:
            record["state_hex"] = payload
            matched += 1
        spawn = spawns.get(entity)
        if spawn:
            record["spawn_hex"] = spawn

    out_path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    print(f"records={len(records)} state_matched={matched} distinct_states={len(set(states.values()))}")

    # Show the state shape for a citizen and for a beast, to compare their fields.
    for template in (2040044, 2040048):
        for entity, record in records.items():
            if record["npc_id"] == template and "state_hex" in record:
                print(f"  template {template} entity {entity}: {record['state_hex']}")
                break
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
