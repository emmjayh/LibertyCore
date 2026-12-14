"""Build tools/data/map_exploration.json from client TLTerritoryFog, TLTerritoryWayPoint, and TLMapIcon tables."""
from __future__ import annotations

import argparse
from pathlib import Path
from typing import Any

from table_utils import load_json, resolve_repo_root, write_json_table


def _load_dt_rows(path: Path) -> dict[str, dict[str, Any]]:
    data = load_json(path)
    if isinstance(data, list) and data and isinstance(data[0], dict):
        rows = data[0].get("Rows")
        if isinstance(rows, dict):
            return rows
    if isinstance(data, dict) and isinstance(data.get("Rows"), dict):
        return data["Rows"]
    return {}


def build_map_exploration(repo_root: Path) -> int:
    table_dir = repo_root / "data" / "probe_out" / "assets" / "TL" / "Content" / "Game" / "Client" / "Table"
    fog_rows = _load_dt_rows(table_dir / "TLTerritoryFog.json")
    wp_rows = _load_dt_rows(table_dir / "TLTerritoryWayPoint.json")
    icon_rows = _load_dt_rows(table_dir / "TLMapIcon.json")

    records: list[dict[str, Any]] = []
    for key, row in fog_rows.items():
        if not isinstance(row, dict):
            continue
        uid = int(row.get("UID") or 0)
        if uid <= 0:
            continue
        name_obj = row.get("OpenRegionName") if isinstance(row.get("OpenRegionName"), dict) else {}
        fog_ids = [int(x) for x in (row.get("FogIDList") or []) if isinstance(x, (int, float))]
        icon_keys = [
            str(item.get("RowName"))
            for item in (row.get("MapIconTableKeys") or [])
            if isinstance(item, dict) and item.get("RowName")
        ]
        records.append({
            "uid": uid,
            "key": key,
            "name_key": str(name_obj.get("Key") or ""),
            "fog_ids": fog_ids,
            "map_icon_keys": icon_keys,
            "world_type": str(row.get("WorldType") or ""),
        })

    waypoints: list[dict[str, Any]] = []
    for key, row in wp_rows.items():
        if not isinstance(row, dict):
            continue
        uid = int(row.get("UID") or 0)
        if uid <= 0:
            continue
        wp_guids = [
            int(item["Value"])
            for item in (row.get("waypoint") or [])
            if isinstance(item, dict) and isinstance(item.get("Value"), int)
        ]
        rg_guids = [
            int(item["Value"])
            for item in (row.get("region_group") or [])
            if isinstance(item, dict) and isinstance(item.get("Value"), int)
        ]
        waypoints.append({
            "uid": uid,
            "waypoint_guids": wp_guids,
            "region_groups": rg_guids,
        })
    waypoints.sort(key=lambda w: w["uid"])

    icon_type_counts: dict[str, int] = {}
    minimap_icons: list[dict[str, Any]] = []
    for key, row in icon_rows.items():
        if not isinstance(row, dict):
            continue
        icon_type = str(row.get("IconType") or "")
        icon_type_counts[icon_type] = icon_type_counts.get(icon_type, 0) + 1
        if icon_type in ("EMapIconType::Waypoint", "EMapIconType::DungeonWaypoint", "EMapIconType::Region", "EMapIconType::Location"):
            wm_frame = row.get("ParentWorldMapFrame", {}).get("RowName", "") if isinstance(row.get("ParentWorldMapFrame"), dict) else ""
            mm_frame = row.get("ParentMiniMapFrame", {}).get("RowName", "") if isinstance(row.get("ParentMiniMapFrame"), dict) else ""
            minimap_icons.append({
                "key": key,
                "icon_type": icon_type,
                "world_map_frame": str(wm_frame),
                "mini_map_frame": str(mm_frame),
            })
    minimap_icons.sort(key=lambda i: i["key"])

    out_path = repo_root / "tools" / "data" / "map_exploration.json"
    return write_json_table(
        out_path,
        "map_exploration",
        records,
        sort_key="uid",
        extra_meta={
            "solisium_map_id": 10000,
            "solisium_wire_map_id": 20000,
            "waypoint_count": len(waypoints),
            "waypoints": waypoints,
            "map_icon_total": len(icon_rows),
            "map_icon_type_counts": icon_type_counts,
            "minimap_icon_count": len(minimap_icons),
            "minimap_icons": minimap_icons,
        },
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/map_exploration.json")
    parser.add_argument("--repo-root", type=Path, default=resolve_repo_root())
    args = parser.parse_args()
    count = build_map_exploration(args.repo_root)
    print(f"[map_exploration.py] map_exploration.json={count}")


if __name__ == "__main__":
    main()
