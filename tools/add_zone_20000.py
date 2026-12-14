"""Add Kastleton (zone 20000) to the live data tables from a retail capture.

Source: tools/data/world_npcs_capture.json (built by read_capture_npcs.py from
0x12346F68 spawn frames). Writes zone 20000 NPC rows into tools/data/world_npcs.json,
adds the safe point, and adds the zone row to tools/data/zones.json.
"""
from __future__ import annotations

import json
from pathlib import Path

ZONE_ID = 20000
SPAWN = (-472231.625, 518484.0625, -48835.4414)  # [S2C] 0x12347A7D MapEnter frame in the capture
SAFE_POINT_ID = 2000001


def main() -> int:
    root = Path(__file__).resolve().parent
    capture = json.loads((root / "data" / "world_npcs_capture.json").read_text(encoding="utf-8"))["records"]

    world_path = root / "data" / "world_npcs.json"
    world = json.loads(world_path.read_text(encoding="utf-8"))
    records = [r for r in world["records"] if r["zone_id"] != ZONE_ID]
    for row in capture:
        records.append(
            {
                "entity_id": row["entity_id"],
                "npc_id": row["npc_id"],
                "zone_id": ZONE_ID,
                "pos_x": row["pos_x"],
                "pos_y": row["pos_y"],
                "pos_z": row["pos_z"],
                "yaw": 0,
                "max_hp": row.get("max_hp") or 1,
                "level": row["level"],
                "is_hostile": False,
                "walk_speed": 220.0,
                "run_speed": 400.0,
                "patrol_waypoints": [],
                # Exact retail frames for this NPC (0x12346F68 spawn / 0x12346F69 state).
                "spawn_hex": row.get("spawn_hex"),
                "state_hex": row.get("state_hex"),
            }
        )
    records.sort(key=lambda r: r["entity_id"])
    world["records"] = records
    safe_points = [s for s in world.get("safe_points", []) if s["zone_id"] != ZONE_ID]
    safe_points.append(
        {
            "safe_point_id": SAFE_POINT_ID,
            "zone_id": ZONE_ID,
            "name": "Kastleton Arrival",
            "pos_x": SPAWN[0],
            "pos_y": SPAWN[1],
            "pos_z": SPAWN[2],
            "yaw": 0,
            "is_default_spawn": True,
        }
    )
    world["safe_points"] = safe_points
    world_path.write_text(json.dumps(world, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    zones_path = root / "data" / "zones.json"
    zones = json.loads(zones_path.read_text(encoding="utf-8"))
    zones["records"] = [r for r in zones["records"] if r["zone_id"] != ZONE_ID]
    zones["records"].append(
        {
            "zone_id": ZONE_ID,
            "name_key": "Zone_OpenWorld_Kastleton",  # TODO: client key not yet seen on the wire
            "display_name": "Kastleton",
            "zone_type": "OpenWorld",
            "pos_x": SPAWN[0],
            "pos_y": SPAWN[1],
            "pos_z": SPAWN[2],
            "yaw": 0,
            "is_safe_point": True,
        }
    )
    zones["records"].sort(key=lambda r: r["zone_id"])
    zones_path.write_text(json.dumps(zones, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    print(f"world_npcs: {len(records)} rows total, zone {ZONE_ID} rows: {sum(1 for r in records if r['zone_id'] == ZONE_ID)}")
    print(f"zones: {len(zones['records'])} rows")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
