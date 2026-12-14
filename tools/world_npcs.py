"""Build tools/data/world_npcs.json merging WorldProbe/WorldNpcGuid with verified 231357.pcapng spawns & safe points."""
from __future__ import annotations

import argparse
from pathlib import Path
from typing import Any

from table_utils import load_json, resolve_repo_root, write_json_table

DEFAULT_SAFE_POINTS = [
    {
        "safe_point_id": 2020201,
        "zone_id": 20202,
        "name": "Tutorial Island Spawn",
        "pos_x": -856133.625,
        "pos_y": 630478.1875,
        "pos_z": -51117.0117,
        "yaw": 37864,
        "is_default_spawn": True,
    },
    {
        "safe_point_id": 2021201,
        "zone_id": 20212,
        "name": "Open World Safe Place",
        "pos_x": -881360.25,
        "pos_y": 617221.8125,
        "pos_z": -43119.6172,
        "yaw": 104068,
        "is_default_spawn": True,
    },
]


def load_verified_spawns(repo_root: Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """Load verified retail PCAP spawns + patrol waypoints from existing compiled world-spawns/world_npcs."""
    candidates = [
        repo_root / "data" / "probe_out" / "world" / "spawns_20212.json",
        repo_root / "tools" / "data" / "world_npcs.json",
        repo_root / "tools" / "data" / "world-spawns.json",
        repo_root / "tools" / "data" / "world_spawns.json",
    ]
    for path in candidates:
        data = load_json(path)
        if not isinstance(data, dict):
            continue
        if isinstance(data.get("records"), list) and data["records"]:
            safe_points = data.get("safe_points") or DEFAULT_SAFE_POINTS
            return data["records"], safe_points
        retail = data.get("retailSpawns") or data.get("spawns")
        if isinstance(retail, list) and retail:
            normalized: list[dict[str, Any]] = []
            for row in retail:
                eid = int(row.get("entityId") or row.get("entity_id") or 0)
                if eid <= 0:
                    continue
                waypoints = []
                for wp in row.get("patrolWaypoints") or row.get("patrol_waypoints") or []:
                    waypoints.append({
                        "pos_x": float(wp.get("x", wp.get("pos_x", 0.0))),
                        "pos_y": float(wp.get("y", wp.get("pos_y", 0.0))),
                        "pos_z": float(wp.get("z", wp.get("pos_z", 0.0))),
                    })
                normalized.append({
                    "entity_id": eid,
                    "npc_id": int(row.get("npcTemplateId") or row.get("npc_id") or 0),
                    "zone_id": int(row.get("zoneId") or row.get("zone_id") or 20202),
                    "pos_x": float(row.get("x", row.get("pos_x", 0.0))),
                    "pos_y": float(row.get("y", row.get("pos_y", 0.0))),
                    "pos_z": float(row.get("z", row.get("pos_z", 0.0))),
                    "yaw": int(row.get("yaw", 0)),
                    "max_hp": int(row.get("maxHp", row.get("max_hp", 2600))),
                    "level": int(row.get("level", 1)),
                    "is_hostile": bool(row.get("isHostile", row.get("is_hostile", False))),
                    "walk_speed": float(row.get("walkSpeed", row.get("walk_speed", 220.0))),
                    "run_speed": float(row.get("runSpeed", row.get("run_speed", 400.0))),
                    "patrol_waypoints": waypoints,
                })
            return normalized, DEFAULT_SAFE_POINTS

    return [], DEFAULT_SAFE_POINTS


def load_transient_summon_npc_ids(repo_root: Path) -> set[int]:
    """Return catalog NPC IDs for temporary player-summoned remote NPCs (e.g., Solia) that should not be baked as static spawns."""
    transient: set[int] = {10010051, 10010052, 10010053}
    npcs_data = load_json(repo_root / "tools" / "data" / "npcs.json")
    if isinstance(npcs_data, dict) and isinstance(npcs_data.get("records"), list):
        for row in npcs_data["records"]:
            name = str(row.get("display_name") or row.get("name_key") or "")
            if "Common_Remote" in name:
                nid = int(row.get("npc_id") or 0)
                if nid > 0:
                    transient.add(nid)
    return transient


def build_world_npcs(repo_root: Path) -> int:
    out_dir = repo_root / "tools" / "data"
    records, safe_points = load_verified_spawns(repo_root)
    transient_ids = load_transient_summon_npc_ids(repo_root)

    def is_transient_summon(row: dict[str, Any]) -> bool:
        raw_id = int(row.get("npc_id", 0))
        return raw_id in transient_ids or (raw_id >> 1) in transient_ids

    # Merge any extracted open-world capture spawns (e.g., data/probe_out/world/spawns_kastleton.json)
    by_entity: dict[int, dict[str, Any]] = {}
    for row in records:
        eid = int(row.get("entity_id", 0))
        if eid > 0 and not is_transient_summon(row):
            by_entity[eid] = row

    probe_world_dir = repo_root / "data" / "probe_out" / "world"
    if probe_world_dir.is_dir():
        for extra_path in sorted(probe_world_dir.glob("spawns_*.json")):
            if extra_path.name == "spawns_20212.json":
                continue
            extra = load_json(extra_path)
            if not isinstance(extra, dict) or not isinstance(extra.get("records"), list):
                continue
            for row in extra["records"]:
                eid = int(row.get("entity_id", 0))
                if eid <= 0 or is_transient_summon(row):
                    continue
                normalized = dict(row)
                # Retail Solisium open-world captures use Zone 20000; map onto emulator OpenWorldZoneId (20212).
                if int(normalized.get("zone_id", 0)) == 20000:
                    normalized["zone_id"] = 20212
                by_entity[eid] = normalized

    merged = list(by_entity.values())
    return write_json_table(
        out_dir / "world_npcs.json",
        "world_npcs",
        merged,
        sort_key="entity_id",
        extra_meta={"safe_points": safe_points},
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/world_npcs.json")
    parser.add_argument("--repo-root", type=Path, default=resolve_repo_root())
    args = parser.parse_args()
    count = build_world_npcs(args.repo_root)
    print(f"[world_npcs.py] world_npcs.json={count}")


if __name__ == "__main__":
    main()
