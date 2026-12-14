"""Turn one retail capture into zone NPC rows, with a coverage report.

Usage:
    python tools/capture_zone.py <capture.pcapng | capture.etl> [--merge] [--cell-m 100]

What it does:
  1. Converts a raw pktmon capture to reader format when needed (convert_pktmon_pcapng.py).
  2. Dumps the frames we use with the existing test CLI:
       0x12347A7D map enter  -> zone id
       0x12346F68 NPC spawn  -> entity id, template, position, exact spawn bytes
       0x12346F69 NPC state  -> exact state bytes
       0x12347179 NPC talk   -> interaction key
  3. Writes data/probe_out/world/spawns_<zone>.json (only values seen in the capture).
  4. With --merge, adds or updates those rows in tools/data/world_npcs.json.
  5. Prints a 100 m grid coverage map so you can see which parts of the zone you still need to walk.
"""
from __future__ import annotations

import argparse
import json
import re
import struct
import subprocess
import sys
from collections import Counter, defaultdict
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO / "tools"))

from convert_pktmon_pcapng import convert  # noqa: E402

OPCODES = {
    "map_enter": "0x12347A7D",
    "spawn": "0x12346F68",
    "state": "0x12346F69",
    "talk": "0x12347179",
}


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
    return (
        struct.unpack("<f", fields[1][0])[0],
        struct.unpack("<f", fields[2][0])[0],
        struct.unpack("<f", fields[3][0])[0],
    )


def is_converted(path: Path) -> bool:
    """pktmon frames start with a 10-byte Ethernet framing prefix before the IP header."""
    return "converted" in path.name or "retail_" in path.name


def dump_opcode(pcap: Path, opcode: str) -> list[bytes]:
    result = subprocess.run(
        ["dotnet", "run", "--project", "tests/LibertyCore.World.Tests", "--no-build", "--",
         "--dump-opcode", opcode, str(pcap)],
        cwd=REPO,
        capture_output=True,
        text=True,
        check=False,
    )
    payloads: list[bytes] = []
    lines = result.stdout.splitlines()
    for index in range(len(lines) - 1):
        if lines[index].startswith("[") and "S2C" in lines[index]:
            payload = lines[index + 1].strip()
            if re.fullmatch(r"[0-9A-Fa-f]+", payload):
                payloads.append(bytes.fromhex(payload))
    if not payloads:
        print(f"  warning: no frames for {opcode} ({result.stdout.strip().splitlines()[-1:]})")
    return payloads


def coverage(records: list[dict], cell_m: float) -> tuple[dict[tuple[int, int], int], str]:
    cells: dict[tuple[int, int], int] = defaultdict(int)
    for record in records:
        cx = int(record["pos_x"] // (cell_m * 100))
        cy = int(record["pos_y"] // (cell_m * 100))
        cells[(cx, cy)] += 1
    if not cells:
        return {}, ""
    xs = [c[0] for c in cells]
    ys = [c[1] for c in cells]
    rows = []
    for y in range(max(ys), min(ys) - 1, -1):
        line = ""
        for x in range(min(xs), max(xs) + 1):
            count = cells.get((x, y), 0)
            line += "." if count == 0 else (str(min(count, 9)) if count < 10 else "+")
        rows.append(f"  y{max(ys) - y:02d} {line}")
    rows.append(f"     {'x' * (max(xs) - min(xs) + 1)}  (each cell {cell_m:.0f} m, digits = NPC count, '+' = 10+)")
    return cells, "\n".join(rows)


def main() -> int:
    parser = argparse.ArgumentParser(description="Capture -> zone NPC rows + coverage")
    parser.add_argument("capture", type=Path)
    parser.add_argument("--merge", action="store_true", help="merge the rows into tools/data/world_npcs.json")
    parser.add_argument("--cell-m", type=float, default=100.0, help="coverage grid cell size in metres")
    args = parser.parse_args()

    pcap = args.capture
    if not pcap.exists():
        print(f"capture not found: {pcap}")
        return 1

    if not is_converted(pcap):
        converted = pcap.with_name(pcap.stem + "_converted.pcapng")
        print(f"converting pktmon capture -> {converted}")
        convert(pcap, converted)
        pcap = converted

    print(f"reading {pcap.name}")
    zone_ids = []
    for payload in dump_opcode(pcap, OPCODES["map_enter"]):
        try:
            fields = decode(payload)
            if fields.get(1):
                zone_ids.append(fields[1][0])
        except ValueError:
            continue
    zone_id = zone_ids[-1] if zone_ids else 0
    if zone_id <= 0:
        print("no map-enter frame found; cannot tell the zone")
        return 1
    print(f"  zone {zone_id}")

    spawns: dict[int, dict] = {}
    for payload in dump_opcode(pcap, OPCODES["spawn"]):
        frame = decode(payload)
        try:
            x, y, z = vector3(decode(frame[12][0])[1][0])
        except (KeyError, IndexError, struct.error):
            continue
        entity_id = frame.get(3, [0])[0]
        if not entity_id:
            continue
        spawns[entity_id] = {
            "entity_id": entity_id,
            "npc_id": frame.get(4, [0])[0],
            "zone_id": zone_id,
            "pos_x": round(x, 3),
            "pos_y": round(y, 3),
            "pos_z": round(z, 3),
            "yaw": frame.get(12, [b""])[0] and decode(frame[12][0]).get(4, [0])[0],
            "spawn_hex": payload.hex(),
        }

    for payload in dump_opcode(pcap, OPCODES["state"]):
        fields = decode(payload)
        entity_id = fields.get(1, [0])[0]
        if entity_id in spawns:
            spawns[entity_id]["state_hex"] = payload.hex()

    keys = 0
    unmatched_keys = 0
    for payload in dump_opcode(pcap, OPCODES["talk"]):
        fields = decode(payload)
        entity_id = fields.get(2, [0])[0]
        raw = fields.get(8, [b""])[0]
        if isinstance(entity_id, int) and isinstance(raw, bytes) and raw:
            if entity_id in spawns:
                try:
                    spawns[entity_id]["interact_key"] = raw.decode("ascii")
                    keys += 1
                except UnicodeDecodeError:
                    unmatched_keys += 1
            else:
                unmatched_keys += 1

    records = sorted(spawns.values(), key=lambda r: r["entity_id"])
    out_path = REPO / "data" / "probe_out" / "world" / f"spawns_{zone_id}.json"
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(
        json.dumps({"probe": "CaptureZone", "schema_version": 1, "zone_id": zone_id, "records": records}, indent=2) + "\n",
        encoding="utf-8",
    )

    print(f"  {len(records)} NPCs, {keys} talk keys ({unmatched_keys} talk frames for entities not in this capture) -> {out_path.relative_to(REPO)}")
    if records:
        xs = [r["pos_x"] for r in records]
        ys = [r["pos_y"] for r in records]
        top = Counter(r["npc_id"] for r in records).most_common(5)
        print(f"  x {min(xs):.0f}..{max(xs):.0f}  y {min(ys):.0f}..{max(ys):.0f}  ({(max(xs)-min(xs))/100:.0f} x {(max(ys)-min(ys))/100:.0f} m)")
        print(f"  top templates: {top}")

    _, grid = coverage(records, args.cell_m)
    if grid:
        print("coverage:")
        print(grid)

    if args.merge:
        world_path = REPO / "tools" / "data" / "world_npcs.json"
        world = json.loads(world_path.read_text(encoding="utf-8"))
        by_entity = {r["entity_id"]: r for r in world["records"]}
        added = updated = 0
        for record in records:
            row = dict(record)
            row["is_hostile"] = False
            row["walk_speed"] = 220.0
            row["run_speed"] = 400.0
            row["patrol_waypoints"] = []
            row.pop("zone_id", None)
            row["zone_id"] = zone_id
            if record["entity_id"] in by_entity:
                by_entity[record["entity_id"]].update(row)
                updated += 1
            else:
                world["records"].append(row)
                by_entity[record["entity_id"]] = row
                added += 1
        world["records"].sort(key=lambda r: r["entity_id"])
        world["count"] = len(world["records"])
        world_path.write_text(json.dumps(world, indent=2) + "\n", encoding="utf-8")
        print(f"merged into world_npcs.json: {added} added, {updated} updated, total {world['count']}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
